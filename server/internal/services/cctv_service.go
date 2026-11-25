package services

import (
	"context"
	"errors"
	"fmt"
	"log"
	"net"
	"net/url"
	"strconv"
	"strings"
	"sync"
	"time"

	"github.com/alpha-ai-tracker/server/internal/cctvstream"
	"github.com/alpha-ai-tracker/server/internal/dto"
	"github.com/alpha-ai-tracker/server/internal/facecrypto"
	"github.com/alpha-ai-tracker/server/internal/models"
	"github.com/alpha-ai-tracker/server/internal/repository"
	"github.com/alpha-ai-tracker/server/internal/rtspprobe"
)

// ErrCCTVNotFound is returned when a site / NVR / camera does not exist (or is deleted).
var ErrCCTVNotFound = errors.New("not found")

// CCTVValidationError is a 400-class input problem.
type CCTVValidationError struct{ Msg string }

func (e *CCTVValidationError) Error() string { return e.Msg }

func invalid(format string, a ...any) error {
	return &CCTVValidationError{Msg: fmt.Sprintf(format, a...)}
}

// CCTVConfig tunes the server-side RTSP checks.
type CCTVConfig struct {
	CredentialKey    string        // AES key secret for stored passwords
	ProbeTimeout     time.Duration // per RTSP probe
	ProbeConcurrency int           // NVRs probed in parallel (sweep) / channels in parallel (scan)
	HealthInterval   time.Duration // 0 = no background sweep
	SweepLimit       int           // max cameras per sweep
}

var cctvVendors = map[string]bool{"hikvision": true, "dahua": true, "uniview": true, "generic": true}

type CCTVService struct {
	repo *repository.CCTVRepo
	cfg  CCTVConfig
	key  []byte
}

func NewCCTVService(repo *repository.CCTVRepo, cfg CCTVConfig) (*CCTVService, error) {
	key, err := facecrypto.KeyFromSecret(cfg.CredentialKey)
	if err != nil {
		return nil, fmt.Errorf("cctv credential key: %w", err)
	}
	if cfg.ProbeTimeout <= 0 {
		cfg.ProbeTimeout = 5 * time.Second
	}
	if cfg.ProbeConcurrency <= 0 {
		cfg.ProbeConcurrency = 8
	}
	if cfg.SweepLimit <= 0 {
		cfg.SweepLimit = 5000
	}
	return &CCTVService{repo: repo, cfg: cfg, key: key}, nil
}

// ── Credentials ──────────────────────────────────────────────────────────

func (s *CCTVService) seal(password string) (cipher, nonce []byte, err error) {
	if password == "" {
		return nil, nil, nil
	}
	return facecrypto.Encrypt(s.key, []byte(password))
}

func (s *CCTVService) open(cipher, nonce []byte) string {
	if len(cipher) == 0 || len(nonce) == 0 {
		return ""
	}
	plain, err := facecrypto.Decrypt(s.key, cipher, nonce)
	if err != nil {
		log.Printf("[cctv] cannot decrypt a stored password (CCTV_CREDENTIAL_KEY changed?): %v", err)
		return ""
	}
	return string(plain)
}

// ── RTSP URLs ────────────────────────────────────────────────────────────

// streamPath returns the RTSP path (+query) for a channel on a vendor's NVR.
func streamPath(vendor, template string, channel int, stream string) string {
	sub := stream == "sub"
	subtype, streamNo := "0", "1"
	if sub {
		subtype, streamNo = "1", "2"
	}
	switch vendor {
	case "hikvision":
		// 101 = channel 1 main, 102 = channel 1 sub, 201 = channel 2 main …
		return fmt.Sprintf("/Streaming/Channels/%d%s", channel, "0"+streamNo)
	case "dahua":
		return fmt.Sprintf("/cam/realmonitor?channel=%d&subtype=%s", channel, subtype)
	case "uniview":
		return fmt.Sprintf("/unicast/c%d/s%s/live", channel, subtype)
	}
	p := strings.NewReplacer(
		"{channel}", strconv.Itoa(channel),
		"{channel2}", fmt.Sprintf("%02d", channel),
		"{subtype}", subtype,
		"{streamno}", streamNo,
		"{stream}", stream,
	).Replace(strings.TrimSpace(template))
	if !strings.HasPrefix(p, "/") {
		p = "/" + p
	}
	return p
}

func nvrBaseURL(n models.CCTVNVR) string {
	return "rtsp://" + net.JoinHostPort(n.Host, strconv.Itoa(n.RTSPPort))
}

