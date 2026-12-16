package repository

import (
	"context"
	"errors"

	"github.com/alpha-ai-tracker/server/internal/models"
	"github.com/jackc/pgx/v5"
	"github.com/jackc/pgx/v5/pgxpool"
)

// RuntimeSettingsRepo reads/writes the single-row org_runtime_settings table.
type RuntimeSettingsRepo struct {
	pool *pgxpool.Pool
}

func NewRuntimeSettingsRepo(pool *pgxpool.Pool) *RuntimeSettingsRepo {
	return &RuntimeSettingsRepo{pool: pool}
}

const runtimeSettingsSelect = `
	SELECT usb_block, file_transfer_block, network_lockdown, app_block,
	       face_verify, screen_guard, webcam, screenshots, live_stream,
	       antivirus, camera_gate, login_reboot, logon_hours, policy_gate,
	       dlp_enabled, download_block, upload_block, port_block, screenguard_watch, screenguard_earbuds, clock_sync, screen_capture_block,
	       disk_change_alerts, offline_tamper_siren, wifi_alerts, wifi_block, watermark, updated_at, updated_by::text
	FROM org_runtime_settings WHERE id = 1`

func scanRuntimeSettings(row pgx.Row) (models.OrgRuntimeSettings, error) {
	var s models.OrgRuntimeSettings
	var updatedBy *string
	err := row.Scan(
		&s.UsbBlock, &s.FileTransferBlock, &s.NetworkLockdown, &s.AppBlock,
		&s.FaceVerify, &s.ScreenGuard, &s.Webcam, &s.Screenshots, &s.LiveStream,
		&s.Antivirus, &s.CameraGate, &s.LoginReboot, &s.LogonHours, &s.PolicyGate,
		&s.DlpEnabled, &s.DownloadBlock, &s.UploadBlock, &s.PortBlock, &s.ScreenGuardWatch, &s.ScreenGuardEarbuds, &s.ClockSync, &s.ScreenCaptureBlock,
		&s.DiskChangeAlerts, &s.OfflineTamperSiren, &s.WifiAlerts, &s.WifiBlock, &s.Watermark, &s.UpdatedAt, &updatedBy,
	)
	if err != nil {
		return s, err
	}
	s.UpdatedBy = updatedBy
	return s, nil
}

func (r *RuntimeSettingsRepo) Get(ctx context.Context) (models.OrgRuntimeSettings, error) {
	s, err := scanRuntimeSettings(r.pool.QueryRow(ctx, runtimeSettingsSelect))
	if errors.Is(err, pgx.ErrNoRows) {
		if _, e := r.pool.Exec(ctx, `INSERT INTO org_runtime_settings (id) VALUES (1) ON CONFLICT DO NOTHING`); e != nil {
			return s, e
		}
		return scanRuntimeSettings(r.pool.QueryRow(ctx, runtimeSettingsSelect))
	}
	return s, err
}

