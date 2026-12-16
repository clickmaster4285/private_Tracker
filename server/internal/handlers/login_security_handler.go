package handlers

// Stronger sign-in to the web console (migration 129).
//
//   POST   /api/v1/auth/login/verify            (public) {challenge, code} → signs in after the code step
//   POST   /api/v1/auth/activity                (JWT) {active} → time left before automatic sign-out
//
//   GET    /api/v1/auth/2fa                     (JWT) own second factor
//   POST   /api/v1/auth/2fa/setup               (JWT) {password, code?} → secret + QR link
//   POST   /api/v1/auth/2fa/enable              (JWT) {code} → recovery codes (shown once)
//   POST   /api/v1/auth/2fa/disable             (JWT) {password, code}
//   POST   /api/v1/auth/2fa/recovery-codes      (JWT) {password, code} → new recovery codes
//
//   GET    /api/v1/auth/security                (JWT, settings/security) rules + this PC's address
//   PUT    /api/v1/auth/security                (JWT, company admin)
//   GET    /api/v1/auth/security/events         (JWT, settings/security) sign-in log
//   GET    /api/v1/auth/security/accounts       (JWT, settings/security) accounts + protection
//   DELETE /api/v1/auth/security/accounts/:id/2fa   (JWT, company admin) lost phone
//   POST   /api/v1/auth/security/accounts/:id/unlock (JWT, company admin)

import (
	"errors"
	"net/http"
	"strconv"
	"strings"
	"time"

	"github.com/alpha-ai-tracker/server/internal/config"
	"github.com/alpha-ai-tracker/server/internal/dto"
	"github.com/alpha-ai-tracker/server/internal/repository"
	"github.com/alpha-ai-tracker/server/internal/services"
	"github.com/labstack/echo/v4"
)

type LoginSecurityHandler struct {
	auth     *services.AuthService
	sec      *services.LoginSecurityService
	sessions *services.WebSessionService
	access   *services.AccessChecker
	jwtCfg   config.JWTConfig
}

func NewLoginSecurityHandler(auth *services.AuthService, sec *services.LoginSecurityService,
	sessions *services.WebSessionService, access *services.AccessChecker, jwtCfg config.JWTConfig) *LoginSecurityHandler {
	return &LoginSecurityHandler{auth: auth, sec: sec, sessions: sessions, access: access, jwtCfg: jwtCfg}
}

// securityError maps the sign-in rule errors to HTTP answers.
func securityError(c echo.Context, err error) error {
	var locked *services.AccountLockedError
	var bad *services.SettingsError
	switch {
	case errors.As(err, &locked):
		c.Response().Header().Set("Retry-After", strconv.Itoa(int(time.Until(locked.Until).Seconds())+1))
		return apiErr(c, http.StatusTooManyRequests, locked.Error())
	case errors.As(err, &bad):
		return apiErr(c, http.StatusBadRequest, bad.Error())
	case errors.Is(err, services.ErrBadCode):
		// 401 only during sign-in. For a signed-in user 401 means "session gone" to the web
		// (it would refresh and send the request again), so a wrong code there is 422.
		if id, _ := c.Get("user_id").(string); id != "" {
			return apiErr(c, http.StatusUnprocessableEntity, err.Error())
		}
		return apiErr(c, http.StatusUnauthorized, err.Error())
	case errors.Is(err, services.ErrChallengeExpired):
		return c.JSON(http.StatusUnauthorized, dto.APIError{Code: http.StatusUnauthorized, Message: err.Error(), Detail: "restart"})
	case errors.Is(err, services.ErrNetworkNotAllowed), errors.Is(err, services.ErrAccountSuspended):
		return apiErr(c, http.StatusForbidden, err.Error())
	case errors.Is(err, services.ErrBadCredentials):
		return apiErr(c, http.StatusUnauthorized, err.Error())
	case errors.Is(err, services.ErrSecurityUnavailable):
		return apiErr(c, http.StatusServiceUnavailable, err.Error())
	}
	c.Logger().Errorf("login security: %v", err)
	return apiErr(c, http.StatusInternalServerError, "Something went wrong on the server. Try again.")
}

