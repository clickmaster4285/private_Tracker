package handlers

// Live alert feed for the web: every new alert (any type, any PC) reaches open admin pages within
// a second — Windows-style pop-up, the bell in the top bar, and the flashing page.
//
//   GET  /api/v1/alerts/feed-ticket   (JWT)  → {ticket}  one-time, valid 30 s
//   GET  /api/v1/alerts/feed?ticket=…  (WS)  → {"type":"alert","alert":{…}} per new alert
//   GET  /api/v1/alerts/unread-count  (JWT)  → {count, seenAt}
//   POST /api/v1/alerts/seen          (JWT)  → marks everything up to now as read (the bell)
//
// Source: migration 100 puts an AFTER INSERT trigger on dlp_alerts that NOTIFYs
// 'dlp_alert_inserted' with the new id — so PC security alerts, DLP sync alerts and ScreenGuard
// copies all arrive here, whichever code path inserted them. Only users who may open the alert
// pages (RBAC "alerts" or "dlp-alerts", or the system admin) get a ticket.

import (
	"context"
	"crypto/rand"
	"encoding/hex"
	"encoding/json"
	"log"
	"net/http"
	"os"
	"strings"
	"sync"
	"time"

	"github.com/alpha-ai-tracker/server/internal/services"
	"github.com/gorilla/websocket"
	"github.com/jackc/pgx/v5/pgxpool"
	"github.com/labstack/echo/v4"
)

// FeedAlert is what the web pop-up / bell needs about one alert.
type FeedAlert struct {
	ID           string    `json:"id"`
	Type         string    `json:"type"`
	Severity     string    `json:"severity"`
	ActionTaken  string    `json:"actionTaken"`
	OccurredAt   time.Time `json:"occurredAt"`
	Notes        string    `json:"notes"`
	EmployeeID   string    `json:"employeeId"`
	EmployeeName string    `json:"employeeName"`
	PcName       string    `json:"pcName"`
	HasSnapshot  bool      `json:"hasSnapshot"`
	HasScreen    bool      `json:"hasScreen"`
}

// AlertPcNameSQL resolves a PC name for dlp_alerts row alias "a" (registered PC first, then the
// employee's tracker device). Shared with the alert list.
const AlertPcNameSQL = `COALESCE(
	NULLIF((SELECT m.hostname FROM machines m WHERE m.machine_id = a.machine_id LIMIT 1), ''),
	(SELECT d.device_name FROM employee_devices d WHERE d.machine_id = a.machine_id
	   ORDER BY d.last_seen_at DESC NULLS LAST LIMIT 1),
	'')`

type AlertFeedHandler struct {
	pool     *pgxpool.Pool
	access   *services.AccessChecker
	mu       sync.Mutex
	subs     map[chan []byte]struct{}
	tickets  map[string]time.Time
	origins  map[string]bool
	upgrader websocket.Upgrader
}

func NewAlertFeedHandler(pool *pgxpool.Pool, access *services.AccessChecker) *AlertFeedHandler {
	h := &AlertFeedHandler{
		pool: pool, access: access,
		subs:    map[chan []byte]struct{}{},
		tickets: map[string]time.Time{},
		origins: map[string]bool{},
	}
	for _, o := range strings.Split(os.Getenv("CORS_ALLOWED_ORIGINS"), ",") {
		if o = strings.TrimSpace(o); o != "" {
			h.origins[o] = true
		}
	}
	h.upgrader = websocket.Upgrader{
		ReadBufferSize: 1024, WriteBufferSize: 4096,
		CheckOrigin: func(r *http.Request) bool {
			origin := r.Header.Get("Origin")
			if origin == "" || h.origins[origin] {
				return true
			}
			log.Printf("[alerts-ws] rejected origin %q (add it to CORS_ALLOWED_ORIGINS)", origin)
			return false
		},
	}
	return h
}

// Start listens for new alerts until ctx ends (reconnects on its own).
func (h *AlertFeedHandler) Start(ctx context.Context) {
	go func() {
		for ctx.Err() == nil {
			if err := h.listen(ctx); err != nil && ctx.Err() == nil {
				log.Printf("[alerts-feed] listener stopped: %v — retrying in 5 s", err)
				select {
				case <-ctx.Done():
				case <-time.After(5 * time.Second):
				}
			}
		}
	}()
}

func (h *AlertFeedHandler) listen(ctx context.Context) error {
	conn, err := h.pool.Acquire(ctx)
	if err != nil {
		return err
	}
	defer conn.Release()
	if _, err := conn.Exec(ctx, "LISTEN dlp_alert_inserted"); err != nil {
		return err
	}
	for {
		n, err := conn.Conn().WaitForNotification(ctx)
		if err != nil {
			return err
		}
		a, err := h.load(ctx, n.Payload)
		if err != nil || a == nil {
			continue
		}
		msg, _ := json.Marshal(map[string]any{"type": "alert", "alert": a})
		h.broadcast(msg)
	}
}

