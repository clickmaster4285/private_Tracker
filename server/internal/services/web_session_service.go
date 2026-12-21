package services

import (
	"context"
	"crypto/rand"
	"encoding/hex"
	"encoding/json"
	"errors"
	"log"
	"strings"
	"sync"
	"time"

	"github.com/alpha-ai-tracker/server/internal/repository"
	goredis "github.com/redis/go-redis/v9"
)

// SessionsPermission is the RBAC submodule key for Settings → Active Sessions.
const SessionsPermission = "settings/sessions"

// Revoke reasons stored on web_sessions.revoke_reason and pushed to the browser.
const (
	SessionReasonLogout    = "logout"
	SessionReasonAdmin     = "admin"
	SessionReasonSuspended = "suspended"
	SessionReasonDeleted   = "deleted"
	// Automatic sign-out (Settings → Login Security).
	SessionReasonIdle    = "idle"    // nobody used the console for the set time
	SessionReasonExpired = "expired" // the longest allowed session length was reached
	SessionReasonReset   = "security" // an administrator reset this account's second factor
)

var (
	// ErrSessionInvalid means the session is gone (revoked, expired, user inactive) → 401.
	ErrSessionInvalid = errors.New("session is no longer valid")
	// ErrSessionUnavailable means the check could not run (DB down) → 503, never let through.
	ErrSessionUnavailable = errors.New("session check unavailable")
)

const (
	sessionCachePrefix   = "websess:"
	sessionCacheOKTTL    = 30 * time.Second
	sessionRevokedTTL    = 2 * time.Hour // longer than any cached "ok" and the access JWT
	sessionTouchInterval = time.Minute
	sessionTicketTTL     = 30 * time.Second
)

// WebSessionService owns web-dashboard sessions: creation at login, the per-request
// "is this session still allowed?" check, revocation, and the push channel that logs an
// open browser tab out the moment its session is revoked.
//
// The push channel and tickets are in memory: the product runs one API process (AGENTS.md
// single-server deploy). Revocation itself is in Postgres + Redis, so even without the push
// a revoked browser gets 401 on its next API call.
type WebSessionService struct {
	repo *repository.WebSessionRepo
	rdb  *goredis.Client // nil = no cache, every check reads Postgres
	// limits returns the automatic sign-out rules (0 = off); nil = no automatic sign-out.
	limits func(ctx context.Context) (idle, max time.Duration)

	mu      sync.Mutex
	subs    map[string]map[chan []byte]struct{} // sessionID → open tabs
	tickets map[string]sessionTicket
	touched map[string]time.Time
}

type sessionTicket struct {
	sessionID string
	userID    string
	expires   time.Time
}

func NewWebSessionService(repo *repository.WebSessionRepo, rdb *goredis.Client) *WebSessionService {
	return &WebSessionService{
		repo:    repo,
		rdb:     rdb,
		subs:    map[string]map[chan []byte]struct{}{},
		tickets: map[string]sessionTicket{},
		touched: map[string]time.Time{},
	}
}

// SetLimits wires the automatic sign-out rules.
func (s *WebSessionService) SetLimits(fn func(ctx context.Context) (idle, max time.Duration)) { s.limits = fn }

// MaxLiveSessionsPerUser caps how many concurrent live sessions one account may hold. A
// login beyond the cap auto-revokes that account's oldest sessions, so a shared or scripted
// login can never pile up an unbounded backlog (the live DB once held 43 for one account).
const MaxLiveSessionsPerUser = 10

// Create starts a session at login. twoFactor = a code was checked for this sign-in.
func (s *WebSessionService) Create(ctx context.Context, userID, ip, userAgent string, expiresAt time.Time, twoFactor bool) (string, error) {
	if len(userAgent) > 400 {
		userAgent = userAgent[:400]
	}
	id, err := s.repo.Create(ctx, userID, ip, userAgent, expiresAt, twoFactor)
	if err != nil {
		return "", err
	}
	// Keep only the newest MaxLiveSessionsPerUser sessions for this account (the one just
	// created is the newest, so it always survives). Best-effort: a prune failure must not
	// fail the login.
	if pruned, perr := s.repo.PruneToCap(ctx, userID, MaxLiveSessionsPerUser, "", SessionReasonExpired); perr != nil {
		log.Printf("[sessions] prune-to-cap for user %s: %v", userID, perr)
	} else if len(pruned) > 0 {
		log.Printf("[sessions] user %s exceeded %d sessions; auto-revoked %d oldest", userID, MaxLiveSessionsPerUser, len(pruned))
		s.afterRevoke(ctx, pruned, SessionReasonExpired)
	}
	return id, nil
}