// LoginVerify handles the code step of a sign-in.
func (h *LoginSecurityHandler) LoginVerify(c echo.Context) error {
	var req struct {
		Challenge string `json:"challenge"`
		Code      string `json:"code"`
	}
	if err := c.Bind(&req); err != nil || strings.TrimSpace(req.Challenge) == "" || strings.TrimSpace(req.Code) == "" {
		return apiErr(c, http.StatusBadRequest, "Enter the code.")
	}
	ctx := c.Request().Context()
	addr, ua := h.sec.ClientAddr(c.Request()), c.Request().UserAgent()
	fromServer := h.sec.IsServerItself(c.Request())
	if err := h.sec.CheckNetwork(ctx, c.Request()); err != nil {
		return securityError(c, err)
	}
	if owner, _ := h.sec.ChallengeOwner(req.Challenge); owner != "" {
		if err := h.sec.CheckLock(ctx, owner, fromServer); err != nil {
			return securityError(c, err)
		}
	}

	res, err := h.sec.CompleteSecondStep(ctx, req.Challenge, req.Code)
	if err != nil {
		if res != nil && (errors.Is(err, services.ErrBadCode) || errors.Is(err, services.ErrChallengeExpired)) && res.UserID != "" {
			h.sec.Log(ctx, res.UserID, res.Email, addr, ua, services.LoginBadCode, "")
			if lockErr := h.sec.Failure(ctx, res.UserID); lockErr != nil && !fromServer {
				h.sec.Log(ctx, res.UserID, res.Email, addr, ua, services.LoginLocked, "Locked after repeated wrong codes")
				return securityError(c, lockErr)
			}
		}
		return securityError(c, err)
	}

	resp, err := h.auth.FinishSecondStep(ctx, res.UserID, addr, ua)
	if err != nil {
		return securityError(c, err)
	}
	switch res.Method {
	case "setup":
		h.sec.Log(ctx, res.UserID, res.Email, addr, ua, services.LoginTwoFactorOn, "Set up at sign-in")
		h.sec.Log(ctx, res.UserID, res.Email, addr, ua, services.LoginOKTwoFactor, "")
	case "recovery":
		h.sec.Log(ctx, res.UserID, res.Email, addr, ua, services.LoginOKRecovery, "A recovery code was used")
	default:
		h.sec.Log(ctx, res.UserID, res.Email, addr, ua, services.LoginOKTwoFactor, "")
	}
	setAuthCookies(c, resp.Token, time.Now().Add(h.jwtCfg.AccessExpiry), resp.RefreshToken, resp.RefreshExpiresAt)
	return c.JSON(http.StatusOK, map[string]interface{}{
		"user":          resp.User,
		"recoveryCodes": res.RecoveryCodes, // only after a set-up at sign-in; shown once
		"usedRecovery":  res.Method == "recovery",
	})
}

// Activity: the browser reports whether a person used the console and learns the time left.
func (h *LoginSecurityHandler) Activity(c echo.Context) error {
	sessionID, _ := c.Get("session_id").(string)
	var req struct {
		Active bool `json:"active"`
	}
	_ = c.Bind(&req)
	clock, err := h.sessions.Activity(c.Request().Context(), sessionID, req.Active)
	if err != nil {
		if errors.Is(err, services.ErrSessionInvalid) {
			return apiErr(c, http.StatusUnauthorized, "Session ended — sign in again")
		}
		return apiErr(c, http.StatusServiceUnavailable, "Session check unavailable, try again")
	}
	return c.JSON(http.StatusOK, clock)
}

// ── Own second factor ───────────────────────────────────────────────────────

func (h *LoginSecurityHandler) me(c echo.Context) (id, email string, ok bool) {
	id, _ = c.Get("user_id").(string)
	if id == "" {
		_ = apiErr(c, http.StatusUnauthorized, "Authentication required")
		return "", "", false
	}
	u, err := h.auth.GetUserByID(c.Request().Context(), id)
	if err != nil || u == nil {
		_ = apiErr(c, http.StatusUnauthorized, "Authentication required")
		return "", "", false
	}
	return id, u.Email, true
}

type secondFactorRequest struct {
	Password string `json:"password"`
	Code     string `json:"code"`
}