// Update applies a partial patch and returns the full row.
func (r *RuntimeSettingsRepo) Update(ctx context.Context, patch map[string]bool, updatedBy *string) (models.OrgRuntimeSettings, error) {
	cur, err := r.Get(ctx)
	if err != nil {
		return cur, err
	}
	apply := func(dst *bool, key string) {
		if v, ok := patch[key]; ok {
			*dst = v
		}
	}
	apply(&cur.UsbBlock, "usbBlock")
	apply(&cur.FileTransferBlock, "fileTransferBlock")
	apply(&cur.NetworkLockdown, "networkLockdown")
	apply(&cur.AppBlock, "appBlock")
	apply(&cur.FaceVerify, "faceVerify")
	apply(&cur.ScreenGuard, "screenGuard")
	apply(&cur.Webcam, "webcam")
	apply(&cur.Screenshots, "screenshots")
	apply(&cur.LiveStream, "liveStream")
	apply(&cur.Antivirus, "antivirus")
	apply(&cur.CameraGate, "cameraGate")
	apply(&cur.LoginReboot, "loginReboot")
	apply(&cur.LogonHours, "logonHours")
	apply(&cur.PolicyGate, "policyGate")
	apply(&cur.DlpEnabled, "dlpEnabled")
	apply(&cur.DownloadBlock, "downloadBlock")
	apply(&cur.UploadBlock, "uploadBlock")
	apply(&cur.PortBlock, "portBlock")
	apply(&cur.ScreenGuardWatch, "screenguardWatch")
	apply(&cur.ScreenGuardEarbuds, "screenguardEarbuds")
	apply(&cur.ClockSync, "clockSync")
	apply(&cur.ScreenCaptureBlock, "screenCaptureBlock")
	apply(&cur.DiskChangeAlerts, "diskChangeAlerts")
	apply(&cur.OfflineTamperSiren, "offlineTamperSiren")
	apply(&cur.WifiAlerts, "wifiAlerts")
	apply(&cur.WifiBlock, "wifiBlock")
	apply(&cur.Watermark, "watermark")
	// The old "file transfer" switch follows the two new ones (older trackers still read it).
	cur.FileTransferBlock = cur.DownloadBlock || cur.UploadBlock

	_, err = r.pool.Exec(ctx, `
		UPDATE org_runtime_settings SET
			usb_block=$1, file_transfer_block=$2, network_lockdown=$3, app_block=$4,
			face_verify=$5, screen_guard=$6, webcam=$7, screenshots=$8, live_stream=$9,
			antivirus=$10, camera_gate=$11, login_reboot=$12, logon_hours=$13, policy_gate=$14,
			dlp_enabled=$15, download_block=$17, upload_block=$18, port_block=$19, screenguard_watch=$20, screenguard_earbuds=$21, clock_sync=$22, screen_capture_block=$23,
			disk_change_alerts=$24, offline_tamper_siren=$25, wifi_alerts=$26, wifi_block=$27, watermark=$28, updated_at=now(), updated_by=$16::uuid
		WHERE id = 1`,
		cur.UsbBlock, cur.FileTransferBlock, cur.NetworkLockdown, cur.AppBlock,
		cur.FaceVerify, cur.ScreenGuard, cur.Webcam, cur.Screenshots, cur.LiveStream,
		cur.Antivirus, cur.CameraGate, cur.LoginReboot, cur.LogonHours, cur.PolicyGate,
		cur.DlpEnabled, updatedBy, cur.DownloadBlock, cur.UploadBlock, cur.PortBlock,
		cur.ScreenGuardWatch, cur.ScreenGuardEarbuds, cur.ClockSync, cur.ScreenCaptureBlock,
		cur.DiskChangeAlerts, cur.OfflineTamperSiren, cur.WifiAlerts, cur.WifiBlock, cur.Watermark,
	)
	if err != nil {
		return cur, err
	}
	return r.Get(ctx)
}