// overLimit returns the sign-out reason when a session passed an automatic limit ("" = fine).
func overLimit(st *repository.WebSessionState, idle, max time.Duration, now time.Time) string {
	if max > 0 && now.Sub(st.CreatedAt) >= max {
		return SessionReasonExpired
	}
	if idle > 0 && now.Sub(st.LastActiveAt) >= idle {
		return SessionReasonIdle
	}
	return ""
}

// SessionClock tells the browser how long this session may still run.
type SessionClock struct {
	IdleMinutes      int `json:"idleMinutes"`      // 0 = no sign-out for inactivity
	IdleSecondsLeft  int `json:"idleSecondsLeft"`  // -1 = no limit
	TotalSecondsLeft int `json:"totalSecondsLeft"` // -1 = no limit
}

// Activity is called by the browser: active = a person used the console since the last
// call. It returns the time left, so every open tab of one session agrees.
func (s *WebSessionService) Activity(ctx context.Context, sessionID string, active bool) (*SessionClock, error) {
	if active {
		if err := s.repo.TouchActive(ctx, sessionID); err != nil {
			return nil, err
		}
	}
	st, err := s.repo.State(ctx, sessionID)
	if err != nil {
		return nil, err
	}
	if st == nil || st.Revoked {
		return nil, ErrSessionInvalid
	}
	out := &SessionClock{IdleSecondsLeft: -1, TotalSecondsLeft: -1}
	if s.limits == nil {
		return out, nil
	}
	idle, max := s.limits(ctx)
	now := time.Now()
	if idle > 0 {
		out.IdleMinutes = int(idle / time.Minute)
		out.IdleSecondsLeft = int(st.LastActiveAt.Add(idle).Sub(now).Seconds())
	}
	if max > 0 {
		out.TotalSecondsLeft = int(st.CreatedAt.Add(max).Sub(now).Seconds())
	}
	return out, nil
}

// Extend keeps a session alive on refresh.
func (s *WebSessionService) Extend(ctx context.Context, sessionID, ip string, expiresAt time.Time) error {
	return s.repo.Extend(ctx, sessionID, ip, expiresAt)
}

// Check verifies the session is live and belongs to userID. Normal path: one Redis GET.
func (s *WebSessionService) Check(ctx context.Context, sessionID, userID string) error {
	if sessionID == "" || userID == "" {
		return ErrSessionInvalid
	}
	key := sessionCachePrefix + sessionID
	if s.rdb != nil {
		v, err := s.rdb.Get(ctx, key).Result()
		switch {
		case err == nil && v == "revoked":
			return ErrSessionInvalid
		case err == nil && v == "ok:"+userID:
			s.touch(sessionID)
			return nil
		case err != nil && !errors.Is(err, goredis.Nil):
			// Redis hiccup: fall through to Postgres.
		}
	}

	st, err := s.repo.State(ctx, sessionID)
	if err != nil {
		log.Printf("[sessions] check %s: %v", sessionID, err)
		return ErrSessionUnavailable
	}
	if st == nil || st.UserID != userID || st.Revoked || st.UserDeleted ||
		st.UserStatus != "active" || !st.ExpiresAt.After(time.Now()) {
		return ErrSessionInvalid
	}
	// Automatic sign-out: end the session for good (list, refresh tokens, open tabs).
	if s.limits != nil {
		idle, max := s.limits(ctx)
		if reason := overLimit(st, idle, max, time.Now()); reason != "" {
			if _, err := s.Revoke(ctx, sessionID, "", reason); err != nil {
				log.Printf("[sessions] auto sign-out %s (%s): %v", sessionID, reason, err)
			}
			return ErrSessionInvalid
		}
	}
	if s.rdb != nil {
		// NX: never overwrite a "revoked" marker written by a concurrent revoke.
		_ = s.rdb.SetNX(ctx, key, "ok:"+userID, sessionCacheOKTTL).Err()
	}
	s.touch(sessionID)
	return nil
}

// touch records activity at most once a minute per session (off the request path).
func (s *WebSessionService) touch(sessionID string) {
	now := time.Now()
	s.mu.Lock()
	last := s.touched[sessionID]
	if now.Sub(last) < sessionTouchInterval {
		s.mu.Unlock()
		return
	}
	s.touched[sessionID] = now
	if len(s.touched) > 10000 {
		for k, t := range s.touched {
			if now.Sub(t) > 10*sessionTouchInterval {
				delete(s.touched, k)
			}
		}
	}
	s.mu.Unlock()
	go func() {
		ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
		defer cancel()
		if err := s.repo.TouchLastSeen(ctx, sessionID); err != nil {
			log.Printf("[sessions] touch %s: %v", sessionID, err)
		}
	}()
}

