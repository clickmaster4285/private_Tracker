// Package rtspprobe is a minimal RTSP/1.0 client used by the server to check that a
// camera stream is reachable: OPTIONS, then DESCRIBE (Basic or Digest auth), then the
// SDP is parsed for the video / audio codec. It never sets up or reads media.
package rtspprobe

import (
	"bufio"
	"context"
	"crypto/md5"
	"crypto/rand"
	"encoding/base64"
	"encoding/hex"
	"fmt"
	"io"
	"net"
	"net/textproto"
	"net/url"
	"strconv"
	"strings"
	"sync"
	"time"
)

// Result statuses (mirror models.CCTVStatus*).
const (
	StatusOnline     = "online"
	StatusOffline    = "offline"
	StatusAuthFailed = "auth_failed"
	StatusNotFound   = "not_found"
	StatusError      = "error"
)

// Result is the outcome of one probe.
type Result struct {
	Status     string `json:"status"`
	StatusCode int    `json:"statusCode,omitempty"`
	Codec      string `json:"codec,omitempty"`
	AudioCodec string `json:"audioCodec,omitempty"`
	LatencyMs  int    `json:"latencyMs"`
	Error      string `json:"error,omitempty"`
}

const userAgent = "AlphaAITracker-RTSPProbe/1.0"

// Probe connects to rawURL (rtsp://host[:port]/path, no userinfo) with the given credentials.
func Probe(ctx context.Context, rawURL, username, password string, timeout time.Duration) Result {
	start := time.Now()
	res := probe(ctx, rawURL, username, password, timeout)
	res.LatencyMs = int(time.Since(start).Milliseconds())
	return res
}

func probe(ctx context.Context, rawURL, username, password string, timeout time.Duration) Result {
	if timeout <= 0 {
		timeout = 5 * time.Second
	}
	u, err := url.Parse(rawURL)
	if err != nil || !strings.EqualFold(u.Scheme, "rtsp") || u.Hostname() == "" {
		return Result{Status: StatusError, Error: "invalid rtsp:// URL"}
	}
	if u.User != nil { // caller should strip, but never send userinfo on the wire
		u.User = nil
	}
	port := u.Port()
	if port == "" {
		port = "554"
	}
	addr := net.JoinHostPort(u.Hostname(), port)

	dialer := net.Dialer{Timeout: timeout}
	conn, err := dialer.DialContext(ctx, "tcp", addr)
	if err != nil {
		return Result{Status: StatusOffline, Error: err.Error()}
	}
	defer conn.Close()
	deadline := time.Now().Add(timeout * 2)
	if d, ok := ctx.Deadline(); ok && d.Before(deadline) {
		deadline = d
	}
	_ = conn.SetDeadline(deadline)

	c := &client{conn: conn, r: bufio.NewReader(conn), uri: u.String(), user: username, pass: password}

	// OPTIONS: some devices answer 401 here too — that still proves reachability.
	if resp, err := c.do("OPTIONS", nil); err != nil {
		return Result{Status: StatusOffline, Error: "OPTIONS: " + err.Error()}
	} else if resp.code == 401 {
		if err := c.setAuth(resp, "OPTIONS"); err == nil {
			_, _ = c.do("OPTIONS", nil)
		}
	}

	resp, err := c.do("DESCRIBE", map[string]string{"Accept": "application/sdp"})
	if err != nil {
		return Result{Status: StatusError, Error: "DESCRIBE: " + err.Error()}
	}
	if resp.code == 401 {
		if c.user == "" {
			return Result{Status: StatusAuthFailed, StatusCode: 401, Error: "camera requires a username and password"}
		}
		if err := c.setAuth(resp, "DESCRIBE"); err != nil {
			return Result{Status: StatusAuthFailed, StatusCode: 401, Error: err.Error()}
		}
		resp, err = c.do("DESCRIBE", map[string]string{"Accept": "application/sdp"})
		if err != nil {
			return Result{Status: StatusError, Error: "DESCRIBE: " + err.Error()}
		}
	}

	switch {
	case resp.code == 200:
		video, audio := parseSDP(string(resp.body))
		if video == "" {
			return Result{Status: StatusError, StatusCode: 200, AudioCodec: audio, Error: "stream has no video track"}
		}
		return Result{Status: StatusOnline, StatusCode: 200, Codec: video, AudioCodec: audio}
	case resp.code == 401 || resp.code == 403:
		return Result{Status: StatusAuthFailed, StatusCode: resp.code, Error: "wrong username or password"}
	case resp.code == 404:
		return Result{Status: StatusNotFound, StatusCode: 404, Error: "stream path not found (channel may not exist)"}
	default:
		return Result{Status: StatusError, StatusCode: resp.code, Error: fmt.Sprintf("RTSP %d %s", resp.code, resp.reason)}
	}
}

