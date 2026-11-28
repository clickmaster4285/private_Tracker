package cctvstream

import (
	"bufio"
	"bytes"
	"fmt"
	"io"
	"log"
	"net/url"
	"os/exec"
	"strconv"
	"strings"
	"sync"
	"time"

	"github.com/pion/rtp"
	"github.com/pion/rtp/codecs"
)

// ResolveFFmpeg returns the FFmpeg executable to use ("" = conversion disabled).
// configured: CCTV_FFMPEG_PATH — "off" disables, empty means "ffmpeg" on PATH.
func ResolveFFmpeg(configured string) string {
	configured = strings.TrimSpace(configured)
	if strings.EqualFold(configured, "off") {
		return ""
	}
	if configured == "" {
		configured = "ffmpeg"
	}
	p, err := exec.LookPath(configured)
	if err != nil {
		log.Printf("[cctv-live] FFmpeg not found (%q): H.265 cameras cannot be shown in the browser", configured)
		return ""
	}
	return p
}

// ffmpegArgs builds: RTSP (TCP) in → H.264 baseline Annex-B on stdout, no audio, no
// B-frames, a keyframe every ~2 s with SPS/PPS repeated and access unit delimiters.
// The default encoder is h264_nvenc: the NVIDIA card decodes and encodes. libx264 is
// only used when CCTV_TRANSCODE_ENCODER is set to it.
func (m *Manager) ffmpegArgs(input string) []string {
	width := m.cfg.TranscodeMaxWidth
	if width <= 0 {
		width = 1280
	}
	kbps := m.cfg.TranscodeKbps
	if kbps <= 0 {
		kbps = 2000
	}
	enc := strings.TrimSpace(m.cfg.TranscodeEncoder)
	if enc == "" || enc == "h264_nvenc" {
		return nvidiaTranscodeArgs(input, width, kbps)
	}
	args := []string{
		"-hide_banner", "-loglevel", "error", "-nostdin",
		"-fflags", "nobuffer", "-flags", "low_delay",
		"-rtsp_transport", "tcp", "-timeout", "10000000",
		// Probe ~1 s instead of FFmpeg's default 5 s so the picture appears sooner.
		"-probesize", "1000000", "-analyzeduration", "1000000",
		"-i", input,
		"-an", "-sn", "-dn",
		"-vf", fmt.Sprintf("scale='min(%d,iw)':-2:flags=fast_bilinear,format=yuv420p", width),
		"-c:v", enc,
	}
	if enc == "libx264" {
		args = append(args, "-preset", "veryfast", "-tune", "zerolatency", "-profile:v", "baseline",
			"-x264-params", "repeat-headers=1:keyint=50:min-keyint=25:scenecut=0")
	} else {
		args = append(args, "-g", "50", "-bf", "0", "-profile:v", "baseline")
	}
	b := strconv.Itoa(kbps) + "k"
	args = append(args, "-b:v", b, "-maxrate", b, "-bufsize", strconv.Itoa(kbps*2)+"k",
		"-bsf:v", "dump_extra=freq=keyframe,h264_metadata=aud=insert",
		"-f", "h264", "pipe:1")
	return args
}

// nvidiaTranscodeArgs keeps the frame on the GPU: NVDEC decode, scale_cuda, NVENC.
// Hardware flags must come before -i. p1 + ull is the low-latency preset (the old
// libx264 veryfast/zerolatency pair).
func nvidiaTranscodeArgs(input string, width, kbps int) []string {
	b := strconv.Itoa(kbps) + "k"
	return []string{
		"-hide_banner", "-loglevel", "error", "-nostdin",
		"-fflags", "nobuffer", "-flags", "low_delay",
		"-hwaccel", "cuda", "-hwaccel_device", "0", "-hwaccel_output_format", "cuda",
		"-rtsp_transport", "tcp", "-timeout", "10000000",
		"-probesize", "1000000", "-analyzeduration", "1000000",
		"-i", input,
		"-an", "-sn", "-dn",
		"-vf", fmt.Sprintf("scale_cuda=w='min(%d,iw)':h=-2:format=yuv420p", width),
		"-c:v", "h264_nvenc",
		"-preset", "p1", "-tune", "ull", "-profile:v", "baseline",
		"-rc", "cbr", "-bf", "0", "-g", "50", "-forced-idr", "1",
		"-b:v", b, "-maxrate", b, "-bufsize", strconv.Itoa(kbps*2) + "k",
		"-bsf:v", "dump_extra=freq=keyframe,h264_metadata=aud=insert",
		"-f", "h264", "pipe:1",
	}
}

