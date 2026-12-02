package repository

import (
	"context"
	"errors"
)

// Editing single face prints (embeddings) of an employee's ACTIVE profile from the employee
// detail page. Each change bumps the profile version, so every PC re-downloads the prints
// (face lock, presence lock) and the Face Gate picks them up on its next refresh.

// ErrEmbeddingNotFound: no such print in the employee's active profile.
var ErrEmbeddingNotFound = errors.New("face print not found")

// ErrLastEmbedding: refusing to delete the only remaining print (use "remove face" instead).
var ErrLastEmbedding = errors.New("this is the last face print — remove the whole face profile instead")

// SetEmbeddingPose changes the pose label of one print (and its enrolment photo).
func (r *FaceRepo) SetEmbeddingPose(ctx context.Context, employeeID, embeddingID, poseID string) error {
	tx, err := r.pool.Begin(ctx)
	if err != nil {
		return err
	}
	defer tx.Rollback(ctx)

	var profileID, sampleID string
	err = tx.QueryRow(ctx, `
		SELECT e.profile_id::text, e.sample_id::text
		FROM employee_face_embeddings e
		JOIN employee_face_profiles p ON p.id = e.profile_id AND p.status = 'active'
		WHERE e.id = $1 AND e.employee_id = $2`, embeddingID, employeeID).Scan(&profileID, &sampleID)
	if err != nil {
		return ErrEmbeddingNotFound
	}
	if _, err := tx.Exec(ctx, `UPDATE employee_face_embeddings SET pose_id = $2 WHERE id = $1`, embeddingID, poseID); err != nil {
		return err
	}
	if _, err := tx.Exec(ctx, `UPDATE face_enrollment_samples SET pose_id = $2 WHERE id = $1`, sampleID, poseID); err != nil {
		return err
	}
	if _, err := tx.Exec(ctx, `
		UPDATE employee_face_profiles SET profile_version = profile_version + 1, updated_at = now()
		WHERE id = $1`, profileID); err != nil {
		return err
	}
	return tx.Commit(ctx)
}

// DeleteEmbedding removes one print and its enrolment photo row from the active profile.
// Returns the photo's file path (relative, as stored) so the caller can delete the file.
func (r *FaceRepo) DeleteEmbedding(ctx context.Context, employeeID, embeddingID string) (string, error) {
	tx, err := r.pool.Begin(ctx)
	if err != nil {
		return "", err
	}
	defer tx.Rollback(ctx)

	var profileID, sampleID string
	err = tx.QueryRow(ctx, `
		SELECT e.profile_id::text, e.sample_id::text
		FROM employee_face_embeddings e
		JOIN employee_face_profiles p ON p.id = e.profile_id AND p.status = 'active'
		WHERE e.id = $1 AND e.employee_id = $2
		FOR UPDATE OF e`, embeddingID, employeeID).Scan(&profileID, &sampleID)
	if err != nil {
		return "", ErrEmbeddingNotFound
	}
	var count int
	if err := tx.QueryRow(ctx, `SELECT count(*) FROM employee_face_embeddings WHERE profile_id = $1`, profileID).Scan(&count); err != nil {
		return "", err
	}
	if count <= 1 {
		return "", ErrLastEmbedding
	}
	if _, err := tx.Exec(ctx, `DELETE FROM employee_face_embeddings WHERE id = $1`, embeddingID); err != nil {
		return "", err
	}
	// The photo row goes too (only if no other print still uses it).
	var storagePath string
	_ = tx.QueryRow(ctx, `
		DELETE FROM face_enrollment_samples s
		WHERE s.id = $1 AND NOT EXISTS (SELECT 1 FROM employee_face_embeddings WHERE sample_id = s.id)
		RETURNING s.rel_path`, sampleID).Scan(&storagePath)
	if _, err := tx.Exec(ctx, `
		UPDATE employee_face_profiles SET profile_version = profile_version + 1, updated_at = now()
		WHERE id = $1`, profileID); err != nil {
		return "", err
	}
	if err := tx.Commit(ctx); err != nil {
		return "", err
	}
	return storagePath, nil
}
