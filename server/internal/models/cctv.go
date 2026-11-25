package models

import "time"

// CCTV camera / NVR health states written by the RTSP probe.
const (
	CCTVStatusUnknown    = "unknown"
	CCTVStatusOnline     = "online"
	CCTVStatusOffline    = "offline"
	CCTVStatusAuthFailed = "auth_failed"
	CCTVStatusNotFound   = "not_found"
	CCTVStatusError      = "error"
)

// CCTVSite is a physical location that holds one or more NVRs.
type CCTVSite struct {
	ID        int64
	Name      string
	Address   string
	Timezone  string
	Notes     string
	CreatedAt time.Time
	UpdatedAt time.Time

	// Projected counts (live rows only).
	NVRCount    int
	CameraCount int
	OnlineCount int
}

// CCTVNVR is a recorder reached over RTSP on port 554 (TCP); cameras are its channels.
// Vendor is detected by the server (URL style), not typed by the admin.
type CCTVNVR struct {
	ID             int64
	SiteID         int64
	SiteName       string
	Name           string
	Vendor         string
	Host           string
	Username       string
	PasswordCipher []byte
	PasswordNonce  []byte
	Status         string
	LastCheckedAt  *time.Time
	LastError      string
	Notes          string
	CreatedAt      time.Time
	UpdatedAt      time.Time

	CameraCount int
	OnlineCount int
}

// CCTVCamera is one channel/stream of an NVR, reached with the NVR's login.
type CCTVCamera struct {
	ID            int64
	NVRID         int64
	Name          string
	Channel       int
	Stream        string
	Status        string
	Codec         string
	AudioCodec    string
	LastLatencyMs *int
	LastCheckedAt *time.Time
	LastError     string
	Notes         string
	CreatedAt     time.Time
	UpdatedAt     time.Time

	// Joined parent (connection settings + labels).
	NVR      CCTVNVR
	SiteID   int64
	SiteName string
}

// CCTVProbeUpdate is the health result written back to a camera / NVR row.
type CCTVProbeUpdate struct {
	Status     string
	Codec      string
	AudioCodec string
	LatencyMs  *int
	Error      string
	CheckedAt  time.Time
}
