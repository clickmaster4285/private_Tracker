package handlers

// Real-time push for the web PCs page (WebSocket).
//
//   GET /api/v1/machines/events-ticket  (JWT)      → {ticket}  one-time, valid 30 s
//   GET /api/v1/machines/events?ticket=…  (WS)     → {"type":"machine_changed","machineId":…}
//
// Sent whenever a PC registers, reports a change (accounts created/removed, hardware,
// admin status, password applied), comes back online, or an admin changes something.
// The page re-reads /machines on each message — no polling needed.

import (
	"crypto/rand"
	"encoding/hex"
	"encoding/json"
	"log"
	"net/http"
	"os"
	"strings"
	"sync"
	"time"

	"github.com/gorilla/websocket"
	"github.com/labstack/echo/v4"
)

type machineEvents struct {
	mu       sync.Mutex
	subs     map[chan []byte]struct{}
	tickets  map[string]time.Time
	origins  map[string]bool
	upgrader websocket.Upgrader
}

func newMachineEvents() *machineEvents {
	ev := &machineEvents{
		subs:    map[chan []byte]struct{}{},
		tickets: map[string]time.Time{},
		origins: map[string]bool{},
	}
	for _, o := range strings.Split(os.Getenv("CORS_ALLOWED_ORIGINS"), ",") {
		if o = strings.TrimSpace(o); o != "" {
			ev.origins[o] = true
		}
	}
	ev.upgrader = websocket.Upgrader{
		ReadBufferSize:  1024,
		WriteBufferSize: 1024,
		CheckOrigin: func(r *http.Request) bool {
			origin := r.Header.Get("Origin")
			if origin == "" || ev.origins[origin] {
				return true
			}
			log.Printf("[machines-ws] rejected origin %q (add it to CORS_ALLOWED_ORIGINS)", origin)
			return false
		},
	}
	return ev
}

// broadcast tells every open PCs page that one PC changed (never blocks).
func (ev *machineEvents) broadcast(machineID string) {
	msg, _ := json.Marshal(map[string]string{"type": "machine_changed", "machineId": machineID})
	ev.mu.Lock()
	defer ev.mu.Unlock()
	for ch := range ev.subs {
		select {
		case ch <- msg:
		default: // slow page: it re-reads everything on the next message anyway
		}
	}
}

// EventsTicket handles GET /api/v1/machines/events-ticket (JWT).
func (h *MachineHandler) EventsTicket(c echo.Context) error {
	buf := make([]byte, 24)
	if _, err := rand.Read(buf); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to create ticket")
	}
	t := hex.EncodeToString(buf)
	ev := h.events
	ev.mu.Lock()
	now := time.Now()
	for k, exp := range ev.tickets {
		if now.After(exp) {
			delete(ev.tickets, k)
		}
	}
	ev.tickets[t] = now.Add(30 * time.Second)
	ev.mu.Unlock()
	return c.JSON(http.StatusOK, map[string]string{"ticket": t})
}

// Events handles GET /api/v1/machines/events?ticket=… (WebSocket).
func (h *MachineHandler) Events(c echo.Context) error {
	ev := h.events
	t := c.QueryParam("ticket")
	ev.mu.Lock()
	exp, ok := ev.tickets[t]
	delete(ev.tickets, t)
	ev.mu.Unlock()
	if t == "" || !ok || time.Now().After(exp) {
		return apiErr(c, http.StatusUnauthorized, "Invalid or expired ticket")
	}

	conn, err := ev.upgrader.Upgrade(c.Response(), c.Request(), nil)
	if err != nil {
		return nil // upgrader already wrote the error
	}
	defer conn.Close()

	ch := make(chan []byte, 16)
	ev.mu.Lock()
	ev.subs[ch] = struct{}{}
	ev.mu.Unlock()
	defer func() {
		ev.mu.Lock()
		delete(ev.subs, ch)
		ev.mu.Unlock()
	}()

	// Reader: detects the page closing (and answers pongs).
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
