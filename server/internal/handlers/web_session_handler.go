package handlers

// Web-dashboard sessions: who is logged in, and log a browser out immediately.
//
//   GET    /api/v1/auth/sessions?search=&status=online|all&userId=&page=&perPage=   (JWT, settings/sessions)
//   DELETE /api/v1/auth/sessions/:id                                                 (JWT, settings/sessions)
//   DELETE /api/v1/auth/sessions/users/:userId                                       (JWT, settings/sessions)
//   GET    /api/v1/auth/session-ticket                                               (JWT, any user) → {ticket}
//   GET    /api/v1/auth/session-events?ticket=…                                      (WS)
//
// Every logged-in tab keeps the session-events socket open. Revoking its session sends
// {"type":"logged_out","reason":…} and the tab goes to /login. An open socket is also what
// makes a session "online now".

import (
	"log"
	"net/http"
	"os"
	"strconv"
	"strings"
	"time"

	"github.com/alpha-ai-tracker/server/internal/dto"
	"github.com/alpha-ai-tracker/server/internal/repository"
	"github.com/alpha-ai-tracker/server/internal/services"
	"github.com/gorilla/websocket"
	"github.com/labstack/echo/v4"
)

type WebSessionHandler struct {
	sessions *services.WebSessionService
	access   *services.AccessChecker
	upgrader websocket.Upgrader
}

func NewWebSessionHandler(sessions *services.WebSessionService, access *services.AccessChecker) *WebSessionHandler {
	origins := map[string]bool{}
	for _, o := range strings.Split(os.Getenv("CORS_ALLOWED_ORIGINS"), ",") {
		if o = strings.TrimSpace(o); o != "" {
			origins[o] = true
		}
	}
	h := &WebSessionHandler{sessions: sessions, access: access}
	h.upgrader = websocket.Upgrader{
		ReadBufferSize:  1024,
		WriteBufferSize: 1024,
		CheckOrigin: func(r *http.Request) bool {
			origin := r.Header.Get("Origin")
			if origin == "" || origins[origin] {
				return true
			}
			log.Printf("[sessions-ws] rejected origin %q (add it to CORS_ALLOWED_ORIGINS)", origin)
			return false
		},
	}
	return h
}

// WebSessionDTO is one row of Settings → Active Sessions.
type WebSessionDTO struct {
	ID         string    `json:"id"`
	UserID     string    `json:"userId"`
	UserName   string    `json:"userName"`
	UserEmail  string    `json:"userEmail"`
	RoleName   string    `json:"roleName"`
	IsAdmin    bool      `json:"isAdmin"`
	IPAddress  string    `json:"ipAddress"`
	UserAgent  string    `json:"userAgent"`
	CreatedAt  time.Time `json:"createdAt"`
	LastSeenAt time.Time `json:"lastSeenAt"`
	ExpiresAt  time.Time `json:"expiresAt"`
	Online     bool      `json:"online"`
	IsCurrent  bool      `json:"isCurrent"`
}

// requireSessionsAccess returns (userID, isSystemAdmin, ok). Writes the error response.
func (h *WebSessionHandler) requireSessionsAccess(c echo.Context) (string, bool, bool) {
	userID, _ := c.Get("user_id").(string)
	if userID == "" {
		_ = c.JSON(http.StatusUnauthorized, dto.APIError{Code: http.StatusUnauthorized, Message: "Authentication required"})
		return "", false, false
	}
	_, isAdmin, allowed, err := h.access.Check(c.Request().Context(), userID, services.SessionsPermission)
	if err != nil {
		_ = c.JSON(http.StatusInternalServerError, dto.APIError{Code: http.StatusInternalServerError, Message: "Access check failed"})
		return "", false, false
	}
	if !allowed {
		_ = c.JSON(http.StatusForbidden, dto.APIError{Code: http.StatusForbidden, Message: "Missing settings/sessions permission"})
		return "", false, false
	}
	return userID, isAdmin, true
}

// List handles GET /auth/sessions.
func (h *WebSessionHandler) List(c echo.Context) error {
	if _, _, ok := h.requireSessionsAccess(c); !ok {
		return nil
	}
	page, _ := strconv.Atoi(c.QueryParam("page"))
	perPage, _ := strconv.Atoi(c.QueryParam("perPage"))
	if page <= 0 {
		page = 1
	}
	if perPage <= 0 || perPage > 100 {
		perPage = 25
	}
	rows, total, err := h.sessions.List(c.Request().Context(), repository.WebSessionListParams{
		Search:  c.QueryParam("search"),
		UserID:  strings.TrimSpace(c.QueryParam("userId")),
		Page:    page,
		PerPage: perPage,
	}, c.QueryParam("status") == "online")
	if err != nil {
		return c.JSON(http.StatusInternalServerError, dto.APIError{Code: http.StatusInternalServerError, Message: "Failed to list sessions", Detail: err.Error()})
	}
	current, _ := c.Get("session_id").(string)
	out := make([]WebSessionDTO, 0, len(rows))
	for _, r := range rows {
		out = append(out, WebSessionDTO{
			ID: r.ID, UserID: r.UserID, UserName: r.UserName, UserEmail: r.UserEmail,
			RoleName: r.RoleName, IsAdmin: r.IsSystemRole, IPAddress: r.IPAddress, UserAgent: r.UserAgent,
			CreatedAt: r.CreatedAt, LastSeenAt: r.LastSeenAt, ExpiresAt: r.ExpiresAt,
			Online: h.sessions.IsOnline(r.ID), IsCurrent: r.ID == current,
		})
	}
	totalPages := (total + perPage - 1) / perPage
	return c.JSON(http.StatusOK, map[string]interface{}{
		"data":        out,
		"total":       total,
		"page":        page,
		"perPage":     perPage,
		"totalPages":  totalPages,
		"onlineCount": len(h.sessions.OnlineIDs()),
	})
}