// cameraTarget resolves the URL (no userinfo) and credentials used to reach a camera.
func cameraURL(c models.CCTVCamera) string {
	if c.URLOverride != "" {
		return c.URLOverride
	}
	return nvrBaseURL(c.NVR) + streamPath(c.NVR.Vendor, c.NVR.PathTemplate, c.Channel, c.Stream)
}

func (s *CCTVService) cameraTarget(c models.CCTVCamera) (rawURL, user, pass string) {
	rawURL = cameraURL(c)
	if s.cameraUsesOwnCreds(c) {
		return rawURL, c.Username, s.open(c.PasswordCipher, c.PasswordNonce)
	}
	return rawURL, c.NVR.Username, s.open(c.NVR.PasswordCipher, c.NVR.PasswordNonce)
}

// maskURL inserts "user:****@" so the UI shows which account is used without the secret.
func maskURL(rawURL, user string, hasPass bool) string {
	if user == "" {
		return rawURL
	}
	u, err := url.Parse(rawURL)
	if err != nil {
		return rawURL
	}
	if hasPass {
		u.User = url.UserPassword(user, "____")
		return strings.Replace(u.String(), "____", "****", 1)
	}
	u.User = url.User(user)
	return u.String()
}

func (s *CCTVService) cameraUsesOwnCreds(c models.CCTVCamera) bool {
	return c.Username != "" || len(c.PasswordCipher) > 0
}

// ── Validation helpers ───────────────────────────────────────────────────

func cleanHost(h string) (string, error) {
	h = strings.TrimSpace(h)
	if strings.Contains(h, "://") {
		if u, err := url.Parse(h); err == nil && u.Hostname() != "" {
			h = u.Hostname()
		}
	}
	h = strings.Trim(h, "[]")
	if h == "" {
		return "", invalid("host is required")
	}
	if strings.ContainsAny(h, " /\\?#@") {
		return "", invalid("host must be an IP address or hostname")
	}
	return h, nil
}

func normalizeStream(s string) (string, error) {
	s = strings.ToLower(strings.TrimSpace(s))
	if s == "" {
		return "main", nil
	}
	if s != "main" && s != "sub" {
		return "", invalid("stream must be main or sub")
	}
	return s, nil
}

// ── Sites ────────────────────────────────────────────────────────────────

func siteResp(s models.CCTVSite) dto.CCTVSiteResponse {
	return dto.CCTVSiteResponse{
		ID: s.ID, Name: s.Name, Address: s.Address, Timezone: s.Timezone, Notes: s.Notes,
		NVRCount: s.NVRCount, CameraCount: s.CameraCount, OnlineCount: s.OnlineCount,
		CreatedAt: s.CreatedAt, UpdatedAt: s.UpdatedAt,
	}
}

func siteModel(req dto.CCTVSiteRequest) (models.CCTVSite, error) {
	m := models.CCTVSite{
		Name: strings.TrimSpace(req.Name), Address: strings.TrimSpace(req.Address),
		Timezone: strings.TrimSpace(req.Timezone), Notes: strings.TrimSpace(req.Notes),
	}
	if m.Name == "" {
		return m, invalid("site name is required")
	}
	if len(m.Name) > 120 {
		return m, invalid("site name is too long (max 120)")
	}
	if m.Timezone != "" {
		if _, err := time.LoadLocation(m.Timezone); err != nil {
			return m, invalid("unknown timezone %q", m.Timezone)
		}
	}
	return m, nil
}

func (s *CCTVService) ListSites(ctx context.Context) (*dto.CCTVSiteListResponse, error) {
	sites, err := s.repo.ListSites(ctx)
	if err != nil {
		return nil, err
	}
	out := &dto.CCTVSiteListResponse{Sites: make([]dto.CCTVSiteResponse, 0, len(sites)), Total: len(sites)}
	for _, st := range sites {
		out.Sites = append(out.Sites, siteResp(st))
	}
	return out, nil
}

func (s *CCTVService) CreateSite(ctx context.Context, req dto.CCTVSiteRequest) (*dto.CCTVSiteResponse, error) {
	m, err := siteModel(req)
	if err != nil {
		return nil, err
	}
	id, err := s.repo.CreateSite(ctx, m)
	if err != nil {
		return nil, err
	}
	return s.getSite(ctx, id)
}

