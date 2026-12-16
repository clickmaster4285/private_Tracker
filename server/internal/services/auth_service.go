package services

import (
	"context"
	"crypto/aes"
	"crypto/cipher"
	"crypto/rand"
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"errors"
	"fmt"
	"io"
	"log"
	"net/http"
	"time"

	"github.com/alpha-ai-tracker/server/internal/config"
	"github.com/alpha-ai-tracker/server/internal/dto"
	"github.com/alpha-ai-tracker/server/internal/models"
	"github.com/alpha-ai-tracker/server/internal/repository"
	"github.com/golang-jwt/jwt/v5"
	"golang.org/x/crypto/bcrypt"
)

// AuthService handles authentication and company admin initialization.
type AuthService struct {
	repo        *repository.UserRepo
	rbacRepo    *repository.RBACRepo
	refreshRepo *repository.RefreshTokenRepo
	jwtConfig   config.JWTConfig
	adminCfg    config.AdminConfig
	sessions    *WebSessionService
	security    *LoginSecurityService
}

// SetSecurity wires the sign-in rules (migration 129): second factor, allowed PCs, lock
// after wrong attempts, sign-in log. Without it sign-in works as before.
func (s *AuthService) SetSecurity(sec *LoginSecurityService) { s.security = sec }

// Security returns the sign-in rules service (nil when not wired).
func (s *AuthService) Security() *LoginSecurityService { return s.security }

// CheckNetwork refuses a request from a PC outside the allowed list ("console only").
func (s *AuthService) CheckNetwork(ctx context.Context, r *http.Request) error {
	if s.security == nil {
		return nil
	}
	return s.security.CheckNetwork(ctx, r)
}

// CheckPassword reports whether pw is the user's current password (asked again before
// changing the account's second factor).
func (s *AuthService) CheckPassword(ctx context.Context, userID, pw string) (bool, error) {
	user, err := s.repo.GetByID(ctx, userID)
	if err != nil {
		return false, err
	}
	if user == nil || pw == "" {
		return false, nil
	}
	return bcrypt.CompareHashAndPassword([]byte(user.PasswordHash), []byte(pw)) == nil, nil
}

// SetSessions wires the web-session service (migration 097). Required: without it no
// web login can be issued or validated.
func (s *AuthService) SetSessions(sessions *WebSessionService) { s.sessions = sessions }

// Sessions returns the web-session service.
func (s *AuthService) Sessions() *WebSessionService { return s.sessions }

// NewAuthService creates a new AuthService.
func NewAuthService(repo *repository.UserRepo, rbacRepo *repository.RBACRepo, refreshRepo *repository.RefreshTokenRepo, jwtCfg config.JWTConfig, adminCfg config.AdminConfig) *AuthService {
	return &AuthService{
		repo:        repo,
		rbacRepo:    rbacRepo,
		refreshRepo: refreshRepo,
		jwtConfig:   jwtCfg,
		adminCfg:    adminCfg,
	}
}

// Claims represents JWT claims.
type Claims struct {
	UserID string `json:"userId"`
	// SessionID is the web_sessions row this web-admin access token belongs to. Empty on
	// employee tokens and on web tokens minted before migration 097 (those are refused).
	SessionID string `json:"sid,omitempty"`
	jwt.RegisteredClaims
}

// deriveKey derives a 32-byte AES key from the JWT secret using SHA-256.
func deriveKey(secret string) []byte {
	hash := sha256.Sum256([]byte(secret))
	return hash[:]
}

// encryptToken encrypts a signed JWT string using AES-GCM.
func encryptToken(signedToken string, secret string) (string, error) {
	key := deriveKey(secret)

	block, err := aes.NewCipher(key)
	if err != nil {
		return "", fmt.Errorf("create cipher: %w", err)
	}

	gcm, err := cipher.NewGCM(block)
	if err != nil {
		return "", fmt.Errorf("create GCM: %w", err)
	}

	nonce := make([]byte, gcm.NonceSize())
	if _, err := io.ReadFull(rand.Reader, nonce); err != nil {
		return "", fmt.Errorf("generate nonce: %w", err)
	}

	ciphertext := gcm.Seal(nonce, nonce, []byte(signedToken), nil)
	return base64.URLEncoding.EncodeToString(ciphertext), nil
}