// confirmPassword re-checks the password before the second factor is changed. Wrong
// passwords count towards the account lock like wrong sign-ins.
func (h *LoginSecurityHandler) confirmPassword(c echo.Context, userID, email, password string) bool {
	ctx := c.Request().Context()
	if err := h.sec.CheckLock(ctx, userID, h.sec.IsServerItself(c.Request())); err != nil {
		_ = securityError(c, err)
		return false
	}
	ok, err := h.auth.CheckPassword(ctx, userID, password)
	if err != nil {
		_ = securityError(c, err)
		return false
	}
	if !ok {
		h.sec.Log(ctx, userID, email, h.sec.ClientAddr(c.Request()), c.Request().UserAgent(), services.LoginBadPassword, "While changing the second factor")
		_ = h.sec.Failure(ctx, userID)
		_ = apiErr(c, http.StatusUnprocessableEntity, "That is not your current password.")
		return false
	}
	return true
}

func (h *LoginSecurityHandler) TwoFactorStatus(c echo.Context) error {
	id, _, ok := h.me(c)
	if !ok {
		return nil
	}
	st, err := h.sec.Status(c.Request().Context(), id)
	if err != nil {
		return securityError(c, err)
	}
	return c.JSON(http.StatusOK, st)
}

func (h *LoginSecurityHandler) TwoFactorSetup(c echo.Context) error {
	id, email, ok := h.me(c)
	if !ok {
		return nil
	}
	var req secondFactorRequest
	_ = c.Bind(&req)
	if !h.confirmPassword(c, id, email, req.Password) {
		return nil
	}
	setup, err := h.sec.BeginSetup(c.Request().Context(), id, email, req.Code)
	if err != nil {
		if errors.Is(err, services.ErrBadCode) {
			_ = h.sec.Failure(c.Request().Context(), id)
		}
		return securityError(c, err)
	}
	return c.JSON(http.StatusOK, setup)
}

func (h *LoginSecurityHandler) TwoFactorEnable(c echo.Context) error {
	id, email, ok := h.me(c)
	if !ok {
		return nil
	}
	var req secondFactorRequest
	_ = c.Bind(&req)
	codes, err := h.sec.ConfirmSetup(c.Request().Context(), id, req.Code)
	if err != nil {
		return securityError(c, err)
	}
	h.sec.Log(c.Request().Context(), id, email, h.sec.ClientAddr(c.Request()), c.Request().UserAgent(), services.LoginTwoFactorOn, "")
	return c.JSON(http.StatusOK, map[string]interface{}{"recoveryCodes": codes})
}

func (h *LoginSecurityHandler) TwoFactorDisable(c echo.Context) error {
	id, email, ok := h.me(c)
	if !ok {
		return nil
	}
	var req secondFactorRequest
	_ = c.Bind(&req)
	if !h.confirmPassword(c, id, email, req.Password) {
		return nil
	}
	ctx := c.Request().Context()
	if err := h.sec.Disable(ctx, id, req.Code); err != nil {
		if errors.Is(err, services.ErrBadCode) {
			_ = h.sec.Failure(ctx, id)
		}
		return securityError(c, err)
	}
	h.sec.Log(ctx, id, email, h.sec.ClientAddr(c.Request()), c.Request().UserAgent(), services.LoginTwoFactorOff, "")
	return c.JSON(http.StatusOK, map[string]bool{"ok": true})
}

func (h *LoginSecurityHandler) TwoFactorRecoveryCodes(c echo.Context) error {
	id, email, ok := h.me(c)
	if !ok {
		return nil
	}
	var req secondFactorRequest
	_ = c.Bind(&req)
	if !h.confirmPassword(c, id, email, req.Password) {
		return nil
	}
	ctx := c.Request().Context()
	codes, err := h.sec.RenewRecoveryCodes(ctx, id, req.Code)
	if err != nil {
		if errors.Is(err, services.ErrBadCode) {
			_ = h.sec.Failure(ctx, id)
		}
		return securityError(c, err)
	}
	h.sec.Log(ctx, id, email, h.sec.ClientAddr(c.Request()), c.Request().UserAgent(), services.LoginCodesRenewed, "")
	return c.JSON(http.StatusOK, map[string]interface{}{"recoveryCodes": codes})
}

// ── Settings → Login Security ───────────────────────────────────────────────

