package repository

import (
	"context"
	"errors"
	"fmt"
	"strings"

	"github.com/alpha-ai-tracker/server/internal/models"
	"github.com/jackc/pgx/v5"
	"github.com/jackc/pgx/v5/pgconn"
	"github.com/jackc/pgx/v5/pgxpool"
)

// ErrCCTVDuplicate is returned when a unique index (site name, nvr+channel+stream) is hit.
var ErrCCTVDuplicate = errors.New("duplicate")

type CCTVRepo struct {
	pool *pgxpool.Pool
}

func NewCCTVRepo(pool *pgxpool.Pool) *CCTVRepo {
	return &CCTVRepo{pool: pool}
}

func cctvErr(op string, err error) error {
	var pgErr *pgconn.PgError
	if errors.As(err, &pgErr) && pgErr.Code == "23505" {
		return ErrCCTVDuplicate
	}
	return fmt.Errorf("%s: %w", op, err)
}

// ── Sites ────────────────────────────────────────────────────────────────

const cctvSiteSelect = `
	SELECT s.id, s.name, s.address, s.timezone, s.notes, s.created_at, s.updated_at,
	       (SELECT COUNT(*) FROM cctv_nvrs n WHERE n.site_id = s.id AND n.deleted_at IS NULL),
	       (SELECT COUNT(*) FROM cctv_cameras c JOIN cctv_nvrs n ON n.id = c.nvr_id
	         WHERE n.site_id = s.id AND c.deleted_at IS NULL AND n.deleted_at IS NULL),
	       (SELECT COUNT(*) FROM cctv_cameras c JOIN cctv_nvrs n ON n.id = c.nvr_id
	         WHERE n.site_id = s.id AND c.deleted_at IS NULL AND n.deleted_at IS NULL AND c.status = 'online')
	FROM cctv_sites s`

func scanSite(row pgx.Row) (*models.CCTVSite, error) {
	var s models.CCTVSite
	if err := row.Scan(&s.ID, &s.Name, &s.Address, &s.Timezone, &s.Notes, &s.CreatedAt, &s.UpdatedAt,
		&s.NVRCount, &s.CameraCount, &s.OnlineCount); err != nil {
		return nil, err
	}
	return &s, nil
}

func (r *CCTVRepo) ListSites(ctx context.Context) ([]models.CCTVSite, error) {
	rows, err := r.pool.Query(ctx, cctvSiteSelect+` WHERE s.deleted_at IS NULL ORDER BY LOWER(s.name)`)
	if err != nil {
		return nil, cctvErr("list cctv_sites", err)
	}
	defer rows.Close()
	out := []models.CCTVSite{}
	for rows.Next() {
		s, err := scanSite(rows)
		if err != nil {
			return nil, cctvErr("scan cctv_site", err)
		}
		out = append(out, *s)
	}
	return out, rows.Err()
}

func (r *CCTVRepo) GetSite(ctx context.Context, id int64) (*models.CCTVSite, error) {
	s, err := scanSite(r.pool.QueryRow(ctx, cctvSiteSelect+` WHERE s.id = $1 AND s.deleted_at IS NULL`, id))
	if errors.Is(err, pgx.ErrNoRows) {
		return nil, nil
	}
	if err != nil {
		return nil, cctvErr("get cctv_site", err)
	}
	return s, nil
}

func (r *CCTVRepo) CreateSite(ctx context.Context, s models.CCTVSite) (int64, error) {
	var id int64
	err := r.pool.QueryRow(ctx, `
		INSERT INTO cctv_sites (name, address, timezone, notes) VALUES ($1, $2, $3, $4) RETURNING id`,
		s.Name, s.Address, s.Timezone, s.Notes).Scan(&id)
	if err != nil {
		return 0, cctvErr("create cctv_site", err)
	}
	return id, nil
}