// decryptToken decrypts an AES-GCM encrypted token back to a signed JWT string.
func decryptToken(encrypted string, secret string) (string, error) {
	key := deriveKey(secret)

	data, err := base64.URLEncoding.DecodeString(encrypted)
	if err != nil {
		return "", fmt.Errorf("base64 decode: %w", err)
	}

	block, err := aes.NewCipher(key)
	if err != nil {
		return "", fmt.Errorf("create cipher: %w", err)
	}

	gcm, err := cipher.NewGCM(block)
	if err != nil {
		return "", fmt.Errorf("create GCM: %w", err)
	}

	nonceSize := gcm.NonceSize()
	if len(data) < nonceSize {
		return "", fmt.Errorf("ciphertext too short")
	}

	nonce, ciphertext := data[:nonceSize], data[nonceSize:]
	plaintext, err := gcm.Open(nil, nonce, ciphertext, nil)
	if err != nil {
		return "", fmt.Errorf("decrypt: %w", err)
	}

	return string(plaintext), nil
}

// EnsureCompanyAdmin checks if a user on the system role exists, and if not, creates one.
func (s *AuthService) EnsureCompanyAdmin(ctx context.Context) error {
	count, err := s.repo.CountUsersWithRole(ctx, SystemRoleName)
	if err != nil {
		return fmt.Errorf("check company admins: %w", err)
	}

	if count > 0 {
		log.Printf("[auth] company admin exists, skipping initialization")
		return nil
	}

	log.Printf("[auth] no company admin found — auto-initializing with credentials from .env")

	role, err := s.rbacRepo.GetRoleByName(ctx, SystemRoleName)
	if err != nil {
		return fmt.Errorf("find system role: %w", err)
	}
	if role == nil {
		return fmt.Errorf("system role %q is missing — run RBAC seed first", SystemRoleName)
	}

	hashedPassword, err := bcrypt.GenerateFromPassword([]byte(s.adminCfg.Password), bcrypt.DefaultCost)
	if err != nil {
		return fmt.Errorf("hash admin password: %w", err)
	}

	admin := &models.User{
		Name:            s.adminCfg.Name,
		Email:           s.adminCfg.Email,
		PasswordHash:    string(hashedPassword),
		RoleID:          role.ID,
		Shift:           "Day",
		TrackingEnabled: false,
		TrackingStatus:  "untracked",
		IsOnline:        false,
	}

	created, err := s.repo.Create(ctx, admin)
	if err != nil {
		return fmt.Errorf("create company admin: %w", err)
	}

	log.Printf("[auth] company admin created: email=%s employeeId=%s", created.Email, created.EmployeeID)
	return nil
}

// ErrAccountSuspended is returned by Login and RefreshSession when the account
// status is not 'active'. Handlers map it to HTTP 403 so the web can explain
// the refusal (as opposed to a 401 for bad credentials).
var ErrAccountSuspended = errors.New("Account suspended. Contact your administrator.")

// ErrBadCredentials is the one answer for an unknown e-mail and a wrong password.
var ErrBadCredentials = errors.New("invalid email or password")

