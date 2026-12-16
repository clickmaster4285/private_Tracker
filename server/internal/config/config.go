package config

import (
	"fmt"
	"net"
	"os"
	"strconv"
	"strings"
	"time"

	"github.com/joho/godotenv"
)

// Config holds all configuration for the server.
type Config struct {
	Server   ServerConfig
	Database DatabaseConfig
	Redis    RedisConfig
	JWT      JWTConfig
	Admin    AdminConfig
	CORS     CORSConfig
	LogLevel string

	// LinkStaleDays is the staleness threshold (in days) after which an
	// employee↔app/package junction link is marked is_active = false.
	LinkStaleDays int

	// CIISSync pulls employees from CIIS (separate system, separate database) over its API.
	CIISSync CIISSyncConfig

	// DefaultShiftTimezone is the IANA timezone applied to shifts that still
	// carry the migration default UTC (and used as the create fallback when the
	// client omits timezone). Empty = leave UTC unchanged.
	DefaultShiftTimezone string

	// DlpRemovalCodeTTLMin is the default lifetime (minutes) for one-time
	// protected stop/uninstall codes issued to Windows agents.
	DlpRemovalCodeTTLMin int

	// LiveStream configures the WebRTC SFU live preview hub.
	LiveStream LiveStreamConfig

	// PresenceWS configures the long-lived control / keep-alive WebSocket hub
	// (GET /api/v1/ws) — independent of LiveStream.
	PresenceWS PresenceWSConfig

	// Releases configures the local installer folder behind /releases + /downloads.
	Releases ReleasesConfig

	// Screenshots configures offline-first WebP storage (no retention purge yet).
	Screenshots ScreenshotsConfig

	// ScreenGuard: ONNX models served to PCs + alert snapshot storage.
	ScreenGuard ScreenGuardConfig

	// Wallpaper: one desktop picture for every PC (Settings → Runtime Policies).
	Wallpaper WallpaperConfig

	// CCTV: server-side RTSP checks for sites → NVRs → cameras.
	CCTV CCTVConfig

	// Backup: per-PC restic repositories (migration 108).
	Backup BackupConfig
	// OSUpdates: offline Windows + Defender update source (migration 127).
	OSUpdates OSUpdatesConfig

	// LoginSecurity: second factor / allowed PCs for the web console (migration 129).
	LoginSecurity LoginSecurityConfig

	// OSDeploy: network boot (PXE) + unattended Windows install on new PCs (migration 112).
	OSDeploy OSDeployConfig

	// CameraAttendance: camera_worker detections → attendance + internet gate on the PC.
	CameraAttendance CameraAttendanceConfig

	// Face configures biometric enrollment media + FaceWorker shared secret.
	Face FaceConfig

	// Scale holds admission-control / Asynq / cache knobs for ~1000-agent fleets.
	// All Go processes still share ONE PostgreSQL — pools must fit max_connections.
	Scale ScaleConfig
}

// FaceConfig points at media/faces/{employeeId}/{jobId}/….
type FaceConfig struct {
	Dir            string
	MaxUploadBytes int64
	MaxFilesPerJob int
	// WorkerAPIKey authenticates POST /internal/face-worker/* (empty = worker endpoints disabled).
	WorkerAPIKey string
	// WorkerURL is the face_worker HTTP base (e.g. http://127.0.0.1:8010). API pushes jobs here.
	WorkerURL string
	// EmbeddingKeySecret seals embedding_ciphertext (AES-GCM). Prefer FACE_EMBEDDING_KEY;
	// falls back to JWT_SECRET when empty so lab boots without a second secret.
	EmbeddingKeySecret string
	// ModelsDir is server/models (flat, every model) — shared buffalo_l ONNX for worker + DeviceAuth download.
	ModelsDir string
	// BuffaloDetPackagePath is SCRFD det_10g for GET /face-models/packages/buffalo-l-det.
	BuffaloDetPackagePath string
	// BuffaloRecPackagePath is w600k_r50 for GET /face-models/packages/buffalo-l-rec.
	BuffaloRecPackagePath string
}

// ScreenGuardConfig: models served at GET /screen-guard/models (the PC runs the flow) and
// the alert snapshot folder media/screen_guard/{emp}/{yyyy}/{MM}/{dd}/{id}.jpg.
// CameraAttendanceConfig: the separate camera_worker (GPU) reads every CCTV camera, recognises
// enrolled faces and reports detections here; a detection inside the employee's current shift
// window opens that employee's PC internet (DLP camera gate).
type CameraAttendanceConfig struct {
	// WorkerAPIKey authenticates /internal/camera-worker/* (empty = worker endpoints disabled).
	WorkerAPIKey string
	MediaDir     string
	// MaxSnapshotBytes caps each detection snapshot JPEG.
	MaxSnapshotBytes int64
	// GateEnabled = PCs block the internet (only this server reachable) until the employee is
	// seen by a camera in the current shift. false = every PC reports the gate open.
	GateEnabled bool
	// DedupSec: a detection of the same employee on the same camera within this window is not stored again.
	DedupSec int
	// MatchThreshold / Margin / MinFacePx / FrameIntervalMs are handed to the worker in its config.
	MatchThreshold  float64
	MatchMargin     float64
	MinFacePx       int
	FrameIntervalMs int
	ConfirmHits     int
}

