package services

import (
	"context"
	"crypto/rand"
	"crypto/sha256"
	"encoding/base32"
	"encoding/hex"
	"errors"
	"fmt"
	"log"
	"net/http"
	"net/netip"
	"strings"
	"sync"
	"time"

	"github.com/alpha-ai-tracker/server/internal/clientip"
	"github.com/alpha-ai-tracker/server/internal/facecrypto"
	"github.com/alpha-ai-tracker/server/internal/repository"
	"github.com/alpha-ai-tracker/server/internal/totp"
)

// LoginSecurityPermission is the RBAC submodule key for Settings → Login Security.
const LoginSecurityPermission = "settings/security"

// Results written to the sign-in log.
const (
	LoginOK             = "ok"
	LoginOKTwoFactor    = "ok_2fa"
	LoginOKRecovery     = "ok_recovery"
	LoginBadPassword    = "bad_password"
	LoginBadCode        = "bad_code"
	LoginLocked         = "locked"
	LoginBlockedNetwork = "blocked_network"
	LoginUnknownUser    = "unknown_user"
	LoginSuspended      = "suspended"
	LoginTwoFactorOn    = "twofa_enabled"
	LoginTwoFactorOff   = "twofa_disabled"
	LoginTwoFactorReset = "twofa_reset"
	LoginCodesRenewed   = "recovery_codes_renewed"
	LoginUnlocked       = "unlocked"
	LoginSettingsSaved  = "settings_changed"
)

var (
	// ErrNetworkNotAllowed: "console only" is on and this PC is not in the list → 403.
	ErrNetworkNotAllowed = errors.New("Sign-in to the console is allowed only from approved PCs. This PC is not on the list.")
	// ErrBadCode: wrong / expired / already used code → 401.
	ErrBadCode = errors.New("That code is not correct. Enter the 6-digit code your authenticator app shows now.")
	// ErrChallengeExpired: the second step took too long or had too many wrong tries → 401.
	ErrChallengeExpired = errors.New("This sign-in took too long. Enter your e-mail and password again.")
	// ErrSecurityUnavailable: the rules could not be read (database down) → 503, never let through.
	ErrSecurityUnavailable = errors.New("Sign-in rules are unavailable, try again")
)

// AccountLockedError is returned while an account is locked after wrong attempts → 429.
type AccountLockedError struct{ Until time.Time }

func (e *AccountLockedError) Error() string {
	mins := int(time.Until(e.Until).Minutes()) + 1
	if mins < 1 {
		mins = 1
	}
	return fmt.Sprintf("Too many wrong attempts. This account is locked for %d more minute(s).", mins)
}

// SettingsError is a refused settings change with a message for the administrator → 400.
type SettingsError struct{ Msg string }

func (e *SettingsError) Error() string { return e.Msg }

const (
	challengeTTL         = 5 * time.Minute
	challengeMaxAttempts = 5
	setupTTL             = 10 * time.Minute
	recoveryCodeCount    = 10
	settingsCacheTTL     = 10 * time.Second
)

// LoginSecurityOptions are the parts that come from the server's .env.
type LoginSecurityOptions struct {
	Key            string // seals authenticator secrets (LOGIN_2FA_KEY, else JWT_SECRET)
	Issuer         string // name shown in the phone app
	SkewSteps      int    // 30-second steps accepted either side of now (clock difference)
	TrustedProxies string // extra proxies whose X-Forwarded-For is believed
	ConsoleOnlyOff bool   // emergency: ignore the allowed-PC list
}

// LoginSecurityService holds the sign-in rules of the web console.
//
// The second-step tickets and unfinished set-ups live in memory: the product runs one API
// process (AGENTS.md). A restart only means a half-finished sign-in starts again.
type LoginSecurityService struct {
	repo           *repository.LoginSecurityRepo
	key            []byte
	issuer         string
	skew           int
	resolver       *clientip.Resolver
	consoleOnlyOff bool
	now            func() time.Time

	mu         sync.Mutex
	settings   *repository.LoginSecuritySettings
	nets       []netip.Prefix
	loadedAt   time.Time
	challenges map[string]*loginChallenge
	setups     map[string]pendingSetup // user id → secret not yet proved
}