func (r *CCTVRepo) UpdateSite(ctx context.Context, id int64, s models.CCTVSite) (bool, error) {
	tag, err := r.pool.Exec(ctx, `
		UPDATE cctv_sites SET name = $2, address = $3, timezone = $4, notes = $5, updated_at = NOW()
		WHERE id = $1 AND deleted_at IS NULL`, id, s.Name, s.Address, s.Timezone, s.Notes)
	if err != nil {
		return false, cctvErr("update cctv_site", err)
	}
	return tag.RowsAffected() > 0, nil
}

// DeleteSite soft-deletes the site, its NVRs and their cameras in one transaction.
func (r *CCTVRepo) DeleteSite(ctx context.Context, id int64) (bool, error) {
	tx, err := r.pool.Begin(ctx)
	if err != nil {
		return false, err
	}
	defer tx.Rollback(ctx)
	tag, err := tx.Exec(ctx, `UPDATE cctv_sites SET deleted_at = NOW(), updated_at = NOW() WHERE id = $1 AND deleted_at IS NULL`, id)
	if err != nil {
		return false, cctvErr("delete cctv_site", err)
	}
	if tag.RowsAffected() == 0 {
		return false, nil
	}
	if _, err := tx.Exec(ctx, `
		UPDATE cctv_cameras SET deleted_at = NOW(), updated_at = NOW()
		WHERE deleted_at IS NULL AND nvr_id IN (SELECT id FROM cctv_nvrs WHERE site_id = $1)`, id); err != nil {
		return false, cctvErr("delete site cameras", err)
	}
	if _, err := tx.Exec(ctx, `UPDATE cctv_nvrs SET deleted_at = NOW(), updated_at = NOW() WHERE site_id = $1 AND deleted_at IS NULL`, id); err != nil {
		return false, cctvErr("delete site nvrs", err)
	}
	return true, tx.Commit(ctx)
}

// ── NVRs ─────────────────────────────────────────────────────────────────

const cctvNVRSelect = `
	SELECT n.id, n.site_id, s.name, n.name, n.vendor, n.host, n.rtsp_port, n.http_port, n.username,
	       n.password_ciphertext, n.password_nonce, n.channel_count, n.path_template, n.transport,
	       n.enabled, n.status, n.last_checked_at, n.last_error, n.notes, n.created_at, n.updated_at,
	       (SELECT COUNT(*) FROM cctv_cameras c WHERE c.nvr_id = n.id AND c.deleted_at IS NULL),
	       (SELECT COUNT(*) FROM cctv_cameras c WHERE c.nvr_id = n.id AND c.deleted_at IS NULL AND c.status = 'online')
	FROM cctv_nvrs n
	JOIN cctv_sites s ON s.id = n.site_id`

func scanNVR(row pgx.Row) (*models.CCTVNVR, error) {
	var n models.CCTVNVR
	if err := row.Scan(&n.ID, &n.SiteID, &n.SiteName, &n.Name, &n.Vendor, &n.Host, &n.RTSPPort, &n.HTTPPort,
		&n.Username, &n.PasswordCipher, &n.PasswordNonce, &n.ChannelCount, &n.PathTemplate, &n.Transport,
		&n.Enabled, &n.Status, &n.LastCheckedAt, &n.LastError, &n.Notes, &n.CreatedAt, &n.UpdatedAt,
		&n.CameraCount, &n.OnlineCount); err != nil {
		return nil, err
	}
	return &n, nil
}

// ListNVRs lists live NVRs; siteID 0 = every site.
func (r *CCTVRepo) ListNVRs(ctx context.Context, siteID int64, enabledOnly bool) ([]models.CCTVNVR, error) {
	q := cctvNVRSelect + ` WHERE n.deleted_at IS NULL AND s.deleted_at IS NULL AND ($1 = 0 OR n.site_id = $1)`
	if enabledOnly {
		q += ` AND n.enabled`
	}
	rows, err := r.pool.Query(ctx, q+` ORDER BY LOWER(s.name), LOWER(n.name)`, siteID)
	if err != nil {
		return nil, cctvErr("list cctv_nvrs", err)
	}
	defer rows.Close()
	out := []models.CCTVNVR{}
	for rows.Next() {
		n, err := scanNVR(rows)
		if err != nil {
			return nil, cctvErr("scan cctv_nvr", err)
		}
		out = append(out, *n)
	}
	return out, rows.Err()
}

