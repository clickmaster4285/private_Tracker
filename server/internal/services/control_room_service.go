package services

import (
	"context"
	"errors"
	"sort"
	"sync"
	"time"

	"github.com/google/uuid"

	"github.com/alpha-ai-tracker/server/internal/models"
	"github.com/alpha-ai-tracker/server/internal/repository"
)

// ControlRoomPermission is the RBAC submodule key that opens the control room.
const ControlRoomPermission = "control-room"

// AccessChecker resolves a web user's role and permission keys server-side.
type AccessChecker struct {
	users *repository.UserRepo
	rbac  *repository.RBACRepo
}

func NewAccessChecker(users *repository.UserRepo, rbac *repository.RBACRepo) *AccessChecker {
	return &AccessChecker{users: users, rbac: rbac}
}

// Check returns the user, whether they are the system admin, and whether they hold any of keys.
func (a *AccessChecker) Check(ctx context.Context, userID string, keys ...string) (*models.User, bool, bool, error) {
	u, err := a.users.GetByID(ctx, userID)
	if err != nil {
		return nil, false, false, err
	}
	if u == nil {
		return nil, false, false, nil
	}
	if u.RoleName == SystemRoleName {
		return u, true, true, nil
	}
	granted, err := a.rbac.PermissionKeysForUser(ctx, userID)
	if err != nil {
		return u, false, false, err
	}
	for _, g := range granted {
		for _, k := range keys {
			if g == k {
				return u, false, true, nil
			}
		}
	}
	return u, false, false, nil
}

// ControlRoomViewer is one person currently inside the control room.
type ControlRoomViewer struct {
	SessionID string    `json:"-"`
	UserID    string    `json:"userId"`
	Name      string    `json:"name"`
	IsAdmin   bool      `json:"isAdmin"`
	JoinedAt  time.Time `json:"joinedAt"`
	lastSeen  time.Time
}

// Control room errors.
var (
	ErrControlRoomForbidden = errors.New("you do not have access to the control room")
	ErrControlRoomFull      = errors.New("control room is full")
)

// ControlRoomKicked is returned by Heartbeat when the session was ended by the server.
type ControlRoomKicked struct{ Reason string }

func (e *ControlRoomKicked) Error() string { return "control room session ended: " + e.Reason }

// Kick reasons sent to the browser.
const (
	KickAdminPriority   = "admin_priority"
	KickOpenedElsewhere = "opened_elsewhere"
	KickExpired         = "expired"
)

// ControlRoomService enforces the viewer limit. State is in memory: the product runs one
// API process (see AGENTS.md Single-Postgres / single-server deploy), and a restart simply
// makes every open control room re-join on its next heartbeat.
type ControlRoomService struct {
	access     *AccessChecker
	maxViewers int
	ttl        time.Duration

	mu       sync.Mutex
	sessions map[string]*ControlRoomViewer
	kicked   map[string]kickRecord
}

type kickRecord struct {
	reason string
	at     time.Time
}

func NewControlRoomService(access *AccessChecker, maxViewers int, ttl time.Duration) *ControlRoomService {
	if maxViewers < 1 {
		maxViewers = 2
	}
	if ttl <= 0 {
		ttl = 30 * time.Second
	}
	return &ControlRoomService{
		access: access, maxViewers: maxViewers, ttl: ttl,
		sessions: map[string]*ControlRoomViewer{}, kicked: map[string]kickRecord{},
	}
}

func (s *ControlRoomService) MaxViewers() int { return s.maxViewers }

// pruneLocked expires sessions that stopped sending heartbeats.
func (s *ControlRoomService) pruneLocked(now time.Time) {
	for id, v := range s.sessions {
		if now.Sub(v.lastSeen) > s.ttl {
			delete(s.sessions, id)
			s.kicked[id] = kickRecord{reason: KickExpired, at: now}
		}
	}
	for id, k := range s.kicked {
		if now.Sub(k.at) > 10*time.Minute {
			delete(s.kicked, id)
		}
	}
}

