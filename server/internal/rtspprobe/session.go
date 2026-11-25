package rtspprobe

import (
	"bufio"
	"context"
	"encoding/base64"
	"errors"
	"fmt"
	"io"
	"net"
	"net/url"
	"strings"
	"time"
)

// Stream is a playing RTSP session that delivers the video track's RTP packets over
// TCP interleaved channel 0 (works through NAT/firewalls, no UDP ports to open).
type Stream struct {
	Codec       string // e.g. H264, H265
	PayloadType uint8
	SPS, PPS    []byte // from sprop-parameter-sets (H264), may be empty

	c         *client
	session   string
	keepalive time.Duration
	done      chan struct{}
}

// ErrUnsupportedCodec is returned by OpenStream when the camera's video is not H264.
var ErrUnsupportedCodec = errors.New("unsupported video codec")

// OpenStream connects, negotiates and starts playback. Close it when done.
func OpenStream(ctx context.Context, rawURL, username, password string, timeout time.Duration) (*Stream, error) {
	if timeout <= 0 {
		timeout = 5 * time.Second
	}
	u, err := url.Parse(rawURL)
	if err != nil || !strings.EqualFold(u.Scheme, "rtsp") || u.Hostname() == "" {
		return nil, fmt.Errorf("invalid rtsp:// URL")
	}
	u.User = nil
	port := u.Port()
	if port == "" {
		port = "554"
	}
	dialer := net.Dialer{Timeout: timeout}
	conn, err := dialer.DialContext(ctx, "tcp", net.JoinHostPort(u.Hostname(), port))
	if err != nil {
		return nil, err
	}
	c := &client{conn: conn, r: bufio.NewReaderSize(conn, 256<<10), uri: u.String(), user: username, pass: password}
	s := &Stream{c: c, keepalive: 25 * time.Second, done: make(chan struct{})}
	if err := s.negotiate(timeout); err != nil {
		conn.Close()
		return nil, err
	}
	go s.keepaliveLoop()
	return s, nil
}

// request sends with auth retry on 401.
func (s *Stream) request(method, uri string, extra map[string]string) (*response, error) {
	resp, err := s.c.doURI(method, uri, extra)
	if err != nil {
		return nil, err
	}
	if resp.code == 401 {
		if err := s.c.setAuth(resp, method); err != nil {
			return nil, err
		}
		if resp, err = s.c.doURI(method, uri, extra); err != nil {
			return nil, err
		}
	}
	if resp.code == 401 || resp.code == 403 {
		return nil, fmt.Errorf("wrong username or password")
	}
	if resp.code != 200 {
		return nil, fmt.Errorf("%s: RTSP %d %s", method, resp.code, resp.reason)
	}
	return resp, nil
}

func (s *Stream) negotiate(timeout time.Duration) error {
	_ = s.c.conn.SetDeadline(time.Now().Add(timeout * 3))
	defer s.c.conn.SetDeadline(time.Time{})

	resp, err := s.request("DESCRIBE", s.c.uri, map[string]string{"Accept": "application/sdp"})
	if err != nil {
		return err
	}
	base := resp.header.Get("Content-Base")
	if base == "" {
		base = resp.header.Get("Content-Location")
	}
	if base == "" {
		base = s.c.uri
	}
	tr := parseVideoTrack(string(resp.body))
	if tr.codec == "" {
		return fmt.Errorf("stream has no video track")
	}
	s.Codec, s.PayloadType, s.SPS, s.PPS = tr.codec, tr.pt, tr.sps, tr.pps
	if tr.codec != "H264" {
		return fmt.Errorf("%w %s (browsers need H.264 — use the sub stream or set the camera to H.264)", ErrUnsupportedCodec, tr.codec)
	}

	control := resolveControl(base, tr.control)
	resp, err = s.request("SETUP", control, map[string]string{"Transport": "RTP/AVP/TCP;unicast;interleaved=0-1"})
	if err != nil {
		return err
	}
	sess := resp.header.Get("Session")
	if i := strings.IndexByte(sess, ';'); i >= 0 {
		if t := parseAuthParams(strings.ReplaceAll(sess[i+1:], ";", ",")); t["timeout"] != "" {
			var sec int
			if _, err := fmt.Sscanf(t["timeout"], "%d", &sec); err == nil && sec > 10 {
				s.keepalive = time.Duration(sec/2) * time.Second
			}
		}
		sess = sess[:i]
	}
	s.session = strings.TrimSpace(sess)
	playURI := base
	if strings.Contains(playURI, "?") || tr.control == "" {
		playURI = s.c.uri
	}
	_, err = s.request("PLAY", playURI, map[string]string{"Session": s.session, "Range": "npt=0.000-"})
	return err
}

