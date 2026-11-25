//go:build !windows

package cctvstream

import "os/exec"

func hideWindow(*exec.Cmd) {}