func (s *CCTVService) UpdateSite(ctx context.Context, id int64, req dto.CCTVSiteRequest) (*dto.CCTVSiteResponse, error) {
	m, err := siteModel(req)
	if err != nil {
		return nil, err
	}
	ok, err := s.repo.UpdateSite(ctx, id, m)
	if err != nil {
		return nil, err
	}
	if !ok {
		return nil, ErrCCTVNotFound
	}
	return s.getSite(ctx, id)
}

func (s *CCTVService) getSite(ctx context.Context, id int64) (*dto.CCTVSiteResponse, error) {
	st, err := s.repo.GetSite(ctx, id)
	if err != nil {
		return nil, err
	}
	if st == nil {
		return nil, ErrCCTVNotFound
	}
	r := siteResp(*st)
	return &r, nil
}

func (s *CCTVService) DeleteSite(ctx context.Context, id int64) error {
	ok, err := s.repo.DeleteSite(ctx, id)
	if err != nil {
		return err
	}
	if !ok {
		return ErrCCTVNotFound
	}
	return nil
}

// ── NVRs ─────────────────────────────────────────────────────────────────

func (s *CCTVService) nvrResp(n models.CCTVNVR) dto.CCTVNVRResponse {
	hasPass := len(n.PasswordCipher) > 0
	sample := nvrBaseURL(n) + streamPath(n.Vendor, n.PathTemplate, 1, "main")
	return dto.CCTVNVRResponse{
		ID: n.ID, SiteID: n.SiteID, SiteName: n.SiteName, Name: n.Name, Vendor: n.Vendor, Host: n.Host,
		RTSPPort: n.RTSPPort, HTTPPort: n.HTTPPort, Username: n.Username, HasPassword: hasPass,
		ChannelCount: n.ChannelCount, PathTemplate: n.PathTemplate, Transport: n.Transport,
		Enabled: n.Enabled, Status: n.Status, LastCheckedAt: n.LastCheckedAt, LastError: n.LastError,
		Notes: n.Notes, CameraCount: n.CameraCount, OnlineCount: n.OnlineCount,
		SampleRTSPURL: maskURL(sample, n.Username, hasPass),
		CreatedAt:     n.CreatedAt, UpdatedAt: n.UpdatedAt,
	}
}

func (s *CCTVService) nvrModel(ctx context.Context, req dto.CCTVNVRRequest) (models.CCTVNVR, error) {
	m := models.CCTVNVR{
		SiteID: req.SiteID, Name: strings.TrimSpace(req.Name),
		Vendor: strings.ToLower(strings.TrimSpace(req.Vendor)), RTSPPort: req.RTSPPort, HTTPPort: req.HTTPPort,
		Username: strings.TrimSpace(req.Username), ChannelCount: req.ChannelCount,
		PathTemplate: strings.TrimSpace(req.PathTemplate), Transport: strings.ToLower(strings.TrimSpace(req.Transport)),
		Enabled: req.Enabled == nil || *req.Enabled, Notes: strings.TrimSpace(req.Notes),
	}
	if m.Name == "" {
		return m, invalid("NVR name is required")
	}
	if m.Vendor == "" {
		m.Vendor = "generic"
	}
	if !cctvVendors[m.Vendor] {
		return m, invalid("vendor must be hikvision, dahua, uniview or generic")
	}
	if m.Vendor == "generic" && m.PathTemplate == "" {
		return m, invalid("a path template is required for a generic NVR, e.g. /live/ch{channel}")
	}
	if m.Vendor != "generic" {
		m.PathTemplate = ""
	}
	host, err := cleanHost(req.Host)
	if err != nil {
		return m, err
	}
	m.Host = host
	if m.RTSPPort == 0 {
		m.RTSPPort = 554
	}
	if m.HTTPPort == 0 {
		m.HTTPPort = 80
	}
	if m.RTSPPort < 1 || m.RTSPPort > 65535 || m.HTTPPort < 1 || m.HTTPPort > 65535 {
		return m, invalid("ports must be between 1 and 65535")
	}
	if m.ChannelCount == 0 {
		m.ChannelCount = 16
	}
	if m.ChannelCount < 1 || m.ChannelCount > 256 {
		return m, invalid("channel count must be between 1 and 256")
	}
	if m.Transport == "" {
		m.Transport = "tcp"
	}
	if m.Transport != "tcp" && m.Transport != "udp" {
		return m, invalid("transport must be tcp or udp")
	}
	site, err := s.repo.GetSite(ctx, m.SiteID)
	if err != nil {
		return m, err
	}
	if site == nil {
		return m, invalid("site not found")
	}
	return m, nil
}

