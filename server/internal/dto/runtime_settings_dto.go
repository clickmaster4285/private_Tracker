package dto

import "github.com/alpha-ai-tracker/server/internal/models"

// RuntimeSettingsResponse is GET /api/v1/settings/runtime.
type RuntimeSettingsResponse struct {
	models.OrgRuntimeSettings
	// Hybrid keys also honour local ALPHA_* kill-switches on each PC.
	HybridKeys []string `json:"hybridKeys"`
}

// UpdateRuntimeSettingsRequest is PUT /api/v1/settings/runtime (partial OK).
type UpdateRuntimeSettingsRequest struct {
	UsbBlock           *bool `json:"usbBlock"`
	FileTransferBlock  *bool `json:"fileTransferBlock"`
	NetworkLockdown    *bool `json:"networkLockdown"`
	AppBlock           *bool `json:"appBlock"`
	FaceVerify         *bool `json:"faceVerify"`
	ScreenGuard        *bool `json:"screenGuard"`
	Webcam             *bool `json:"webcam"`
	Screenshots        *bool `json:"screenshots"`
	LiveStream         *bool `json:"liveStream"`
	Antivirus          *bool `json:"antivirus"`
	CameraGate         *bool `json:"cameraGate"`
	LoginReboot        *bool `json:"loginReboot"`
	LogonHours         *bool `json:"logonHours"`
	PolicyGate         *bool `json:"policyGate"`
	DlpEnabled         *bool `json:"dlpEnabled"`
	DownloadBlock      *bool `json:"downloadBlock"`
	UploadBlock        *bool `json:"uploadBlock"`
	PortBlock          *bool `json:"portBlock"`
	ScreenGuardWatch   *bool `json:"screenguardWatch"`
	ScreenGuardEarbuds *bool `json:"screenguardEarbuds"`
	ClockSync          *bool `json:"clockSync"`
	ScreenCaptureBlock *bool `json:"screenCaptureBlock"`
	DiskChangeAlerts   *bool `json:"diskChangeAlerts"`
	OfflineTamperSiren *bool `json:"offlineTamperSiren"`
	WifiAlerts         *bool `json:"wifiAlerts"`
	WifiBlock          *bool `json:"wifiBlock"`
	Watermark          *bool `json:"watermark"`
}
