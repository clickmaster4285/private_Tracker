package models

import "time"

// OrgRuntimeSettings is the single-row fleet policy for runtime feature switches
// (web Settings → Tracking). Env remains deploy defaults / hybrid emergency floor.
type OrgRuntimeSettings struct {
	UsbBlock          bool `json:"usbBlock"`
	FileTransferBlock bool `json:"fileTransferBlock"`
	NetworkLockdown   bool `json:"networkLockdown"`
	AppBlock          bool `json:"appBlock"`
	FaceVerify        bool `json:"faceVerify"`
	ScreenGuard       bool `json:"screenGuard"`
	Webcam            bool `json:"webcam"`
	Screenshots       bool `json:"screenshots"`
	LiveStream        bool `json:"liveStream"`
	Antivirus         bool `json:"antivirus"`
	CameraGate        bool `json:"cameraGate"`
	LoginReboot       bool `json:"loginReboot"`
	LogonHours        bool `json:"logonHours"`
	PolicyGate        bool `json:"policyGate"`
	DlpEnabled        bool `json:"dlpEnabled"`
	// Browser download / upload blocking (Runtime Policies, migration 096). fileTransferBlock is
	// kept = downloadBlock || uploadBlock for PCs on older trackers.
	DownloadBlock bool `json:"downloadBlock"`
	UploadBlock   bool `json:"uploadBlock"`
	// Port Control (Device Specs → Ports) on the PCs (migration 102). Replaces the PC-local
	// ALPHA_DLP_PORT_BLOCK switch.
	PortBlock bool `json:"portBlock"`
	// ScreenGuard v3.1 wearables (migration 107): alert on a wristwatch / smartwatch and on
	// earbuds / handsfree. Need ScreenGuard on.
	ScreenGuardWatch   bool `json:"screenguardWatch"`
	ScreenGuardEarbuds bool `json:"screenguardEarbuds"`
	// PC clock + time zone set from the API server (migration 110). Default on.
	ClockSync bool `json:"clockSync"`
	// Block screenshots & screen recording on the PCs (migration 111). Default on.
	ScreenCaptureBlock bool `json:"screenCaptureBlock"`
	// Alert when a fixed disk is removed / added / changed (migration 121). Default on.
	DiskChangeAlerts bool `json:"diskChangeAlerts"`
	// Speaker siren for unusual activity while the PC is offline from the server (migration 121). Default on.
	OfflineTamperSiren bool `json:"offlineTamperSiren"`
	// Alert when a PC connects / tries to connect to Wi-Fi (migration 123). Default on.
	WifiAlerts bool `json:"wifiAlerts"`
	// Switch the PCs' Wi-Fi adapters off (migration 123). Default off.
	WifiBlock bool `json:"wifiBlock"`
	// On-screen watermark (officer / seat / time) on the PCs (migration 128). Default on.
	Watermark bool `json:"watermark"`
	UpdatedAt          time.Time `json:"updatedAt"`
	UpdatedBy          *string   `json:"updatedBy,omitempty"`
}

// ClientFlagsWire is the camelCase object embedded in a published DLP policy bundle.
type ClientFlagsWire struct {
	UsbBlock          bool `json:"usbBlock"`
	FileTransferBlock bool `json:"fileTransferBlock"`
	NetworkLockdown   bool `json:"networkLockdown"`
	AppBlock          bool `json:"appBlock"`
	FaceVerify        bool `json:"faceVerify"`
	ScreenGuard       bool `json:"screenGuard"`
	Webcam            bool `json:"webcam"`
	Screenshots       bool `json:"screenshots"`
	LiveStream        bool `json:"liveStream"`
	Antivirus         bool `json:"antivirus"`
	CameraGate        bool `json:"cameraGate"`
	LoginReboot       bool `json:"loginReboot"`
	LogonHours        bool `json:"logonHours"`
	PolicyGate        bool `json:"policyGate"`
	DlpEnabled        bool `json:"dlpEnabled"`
	DownloadBlock     bool `json:"downloadBlock"`
	UploadBlock       bool `json:"uploadBlock"`
	// nil = a version published before migration 102: omitted, the PC keeps its local switch.
	PortBlock *bool `json:"portBlock,omitempty"`
	// nil = a version published before migration 107: omitted, the PC uses its default (on).
	ScreenGuardWatch   *bool `json:"screenguardWatch,omitempty"`
	ScreenGuardEarbuds *bool `json:"screenguardEarbuds,omitempty"`
	// nil = a version published before migration 110: omitted, the PC uses its default (on).
	ClockSync *bool `json:"clockSync,omitempty"`
	// nil = a version published before migration 111: omitted, the PC leaves screen capture alone.
	ScreenCaptureBlock *bool `json:"screenCaptureBlock,omitempty"`
	// nil = published before migration 121: omitted, the PC uses its default (on).
	DiskChangeAlerts   *bool `json:"diskChangeAlerts,omitempty"`
	OfflineTamperSiren *bool `json:"offlineTamperSiren,omitempty"`
	// nil = published before migration 123: omitted, the PC uses its default (alerts on, block off).
	WifiAlerts *bool `json:"wifiAlerts,omitempty"`
	WifiBlock  *bool `json:"wifiBlock,omitempty"`
	// nil = published before migration 128: omitted, the PC uses its default (watermark on).
	Watermark *bool `json:"watermark,omitempty"`
}

func (s OrgRuntimeSettings) ToWire() ClientFlagsWire {
	port := s.PortBlock
	watch, earbuds, clock, capture := s.ScreenGuardWatch, s.ScreenGuardEarbuds, s.ClockSync, s.ScreenCaptureBlock
	disk, siren := s.DiskChangeAlerts, s.OfflineTamperSiren
	wifiAlerts, wifiBlock := s.WifiAlerts, s.WifiBlock
	watermark := s.Watermark
	return ClientFlagsWire{
		UsbBlock:           s.UsbBlock,
		FileTransferBlock:  s.DownloadBlock || s.UploadBlock,
		NetworkLockdown:    s.NetworkLockdown,
		AppBlock:           s.AppBlock,
		FaceVerify:         s.FaceVerify,
		ScreenGuard:        s.ScreenGuard,
		Webcam:             s.Webcam,
		Screenshots:        s.Screenshots,
		LiveStream:         s.LiveStream,
		Antivirus:          s.Antivirus,
		CameraGate:         s.CameraGate,
		LoginReboot:        s.LoginReboot,
		LogonHours:         s.LogonHours,
		PolicyGate:         s.PolicyGate,
		DlpEnabled:         s.DlpEnabled,
		DownloadBlock:      s.DownloadBlock,
		UploadBlock:        s.UploadBlock,
		PortBlock:          &port,
		ScreenGuardWatch:   &watch,
		ScreenGuardEarbuds: &earbuds,
		ClockSync:          &clock,
		ScreenCaptureBlock: &capture,
		DiskChangeAlerts:   &disk,
		OfflineTamperSiren: &siren,
		WifiAlerts:         &wifiAlerts,
		WifiBlock:          &wifiBlock,
		Watermark:          &watermark,
	}
}