type loginChallenge struct {
	userID   string
	email    string
	setup    bool
	secret   string // set-up only: the secret the user is proving
	expires  time.Time
	attempts int
}

type pendingSetup struct {
	secret  string
	expires time.Time
}

func NewLoginSecurityService(repo *repository.LoginSecurityRepo, opt LoginSecurityOptions) (*LoginSecurityService, error) {
	key, err := facecrypto.KeyFromSecret(opt.Key)
	if err != nil {
		return nil, fmt.Errorf("login security key: %w", err)
	}
	resolver, err := clientip.New(opt.TrustedProxies)
	if err != nil {
		return nil, err
	}
	if opt.SkewSteps < 0 || opt.SkewSteps > 10 {
		opt.SkewSteps = 1
	}
	if strings.TrimSpace(opt.Issuer) == "" {
		opt.Issuer = "Alpha Console"
	}
	return &LoginSecurityService{
		repo: repo, key: key, issuer: strings.TrimSpace(opt.Issuer), skew: opt.SkewSteps,
		resolver: resolver, consoleOnlyOff: opt.ConsoleOnlyOff, now: time.Now,
		challenges: map[string]*loginChallenge{}, setups: map[string]pendingSetup{},
	}, nil
}

// ── Settings ────────────────────────────────────────────────────────────────

// Settings returns the current rules (cached a few seconds). When the database cannot be
// read the last known rules stay in force; with none ever read it returns an error.
func (s *LoginSecurityService) Settings(ctx context.Context) (*repository.LoginSecuritySettings, error) {
	s.mu.Lock()
	cached, fresh := s.settings, s.now().Sub(s.loadedAt) < settingsCacheTTL
	s.mu.Unlock()
	if cached != nil && fresh {
		return cached, nil
	}
	loaded, err := s.repo.GetSettings(ctx)
	if err != nil {
		log.Printf("[login-security] settings: %v", err)
		if cached != nil {
			return cached, nil
		}
		return nil, ErrSecurityUnavailable
	}
	s.store(loaded)
	return loaded, nil
}

func (s *LoginSecurityService) store(st *repository.LoginSecuritySettings) {
	nets := make([]netip.Prefix, 0, len(st.Networks))
	for _, n := range st.Networks {
		if p, err := clientip.ParseNetwork(n.Network); err == nil {
			nets = append(nets, p)
		}
	}
	s.mu.Lock()
	s.settings, s.nets, s.loadedAt = st, nets, s.now()
	s.mu.Unlock()
}

// SessionLimits returns the automatic sign-out rules (0 = that rule is off).
func (s *LoginSecurityService) SessionLimits(ctx context.Context) (idle, max time.Duration) {
	st, err := s.Settings(ctx)
	if err != nil {
		return 0, 0
	}
	return time.Duration(st.IdleMinutes) * time.Minute, time.Duration(st.MaxSessionHours) * time.Hour
}

// ClientAddr is the PC a request really comes from ("" when it cannot be read).
func (s *LoginSecurityService) ClientAddr(r *http.Request) string {
	if a := s.resolver.FromRequest(r); a.IsValid() {
		return a.String()
	}
	return ""
}

// IsServerItself reports whether the request comes from the server's own keyboard / browser.
func (s *LoginSecurityService) IsServerItself(r *http.Request) bool {
	return s.resolver.IsLocal(s.resolver.FromRequest(r))
}

// CheckNetwork refuses a request from a PC outside the allowed list while "console only"
// is on. The server itself is always allowed, so a wrong list can be repaired there.
func (s *LoginSecurityService) CheckNetwork(ctx context.Context, r *http.Request) error {
	st, err := s.Settings(ctx)
	if err != nil {
		return err
	}
	if !st.ConsoleOnly || s.consoleOnlyOff {
		return nil
	}
	addr := s.resolver.FromRequest(r)
	if s.resolver.IsLocal(addr) {
		return nil
	}
	s.mu.Lock()
	nets := s.nets
	s.mu.Unlock()
	if clientip.InAny(addr, nets) {
		return nil
	}
	return ErrNetworkNotAllowed
}