type response struct {
	code   int
	reason string
	header textproto.MIMEHeader
	body   []byte
}

type client struct {
	conn net.Conn
	r    *bufio.Reader
	uri  string
	user string
	pass string
	seq  int
	wmu  sync.Mutex

	// auth state
	scheme string // "basic" | "digest"
	realm  string
	nonce  string
	opaque string
	qop    string
	nc     int
}

func (c *client) do(method string, extra map[string]string) (*response, error) {
	return c.doURI(method, c.uri, extra)
}

func (c *client) doURI(method, uri string, extra map[string]string) (*response, error) {
	if err := c.send(method, uri, extra); err != nil {
		return nil, err
	}
	return c.read()
}

// send writes one request without reading the reply (a stream reader consumes it).
func (c *client) send(method, uri string, extra map[string]string) error {
	c.wmu.Lock()
	defer c.wmu.Unlock()
	c.seq++
	var b strings.Builder
	fmt.Fprintf(&b, "%s %s RTSP/1.0\r\nCSeq: %d\r\nUser-Agent: %s\r\n", method, uri, c.seq, userAgent)
	if auth := c.authHeader(method, uri); auth != "" {
		fmt.Fprintf(&b, "Authorization: %s\r\n", auth)
	}
	for k, v := range extra {
		fmt.Fprintf(&b, "%s: %s\r\n", k, v)
	}
	b.WriteString("\r\n")
	_, err := io.WriteString(c.conn, b.String())
	return err
}

func (c *client) read() (*response, error) {
	tp := textproto.NewReader(c.r)
	line, err := tp.ReadLine()
	if err != nil {
		return nil, err
	}
	parts := strings.SplitN(line, " ", 3)
	if len(parts) < 2 || !strings.HasPrefix(parts[0], "RTSP/") {
		return nil, fmt.Errorf("not an RTSP server (got %q)", truncate(line, 60))
	}
	code, err := strconv.Atoi(parts[1])
	if err != nil {
		return nil, fmt.Errorf("bad status line %q", truncate(line, 60))
	}
	resp := &response{code: code}
	if len(parts) == 3 {
		resp.reason = parts[2]
	}
	hdr, err := tp.ReadMIMEHeader()
	if err != nil && err != io.EOF {
		return nil, err
	}
	resp.header = hdr
	if n, _ := strconv.Atoi(hdr.Get("Content-Length")); n > 0 {
		if n > 1<<20 {
			return nil, fmt.Errorf("response body too large")
		}
		resp.body = make([]byte, n)
		if _, err := io.ReadFull(c.r, resp.body); err != nil {
			return nil, err
		}
	}
	return resp, nil
}

// setAuth picks Digest (preferred) or Basic from WWW-Authenticate.
func (c *client) setAuth(resp *response, _ string) error {
	if c.user == "" {
		return fmt.Errorf("camera requires a username and password")
	}
	if c.scheme == "digest" { // a stale nonce may be refreshed; anything else = wrong password
		for _, h := range resp.header.Values("Www-Authenticate") {
			h = strings.TrimSpace(h)
			if len(h) > 6 && strings.EqualFold(h[:6], "digest") {
				if p := parseAuthParams(h[6:]); strings.EqualFold(p["stale"], "true") && p["nonce"] != "" {
					c.nonce, c.nc = p["nonce"], 0
					return nil
				}
			}
		}
	}
	if c.scheme != "" { // already sent credentials once and still got 401
		return fmt.Errorf("wrong username or password")
	}
	var basic bool
	for _, h := range resp.header.Values("Www-Authenticate") {
		lower := strings.ToLower(strings.TrimSpace(h))
		if strings.HasPrefix(lower, "digest") {
			p := parseAuthParams(strings.TrimSpace(h[len("digest"):]))
			c.scheme, c.realm, c.nonce, c.opaque = "digest", p["realm"], p["nonce"], p["opaque"]
			if q := p["qop"]; q != "" {
				for _, opt := range strings.Split(q, ",") {
					if strings.TrimSpace(opt) == "auth" {
						c.qop = "auth"
					}
				}
			}
			return nil
		}
		if strings.HasPrefix(lower, "basic") {
			basic = true
		}
	}
	if basic {
		c.scheme = "basic"
		return nil
	}
	return fmt.Errorf("unsupported RTSP authentication scheme")
}