// transcode runs FFmpeg for the camera and writes its H.264 to the relay track until the
// process ends or the relay is cancelled.
func (r *relay) transcode(t Target, first *bool) error {
	enc := strings.TrimSpace(r.m.cfg.TranscodeEncoder)
	if enc == "" {
		enc = "h264_nvenc"
	}
	log.Printf("[cctv-live] H.265 transcode on %s", enc)
	input, err := url.Parse(t.URL)
	if err != nil {
		return err
	}
	if t.User != "" {
		input.User = url.UserPassword(t.User, t.Pass)
	}
	cmd := exec.CommandContext(r.ctx, r.m.cfg.FFmpegPath, r.m.ffmpegArgs(input.String())...)
	hideWindow(cmd)
	stdout, err := cmd.StdoutPipe()
	if err != nil {
		return err
	}
	stderr := &tailBuffer{max: 2048}
	cmd.Stderr = stderr
	if err := cmd.Start(); err != nil {
		return fmt.Errorf("start FFmpeg: %w", err)
	}
	defer func() {
		if cmd.Process != nil {
			_ = cmd.Process.Kill()
		}
		_ = cmd.Wait()
	}()

	// FFmpeg must produce its first frame in time, or the viewer gets the reason.
	gotFrame := make(chan struct{})
	var once sync.Once
	go func() {
		select {
		case <-gotFrame:
		case <-r.ctx.Done():
		case <-time.After(r.m.cfg.ProbeTimeout*3 + 5*time.Second):
			_ = cmd.Process.Kill()
		}
	}()

	pz := rtp.NewPacketizer(1200, 96, 0, &codecs.H264Payloader{}, rtp.NewRandomSequencer(), 90000)
	var last time.Time
	err = splitAccessUnits(bufio.NewReaderSize(stdout, 1<<20), func(au []byte) {
		now := time.Now()
		if !last.IsZero() {
			pz.SkipSamples(uint32(now.Sub(last).Seconds() * 90000))
		}
		last = now
		for _, p := range pz.Packetize(au, 0) {
			_ = r.track.WriteRTP(p)
		}
		once.Do(func() {
			close(gotFrame)
			r.codec = "H265→H264"
			if *first {
				*first = false
				close(r.ready)
				log.Printf("[cctv-live] camera %d streaming (H.265 converted to H.264 by FFmpeg)", r.cameraID)
			}
		})
	})
	if r.ctx.Err() != nil {
		return r.ctx.Err()
	}
	if msg := strings.TrimSpace(stderr.String()); msg != "" {
		return fmt.Errorf("FFmpeg: %s", lastLine(msg))
	}
	if err == nil || err == io.EOF {
		return fmt.Errorf("FFmpeg stopped without an error message")
	}
	return err
}

// splitAccessUnits reads an Annex-B H.264 byte stream and calls emit once per access unit
// (delimited by AUD NAL units, which FFmpeg inserts). emit gets the AU in Annex-B form.
func splitAccessUnits(r *bufio.Reader, emit func(au []byte)) error {
	var (
		buf   []byte
		au    []byte
		tmp   = make([]byte, 64<<10)
		flush = func() {
			if len(au) > 0 {
				emit(au)
				au = nil
			}
		}
	)
	handleNAL := func(nal []byte) {
		if len(nal) == 0 {
			return
		}
		if nal[0]&0x1F == 9 { // access unit delimiter: a new frame starts
			flush()
			return
		}
		au = append(au, 0, 0, 0, 1)
		au = append(au, nal...)
	}
	for {
		n, err := r.Read(tmp)
		buf = append(buf, tmp[:n]...)
		// Emit every NAL that is followed by another start code.
		for {
			s1, l1 := findStartCode(buf, 0)
			if s1 < 0 {
				break
			}
			s2, _ := findStartCode(buf, s1+l1)
			if s2 < 0 {
				if s1 > 0 {
					buf = buf[s1:]
				}
				break
			}
			handleNAL(trimTrailingZeros(buf[s1+l1 : s2]))
			buf = buf[s2:]
		}
		if err != nil {
			if s, l := findStartCode(buf, 0); s >= 0 {
				handleNAL(trimTrailingZeros(buf[s+l:]))
			}
			flush()
			return err
		}
	}
}

// findStartCode finds 00 00 01 at or after from; returns index and length (3 or 4).
func findStartCode(b []byte, from int) (int, int) {
	i := bytes.Index(b[from:], []byte{0, 0, 1})
	if i < 0 {
		return -1, 0
	}
	i += from
	if i > from && b[i-1] == 0 {
		return i - 1, 4
	}
	return i, 3
}

func trimTrailingZeros(b []byte) []byte {
	for len(b) > 0 && b[len(b)-1] == 0 {
		b = b[:len(b)-1]
	}
	return b
}

// tailBuffer keeps the last max bytes written (FFmpeg stderr).
type tailBuffer struct {
	mu  sync.Mutex
	max int
	b   []byte
}

func (t *tailBuffer) Write(p []byte) (int, error) {
	t.mu.Lock()
	defer t.mu.Unlock()
	t.b = append(t.b, p...)
	if len(t.b) > t.max {
		t.b = t.b[len(t.b)-t.max:]
	}
	return len(p), nil
}

func (t *tailBuffer) String() string {
	t.mu.Lock()
	defer t.mu.Unlock()
	return string(t.b)
}

func lastLine(s string) string {
	lines := strings.Split(strings.TrimSpace(s), "\n")
	return strings.TrimSpace(lines[len(lines)-1])
}