// Login checks e-mail + password. It returns either a signed-in response, or a challenge
// when a code from the authenticator app is still needed (then no session exists yet).
// ip and userAgent are recorded on the web session and in the sign-in log; fromServer =
// the request comes from the server's own keyboard (never locked out).
func (s *AuthService) Login(ctx context.Context, req *dto.LoginRequest, ip, userAgent string, fromServer bool) (*dto.LoginResponse, *LoginChallenge, error) {
	sec := s.security
	logEvent := func(userID, result, detail string) {
		if sec != nil {
			sec.Log(ctx, userID, req.Email, ip, userAgent, result, detail)
		}
	}
	user, err := s.repo.GetByEmail(ctx, req.Email)
	if err != nil {
		return nil, nil, fmt.Errorf("find user: %w", err)
	}
	if user == nil {
		logEvent("", LoginUnknownUser, "")
		return nil, nil, ErrBadCredentials
	}
	if sec != nil {
		if err := sec.CheckLock(ctx, user.ID, fromServer); err != nil {
			logEvent(user.ID, LoginLocked, "")
			return nil, nil, err
		}
	}

	if err := bcrypt.CompareHashAndPassword([]byte(user.PasswordHash), []byte(req.Password)); err != nil {
		logEvent(user.ID, LoginBadPassword, "")
		if sec != nil {
			if lockErr := sec.Failure(ctx, user.ID); lockErr != nil && !fromServer {
				logEvent(user.ID, LoginLocked, "Locked after repeated wrong passwords")
				return nil, nil, lockErr
			}
		}
		return nil, nil, ErrBadCredentials
	}

	// Account status is checked AFTER the password so the API never reveals to
	// an unauthenticated caller whether an account exists / is suspended.
	if user.Status == "suspended" {
		logEvent(user.ID, LoginSuspended, "")
		return nil, nil, ErrAccountSuspended
	}

	if sec != nil {
		challenge, err := sec.SecondStep(ctx, user.ID, user.Email)
		if err != nil {
			return nil, nil, err
		}
		if challenge != nil {
			return nil, challenge, nil // the password was right; the code decides
		}
		sec.Success(ctx, user.ID)
	}
	resp, err := s.startSession(ctx, user, ip, userAgent, false)
	if err != nil {
		return nil, nil, err
	}
	logEvent(user.ID, LoginOK, "")
	return resp, nil, nil
}

// FinishSecondStep signs the user in after the code step passed.
func (s *AuthService) FinishSecondStep(ctx context.Context, userID, ip, userAgent string) (*dto.LoginResponse, error) {
	user, err := s.repo.GetByID(ctx, userID)
	if err != nil {
		return nil, fmt.Errorf("find user: %w", err)
	}
	if user == nil || user.DeletedAt != nil {
		return nil, ErrBadCredentials
	}
	if user.Status == "suspended" {
		return nil, ErrAccountSuspended
	}
	if s.security != nil {
		s.security.Success(ctx, user.ID)
	}
	return s.startSession(ctx, user, ip, userAgent, true)
}

// startSession creates the web session and its tokens.
func (s *AuthService) startSession(ctx context.Context, user *models.User, ip, userAgent string, twoFactor bool) (*dto.LoginResponse, error) {
	if s.sessions == nil {
		return nil, fmt.Errorf("web sessions unavailable")
	}
	sessionExpiresAt := time.Now().Add(s.jwtConfig.RefreshExpiry)
	sessionID, err := s.sessions.Create(ctx, user.ID, ip, userAgent, sessionExpiresAt, twoFactor)
	if err != nil {
		return nil, fmt.Errorf("create session: %w", err)
	}

	token, err := s.generateToken(user, sessionID)
	if err != nil {
		return nil, fmt.Errorf("generate token: %w", err)
	}

	resp := &dto.LoginResponse{
		User:  userToResponse(user),
		Token: token,
	}
	s.attachPermissions(ctx, user.ID, &resp.User)

	refreshRaw, refreshExpiresAt, err := s.issueRefreshToken(ctx, user.ID, sessionID)
	if err != nil {
		return nil, fmt.Errorf("issue refresh token: %w", err)
	}
	resp.RefreshToken = refreshRaw
	resp.RefreshExpiresAt = refreshExpiresAt

	return resp, nil
}

// issueRefreshToken mints a fresh opaque refresh token, persists its SHA-256 hash
// and returns the raw value (for the cookie) with its expiry.
func (s *AuthService) issueRefreshToken(ctx context.Context, userID, sessionID string) (string, time.Time, error) {
	if s.refreshRepo == nil {
		return "", time.Time{}, fmt.Errorf("refresh token repository unavailable")
	}

	rawBytes := make([]byte, 32)
	if _, err := rand.Read(rawBytes); err != nil {
		return "", time.Time{}, fmt.Errorf("generate refresh token: %w", err)
	}
	raw := base64.URLEncoding.EncodeToString(rawBytes)
	hash := hashRefreshToken(raw)

	expiresAt := time.Now().Add(s.jwtConfig.RefreshExpiry)
	if err := s.refreshRepo.Create(ctx, userID, sessionID, hash, expiresAt); err != nil {
		return "", time.Time{}, err
	}
	return raw, expiresAt, nil
}

