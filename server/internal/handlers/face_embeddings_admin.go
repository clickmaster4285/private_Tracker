package handlers

import (
	"errors"
	"math"
	"net/http"
	"strings"
	"time"

	"github.com/alpha-ai-tracker/server/internal/services"
	"github.com/labstack/echo/v4"
)

// Employee detail page: what the stored face prints (embeddings) look like, WITHOUT the
// vectors themselves (biometric data never leaves the server to a browser).
//
//	GET /api/v1/employees/:id/face-profile/embeddings   (JWT)
//
// For each embedding: pose, quality, model, sample photo, and how similar it is to the
// other prints of the same person (cosine). Low similarity = a bad / different photo in the
// enrolment, which makes the face lock and Face Gate fail more often.

type embeddingView struct {
	ID            string    `json:"id"`
	SampleID      string    `json:"sampleId"`
	PoseID        string    `json:"poseId"`
	QualityScore  float64   `json:"qualityScore"`
	ModelID       string    `json:"modelId"`
	ModelVersion  string    `json:"modelVersion"`
	EmbeddingDims int       `json:"embeddingDims"`
	CreatedAt     time.Time `json:"createdAt"`
	// Mean / lowest cosine similarity to the employee's OTHER embeddings.
	AvgSimilarity float64 `json:"avgSimilarity"`
	MinSimilarity float64 `json:"minSimilarity"`
}

type embeddingsResponse struct {
	EmployeeID    string          `json:"employeeId"`
	ProfileID     string          `json:"profileId"`
	ProfileStatus string          `json:"profileStatus"`
	ModelID       string          `json:"modelId"`
	EmbeddingDims int             `json:"embeddingDims"`
	Count         int             `json:"count"`
	Embeddings    []embeddingView `json:"embeddings"`
	// Pairwise cosine similarity (row i, column j), rounded to 3 decimals.
	Similarity [][]float64 `json:"similarity"`
	// Over all pairs i<j.
	MeanSimilarity float64 `json:"meanSimilarity"`
	MinSimilarity  float64 `json:"minSimilarity"`
	MaxSimilarity  float64 `json:"maxSimilarity"`
}

// GetProfileEmbeddings handles GET /employees/:id/face-profile/embeddings.
func (h *FaceHandler) GetProfileEmbeddings(c echo.Context) error {
	ctx := c.Request().Context()
	emp, err := h.svc.ResolveEmployeeID(ctx, c.Param("id"))
	if err != nil || emp == nil {
		return echo.NewHTTPError(http.StatusNotFound, "employee not found")
	}
	profile, templates, err := h.svc.ListMyEmbeddingTemplates(ctx, emp.EmployeeID)
	if err != nil {
		return echo.NewHTTPError(http.StatusInternalServerError, err.Error())
	}
	out := embeddingsResponse{
		EmployeeID: emp.EmployeeID,
		Embeddings: []embeddingView{},
		Similarity: [][]float64{},
	}
	if profile == nil {
		return c.JSON(http.StatusOK, out)
	}
	out.ProfileID, out.ProfileStatus = profile.ID, profile.Status
	out.ModelID, out.EmbeddingDims = profile.ModelID, profile.EmbeddingDims

	n := len(templates)
	unit := make([][]float64, n)
	for i, t := range templates {
		unit[i] = normalize(t.Vector)
	}
	sim := make([][]float64, n)
	for i := range sim {
		sim[i] = make([]float64, n)
	}
	sum, pairs := 0.0, 0
	out.MinSimilarity, out.MaxSimilarity = 1, -1
	for i := 0; i < n; i++ {
		sim[i][i] = 1
		for j := i + 1; j < n; j++ {
			s := dot(unit[i], unit[j])
			sim[i][j], sim[j][i] = s, s
			sum += s
			pairs++
			out.MinSimilarity = math.Min(out.MinSimilarity, s)
			out.MaxSimilarity = math.Max(out.MaxSimilarity, s)
		}
	}
	if pairs > 0 {
		out.MeanSimilarity = round3(sum / float64(pairs))
		out.MinSimilarity, out.MaxSimilarity = round3(out.MinSimilarity), round3(out.MaxSimilarity)
	} else {
		out.MinSimilarity, out.MaxSimilarity = 0, 0
	}

	for i, t := range templates {
		v := embeddingView{
			ID: t.ID, SampleID: t.SampleID, PoseID: t.PoseID, QualityScore: t.QualityScore,
			ModelID: t.ModelID, ModelVersion: t.ModelVersion, EmbeddingDims: t.EmbeddingDims,
			CreatedAt: t.CreatedAt, MinSimilarity: 1,
		}
		others := 0.0
		for j := 0; j < n; j++ {
			if j == i {
				continue
			}
			others += sim[i][j]
			v.MinSimilarity = math.Min(v.MinSimilarity, sim[i][j])
		}
		if n > 1 {
			v.AvgSimilarity = round3(others / float64(n-1))
			v.MinSimilarity = round3(v.MinSimilarity)
		} else {
			v.AvgSimilarity, v.MinSimilarity = 1, 1
		}
		out.Embeddings = append(out.Embeddings, v)
	}
	for i := range sim {
		for j := range sim[i] {
			sim[i][j] = round3(sim[i][j])
		}
	}
	out.Similarity = sim
	out.Count = n
	return c.JSON(http.StatusOK, out)
}