type ScreenGuardConfig struct {
	ModelsDir        string
	MediaDir         string
	MaxSnapshotBytes int64
}

// WallpaperConfig: the org desktop wallpaper is stored as MediaDir/<sha256>.jpg|.png and downloaded
// by every PC (GET /api/v1/machines/self/wallpaper/:sha256, machine token).
// OSDeployConfig: the API answers PXE network boot requests (proxyDHCP on UDP 67/4011 + TFTP 69)
// and serves iPXE → wimboot → Windows Setup to PCs an admin approved on /os-deployment.
type OSDeployConfig struct {
	Enabled      bool   // PXE_ENABLED (false) — start the DHCP-proxy / TFTP listeners at all
	ServerIP     string // PXE_SERVER_IP (SERVER_HOST when it is an IP) — address PCs boot from
	HTTPBase     string // PXE_HTTP_BASE (http://PXE_SERVER_IP:SERVER_PORT) — iPXE downloads (plain HTTP)
	BootDir      string // PXE_BOOT_DIR (media/pxe/boot) — snponly.efi, ipxe.efi, undionly.kpxe, wimboot
	SourceDir    string // PXE_SOURCE_DIR (media/pxe/windows) — the Windows ISO copied out (local path of the share)
	SMBShare     string // PXE_SMB_SHARE (\\server\AlphaDeploy) — the same folder shared read-only for Windows Setup
	SMBUser      string // PXE_SMB_USER (SERVER\AlphaDeploy)
	SMBPassword  string // PXE_SMB_PASSWORD
	UEFIBootFile string // PXE_UEFI_BOOTFILE (snponly.efi)
	BIOSBootFile string // PXE_BIOS_BOOTFILE (undionly.kpxe)
	Language     string // PXE_LANGUAGE (en-US) — language of the Windows ISO (setup / display language)
	TFTPDir      string // PXE_TFTP_DIR (media/pxe/tftp) — signed boot tree: bootmgfw.efi, Boot\BCD, Boot\boot.wim
	UEFIMode     string // PXE_UEFI_MODE (signed) — signed = Microsoft boot manager (Secure Boot on); ipxe = iPXE
	DHCPRange    string // PXE_DHCP_RANGE ("") — first-last IP the LAN's DHCP server hands out; static IPs may not use it
	DriversDir   string // PXE_DRIVERS_DIR (media/pxe/drivers) — vendor driver packages installed on first start
}

// BackupConfig: PC Backup (restic REST backend served by the API, migration 108).
type BackupConfig struct {
	Dir           string // BACKUP_DIR (media/backups) — one restic repository per PC under it
	ResticPath    string // RESTIC_PATH ("restic" on PATH) — server-side browse / download / prune
	MaxConcurrent int    // BACKUP_MAX_CONCURRENT (10) — PCs uploading at once; more → 503 + Retry-After
	RetryAfterSec int    // BACKUP_RETRY_AFTER_SEC (300)
	CredentialKey string // BACKUP_CREDENTIAL_KEY, else CCTV key / JWT_SECRET (seals repo passwords)
	PruneHourUTC  int    // BACKUP_PRUNE_HOUR_UTC (2) — daily forget --prune; -1 = off
}

// OSUpdatesConfig: Microsoft update files an administrator copies to the server for PCs without internet.
type OSUpdatesConfig struct {
	Dir                   string // OS_UPDATES_DIR (updates) — defender\mpam-fe.exe, windows\[<build>\]*.msu
	DownloadMaxConcurrent int    // OS_UPDATES_DOWNLOAD_MAX_CONCURRENT (8); more PCs at once → 429 + Retry-After
	DownloadRetryAfterSec int    // OS_UPDATES_DOWNLOAD_RETRY_AFTER_SEC (120)
	CheckEveryMin         int    // OS_UPDATES_CHECK_EVERY_MIN (30) — how often each PC asks for the file list
}