// RefreshSession validates a presented refresh token, ROTATES it (old row revoked,
// a new one issued) and returns a fresh access JWT + replacement refresh token.
func (s *AuthService) RefreshSession(ctx context.Context, rawRefreshToken, ip string) (*dto.LoginResponse, error) {
	if s.refreshRepo == nil {
		return nil, fmt.Errorf("refresh token repository unavailable")
	}
	if rawRefreshToken == "" {
		return nil, fmt.Errorf("refresh token missing")
	}

	stored, err := s.refreshRepo.GetValidByHash(ctx, hashRefreshToken(rawRefreshToken))
	if err != nil {
		return nil, fmt.Errorf("look up refresh token: %w", err)
	}
	if stored == nil || stored.SessionID == nil || s.sessions == nil {
		return nil, fmt.Errorf("invalid or expired refresh token")
	}
	sessionID := *stored.SessionID

	user, err := s.repo.GetByID(ctx, stored.UserID)
	if err != nil {
		return nil, fmt.Errorf("find user: %w", err)
	}
	if user == nil || user.DeletedAt != nil {
		return nil, fmt.Errorf("user no longer exists")
	}
	// A suspended account must not keep minting access tokens from a 30-day
	// refresh cookie.
	if user.Status == "suspended" {
		return nil, ErrAccountSuspended
	}
	// The session itself must still be live (an admin may have logged it out).
	if err := s.sessions.Check(ctx, sessionID, user.ID); err != nil {
		return nil, err
	}

	access, err := s.generateToken(user, sessionID)
	if err != nil {
		return nil, fmt.Errorf("generate token: %w", err)
	}

	newRefreshRaw, refreshExpiresAt, err := s.issueRefreshToken(ctx, user.ID, sessionID)
	if err != nil {
		return nil, fmt.Errorf("rotate refresh token: %w", err)
	}
	if err := s.sessions.Extend(ctx, sessionID, ip, refreshExpiresAt); err != nil {
		log.Printf("[auth] WARNING: could not extend session %s: %v", sessionID, err)
	}

	// Revoke only after the replacement exists — a crash between the two writes
	// leaves the old row valid rather than locking the user out.
	if _, err := s.refreshRepo.RevokeByHash(ctx, hashRefreshToken(rawRefreshToken)); err != nil {
		log.Printf("[auth] WARNING: could not revoke rotated refresh token for %s: %v", user.ID, err)
	}

	resp := &dto.LoginResponse{
		User:             userToResponse(user),
		Token:            access,
		RefreshToken:     newRefreshRaw,
		RefreshExpiresAt: refreshExpiresAt,
	}
	s.attachPermissions(ctx, user.ID, &resp.User)

	return resp, nil
}

// Logout ends the caller's web session (and its refresh tokens). sessionID comes from the
// access token; the refresh cookie is used when the access token was already gone.
func (s *AuthService) Logout(ctx context.Context, sessionID, rawRefreshToken string) error {
	if sessionID == "" && rawRefreshToken != "" && s.refreshRepo != nil {
		if stored, err := s.refreshRepo.GetValidByHash(ctx, hashRefreshToken(rawRefreshToken)); err == nil &&
			stored != nil && stored.SessionID != nil {
			sessionID = *stored.SessionID
		}
	}
	if sessionID != "" && s.sessions != nil {
		if _, err := s.sessions.Revoke(ctx, sessionID, "", SessionReasonLogout); err != nil {
			return err
		}
	}
	if s.refreshRepo == nil || rawRefreshToken == "" {
		return nil
	}
	_, err := s.refreshRepo.RevokeByHash(ctx, hashRefreshToken(rawRefreshToken))
	return err
}

// CheckSession validates a web-admin access token's session (user active, not revoked,
// not expired). Tokens without a session id (pre-097) are invalid.
func (s *AuthService) CheckSession(ctx context.Context, claims *Claims) error {
	if s.sessions == nil {
		return ErrSessionUnavailable
	}
	return s.sessions.Check(ctx, claims.SessionID, claims.UserID)
}

// hashRefreshToken derives the at-rest identifier for a raw refresh token.
func hashRefreshToken(raw string) string {
	sum := sha256.Sum256([]byte(raw))
	return hex.EncodeToString(sum[:])
}

