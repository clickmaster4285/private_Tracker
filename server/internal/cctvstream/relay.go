// Package cctvstream relays CCTV camera video to browsers: the server pulls each camera's
// RTSP stream once (TCP interleaved) and fans its H.264 RTP out to every WebRTC viewer.
// A relay starts with its first viewer and stops shortly after its last one leaves.
package cctvstream

import (
	"context"
	"errors"
	"fmt"
	"log"
	"sync"
	"sync/atomic"
	"time"

	"github.com/google/uuid"
	"github.com/pion/rtp"
	"github.com/pion/webrtc/v4"

	"github.com/alpha-ai-tracker/server/internal/rtspprobe"
)

// Target is how to reach one camera. AltURL (e.g. the sub stream) is tried when the main
// URL is not H.264.
type Target struct {
	URL, AltURL string
	User, Pass  string
}

// Resolver loads a camera's connection target.
type Resolver func(ctx context.Context, cameraID int64) (Target, error)

// PeerFactory builds a server PeerConnection with the product's ICE / NAT settings.
type PeerFactory func() (*webrtc.PeerConnection, error)

type Config struct {
	MaxRelays    int           // cameras pulled at once
	MaxViewers   int           // viewers per camera
	ProbeTimeout time.Duration // RTSP connect/negotiate timeout
	IdleStop     time.Duration // stop a relay this long after its last viewer

	// H.265 cameras are converted to H.264 with FFmpeg. Empty FFmpegPath = no conversion.
	FFmpegPath        string
	TranscodeMaxWidth int    // downscale wider pictures (0 = 1280)
	TranscodeKbps     int    // H.264 bitrate (0 = 2000)
	TranscodeEncoder  string // h264_nvenc (default), libx264, h264_qsv, h264_amf
}

// Errors surfaced to the HTTP layer.
var (
	ErrTooManyRelays  = errors.New("too many cameras are being watched at once")
	ErrTooManyViewers = errors.New("this camera already has the maximum number of viewers")
)

type Manager struct {
	cfg     Config
	resolve Resolver
	newPC   PeerFactory

	mu       sync.Mutex
	relays   map[int64]*relay
	sessions map[string]*viewer
}

func NewManager(cfg Config, resolve Resolver, newPC PeerFactory) *Manager {
	if cfg.MaxRelays <= 0 {
		cfg.MaxRelays = 64
	}
	if cfg.MaxViewers <= 0 {
		cfg.MaxViewers = 8
	}
	if cfg.ProbeTimeout <= 0 {
		cfg.ProbeTimeout = 5 * time.Second
	}
	if cfg.IdleStop <= 0 {
		cfg.IdleStop = 15 * time.Second
	}
	return &Manager{cfg: cfg, resolve: resolve, newPC: newPC, relays: map[int64]*relay{}, sessions: map[string]*viewer{}}
}

type viewer struct {
	id    string
	relay *relay
	pc    *webrtc.PeerConnection
	once  sync.Once
}

type relay struct {
	m        *Manager
	cameraID int64
	track    *webrtc.TrackLocalStaticRTP
	ctx      context.Context
	cancel   context.CancelFunc

	ready    chan struct{} // closed when the first stream opened (or failed)
	readyErr error
	codec    string

	viewers int // guarded by Manager.mu
	stopTmr *time.Timer
	lastErr atomic.Value // string
	packets atomic.Uint64
}

// Watch answers a browser's (non-trickle) SDP offer for one camera.
func (m *Manager) Watch(ctx context.Context, cameraID int64, offerSDP string) (sessionID, answerSDP string, err error) {
	r, err := m.acquire(cameraID)
	if err != nil {
		return "", "", err
	}
	release := true
	defer func() {
		if release {
			m.releaseRelay(r)
		}
	}()

	select {
	case <-r.ready:
	case <-ctx.Done():
		return "", "", ctx.Err()
	case <-time.After(m.cfg.ProbeTimeout*3 + 2*time.Second):
		return "", "", fmt.Errorf("camera did not start streaming in time")
	}
	if r.readyErr != nil {
		return "", "", r.readyErr
	}

	pc, err := m.newPC()
	if err != nil {
		return "", "", err
	}
	sender, err := pc.AddTrack(r.track)
	if err != nil {
		pc.Close()
		return "", "", err
	}
	go func() { // drain RTCP so interceptors keep working
		buf := make([]byte, 1500)
		for {
			if _, _, err := sender.Read(buf); err != nil {
				return
			}
		}
	}()
	if err := pc.SetRemoteDescription(webrtc.SessionDescription{Type: webrtc.SDPTypeOffer, SDP: offerSDP}); err != nil {
		pc.Close()
		return "", "", fmt.Errorf("bad offer: %w", err)
	}
	answer, err := pc.CreateAnswer(nil)
	if err != nil {
		pc.Close()
		return "", "", err
	}
	gathered := webrtc.GatheringCompletePromise(pc)
	if err := pc.SetLocalDescription(answer); err != nil {
		pc.Close()
		return "", "", err
	}
	select {
	case <-gathered:
	case <-time.After(3 * time.Second):
	}

	v := &viewer{id: uuid.NewString(), relay: r, pc: pc}
	m.mu.Lock()
	m.sessions[v.id] = v
	m.mu.Unlock()
	release = false
	pc.OnConnectionStateChange(func(st webrtc.PeerConnectionState) {
		if st == webrtc.PeerConnectionStateFailed || st == webrtc.PeerConnectionStateClosed {
			m.closeViewer(v)
		}
	})
	return v.id, pc.LocalDescription().SDP, nil
}