// LoginSecurityConfig: the parts of the console sign-in rules that live in .env (the rest is
// set on the web: Settings → Login Security).
type LoginSecurityConfig struct {
	TwoFactorKey   string // LOGIN_2FA_KEY, else JWT_SECRET — seals authenticator secrets; changing it voids every set-up
	Issuer         string // LOGIN_2FA_ISSUER (Alpha Console) — account name shown in the phone app
	SkewSteps      int    // LOGIN_2FA_SKEW_STEPS (1) — 30 s steps accepted either side of the server clock
	TrustedProxies string // TRUSTED_PROXIES — extra proxy addresses whose X-Forwarded-For is believed (this server's own are always)
	ResetEmail     string // LOGIN_2FA_RESET_EMAIL — emergency: remove this account's second factor at start
	ConsoleOnlyOff bool   // LOGIN_CONSOLE_ONLY_OFF — emergency: ignore the allowed-PC list
}

type WallpaperConfig struct {
	MediaDir              string // WALLPAPER_MEDIA_DIR (media/wallpaper)
	MaxUploadBytes        int64  // WALLPAPER_MAX_UPLOAD_BYTES (10 MiB)
	DownloadMaxConcurrent int    // WALLPAPER_DOWNLOAD_MAX_CONCURRENT (25); more PCs at once → 429 + Retry-After
	DownloadRetryAfterSec int    // WALLPAPER_DOWNLOAD_RETRY_AFTER_SEC (10)
}

// CCTVConfig tunes the server's own RTSP probes (connection test, channel scan, health sweep).
type CCTVConfig struct {
	CredentialKey     string // CCTV_CREDENTIAL_KEY, else JWT_SECRET (AES-GCM for stored passwords)
	ProbeTimeoutSec   int
	ProbeConcurrency  int
	HealthIntervalSec int // 0 = no background sweep

	// Live camera relay (RTSP → WebRTC) for the control room.
	LiveMaxCameras       int // cameras pulled at once
	LiveMaxViewers       int // viewers per camera
	ControlRoomMaxViewer int // people inside the control room at once

	// H.265 → H.264 conversion for the browser (FFmpeg). Path "" = ffmpeg on PATH, "off" = none.
	FFmpegPath        string
	TranscodeMaxWidth int
	TranscodeKbps     int
	TranscodeEncoder  string
}

// ScreenshotsConfig points at media/screenshots/{emp}/{yyyy}/{MM}/{dd}/….
type ScreenshotsConfig struct {
	Dir            string
	MaxUploadBytes int64
	UploadRPS      float64
	UploadBurst    int
}

// ScaleConfig controls rate limits, sync admission, Asynq workers, and Redis cache TTLs.
type ScaleConfig struct {
	// AsynqEnabled runs background sweeps via Asynq instead of in-process tickers.
	// Requires Redis. When true, prefer `go run ./cmd/worker` (or embed with AsynqEmbed).
	AsynqEnabled bool
	// AsynqEmbed starts Asynq scheduler+worker inside the API process (single-VPS default).
	AsynqEmbed bool
	// AsynqConcurrency is the hard cap on job handler goroutines.
	AsynqConcurrency int
	// SyncMaxConcurrent bounds in-flight DeviceAuth sync handlers (503 when full).
	SyncMaxConcurrent int
	// LoginRPS / LoginBurst rate-limit POST /auth/login and /auth/employee-login per IP.
	LoginRPS   float64
	LoginBurst int
	// SyncRPS / SyncBurst rate-limit DeviceAuth sync POSTs per IP (coarse).
	SyncRPS   float64
	SyncBurst int
	// ScreenshotUploadRPS / Burst rate-limit DeviceAuth screenshot uploads per IP.
	ScreenshotUploadRPS   float64
	ScreenshotUploadBurst int
	// AdminSearchRPS rate-limits JWT list/search-ish GETs per IP.
	AdminSearchRPS   float64
	AdminSearchBurst int
	// DashboardCacheTTLSec caches GET /dashboard/summary in Redis (0 = off).
	DashboardCacheTTLSec int
	// SessionSweepSec is the Asynq period for session lifecycle (default 60).
	SessionSweepSec int
}

// ReleasesConfig points at the folder holding client installers (e.g. setup/v1.0.0.exe).
type ReleasesConfig struct {
	Dir string
	// MaxConcurrentDownloads caps simultaneous GET /downloads body streams (fleet admission).
	MaxConcurrentDownloads int
	// DownloadRetryAfterSec is returned with 429 when the download gate is full.
	DownloadRetryAfterSec int
}

// LiveStreamConfig holds caps for the in-memory WebRTC SFU (no DB persistence).
type LiveStreamConfig struct {
	Enabled                bool
	MaxStreams             int
	MaxWatchersPerEmployee int
	IdleSec                int
	MaxBitrateKbps         int
	STUNURLs               []string
	TURNURLs               []string
	TURNUser               string
	TURNPass               string
}