func (s *CCTVService) ListNVRs(ctx context.Context, siteID int64) (*dto.CCTVNVRListResponse, error) {
	nvrs, err := s.repo.ListNVRs(ctx, siteID, false)
	if err != nil {
		return nil, err
	}
	out := &dto.CCTVNVRListResponse{NVRs: make([]dto.CCTVNVRResponse, 0, len(nvrs)), Total: len(nvrs)}
	for _, n := range nvrs {
		out.NVRs = append(out.NVRs, s.nvrResp(n))
	}
	return out, nil
}

func (s *CCTVService) CreateNVR(ctx context.Context, req dto.CCTVNVRRequest) (*dto.CCTVNVRResponse, error) {
	m, err := s.nvrModel(ctx, req)
	if err != nil {
		return nil, err
	}
	if req.Password != nil {
		if m.PasswordCipher, m.PasswordNonce, err = s.seal(*req.Password); err != nil {
			return nil, err
		}
	}
	id, err := s.repo.CreateNVR(ctx, m)
	if err != nil {
		return nil, err
	}
	return s.getNVR(ctx, id)
}

func (s *CCTVService) UpdateNVR(ctx context.Context, id int64, req dto.CCTVNVRRequest) (*dto.CCTVNVRResponse, error) {
	m, err := s.nvrModel(ctx, req)
	if err != nil {
		return nil, err
	}
	setPass := req.Password != nil
	if setPass {
		if m.PasswordCipher, m.PasswordNonce, err = s.seal(*req.Password); err != nil {
			return nil, err
		}
	}
	ok, err := s.repo.UpdateNVR(ctx, id, m, setPass)
	if err != nil {
		return nil, err
	}
	if !ok {
		return nil, ErrCCTVNotFound
	}
	return s.getNVR(ctx, id)
}

func (s *CCTVService) getNVR(ctx context.Context, id int64) (*dto.CCTVNVRResponse, error) {
	n, err := s.repo.GetNVR(ctx, id)
	if err != nil {
		return nil, err
	}
	if n == nil {
		return nil, ErrCCTVNotFound
	}
	r := s.nvrResp(*n)
	return &r, nil
}

func (s *CCTVService) DeleteNVR(ctx context.Context, id int64) error {
	ok, err := s.repo.DeleteNVR(ctx, id)
	if err != nil {
		return err
	}
	if !ok {
		return ErrCCTVNotFound
	}
	return nil
}

// TestNVR probes channel 1 (main stream) of the NVR and records the result on the NVR.
func (s *CCTVService) TestNVR(ctx context.Context, id int64) (*dto.CCTVTestResponse, error) {
	n, err := s.repo.GetNVR(ctx, id)
	if err != nil {
		return nil, err
	}
	if n == nil {
		return nil, ErrCCTVNotFound
	}
	rawURL := nvrBaseURL(*n) + streamPath(n.Vendor, n.PathTemplate, 1, "main")
	res := rtspprobe.Probe(ctx, rawURL, n.Username, s.open(n.PasswordCipher, n.PasswordNonce), s.cfg.ProbeTimeout)
	now := time.Now()
	status := res.Status
	if status == rtspprobe.StatusNotFound {
		// The recorder answered RTSP, channel 1 just has no stream: the NVR itself is up.
		status = models.CCTVStatusOnline
	}
	if err := s.repo.UpdateNVRProbe(ctx, id, models.CCTVProbeUpdate{Status: status, Error: res.Error, CheckedAt: now}); err != nil {
		return nil, err
	}
	return testResp(res, maskURL(rawURL, n.Username, len(n.PasswordCipher) > 0), now), nil
}