func (h *AlertFeedHandler) load(ctx context.Context, id string) (*FeedAlert, error) {
	var a FeedAlert
	err := h.pool.QueryRow(ctx, `
		SELECT a.id::text, a.type, a.severity, a.action_taken, a.occurred_at, COALESCE(a.notes, ''),
		       a.employee_id, COALESCE(e.name, ''), `+AlertPcNameSQL+`,
		       COALESCE(sg.snapshot_rel_path <> '', false), COALESCE(sg.screen_rel_path <> '', false)
		FROM dlp_alerts a
		LEFT JOIN employees e ON e.employee_id = a.employee_id AND e.deleted_at IS NULL
		LEFT JOIN screen_guard_events sg ON sg.id = a.id
		WHERE a.id = $1::uuid`, id).Scan(
		&a.ID, &a.Type, &a.Severity, &a.ActionTaken, &a.OccurredAt, &a.Notes,
		&a.EmployeeID, &a.EmployeeName, &a.PcName, &a.HasSnapshot, &a.HasScreen)
	if err != nil {
		return nil, err
	}
	// Evidence-only alerts (DLP sync: USB volume, web block, …) have no notes: show the evidence.
	if a.Notes == "" {
		rows, err := h.pool.Query(ctx, `SELECT key, value FROM dlp_alert_evidence WHERE alert_id = $1::uuid ORDER BY key LIMIT 6`, id)
		if err == nil {
			var parts []string
			for rows.Next() {
				var k, v string
				if rows.Scan(&k, &v) == nil && v != "" {
					parts = append(parts, k+": "+v)
				}
			}
			rows.Close()
			a.Notes = strings.Join(parts, " · ")
		}
	}
	return &a, nil
}

func (h *AlertFeedHandler) broadcast(msg []byte) {
	h.mu.Lock()
	defer h.mu.Unlock()
	for ch := range h.subs {
		select {
		case ch <- msg:
		default: // slow page: it re-reads the list on the next message
		}
	}
}

func (h *AlertFeedHandler) allowed(c echo.Context) bool {
	uid, _ := c.Get("user_id").(string)
	if uid == "" || h.access == nil {
		return false
	}
	_, _, ok, err := h.access.Check(c.Request().Context(), uid, "alerts", "dlp-alerts")
	return err == nil && ok
}

// Ticket handles GET /api/v1/alerts/feed-ticket.
func (h *AlertFeedHandler) Ticket(c echo.Context) error {
	if !h.allowed(c) {
		return apiErr(c, http.StatusForbidden, "No access to alerts")
	}
	buf := make([]byte, 24)
	if _, err := rand.Read(buf); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to create ticket")
	}
	t := hex.EncodeToString(buf)
	now := time.Now()
	h.mu.Lock()
	for k, exp := range h.tickets {
		if now.After(exp) {
			delete(h.tickets, k)
		}
	}
	h.tickets[t] = now.Add(30 * time.Second)
	h.mu.Unlock()
	return c.JSON(http.StatusOK, map[string]string{"ticket": t})
}

// Feed handles GET /api/v1/alerts/feed?ticket=… (WebSocket).
func (h *AlertFeedHandler) Feed(c echo.Context) error {
	t := c.QueryParam("ticket")
	h.mu.Lock()
	exp, ok := h.tickets[t]
	delete(h.tickets, t)
	h.mu.Unlock()
	if t == "" || !ok || time.Now().After(exp) {
		return apiErr(c, http.StatusUnauthorized, "Invalid or expired ticket")
	}
	conn, err := h.upgrader.Upgrade(c.Response(), c.Request(), nil)
	if err != nil {
		return nil
	}
	defer conn.Close()

	ch := make(chan []byte, 64)
	h.mu.Lock()
	h.subs[ch] = struct{}{}
	h.mu.Unlock()
	defer func() {
		h.mu.Lock()
		delete(h.subs, ch)
		h.mu.Unlock()
	}()

	closed := make(chan struct{})
	conn.SetReadLimit(1024)
	_ = conn.SetReadDeadline(time.Now().Add(70 * time.Second))
	conn.SetPongHandler(func(string) error { return conn.SetReadDeadline(time.Now().Add(70 * time.Second)) })
	go func() {
		defer close(closed)
		for {
			if _, _, err := conn.ReadMessage(); err != nil {
				return
			}
		}
	}()

	_ = conn.WriteMessage(websocket.TextMessage, []byte(`{"type":"hello"}`))
	ping := time.NewTicker(25 * time.Second)
	defer ping.Stop()
	for {
		select {
		case msg := <-ch:
			_ = conn.SetWriteDeadline(time.Now().Add(10 * time.Second))
			if err := conn.WriteMessage(websocket.TextMessage, msg); err != nil {
				return nil
			}
		case <-ping.C:
			_ = conn.SetWriteDeadline(time.Now().Add(10 * time.Second))
			if err := conn.WriteMessage(websocket.PingMessage, nil); err != nil {
				return nil
			}
		case <-closed:
			return nil
		}
	}
}

// UnreadCount handles GET /api/v1/alerts/unread-count.
func (h *AlertFeedHandler) UnreadCount(c echo.Context) error {
	uid, _ := c.Get("user_id").(string)
	if !h.allowed(c) {
		return c.JSON(http.StatusOK, map[string]any{"count": 0, "allowed": false})
	}
	var count int
	var seen time.Time
	err := h.pool.QueryRow(c.Request().Context(), `
		SELECT u.alerts_seen_at,
		       (SELECT COUNT(*) FROM dlp_alerts a WHERE a.created_at > u.alerts_seen_at)
		FROM users u WHERE u.id = $1`, uid).Scan(&seen, &count)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to count alerts")
	}
	return c.JSON(http.StatusOK, map[string]any{"count": count, "seenAt": seen, "allowed": true})
}

// MarkSeen handles POST /api/v1/alerts/seen.
func (h *AlertFeedHandler) MarkSeen(c echo.Context) error {
	uid, _ := c.Get("user_id").(string)
	if _, err := h.pool.Exec(c.Request().Context(), `UPDATE users SET alerts_seen_at = now() WHERE id = $1`, uid); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to mark alerts read")
	}
	return c.JSON(http.StatusOK, map[string]any{"count": 0})
}