// PresenceWSConfig holds caps for the in-memory control-channel presence hub.
type PresenceWSConfig struct {
	Enabled        bool
	MaxConnections int
}

type ServerConfig struct {
	Host string
	Port int
	// InstanceID uniquely identifies this process in a multi-node deploy
	// (presence + publisher registry + watch redirects). Empty → auto-generated.
	InstanceID string
	// InstancePublicURL is this process's externally reachable base URL
	// (scheme://host:port, no trailing slash). Used for Redis-driven watch
	// redirects if a second API instance ever exists. Empty → redirect disabled.
	InstancePublicURL string
}

type DatabaseConfig struct {
	Host            string
	Port            int
	User            string
	Password        string
	Name            string
	SSLMode         string
	MaxOpenConns    int
	MaxIdleConns    int
	ConnMaxLifetime time.Duration
}

type JWTConfig struct {
	Secret string
	// AccessExpiry is the WEB ADMIN access-token TTL (auth_token cookie).
	// Short-lived by design; re-minted via the rotating refresh token.
	AccessExpiry time.Duration
	// RefreshExpiry is the WEB ADMIN refresh-token lifetime (refresh_token cookie,
	// rotated on every successful refresh).
	RefreshExpiry time.Duration
	// EmployeeAccessExpiry is the DESKTOP CLIENT session JWT TTL. Employees send it
	// in sync request bodies (no cookie), so it stays long-lived.
	EmployeeAccessExpiry time.Duration
}

type RedisConfig struct {
	Host     string
	Port     int
	Password string
	DB       int
}

type AdminConfig struct {
	Email    string
	Password string
	Name     string
}

type CORSConfig struct {
	AllowedOrigins []string
}

func (c *Config) ServerAddr() string {
	return fmt.Sprintf("%s:%d", c.Server.Host, c.Server.Port)
}

func (c *DatabaseConfig) DSN() string {
	return fmt.Sprintf(
		"postgres://%s:%s@%s:%d/%s?sslmode=%s",
		c.User, c.Password, c.Host, c.Port, c.Name, c.SSLMode,
	)
}

