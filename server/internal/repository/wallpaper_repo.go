package repository

import (
	"context"
	"errors"

	"github.com/alpha-ai-tracker/server/internal/models"
	"github.com/jackc/pgx/v5"
	"github.com/jackc/pgx/v5/pgxpool"
)

// WallpaperRepo reads/writes the single-row org_wallpaper table (migration 104).
type WallpaperRepo struct {
	pool *pgxpool.Pool
}

func NewWallpaperRepo(pool *pgxpool.Pool) *WallpaperRepo {
	return &WallpaperRepo{pool: pool}
}

const wallpaperSelect = `
	SELECT w.sha256, w.rel_path, w.content_type, w.bytes, w.width, w.height, w.style,
	       w.original_name, w.version, w.updated_at, w.updated_by::text, COALESCE(u.name, '')
	FROM org_wallpaper w
	LEFT JOIN users u ON u.id = w.updated_by
	WHERE w.id = 1`

func scanWallpaper(row pgx.Row) (models.OrgWallpaper, error) {
	var w models.OrgWallpaper
	var updatedBy *string
	err := row.Scan(&w.Sha256, &w.RelPath, &w.ContentType, &w.Bytes, &w.Width, &w.Height, &w.Style,
		&w.OriginalName, &w.Version, &w.UpdatedAt, &updatedBy, &w.UpdatedByName)
	if err != nil {
		return w, err
	}
	w.UpdatedBy = updatedBy
	return w, nil
}

// Get returns the row; a missing row (deleted by hand) is re-created empty.
func (r *WallpaperRepo) Get(ctx context.Context) (models.OrgWallpaper, error) {
	w, err := scanWallpaper(r.pool.QueryRow(ctx, wallpaperSelect))
	if errors.Is(err, pgx.ErrNoRows) {
		if _, e := r.pool.Exec(ctx, `INSERT INTO org_wallpaper (id) VALUES (1) ON CONFLICT DO NOTHING`); e != nil {
			return w, e
		}
		return scanWallpaper(r.pool.QueryRow(ctx, wallpaperSelect))
	}
	return w, err
}

// ensureRow makes sure row 1 exists before an UPDATE (Get self-heals the same way).
func (r *WallpaperRepo) ensureRow(ctx context.Context) error {
	_, err := r.pool.Exec(ctx, `INSERT INTO org_wallpaper (id) VALUES (1) ON CONFLICT DO NOTHING`)
	return err
}

// Set stores a new picture (version +1).
func (r *WallpaperRepo) Set(ctx context.Context, w models.OrgWallpaper, updatedBy *string) error {
	if err := r.ensureRow(ctx); err != nil {
		return err
	}
	_, err := r.pool.Exec(ctx, `
		UPDATE org_wallpaper SET
			sha256=$1, rel_path=$2, content_type=$3, bytes=$4, width=$5, height=$6, style=$7,
			original_name=$8, version=version+1, updated_at=now(), updated_by=$9::uuid
		WHERE id = 1`,
		w.Sha256, w.RelPath, w.ContentType, w.Bytes, w.Width, w.Height, w.Style,
		w.OriginalName, updatedBy)
	return err
}

// SetStyle changes only the style (version +1). false = no wallpaper is set.
func (r *WallpaperRepo) SetStyle(ctx context.Context, style string, updatedBy *string) (bool, error) {
	tag, err := r.pool.Exec(ctx, `
		UPDATE org_wallpaper SET style=$1, version=version+1, updated_at=now(), updated_by=$2::uuid
		WHERE id = 1 AND sha256 <> ''`, style, updatedBy)
	if err != nil {
		return false, err
	}
	return tag.RowsAffected() > 0, nil
}

// Clear removes the wallpaper (version +1). The style is kept for the next upload.
func (r *WallpaperRepo) Clear(ctx context.Context, updatedBy *string) error {
	if err := r.ensureRow(ctx); err != nil {
		return err
	}
	_, err := r.pool.Exec(ctx, `
		UPDATE org_wallpaper SET
			sha256='', rel_path='', content_type='', bytes=0, width=0, height=0, original_name='',
			version=version+1, updated_at=now(), updated_by=$1::uuid
		WHERE id = 1`, updatedBy)
	return err
}

// Coverage counts active PCs by what their service last reported in machines.pc_status.wallpaper
// (Server-Projected Flags Rule: counted in SQL, not in the browser).
//   - applied:      reported this picture (sha) as applied
//   - failed:       reported state "failed"
//   - notSupported: never reported a wallpaper state (tracker older than 0.0.20)
//   - online:       seen in the last 90 s
//   - total:        active PCs
func (r *WallpaperRepo) Coverage(ctx context.Context, sha string) (applied, failed, notSupported, online, total int, err error) {
	err = r.pool.QueryRow(ctx, `
		SELECT
		  COUNT(*) FILTER (WHERE m.pc_status->'wallpaper'->>'sha256' = $1
		                     AND m.pc_status->'wallpaper'->>'state' = 'applied'),
		  COUNT(*) FILTER (WHERE m.pc_status->'wallpaper'->>'state' = 'failed'),
		  COUNT(*) FILTER (WHERE m.pc_status->'wallpaper' IS NULL),
		  COUNT(*) FILTER (WHERE m.last_seen_at > NOW() - INTERVAL '90 seconds'),
		  COUNT(*)
		FROM machines m WHERE m.status = 'active'`, sha).
		Scan(&applied, &failed, &notSupported, &online, &total)
	return
}
