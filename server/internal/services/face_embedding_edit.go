package services

import (
	"context"
	"os"
	"strings"

	"github.com/alpha-ai-tracker/server/internal/repository"
)

// FacePoseIDs are the pose labels a face print can carry (same catalogue as the PC's face lock).
var FacePoseIDs = []string{"front", "left_slight", "left", "right_slight", "right", "up", "down", "front_return"}

// IsFacePose reports whether id is a known pose.
func IsFacePose(id string) bool {
	for _, p := range FacePoseIDs {
		if p == id {
			return true
		}
	}
	return false
}

// SetEmbeddingPose relabels one face print of the employee's active profile.
func (s *FaceService) SetEmbeddingPose(ctx context.Context, employeeCode, embeddingID, poseID, actor string) error {
	if err := s.repo.SetEmbeddingPose(ctx, employeeCode, embeddingID, poseID); err != nil {
		return err
	}
	_ = s.repo.InsertAudit(ctx, employeeCode, actor, "embedding_pose_changed",
		map[string]any{"embeddingId": embeddingID, "poseId": poseID})
	return nil
}

// DeleteEmbedding removes one face print (and its photo) from the employee's active profile.
func (s *FaceService) DeleteEmbedding(ctx context.Context, employeeCode, embeddingID, actor string) error {
	rel, err := s.repo.DeleteEmbedding(ctx, employeeCode, embeddingID)
	if err != nil {
		return err
	}
	if strings.TrimSpace(rel) != "" {
		if abs, err := s.AbsolutePath(rel); err == nil {
			_ = os.Remove(abs)
		}
	}
	_ = s.repo.InsertAudit(ctx, employeeCode, actor, "embedding_deleted", map[string]any{"embeddingId": embeddingID})
	return nil
}

// Re-exported so handlers can map errors without importing the repository.
var (
	ErrEmbeddingNotFound = repository.ErrEmbeddingNotFound
	ErrLastEmbedding     = repository.ErrLastEmbedding
)