// SnapshotClientFlags copies current org flags into the immutable policy version row.
func (r *DlpRepo) SnapshotClientFlags(ctx context.Context, version int64, flags models.ClientFlagsWire) error {
	_, err := r.db().Exec(ctx, `
		INSERT INTO dlp_policy_client_flags (
			policy_version, usb_block, file_transfer_block, network_lockdown, app_block,
			face_verify, screen_guard, webcam, screenshots, live_stream,
			antivirus, camera_gate, login_reboot, logon_hours, policy_gate, dlp_enabled,
			download_block, upload_block, port_block, screenguard_watch, screenguard_earbuds, clock_sync,
			screen_capture_block, disk_change_alerts, offline_tamper_siren, wifi_alerts, wifi_block, watermark
		) VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15,$16,$17,$18,$19,$20,$21,$22,$23,$24,$25,$26,$27,$28)
		ON CONFLICT (policy_version) DO UPDATE SET
			usb_block=EXCLUDED.usb_block, file_transfer_block=EXCLUDED.file_transfer_block,
			network_lockdown=EXCLUDED.network_lockdown, app_block=EXCLUDED.app_block,
			face_verify=EXCLUDED.face_verify, screen_guard=EXCLUDED.screen_guard,
			webcam=EXCLUDED.webcam, screenshots=EXCLUDED.screenshots, live_stream=EXCLUDED.live_stream,
			antivirus=EXCLUDED.antivirus, camera_gate=EXCLUDED.camera_gate,
			login_reboot=EXCLUDED.login_reboot, logon_hours=EXCLUDED.logon_hours,
			policy_gate=EXCLUDED.policy_gate, dlp_enabled=EXCLUDED.dlp_enabled,
			download_block=EXCLUDED.download_block, upload_block=EXCLUDED.upload_block,
			port_block=EXCLUDED.port_block, screenguard_watch=EXCLUDED.screenguard_watch,
			screenguard_earbuds=EXCLUDED.screenguard_earbuds, clock_sync=EXCLUDED.clock_sync,
			screen_capture_block=EXCLUDED.screen_capture_block,
			disk_change_alerts=EXCLUDED.disk_change_alerts, offline_tamper_siren=EXCLUDED.offline_tamper_siren,
			wifi_alerts=EXCLUDED.wifi_alerts, wifi_block=EXCLUDED.wifi_block,
			watermark=EXCLUDED.watermark`,
		version,
		flags.UsbBlock, flags.FileTransferBlock, flags.NetworkLockdown, flags.AppBlock,
		flags.FaceVerify, flags.ScreenGuard, flags.Webcam, flags.Screenshots, flags.LiveStream,
		flags.Antivirus, flags.CameraGate, flags.LoginReboot, flags.LogonHours, flags.PolicyGate,
		flags.DlpEnabled, flags.DownloadBlock, flags.UploadBlock, flags.PortBlock,
		flags.ScreenGuardWatch, flags.ScreenGuardEarbuds, flags.ClockSync, flags.ScreenCaptureBlock,
		flags.DiskChangeAlerts, flags.OfflineTamperSiren, flags.WifiAlerts, flags.WifiBlock, flags.Watermark,
	)
	return err
}

// GetPolicyClientFlags loads the snapshot for a published version (ok=false when absent — old policies).
func (r *DlpRepo) GetPolicyClientFlags(ctx context.Context, version int64) (models.ClientFlagsWire, bool, error) {
	var f models.ClientFlagsWire
	err := r.db().QueryRow(ctx, `
		SELECT usb_block, file_transfer_block, network_lockdown, app_block,
		       face_verify, screen_guard, webcam, screenshots, live_stream,
		       antivirus, camera_gate, login_reboot, logon_hours, policy_gate, dlp_enabled,
		       download_block, upload_block, port_block, screenguard_watch, screenguard_earbuds, clock_sync,
		       screen_capture_block, disk_change_alerts, offline_tamper_siren, wifi_alerts, wifi_block, watermark
		FROM dlp_policy_client_flags WHERE policy_version=$1`, version).Scan(
		&f.UsbBlock, &f.FileTransferBlock, &f.NetworkLockdown, &f.AppBlock,
		&f.FaceVerify, &f.ScreenGuard, &f.Webcam, &f.Screenshots, &f.LiveStream,
		&f.Antivirus, &f.CameraGate, &f.LoginReboot, &f.LogonHours, &f.PolicyGate,
		&f.DlpEnabled, &f.DownloadBlock, &f.UploadBlock, &f.PortBlock,
		&f.ScreenGuardWatch, &f.ScreenGuardEarbuds, &f.ClockSync, &f.ScreenCaptureBlock,
		&f.DiskChangeAlerts, &f.OfflineTamperSiren, &f.WifiAlerts, &f.WifiBlock, &f.Watermark,
	)
	if errors.Is(err, pgx.ErrNoRows) {
		return f, false, nil
	}
	if err != nil {
		return f, false, err
	}
	return f, true, nil
}