// Load reads configuration from environment variables (and .env file if present).
func Load() (*Config, error) {
	// Load .env file if it exists (don't fail if it doesn't)
	_ = godotenv.Load()

	cfg := &Config{
		Server: ServerConfig{
			Host:              getEnv("SERVER_HOST", "0.0.0.0"),
			Port:              getEnvInt("SERVER_PORT", 8080),
			InstanceID:        strings.TrimSpace(getEnv("INSTANCE_ID", "")),
			InstancePublicURL: strings.TrimRight(strings.TrimSpace(getEnv("INSTANCE_PUBLIC_URL", "")), "/"),
		},
		Database: DatabaseConfig{
			Host:            getEnv("DB_HOST", "localhost"),
			Port:            getEnvInt("DB_PORT", 5432),
			User:            getEnv("DB_USER", "alpha_ai"),
			Password:        getEnv("DB_PASSWORD", ""),
			Name:            getEnv("DB_NAME", "alpha_ai_tracker"),
			SSLMode:         getEnv("DB_SSLMODE", "disable"),
			MaxOpenConns:    getEnvInt("DB_MAX_OPEN_CONNS", 25),
			MaxIdleConns:    getEnvInt("DB_MAX_IDLE_CONNS", 10),
			ConnMaxLifetime: getEnvDuration("DB_CONN_MAX_LIFETIME", 5*time.Minute),
		},
		Redis: RedisConfig{
			Host:     getEnv("REDIS_HOST", "localhost"),
			Port:     getEnvInt("REDIS_PORT", 6379),
			Password: getEnv("REDIS_PASSWORD", ""),
			DB:       getEnvInt("REDIS_DB", 0),
		},
		JWT: JWTConfig{
			Secret:               getEnv("JWT_SECRET", ""),
			AccessExpiry:         getEnvDuration("JWT_ACCESS_EXPIRY", 15*time.Minute),
			RefreshExpiry:        getEnvDuration("JWT_REFRESH_EXPIRY", 30*24*time.Hour),
			EmployeeAccessExpiry: getEnvDuration("JWT_EMPLOYEE_ACCESS_EXPIRY", 24*time.Hour),
		},
		Admin: AdminConfig{
			Email:    getEnv("ADMIN_EMAIL", "admin@alphai.com"),
			Password: getEnv("ADMIN_PASSWORD", "AlphaAI@2024!"),
			Name:     getEnv("ADMIN_NAME", "Company Admin"),
		},
		CORS: CORSConfig{
			AllowedOrigins: getEnvSlice("CORS_ALLOWED_ORIGINS", []string{"http://localhost:3000"}),
		},
		LogLevel: getEnv("LOG_LEVEL", "info"),

		LinkStaleDays: getEnvInt("LINK_STALE_DAYS", 7),

		CIISSync: CIISSyncConfig{
			Enabled:           getEnvBool("CIIS_SYNC_ENABLED", false),
			BaseURL:           strings.TrimRight(strings.TrimSpace(getEnv("CIIS_API_URL", "")), "/"),
			APIKey:            strings.TrimSpace(getEnv("CIIS_API_KEY", "")),
			Interval:          time.Duration(getEnvInt("CIIS_SYNC_INTERVAL_SECONDS", 300)) * time.Second,
			DefaultDepartment: strings.TrimSpace(getEnv("CIIS_SYNC_DEFAULT_DEPARTMENT", "Unassigned")),
			EmployeeIDPrefix:  strings.TrimSpace(getEnv("CIIS_EMPLOYEE_ID_PREFIX", "CIIS-")),
			EmployeeIDDigits:  getEnvInt("CIIS_EMPLOYEE_ID_DIGITS", 4),
			UseCIISCode:       getEnvBool("CIIS_USE_CIIS_EMPLOYEE_CODE", false),
			CertSHA256:        strings.ToLower(strings.ReplaceAll(strings.TrimSpace(getEnv("CIIS_TLS_CERT_SHA256", "")), ":", "")),
		},

		DefaultShiftTimezone: strings.TrimSpace(getEnv("DEFAULT_SHIFT_TIMEZONE", "")),

		DlpRemovalCodeTTLMin: getEnvInt("DLP_REMOVAL_CODE_TTL_MIN", 60),

		LiveStream: LiveStreamConfig{
			Enabled:                getEnvBool("LIVE_STREAM_ENABLED", true),
			MaxStreams:             getEnvInt("LIVE_STREAM_MAX_STREAMS", 100),
			MaxWatchersPerEmployee: getEnvInt("LIVE_STREAM_MAX_WATCHERS_PER_EMPLOYEE", 10),
			IdleSec:                getEnvInt("LIVE_STREAM_IDLE_SEC", 90),
			MaxBitrateKbps:         getEnvInt("WEBRTC_MAX_BITRATE_KBPS", 8000),
			STUNURLs:               getEnvSlice("WEBRTC_STUN_URLS", []string{"stun:stun.l.google.com:19302"}),
			TURNURLs:               getEnvSlice("WEBRTC_TURN_URLS", []string{}),
			TURNUser:               getEnv("WEBRTC_TURN_USER", ""),
			TURNPass:               getEnv("WEBRTC_TURN_PASS", ""),
		},
		PresenceWS: PresenceWSConfig{
			Enabled:        getEnvBool("PRESENCE_WS_ENABLED", true),
			MaxConnections: getEnvInt("PRESENCE_WS_MAX_CONNECTIONS", 10000),
		},

		Releases: ReleasesConfig{
			Dir:                    strings.TrimSpace(getEnv("RELEASES_DIR", "setup")),
			MaxConcurrentDownloads: getEnvInt("RELEASE_DOWNLOAD_MAX_CONCURRENT", 25),
			DownloadRetryAfterSec:  getEnvInt("RELEASE_DOWNLOAD_RETRY_AFTER_SEC", 60),
		},

		ScreenGuard: ScreenGuardConfig{
			ModelsDir:        strings.TrimSpace(getEnv("SCREEN_GUARD_MODELS_DIR", "models")),
			MediaDir:         strings.TrimSpace(getEnv("SCREEN_GUARD_MEDIA_DIR", "media/screen_guard")),
			MaxSnapshotBytes: getEnvInt64("SCREEN_GUARD_MAX_SNAPSHOT_BYTES", 2<<20),
		},

		CameraAttendance: CameraAttendanceConfig{
			WorkerAPIKey:     strings.TrimSpace(getEnv("CAMERA_WORKER_API_KEY", "")),
			MediaDir:         strings.TrimSpace(getEnv("CAMERA_ATTENDANCE_MEDIA_DIR", "media/camera_attendance")),
			MaxSnapshotBytes: getEnvInt64("CAMERA_ATTENDANCE_MAX_SNAPSHOT_BYTES", 2<<20),
			GateEnabled:      getEnvBool("CAMERA_ATTENDANCE_GATE_ENABLED", true),
			DedupSec:         getEnvInt("CAMERA_ATTENDANCE_DEDUP_SEC", 60),
			MatchThreshold:   getEnvFloat("CAMERA_MATCH_THRESHOLD", 0.45),
			MatchMargin:      getEnvFloat("CAMERA_MATCH_MARGIN", 0.05),
			MinFacePx:        getEnvInt("CAMERA_MIN_FACE_PX", 40),
			FrameIntervalMs:  getEnvInt("CAMERA_FRAME_INTERVAL_MS", 500),
			ConfirmHits:      getEnvInt("CAMERA_CONFIRM_HITS", 2),
		},

		CCTV: CCTVConfig{
			CredentialKey:        strings.TrimSpace(getEnv("CCTV_CREDENTIAL_KEY", "")),
			ProbeTimeoutSec:      getEnvInt("CCTV_PROBE_TIMEOUT_SEC", 5),
			ProbeConcurrency:     getEnvInt("CCTV_PROBE_CONCURRENCY", 8),
			HealthIntervalSec:    getEnvInt("CCTV_HEALTH_INTERVAL_SEC", 300),
			LiveMaxCameras:       getEnvInt("CCTV_LIVE_MAX_CAMERAS", 64),
			LiveMaxViewers:       getEnvInt("CCTV_LIVE_MAX_VIEWERS_PER_CAMERA", 8),
			ControlRoomMaxViewer: getEnvInt("CONTROL_ROOM_MAX_VIEWERS", 2),
			FFmpegPath:           strings.TrimSpace(getEnv("CCTV_FFMPEG_PATH", "")),
			TranscodeMaxWidth:    getEnvInt("CCTV_TRANSCODE_MAX_WIDTH", 1280),
			TranscodeKbps:        getEnvInt("CCTV_TRANSCODE_KBPS", 2000),
			TranscodeEncoder:     strings.TrimSpace(getEnv("CCTV_TRANSCODE_ENCODER", "h264_nvenc")),
		},

		Screenshots: ScreenshotsConfig{
			Dir:            strings.TrimSpace(getEnv("SCREENSHOTS_DIR", "media/screenshots")),
			MaxUploadBytes: getEnvInt64("SCREENSHOTS_MAX_UPLOAD_BYTES", 2<<20),
		},

		Backup: BackupConfig{
			Dir:           strings.TrimSpace(getEnv("BACKUP_DIR", "media/backups")),
			ResticPath:    strings.TrimSpace(getEnv("RESTIC_PATH", "restic")),
			MaxConcurrent: getEnvInt("BACKUP_MAX_CONCURRENT", 10),
			RetryAfterSec: getEnvInt("BACKUP_RETRY_AFTER_SEC", 300),
			CredentialKey: strings.TrimSpace(getEnv("BACKUP_CREDENTIAL_KEY", "")),
			PruneHourUTC:  getEnvInt("BACKUP_PRUNE_HOUR_UTC", 2),
		},
		OSUpdates: OSUpdatesConfig{
			Dir:                   strings.TrimSpace(getEnv("OS_UPDATES_DIR", "updates")),
			DownloadMaxConcurrent: getEnvInt("OS_UPDATES_DOWNLOAD_MAX_CONCURRENT", 8),
			DownloadRetryAfterSec: getEnvInt("OS_UPDATES_DOWNLOAD_RETRY_AFTER_SEC", 120),
			CheckEveryMin:         getEnvInt("OS_UPDATES_CHECK_EVERY_MIN", 30),
		},
		LoginSecurity: LoginSecurityConfig{
			TwoFactorKey:   strings.TrimSpace(getEnv("LOGIN_2FA_KEY", "")),
			Issuer:         strings.TrimSpace(getEnv("LOGIN_2FA_ISSUER", "Alpha Console")),
			SkewSteps:      getEnvInt("LOGIN_2FA_SKEW_STEPS", 1),
			TrustedProxies: getEnv("TRUSTED_PROXIES", ""),
			ResetEmail:     strings.TrimSpace(getEnv("LOGIN_2FA_RESET_EMAIL", "")),
			ConsoleOnlyOff: getEnvBool("LOGIN_CONSOLE_ONLY_OFF", false),
		},
		OSDeploy: OSDeployConfig{
			Enabled:      getEnvBool("PXE_ENABLED", false),
			ServerIP:     strings.TrimSpace(getEnv("PXE_SERVER_IP", "")),
			HTTPBase:     strings.TrimRight(strings.TrimSpace(getEnv("PXE_HTTP_BASE", "")), "/"),
			BootDir:      strings.TrimSpace(getEnv("PXE_BOOT_DIR", "media/pxe/boot")),
			SourceDir:    strings.TrimSpace(getEnv("PXE_SOURCE_DIR", "media/pxe/windows")),
			SMBShare:     strings.TrimSpace(getEnv("PXE_SMB_SHARE", "")),
			SMBUser:      strings.TrimSpace(getEnv("PXE_SMB_USER", "")),
			SMBPassword:  getEnv("PXE_SMB_PASSWORD", ""),
			UEFIBootFile: strings.TrimSpace(getEnv("PXE_UEFI_BOOTFILE", "snponly.efi")),
			BIOSBootFile: strings.TrimSpace(getEnv("PXE_BIOS_BOOTFILE", "undionly.kpxe")),
			Language:     strings.TrimSpace(getEnv("PXE_LANGUAGE", "en-US")),
			TFTPDir:      strings.TrimSpace(getEnv("PXE_TFTP_DIR", "media/pxe/tftp")),
			UEFIMode:     strings.ToLower(strings.TrimSpace(getEnv("PXE_UEFI_MODE", "signed"))),
			DHCPRange:    strings.TrimSpace(getEnv("PXE_DHCP_RANGE", "")),
			DriversDir:   strings.TrimSpace(getEnv("PXE_DRIVERS_DIR", "media/pxe/drivers")),
		},
		Wallpaper: WallpaperConfig{
			MediaDir:              strings.TrimSpace(getEnv("WALLPAPER_MEDIA_DIR", "media/wallpaper")),
			MaxUploadBytes:        getEnvInt64("WALLPAPER_MAX_UPLOAD_BYTES", 10<<20),
			DownloadMaxConcurrent: getEnvInt("WALLPAPER_DOWNLOAD_MAX_CONCURRENT", 25),
			DownloadRetryAfterSec: getEnvInt("WALLPAPER_DOWNLOAD_RETRY_AFTER_SEC", 10),
		},

		Face: FaceConfig{
			Dir:                   strings.TrimSpace(getEnv("FACE_MEDIA_DIR", "media/faces")),
			MaxUploadBytes:        getEnvInt64("FACE_MAX_UPLOAD_BYTES", 3<<20),
			MaxFilesPerJob:        getEnvInt("FACE_MAX_FILES_PER_JOB", 16),
			WorkerAPIKey:          strings.TrimSpace(getEnv("FACE_WORKER_API_KEY", "")),
			WorkerURL:             strings.TrimRight(strings.TrimSpace(getEnv("FACE_WORKER_URL", "http://127.0.0.1:8010")), "/"),
			EmbeddingKeySecret:    strings.TrimSpace(getEnv("FACE_EMBEDDING_KEY", "")),
			ModelsDir:             strings.TrimSpace(getEnv("FACE_MODELS_DIR", "models")),
			BuffaloDetPackagePath: strings.TrimSpace(getEnv("FACE_BUFFALO_DET_ONNX", "models/det_10g.onnx")),
			BuffaloRecPackagePath: strings.TrimSpace(getEnv("FACE_BUFFALO_REC_ONNX", "models/w600k_r50.onnx")),
		},

		Scale: ScaleConfig{
			AsynqEnabled:          getEnvBool("ASYNQ_ENABLED", true),
			AsynqEmbed:            getEnvBool("ASYNQ_EMBED", true),
			AsynqConcurrency:      getEnvInt("ASYNQ_CONCURRENCY", 8),
			SyncMaxConcurrent:     getEnvInt("SYNC_MAX_CONCURRENT", 0), // 0 → derive from DB pool
			LoginRPS:              getEnvFloat("RATE_LIMIT_LOGIN_RPS", 2),
			LoginBurst:            getEnvInt("RATE_LIMIT_LOGIN_BURST", 5),
			SyncRPS:               getEnvFloat("RATE_LIMIT_SYNC_RPS", 30),
			SyncBurst:             getEnvInt("RATE_LIMIT_SYNC_BURST", 60),
			ScreenshotUploadRPS:   getEnvFloat("RATE_LIMIT_SCREENSHOT_RPS", 40),
			ScreenshotUploadBurst: getEnvInt("RATE_LIMIT_SCREENSHOT_BURST", 80),
			AdminSearchRPS:        getEnvFloat("RATE_LIMIT_ADMIN_RPS", 20),
			AdminSearchBurst:      getEnvInt("RATE_LIMIT_ADMIN_BURST", 40),
			DashboardCacheTTLSec:  getEnvInt("DASHBOARD_CACHE_TTL_SEC", 20),
			SessionSweepSec:       getEnvInt("SESSION_SWEEP_INTERVAL_SECONDS", 60),
		},
	}

	if cfg.Scale.SyncMaxConcurrent <= 0 {
		cfg.Scale.SyncMaxConcurrent = int(syncMaxFromPool(cfg.Database.MaxOpenConns))
	}
	if cfg.Scale.AsynqConcurrency < 1 {
		cfg.Scale.AsynqConcurrency = 4
	}
	if cfg.LiveStream.MaxStreams < 1 {
		cfg.LiveStream.MaxStreams = 100
	}

	if cfg.Database.Password == "" {
		return nil, fmt.Errorf("DB_PASSWORD is required")
	}
	if cfg.JWT.Secret == "" {
		return nil, fmt.Errorf("JWT_SECRET is required")
	}
	if cfg.CCTV.CredentialKey == "" {
		cfg.CCTV.CredentialKey = cfg.JWT.Secret
	}
	if cfg.Backup.CredentialKey == "" {
		cfg.Backup.CredentialKey = cfg.CCTV.CredentialKey
	}
	if cfg.Face.EmbeddingKeySecret == "" {
		cfg.Face.EmbeddingKeySecret = cfg.JWT.Secret
	}
	if cfg.OSDeploy.ServerIP == "" && net.ParseIP(cfg.Server.Host).To4() != nil && cfg.Server.Host != "0.0.0.0" {
		cfg.OSDeploy.ServerIP = cfg.Server.Host
	}
	if cfg.OSDeploy.HTTPBase == "" && cfg.OSDeploy.ServerIP != "" {
		cfg.OSDeploy.HTTPBase = fmt.Sprintf("http://%s:%d", cfg.OSDeploy.ServerIP, cfg.Server.Port)
	}

	return cfg, nil
}

