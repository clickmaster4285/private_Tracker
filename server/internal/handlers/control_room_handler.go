package handlers

import (
	"errors"
	"log"
	"net/http"

	"github.com/alpha-ai-tracker/server/internal/cctvstream"
	"github.com/alpha-ai-tracker/server/internal/dto"
	"github.com/alpha-ai-tracker/server/internal/services"
	"github.com/alpha-ai-tracker/server/internal/stream"
	"github.com/labstack/echo/v4"
)

// ControlRoomHandler serves the control room seats and live CCTV camera video (JWT).
type ControlRoomHandler struct {
	room   *services.ControlRoomService
	access *services.AccessChecker
	live   *cctvstream.Manager
	ice    func() []stream.ICEServerConfig
}

func NewControlRoomHandler(room *services.ControlRoomService, access *services.AccessChecker, live *cctvstream.Manager, ice func() []stream.ICEServerConfig) *ControlRoomHandler {
	return &ControlRoomHandler{room: room, access: access, live: live, ice: ice}
}

func currentUser(c echo.Context) string {
	id, _ := c.Get("user_id").(string)
	return id
}

func (h *ControlRoomHandler) viewersBody(v []services.ControlRoomViewer) map[string]any {
	if v == nil {
		v = []services.ControlRoomViewer{}
	}
	return map[string]any{"viewers": v, "maxViewers": h.room.MaxViewers()}
}

// Status: GET /control-room/status — who is watching (for the navbar toggle).
func (h *ControlRoomHandler) Status(c echo.Context) error {
	ok, err := h.room.CanEnter(c.Request().Context(), currentUser(c))
	if err != nil {
		return c.JSON(http.StatusInternalServerError, dto.APIError{Code: 500, Message: "Failed to load control room", Detail: err.Error()})
	}
	if !ok {
		return c.JSON(http.StatusForbidden, dto.APIError{Code: 403, Message: services.ErrControlRoomForbidden.Error()})
	}
	return c.JSON(http.StatusOK, h.viewersBody(h.room.Viewers()))
}

// Join: POST /control-room/sessions.
func (h *ControlRoomHandler) Join(c echo.Context) error {
	id, viewers, err := h.room.Join(c.Request().Context(), currentUser(c))
	switch {
	case errors.Is(err, services.ErrControlRoomForbidden):
		return c.JSON(http.StatusForbidden, dto.APIError{Code: 403, Message: err.Error()})
	case errors.Is(err, services.ErrControlRoomFull):
		body := h.viewersBody(viewers)
		body["code"] = http.StatusConflict
		body["message"] = "The control room is full: two people are already watching."
		return c.JSON(http.StatusConflict, body)
	case err != nil:
		return c.JSON(http.StatusInternalServerError, dto.APIError{Code: 500, Message: "Failed to join control room", Detail: err.Error()})
	}
	body := h.viewersBody(viewers)
	body["sessionId"] = id
	body["iceServers"] = h.ice()
	return c.JSON(http.StatusCreated, body)
}

// Heartbeat: POST /control-room/sessions/:id/heartbeat — 410 {reason} once the seat is gone.
func (h *ControlRoomHandler) Heartbeat(c echo.Context) error {
	viewers, err := h.room.Heartbeat(c.Param("id"), currentUser(c))
	var kicked *services.ControlRoomKicked
	if errors.As(err, &kicked) {
		return c.JSON(http.StatusGone, map[string]any{"code": http.StatusGone, "reason": kicked.Reason, "message": err.Error()})
	}
	return c.JSON(http.StatusOK, h.viewersBody(viewers))
}

// Leave: POST /control-room/sessions/:id/leave (also used from sendBeacon / keepalive fetch).
func (h *ControlRoomHandler) Leave(c echo.Context) error {
	h.room.Leave(c.Param("id"), currentUser(c))
	return c.JSON(http.StatusOK, map[string]bool{"left": true})
}

// canWatchCameras: control room seat holders or users with the CCTV page.
func (h *ControlRoomHandler) canWatchCameras(c echo.Context) (bool, error) {
	_, _, ok, err := h.access.Check(c.Request().Context(), currentUser(c), services.ControlRoomPermission, "cctv")
	return ok, err
}

type cameraOfferRequest struct {
	SDP string `json:"sdp"`
}

// CameraLive: POST /cctv/cameras/:id/live {sdp} → {sessionId, sdp}. Non-trickle WebRTC:
// the answer already carries every server ICE candidate.
func (h *ControlRoomHandler) CameraLive(c echo.Context) error {
	ok, err := h.canWatchCameras(c)
	if err != nil {
		return c.JSON(http.StatusInternalServerError, dto.APIError{Code: 500, Message: "Permission check failed", Detail: err.Error()})
	}
	if !ok {
		return c.JSON(http.StatusForbidden, dto.APIError{Code: 403, Message: "You do not have access to live cameras"})
	}
	id, valid := idParam(c)
	if !valid {
		return badID(c)
	}
	var req cameraOfferRequest
	if err := c.Bind(&req); err != nil || req.SDP == "" {
		return badBody(c)
	}
	sessionID, answer, err := h.live.Watch(c.Request().Context(), id, req.SDP)
	if err != nil {
		var ve *services.CCTVValidationError
		switch {
		case errors.Is(err, services.ErrCCTVNotFound):
			return c.JSON(http.StatusNotFound, dto.APIError{Code: 404, Message: "camera not found"})
		case errors.As(err, &ve):
			return c.JSON(http.StatusBadRequest, dto.APIError{Code: 400, Message: ve.Msg})
		case errors.Is(err, cctvstream.ErrTooManyRelays), errors.Is(err, cctvstream.ErrTooManyViewers):
			return c.JSON(http.StatusTooManyRequests, dto.APIError{Code: 429, Message: err.Error()})
		}
		log.Printf("[cctv-live] camera %d: %v", id, err)
		return c.JSON(http.StatusBadGateway, dto.APIError{Code: 502, Message: "Camera stream unavailable", Detail: err.Error()})
	}
	return c.JSON(http.StatusOK, map[string]string{"sessionId": sessionID, "sdp": answer})
}

// CameraLiveClose: POST /cctv/live/:sessionId/close.
func (h *ControlRoomHandler) CameraLiveClose(c echo.Context) error {
	h.live.Close(c.Param("sessionId"))
	return c.JSON(http.StatusOK, map[string]bool{"closed": true})
}

// LiveConfig: GET /cctv/live/config — ICE servers for the browser PeerConnection.
func (h *ControlRoomHandler) LiveConfig(c echo.Context) error {
	return c.JSON(http.StatusOK, map[string]any{"iceServers": h.ice()})
}