func (r *CCTVRepo) GetNVR(ctx context.Context, id int64) (*models.CCTVNVR, error) {
	n, err := scanNVR(r.pool.QueryRow(ctx, cctvNVRSelect+` WHERE n.id = $1 AND n.deleted_at IS NULL`, id))
	if errors.Is(err, pgx.ErrNoRows) {
		return nil, nil
	}
	if err != nil {
		return nil, cctvErr("get cctv_nvr", err)
	}
	return n, nil
}

func (r *CCTVRepo) CreateNVR(ctx context.Context, n models.CCTVNVR) (int64, error) {
	var id int64
	err := r.pool.QueryRow(ctx, `
		INSERT INTO cctv_nvrs (site_id, name, vendor, host, rtsp_port, http_port, username,
		                       password_ciphertext, password_nonce, channel_count, path_template,
		                       transport, enabled, notes)
		VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14)
		RETURNING id`,
		n.SiteID, n.Name, n.Vendor, n.Host, n.RTSPPort, n.HTTPPort, n.Username,
		n.PasswordCipher, n.PasswordNonce, n.ChannelCount, n.PathTemplate, n.Transport, n.Enabled, n.Notes,
	).Scan(&id)
	if err != nil {
		return 0, cctvErr("create cctv_nvr", err)
	}
	return id, nil
}

// UpdateNVR rewrites the NVR; the password columns change only when setPassword is true.
// Connection changes reset the health status to unknown.
func (r *CCTVRepo) UpdateNVR(ctx context.Context, id int64, n models.CCTVNVR, setPassword bool) (bool, error) {
	tag, err := r.pool.Exec(ctx, `
		UPDATE cctv_nvrs SET
			site_id = $2, name = $3, vendor = $4, host = $5, rtsp_port = $6, http_port = $7, username = $8,
			password_ciphertext = CASE WHEN $9 THEN $10::bytea ELSE password_ciphertext END,
			password_nonce      = CASE WHEN $9 THEN $11::bytea ELSE password_nonce END,
			channel_count = $12, path_template = $13, transport = $14, enabled = $15, notes = $16,
			status = CASE WHEN $9 OR host <> $5 OR rtsp_port <> $6 OR username <> $8 OR vendor <> $4
			              OR path_template <> $13 THEN 'unknown' ELSE status END,
			updated_at = NOW()
		WHERE id = $1 AND deleted_at IS NULL`,
		id, n.SiteID, n.Name, n.Vendor, n.Host, n.RTSPPort, n.HTTPPort, n.Username,
		setPassword, n.PasswordCipher, n.PasswordNonce, n.ChannelCount, n.PathTemplate, n.Transport, n.Enabled, n.Notes)
	if err != nil {
		return false, cctvErr("update cctv_nvr", err)
	}
	return tag.RowsAffected() > 0, nil
}

// DeleteNVR soft-deletes the NVR and its cameras.
func (r *CCTVRepo) DeleteNVR(ctx context.Context, id int64) (bool, error) {
	tx, err := r.pool.Begin(ctx)
	if err != nil {
		return false, err
	}
	defer tx.Rollback(ctx)
	tag, err := tx.Exec(ctx, `UPDATE cctv_nvrs SET deleted_at = NOW(), updated_at = NOW() WHERE id = $1 AND deleted_at IS NULL`, id)
	if err != nil {
		return false, cctvErr("delete cctv_nvr", err)
	}
	if tag.RowsAffected() == 0 {
		return false, nil
	}
	if _, err := tx.Exec(ctx, `UPDATE cctv_cameras SET deleted_at = NOW(), updated_at = NOW() WHERE nvr_id = $1 AND deleted_at IS NULL`, id); err != nil {
		return false, cctvErr("delete nvr cameras", err)
	}
	return true, tx.Commit(ctx)
}