// SaveSettings validates and stores new rules. actorAddr / actorLocal describe the PC of
// the administrator who is saving, so a change that would lock that person out is refused.
func (s *LoginSecurityService) SaveSettings(ctx context.Context, in *repository.LoginSecuritySettings, actorID, actorAddr string, actorLocal bool) (*repository.LoginSecuritySettings, error) {
	if in.IdleMinutes != 0 && (in.IdleMinutes < 2 || in.IdleMinutes > 1440) {
		return nil, &SettingsError{"Sign out after no activity: 2 to 1440 minutes, or 0 for never."}
	}
	if in.MaxSessionHours < 0 || in.MaxSessionHours > 720 {
		return nil, &SettingsError{"Longest session: 1 to 720 hours, or 0 for no limit."}
	}
	if in.MaxFailedLogins != 0 && (in.MaxFailedLogins < 3 || in.MaxFailedLogins > 50) {
		return nil, &SettingsError{"Wrong attempts before a lock: 3 to 50, or 0 for never."}
	}
	if in.LockoutMinutes < 1 || in.LockoutMinutes > 1440 {
		return nil, &SettingsError{"Lock time: 1 to 1440 minutes."}
	}
	if len(in.Networks) > 500 {
		return nil, &SettingsError{"At most 500 allowed PCs / networks."}
	}
	seen := map[string]bool{}
	clean := make([]repository.AllowedNetwork, 0, len(in.Networks))
	var nets []netip.Prefix
	for _, n := range in.Networks {
		raw := strings.TrimSpace(n.Network)
		if raw == "" {
			continue
		}
		p, err := clientip.ParseNetwork(raw)
		if err != nil {
			return nil, &SettingsError{fmt.Sprintf("%q is not an address. Use a PC address like 10.60.10.21 or a network like 10.60.10.0/24.", raw)}
		}
		if p.Bits() == 0 {
			return nil, &SettingsError{fmt.Sprintf("%q means every PC in the world. Switch \"console only\" off instead.", raw)}
		}
		text := p.String()
		if p.IsSingleIP() {
			text = p.Addr().String()
		}
		if seen[text] {
			continue
		}
		seen[text] = true
		label := strings.TrimSpace(n.Label)
		if len(label) > 80 {
			label = label[:80]
		}
		clean = append(clean, repository.AllowedNetwork{Network: text, Label: label})
		nets = append(nets, p)
	}
	in.Networks = clean

	if in.ConsoleOnly {
		if len(clean) == 0 {
			return nil, &SettingsError{"Add at least one PC before switching \"console only\" on."}
		}
		addr, err := netip.ParseAddr(actorAddr)
		if !actorLocal && (err != nil || !clientip.InAny(addr, nets)) {
			return nil, &SettingsError{fmt.Sprintf("The PC you are using now (%s) is not in the list — saving would lock you out. Add it first.", actorAddr)}
		}
	}
	if in.RequireTwoFactor {
		row, err := s.repo.GetTwoFactor(ctx, actorID)
		if err != nil {
			return nil, err
		}
		if row == nil {
			return nil, &SettingsError{"Set up the authenticator app for your own account first (Settings → Profile). That proves the codes work with this server's clock before everybody needs one."}
		}
	}
	if err := s.repo.SaveSettings(ctx, in, actorID); err != nil {
		return nil, err
	}
	saved, err := s.repo.GetSettings(ctx)
	if err != nil {
		return nil, err
	}
	s.store(saved)
	return saved, nil
}

// ── Sign-in log ─────────────────────────────────────────────────────────────

// Log writes one line to the sign-in log; a failed write never blocks a sign-in.
func (s *LoginSecurityService) Log(ctx context.Context, userID, email, addr, userAgent, result, detail string) {
	if err := s.repo.AddEvent(ctx, userID, email, addr, userAgent, result, detail); err != nil {
		log.Printf("[login-security] log %s %s: %v", result, email, err)
	}
}