func syncMaxFromPool(maxOpenConns int) int64 {
	if maxOpenConns < 4 {
		return 2
	}
	n := int64(maxOpenConns) * 3 / 5
	if n < 2 {
		return 2
	}
	return n
}

func getEnvFloat(key string, fallback float64) float64 {
	if v := os.Getenv(key); v != "" {
		if f, err := strconv.ParseFloat(v, 64); err == nil {
			return f
		}
	}
	return fallback
}

func getEnv(key, fallback string) string {
	if v := os.Getenv(key); v != "" {
		return v
	}
	return fallback
}

func getEnvInt(key string, fallback int) int {
	if v := os.Getenv(key); v != "" {
		if i, err := strconv.Atoi(v); err == nil {
			return i
		}
	}
	return fallback
}

func getEnvInt64(key string, fallback int64) int64 {
	if v := os.Getenv(key); v != "" {
		if i, err := strconv.ParseInt(v, 10, 64); err == nil {
			return i
		}
	}
	return fallback
}

// CIISSyncConfig controls the CIIS → Alpha employee pull (jobs.CIISEmployeeSync).
type CIISSyncConfig struct {
	Enabled           bool
	BaseURL           string        // e.g. http://127.0.0.1:8000 (CIIS backend, no trailing slash)
	APIKey            string        // CIIS ALPHA_INTEGRATION_API_KEY
	Interval          time.Duration // time between pulls
	DefaultDepartment string        // used when CIIS has no department for a person
	EmployeeIDPrefix  string        // Alpha employee_id = <prefix><CIIS record number, zero-padded>
	EmployeeIDDigits  int           // padding width: 4 → CIIS-0001
	UseCIISCode       bool          // true = use CIIS's own Employee ID field when filled in
	// CertSHA256 pins the CIIS HTTPS certificate (hex SHA-256 of the certificate, colons
	// allowed). CIIS uses a self-signed certificate; when set, only that certificate is
	// accepted. Empty = normal certificate checking.
	CertSHA256 string
}