// attachPermissions resolves the granted submodule keys for the user's role and
// embeds them into the response so the web client can guard navigation.
func (s *AuthService) attachPermissions(ctx context.Context, userID string, out *dto.UserResponse) {
	keys, err := s.rbacRepo.PermissionKeysForUser(ctx, userID)
	if err != nil {
		log.Printf("[auth] WARNING: could not resolve permissions for %s: %v", userID, err)
		return
	}
	out.Permissions = keys
}

// ValidateToken decrypts and validates a JWT token, returning the claims.
func (s *AuthService) ValidateToken(tokenString string) (*Claims, error) {
	signedToken, err := decryptToken(tokenString, s.jwtConfig.Secret)
	if err != nil {
		return nil, fmt.Errorf("decrypt token: %w", err)
	}

	token, err := jwt.ParseWithClaims(signedToken, &Claims{}, func(token *jwt.Token) (interface{}, error) {
		if _, ok := token.Method.(*jwt.SigningMethodHMAC); !ok {
			return nil, fmt.Errorf("unexpected signing method: %v", token.Header["alg"])
		}
		return []byte(s.jwtConfig.Secret), nil
	})
	if err != nil {
		return nil, fmt.Errorf("parse token: %w", err)
	}

	claims, ok := token.Claims.(*Claims)
	if !ok || !token.Valid {
		return nil, fmt.Errorf("invalid token")
	}

	return claims, nil
}

// GetUserByID returns a full user model (for middleware use).
func (s *AuthService) GetUserByID(ctx context.Context, id string) (*models.User, error) {
	return s.repo.GetByID(ctx, id)
}

// GetUserResponseByID returns the user response with role permissions attached.
func (s *AuthService) GetUserResponseByID(ctx context.Context, id string) (*dto.UserResponse, error) {
	user, err := s.repo.GetByID(ctx, id)
	if err != nil {
		return nil, err
	}
	if user == nil {
		return nil, nil
	}
	resp := userToResponse(user)
	s.attachPermissions(ctx, user.ID, &resp)
	return &resp, nil
}

// GenerateEmployeeToken generates a JWT token for an employee desktop client session.
// Deliberately long-lived: employees send it in sync request bodies and have no
// refresh mechanism — the 15-minute web-admin TTL must never apply here.
func (s *AuthService) GenerateEmployeeToken(emp *models.Employee) (string, error) {
	now := time.Now()
	claims := &Claims{
		// DeviceAuth consumers query telemetry by the public EMP-XXXXX key.
		// Using the employees UUID here made the legacy Bearer fallback
		// authenticate successfully but return no employee/schedule data.
		UserID: emp.EmployeeID,
		RegisteredClaims: jwt.RegisteredClaims{
			ExpiresAt: jwt.NewNumericDate(now.Add(s.jwtConfig.EmployeeAccessExpiry)),
			IssuedAt:  jwt.NewNumericDate(now),
			NotBefore: jwt.NewNumericDate(now),
			Issuer:    "alpha-ai-tracker-employee",
			Subject:   emp.EmployeeID,
		},
	}

	token := jwt.NewWithClaims(jwt.SigningMethodHS256, claims)
	signedToken, err := token.SignedString([]byte(s.jwtConfig.Secret))
	if err != nil {
		return "", fmt.Errorf("sign token: %w", err)
	}

	return encryptToken(signedToken, s.jwtConfig.Secret)
}

func (s *AuthService) generateToken(user *models.User, sessionID string) (string, error) {
	now := time.Now()
	claims := &Claims{
		UserID:    user.ID,
		SessionID: sessionID,
		RegisteredClaims: jwt.RegisteredClaims{
			ExpiresAt: jwt.NewNumericDate(now.Add(s.jwtConfig.AccessExpiry)),
			IssuedAt:  jwt.NewNumericDate(now),
			NotBefore: jwt.NewNumericDate(now),
			Issuer:    "alpha-ai-tracker",
			Subject:   user.ID,
		},
	}

	token := jwt.NewWithClaims(jwt.SigningMethodHS256, claims)
	signedToken, err := token.SignedString([]byte(s.jwtConfig.Secret))
	if err != nil {
		return "", fmt.Errorf("sign token: %w", err)
	}

	return encryptToken(signedToken, s.jwtConfig.Secret)
}
