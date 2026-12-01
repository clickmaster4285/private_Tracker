package ws

import (
	"context"
	"log"
	"sync"
	"sync/atomic"
	"time"
)

// PresenceBackend optionally mirrors online state to Redis for multi-instance reads.
type PresenceBackend interface {
	SetPresence(ctx context.Context, empID, instanceID string) error
	TouchPresence(ctx context.Context, empID, instanceID string) error
	ClearPresence(ctx context.Context, empID, instanceID string) error
	IsPresent(ctx context.Context, empID string) (bool, error)
}

// Config holds caps for the in-memory presence / control-channel hub.
type Config struct {
	Enabled        bool
	MaxConnections int
	InstanceID     string
}

// ConnMeta is the lightweight per-employee presence record (no DB).
type ConnMeta struct {
	Gen         uint64
	EmployeeID  string
	ConnectedAt time.Time
	Platform    string
	Version     string
}

// Hub tracks long-lived control WebSocket connections (one per employee).
// Independent of the live-stream frame hub — no watchers, no JPEG state.
// When a PresenceBackend is attached, IsConnected also consults Redis so
// another instance's /live-stream/employees sees Online correctly.
type Hub struct {
	onPresence func(empID string, online bool)
	cfg     Config
	mu      sync.RWMutex
	conns   map[string]*ConnMeta
	nextGen atomic.Uint64
	backend PresenceBackend

	// policySubs: one wake channel per live socket (keyed by connection generation).
	// BroadcastPolicyChanged pokes all of them so each PC pulls the new DLP policy now.
	policyMu   sync.Mutex
	policySubs map[uint64]chan struct{}
}

// NewHub constructs a presence hub. MaxConnections <= 0 defaults to 10_000.
func NewHub(cfg Config) *Hub {
	if cfg.MaxConnections <= 0 {
		cfg.MaxConnections = 10_000
	}
	return &Hub{
		cfg:        cfg,
		conns:      make(map[string]*ConnMeta),
		policySubs: make(map[uint64]chan struct{}),
	}
}

// SetBackend attaches an optional Redis presence mirror (nil = local-only).
// SetPresenceListener is called (outside the hub lock) whenever a PC's control socket
// connects or disconnects, so the web dashboard can show online/offline at once.
func (h *Hub) SetPresenceListener(fn func(empID string, online bool)) {
	h.mu.Lock()
	h.onPresence = fn
	h.mu.Unlock()
}

func (h *Hub) SetBackend(b PresenceBackend) {
	h.backend = b
}

// InstanceID returns this process's cluster identity.
func (h *Hub) InstanceID() string { return h.cfg.InstanceID }

// Config returns a copy of the hub config.
func (h *Hub) Config() Config { return h.cfg }

// Register inserts or replaces the connection for empID and returns a generation
// token. Unregister must pass the same token so a stale reconnect cannot wipe a
// newer socket. Returns ok=false when disabled or at capacity (and empID is new).
func (h *Hub) Register(empID string) (gen uint64, ok bool) {
	if !h.cfg.Enabled || empID == "" {
		return 0, false
	}
	// Deferred before the unlock below, so it runs AFTER h.mu is released.
	var notify func(string, bool)
	defer func() {
		if notify != nil {
			notify(empID, true)
		}
	}()
	h.mu.Lock()
	defer h.mu.Unlock()
	if _, exists := h.conns[empID]; !exists && len(h.conns) >= h.cfg.MaxConnections {
		return 0, false
	}
	gen = h.nextGen.Add(1)
	h.conns[empID] = &ConnMeta{
		Gen:         gen,
		EmployeeID:  empID,
		ConnectedAt: time.Now().UTC(),
	}
	notify = h.onPresence
	if h.backend != nil && h.cfg.InstanceID != "" {
		ctx, cancel := context.WithTimeout(context.Background(), 2*time.Second)
		defer cancel()
		if err := h.backend.SetPresence(ctx, empID, h.cfg.InstanceID); err != nil {
			log.Printf("[ws] SetPresence employee=%s: %v", empID, err)
		}
	}
	return gen, true
}

// Touch refreshes Redis presence TTL for a live socket (call on ping/pong).
func (h *Hub) Touch(empID string, gen uint64) {
	h.mu.RLock()
	meta, ok := h.conns[empID]
	match := ok && meta.Gen == gen
	h.mu.RUnlock()
	if !match || h.backend == nil || h.cfg.InstanceID == "" {
		return
	}
	ctx, cancel := context.WithTimeout(context.Background(), 2*time.Second)
	defer cancel()
	if err := h.backend.TouchPresence(ctx, empID, h.cfg.InstanceID); err != nil {
		log.Printf("[ws] TouchPresence employee=%s: %v", empID, err)
	}
}