func getEnvBool(key string, fallback bool) bool {
	v := os.Getenv(key)
	if v == "" {
		return fallback
	}
	switch strings.ToLower(strings.TrimSpace(v)) {
	case "1", "true", "yes", "on":
		return true
	case "0", "false", "no", "off":
		return false
	default:
		return fallback
	}
}

func getEnvDuration(key string, fallback time.Duration) time.Duration {
	if v := os.Getenv(key); v != "" {
		if d, err := time.ParseDuration(v); err == nil {
			return d
		}
	}
	return fallback
}

func getEnvSlice(key string, fallback []string) []string {
	if v := os.Getenv(key); v != "" {
		parts := splitAndTrim(v, ",")
		if len(parts) > 0 {
			return parts
		}
	}
	return fallback
}

func splitAndTrim(s, sep string) []string {
	var result []string
	for _, p := range split(s, sep) {
		p = trimSpace(p)
		if p != "" {
			result = append(result, p)
		}
	}
	return result
}

// Simple helpers to avoid importing strings package in config
func split(s, sep string) []string {
	var result []string
	start := 0
	for i := 0; i < len(s)-len(sep)+1; i++ {
		if s[i:i+len(sep)] == sep {
			result = append(result, s[start:i])
			start = i + len(sep)
		}
	}
	result = append(result, s[start:])
	return result
}

func trimSpace(s string) string {
	start, end := 0, len(s)
	for start < end && (s[start] == ' ' || s[start] == '\t' || s[start] == '\n' || s[start] == '\r') {
		start++
	}
	for end > start && (s[end-1] == ' ' || s[end-1] == '\t' || s[end-1] == '\n' || s[end-1] == '\r') {
		end--
	}
	return s[start:end]
}