func (s *Stream) keepaliveLoop() {
	t := time.NewTicker(s.keepalive)
	defer t.Stop()
	for {
		select {
		case <-s.done:
			return
		case <-t.C:
			// Reply is consumed (and skipped) by ReadRTP.
			if err := s.c.send("OPTIONS", s.c.uri, map[string]string{"Session": s.session}); err != nil {
				return
			}
		}
	}
}

// ReadRTP blocks for the next video RTP packet (channel 0). RTCP and RTSP replies are skipped.
func (s *Stream) ReadRTP(idle time.Duration) ([]byte, error) {
	for {
		_ = s.c.conn.SetReadDeadline(time.Now().Add(idle))
		b, err := s.c.r.ReadByte()
		if err != nil {
			return nil, err
		}
		if b != '$' {
			if err := s.c.r.UnreadByte(); err != nil {
				return nil, err
			}
			if _, err := s.c.read(); err != nil { // keepalive reply
				return nil, err
			}
			continue
		}
		var hdr [3]byte
		if _, err := io.ReadFull(s.c.r, hdr[:]); err != nil {
			return nil, err
		}
		n := int(hdr[1])<<8 | int(hdr[2])
		buf := make([]byte, n)
		if _, err := io.ReadFull(s.c.r, buf); err != nil {
			return nil, err
		}
		if hdr[0] == 0 {
			return buf, nil
		}
	}
}

// Close tears the session down (best effort) and closes the connection.
func (s *Stream) Close() {
	select {
	case <-s.done:
		return
	default:
		close(s.done)
	}
	_ = s.c.conn.SetWriteDeadline(time.Now().Add(time.Second))
	_ = s.c.send("TEARDOWN", s.c.uri, map[string]string{"Session": s.session})
	_ = s.c.conn.Close()
}

type videoTrack struct {
	codec, control string
	pt             uint8
	sps, pps       []byte
}

func parseVideoTrack(sdp string) videoTrack {
	var tr videoTrack
	inVideo, found := false, false
	var ptStr string
	for _, raw := range strings.Split(sdp, "\n") {
		line := strings.TrimSpace(raw)
		if strings.HasPrefix(line, "m=") {
			if found {
				break
			}
			f := strings.Fields(line[2:])
			inVideo = len(f) >= 4 && f[0] == "video"
			if inVideo {
				found, ptStr = true, f[3]
				var pt int
				fmt.Sscanf(ptStr, "%d", &pt)
				tr.pt = uint8(pt)
				if ptStr == "26" {
					tr.codec = "JPEG"
				}
			}
			continue
		}
		if !inVideo {
			continue
		}
		switch {
		case strings.HasPrefix(line, "a=control:"):
			tr.control = strings.TrimSpace(line[len("a=control:"):])
		case strings.HasPrefix(line, "a=rtpmap:"+ptStr+" "):
			tr.codec = strings.ToUpper(strings.SplitN(strings.Fields(line)[1], "/", 2)[0])
		case strings.HasPrefix(line, "a=fmtp:"+ptStr+" "):
			for _, kv := range strings.Split(line[len("a=fmtp:"+ptStr+" "):], ";") {
				kv = strings.TrimSpace(kv)
				if strings.HasPrefix(strings.ToLower(kv), "sprop-parameter-sets=") {
					sets := strings.Split(kv[len("sprop-parameter-sets="):], ",")
					if len(sets) >= 1 {
						tr.sps, _ = base64.StdEncoding.DecodeString(sets[0])
					}
					if len(sets) >= 2 {
						tr.pps, _ = base64.StdEncoding.DecodeString(sets[1])
					}
				}
			}
		}
	}
	return tr
}

func resolveControl(base, control string) string {
	if control == "" || control == "*" {
		return base
	}
	if strings.HasPrefix(strings.ToLower(control), "rtsp://") {
		if u, err := url.Parse(control); err == nil {
			u.User = nil
			return u.String()
		}
		return control
	}
	if !strings.HasSuffix(base, "/") {
		base += "/"
	}
	return base + strings.TrimPrefix(control, "/")
}