// ScanNVR probes channels 1..channelCount and (optionally) adds a camera for every
// channel that streams. It stops at once when channel 1 rejects the credentials so a
// wrong password cannot lock the NVR account.
func (s *CCTVService) ScanNVR(ctx context.Context, id int64, req dto.CCTVScanRequest) (*dto.CCTVScanResponse, error) {
	n, err := s.repo.GetNVR(ctx, id)
	if err != nil {
		return nil, err
	}
	if n == nil {
		return nil, ErrCCTVNotFound
	}
	stream, err := normalizeStream(req.Stream)
	if err != nil {
		return nil, err
	}
	existing, err := s.repo.CameraIDsByChannel(ctx, id, stream)
	if err != nil {
		return nil, err
	}
	pass := s.open(n.PasswordCipher, n.PasswordNonce)
	probeCh := func(ch int) rtspprobe.Result {
		return rtspprobe.Probe(ctx, nvrBaseURL(*n)+streamPath(n.Vendor, n.PathTemplate, ch, stream), n.Username, pass, s.cfg.ProbeTimeout)
	}

	results := make([]rtspprobe.Result, n.ChannelCount)
	results[0] = probeCh(1)
	if results[0].Status != rtspprobe.StatusAuthFailed && results[0].Status != rtspprobe.StatusOffline {
		var wg sync.WaitGroup
		sem := make(chan struct{}, min(s.cfg.ProbeConcurrency, 4)) // NVRs cap concurrent RTSP sessions
		for ch := 2; ch <= n.ChannelCount; ch++ {
			wg.Add(1)
			sem <- struct{}{}
			go func(ch int) {
				defer wg.Done()
				defer func() { <-sem }()
				results[ch-1] = probeCh(ch)
			}(ch)
		}
		wg.Wait()
	} else {
		for i := 1; i < n.ChannelCount; i++ {
			results[i] = rtspprobe.Result{Status: results[0].Status, Error: "skipped: channel 1 failed (" + results[0].Error + ")"}
		}
	}

	now := time.Now()
	out := &dto.CCTVScanResponse{NVRID: id, Stream: stream, Channels: make([]dto.CCTVScanChannel, 0, n.ChannelCount)}
	for i, res := range results {
		ch := i + 1
		row := dto.CCTVScanChannel{Channel: ch, Status: res.Status, Codec: res.Codec, AudioCodec: res.AudioCodec, LatencyMs: res.LatencyMs, Error: res.Error}
		if camID, ok := existing[ch]; ok {
			cid := camID
			row.CameraID = &cid
			lat := res.LatencyMs
			_ = s.repo.UpdateCameraProbe(ctx, camID, models.CCTVProbeUpdate{Status: res.Status, Codec: res.Codec, AudioCodec: res.AudioCodec, LatencyMs: &lat, Error: res.Error, CheckedAt: now})
		} else if res.Status == rtspprobe.StatusOnline && req.CreateMissing {
			lat := res.LatencyMs
			camID, err := s.repo.CreateCamera(ctx, models.CCTVCamera{
				NVRID: id, Name: fmt.Sprintf("%s · Ch %d", n.Name, ch), Channel: ch, Stream: stream, Enabled: true,
				Status: res.Status, Codec: res.Codec, AudioCodec: res.AudioCodec, LastLatencyMs: &lat, LastCheckedAt: &now,
			})
			if err == nil {
				row.CameraID, row.Created = &camID, true
				out.Created++
			} else if !errors.Is(err, repository.ErrCCTVDuplicate) {
				return nil, err
			}
		}
		if res.Status == rtspprobe.StatusOnline {
			out.Online++
		}
		out.Channels = append(out.Channels, row)
	}

	nvrStatus := results[0].Status
	if out.Online > 0 || nvrStatus == rtspprobe.StatusNotFound {
		nvrStatus = models.CCTVStatusOnline
	}
	_ = s.repo.UpdateNVRProbe(ctx, id, models.CCTVProbeUpdate{Status: nvrStatus, Error: results[0].Error, CheckedAt: now})
	return out, nil
}

// ── Cameras ──────────────────────────────────────────────────────────────

func (s *CCTVService) cameraResp(c models.CCTVCamera) dto.CCTVCameraResponse {
	user, hasPass := c.NVR.Username, len(c.NVR.PasswordCipher) > 0
	if s.cameraUsesOwnCreds(c) {
		user, hasPass = c.Username, len(c.PasswordCipher) > 0
	}
	rawURL := cameraURL(c)
	return dto.CCTVCameraResponse{
		ID: c.ID, NVRID: c.NVRID, NVRName: c.NVR.Name, SiteID: c.SiteID, SiteName: c.SiteName,
		Name: c.Name, Channel: c.Channel, Stream: c.Stream,
		RTSPURL: maskURL(rawURL, user, hasPass), URLOverride: c.URLOverride,
		Username: c.Username, HasPassword: len(c.PasswordCipher) > 0, Enabled: c.Enabled,
		Status: c.Status, Codec: c.Codec, AudioCodec: c.AudioCodec, LastLatencyMs: c.LastLatencyMs,
		LastCheckedAt: c.LastCheckedAt, LastError: c.LastError, Notes: c.Notes,
		CreatedAt: c.CreatedAt, UpdatedAt: c.UpdatedAt,
	}
}