func (r *CCTVRepo) UpdateNVRProbe(ctx context.Context, id int64, u models.CCTVProbeUpdate) error {
	_, err := r.pool.Exec(ctx, `
		UPDATE cctv_nvrs SET status = $2, last_error = $3, last_checked_at = $4 WHERE id = $1`,
		id, u.Status, u.Error, u.CheckedAt)
	if err != nil {
		return cctvErr("update cctv_nvr probe", err)
	}
	return nil
}

// ── Cameras ──────────────────────────────────────────────────────────────

const cctvCameraSelect = `
	SELECT c.id, c.nvr_id, c.name, c.channel, c.stream, c.rtsp_url_override, c.username,
	       c.password_ciphertext, c.password_nonce, c.enabled, c.status, c.codec, c.audio_codec,
	       c.last_latency_ms, c.last_checked_at, c.last_error, c.notes, c.created_at, c.updated_at,
	       n.name, n.vendor, n.host, n.rtsp_port, n.username, n.password_ciphertext, n.password_nonce,
	       n.path_template, n.transport, n.enabled, s.id, s.name
	FROM cctv_cameras c
	JOIN cctv_nvrs n ON n.id = c.nvr_id
	JOIN cctv_sites s ON s.id = n.site_id`

func scanCamera(row pgx.Row) (*models.CCTVCamera, error) {
	var c models.CCTVCamera
	if err := row.Scan(&c.ID, &c.NVRID, &c.Name, &c.Channel, &c.Stream, &c.URLOverride, &c.Username,
		&c.PasswordCipher, &c.PasswordNonce, &c.Enabled, &c.Status, &c.Codec, &c.AudioCodec,
		&c.LastLatencyMs, &c.LastCheckedAt, &c.LastError, &c.Notes, &c.CreatedAt, &c.UpdatedAt,
		&c.NVR.Name, &c.NVR.Vendor, &c.NVR.Host, &c.NVR.RTSPPort, &c.NVR.Username,
		&c.NVR.PasswordCipher, &c.NVR.PasswordNonce, &c.NVR.PathTemplate, &c.NVR.Transport, &c.NVR.Enabled,
		&c.SiteID, &c.SiteName); err != nil {
		return nil, err
	}
	c.NVR.ID = c.NVRID
	c.NVR.SiteID = c.SiteID
	c.NVR.SiteName = c.SiteName
	return &c, nil
}

const cctvCameraLive = ` c.deleted_at IS NULL AND n.deleted_at IS NULL AND s.deleted_at IS NULL`

// ListCameras returns one page of cameras plus the total.
func (r *CCTVRepo) ListCameras(ctx context.Context, siteID, nvrID int64, status, search string, limit, offset int) ([]models.CCTVCamera, int, error) {
	where := []string{cctvCameraLive}
	args := []any{}
	add := func(cond string, v any) {
		args = append(args, v)
		where = append(where, fmt.Sprintf(cond, len(args)))
	}
	if siteID > 0 {
		add("s.id = $%d", siteID)
	}
	if nvrID > 0 {
		add("c.nvr_id = $%d", nvrID)
	}
	if status != "" {
		add("c.status = $%d", status)
	}
	if search = strings.TrimSpace(search); search != "" {
		args = append(args, "%"+strings.ToLower(search)+"%")
		i := len(args)
		where = append(where, fmt.Sprintf("(LOWER(c.name) LIKE $%d OR LOWER(n.name) LIKE $%d OR LOWER(s.name) LIKE $%d OR LOWER(n.host) LIKE $%d)", i, i, i, i))
	}
	cond := " WHERE " + strings.Join(where, " AND ")

	var total int
	if err := r.pool.QueryRow(ctx, `SELECT COUNT(*) FROM cctv_cameras c
		JOIN cctv_nvrs n ON n.id = c.nvr_id JOIN cctv_sites s ON s.id = n.site_id`+cond, args...).Scan(&total); err != nil {
		return nil, 0, cctvErr("count cctv_cameras", err)
	}

	args = append(args, limit, offset)
	rows, err := r.pool.Query(ctx, cctvCameraSelect+cond+
		fmt.Sprintf(` ORDER BY LOWER(s.name), LOWER(n.name), c.channel, c.stream LIMIT $%d OFFSET $%d`, len(args)-1, len(args)), args...)
	if err != nil {
		return nil, 0, cctvErr("list cctv_cameras", err)
	}
	defer rows.Close()
	out := []models.CCTVCamera{}
	for rows.Next() {
		c, err := scanCamera(rows)
		if err != nil {
			return nil, 0, cctvErr("scan cctv_camera", err)
		}
		out = append(out, *c)
	}
	return out, total, rows.Err()
}