// requireAccess returns (userID, isCompanyAdmin, ok) and writes the refusal itself.
func (h *LoginSecurityHandler) requireAccess(c echo.Context, adminOnly bool) (string, bool, bool) {
	userID, _ := c.Get("user_id").(string)
	if userID == "" {
		_ = apiErr(c, http.StatusUnauthorized, "Authentication required")
		return "", false, false
	}
	_, isAdmin, allowed, err := h.access.Check(c.Request().Context(), userID, services.LoginSecurityPermission)
	if err != nil {
		_ = apiErr(c, http.StatusInternalServerError, "Access check failed")
		return "", false, false
	}
	if !allowed {
		_ = apiErr(c, http.StatusForbidden, "You do not have the Login Security permission.")
		return "", false, false
	}
	if adminOnly && !isAdmin {
		_ = apiErr(c, http.StatusForbidden, "Only the company administrator can change this.")
		return "", false, false
	}
	return userID, isAdmin, true
}

type loginSecuritySettingsDTO struct {
	RequireTwoFactor bool                        `json:"requireTwoFactor"`
	IdleMinutes      int                         `json:"idleMinutes"`
	MaxSessionHours  int                         `json:"maxSessionHours"`
	ConsoleOnly      bool                        `json:"consoleOnly"`
	MaxFailedLogins  int                         `json:"maxFailedLogins"`
	LockoutMinutes   int                         `json:"lockoutMinutes"`
	Networks         []repository.AllowedNetwork `json:"networks"`
}

func (h *LoginSecurityHandler) settingsResponse(c echo.Context, st *repository.LoginSecuritySettings, userID string, isAdmin bool) error {
	ctx := c.Request().Context()
	has, _ := h.sec.HasTwoFactor(ctx, userID)
	return c.JSON(http.StatusOK, map[string]interface{}{
		"settings": loginSecuritySettingsDTO{
			RequireTwoFactor: st.RequireTwoFactor, IdleMinutes: st.IdleMinutes, MaxSessionHours: st.MaxSessionHours,
			ConsoleOnly: st.ConsoleOnly, MaxFailedLogins: st.MaxFailedLogins, LockoutMinutes: st.LockoutMinutes,
			Networks: st.Networks,
		},
		"updatedAt":        st.UpdatedAt,
		"canEdit":          isAdmin,
		"yourAddress":      h.sec.ClientAddr(c.Request()),
		"youAreAtServer":   h.sec.IsServerItself(c.Request()),
		"youHaveTwoFactor": has,
		"serverTime":       time.Now().UTC(),
	})
}

func (h *LoginSecurityHandler) GetSettings(c echo.Context) error {
	userID, isAdmin, ok := h.requireAccess(c, false)
	if !ok {
		return nil
	}
	st, err := h.sec.Settings(c.Request().Context())
	if err != nil {
		return securityError(c, err)
	}
	return h.settingsResponse(c, st, userID, isAdmin)
}

func (h *LoginSecurityHandler) PutSettings(c echo.Context) error {
	userID, isAdmin, ok := h.requireAccess(c, true)
	if !ok {
		return nil
	}
	var req loginSecuritySettingsDTO
	if err := c.Bind(&req); err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid request body")
	}
	ctx := c.Request().Context()
	addr := h.sec.ClientAddr(c.Request())
	saved, err := h.sec.SaveSettings(ctx, &repository.LoginSecuritySettings{
		RequireTwoFactor: req.RequireTwoFactor, IdleMinutes: req.IdleMinutes, MaxSessionHours: req.MaxSessionHours,
		ConsoleOnly: req.ConsoleOnly, MaxFailedLogins: req.MaxFailedLogins, LockoutMinutes: req.LockoutMinutes,
		Networks: req.Networks,
	}, userID, addr, h.sec.IsServerItself(c.Request()))
	if err != nil {
		return securityError(c, err)
	}
	_, email, _ := h.me(c)
	detail := "second factor for everyone: " + onOff(saved.RequireTwoFactor) +
		"; console only: " + onOff(saved.ConsoleOnly) + " (" + strconv.Itoa(len(saved.Networks)) + " PC(s))" +
		"; sign out after " + strconv.Itoa(saved.IdleMinutes) + " min idle, " + strconv.Itoa(saved.MaxSessionHours) + " h at most" +
		"; lock after " + strconv.Itoa(saved.MaxFailedLogins) + " wrong tries for " + strconv.Itoa(saved.LockoutMinutes) + " min"
	h.sec.Log(ctx, userID, email, addr, c.Request().UserAgent(), services.LoginSettingsSaved, detail)
	return h.settingsResponse(c, saved, userID, isAdmin)
}