// cameraModel validates input. Credentials typed into an override URL are moved out of it.
func (s *CCTVService) cameraModel(ctx context.Context, req dto.CCTVCameraRequest) (models.CCTVCamera, *string, error) {
	m := models.CCTVCamera{
		NVRID: req.NVRID, Name: strings.TrimSpace(req.Name), Channel: req.Channel,
		Username: strings.TrimSpace(req.Username), Enabled: req.Enabled == nil || *req.Enabled,
		Notes: strings.TrimSpace(req.Notes),
	}
	password := req.Password
	if m.Name == "" {
		return m, nil, invalid("camera name is required")
	}
	stream, err := normalizeStream(req.Stream)
	if err != nil {
		return m, nil, err
	}
	m.Stream = stream
	if m.Channel == 0 {
		m.Channel = 1
	}
	if m.Channel < 1 || m.Channel > 256 {
		return m, nil, invalid("channel must be between 1 and 256")
	}
	if raw := strings.TrimSpace(req.RTSPURL); raw != "" {
		u, err := url.Parse(raw)
		if err != nil || !strings.EqualFold(u.Scheme, "rtsp") || u.Hostname() == "" {
			return m, nil, invalid("RTSP URL must look like rtsp://host:554/path")
		}
		if u.User != nil {
			if m.Username == "" {
				m.Username = u.User.Username()
			}
			if p, ok := u.User.Password(); ok && password == nil {
				password = &p
			}
			u.User = nil
		}
		u.Scheme = "rtsp"
		m.URLOverride = u.String()
	}
	nvr, err := s.repo.GetNVR(ctx, m.NVRID)
	if err != nil {
		return m, nil, err
	}
	if nvr == nil {
		return m, nil, invalid("NVR not found")
	}
	return m, password, nil
}

func (s *CCTVService) ListCameras(ctx context.Context, q dto.CCTVCameraListQuery) (*dto.CCTVCameraListResponse, error) {
	if q.Page < 1 {
		q.Page = 1
	}
	if q.PerPage < 1 || q.PerPage > 200 {
		q.PerPage = 50
	}
	switch q.Status {
	case "", models.CCTVStatusOnline, models.CCTVStatusOffline, models.CCTVStatusAuthFailed,
		models.CCTVStatusUnknown, models.CCTVStatusNotFound, models.CCTVStatusError:
	default:
		return nil, invalid("unknown status filter")
	}
	cams, total, err := s.repo.ListCameras(ctx, q.SiteID, q.NVRID, q.Status, q.Search, q.PerPage, (q.Page-1)*q.PerPage)
	if err != nil {
		return nil, err
	}
	out := &dto.CCTVCameraListResponse{
		Data: make([]dto.CCTVCameraResponse, 0, len(cams)), Total: total, Page: q.Page, PerPage: q.PerPage,
		TotalPages: (total + q.PerPage - 1) / q.PerPage,
	}
	for _, c := range cams {
		out.Data = append(out.Data, s.cameraResp(c))
	}
	return out, nil
}

func (s *CCTVService) CreateCamera(ctx context.Context, req dto.CCTVCameraRequest) (*dto.CCTVCameraResponse, error) {
	m, password, err := s.cameraModel(ctx, req)
	if err != nil {
		return nil, err
	}
	if password != nil {
		if m.PasswordCipher, m.PasswordNonce, err = s.seal(*password); err != nil {
			return nil, err
		}
	}
	id, err := s.repo.CreateCamera(ctx, m)
	if err != nil {
		return nil, err
	}
	return s.getCamera(ctx, id)
}

func (s *CCTVService) UpdateCamera(ctx context.Context, id int64, req dto.CCTVCameraRequest) (*dto.CCTVCameraResponse, error) {
	m, password, err := s.cameraModel(ctx, req)
	if err != nil {
		return nil, err
	}
	setPass := password != nil
	if setPass {
		if m.PasswordCipher, m.PasswordNonce, err = s.seal(*password); err != nil {
			return nil, err
		}
	}
	ok, err := s.repo.UpdateCamera(ctx, id, m, setPass)
	if err != nil {
		return nil, err
	}
	if !ok {
		return nil, ErrCCTVNotFound
	}
	return s.getCamera(ctx, id)
}