// Revoke handles DELETE /auth/sessions/:id — logs that browser out now.
func (h *WebSessionHandler) Revoke(c echo.Context) error {
	actor, actorIsAdmin, ok := h.requireSessionsAccess(c)
	if !ok {
		return nil
	}
	id := c.Param("id")
	if current, _ := c.Get("session_id").(string); id == current {
		return c.JSON(http.StatusBadRequest, dto.APIError{Code: http.StatusBadRequest, Message: "This is your own session — use Log out instead"})
	}
	row, err := h.sessions.Get(c.Request().Context(), id)
	if err != nil {
		return c.JSON(http.StatusInternalServerError, dto.APIError{Code: http.StatusInternalServerError, Message: "Failed to load session"})
	}
	if row == nil {
		return c.JSON(http.StatusNotFound, dto.APIError{Code: http.StatusNotFound, Message: "Session already ended"})
	}
	if row.IsSystemRole && !actorIsAdmin {
		return c.JSON(http.StatusForbidden, dto.APIError{Code: http.StatusForbidden, Message: "Only the company admin can log out an admin session"})
	}
	if _, err := h.sessions.Revoke(c.Request().Context(), id, actor, services.SessionReasonAdmin); err != nil {
		return c.JSON(http.StatusInternalServerError, dto.APIError{Code: http.StatusInternalServerError, Message: "Failed to log out session"})
	}
	return c.JSON(http.StatusOK, map[string]interface{}{"revoked": 1})
}

// RevokeUser handles DELETE /auth/sessions/users/:userId — logs every browser of a user out
// (except the caller's own current session).
func (h *WebSessionHandler) RevokeUser(c echo.Context) error {
	actor, actorIsAdmin, ok := h.requireSessionsAccess(c)
	if !ok {
		return nil
	}
	target := c.Param("userId")
	if !actorIsAdmin {
		_, targetIsAdmin, _, err := h.access.Check(c.Request().Context(), target)
		if err != nil {
			return c.JSON(http.StatusInternalServerError, dto.APIError{Code: http.StatusInternalServerError, Message: "Access check failed"})
		}
		if targetIsAdmin {
			return c.JSON(http.StatusForbidden, dto.APIError{Code: http.StatusForbidden, Message: "Only the company admin can log out an admin"})
		}
	}
	current, _ := c.Get("session_id").(string)
	n, err := h.sessions.RevokeAllForUser(c.Request().Context(), target, current, actor, services.SessionReasonAdmin)
	if err != nil {
		return c.JSON(http.StatusInternalServerError, dto.APIError{Code: http.StatusInternalServerError, Message: "Failed to log out user"})
	}
	return c.JSON(http.StatusOK, map[string]interface{}{"revoked": n})
}

// Ticket handles GET /auth/session-ticket (any logged-in web user).
func (h *WebSessionHandler) Ticket(c echo.Context) error {
	userID, _ := c.Get("user_id").(string)
	sessionID, _ := c.Get("session_id").(string)
	if userID == "" || sessionID == "" {
		return c.JSON(http.StatusUnauthorized, dto.APIError{Code: http.StatusUnauthorized, Message: "Authentication required"})
	}
	t, err := h.sessions.IssueTicket(sessionID, userID)
	if err != nil {
		return c.JSON(http.StatusInternalServerError, dto.APIError{Code: http.StatusInternalServerError, Message: "Failed to create ticket"})
	}
	return c.JSON(http.StatusOK, map[string]string{"ticket": t})
}

// Events handles GET /auth/session-events?ticket=… (WebSocket).
func (h *WebSessionHandler) Events(c echo.Context) error {
	sessionID, userID, ok := h.sessions.ConsumeTicket(c.QueryParam("ticket"))
	if !ok {
		return c.JSON(http.StatusUnauthorized, dto.APIError{Code: http.StatusUnauthorized, Message: "Invalid or expired ticket"})
	}
	conn, err := h.upgrader.Upgrade(c.Response(), c.Request(), nil)
	if err != nil {
		return nil // upgrader already wrote the error
	}
	defer conn.Close()

	msgs, unsubscribe := h.sessions.Subscribe(sessionID)
	defer unsubscribe()

	// Revoked between the ticket and the subscribe: tell the tab now.
	if err := h.sessions.Check(c.Request().Context(), sessionID, userID); err == services.ErrSessionInvalid {
		_ = conn.WriteMessage(websocket.TextMessage, []byte(`{"type":"logged_out","reason":"ended"}`))
		return nil
	}

	closed := make(chan struct{})
	conn.SetReadLimit(1024)
	_ = conn.SetReadDeadline(time.Now().Add(70 * time.Second))
	conn.SetPongHandler(func(string) error {
		return conn.SetReadDeadline(time.Now().Add(70 * time.Second))
	})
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
		case msg := <-msgs:
			_ = conn.SetWriteDeadline(time.Now().Add(10 * time.Second))
			_ = conn.WriteMessage(websocket.TextMessage, msg)
			if strings.Contains(string(msg), `"logged_out"`) {
				_ = conn.WriteControl(websocket.CloseMessage,
					websocket.FormatCloseMessage(websocket.CloseNormalClosure, "logged out"),
					time.Now().Add(2*time.Second))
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
