package handlers

import (
	"errors"
	"log"
	"net/http"
	"strconv"

	"github.com/alpha-ai-tracker/server/internal/dto"
	"github.com/alpha-ai-tracker/server/internal/repository"
	"github.com/alpha-ai-tracker/server/internal/services"
	"github.com/labstack/echo/v4"
)

// CCTVHandler serves the JWT admin API for sites → NVRs → cameras.
type CCTVHandler struct {
	service *services.CCTVService
}

func NewCCTVHandler(service *services.CCTVService) *CCTVHandler {
	return &CCTVHandler{service: service}
}

func cctvFail(c echo.Context, what string, err error) error {
	var ve *services.CCTVValidationError
	switch {
	case errors.As(err, &ve):
		return c.JSON(http.StatusBadRequest, dto.APIError{Code: http.StatusBadRequest, Message: ve.Msg})
	case errors.Is(err, services.ErrCCTVNotFound):
		return c.JSON(http.StatusNotFound, dto.APIError{Code: http.StatusNotFound, Message: what + " not found"})
	case errors.Is(err, repository.ErrCCTVDuplicate):
		return c.JSON(http.StatusConflict, dto.APIError{Code: http.StatusConflict, Message: duplicateMsg(what)})
	}
	log.Printf("[cctv] %s error: %v", what, err)
	return c.JSON(http.StatusInternalServerError, dto.APIError{Code: http.StatusInternalServerError, Message: "CCTV request failed", Detail: err.Error()})
}

func duplicateMsg(what string) string {
	switch what {
	case "site":
		return "A site with this name already exists"
	case "camera":
		return "This NVR already has a camera on that channel and stream"
	}
	return "Duplicate " + what
}

func idParam(c echo.Context) (int64, bool) {
	id, err := strconv.ParseInt(c.Param("id"), 10, 64)
	return id, err == nil && id > 0
}

func badID(c echo.Context) error {
	return c.JSON(http.StatusBadRequest, dto.APIError{Code: http.StatusBadRequest, Message: "Invalid id"})
}

func badBody(c echo.Context) error {
	return c.JSON(http.StatusBadRequest, dto.APIError{Code: http.StatusBadRequest, Message: "Invalid request body"})
}

func queryInt64(c echo.Context, key string) int64 {
	v, _ := strconv.ParseInt(c.QueryParam(key), 10, 64)
	return v
}

// ── Summary ──

func (h *CCTVHandler) Summary(c echo.Context) error {
	resp, err := h.service.Summary(c.Request().Context())
	if err != nil {
		return cctvFail(c, "summary", err)
	}
	return c.JSON(http.StatusOK, resp)
}

// ── Sites ──

func (h *CCTVHandler) ListSites(c echo.Context) error {
	resp, err := h.service.ListSites(c.Request().Context())
	if err != nil {
		return cctvFail(c, "site", err)
	}
	return c.JSON(http.StatusOK, resp)
}

func (h *CCTVHandler) CreateSite(c echo.Context) error {
	var req dto.CCTVSiteRequest
	if err := c.Bind(&req); err != nil {
		return badBody(c)
	}
	resp, err := h.service.CreateSite(c.Request().Context(), req)
	if err != nil {
		return cctvFail(c, "site", err)
	}
	return c.JSON(http.StatusCreated, resp)
}

func (h *CCTVHandler) UpdateSite(c echo.Context) error {
	id, ok := idParam(c)
	if !ok {
		return badID(c)
	}
	var req dto.CCTVSiteRequest
	if err := c.Bind(&req); err != nil {
		return badBody(c)
	}
	resp, err := h.service.UpdateSite(c.Request().Context(), id, req)
	if err != nil {
		return cctvFail(c, "site", err)
	}
	return c.JSON(http.StatusOK, resp)
}

func (h *CCTVHandler) DeleteSite(c echo.Context) error {
	id, ok := idParam(c)
	if !ok {
		return badID(c)
	}
	if err := h.service.DeleteSite(c.Request().Context(), id); err != nil {
		return cctvFail(c, "site", err)
	}
	return c.JSON(http.StatusOK, map[string]string{"message": "deleted"})
}

// ── NVRs ──

func (h *CCTVHandler) ListNVRs(c echo.Context) error {
	resp, err := h.service.ListNVRs(c.Request().Context(), queryInt64(c, "siteId"))
	if err != nil {
		return cctvFail(c, "NVR", err)
	}
	return c.JSON(http.StatusOK, resp)
}