func (s *CCTVService) getCamera(ctx context.Context, id int64) (*dto.CCTVCameraResponse, error) {
	c, err := s.repo.GetCamera(ctx, id)
	if err != nil {
		return nil, err
	}
	if c == nil {
		return nil, ErrCCTVNotFound
	}
	r := s.cameraResp(*c)
	return &r, nil
}

func (s *CCTVService) DeleteCamera(ctx context.Context, id int64) error {
	ok, err := s.repo.DeleteCamera(ctx, id)
	if err != nil {
		return err
	}
	if !ok {
		return ErrCCTVNotFound
	}
	return nil
}

// TestCamera probes the camera's stream now and stores the result.
func (s *CCTVService) TestCamera(ctx context.Context, id int64) (*dto.CCTVTestResponse, error) {
	c, err := s.repo.GetCamera(ctx, id)
	if err != nil {
		return nil, err
	}
	if c == nil {
		return nil, ErrCCTVNotFound
	}
	rawURL, user, pass := s.cameraTarget(*c)
	res := rtspprobe.Probe(ctx, rawURL, user, pass, s.cfg.ProbeTimeout)
	now := time.Now()
	lat := res.LatencyMs
	if err := s.repo.UpdateCameraProbe(ctx, id, models.CCTVProbeUpdate{
		Status: res.Status, Codec: res.Codec, AudioCodec: res.AudioCodec, LatencyMs: &lat, Error: res.Error, CheckedAt: now,
	}); err != nil {
		return nil, err
	}
	return testResp(res, maskURL(rawURL, user, pass != ""), now), nil
}

func (s *CCTVService) Summary(ctx context.Context) (*dto.CCTVSummaryResponse, error) {
	sites, nvrs, cams, online, offline, auth, unknown, err := s.repo.Summary(ctx)
	if err != nil {
		return nil, err
	}
	return &dto.CCTVSummaryResponse{Sites: sites, NVRs: nvrs, Cameras: cams, Online: online, Offline: offline, AuthFailed: auth, Unknown: unknown}, nil
}

func testResp(res rtspprobe.Result, masked string, at time.Time) *dto.CCTVTestResponse {
	return &dto.CCTVTestResponse{
		Status: res.Status, StatusCode: res.StatusCode, Codec: res.Codec, AudioCodec: res.AudioCodec,
		LatencyMs: res.LatencyMs, Error: res.Error, RTSPURL: masked, CheckedAt: at,
	}
}

// ── Background health sweep ──────────────────────────────────────────────

// StartHealthSweep probes every enabled camera every HealthInterval until ctx ends.
func (s *CCTVService) StartHealthSweep(ctx context.Context) {
	if s.cfg.HealthInterval <= 0 {
		log.Println("[cctv] health sweep disabled (CCTV_HEALTH_INTERVAL_SEC=0)")
		return
	}
	go func() {
		log.Printf("[cctv] health sweep every %s (concurrency=%d, timeout=%s)", s.cfg.HealthInterval, s.cfg.ProbeConcurrency, s.cfg.ProbeTimeout)
		t := time.NewTimer(30 * time.Second)
		defer t.Stop()
		for {
			select {
			case <-ctx.Done():
				return
			case <-t.C:
			}
			start := time.Now()
			n, err := s.sweepOnce(ctx)
			if err != nil {
				log.Printf("[cctv] health sweep error: %v", err)
			} else if n > 0 {
				log.Printf("[cctv] health sweep: %d stream(s) checked in %s", n, time.Since(start).Round(time.Millisecond))
			}
			t.Reset(s.cfg.HealthInterval)
		}
	}()
}

// sweepOnce probes cameras grouped per NVR: NVRs run in parallel, each NVR's cameras one
// at a time (recorders cap RTSP sessions). When the NVR's own credentials are rejected the
// remaining cameras on those credentials are marked auth_failed without another attempt,
// so the sweep cannot trigger the NVR's failed-login lockout.
func (s *CCTVService) sweepOnce(ctx context.Context) (int, error) {
	cams, err := s.repo.ListCamerasForSweep(ctx, s.cfg.SweepLimit)
	if err != nil {
		return 0, err
	}
	nvrs, err := s.repo.ListNVRs(ctx, 0, true)
	if err != nil {
		return 0, err
	}
	byNVR := map[int64][]models.CCTVCamera{}
	for _, c := range cams {
		byNVR[c.NVRID] = append(byNVR[c.NVRID], c)
	}

	var (
		wg      sync.WaitGroup
		mu      sync.Mutex
		checked int
		sem     = make(chan struct{}, s.cfg.ProbeConcurrency)
	)
	for _, n := range nvrs {
		n := n
		group := byNVR[n.ID]
		wg.Add(1)
		sem <- struct{}{}
		go func() {
			defer wg.Done()
			defer func() { <-sem }()
			count := s.sweepNVR(ctx, n, group)
			mu.Lock()
			checked += count
			mu.Unlock()
		}()
	}
	wg.Wait()
	return checked, ctx.Err()
}