func onOff(b bool) string {
	if b {
		return "on"
	}
	return "off"
}

func pageParams(c echo.Context) (page, perPage int) {
	page, _ = strconv.Atoi(c.QueryParam("page"))
	perPage, _ = strconv.Atoi(c.QueryParam("perPage"))
	if page <= 0 {
		page = 1
	}
	if perPage <= 0 || perPage > 100 {
		perPage = 30
	}
	return page, perPage
}

func (h *LoginSecurityHandler) Events(c echo.Context) error {
	if _, _, ok := h.requireAccess(c, false); !ok {
		return nil
	}
	page, perPage := pageParams(c)
	rows, total, err := h.sec.ListEvents(c.Request().Context(), c.QueryParam("search"), c.QueryParam("result") == "failed", page, perPage)
	if err != nil {
		return securityError(c, err)
	}
	return c.JSON(http.StatusOK, map[string]interface{}{
		"data": rows, "total": total, "page": page, "perPage": perPage, "totalPages": (total + perPage - 1) / perPage,
	})
}

func (h *LoginSecurityHandler) Accounts(c echo.Context) error {
	if _, _, ok := h.requireAccess(c, false); !ok {
		return nil
	}
	page, perPage := pageParams(c)
	rows, total, withTwoFactor, err := h.sec.ListAccounts(c.Request().Context(), c.QueryParam("search"), page, perPage)
	if err != nil {
		return securityError(c, err)
	}
	return c.JSON(http.StatusOK, map[string]interface{}{
		"data": rows, "total": total, "page": page, "perPage": perPage, "totalPages": (total + perPage - 1) / perPage,
		"withTwoFactor": withTwoFactor,
	})
}

// ResetAccount removes somebody's second factor (lost phone) and signs that account out
// everywhere. With "second factor for everyone" on, the account sets up a new one at its
// next sign-in.
func (h *LoginSecurityHandler) ResetAccount(c echo.Context) error {
	actor, _, ok := h.requireAccess(c, true)
	if !ok {
		return nil
	}
	target := c.Param("id")
	ctx := c.Request().Context()
	u, err := h.auth.GetUserByID(ctx, target)
	if err != nil || u == nil {
		return apiErr(c, http.StatusNotFound, "Account not found")
	}
	had, err := h.sec.Reset(ctx, target)
	if err != nil {
		return securityError(c, err)
	}
	if !had {
		return apiErr(c, http.StatusConflict, "This account has no second factor.")
	}
	current, _ := c.Get("session_id").(string)
	except := ""
	if target == actor {
		except = current
	}
	n, err := h.sessions.RevokeAllForUser(ctx, target, except, actor, services.SessionReasonReset)
	if err != nil {
		c.Logger().Errorf("reset 2fa: revoke sessions of %s: %v", target, err)
	}
	_, actorEmail, _ := h.me(c)
	h.sec.Log(ctx, target, u.Email, h.sec.ClientAddr(c.Request()), c.Request().UserAgent(), services.LoginTwoFactorReset, "By "+actorEmail)
	return c.JSON(http.StatusOK, map[string]interface{}{"ok": true, "sessionsEnded": n})
}

// UnlockAccount ends a lock after wrong attempts early.
func (h *LoginSecurityHandler) UnlockAccount(c echo.Context) error {
	if _, _, ok := h.requireAccess(c, true); !ok {
		return nil
	}
	target := c.Param("id")
	ctx := c.Request().Context()
	u, err := h.auth.GetUserByID(ctx, target)
	if err != nil || u == nil {
		return apiErr(c, http.StatusNotFound, "Account not found")
	}
	if err := h.sec.Unlock(ctx, target); err != nil {
		return securityError(c, err)
	}
	_, actorEmail, _ := h.me(c)
	h.sec.Log(ctx, target, u.Email, h.sec.ClientAddr(c.Request()), c.Request().UserAgent(), services.LoginUnlocked, "By "+actorEmail)
	return c.JSON(http.StatusOK, map[string]bool{"ok": true})
}