func normalize(v []float32) []float64 {
	out := make([]float64, len(v))
	norm := 0.0
	for i, x := range v {
		out[i] = float64(x)
		norm += float64(x) * float64(x)
	}
	norm = math.Sqrt(norm)
	if norm == 0 {
		return out
	}
	for i := range out {
		out[i] /= norm
	}
	return out
}

func dot(a, b []float64) float64 {
	s := 0.0
	for i := 0; i < len(a) && i < len(b); i++ {
		s += a[i] * b[i]
	}
	return s
}

func round3(x float64) float64 { return math.Round(x*1000) / 1000 }

// UpdateProfileEmbedding handles PATCH /employees/:id/face-profile/embeddings/:embeddingId {poseId}.
func (h *FaceHandler) UpdateProfileEmbedding(c echo.Context) error {
	ctx := c.Request().Context()
	emp, err := h.svc.ResolveEmployeeID(ctx, c.Param("id"))
	if err != nil || emp == nil {
		return echo.NewHTTPError(http.StatusNotFound, "employee not found")
	}
	var req struct {
		PoseID string `json:"poseId"`
	}
	if err := c.Bind(&req); err != nil {
		return echo.NewHTTPError(http.StatusBadRequest, "invalid request body")
	}
	req.PoseID = strings.TrimSpace(req.PoseID)
	if !services.IsFacePose(req.PoseID) {
		return echo.NewHTTPError(http.StatusBadRequest, "unknown pose")
	}
	actor, _ := c.Get("user_id").(string)
	if err := h.svc.SetEmbeddingPose(ctx, emp.EmployeeID, c.Param("embeddingId"), req.PoseID, actor); err != nil {
		return embeddingEditError(err)
	}
	return c.JSON(http.StatusOK, map[string]string{"status": "updated"})
}

// DeleteProfileEmbedding handles DELETE /employees/:id/face-profile/embeddings/:embeddingId.
func (h *FaceHandler) DeleteProfileEmbedding(c echo.Context) error {
	ctx := c.Request().Context()
	emp, err := h.svc.ResolveEmployeeID(ctx, c.Param("id"))
	if err != nil || emp == nil {
		return echo.NewHTTPError(http.StatusNotFound, "employee not found")
	}
	actor, _ := c.Get("user_id").(string)
	if err := h.svc.DeleteEmbedding(ctx, emp.EmployeeID, c.Param("embeddingId"), actor); err != nil {
		return embeddingEditError(err)
	}
	return c.JSON(http.StatusOK, map[string]string{"status": "deleted"})
}

func embeddingEditError(err error) error {
	switch {
	case errors.Is(err, services.ErrEmbeddingNotFound):
		return echo.NewHTTPError(http.StatusNotFound, err.Error())
	case errors.Is(err, services.ErrLastEmbedding):
		return echo.NewHTTPError(http.StatusConflict, err.Error())
	default:
		return echo.NewHTTPError(http.StatusInternalServerError, err.Error())
	}
}