// ListCamerasForSweep returns every enabled camera on an enabled NVR (bounded).
func (r *CCTVRepo) ListCamerasForSweep(ctx context.Context, limit int) ([]models.CCTVCamera, error) {
	rows, err := r.pool.Query(ctx, cctvCameraSelect+` WHERE`+cctvCameraLive+
		` AND c.enabled AND n.enabled ORDER BY c.last_checked_at NULLS FIRST LIMIT $1`, limit)
	if err != nil {
		return nil, cctvErr("list cctv_cameras sweep", err)
	}
	defer rows.Close()
	out := []models.CCTVCamera{}
	for rows.Next() {
		c, err := scanCamera(rows)
		if err != nil {
			return nil, cctvErr("scan cctv_camera", err)
		}
		out = append(out, *c)
	}
	return out, rows.Err()
}

func (r *CCTVRepo) GetCamera(ctx context.Context, id int64) (*models.CCTVCamera, error) {
	c, err := scanCamera(r.pool.QueryRow(ctx, cctvCameraSelect+` WHERE c.id = $1 AND`+cctvCameraLive, id))
	if errors.Is(err, pgx.ErrNoRows) {
		return nil, nil
	}
	if err != nil {
		return nil, cctvErr("get cctv_camera", err)
	}
	return c, nil
}

// CameraIDsByChannel maps channel → camera id for one NVR stream.
func (r *CCTVRepo) CameraIDsByChannel(ctx context.Context, nvrID int64, stream string) (map[int]int64, error) {
	rows, err := r.pool.Query(ctx, `SELECT channel, id FROM cctv_cameras WHERE nvr_id = $1 AND stream = $2 AND deleted_at IS NULL`, nvrID, stream)
	if err != nil {
		return nil, cctvErr("list nvr channels", err)
	}
	defer rows.Close()
	out := map[int]int64{}
	for rows.Next() {
		var ch int
		var id int64
		if err := rows.Scan(&ch, &id); err != nil {
			return nil, err
		}
		out[ch] = id
	}
	return out, rows.Err()
}

func (r *CCTVRepo) CreateCamera(ctx context.Context, c models.CCTVCamera) (int64, error) {
	var id int64
	err := r.pool.QueryRow(ctx, `
		INSERT INTO cctv_cameras (nvr_id, name, channel, stream, rtsp_url_override, username,
		                          password_ciphertext, password_nonce, enabled, notes,
		                          status, codec, audio_codec, last_latency_ms, last_checked_at, last_error)
		VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16)
		RETURNING id`,
		c.NVRID, c.Name, c.Channel, c.Stream, c.URLOverride, c.Username, c.PasswordCipher, c.PasswordNonce,
		c.Enabled, c.Notes, orDefault(c.Status, models.CCTVStatusUnknown), c.Codec, c.AudioCodec,
		c.LastLatencyMs, c.LastCheckedAt, c.LastError,
	).Scan(&id)
	if err != nil {
		return 0, cctvErr("create cctv_camera", err)
	}
	return id, nil
}