// Revoke ends one session: Postgres, Redis marker, then push to its open tabs.
func (s *WebSessionService) Revoke(ctx context.Context, sessionID, revokedBy, reason string) (bool, error) {
	userID, err := s.repo.Revoke(ctx, sessionID, revokedBy, reason)
	if err != nil {
		return false, err
	}
	s.afterRevoke(ctx, []string{sessionID}, reason)
	return userID != "", nil
}

// RevokeAllForUser ends every session of a user except exceptID; returns how many.
func (s *WebSessionService) RevokeAllForUser(ctx context.Context, userID, exceptID, revokedBy, reason string) (int, error) {
	ids, err := s.repo.RevokeAllForUser(ctx, userID, exceptID, revokedBy, reason)
	if err != nil {
		return 0, err
	}
	s.afterRevoke(ctx, ids, reason)
	return len(ids), nil
}

func (s *WebSessionService) afterRevoke(ctx context.Context, ids []string, reason string) {
	if s.rdb != nil {
		for _, id := range ids {
			if err := s.rdb.Set(ctx, sessionCachePrefix+id, "revoked", sessionRevokedTTL).Err(); err != nil {
				log.Printf("[sessions] redis revoke marker %s: %v", id, err)
			}
		}
	}
	msg, _ := json.Marshal(map[string]string{"type": "logged_out", "reason": reason})
	s.mu.Lock()
	defer s.mu.Unlock()
	for _, id := range ids {
		delete(s.touched, id)
		for ch := range s.subs[id] {
			select {
			case ch <- msg:
			default:
			}
		}
	}
}

// Get returns one live session (nil when gone).
func (s *WebSessionService) Get(ctx context.Context, sessionID string) (*repository.WebSessionRow, error) {
	return s.repo.Get(ctx, sessionID)
}

// List returns live sessions; onlineOnly restricts to sessions with an open tab.
func (s *WebSessionService) List(ctx context.Context, p repository.WebSessionListParams, onlineOnly bool) ([]repository.WebSessionRow, int, error) {
	if onlineOnly {
		p.OnlyIDs = s.OnlineIDs()
	}
	return s.repo.ListLive(ctx, p)
}

// OnlineIDs returns sessions that have at least one open browser tab right now.
func (s *WebSessionService) OnlineIDs() []string {
	s.mu.Lock()
	defer s.mu.Unlock()
	ids := make([]string, 0, len(s.subs))
	for id, tabs := range s.subs {
		if len(tabs) > 0 {
			ids = append(ids, id)
		}
	}
	return ids
}

// IsOnline reports whether a session has an open tab.
func (s *WebSessionService) IsOnline(sessionID string) bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	return len(s.subs[sessionID]) > 0
}

// IssueTicket returns a one-time, 30 s ticket for the session-events WebSocket (browsers
// do not reliably send the httpOnly cookie on the cross-port WS handshake).
func (s *WebSessionService) IssueTicket(sessionID, userID string) (string, error) {
	buf := make([]byte, 24)
	if _, err := rand.Read(buf); err != nil {
		return "", err
	}
	t := hex.EncodeToString(buf)
	now := time.Now()
	s.mu.Lock()
	defer s.mu.Unlock()
	for k, v := range s.tickets {
		if now.After(v.expires) {
			delete(s.tickets, k)
		}
	}
	s.tickets[t] = sessionTicket{sessionID: sessionID, userID: userID, expires: now.Add(sessionTicketTTL)}
	return t, nil
}

// ConsumeTicket redeems a ticket once.
func (s *WebSessionService) ConsumeTicket(ticket string) (sessionID, userID string, ok bool) {
	ticket = strings.TrimSpace(ticket)
	s.mu.Lock()
	defer s.mu.Unlock()
	t, found := s.tickets[ticket]
	delete(s.tickets, ticket)
	if !found || time.Now().After(t.expires) {
		return "", "", false
	}
	return t.sessionID, t.userID, true
}

// Subscribe registers an open tab for a session; call the returned func on disconnect.
func (s *WebSessionService) Subscribe(sessionID string) (<-chan []byte, func()) {
	ch := make(chan []byte, 4)
	s.mu.Lock()
	if s.subs[sessionID] == nil {
		s.subs[sessionID] = map[chan []byte]struct{}{}
	}
	s.subs[sessionID][ch] = struct{}{}
	s.mu.Unlock()
	return ch, func() {
		s.mu.Lock()
		delete(s.subs[sessionID], ch)
		if len(s.subs[sessionID]) == 0 {
			delete(s.subs, sessionID)
		}
		s.mu.Unlock()
	}
}
