package services

import (
	"bytes"
	"context"
	"fmt"
	"math"
	"strings"
)

// Model identity of the InsightFace buffalo_l recognizer. CIIS and Alpha both use this
// exact pack (SCRFD det_10g + ArcFace w600k_r50, 5-point 112×112 alignment, (x-127.5)/127.5,
// L2-normalised 512-d), so CIIS vectors are stored as-is. The desktop client keeps only
// templates whose modelId is this value.
const (
	BuffaloModelID      = "buffalo-l-w600k-r50"
	BuffaloModelVersion = "buffalo-l-w600k-r50"
	BuffaloPreprocess   = "face-preprocess-v2-buffalo-l"
	BuffaloDims         = 512
)

// ExternalFaceItem is one enrollment photo plus the embedding another system computed for it.
type ExternalFaceItem struct {
	Image        []byte
	ContentType  string
	PoseID       string // "" → "front"
	QualityScore float64
	Vector       []float32
}

// ImportExternalProfile creates a complete, ACTIVE face profile for an employee from photos
// and ready-made buffalo_l embeddings (e.g. synced from CIIS), without the face worker.
// It goes through the same steps as a normal enrollment — job, pending profile, sample files
// on disk, encrypted embeddings, activation (which revokes the previous active profile) —
// but never notifies the worker, so the imported vectors are not recomputed.
// Returns the new profile id.
func (s *FaceService) ImportExternalProfile(ctx context.Context, employeeID, actor string, items []ExternalFaceItem) (string, error) {
	employeeID = strings.TrimSpace(employeeID)
	if employeeID == "" {
		return "", fmt.Errorf("employee id required")
	}
	if len(items) == 0 {
		return "", fmt.Errorf("no face images to import")
	}
	if len(items) > s.maxFiles {
		items = items[:s.maxFiles]
	}
	if len(s.embedKey) == 0 {
		return "", fmt.Errorf("embedding encryption key not configured")
	}
	for i, it := range items {
		if len(it.Vector) != BuffaloDims {
			return "", fmt.Errorf("image %d: embedding has %d values, want %d", i+1, len(it.Vector), BuffaloDims)
		}
		if _, ok := allowedFaceContentTypes[normalizeContentType(it.ContentType)]; !ok {
			return "", fmt.Errorf("image %d: unsupported content type %q", i+1, it.ContentType)
		}
		if int64(len(it.Image)) > s.maxBytes {
			return "", fmt.Errorf("image %d: larger than %d bytes", i+1, s.maxBytes)
		}
	}

	job, err := s.repo.CreateJob(ctx, employeeID, actor)
	if err != nil {
		return "", err
	}
	fail := func(code string, err error) (string, error) {
		_ = s.repo.FailJob(ctx, job.ID, code, err.Error())
		return "", err
	}
	maxVer, err := s.repo.MaxProfileVersion(ctx, employeeID)
	if err != nil {
		return fail("import_failed", err)
	}
	profile, err := s.repo.CreatePendingProfile(ctx, employeeID, actor, maxVer+1)
	if err != nil {
		return fail("import_failed", err)
	}
	if err := s.repo.AttachJobProfile(ctx, job.ID, profile.ID); err != nil {
		return fail("import_failed", err)
	}

	req := SubmitJobEmbeddingsRequest{
		ModelID:           BuffaloModelID,
		ModelVersion:      BuffaloModelVersion,
		PreprocessVersion: BuffaloPreprocess,
		EmbeddingDims:     BuffaloDims,
	}
	for _, it := range items {
		pose := strings.TrimSpace(it.PoseID)
		if _, ok := allowedFacePoses[pose]; !ok {
			pose = "front"
		}
		sample, err := s.writeSample(ctx, employeeID, job.ID, FaceSampleUpload{
			Reader:       bytes.NewReader(it.Image),
			ContentType:  it.ContentType,
			PoseID:       pose,
			SizeHint:     int64(len(it.Image)),
			QualityScore: it.QualityScore,
		})
		if err != nil {
			_ = s.repo.MarkProfileFailed(ctx, profile.ID, err.Error())
			return fail("sample_write_failed", err)
		}
		req.Embeddings = append(req.Embeddings, WorkerEmbeddingItem{
			SampleID:     sample.ID,
			PoseID:       pose,
			QualityScore: it.QualityScore,
			Vector:       l2Normalize(it.Vector),
		})
	}

	if err := s.SubmitJobEmbeddings(ctx, job.ID, req); err != nil {
		_ = s.repo.MarkProfileFailed(ctx, profile.ID, err.Error())
		return fail("import_failed", err)
	}
	_ = s.repo.InsertAudit(ctx, employeeID, actor, "external_profile_imported", map[string]any{
		"jobId": job.ID, "profileId": profile.ID, "count": len(items),
	})
	return profile.ID, nil
}

func l2Normalize(v []float32) []float32 {
	var sum float64
	for _, x := range v {
		sum += float64(x) * float64(x)
	}
	n := math.Sqrt(sum)
	if n == 0 {
		return v
	}
	out := make([]float32, len(v))
	for i, x := range v {
		out[i] = float32(float64(x) / n)
	}
	return out
}