// StartPrune removes log lines older than a year, once a day.
func (s *LoginSecurityService) StartPrune(ctx context.Context) {
	go func() {
		t := time.NewTicker(24 * time.Hour)
		defer t.Stop()
		for {
			c, cancel := context.WithTimeout(ctx, time.Minute)
			if n, err := s.repo.PruneEvents(c, 365); err != nil {
				log.Printf("[login-security] prune: %v", err)
			} else if n > 0 {
				log.Printf("[login-security] removed %d sign-in log line(s) older than a year", n)
			}
			cancel()
			select {
			case <-ctx.Done():
				return
			case <-t.C:
			}
		}
	}()
}

func (s *LoginSecurityService) ListEvents(ctx context.Context, search string, failedOnly bool, page, perPage int) ([]repository.LoginEvent, int, error) {
	return s.repo.ListEvents(ctx, search, failedOnly, page, perPage)
}

func (s *LoginSecurityService) ListAccounts(ctx context.Context, search string, page, perPage int) ([]repository.LoginAccount, int, int, error) {
	return s.repo.ListAccounts(ctx, search, page, perPage)
}

// ── Wrong attempts ──────────────────────────────────────────────────────────

// CheckLock returns an AccountLockedError while the account is locked. A sign-in at the
// server itself is never locked out, so somebody guessing passwords from the network
// cannot keep the administrator out of their own server.
func (s *LoginSecurityService) CheckLock(ctx context.Context, userID string, fromServer bool) error {
	if fromServer {
		return nil
	}
	until, err := s.repo.LockedUntil(ctx, userID)
	if err != nil {
		log.Printf("[login-security] lock check %s: %v", userID, err)
		return ErrSecurityUnavailable
	}
	if until != nil {
		return &AccountLockedError{Until: *until}
	}
	return nil
}

// Failure counts a wrong password / code; it returns an AccountLockedError when this
// attempt locked the account.
func (s *LoginSecurityService) Failure(ctx context.Context, userID string) error {
	st, err := s.Settings(ctx)
	if err != nil {
		return nil
	}
	until, err := s.repo.RegisterFailure(ctx, userID, st.MaxFailedLogins, st.LockoutMinutes)
	if err != nil {
		log.Printf("[login-security] count failure %s: %v", userID, err)
		return nil
	}
	if until != nil {
		return &AccountLockedError{Until: *until}
	}
	return nil
}

// Success clears the wrong-attempt counter.
func (s *LoginSecurityService) Success(ctx context.Context, userID string) {
	if err := s.repo.ClearFailures(ctx, userID); err != nil {
		log.Printf("[login-security] clear failures %s: %v", userID, err)
	}
}

// Unlock ends a lock early (administrator action).
func (s *LoginSecurityService) Unlock(ctx context.Context, userID string) error {
	return s.repo.ClearFailures(ctx, userID)
}

// ── Second factor: codes ────────────────────────────────────────────────────

func randomToken(n int) (string, error) {
	buf := make([]byte, n)
	if _, err := rand.Read(buf); err != nil {
		return "", err
	}
	return hex.EncodeToString(buf), nil
}

// normalizeRecovery turns what the user typed into the stored form ("AB12C-DE34F" → "ab12cde34f").
func normalizeRecovery(code string) string {
	var b strings.Builder
	for _, r := range strings.ToLower(code) {
		if (r >= 'a' && r <= 'z') || (r >= '0' && r <= '9') {
			b.WriteRune(r)
		}
	}
	return b.String()
}

func hashRecovery(userID, code string) string {
	sum := sha256.Sum256([]byte(userID + "|" + normalizeRecovery(code)))
	return hex.EncodeToString(sum[:])
}

