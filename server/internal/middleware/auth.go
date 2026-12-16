package middleware

import (
	"errors"
	"net/http"
	"strings"

	"github.com/alpha-ai-tracker/server/internal/dto"
	"github.com/alpha-ai-tracker/server/internal/services"
	"github.com/labstack/echo/v4"
)

const (
	authCookieName = "auth_token"
)

// JWTAuth returns an Echo middleware that validates JWT from cookie or Authorization header.
func JWTAuth(authService *services.AuthService) echo.MiddlewareFunc {
	return func(next echo.HandlerFunc) echo.HandlerFunc {
		return func(c echo.Context) error {
			tokenString := ""

			// Try cookie first
			cookie, err := c.Cookie(authCookieName)
			if err == nil && cookie.Value != "" {
				tokenString = cookie.Value
			}

			// Fallback to Authorization header (for API clients)
			if tokenString == "" {
				authHeader := c.Request().Header.Get("Authorization")
				if strings.HasPrefix(authHeader, "Bearer ") {
					tokenString = strings.TrimPrefix(authHeader, "Bearer ")
				}
			}

			if tokenString == "" {
				return c.JSON(http.StatusUnauthorized, dto.APIError{
					Code:    http.StatusUnauthorized,
					Message: "Authentication required",
				})
			}

			claims, err := authService.ValidateToken(tokenString)
			if err != nil || claims.Issuer != "alpha-ai-tracker" {
				return c.JSON(http.StatusUnauthorized, dto.APIError{
					Code:    http.StatusUnauthorized,
					Message: "Invalid or expired token",
				})
			}

			// The session must still be live: not logged out by an admin, not expired, user
			// active. One Redis GET normally (Postgres on a cache miss). Fail closed: a
			// check that cannot run refuses the request instead of letting it through.
			if err := authService.CheckSession(c.Request().Context(), claims); err != nil {
				if errors.Is(err, services.ErrSessionUnavailable) {
					return c.JSON(http.StatusServiceUnavailable, dto.APIError{
						Code:    http.StatusServiceUnavailable,
						Message: "Session check unavailable, try again",
					})
				}
				return c.JSON(http.StatusUnauthorized, dto.APIError{
					Code:    http.StatusUnauthorized,
					Message: "Session ended — sign in again",
				})
			}

			// "Console only": a signed-in browser that is carried to (or copied to) a PC
			// outside the allowed list stops working at once.
			if err := authService.CheckNetwork(c.Request().Context(), c.Request()); err != nil {
				if errors.Is(err, services.ErrNetworkNotAllowed) {
					return c.JSON(http.StatusForbidden, dto.APIError{
						Code:    http.StatusForbidden,
						Message: err.Error(),
					})
				}
				return c.JSON(http.StatusServiceUnavailable, dto.APIError{
					Code:    http.StatusServiceUnavailable,
					Message: "Sign-in rules unavailable, try again",
				})
			}

			c.Set("user_id", claims.UserID)
			c.Set("session_id", claims.SessionID)

			return next(c)
		}
	}
}

// OptionalAuth is like JWTAuth but doesn't fail if no token is provided.
// Useful for endpoints where auth is optional.
func OptionalAuth(authService *services.AuthService) echo.MiddlewareFunc {
	return func(next echo.HandlerFunc) echo.HandlerFunc {
		return func(c echo.Context) error {
			tokenString := ""

			cookie, err := c.Cookie(authCookieName)
			if err == nil && cookie.Value != "" {
				tokenString = cookie.Value
			}

			if tokenString == "" {
				authHeader := c.Request().Header.Get("Authorization")
				if strings.HasPrefix(authHeader, "Bearer ") {
					tokenString = strings.TrimPrefix(authHeader, "Bearer ")
				}
			}

			if tokenString != "" {
				claims, err := authService.ValidateToken(tokenString)
				if err == nil && claims.Issuer == "alpha-ai-tracker" &&
					authService.CheckSession(c.Request().Context(), claims) == nil &&
					authService.CheckNetwork(c.Request().Context(), c.Request()) == nil {
					c.Set("user_id", claims.UserID)
					c.Set("session_id", claims.SessionID)
				}
			}

			return next(c)
		}
	}
}
