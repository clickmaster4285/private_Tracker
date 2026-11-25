package dto

import "time"

// ── Sites ────────────────────────────────────────────────────────────────

type CCTVSiteRequest struct {
	Name     string `json:"name"`
	Address  string `json:"address"`
	Timezone string `json:"timezone"`
	Notes    string `json:"notes"`
}

type CCTVSiteResponse struct {
	ID          int64     `json:"id"`
	Name        string    `json:"name"`
	Address     string    `json:"address"`
	Timezone    string    `json:"timezone"`
	Notes       string    `json:"notes"`
	NVRCount    int       `json:"nvrCount"`
	CameraCount int       `json:"cameraCount"`
	OnlineCount int       `json:"onlineCount"`
	CreatedAt   time.Time `json:"createdAt"`
	UpdatedAt   time.Time `json:"updatedAt"`
}

type CCTVSiteListResponse struct {
	Sites []CCTVSiteResponse `json:"sites"`
	Total int                `json:"total"`
}

// ── NVRs ─────────────────────────────────────────────────────────────────

// CCTVNVRRequest is used for create and update. On update a nil Password keeps the
// stored one; "" clears it.
type CCTVNVRRequest struct {
	SiteID       int64   `json:"siteId"`
	Name         string  `json:"name"`
	Vendor       string  `json:"vendor"`
	Host         string  `json:"host"`
	RTSPPort     int     `json:"rtspPort"`
	HTTPPort     int     `json:"httpPort"`
	Username     string  `json:"username"`
	Password     *string `json:"password"`
	ChannelCount int     `json:"channelCount"`
	PathTemplate string  `json:"pathTemplate"`
	Transport    string  `json:"transport"`
	Enabled      *bool   `json:"enabled"`
	Notes        string  `json:"notes"`
}

type CCTVNVRResponse struct {
	ID            int64      `json:"id"`
	SiteID        int64      `json:"siteId"`
	SiteName      string     `json:"siteName"`
	Name          string     `json:"name"`
	Vendor        string     `json:"vendor"`
	Host          string     `json:"host"`
	RTSPPort      int        `json:"rtspPort"`
	HTTPPort      int        `json:"httpPort"`
	Username      string     `json:"username"`
	HasPassword   bool       `json:"hasPassword"`
	ChannelCount  int        `json:"channelCount"`
	PathTemplate  string     `json:"pathTemplate"`
	Transport     string     `json:"transport"`
	Enabled       bool       `json:"enabled"`
	Status        string     `json:"status"`
	LastCheckedAt *time.Time `json:"lastCheckedAt"`
	LastError     string     `json:"lastError"`
	Notes         string     `json:"notes"`
	CameraCount   int        `json:"cameraCount"`
	OnlineCount   int        `json:"onlineCount"`
	// Example stream URL (channel 1, main) with the password masked.
	SampleRTSPURL string    `json:"sampleRtspUrl"`
	CreatedAt     time.Time `json:"createdAt"`
	UpdatedAt     time.Time `json:"updatedAt"`
}

type CCTVNVRListResponse struct {
	NVRs  []CCTVNVRResponse `json:"nvrs"`
	Total int               `json:"total"`
}

// CCTVScanRequest probes channels 1..channelCount of an NVR over RTSP.
type CCTVScanRequest struct {
	Stream        string `json:"stream"`        // main | sub (default main)
	CreateMissing bool   `json:"createMissing"` // add a camera for every channel that answers
}

type CCTVScanChannel struct {
	Channel    int    `json:"channel"`
	Status     string `json:"status"`
	Codec      string `json:"codec,omitempty"`
	AudioCodec string `json:"audioCodec,omitempty"`
	LatencyMs  int    `json:"latencyMs"`
	Error      string `json:"error,omitempty"`
	CameraID   *int64 `json:"cameraId,omitempty"`
	Created    bool   `json:"created"`
}

type CCTVScanResponse struct {
	NVRID    int64             `json:"nvrId"`
	Stream   string            `json:"stream"`
	Online   int               `json:"online"`
	Created  int               `json:"created"`
	Channels []CCTVScanChannel `json:"channels"`
}

// ── Cameras ──────────────────────────────────────────────────────────────

// CCTVCameraRequest is used for create and update. Password: nil keeps, "" clears.
type CCTVCameraRequest struct {
	NVRID    int64   `json:"nvrId"`
	Name     string  `json:"name"`
	Channel  int     `json:"channel"`
	Stream   string  `json:"stream"`
	RTSPURL  string  `json:"rtspUrl"` // optional full override; creds in it are moved to username/password
	Username string  `json:"username"`
	Password *string `json:"password"`
	Enabled  *bool   `json:"enabled"`
	Notes    string  `json:"notes"`
}

type CCTVCameraResponse struct {
	ID            int64      `json:"id"`
	NVRID         int64      `json:"nvrId"`
	NVRName       string     `json:"nvrName"`
	SiteID        int64      `json:"siteId"`
	SiteName      string     `json:"siteName"`
	Name          string     `json:"name"`
	Channel       int        `json:"channel"`
	Stream        string     `json:"stream"`
	RTSPURL       string     `json:"rtspUrl"` // effective URL, password masked
	URLOverride   string     `json:"urlOverride"`
	Username      string     `json:"username"`
	HasPassword   bool       `json:"hasPassword"`
	Enabled       bool       `json:"enabled"`
	Status        string     `json:"status"`
	Codec         string     `json:"codec"`
	AudioCodec    string     `json:"audioCodec"`
	LastLatencyMs *int       `json:"lastLatencyMs"`
	LastCheckedAt *time.Time `json:"lastCheckedAt"`
	LastError     string     `json:"lastError"`
	Notes         string     `json:"notes"`
	CreatedAt     time.Time  `json:"createdAt"`
	UpdatedAt     time.Time  `json:"updatedAt"`
}

type CCTVCameraListResponse struct {
	Data       []CCTVCameraResponse `json:"data"`
	Total      int                  `json:"total"`
	Page       int                  `json:"page"`
	PerPage    int                  `json:"perPage"`
	TotalPages int                  `json:"totalPages"`
}

type CCTVCameraListQuery struct {
	SiteID  int64
	NVRID   int64
	Status  string
	Search  string
	Page    int
	PerPage int
}

// CCTVTestResponse is the result of one on-demand RTSP probe.
type CCTVTestResponse struct {
	Status     string    `json:"status"`
	StatusCode int       `json:"statusCode,omitempty"`
	Codec      string    `json:"codec,omitempty"`
	AudioCodec string    `json:"audioCodec,omitempty"`
	LatencyMs  int       `json:"latencyMs"`
	Error      string    `json:"error,omitempty"`
	RTSPURL    string    `json:"rtspUrl"` // masked
	CheckedAt  time.Time `json:"checkedAt"`
}

type CCTVSummaryResponse struct {
	Sites      int `json:"sites"`
	NVRs       int `json:"nvrs"`
	Cameras    int `json:"cameras"`
	Online     int `json:"online"`
	Offline    int `json:"offline"`
	AuthFailed int `json:"authFailed"`
	Unknown    int `json:"unknown"`
}