// newRecoveryCodes returns the codes to show once ("ab12c-de34f") and their hashes.
func newRecoveryCodes(userID string) (shown, hashes []string, err error) {
	enc := base32.StdEncoding.WithPadding(base32.NoPadding)
	for i := 0; i < recoveryCodeCount; i++ {
		buf := make([]byte, 10)
		if _, err := rand.Read(buf); err != nil {
			return nil, nil, err
		}
		raw := strings.ToLower(enc.EncodeToString(buf))[:10]
		shown = append(shown, raw[:5]+"-"+raw[5:])
		hashes = append(hashes, hashRecovery(userID, raw))
	}
	return shown, hashes, nil
}

func (s *LoginSecurityService) openSecret(row *repository.TwoFactorRow) (string, error) {
	plain, err := facecrypto.Decrypt(s.key, row.SecretEnc, row.SecretNonce)
	if err != nil {
		return "", fmt.Errorf("the stored authenticator secret cannot be opened (was LOGIN_2FA_KEY / JWT_SECRET changed?): %w", err)
	}
	return string(plain), nil
}

// HasTwoFactor reports whether the user has a second factor.
func (s *LoginSecurityService) HasTwoFactor(ctx context.Context, userID string) (bool, error) {
	row, err := s.repo.GetTwoFactor(ctx, userID)
	return row != nil, err
}

// verifyCode accepts the authenticator's current 6-digit code (each code once) or an
// unused recovery code. It returns "totp" or "recovery".
func (s *LoginSecurityService) verifyCode(ctx context.Context, userID, code string) (string, error) {
	row, err := s.repo.GetTwoFactor(ctx, userID)
	if err != nil {
		return "", err
	}
	if row == nil {
		return "", ErrBadCode
	}
	if digits := totp.CleanCode(code); len(digits) == totp.Digits && len(normalizeRecovery(code)) == totp.Digits {
		secret, err := s.openSecret(row)
		if err != nil {
			return "", err
		}
		step, ok := totp.Verify(secret, digits, s.now(), s.skew, row.LastStep)
		if !ok {
			return "", ErrBadCode
		}
		fresh, err := s.repo.AdvanceStep(ctx, userID, step)
		if err != nil {
			return "", err
		}
		if !fresh {
			return "", ErrBadCode
		}
		return "totp", nil
	}
	if len(normalizeRecovery(code)) != 10 {
		return "", ErrBadCode
	}
	used, err := s.repo.UseRecoveryCode(ctx, userID, hashRecovery(userID, code))
	if err != nil {
		return "", err
	}
	if !used {
		return "", ErrBadCode
	}
	return "recovery", nil
}

// TwoFactorSetup is what the user needs to add the account to a phone app.
type TwoFactorSetup struct {
	Secret     string    `json:"secret"`
	URL        string    `json:"url"` // otpauth:// link, shown as a QR code
	ServerTime time.Time `json:"serverTime"`
}

func (s *LoginSecurityService) newSetup(email string) (*TwoFactorSetup, error) {
	secret, err := totp.NewSecret()
	if err != nil {
		return nil, err
	}
	return &TwoFactorSetup{Secret: secret, URL: totp.URL(s.issuer, email, secret), ServerTime: s.now().UTC()}, nil
}

// enable proves the code against the new secret, then stores it with fresh recovery codes.
func (s *LoginSecurityService) enable(ctx context.Context, userID, secret, code string) ([]string, error) {
	step, ok := totp.Verify(secret, code, s.now(), s.skew, 0)
	if !ok {
		return nil, ErrBadCode
	}
	enc, nonce, err := facecrypto.Encrypt(s.key, []byte(secret))
	if err != nil {
		return nil, err
	}
	shown, hashes, err := newRecoveryCodes(userID)
	if err != nil {
		return nil, err
	}
	if err := s.repo.EnableTwoFactor(ctx, userID, enc, nonce, step, hashes); err != nil {
		return nil, err
	}
	return shown, nil
}

// ── Second factor: the second step of a sign-in ─────────────────────────────

// LoginChallenge is returned by the password step when a code is still needed.
type LoginChallenge struct {
	// Mode: "code" = enter the code from the app; "setup" = the rules demand a second
	// factor and this account has none, so it is set up now.
	Mode      string          `json:"twoFactor"`
	Challenge string          `json:"challenge"`
	Setup     *TwoFactorSetup `json:"setup,omitempty"`
	ExpiresIn int             `json:"expiresInSeconds"`
}