// SetHello stores optional hello metadata from the client (generation-scoped).
func (h *Hub) SetHello(empID string, gen uint64, platform, version string) {
	h.mu.Lock()
	defer h.mu.Unlock()
	if meta, ok := h.conns[empID]; ok && meta.Gen == gen {
		meta.Platform = platform
		meta.Version = version
	}
}

// Unregister removes the connection for empID only when gen still matches.
func (h *Hub) Unregister(empID string, gen uint64) {
	h.mu.Lock()
	meta, ok := h.conns[empID]
	if ok && meta.Gen == gen {
		delete(h.conns, empID)
	} else {
		ok = false
	}
	fn := h.onPresence
	h.mu.Unlock()
	if ok && fn != nil {
		fn(empID, false)
	}
	if !ok || h.backend == nil || h.cfg.InstanceID == "" {
		return
	}
	ctx, cancel := context.WithTimeout(context.Background(), 2*time.Second)
	defer cancel()
	if err := h.backend.ClearPresence(ctx, empID, h.cfg.InstanceID); err != nil {
		log.Printf("[ws] ClearPresence employee=%s: %v", empID, err)
	}
}

// IsConnected reports whether empID currently holds a control socket on this
// instance, or (when a backend is set) on any instance via Redis.
func (h *Hub) IsConnected(empID string) bool {
	h.mu.RLock()
	_, local := h.conns[empID]
	h.mu.RUnlock()
	if local {
		return true
	}
	if h.backend == nil {
		return false
	}
	ctx, cancel := context.WithTimeout(context.Background(), 2*time.Second)
	defer cancel()
	ok, err := h.backend.IsPresent(ctx, empID)
	if err != nil {
		log.Printf("[ws] IsPresent employee=%s: %v", empID, err)
		return false
	}
	return ok
}

// Count returns the number of live control connections on THIS instance.
func (h *Hub) Count() int {
	h.mu.RLock()
	defer h.mu.RUnlock()
	return len(h.conns)
}

// Close clears the registry (server shutdown).
func (h *Hub) Close() {
	h.mu.Lock()
	ids := make([]string, 0, len(h.conns))
	for id := range h.conns {
		ids = append(ids, id)
	}
	h.conns = make(map[string]*ConnMeta)
	instanceID := h.cfg.InstanceID
	backend := h.backend
	h.mu.Unlock()

	if backend != nil && instanceID != "" {
		ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
		defer cancel()
		for _, id := range ids {
			_ = backend.ClearPresence(ctx, id, instanceID)
		}
	}
}

// SubscribePolicy returns a channel that receives a value whenever a new DLP policy is
// published, plus a cancel func the socket must call on close. The channel is buffered
// (size 1) so bursts of publishes collapse into a single "policy_changed" push.
func (h *Hub) SubscribePolicy(gen uint64) (<-chan struct{}, func()) {
	ch := make(chan struct{}, 1)
	h.policyMu.Lock()
	h.policySubs[gen] = ch
	h.policyMu.Unlock()
	return ch, func() {
		h.policyMu.Lock()
		delete(h.policySubs, gen)
		h.policyMu.Unlock()
	}
}

// BroadcastPolicyChanged wakes every connected socket on this instance (non-blocking).
// Returns how many sockets were notified. PCs that are offline simply pull on their
// normal ALPHA_DLP_POLICY_POLL_SEC timer when they come back.
func (h *Hub) BroadcastPolicyChanged() int {
	h.policyMu.Lock()
	defer h.policyMu.Unlock()
	n := 0
	for _, ch := range h.policySubs {
		select {
		case ch <- struct{}{}:
			n++
		default: // a push is already queued for this socket
		}
	}
	return n
}

// NotifyEmployee wakes only that employee's live socket on this instance (the socket then
// writes "policy_changed", which the tracker forwards to the DLP service). Used by camera
// attendance: the PC re-checks its camera gate the moment a camera sees the employee.
// Returns 1 when a socket was poked, 0 when the employee is not connected here.
func (h *Hub) NotifyEmployee(empID string) int {
	h.mu.RLock()
	meta, ok := h.conns[empID]
	var gen uint64
	if ok && meta != nil {
		gen = meta.Gen
	}
	h.mu.RUnlock()
	if !ok {
		return 0
	}
	h.policyMu.Lock()
	defer h.policyMu.Unlock()
	ch, ok := h.policySubs[gen]
	if !ok {
		return 0
	}
	select {
	case ch <- struct{}{}:
	default: // a push is already queued
	}
	return 1
}