func (r *CCTVRepo) UpdateCamera(ctx context.Context, id int64, c models.CCTVCamera, setPassword bool) (bool, error) {
	tag, err := r.pool.Exec(ctx, `
		UPDATE cctv_cameras SET
			nvr_id = $2, name = $3, channel = $4, stream = $5, rtsp_url_override = $6, username = $7,
			password_ciphertext = CASE WHEN $8 THEN $9::bytea ELSE password_ciphertext END,
			password_nonce      = CASE WHEN $8 THEN $10::bytea ELSE password_nonce END,
			enabled = $11, notes = $12,
			status = CASE WHEN $8 OR nvr_id <> $2 OR channel <> $4 OR stream <> $5
			              OR rtsp_url_override <> $6 OR username <> $7 THEN 'unknown' ELSE status END,
			updated_at = NOW()
		WHERE id = $1 AND deleted_at IS NULL`,
		id, c.NVRID, c.Name, c.Channel, c.Stream, c.URLOverride, c.Username,
		setPassword, c.PasswordCipher, c.PasswordNonce, c.Enabled, c.Notes)
	if err != nil {
		return false, cctvErr("update cctv_camera", err)
	}
	return tag.RowsAffected() > 0, nil
}

func (r *CCTVRepo) DeleteCamera(ctx context.Context, id int64) (bool, error) {
	tag, err := r.pool.Exec(ctx, `UPDATE cctv_cameras SET deleted_at = NOW(), updated_at = NOW() WHERE id = $1 AND deleted_at IS NULL`, id)
	if err != nil {
		return false, cctvErr("delete cctv_camera", err)
	}
	return tag.RowsAffected() > 0, nil
}

func (r *CCTVRepo) UpdateCameraProbe(ctx context.Context, id int64, u models.CCTVProbeUpdate) error {
	_, err := r.pool.Exec(ctx, `
		UPDATE cctv_cameras SET status = $2,
			codec = CASE WHEN $3 <> '' THEN $3 ELSE codec END,
			audio_codec = CASE WHEN $2 = 'online' THEN $4 ELSE audio_codec END,
			last_latency_ms = $5, last_error = $6, last_checked_at = $7
		WHERE id = $1`,
		id, u.Status, u.Codec, u.AudioCodec, u.LatencyMs, u.Error, u.CheckedAt)
	if err != nil {
		return cctvErr("update cctv_camera probe", err)
	}
	return nil
}

func (r *CCTVRepo) Summary(ctx context.Context) (sites, nvrs, cameras, online, offline, authFailed, unknown int, err error) {
	err = r.pool.QueryRow(ctx, `
		SELECT
		  (SELECT COUNT(*) FROM cctv_sites WHERE deleted_at IS NULL),
		  (SELECT COUNT(*) FROM cctv_nvrs n JOIN cctv_sites s ON s.id = n.site_id
		    WHERE n.deleted_at IS NULL AND s.deleted_at IS NULL),
		  COUNT(c.id),
		  COUNT(c.id) FILTER (WHERE c.status = 'online'),
		  COUNT(c.id) FILTER (WHERE c.status IN ('offline', 'not_found', 'error')),
		  COUNT(c.id) FILTER (WHERE c.status = 'auth_failed'),
		  COUNT(c.id) FILTER (WHERE c.status = 'unknown')
		FROM cctv_cameras c
		JOIN cctv_nvrs n ON n.id = c.nvr_id
		JOIN cctv_sites s ON s.id = n.site_id
		WHERE`+cctvCameraLive).Scan(&sites, &nvrs, &cameras, &online, &offline, &authFailed, &unknown)
	if err != nil {
		err = cctvErr("cctv summary", err)
	}
	return
}

func orDefault(v, def string) string {
	if v == "" {
		return def
	}
	return v
}