// SecondStep decides what must follow a correct password: nil = nothing, sign in now.
func (s *LoginSecurityService) SecondStep(ctx context.Context, userID, email string) (*LoginChallenge, error) {
	has, err := s.HasTwoFactor(ctx, userID)
	if err != nil {
		return nil, err
	}
	st, err := s.Settings(ctx)
	if err != nil {
		return nil, err
	}
	if !has && !st.RequireTwoFactor {
		return nil, nil
	}
	token, err := randomToken(24)
	if err != nil {
		return nil, err
	}
	ch := &loginChallenge{userID: userID, email: email, expires: s.now().Add(challengeTTL)}
	out := &LoginChallenge{Mode: "code", Challenge: token, ExpiresIn: int(challengeTTL.Seconds())}
	if !has {
		setup, err := s.newSetup(email)
		if err != nil {
			return nil, err
		}
		ch.setup, ch.secret = true, setup.Secret
		out.Mode, out.Setup = "setup", setup
	}
	s.mu.Lock()
	now := s.now()
	for k, v := range s.challenges {
		if now.After(v.expires) {
			delete(s.challenges, k)
		}
	}
	s.challenges[token] = ch
	s.mu.Unlock()
	return out, nil
}

// SecondStepResult is a passed second step.
type SecondStepResult struct {
	UserID        string
	Email         string
	Method        string   // totp | recovery | setup
	RecoveryCodes []string // set-up only: shown once
}

// ChallengeOwner returns whose sign-in a ticket belongs to ("" = unknown / expired).
func (s *LoginSecurityService) ChallengeOwner(token string) (userID, email string) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if ch := s.challenges[strings.TrimSpace(token)]; ch != nil && s.now().Before(ch.expires) {
		return ch.userID, ch.email
	}
	return "", ""
}

// CompleteSecondStep checks the code for a ticket. A ticket allows a few tries and is
// spent on success.
func (s *LoginSecurityService) CompleteSecondStep(ctx context.Context, token, code string) (*SecondStepResult, error) {
	token = strings.TrimSpace(token)
	s.mu.Lock()
	ch := s.challenges[token]
	if ch == nil || s.now().After(ch.expires) {
		delete(s.challenges, token)
		s.mu.Unlock()
		return nil, ErrChallengeExpired
	}
	ch.attempts++
	last := ch.attempts >= challengeMaxAttempts
	if last {
		delete(s.challenges, token)
	}
	snapshot := *ch
	s.mu.Unlock()

	res := &SecondStepResult{UserID: snapshot.userID, Email: snapshot.email}
	var err error
	if snapshot.setup {
		res.Method = "setup"
		res.RecoveryCodes, err = s.enable(ctx, snapshot.userID, snapshot.secret, code)
	} else {
		res.Method, err = s.verifyCode(ctx, snapshot.userID, code)
	}
	if err != nil {
		if errors.Is(err, ErrBadCode) && last {
			return res, ErrChallengeExpired
		}
		return res, err
	}
	s.mu.Lock()
	delete(s.challenges, token)
	s.mu.Unlock()
	return res, nil
}

// ── Second factor: the user's own account (Settings → Profile) ──────────────

// TwoFactorStatus is what the profile page shows.
type TwoFactorStatus struct {
	Enabled           bool       `json:"enabled"`
	EnabledAt         *time.Time `json:"enabledAt"`
	RecoveryCodesLeft int        `json:"recoveryCodesLeft"`
	Required          bool       `json:"required"` // the rules demand it: it cannot be switched off
	ServerTime        time.Time  `json:"serverTime"`
}