// Close ends one viewer session (browser tile closed).
func (m *Manager) Close(sessionID string) {
	m.mu.Lock()
	v := m.sessions[sessionID]
	m.mu.Unlock()
	if v != nil {
		m.closeViewer(v)
	}
}

// Drop stops the live relays for these cameras at once and closes their viewers.
// The next Watch resolves the camera again, so a new NVR address is used without
// waiting out the idle timeout on the old pull.
func (m *Manager) Drop(cameraIDs []int64) {
	if len(cameraIDs) == 0 {
		return
	}
	want := make(map[int64]struct{}, len(cameraIDs))
	for _, id := range cameraIDs {
		want[id] = struct{}{}
	}
	m.mu.Lock()
	viewers := make([]*viewer, 0, len(m.sessions))
	for _, v := range m.sessions {
		if _, ok := want[v.relay.cameraID]; ok {
			viewers = append(viewers, v)
		}
	}
	relays := make([]*relay, 0, len(want))
	for id, r := range m.relays {
		if _, ok := want[id]; !ok {
			continue
		}
		if r.stopTmr != nil {
			r.stopTmr.Stop()
			r.stopTmr = nil
		}
		delete(m.relays, id)
		relays = append(relays, r)
	}
	m.mu.Unlock()
	for _, r := range relays {
		r.cancel()
	}
	for _, v := range viewers {
		m.closeViewer(v)
	}
}

// Shutdown stops every relay.
func (m *Manager) Shutdown() {
	m.mu.Lock()
	vs := make([]*viewer, 0, len(m.sessions))
	for _, v := range m.sessions {
		vs = append(vs, v)
	}
	rs := make([]*relay, 0, len(m.relays))
	for _, r := range m.relays {
		rs = append(rs, r)
	}
	m.mu.Unlock()
	for _, v := range vs {
		m.closeViewer(v)
	}
	for _, r := range rs {
		r.cancel()
	}
}

func (m *Manager) closeViewer(v *viewer) {
	v.once.Do(func() {
		m.mu.Lock()
		delete(m.sessions, v.id)
		m.mu.Unlock()
		_ = v.pc.Close()
		m.releaseRelay(v.relay)
	})
}

func (m *Manager) acquire(cameraID int64) (*relay, error) {
	m.mu.Lock()
	defer m.mu.Unlock()
	r := m.relays[cameraID]
	if r == nil {
		if len(m.relays) >= m.cfg.MaxRelays {
			return nil, ErrTooManyRelays
		}
		track, err := webrtc.NewTrackLocalStaticRTP(webrtc.RTPCodecCapability{
			MimeType:    webrtc.MimeTypeH264,
			ClockRate:   90000,
			SDPFmtpLine: "level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f",
		}, fmt.Sprintf("cctv-%d", cameraID), fmt.Sprintf("cctv-%d", cameraID))
		if err != nil {
			return nil, err
		}
		ctx, cancel := context.WithCancel(context.Background())
		r = &relay{m: m, cameraID: cameraID, track: track, ctx: ctx, cancel: cancel, ready: make(chan struct{})}
		m.relays[cameraID] = r
		go r.run()
	}
	if r.viewers >= m.cfg.MaxViewers {
		return nil, ErrTooManyViewers
	}
	r.viewers++
	if r.stopTmr != nil {
		r.stopTmr.Stop()
		r.stopTmr = nil
	}
	return r, nil
}