func (s *CCTVService) sweepNVR(ctx context.Context, n models.CCTVNVR, cams []models.CCTVCamera) int {
	now := time.Now()
	if len(cams) == 0 {
		rawURL := nvrBaseURL(n) + streamPath(n.Vendor, n.PathTemplate, 1, "main")
		res := rtspprobe.Probe(ctx, rawURL, n.Username, s.open(n.PasswordCipher, n.PasswordNonce), s.cfg.ProbeTimeout)
		status := res.Status
		if status == rtspprobe.StatusNotFound {
			status = models.CCTVStatusOnline
		}
		_ = s.repo.UpdateNVRProbe(ctx, n.ID, models.CCTVProbeUpdate{Status: status, Error: res.Error, CheckedAt: now})
		return 1
	}

	nvrCredsRejected := false
	unreachable := ""
	online, authFailed := 0, 0
	lastErr := ""
	for _, c := range cams {
		if ctx.Err() != nil {
			break
		}
		ownCreds := s.cameraUsesOwnCreds(c)
		var res rtspprobe.Result
		switch {
		case !ownCreds && nvrCredsRejected:
			res = rtspprobe.Result{Status: rtspprobe.StatusAuthFailed, Error: "skipped: NVR credentials were rejected"}
		case c.URLOverride == "" && unreachable != "":
			res = rtspprobe.Result{Status: rtspprobe.StatusOffline, Error: "skipped: NVR unreachable (" + unreachable + ")"}
		default:
			rawURL, user, pass := s.cameraTarget(c)
			res = rtspprobe.Probe(ctx, rawURL, user, pass, s.cfg.ProbeTimeout)
			if res.Status == rtspprobe.StatusAuthFailed && !ownCreds {
				nvrCredsRejected = true
			}
			if res.Status == rtspprobe.StatusOffline && c.URLOverride == "" {
				unreachable = res.Error
			}
		}
		lat := res.LatencyMs
		_ = s.repo.UpdateCameraProbe(ctx, c.ID, models.CCTVProbeUpdate{
			Status: res.Status, Codec: res.Codec, AudioCodec: res.AudioCodec, LatencyMs: &lat, Error: res.Error, CheckedAt: time.Now(),
		})
		switch res.Status {
		case rtspprobe.StatusOnline:
			online++
		case rtspprobe.StatusAuthFailed:
			authFailed++
		}
		if res.Error != "" {
			lastErr = res.Error
		}
	}

	status := models.CCTVStatusOffline
	errText := lastErr
	switch {
	case online > 0:
		status, errText = models.CCTVStatusOnline, ""
	case authFailed > 0:
		status = models.CCTVStatusAuthFailed
	}
	_ = s.repo.UpdateNVRProbe(ctx, n.ID, models.CCTVProbeUpdate{Status: status, Error: errText, CheckedAt: now})
	return len(cams)
}

// LiveTarget resolves the RTSP URL + credentials the live relay pulls for a camera.
// Channel cameras on the main stream fall back to the sub stream when main is not H.264.
func (s *CCTVService) LiveTarget(ctx context.Context, cameraID int64) (cctvstream.Target, error) {
	c, err := s.repo.GetCamera(ctx, cameraID)
	if err != nil {
		return cctvstream.Target{}, err
	}
	if c == nil {
		return cctvstream.Target{}, ErrCCTVNotFound
	}
	if !c.Enabled || !c.NVR.Enabled {
		return cctvstream.Target{}, invalid("camera is disabled")
	}
	rawURL, user, pass := s.cameraTarget(*c)
	t := cctvstream.Target{URL: rawURL, User: user, Pass: pass}
	if c.URLOverride == "" && c.Stream == "main" {
		t.AltURL = nvrBaseURL(c.NVR) + streamPath(c.NVR.Vendor, c.NVR.PathTemplate, c.Channel, "sub")
	}
	return t, nil
}
