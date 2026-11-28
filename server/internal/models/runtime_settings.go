package models

import "time"

// OrgRuntimeSettings is the single-row fleet policy for runtime feature switches
// (web Settings → Tracking). Env remains deploy defaults / hybrid emergency floor.
type OrgRuntimeSettings struct {
	UsbBlock           bool       `json:"usbBlock"`
	FileTransferBlock  bool       `json:"fileTransferBlock"`
	NetworkLockdown    bool       `json:"networkLockdown"`
	AppBlock           bool       `json:"appBlock"`
	FaceVerify         bool       `json:"faceVerify"`
	ScreenGuard        bool       `json:"screenGuard"`
	Webcam             bool       `json:"webcam"`
	Screenshots        bool       `json:"screenshots"`
	LiveStream         bool       `json:"liveStream"`
	Antivirus          bool       `json:"antivirus"`
	CameraGate         bool       `json:"cameraGate"`
	LoginReboot        bool       `json:"loginReboot"`
	LogonHours         bool       `json:"logonHours"`
	PolicyGate         bool       `json:"policyGate"`
	DlpEnabled         bool       `json:"dlpEnabled"`
	UpdatedAt          time.Time  `json:"updatedAt"`
	UpdatedBy          *string    `json:"updatedBy,omitempty"`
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
}

func (s OrgRuntimeSettings) ToWire() ClientFlagsWire {
	return ClientFlagsWire{
		UsbBlock:          s.UsbBlock,
		FileTransferBlock: s.FileTransferBlock,
		NetworkLockdown:   s.NetworkLockdown,
		AppBlock:          s.AppBlock,
		FaceVerify:        s.FaceVerify,
		ScreenGuard:       s.ScreenGuard,
		Webcam:            s.Webcam,
		Screenshots:       s.Screenshots,
		LiveStream:        s.LiveStream,
		Antivirus:         s.Antivirus,
		CameraGate:        s.CameraGate,
		LoginReboot:       s.LoginReboot,
		LogonHours:        s.LogonHours,
		PolicyGate:        s.PolicyGate,
		DlpEnabled:        s.DlpEnabled,
	}
}