func (c *client) authHeader(method, uri string) string {
	switch c.scheme {
	case "basic":
		return "Basic " + base64.StdEncoding.EncodeToString([]byte(c.user+":"+c.pass))
	case "digest":
		ha1 := md5hex(c.user + ":" + c.realm + ":" + c.pass)
		ha2 := md5hex(method + ":" + uri)
		var b strings.Builder
		fmt.Fprintf(&b, `Digest username="%s", realm="%s", nonce="%s", uri="%s"`, c.user, c.realm, c.nonce, uri)
		if c.qop == "auth" {
			c.nc++
			nc := fmt.Sprintf("%08x", c.nc)
			cnonce := randHex(8)
			resp := md5hex(ha1 + ":" + c.nonce + ":" + nc + ":" + cnonce + ":auth:" + ha2)
			fmt.Fprintf(&b, `, response="%s", qop=auth, nc=%s, cnonce="%s"`, resp, nc, cnonce)
		} else {
			fmt.Fprintf(&b, `, response="%s"`, md5hex(ha1+":"+c.nonce+":"+ha2))
		}
		if c.opaque != "" {
			fmt.Fprintf(&b, `, opaque="%s"`, c.opaque)
		}
		return b.String()
	}
	return ""
}

func parseAuthParams(s string) map[string]string {
	out := map[string]string{}
	for len(s) > 0 {
		s = strings.TrimLeft(s, " ,")
		eq := strings.IndexByte(s, '=')
		if eq < 0 {
			break
		}
		key := strings.ToLower(strings.TrimSpace(s[:eq]))
		s = s[eq+1:]
		var val string
		if strings.HasPrefix(s, `"`) {
			end := strings.IndexByte(s[1:], '"')
			if end < 0 {
				val, s = s[1:], ""
			} else {
				val, s = s[1:1+end], s[2+end:]
			}
		} else {
			end := strings.IndexByte(s, ',')
			if end < 0 {
				val, s = s, ""
			} else {
				val, s = s[:end], s[end:]
			}
		}
		out[key] = strings.TrimSpace(val)
	}
	return out
}

// parseSDP returns the first video and audio encoding names (e.g. "H264", "H265", "PCMA").
func parseSDP(sdp string) (video, audio string) {
	payloadMedia := map[string]string{} // payload type -> media
	staticAudio := map[string]string{"0": "PCMU", "8": "PCMA", "14": "MPA"}
	media := ""
	for _, raw := range strings.Split(sdp, "\n") {
		line := strings.TrimSpace(raw)
		switch {
		case strings.HasPrefix(line, "m="):
			f := strings.Fields(line[2:])
			if len(f) == 0 {
				continue
			}
			media = f[0]
			for _, pt := range f[min(3, len(f)):] {
				payloadMedia[pt] = media
				if media == "audio" && audio == "" {
					if name, ok := staticAudio[pt]; ok {
						audio = name
					}
				}
			}
		case strings.HasPrefix(line, "a=rtpmap:"):
			f := strings.Fields(line[len("a=rtpmap:"):])
			if len(f) < 2 {
				continue
			}
			name := strings.ToUpper(strings.SplitN(f[1], "/", 2)[0])
			switch payloadMedia[f[0]] {
			case "video":
				if video == "" {
					video = name
				}
			case "audio":
				if audio == "" || audio == "PCMU" || audio == "PCMA" {
					audio = name
				}
			}
		}
	}
	if video == "" {
		for pt, m := range payloadMedia {
			if m == "video" && pt == "26" {
				video = "JPEG"
			}
		}
	}
	return video, audio
}

func md5hex(s string) string {
	sum := md5.Sum([]byte(s))
	return hex.EncodeToString(sum[:])
}

func randHex(n int) string {
	b := make([]byte, n)
	_, _ = rand.Read(b)
	return hex.EncodeToString(b)
}

func truncate(s string, n int) string {
	if len(s) <= n {
		return s
	}
	return s[:n] + "…"
}