func (h *CCTVHandler) CreateNVR(c echo.Context) error {
	var req dto.CCTVNVRRequest
	if err := c.Bind(&req); err != nil {
		return badBody(c)
	}
	resp, err := h.service.CreateNVR(c.Request().Context(), req)
	if err != nil {
		return cctvFail(c, "NVR", err)
	}
	return c.JSON(http.StatusCreated, resp)
}

func (h *CCTVHandler) UpdateNVR(c echo.Context) error {
	id, ok := idParam(c)
	if !ok {
		return badID(c)
	}
	var req dto.CCTVNVRRequest
	if err := c.Bind(&req); err != nil {
		return badBody(c)
	}
	resp, err := h.service.UpdateNVR(c.Request().Context(), id, req)
	if err != nil {
		return cctvFail(c, "NVR", err)
	}
	return c.JSON(http.StatusOK, resp)
}

func (h *CCTVHandler) DeleteNVR(c echo.Context) error {
	id, ok := idParam(c)
	if !ok {
		return badID(c)
	}
	if err := h.service.DeleteNVR(c.Request().Context(), id); err != nil {
		return cctvFail(c, "NVR", err)
	}
	return c.JSON(http.StatusOK, map[string]string{"message": "deleted"})
}

func (h *CCTVHandler) TestNVR(c echo.Context) error {
	id, ok := idParam(c)
	if !ok {
		return badID(c)
	}
	resp, err := h.service.TestNVR(c.Request().Context(), id)
	if err != nil {
		return cctvFail(c, "NVR", err)
	}
	return c.JSON(http.StatusOK, resp)
}

// ── Cameras ──

func (h *CCTVHandler) ListCameras(c echo.Context) error {
	page, _ := strconv.Atoi(c.QueryParam("page"))
	perPage, _ := strconv.Atoi(c.QueryParam("perPage"))
	resp, err := h.service.ListCameras(c.Request().Context(), dto.CCTVCameraListQuery{
		SiteID: queryInt64(c, "siteId"), NVRID: queryInt64(c, "nvrId"),
		Status: c.QueryParam("status"), Search: c.QueryParam("search"),
		Page: page, PerPage: perPage,
	})
	if err != nil {
		return cctvFail(c, "camera", err)
	}
	return c.JSON(http.StatusOK, resp)
}

func (h *CCTVHandler) CreateCamera(c echo.Context) error {
	var req dto.CCTVCameraRequest
	if err := c.Bind(&req); err != nil {
		return badBody(c)
	}
	resp, err := h.service.CreateCamera(c.Request().Context(), req)
	if err != nil {
		return cctvFail(c, "camera", err)
	}
	return c.JSON(http.StatusCreated, resp)
}

// CreateCamerasBulk: POST /cctv/cameras/bulk {nvrId, channelFrom, channelTo, stream}.
func (h *CCTVHandler) CreateCamerasBulk(c echo.Context) error {
	var req dto.CCTVBulkCameraRequest
	if err := c.Bind(&req); err != nil {
		return badBody(c)
	}
	resp, err := h.service.CreateCamerasBulk(c.Request().Context(), req)
	if err != nil {
		return cctvFail(c, "camera", err)
	}
	return c.JSON(http.StatusCreated, resp)
}

func (h *CCTVHandler) UpdateCamera(c echo.Context) error {
	id, ok := idParam(c)
	if !ok {
		return badID(c)
	}
	var req dto.CCTVCameraRequest
	if err := c.Bind(&req); err != nil {
		return badBody(c)
	}
	resp, err := h.service.UpdateCamera(c.Request().Context(), id, req)
	if err != nil {
		return cctvFail(c, "camera", err)
	}
	return c.JSON(http.StatusOK, resp)
}

func (h *CCTVHandler) DeleteCamera(c echo.Context) error {
	id, ok := idParam(c)
	if !ok {
		return badID(c)
	}
	if err := h.service.DeleteCamera(c.Request().Context(), id); err != nil {
		return cctvFail(c, "camera", err)
	}
	return c.JSON(http.StatusOK, map[string]string{"message": "deleted"})
}

func (h *CCTVHandler) TestCamera(c echo.Context) error {
	id, ok := idParam(c)
	if !ok {
		return badID(c)
	}
	resp, err := h.service.TestCamera(c.Request().Context(), id)
	if err != nil {
		return cctvFail(c, "camera", err)
	}
	return c.JSON(http.StatusOK, resp)
}
