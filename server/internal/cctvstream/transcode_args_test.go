package cctvstream

import (
	"strings"
	"testing"
)

func TestNvidiaTranscodeUsesGPU(t *testing.T) {
	m := NewManager(Config{TranscodeMaxWidth: 1280, TranscodeKbps: 2000}, nil, nil)
	args := m.ffmpegArgs("rtsp://cam/main")
	joined := strings.Join(args, " ")
	for _, want := range []string{
		"-hwaccel cuda",
		"-hwaccel_output_format cuda",
		"scale_cuda=w='min(1280,iw)'",
		"-c:v h264_nvenc",
		"-preset p1",
		"-tune ull",
		"-f h264 pipe:1",
	} {
		if !strings.Contains(joined, want) {
			t.Fatalf("missing %q in:\n%s", want, joined)
		}
	}
	if strings.Contains(joined, "libx264") {
		t.Fatalf("GPU path still mentions libx264: %s", joined)
	}
	hw := indexArg(args, "-hwaccel")
	in := indexArg(args, "-i")
	if hw < 0 || in < 0 || hw > in {
		t.Fatalf("cuda hwaccel must come before -i: %v", args)
	}
}

func TestExplicitLibx264StaysOnCPU(t *testing.T) {
	m := NewManager(Config{TranscodeEncoder: "libx264", TranscodeMaxWidth: 1280, TranscodeKbps: 2000}, nil, nil)
	args := m.ffmpegArgs("rtsp://cam/main")
	joined := strings.Join(args, " ")
	if !strings.Contains(joined, "-c:v libx264") {
		t.Fatalf("expected libx264, got %s", joined)
	}
	if strings.Contains(joined, "h264_nvenc") || strings.Contains(joined, "-hwaccel") {
		t.Fatalf("libx264 path picked up GPU flags: %s", joined)
	}
}

func indexArg(args []string, name string) int {
	for i, a := range args {
		if a == name {
			return i
		}
	}
	return -1
}