func (m *Manager) releaseRelay(r *relay) {
	m.mu.Lock()
	defer m.mu.Unlock()
	r.viewers--
	if r.viewers > 0 {
		return
	}
	// A failed relay is dropped at once so the next viewer retries a fresh connection.
	failed := false
	select {
	case <-r.ready:
		failed = r.readyErr != nil
	default:
	}
	stop := func() {
		m.mu.Lock()
		defer m.mu.Unlock()
		if r.viewers <= 0 && m.relays[r.cameraID] == r {
			delete(m.relays, r.cameraID)
			r.cancel()
		}
	}
	if failed {
		// Only this relay. Drop may already have removed it and a new Watch may
		// have started another pull for the same camera.
		if m.relays[r.cameraID] == r {
			delete(m.relays, r.cameraID)
		}
		r.cancel()
		return
	}
	r.stopTmr = time.AfterFunc(m.cfg.IdleStop, stop)
}

// run keeps the RTSP pull alive (reconnecting with backoff) until the relay is cancelled.
func (r *relay) run() {
	backoff := 2 * time.Second
	first := true
	for r.ctx.Err() == nil {
		err := r.pullOnce(&first)
		if r.ctx.Err() != nil {
			return
		}
		if first { // never opened: report to the waiting viewers and give up
			r.readyErr = err
			close(r.ready)
			return
		}
		r.lastErr.Store(err.Error())
		log.Printf("[cctv-live] camera %d stream dropped: %v (retry in %s)", r.cameraID, err, backoff)
		select {
		case <-r.ctx.Done():
			return
		case <-time.After(backoff):
		}
		if backoff < 30*time.Second {
			backoff *= 2
		}
	}
}

func (r *relay) pullOnce(first *bool) error {
	t, err := r.m.resolve(r.ctx, r.cameraID)
	if err != nil {
		return err
	}
	st, err := rtspprobe.OpenStream(r.ctx, t.URL, t.User, t.Pass, r.m.cfg.ProbeTimeout)
	if errors.Is(err, rtspprobe.ErrUnsupportedCodec) && t.AltURL != "" {
		st, err = rtspprobe.OpenStream(r.ctx, t.AltURL, t.User, t.Pass, r.m.cfg.ProbeTimeout)
	}
	if errors.Is(err, rtspprobe.ErrUnsupportedCodec) {
		// Browsers cannot play H.265 over WebRTC: convert it to H.264 with FFmpeg.
		if r.m.cfg.FFmpegPath == "" {
			return fmt.Errorf("%w — install FFmpeg on the server (CCTV_FFMPEG_PATH) to convert it", err)
		}
		return r.transcode(t, first)
	}
	if err != nil {
		return err
	}
	defer st.Close()
	go func() { <-r.ctx.Done(); st.Close() }()

	r.codec = st.Codec
	if *first {
		*first = false
		close(r.ready)
		log.Printf("[cctv-live] camera %d streaming (%s)", r.cameraID, st.Codec)
	}

	var (
		seq       uint16
		sawParams bool
		pkt       rtp.Packet
	)
	write := func(p *rtp.Packet) {
		p.SequenceNumber = seq
		seq++
		_ = r.track.WriteRTP(p)
	}
	for {
		raw, err := st.ReadRTP(10 * time.Second)
		if err != nil {
			return err
		}
		if err := pkt.Unmarshal(raw); err != nil || len(pkt.Payload) == 0 {
			continue
		}
		r.packets.Add(1)
		nal := pkt.Payload[0] & 0x1F
		switch {
		case nal == 7 || nal == 8:
			sawParams = true
		case isIDRStart(pkt.Payload):
			// Many cameras only send SPS/PPS in the SDP; a browser cannot start
			// decoding without them, so put them in front of every keyframe.
			if !sawParams && len(st.SPS) > 0 && len(st.PPS) > 0 {
				for _, ps := range [][]byte{st.SPS, st.PPS} {
					write(&rtp.Packet{Header: rtp.Header{Version: 2, Timestamp: pkt.Timestamp, PayloadType: pkt.PayloadType}, Payload: ps})
				}
			}
			sawParams = false
		}
		write(&pkt)
	}
}

// isIDRStart reports whether an H.264 RTP payload begins an IDR picture.
func isIDRStart(p []byte) bool {
	switch p[0] & 0x1F {
	case 5:
		return true
	case 28: // FU-A
		return len(p) > 1 && p[1]&0x80 != 0 && p[1]&0x1F == 5
	case 24: // STAP-A
		for i := 1; i+2 < len(p); {
			n := int(p[i])<<8 | int(p[i+1])
			if i+2 < len(p) && p[i+2]&0x1F == 5 {
				return true
			}
			i += 2 + n
		}
	}
	return false
}
