package handlers

import (
	"net/http"

	"github.com/alpha-ai-tracker/server/internal/dto"
	"github.com/alpha-ai-tracker/server/internal/services"
	"github.com/labstack/echo/v4"
)

// RuntimeSettingsHandler serves GET/PUT /api/v1/settings/runtime.
type RuntimeSettingsHandler struct {
	svc    *services.RuntimeSettingsService
	access *services.AccessChecker
}

func NewRuntimeSettingsHandler(svc *services.RuntimeSettingsService, access *services.AccessChecker) *RuntimeSettingsHandler {
	return &RuntimeSettingsHandler{svc: svc, access: access}
}

func (h *RuntimeSettingsHandler) Get(c echo.Context) error {
	userID, ok := c.Get("user_id").(string)
	if !ok || userID == "" {
		return c.JSON(http.StatusUnauthorized, dto.APIError{Code: http.StatusUnauthorized, Message: "Not authenticated"})
	}
	// Check returns (user, isSystemAdmin, hasKey, err): a role holding settings/tracking is allowed too.
	if _, isAdmin, has, err := h.access.Check(c.Request().Context(), userID, services.RuntimeSettingsPermission); err != nil {
		return c.JSON(http.StatusInternalServerError, dto.APIError{Code: http.StatusInternalServerError, Message: "Access check failed"})
	} else if !isAdmin && !has {
		return c.JSON(http.StatusForbidden, dto.APIError{Code: http.StatusForbidden, Message: "Missing settings/tracking permission"})
	}
	resp, err := h.svc.Get(c.Request().Context())
	if err != nil {
		return c.JSON(http.StatusInternalServerError, dto.APIError{Code: http.StatusInternalServerError, Message: err.Error()})
	}
	return c.JSON(http.StatusOK, resp)
}

func (h *RuntimeSettingsHandler) Update(c echo.Context) error {
	userID, ok := c.Get("user_id").(string)
	if !ok || userID == "" {
		return c.JSON(http.StatusUnauthorized, dto.APIError{Code: http.StatusUnauthorized, Message: "Not authenticated"})
	}
	// Check returns (user, isSystemAdmin, hasKey, err): a role holding settings/tracking is allowed too.
	if _, isAdmin, has, err := h.access.Check(c.Request().Context(), userID, services.RuntimeSettingsPermission); err != nil {
		return c.JSON(http.StatusInternalServerError, dto.APIError{Code: http.StatusInternalServerError, Message: "Access check failed"})
	} else if !isAdmin && !has {
		return c.JSON(http.StatusForbidden, dto.APIError{Code: http.StatusForbidden, Message: "Missing settings/tracking permission"})
	}
	var req dto.UpdateRuntimeSettingsRequest
	if err := c.Bind(&req); err != nil {
		return c.JSON(http.StatusBadRequest, dto.APIError{Code: http.StatusBadRequest, Message: "Invalid body"})
	}
	resp, err := h.svc.Update(c.Request().Context(), req, userID)
	if err != nil {
		return c.JSON(http.StatusInternalServerError, dto.APIError{Code: http.StatusInternalServerError, Message: err.Error()})
	}
	return c.JSON(http.StatusOK, resp)
}