func (s *ControlRoomService) viewersLocked() []ControlRoomViewer {
	out := make([]ControlRoomViewer, 0, len(s.sessions))
	for _, v := range s.sessions {
		out = append(out, *v)
	}
	sort.Slice(out, func(i, j int) bool { return out[i].JoinedAt.Before(out[j].JoinedAt) })
	return out
}

// Viewers returns who is watching now.
func (s *ControlRoomService) Viewers() []ControlRoomViewer {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.pruneLocked(time.Now())
	return s.viewersLocked()
}

// CanEnter reports whether the user holds the control room permission.
func (s *ControlRoomService) CanEnter(ctx context.Context, userID string) (bool, error) {
	_, _, ok, err := s.access.Check(ctx, userID, ControlRoomPermission)
	return ok, err
}

// Join admits the user. A second tab of the same user replaces the first. When the room is
// full, an admin takes the seat of the non-admin who has watched the longest; anyone else
// gets ErrControlRoomFull.
func (s *ControlRoomService) Join(ctx context.Context, userID string) (string, []ControlRoomViewer, error) {
	u, isAdmin, ok, err := s.access.Check(ctx, userID, ControlRoomPermission)
	if err != nil {
		return "", nil, err
	}
	if u == nil || !ok {
		return "", nil, ErrControlRoomForbidden
	}

	return s.admit(userID, u.Name, isAdmin)
}

// admit applies the seat rules (no permission lookup).
func (s *ControlRoomService) admit(userID, name string, isAdmin bool) (string, []ControlRoomViewer, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	now := time.Now()
	s.pruneLocked(now)

	for id, v := range s.sessions {
		if v.UserID == userID {
			delete(s.sessions, id)
			s.kicked[id] = kickRecord{reason: KickOpenedElsewhere, at: now}
		}
	}
	if len(s.sessions) >= s.maxViewers {
		if !isAdmin {
			return "", s.viewersLocked(), ErrControlRoomFull
		}
		var victim *ControlRoomViewer
		for _, v := range s.sessions {
			if !v.IsAdmin && (victim == nil || v.JoinedAt.Before(victim.JoinedAt)) {
				victim = v
			}
		}
		if victim == nil { // every seat is held by an admin
			return "", s.viewersLocked(), ErrControlRoomFull
		}
		delete(s.sessions, victim.SessionID)
		s.kicked[victim.SessionID] = kickRecord{reason: KickAdminPriority, at: now}
	}

	v := &ControlRoomViewer{SessionID: uuid.NewString(), UserID: userID, Name: name, IsAdmin: isAdmin, JoinedAt: now, lastSeen: now}
	s.sessions[v.SessionID] = v
	return v.SessionID, s.viewersLocked(), nil
}

// Heartbeat keeps a session alive and reports a server-side kick.
func (s *ControlRoomService) Heartbeat(sessionID, userID string) ([]ControlRoomViewer, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	now := time.Now()
	s.pruneLocked(now)
	v, ok := s.sessions[sessionID]
	if !ok || v.UserID != userID {
		reason := KickExpired
		if k, ok := s.kicked[sessionID]; ok {
			reason = k.reason
		}
		return nil, &ControlRoomKicked{Reason: reason}
	}
	v.lastSeen = now
	return s.viewersLocked(), nil
}

// Leave frees the user's seat.
func (s *ControlRoomService) Leave(sessionID, userID string) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if v, ok := s.sessions[sessionID]; ok && v.UserID == userID {
		delete(s.sessions, sessionID)
	}
}

// HasSession reports whether the user currently holds a control room seat.
func (s *ControlRoomService) HasSession(userID string) bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.pruneLocked(time.Now())
	for _, v := range s.sessions {
		if v.UserID == userID {
			return true
		}
	}
	return false
}
