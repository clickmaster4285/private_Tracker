//go:build windows

package cctvstream

import (
	"os/exec"
	"syscall"
)

// hideWindow keeps FFmpeg from opening a console window when the API runs as a desktop app.
func hideWindow(cmd *exec.Cmd) {
	cmd.SysProcAttr = &syscall.SysProcAttr{HideWindow: true, CreationFlags: 0x08000000} // CREATE_NO_WINDOW
}