func (s *LoginSecurityService) Status(ctx context.Context, userID string) (*TwoFactorStatus, error) {
	st, err := s.Settings(ctx)
	if err != nil {
		return nil, err
	}
	out := &TwoFactorStatus{Required: st.RequireTwoFactor, ServerTime: s.now().UTC()}
	row, err := s.repo.GetTwoFactor(ctx, userID)
	if err != nil {
		return nil, err
	}
	if row != nil {
		out.Enabled, out.EnabledAt = true, &row.EnabledAt
		if out.RecoveryCodesLeft, err = s.repo.RecoveryCodesLeft(ctx, userID); err != nil {
			return nil, err
		}
	}
	return out, nil
}

// BeginSetup starts adding (or replacing) the authenticator. Replacing needs a current
// code, so a stolen open browser cannot move the second factor to another phone.
func (s *LoginSecurityService) BeginSetup(ctx context.Context, userID, email, currentCode string) (*TwoFactorSetup, error) {
	has, err := s.HasTwoFactor(ctx, userID)
	if err != nil {
		return nil, err
	}
	if has {
		if _, err := s.verifyCode(ctx, userID, currentCode); err != nil {
			return nil, err
		}
	}
	setup, err := s.newSetup(email)
	if err != nil {
		return nil, err
	}
	s.mu.Lock()
	now := s.now()
	for k, v := range s.setups {
		if now.After(v.expires) {
			delete(s.setups, k)
		}
	}
	s.setups[userID] = pendingSetup{secret: setup.Secret, expires: now.Add(setupTTL)}
	s.mu.Unlock()
	return setup, nil
}

// ConfirmSetup finishes BeginSetup with a code from the phone and returns the recovery codes.
func (s *LoginSecurityService) ConfirmSetup(ctx context.Context, userID, code string) ([]string, error) {
	s.mu.Lock()
	p, ok := s.setups[userID]
	s.mu.Unlock()
	if !ok || s.now().After(p.expires) {
		return nil, &SettingsError{"The set-up took too long. Start it again."}
	}
	codes, err := s.enable(ctx, userID, p.secret, code)
	if err != nil {
		return nil, err
	}
	s.mu.Lock()
	delete(s.setups, userID)
	s.mu.Unlock()
	return codes, nil
}

// Disable removes the user's own second factor (needs a current code; refused while the
// rules demand one).
func (s *LoginSecurityService) Disable(ctx context.Context, userID, code string) error {
	st, err := s.Settings(ctx)
	if err != nil {
		return err
	}
	if st.RequireTwoFactor {
		return &SettingsError{"Every account must have a second factor (Settings → Login Security), so it cannot be switched off. You can move it to another phone instead."}
	}
	if _, err := s.verifyCode(ctx, userID, code); err != nil {
		return err
	}
	_, err = s.repo.DisableTwoFactor(ctx, userID)
	return err
}

// RenewRecoveryCodes replaces every recovery code (needs a current code).
func (s *LoginSecurityService) RenewRecoveryCodes(ctx context.Context, userID, code string) ([]string, error) {
	if _, err := s.verifyCode(ctx, userID, code); err != nil {
		return nil, err
	}
	shown, hashes, err := newRecoveryCodes(userID)
	if err != nil {
		return nil, err
	}
	if err := s.repo.ReplaceRecoveryCodes(ctx, userID, hashes); err != nil {
		return nil, err
	}
	return shown, nil
}

// Reset removes somebody's second factor without a code (lost phone). Returns false when
// the account had none.
func (s *LoginSecurityService) Reset(ctx context.Context, userID string) (bool, error) {
	return s.repo.DisableTwoFactor(ctx, userID)
}

// ResetByEmail is the emergency path from the server's .env (LOGIN_2FA_RESET_EMAIL).
func (s *LoginSecurityService) ResetByEmail(ctx context.Context, email string) (bool, error) {
	id, err := s.repo.UserIDByEmail(ctx, email)
	if err != nil || id == "" {
		return false, err
	}
	had, err := s.repo.DisableTwoFactor(ctx, id)
	if err != nil {
		return false, err
	}
	_ = s.repo.ClearFailures(ctx, id)
	s.Log(ctx, id, email, "", "", LoginTwoFactorReset, "Removed at server start (LOGIN_2FA_RESET_EMAIL)")
	return had, nil
}
