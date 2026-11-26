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

// Every NVR is reached on the standard RTSP port over TCP (fixed, not configurable;
// a var only so tests can point it at a local fake NVR).
var cctvRTSPPort = 554

const (
	cctvMaxChannel  = 256
	cctvMaxBulkSize = 256
)

// cctvVendorOrder is the URL-style detection order (most common first).
var cctvVendorOrder = []string{"hikvision", "dahua", "uniview"}

// CCTVConfig tunes the server-side RTSP checks.
type CCTVConfig struct {
	CredentialKey    string        // AES key secret for stored passwords
	ProbeTimeout     time.Duration // per RTSP probe
	ProbeConcurrency int           // NVRs probed in parallel by the sweep
	HealthInterval   time.Duration // 0 = no background sweep
	SweepLimit       int           // max cameras per sweep
}

type CCTVService struct {
	repo     *repository.CCTVRepo
	cfg      CCTVConfig
	key      []byte
	dropLive func([]int64) // stops open live relays for these cameras; set once at startup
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

// SetLiveDrop restarts live view after an NVR address or login change. Called once, before serve.
func (s *CCTVService) SetLiveDrop(fn func(cameraIDs []int64)) {
	s.dropLive = fn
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

// streamPath returns the RTSP path (+query) for a channel in a vendor's URL style.
func streamPath(vendor string, channel int, stream string) string {
	subtype, streamNo := "0", "1"
	if stream == "sub" {
		subtype, streamNo = "1", "2"
	}
	switch vendor {
	case "dahua":
		return fmt.Sprintf("/cam/realmonitor?channel=%d&subtype=%s", channel, subtype)
	case "uniview":
		return fmt.Sprintf("/unicast/c%d/s%s/live", channel, subtype)
	default: // hikvision: 101 = channel 1 main, 102 = channel 1 sub, 201 = channel 2 main …
		return fmt.Sprintf("/Streaming/Channels/%d0%s", channel, streamNo)
	}
}

func hostBaseURL(host string) string {
	return "rtsp://" + net.JoinHostPort(host, strconv.Itoa(cctvRTSPPort))
}

func cameraURL(c models.CCTVCamera) string {
	return hostBaseURL(c.NVR.Host) + streamPath(c.NVR.Vendor, c.Channel, c.Stream)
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

// detectVendor finds the NVR's URL style by probing channel 1 (main) in each style. The
// first answer that is not "not found" wins; an unreachable host or a rejected login stops
// at once (every style would fail the same way, and repeated bad logins lock NVR accounts).
func (s *CCTVService) detectVendor(ctx context.Context, host, user, pass, current string) (string, rtspprobe.Result) {
	order := cctvVendorOrder
	if current != "" { // try the stored style first
		order = append([]string{current}, without(cctvVendorOrder, current)...)
	}
	var first rtspprobe.Result
	for i, v := range order {
		res := rtspprobe.Probe(ctx, hostBaseURL(host)+streamPath(v, 1, "main"), user, pass, s.cfg.ProbeTimeout)
		if i == 0 {
			first = res
		}
		switch res.Status {
		case rtspprobe.StatusOnline:
			return v, res
		case rtspprobe.StatusOffline, rtspprobe.StatusAuthFailed:
			return orDefaultStr(current, order[0]), res
		}
	}
	return orDefaultStr(current, order[0]), first
}

func without(list []string, drop string) []string {
	out := make([]string, 0, len(list))
	for _, v := range list {
		if v != drop {
			out = append(out, v)
		}
	}
	return out
}

func orDefaultStr(v, def string) string {
	if v == "" {
		return def
	}
	return v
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

func checkChannel(ch int) error {
	if ch < 1 || ch > cctvMaxChannel {
		return invalid("channel must be between 1 and %d", cctvMaxChannel)
	}
	return nil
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
	return dto.CCTVNVRResponse{
		ID: n.ID, SiteID: n.SiteID, SiteName: n.SiteName, Name: n.Name, Vendor: n.Vendor, Host: n.Host,
		Username: n.Username, HasPassword: hasPass, Status: n.Status, LastCheckedAt: n.LastCheckedAt,
		LastError: n.LastError, Notes: n.Notes, CameraCount: n.CameraCount, OnlineCount: n.OnlineCount,
		SampleRTSPURL: maskURL(hostBaseURL(n.Host)+streamPath(n.Vendor, 1, "main"), n.Username, hasPass),
		CreatedAt:     n.CreatedAt, UpdatedAt: n.UpdatedAt,
	}
}

func (s *CCTVService) nvrModel(ctx context.Context, req dto.CCTVNVRRequest) (models.CCTVNVR, error) {
	m := models.CCTVNVR{
		SiteID: req.SiteID, Name: strings.TrimSpace(req.Name),
		Username: strings.TrimSpace(req.Username), Notes: strings.TrimSpace(req.Notes),
	}
	if m.Name == "" {
		return m, invalid("NVR name is required")
	}
	host, err := cleanHost(req.Host)
	if err != nil {
		return m, err
	}
	m.Host = host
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
	nvrs, err := s.repo.ListNVRs(ctx, siteID)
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
	pass := ""
	if req.Password != nil {
		pass = *req.Password
		if m.PasswordCipher, m.PasswordNonce, err = s.seal(pass); err != nil {
			return nil, err
		}
	}
	id, err := s.repo.CreateNVR(ctx, m)
	if err != nil {
		return nil, err
	}
	s.refreshNVR(ctx, id, m.Host, m.Username, pass, "")
	return s.getNVR(ctx, id)
}

func (s *CCTVService) UpdateNVR(ctx context.Context, id int64, req dto.CCTVNVRRequest) (*dto.CCTVNVRResponse, error) {
	m, err := s.nvrModel(ctx, req)
	if err != nil {
		return nil, err
	}
	before, err := s.repo.GetNVR(ctx, id)
	if err != nil {
		return nil, err
	}
	if before == nil {
		return nil, ErrCCTVNotFound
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
	if setPass || m.Host != before.Host || m.Username != before.Username {
		pass := s.open(before.PasswordCipher, before.PasswordNonce)
		if setPass {
			pass = *req.Password
		}
		s.refreshNVR(ctx, id, m.Host, m.Username, pass, before.Vendor)
		s.dropNVRLive(ctx, id)
	}
	return s.getNVR(ctx, id)
}

// dropNVRLive closes live sessions for this NVR's cameras so the next viewer pulls the new address.
func (s *CCTVService) dropNVRLive(ctx context.Context, nvrID int64) {
	if s.dropLive == nil {
		return
	}
	ids, err := s.repo.CameraIDsByNVR(ctx, nvrID)
	if err != nil {
		log.Printf("[cctv] NVR %d: list cameras to restart live view: %v", nvrID, err)
		return
	}
	s.dropLive(ids)
}

// refreshNVR detects the URL style and records the NVR's health after a save.
func (s *CCTVService) refreshNVR(ctx context.Context, id int64, host, user, pass, current string) {
	vendor, res := s.detectVendor(ctx, host, user, pass, current)
	if err := s.repo.SetNVRVendor(ctx, id, vendor); err != nil {
		log.Printf("[cctv] NVR %d: store vendor: %v", id, err)
	}
	_ = s.repo.UpdateNVRProbe(ctx, id, models.CCTVProbeUpdate{Status: nvrStatus(res.Status), Error: res.Error, CheckedAt: time.Now()})
}

// nvrStatus: an RTSP "not found" for channel 1 still proves the recorder is up.
func nvrStatus(probe string) string {
	if probe == rtspprobe.StatusNotFound {
		return models.CCTVStatusOnline
	}
	return probe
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

// TestNVR re-detects the URL style, probes channel 1 (main) and records the result.
func (s *CCTVService) TestNVR(ctx context.Context, id int64) (*dto.CCTVTestResponse, error) {
	n, err := s.repo.GetNVR(ctx, id)
	if err != nil {
		return nil, err
	}
	if n == nil {
		return nil, ErrCCTVNotFound
	}
	pass := s.open(n.PasswordCipher, n.PasswordNonce)
	vendor, res := s.detectVendor(ctx, n.Host, n.Username, pass, n.Vendor)
	if vendor != n.Vendor {
		_ = s.repo.SetNVRVendor(ctx, id, vendor)
	}
	now := time.Now()
	if err := s.repo.UpdateNVRProbe(ctx, id, models.CCTVProbeUpdate{Status: nvrStatus(res.Status), Error: res.Error, CheckedAt: now}); err != nil {
		return nil, err
	}
	rawURL := hostBaseURL(n.Host) + streamPath(vendor, 1, "main")
	return testResp(res, maskURL(rawURL, n.Username, len(n.PasswordCipher) > 0), now), nil
}

// ── Cameras ──────────────────────────────────────────────────────────────

func (s *CCTVService) cameraResp(c models.CCTVCamera) dto.CCTVCameraResponse {
	return dto.CCTVCameraResponse{
		ID: c.ID, NVRID: c.NVRID, NVRName: c.NVR.Name, SiteID: c.SiteID, SiteName: c.SiteName,
		Name: c.Name, Channel: c.Channel, Stream: c.Stream,
		RTSPURL: maskURL(cameraURL(c), c.NVR.Username, len(c.NVR.PasswordCipher) > 0),
		Status:  c.Status, Codec: c.Codec, AudioCodec: c.AudioCodec, LastLatencyMs: c.LastLatencyMs,
		LastCheckedAt: c.LastCheckedAt, LastError: c.LastError, Notes: c.Notes,
		CreatedAt: c.CreatedAt, UpdatedAt: c.UpdatedAt,
	}
}

func (s *CCTVService) cameraModel(ctx context.Context, req dto.CCTVCameraRequest) (models.CCTVCamera, error) {
	m := models.CCTVCamera{
		NVRID: req.NVRID, Name: strings.TrimSpace(req.Name), Channel: req.Channel, Notes: strings.TrimSpace(req.Notes),
	}
	if m.Name == "" {
		return m, invalid("camera name is required")
	}
	stream, err := normalizeStream(req.Stream)
	if err != nil {
		return m, err
	}
	m.Stream = stream
	if err := checkChannel(m.Channel); err != nil {
		return m, err
	}
	nvr, err := s.repo.GetNVR(ctx, m.NVRID)
	if err != nil {
		return m, err
	}
	if nvr == nil {
		return m, invalid("NVR not found")
	}
	return m, nil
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
	m, err := s.cameraModel(ctx, req)
	if err != nil {
		return nil, err
	}
	id, err := s.repo.CreateCamera(ctx, m)
	if err != nil {
		return nil, err
	}
	return s.getCamera(ctx, id)
}

// CreateCamerasBulk adds a camera for every channel in the range, named "<NVR> · Ch N".
func (s *CCTVService) CreateCamerasBulk(ctx context.Context, req dto.CCTVBulkCameraRequest) (*dto.CCTVBulkCameraResponse, error) {
	if err := checkChannel(req.ChannelFrom); err != nil {
		return nil, invalid("start channel must be between 1 and %d", cctvMaxChannel)
	}
	if err := checkChannel(req.ChannelTo); err != nil {
		return nil, invalid("end channel must be between 1 and %d", cctvMaxChannel)
	}
	if req.ChannelTo < req.ChannelFrom {
		return nil, invalid("end channel must be the same as or after the start channel")
	}
	if req.ChannelTo-req.ChannelFrom+1 > cctvMaxBulkSize {
		return nil, invalid("at most %d channels at once", cctvMaxBulkSize)
	}
	stream, err := normalizeStream(req.Stream)
	if err != nil {
		return nil, err
	}
	nvr, err := s.repo.GetNVR(ctx, req.NVRID)
	if err != nil {
		return nil, err
	}
	if nvr == nil {
		return nil, invalid("NVR not found")
	}
	created, skipped, err := s.repo.CreateCamerasBulk(ctx, nvr.ID, nvr.Name, stream, req.ChannelFrom, req.ChannelTo)
	if err != nil {
		return nil, err
	}
	return &dto.CCTVBulkCameraResponse{Created: len(created), Skipped: skipped, Channels: created}, nil
}

func (s *CCTVService) UpdateCamera(ctx context.Context, id int64, req dto.CCTVCameraRequest) (*dto.CCTVCameraResponse, error) {
	m, err := s.cameraModel(ctx, req)
	if err != nil {
		return nil, err
	}
	ok, err := s.repo.UpdateCamera(ctx, id, m)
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
	rawURL := cameraURL(*c)
	pass := s.open(c.NVR.PasswordCipher, c.NVR.PasswordNonce)
	res := rtspprobe.Probe(ctx, rawURL, c.NVR.Username, pass, s.cfg.ProbeTimeout)
	now := time.Now()
	lat := res.LatencyMs
	if err := s.repo.UpdateCameraProbe(ctx, id, models.CCTVProbeUpdate{
		Status: res.Status, Codec: res.Codec, AudioCodec: res.AudioCodec, LatencyMs: &lat, Error: res.Error, CheckedAt: now,
	}); err != nil {
		return nil, err
	}
	return testResp(res, maskURL(rawURL, c.NVR.Username, pass != ""), now), nil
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

// LiveTarget resolves the RTSP URL + NVR login the live relay pulls for a camera. A main
// stream falls back to the sub stream when main is not H.264.
func (s *CCTVService) LiveTarget(ctx context.Context, cameraID int64) (cctvstream.Target, error) {
	c, err := s.repo.GetCamera(ctx, cameraID)
	if err != nil {
		return cctvstream.Target{}, err
	}
	if c == nil {
		return cctvstream.Target{}, ErrCCTVNotFound
	}
	t := cctvstream.Target{URL: cameraURL(*c), User: c.NVR.Username, Pass: s.open(c.NVR.PasswordCipher, c.NVR.PasswordNonce)}
	if c.Stream == "main" {
		t.AltURL = hostBaseURL(c.NVR.Host) + streamPath(c.NVR.Vendor, c.Channel, "sub")
	}
	return t, nil
}

// ── Background health sweep ──────────────────────────────────────────────

// StartHealthSweep probes every camera every HealthInterval until ctx ends.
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
// at a time (recorders cap RTSP sessions). Once the NVR rejects its login or is unreachable,
// its remaining cameras are marked without another attempt, so the sweep cannot trigger the
// NVR's failed-login lockout.
func (s *CCTVService) sweepOnce(ctx context.Context) (int, error) {
	cams, err := s.repo.ListCamerasForSweep(ctx, s.cfg.SweepLimit)
	if err != nil {
		return 0, err
	}
	nvrs, err := s.repo.ListNVRs(ctx, 0)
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
	pass := s.open(n.PasswordCipher, n.PasswordNonce)
	if len(cams) == 0 {
		res := rtspprobe.Probe(ctx, hostBaseURL(n.Host)+streamPath(n.Vendor, 1, "main"), n.Username, pass, s.cfg.ProbeTimeout)
		_ = s.repo.UpdateNVRProbe(ctx, n.ID, models.CCTVProbeUpdate{Status: nvrStatus(res.Status), Error: res.Error, CheckedAt: now})
		return 1
	}

	stop := rtspprobe.Result{} // set once the NVR is unreachable or rejects the login
	online, authFailed := 0, 0
	lastErr := ""
	for _, c := range cams {
		if ctx.Err() != nil {
			break
		}
		var res rtspprobe.Result
		if stop.Status != "" {
			res = rtspprobe.Result{Status: stop.Status, Error: "skipped: " + stop.Error}
		} else {
			res = rtspprobe.Probe(ctx, cameraURL(c), n.Username, pass, s.cfg.ProbeTimeout)
			if res.Status == rtspprobe.StatusAuthFailed || res.Status == rtspprobe.StatusOffline {
				stop = res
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

	status, errText := models.CCTVStatusOffline, lastErr
	switch {
	case online > 0:
		status, errText = models.CCTVStatusOnline, ""
	case authFailed > 0:
		status = models.CCTVStatusAuthFailed
	}
	_ = s.repo.UpdateNVRProbe(ctx, n.ID, models.CCTVProbeUpdate{Status: status, Error: errText, CheckedAt: now})
	return len(cams)
}

// ── Camera attendance (camera_worker) ────────────────────────────────────

// AttendanceCamera is one camera the camera_worker reads, with the NVR login inside the URL.
type AttendanceCamera struct {
	ID       int64  `json:"id"`
	Name     string `json:"name"`
	SiteName string `json:"siteName"`
	NVRName  string `json:"nvrName"`
	Channel  int    `json:"channel"`
	Stream   string `json:"stream"`
	// URL carries user:password (server-to-worker only, never shown in the web UI).
	URL    string `json:"url"`
	AltURL string `json:"altUrl,omitempty"`
}

func withCredentials(rawURL, user, pass string) string {
	if user == "" {
		return rawURL
	}
	u, err := url.Parse(rawURL)
	if err != nil {
		return rawURL
	}
	if pass != "" {
		u.User = url.UserPassword(user, pass)
	} else {
		u.User = url.User(user)
	}
	return u.String()
}

// AttendanceCameras lists every live camera for the camera_worker. When an NVR channel is
// registered as both main and sub, only one entry is returned (main preferred — more pixels
// per face); AltURL is the other stream so the worker can fall back.
func (s *CCTVService) AttendanceCameras(ctx context.Context) ([]AttendanceCamera, error) {
	cams, err := s.repo.ListCamerasForSweep(ctx, 5000)
	if err != nil {
		return nil, err
	}
	type key struct {
		nvr int64
		ch  int
	}
	chosen := map[key]models.CCTVCamera{}
	order := []key{}
	for _, c := range cams {
		k := key{c.NVRID, c.Channel}
		prev, seen := chosen[k]
		if !seen {
			order = append(order, k)
			chosen[k] = c
			continue
		}
		if prev.Stream != "main" && c.Stream == "main" {
			chosen[k] = c
		}
	}
	out := make([]AttendanceCamera, 0, len(order))
	for _, k := range order {
		c := chosen[k]
		pass := s.open(c.NVR.PasswordCipher, c.NVR.PasswordNonce)
		other := "sub"
		if c.Stream == "sub" {
			other = "main"
		}
		out = append(out, AttendanceCamera{
			ID:       c.ID,
			Name:     c.Name,
			SiteName: c.SiteName,
			NVRName:  c.NVR.Name,
			Channel:  c.Channel,
			Stream:   c.Stream,
			URL:      withCredentials(cameraURL(c), c.NVR.Username, pass),
			AltURL:   withCredentials(hostBaseURL(c.NVR.Host)+streamPath(c.NVR.Vendor, c.Channel, other), c.NVR.Username, pass),
		})
	}
	return out, nil
}

// CameraLabel returns a camera's name and site (ok=false when it does not exist).
func (s *CCTVService) CameraLabel(ctx context.Context, id int64) (name, site string, ok bool, err error) {
	c, err := s.repo.GetCamera(ctx, id)
	if err != nil || c == nil {
		return "", "", false, err
	}
	return c.Name, c.SiteName, true, nil
}
