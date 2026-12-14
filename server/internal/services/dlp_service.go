package services

import (
	"log"
	"context"
	"crypto/rand"
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"sort"
	"strings"
	"time"

	"github.com/alpha-ai-tracker/server/internal/dto"
	"github.com/alpha-ai-tracker/server/internal/models"
	"github.com/alpha-ai-tracker/server/internal/repository"
	"github.com/jackc/pgx/v5"
	"github.com/jackc/pgx/v5/pgconn"
)

var allowedTriggers = map[string]bool{
	"usb_storage": true, "usb_file": true,
	"software_install": true, "software_uninstall": true, "cloud_sync_folder": true,
	"file_transfer": true, "email": true,
	// Enforced by the Windows DlpService (FileTransferEnforcer) when action blocks.
	"file_download": true, "file_upload": true,
}
var allowedActions = map[string]bool{"alert": true, "block": true, "alert_block": true}
var allowedSeverities = map[string]bool{"critical": true, "high": true, "medium": true, "low": true}
var allowedAlertStatuses = map[string]bool{
	"open": true, "investigating": true, "resolved": true, "false_positive": true,
}

type DlpService struct {
	repo              *repository.DlpRepo
	deviceRepo        *repository.DeviceRepo // optional; pause unlock on policy pull
	runtimeSettings   *repository.RuntimeSettingsRepo
	platformHosts     []string
	removalCodeTTLMin int
	// policyNotifier is called after every successful Publish (e.g. presence hub
	// broadcast "policy_changed" so connected PCs pull immediately). Optional.
	policyNotifier func() int
	// ruleSetOverlay lays the per-employee / per-PC rule set (migration 091) over the bundle
	// pulled by one device. Returns the new bundle and true when a set applied. Optional.
	ruleSetOverlay func(ctx context.Context, employeeID, machineID string, bundle json.RawMessage) (json.RawMessage, bool, error)
}

// SetRuleSetOverlay attaches the per-device rule-set overlay (nil = org-wide policy only).
func (s *DlpService) SetRuleSetOverlay(fn func(ctx context.Context, employeeID, machineID string, bundle json.RawMessage) (json.RawMessage, bool, error)) {
	s.ruleSetOverlay = fn
}

// PublishNow publishes a new policy version so every PC re-pulls (rule-set edits).
func (s *DlpService) PublishNow(ctx context.Context, userID string) {
	s.publishAfterDraftMutation(ctx, userID)
}

// SetPolicyNotifier attaches the post-publish push (nil = poll-only, previous behaviour).
func (s *DlpService) SetPolicyNotifier(fn func() int) {
	s.policyNotifier = fn
}

func NewDlpService(repo *repository.DlpRepo, removalCodeTTLMin int) *DlpService {
	if removalCodeTTLMin <= 0 {
		removalCodeTTLMin = 60
	}
	return &DlpService{repo: repo, removalCodeTTLMin: removalCodeTTLMin}
}

// WithPlatformAllow attaches the compiled platform host list (snapshotted on Publish).
func (s *DlpService) WithPlatformAllow(hosts []string) *DlpService {
	s.platformHosts = cleanStringsCopy(hosts)
	return s
}

// WithDeviceRepo enables machine-scoped lockdown pause on policy pull / admin pause.
func (s *DlpService) WithDeviceRepo(devices *repository.DeviceRepo) *DlpService {
	s.deviceRepo = devices
	return s
}

// WithRuntimeSettings snapshots org runtime flags into each published policy bundle.
func (s *DlpService) WithRuntimeSettings(repo *repository.RuntimeSettingsRepo) *DlpService {
	s.runtimeSettings = repo
	return s
}

func cleanStringsCopy(values []string) []string {
	out := make([]string, 0, len(values))
	seen := map[string]struct{}{}
	for _, v := range values {
		v = NormalizeDomain(v)
		if v == "" {
			continue
		}
		if _, ok := seen[v]; ok {
			continue
		}
		seen[v] = struct{}{}
		out = append(out, v)
	}
	return out
}

// ── Rules ───────────────────────────────────────────────────────────────────

func (s *DlpService) ListRules(ctx context.Context) ([]models.DlpRule, error) {
	return s.repo.ListRules(ctx)
}

func (s *DlpService) GetRule(ctx context.Context, id string) (*models.DlpRule, error) {
	rule, err := s.repo.GetRule(ctx, id)
	if err != nil {
		return nil, err
	}
	if rule == nil {
		return nil, fmt.Errorf("dlp rule not found")
	}
	return rule, nil
}

func (s *DlpService) CreateRule(ctx context.Context, req dto.CreateDlpRuleRequest) (*models.DlpRule, error) {
	name := strings.TrimSpace(req.Name)
	if name == "" {
		return nil, fmt.Errorf("name is required")
	}
	trigger := strings.TrimSpace(req.Trigger)
	if trigger == "web_navigate" {
		return nil, fmt.Errorf("web_navigate rules must be created in Web Blocker")
	}
	if !allowedTriggers[trigger] {
		return nil, fmt.Errorf("invalid trigger")
	}
	action := strings.TrimSpace(req.Action)
	if action == "" {
		action = "alert"
	}
	if !allowedActions[action] {
		return nil, fmt.Errorf("invalid action")
	}
	severity := strings.TrimSpace(req.Severity)
	if severity == "" {
		severity = "medium"
	}
	if !allowedSeverities[severity] {
		return nil, fmt.Errorf("invalid severity")
	}
	enabled := true
	if req.Enabled != nil {
		enabled = *req.Enabled
	}
	scopeAll := true
	if req.ScopeAll != nil {
		scopeAll = *req.ScopeAll
	}
	return s.repo.CreateRule(ctx, name, trigger, action, severity, enabled, scopeAll, req.Extensions, req.Patterns)
}

func (s *DlpService) UpdateRule(ctx context.Context, id string, req dto.UpdateDlpRuleRequest, changedBy *string) (*models.DlpRule, error) {
	if req.Trigger != nil && *req.Trigger == "web_navigate" {
		return nil, fmt.Errorf("web_navigate rules must be created in Web Blocker")
	}
	if req.Trigger != nil && !allowedTriggers[*req.Trigger] {
		return nil, fmt.Errorf("invalid trigger")
	}
	if req.Action != nil && !allowedActions[*req.Action] {
		return nil, fmt.Errorf("invalid action")
	}
	if req.Severity != nil && !allowedSeverities[*req.Severity] {
		return nil, fmt.Errorf("invalid severity")
	}
	rule, err := s.repo.UpdateRule(ctx, id, req.Name, req.Enabled, req.Trigger, req.Action, req.Severity, req.ScopeAll, req.Extensions, req.Patterns, changedBy)
	if err != nil {
		return nil, err
	}
	if rule == nil {
		return nil, fmt.Errorf("dlp rule not found")
	}
	return rule, nil
}

func (s *DlpService) DeleteRule(ctx context.Context, id string) error {
	return s.repo.SoftDeleteRule(ctx, id)
}

func (s *DlpService) ListDlpRuleRevisions(ctx context.Context, ruleID string) ([]models.DlpRuleRevision, error) {
	cur, err := s.repo.GetRule(ctx, ruleID)
	if err != nil {
		return nil, err
	}
	if cur == nil {
		return nil, fmt.Errorf("dlp rule not found")
	}
	return s.repo.ListDlpRuleRevisions(ctx, ruleID)
}

// ── Web blocker ─────────────────────────────────────────────────────────────

func (s *DlpService) ListWebBlockerRules(ctx context.Context) ([]models.WebBlockerRule, error) {
	return s.repo.ListWebBlockerRules(ctx)
}

func (s *DlpService) GetWebBlockerRule(ctx context.Context, id string) (*models.WebBlockerRule, error) {
	rule, err := s.repo.GetWebBlockerRule(ctx, id)
	if err != nil {
		return nil, err
	}
	if rule == nil {
		return nil, fmt.Errorf("web blocker rule not found")
	}
	return rule, nil
}

func (s *DlpService) CreateWebBlockerRule(ctx context.Context, req dto.CreateWebBlockerRuleRequest) (*models.WebBlockerRule, error) {
	rule, err := validateWebBlockerCreate(req)
	if err != nil {
		return nil, err
	}
	return s.repo.CreateWebBlockerRule(ctx, rule)
}

func (s *DlpService) UpdateWebBlockerRule(ctx context.Context, id string, req dto.UpdateWebBlockerRuleRequest, changedBy *string) (*models.WebBlockerRule, error) {
	cur, err := s.repo.GetWebBlockerRule(ctx, id)
	if err != nil {
		return nil, err
	}
	if cur == nil {
		return nil, fmt.Errorf("web blocker rule not found")
	}
	if req.Name != nil {
		cur.Name = strings.TrimSpace(*req.Name)
	}
	if req.Enabled != nil {
		cur.Enabled = *req.Enabled
	}
	if req.Action != nil {
		cur.Action = strings.TrimSpace(*req.Action)
	}
	if req.Severity != nil {
		cur.Severity = strings.TrimSpace(*req.Severity)
	}
	if req.ScopeAll != nil {
		cur.ScopeAll = *req.ScopeAll
	}
	if req.Domains != nil {
		cur.Domains = normalizeDomainList(*req.Domains)
	}
	if req.Paths != nil {
		cur.Paths = normalizePathList(*req.Paths)
	}
	if req.ScheduleEnabled != nil {
		cur.ScheduleEnabled = *req.ScheduleEnabled
	}
	if req.ScheduleStart != nil {
		cur.ScheduleStart = strings.TrimSpace(*req.ScheduleStart)
	}
	if req.ScheduleEnd != nil {
		cur.ScheduleEnd = strings.TrimSpace(*req.ScheduleEnd)
	}
	if req.ScheduleTimezone != nil {
		cur.ScheduleTimezone = strings.TrimSpace(*req.ScheduleTimezone)
	}
	if req.ScheduleDays != nil {
		cur.ScheduleDays = *req.ScheduleDays
	}
	if req.ExpandRelated != nil && *req.ExpandRelated {
		cur.Domains = ExpandRelatedDomains(cur.Domains)
	}
	if err := validateWebBlockerRule(*cur); err != nil {
		return nil, err
	}
	rule, err := s.repo.UpdateWebBlockerRule(ctx, id, *cur, changedBy)
	if err != nil {
		return nil, err
	}
	if rule == nil {
		return nil, fmt.Errorf("web blocker rule not found")
	}
	return rule, nil
}

func (s *DlpService) DeleteWebBlockerRule(ctx context.Context, id string) error {
	return s.repo.SoftDeleteWebBlockerRule(ctx, id)
}

func (s *DlpService) ListWebBlockerRevisions(ctx context.Context, ruleID string) ([]models.WebBlockerRuleRevision, error) {
	cur, err := s.repo.GetWebBlockerRule(ctx, ruleID)
	if err != nil {
		return nil, err
	}
	if cur == nil {
		return nil, fmt.Errorf("web blocker rule not found")
	}
	return s.repo.ListWebBlockerRevisions(ctx, ruleID)
}

func (s *DlpService) ExpandWebBlockerDomains(domains []string) dto.ExpandWebBlockerDomainsResponse {
	normalized := normalizeDomainList(domains)
	expanded := ExpandRelatedDomains(normalized)
	return dto.ExpandWebBlockerDomainsResponse{
		Domains:   expanded,
		Suggested: SuggestRelatedDomains(normalized),
	}
}

func validateWebBlockerCreate(req dto.CreateWebBlockerRuleRequest) (models.WebBlockerRule, error) {
	enabled, scopeAll := true, true
	if req.Enabled != nil {
		enabled = *req.Enabled
	}
	if req.ScopeAll != nil {
		scopeAll = *req.ScopeAll
	}
	domains := normalizeDomainList(req.Domains)
	if req.ExpandRelated {
		domains = ExpandRelatedDomains(domains)
	}
	rule := models.WebBlockerRule{
		Name: strings.TrimSpace(req.Name), Enabled: enabled,
		Action: strings.TrimSpace(req.Action), Severity: strings.TrimSpace(req.Severity),
		ScopeAll: scopeAll, Domains: domains, Paths: normalizePathList(req.Paths),
		ScheduleEnabled: req.ScheduleEnabled, ScheduleStart: strings.TrimSpace(req.ScheduleStart),
		ScheduleEnd: strings.TrimSpace(req.ScheduleEnd), ScheduleTimezone: strings.TrimSpace(req.ScheduleTimezone),
		ScheduleDays: req.ScheduleDays,
	}
	if rule.Action == "" {
		rule.Action = "block"
	}
	if rule.Severity == "" {
		rule.Severity = "medium"
	}
	if rule.ScheduleTimezone == "" {
		rule.ScheduleTimezone = "UTC"
	}
	return rule, validateWebBlockerRule(rule)
}

func normalizeDomainList(in []string) []string {
	seen := map[string]struct{}{}
	out := make([]string, 0, len(in))
	for _, raw := range in {
		d := NormalizeDomain(raw)
		if d == "" {
			continue
		}
		if _, ok := seen[d]; ok {
			continue
		}
		seen[d] = struct{}{}
		out = append(out, d)
	}
	return out
}

func normalizePathList(in []string) []string {
	seen := map[string]struct{}{}
	out := make([]string, 0, len(in))
	for _, raw := range in {
		p := strings.TrimSpace(raw)
		if p == "" {
			continue
		}
		if _, ok := seen[p]; ok {
			continue
		}
		seen[p] = struct{}{}
		out = append(out, p)
	}
	return out
}

func validateWebBlockerRule(rule models.WebBlockerRule) error {
	if strings.TrimSpace(rule.Name) == "" {
		return fmt.Errorf("name is required")
	}
	if !allowedActions[rule.Action] {
		return fmt.Errorf("invalid action")
	}
	if !allowedSeverities[rule.Severity] {
		return fmt.Errorf("invalid severity")
	}
	if len(rule.Domains) == 0 {
		return fmt.Errorf("at least one domain is required")
	}
	allowedDays := map[string]bool{"mon": true, "tue": true, "wed": true, "thu": true, "fri": true, "sat": true, "sun": true}
	for _, day := range rule.ScheduleDays {
		if !allowedDays[strings.ToLower(strings.TrimSpace(day))] {
			return fmt.Errorf("invalid schedule day")
		}
	}
	if rule.ScheduleEnabled && (rule.ScheduleStart == "" || rule.ScheduleEnd == "") {
		return fmt.Errorf("schedule start and end are required when schedule is enabled")
	}
	return nil
}

// Publish compiles enabled rules + shadow deny + lockdown draft into an immutable policy version.
func (s *DlpService) Publish(ctx context.Context, publishedBy *string) (*dto.PublishDlpPolicyResponse, error) {
	var resp *dto.PublishDlpPolicyResponse
	err := s.repo.InTransaction(ctx, func(r *repository.DlpRepo) error {
		var err error
		resp, err = s.publishWithRepo(ctx, r, publishedBy)
		return err
	})
	if err != nil {
		return nil, err
	}
	if s.policyNotifier != nil && resp != nil {
		n := s.policyNotifier()
		log.Printf("[dlp] policy v%d published — pushed policy_changed to %d connected device(s)", resp.PolicyVersion, n)
	}
	return resp, nil
}

// publishWithRepo compiles a complete immutable policy version on the given repo
// (pool or transaction). Callers that mutate drafts must use the same transaction
// so a draft change cannot become visible without its matching policy version.
func (s *DlpService) publishWithRepo(ctx context.Context, repo *repository.DlpRepo, publishedBy *string) (*dto.PublishDlpPolicyResponse, error) {
	rules, err := repo.ListEnabledRules(ctx)
	if err != nil {
		return nil, err
	}
	webRules, err := repo.ListEnabledWebBlockerRules(ctx)
	if err != nil {
		return nil, err
	}
	domains, _, err := repo.ListUnauthorizedShadowDeny(ctx)
	if err != nil {
		return nil, err
	}
	lockdown, allowHosts, _, err := repo.GetLockdownDraft(ctx)
	if err != nil {
		return nil, err
	}
	// Host-only browse: published allow.hosts always include curated related CDNs
	// (e.g. bing.com → th.bing.com) so Edge≠internet until a host is allowlisted,
	// and a single admin entry is enough for that site's search CDN set.
	allowHosts = ExpandRelatedDomains(allowHosts)
	allowApps, err := repo.ExpandEnabledAllowApps(ctx)
	if err != nil {
		return nil, err
	}
	if lockdown && len(allowHosts) > repository.MaxLockdownAllowHosts {
		return nil, fmt.Errorf("allow hosts cap exceeded: %d > %d", len(allowHosts), repository.MaxLockdownAllowHosts)
	}
	if lockdown && len(allowApps) > repository.MaxLockdownAllowApps {
		return nil, fmt.Errorf("allow apps cap exceeded: %d > %d", len(allowApps), repository.MaxLockdownAllowApps)
	}
	// Production fail-closed: never publish an explicit open lockdown:false.
	// Lab can still draft false; publish forces true so fleet stays denied.
	if !lockdown {
		log.Printf("[dlp] publish forced lockdown=true (draft was false) — production fail-closed")
		lockdown = true
	}
	platformHosts := s.platformHosts
	ver, err := repo.InsertPolicyVersion(ctx, "pending", publishedBy)
	if err != nil {
		return nil, err
	}
	if err := repo.PublishSnapshot(ctx, ver.Version, rules, webRules, domains, lockdown, allowHosts, platformHosts, allowApps); err != nil {
		return nil, err
	}
	if err := repo.SnapshotDeviceControl(ctx, ver.Version); err != nil {
		return nil, err
	}
	if s.runtimeSettings != nil {
		settings, err := s.runtimeSettings.Get(ctx)
		if err != nil {
			return nil, fmt.Errorf("runtime settings: %w", err)
		}
		if err := repo.SnapshotClientFlags(ctx, ver.Version, settings.ToWire()); err != nil {
			return nil, fmt.Errorf("snapshot clientFlags: %w", err)
		}
	}
	final, err := repo.AssembleBundleJSON(ctx, ver.Version)
	if err != nil {
		return nil, err
	}
	if err := validateCompleteBundle(final); err != nil {
		return nil, err
	}
	sum := sha256.Sum256(final)
	finalHash := "sha256:" + hex.EncodeToString(sum[:])
	if err := repo.UpdatePolicyHash(ctx, ver.Version, finalHash); err != nil {
		return nil, err
	}
	return &dto.PublishDlpPolicyResponse{
		PolicyVersion: ver.Version,
		Hash:          finalHash,
		PublishedAt:   ver.PublishedAt,
		RuleCount:     len(rules) + len(webRules),
	}, nil
}

func validateCompleteBundle(raw json.RawMessage) error {
	var m map[string]json.RawMessage
	if err := json.Unmarshal(raw, &m); err != nil {
		return fmt.Errorf("incomplete policy bundle: %w", err)
	}
	required := []string{"policyVersion", "lockdown", "platformAllow", "allow", "rules", "shadowDeny", "deviceControl"}
	for _, k := range required {
		if _, ok := m[k]; !ok {
			return fmt.Errorf("incomplete policy bundle: missing %s", k)
		}
	}
	// clientFlags is required on new publishes (087+). Older LKG bundles without it
	// are still accepted by agents; validate only when the key is present as null.
	if raw, ok := m["clientFlags"]; ok && string(raw) == "null" {
		return fmt.Errorf("incomplete policy bundle: clientFlags is null")
	}
	return nil
}

// publishAfterDraftMutation publishes inside the same advisory transaction when possible.
func (s *DlpService) publishAfterDraftMutation(ctx context.Context, userID string) {
	var publishedBy *string
	if strings.TrimSpace(userID) != "" {
		publishedBy = &userID
	}
	if _, err := s.Publish(ctx, publishedBy); err != nil {
		log.Printf("[dlp] auto-publish after draft mutation failed: %v", err)
	}
}

// GetLockdownDraft returns the editable lockdown settings + compiled platform hosts.
func (s *DlpService) GetLockdownDraft(ctx context.Context) (*dto.LockdownDraftResponse, error) {
	lockdown, hosts, apps, err := s.repo.GetLockdownDraft(ctx)
	if err != nil {
		return nil, err
	}
	if hosts == nil {
		hosts = []string{}
	}
	outApps := make([]dto.LockdownAllowApp, 0, len(apps))
	for _, a := range apps {
		outApps = append(outApps, dto.LockdownAllowApp{
			Publisher: a.Publisher, Product: a.Product, Sha256: a.Sha256, Path: a.Path,
		})
	}
	platform := s.platformHosts
	if platform == nil {
		platform = []string{}
	}
	return &dto.LockdownDraftResponse{
		Lockdown:      lockdown,
		AllowHosts:    hosts,
		AllowApps:     outApps,
		PlatformAllow: platform,
		MaxAllowHosts: repository.MaxLockdownAllowHosts,
		MaxAllowApps:  repository.MaxLockdownAllowApps,
		HostCount:     len(hosts),
		AppCount:      len(outApps),
	}, nil
}

func totalPages(total, perPage int) int {
	if perPage < 1 {
		perPage = 30
	}
	if total <= 0 {
		return 0
	}
	return (total + perPage - 1) / perPage
}

func mapAllowHost(row repository.AllowHostListRow) dto.AllowHostRow {
	return dto.AllowHostRow{
		ID: row.ID, Host: row.Host, Note: row.Note, Enabled: row.Enabled,
		CreatedBy: row.CreatedBy, CreatedByName: row.CreatedByName,
		UpdatedBy: row.UpdatedBy, UpdatedByName: row.UpdatedByName,
		CreatedAt: row.CreatedAt, UpdatedAt: row.UpdatedAt,
	}
}

func mapAllowApp(row repository.AllowAppListRow) dto.AllowAppRow {
	return dto.AllowAppRow{
		ID: row.ID, InstalledApplicationID: row.InstalledApplicationID, AppName: row.AppName,
		Publisher: row.Publisher, Product: row.Product, Sha256: row.Sha256, InstallPath: row.InstallPath,
		Note: row.Note, Enabled: row.Enabled,
		CreatedBy: row.CreatedBy, CreatedByName: row.CreatedByName,
		UpdatedBy: row.UpdatedBy, UpdatedByName: row.UpdatedByName,
		CreatedAt: row.CreatedAt, UpdatedAt: row.UpdatedAt,
	}
}

func (s *DlpService) ListAllowHosts(ctx context.Context, q dto.AllowListQuery) (*dto.AllowHostListResponse, error) {
	page, perPage, _ := pagePer(q.Page, q.PerPage)
	total, err := s.repo.CountAllowHosts(ctx, q.Q, q.CreatedBy, q.Enabled)
	if err != nil {
		return nil, err
	}
	rows, err := s.repo.ListAllowHosts(ctx, q.Q, q.CreatedBy, q.Enabled, page, perPage)
	if err != nil {
		return nil, err
	}
	out := make([]dto.AllowHostRow, 0, len(rows))
	for _, r := range rows {
		out = append(out, mapAllowHost(r))
	}
	return &dto.AllowHostListResponse{
		Hosts: out, Total: total, Page: page, PerPage: perPage, TotalPages: totalPages(total, perPage),
	}, nil
}

func (s *DlpService) CreateAllowHost(ctx context.Context, req dto.CreateAllowHostRequest, userID string) (*dto.AllowHostRow, error) {
	host := NormalizeAllowHost(req.Host)
	if host == "" {
		return nil, fmt.Errorf("host is required")
	}
	count, err := s.repo.CountAllowHosts(ctx, "", "", "")
	if err != nil {
		return nil, err
	}
	if count >= repository.MaxLockdownAllowHosts {
		return nil, fmt.Errorf("allow hosts cap exceeded: %d >= %d", count, repository.MaxLockdownAllowHosts)
	}
	var uid *string
	if strings.TrimSpace(userID) != "" {
		uid = &userID
	}
	enabled := true
	if req.Enabled != nil {
		enabled = *req.Enabled
	}
	note := strings.TrimSpace(req.Note)
	row, err := s.repo.InsertAllowHost(ctx, host, note, enabled, uid)
	if err != nil {
		if strings.Contains(strings.ToLower(err.Error()), "unique") ||
			strings.Contains(err.Error(), "duplicate key") {
			return nil, fmt.Errorf("host already on the allow list")
		}
		return nil, err
	}
	// Auto-expand related CDN / www / m hosts into the draft so Bing search (etc.)
	// works from a single allowlist entry without opening microsoft.com broadly.
	s.insertRelatedAllowHosts(ctx, host, enabled, uid, note)

	// Refresh names
	list, err := s.repo.ListAllowHosts(ctx, host, "", "", 1, 1)
	var out *dto.AllowHostRow
	if err == nil && len(list) > 0 {
		out = ptrAllowHost(mapAllowHost(list[0]))
	} else {
		out = ptrAllowHost(mapAllowHost(*row))
	}
	s.publishAfterDraftMutation(ctx, userID)
	return out, nil
}

// insertRelatedAllowHosts best-effort inserts ExpandRelatedDomains siblings for host.
// Duplicates and cap exhaustion are ignored so the primary create still succeeds.
func (s *DlpService) insertRelatedAllowHosts(ctx context.Context, host string, enabled bool, uid *string, primaryNote string) {
	expanded := ExpandRelatedDomains([]string{host})
	relNote := "auto: related to " + host
	if primaryNote != "" {
		relNote = primaryNote + " (related)"
	}
	for _, h := range expanded {
		if h == host {
			continue
		}
		count, err := s.repo.CountAllowHosts(ctx, "", "", "")
		if err != nil || count >= repository.MaxLockdownAllowHosts {
			return
		}
		if _, err := s.repo.InsertAllowHost(ctx, h, relNote, enabled, uid); err != nil {
			// Unique / race — already present; keep going.
			continue
		}
	}
}

func ptrAllowHost(r dto.AllowHostRow) *dto.AllowHostRow { return &r }

func (s *DlpService) UpdateAllowHost(ctx context.Context, id int64, req dto.UpdateAllowHostRequest, userID string) (*dto.AllowHostRow, error) {
	var hostPtr *string
	if req.Host != nil {
		n := NormalizeAllowHost(*req.Host)
		if n == "" {
			return nil, fmt.Errorf("host is required")
		}
		hostPtr = &n
	}
	var notePtr *string
	if req.Note != nil {
		n := strings.TrimSpace(*req.Note)
		notePtr = &n
	}
	var uid *string
	if strings.TrimSpace(userID) != "" {
		uid = &userID
	}
	row, err := s.repo.UpdateAllowHost(ctx, id, hostPtr, notePtr, req.Enabled, uid)
	if err != nil {
		return nil, err
	}
	if hostPtr != nil {
		enabled := row.Enabled
		if req.Enabled != nil {
			enabled = *req.Enabled
		}
		s.insertRelatedAllowHosts(ctx, *hostPtr, enabled, uid, strings.TrimSpace(row.Note))
	}
	s.publishAfterDraftMutation(ctx, userID)
	return ptrAllowHost(mapAllowHost(*row)), nil
}

func (s *DlpService) DeleteAllowHost(ctx context.Context, id int64) error {
	if err := s.repo.DeleteAllowHost(ctx, id); err != nil {
		return err
	}
	s.publishAfterDraftMutation(ctx, "")
	return nil
}

func (s *DlpService) ListAllowApps(ctx context.Context, q dto.AllowListQuery) (*dto.AllowAppListResponse, error) {
	page, perPage, _ := pagePer(q.Page, q.PerPage)
	total, err := s.repo.CountAllowApps(ctx, q.Q, q.CreatedBy, q.Enabled)
	if err != nil {
		return nil, err
	}
	rows, err := s.repo.ListAllowApps(ctx, q.Q, q.CreatedBy, q.Enabled, page, perPage)
	if err != nil {
		return nil, err
	}
	out := make([]dto.AllowAppRow, 0, len(rows))
	for _, r := range rows {
		out = append(out, mapAllowApp(r))
	}
	return &dto.AllowAppListResponse{
		Apps: out, Total: total, Page: page, PerPage: perPage, TotalPages: totalPages(total, perPage),
	}, nil
}

func (s *DlpService) CreateAllowApp(ctx context.Context, req dto.CreateAllowAppRequest, userID string) (*dto.AllowAppRow, error) {
	count, err := s.repo.CountAllowApps(ctx, "", "", "")
	if err != nil {
		return nil, err
	}
	if count >= repository.MaxLockdownAllowApps {
		return nil, fmt.Errorf("allow apps cap exceeded: %d >= %d", count, repository.MaxLockdownAllowApps)
	}
	var uid *string
	if strings.TrimSpace(userID) != "" {
		uid = &userID
	}
	enabled := true
	if req.Enabled != nil {
		enabled = *req.Enabled
	}
	note := strings.TrimSpace(req.Note)

	if catID := strings.TrimSpace(req.InstalledApplicationID); catID != "" {
		resolved, err := s.repo.ResolveCatalogApp(ctx, catID)
		if err != nil {
			if err == pgx.ErrNoRows {
				return nil, fmt.Errorf("catalog application not found")
			}
			return nil, err
		}
		publisher, product, sha, path := "", resolved.AppName, "", ""
		if len(resolved.Publishers) > 0 {
			publisher = resolved.Publishers[0]
		}
		if len(resolved.Paths) > 0 {
			path = resolved.Paths[0]
		}
		// Admin path override (e.g. Windows Settings when catalog only has Linux cinnamon entries).
		if override := strings.TrimSpace(req.Path); override != "" {
			path = override
		}
		if path == "" {
			path = wellKnownWindowsAllowPath(resolved.BinaryName, resolved.AppName)
		}
		path = repository.WidenBrowserAllowPath(path)
		if product == "" || product == resolved.AppName {
			if pkg := wellKnownWindowsAppxProduct(resolved.BinaryName, resolved.AppName, path); pkg != "" {
				product = pkg
			}
		}
		if publisher == "" && path == "" {
			return nil, fmt.Errorf(
				"catalog app has no publisher or install path from inventory yet — "+
					"pick a Windows EXE with a synced path, or enter an install path "+
					"(Windows Settings: C:\\Windows\\ImmersiveControlPanel\\SystemSettings.exe). "+
					"Linux entries like cinnamon-settings / gnome-control-center will not unlock Windows Settings")
		}
		row, err := s.repo.InsertAllowApp(ctx, resolved.ID, resolved.AppName, publisher, product, sha, path, note, enabled, uid)
		if err != nil {
			if isUniqueViolation(err) {
				// Idempotent: already allowed — return existing so auto-publish still runs.
				existing, getErr := s.repo.GetAllowAppByCatalogID(ctx, resolved.ID)
				if getErr != nil {
					return nil, fmt.Errorf("application already on the allow list")
				}
				s.publishAfterDraftMutation(ctx, userID)
				return ptrAllowApp(mapAllowApp(*existing)), nil
			}
			return nil, err
		}
		s.publishAfterDraftMutation(ctx, userID)
		return ptrAllowApp(mapAllowApp(*row)), nil
	}

	rowIn, ok := normalizeAllowApp(dto.LockdownAllowApp{
		Publisher: req.Publisher, Product: req.Product, Sha256: req.Sha256, Path: req.Path,
	})
	if !ok {
		return nil, fmt.Errorf("each allow app needs installedApplicationId, path, publisher, and/or sha256 (64 hex)")
	}
	rowIn.Path = repository.WidenBrowserAllowPath(rowIn.Path)
	appName := rowIn.Product
	if appName == "" {
		appName = rowIn.Path
	}
	if pkg := wellKnownWindowsAppxProduct("", appName, rowIn.Path); pkg != "" && rowIn.Product == "" {
		rowIn.Product = pkg
	}
	row, err := s.repo.InsertAllowApp(ctx, "", appName, rowIn.Publisher, rowIn.Product, rowIn.Sha256, rowIn.Path, note, enabled, uid)
	if err != nil {
		return nil, err
	}
	s.publishAfterDraftMutation(ctx, userID)
	return ptrAllowApp(mapAllowApp(*row)), nil
}

// wellKnownWindowsAllowPath maps common Windows identities when inventory is missing.
// Edge uses Application\* so AppLocker covers the stub + versioned helpers after updates.
func wellKnownWindowsAllowPath(binaryName, appName string) string {
	key := strings.ToLower(strings.TrimSpace(binaryName) + " " + strings.TrimSpace(appName))
	switch {
	case strings.Contains(key, "systemsettings"),
		strings.Contains(key, "immersivecontrolpanel"),
		strings.TrimSpace(strings.ToLower(appName)) == "settings" && strings.Contains(key, "systemsettings"):
		return `C:\Windows\ImmersiveControlPanel\SystemSettings.exe`
	}
	bin := strings.ToLower(strings.TrimSpace(binaryName))
	if bin == "systemsettings.exe" || bin == "systemsettings" {
		return `C:\Windows\ImmersiveControlPanel\SystemSettings.exe`
	}
	if bin == "msedge" || bin == "msedge.exe" ||
		strings.Contains(key, "microsoft edge") ||
		(strings.Contains(key, "msedge") && !strings.Contains(key, "webview")) {
		return `C:\Program Files (x86)\Microsoft\Edge\Application\*`
	}
	return ""
}

func wellKnownWindowsAppxProduct(binaryName, appName, path string) string {
	key := strings.ToLower(binaryName + " " + appName + " " + path)
	if strings.Contains(key, "systemsettings") ||
		strings.Contains(key, "immersivecontrolpanel") ||
		strings.Contains(key, `\systemsettings.exe`) {
		return "windows.immersivecontrolpanel_cw5n1h2txyewy"
	}
	return ""
}

func ptrAllowApp(r dto.AllowAppRow) *dto.AllowAppRow { return &r }

func (s *DlpService) UpdateAllowApp(ctx context.Context, id int64, req dto.UpdateAllowAppRequest, userID string) (*dto.AllowAppRow, error) {
	cur, err := s.repo.GetAllowApp(ctx, id)
	if err != nil {
		return nil, err
	}
	// Catalog-backed rows: only note/enabled are editable (identity re-expands at Publish).
	if strings.TrimSpace(cur.InstalledApplicationID) != "" {
		var notePtr *string
		if req.Note != nil {
			n := strings.TrimSpace(*req.Note)
			notePtr = &n
		}
		var uid *string
		if strings.TrimSpace(userID) != "" {
			uid = &userID
		}
		row, err := s.repo.UpdateAllowApp(ctx, id, nil, nil, nil, nil, notePtr, req.Enabled, uid)
		if err != nil {
			return nil, err
		}
		s.publishAfterDraftMutation(ctx, userID)
		return ptrAllowApp(mapAllowApp(*row)), nil
	}
	merged := dto.LockdownAllowApp{
		Publisher: cur.Publisher, Product: cur.Product, Sha256: cur.Sha256, Path: cur.InstallPath,
	}
	if req.Publisher != nil {
		merged.Publisher = *req.Publisher
	}
	if req.Product != nil {
		merged.Product = *req.Product
	}
	if req.Sha256 != nil {
		merged.Sha256 = *req.Sha256
	}
	if req.Path != nil {
		merged.Path = *req.Path
	}
	rowIn, ok := normalizeAllowApp(merged)
	if !ok {
		return nil, fmt.Errorf("each allow app needs path, publisher, and/or sha256 (64 hex)")
	}
	pub, prod, sha, path := rowIn.Publisher, rowIn.Product, rowIn.Sha256, rowIn.Path
	var notePtr *string
	if req.Note != nil {
		n := strings.TrimSpace(*req.Note)
		notePtr = &n
	}
	var uid *string
	if strings.TrimSpace(userID) != "" {
		uid = &userID
	}
	row, err := s.repo.UpdateAllowApp(ctx, id, &pub, &prod, &sha, &path, notePtr, req.Enabled, uid)
	if err != nil {
		return nil, err
	}
	s.publishAfterDraftMutation(ctx, userID)
	return ptrAllowApp(mapAllowApp(*row)), nil
}

func (s *DlpService) DeleteAllowApp(ctx context.Context, id int64) error {
	if err := s.repo.DeleteAllowApp(ctx, id); err != nil {
		return err
	}
	s.publishAfterDraftMutation(ctx, "")
	return nil
}

func pagePer(page, perPage int) (int, int, int) {
	if page < 1 {
		page = 1
	}
	if perPage < 1 {
		perPage = 30
	}
	if perPage > 100 {
		perPage = 100
	}
	return page, perPage, (page - 1) * perPage
}

// UpdateLockdownDraft saves draft lockdown settings (Publish is required to enforce).
func (s *DlpService) UpdateLockdownDraft(ctx context.Context, req dto.UpdateLockdownDraftRequest) (*dto.LockdownDraftResponse, error) {
	lockdown, hosts, apps, err := s.repo.GetLockdownDraft(ctx)
	if err != nil {
		return nil, err
	}
	if req.Lockdown != nil {
		lockdown = *req.Lockdown
	}
	if req.AllowHosts != nil {
		normalized := make([]string, 0, len(*req.AllowHosts))
		for _, h := range *req.AllowHosts {
			if n := NormalizeAllowHost(h); n != "" {
				normalized = append(normalized, n)
			}
		}
		hosts = normalized
	}
	if req.AllowApps != nil {
		normalized := make([]repository.LockdownAllowAppRow, 0, len(*req.AllowApps))
		for _, a := range *req.AllowApps {
			row, ok := normalizeAllowApp(a)
			if !ok {
				return nil, fmt.Errorf("each allow app needs path, publisher, and/or sha256 (64 hex)")
			}
			normalized = append(normalized, row)
		}
		apps = normalized
	}
	if len(hosts) > repository.MaxLockdownAllowHosts {
		return nil, fmt.Errorf("allow hosts cap exceeded: %d > %d", len(hosts), repository.MaxLockdownAllowHosts)
	}
	if len(apps) > repository.MaxLockdownAllowApps {
		return nil, fmt.Errorf("allow apps cap exceeded: %d > %d", len(apps), repository.MaxLockdownAllowApps)
	}
	if err := s.repo.ReplaceLockdownDraft(ctx, lockdown, hosts, apps); err != nil {
		return nil, err
	}
	s.publishAfterDraftMutation(ctx, "")
	return s.GetLockdownDraft(ctx)
}

func normalizeAllowApp(a dto.LockdownAllowApp) (repository.LockdownAllowAppRow, bool) {
	pub := strings.TrimSpace(a.Publisher)
	prod := strings.TrimSpace(a.Product)
	path := strings.TrimSpace(a.Path)
	sha := strings.ToLower(strings.TrimSpace(a.Sha256))
	sha = strings.TrimPrefix(sha, "sha256:")
	if pub == "" && path == "" && len(sha) != 64 {
		return repository.LockdownAllowAppRow{}, false
	}
	if sha != "" && len(sha) != 64 {
		return repository.LockdownAllowAppRow{}, false
	}
	for _, c := range sha {
		if (c < '0' || c > '9') && (c < 'a' || c > 'f') {
			return repository.LockdownAllowAppRow{}, false
		}
	}
	return repository.LockdownAllowAppRow{Publisher: pub, Product: prod, Sha256: sha, Path: path}, true
}

func isUniqueViolation(err error) bool {
	var pgErr *pgconn.PgError
	return errors.As(err, &pgErr) && pgErr.Code == "23505"
}

const maxLockdownPauseMinutes = 240

// PauseLockdown sets a machine-scoped maintenance unlock (max 4 hours).
func (s *DlpService) PauseLockdown(ctx context.Context, employeeCode, machineID string, minutes int) (*dto.PauseLockdownResponse, error) {
	if s.deviceRepo == nil {
		return nil, fmt.Errorf("device repo not configured")
	}
	if employeeCode == "" || machineID == "" {
		return nil, fmt.Errorf("employee and machine are required")
	}
	if minutes <= 0 {
		minutes = 60
	}
	if minutes > maxLockdownPauseMinutes {
		minutes = maxLockdownPauseMinutes
	}
	until := time.Now().UTC().Add(time.Duration(minutes) * time.Minute)
	if err := s.deviceRepo.SetLockdownPausedUntil(ctx, employeeCode, machineID, until); err != nil {
		return nil, err
	}
	return &dto.PauseLockdownResponse{MachineID: machineID, LockdownPausedUntil: until}, nil
}

// ── Device policy ───────────────────────────────────────────────────────────

func (s *DlpService) AckPolicy(ctx context.Context, machineID, employeeID string, req dto.DlpPolicyAckRequest) (*dto.DlpPolicyAckResponse, error) {
	if strings.TrimSpace(machineID) == "" {
		return nil, fmt.Errorf("machine id required")
	}
	if req.PolicyVersion <= 0 {
		return nil, fmt.Errorf("policyVersion must be positive")
	}
	stage := strings.ToLower(strings.TrimSpace(req.Stage))
	if stage != "downloaded" && stage != "installed" && stage != "verified" && stage != "failed" {
		return nil, fmt.Errorf("stage must be downloaded, installed, verified, or failed")
	}
	if err := s.repo.UpsertPolicyDeviceAck(ctx, machineID, employeeID, req.PolicyVersion, strings.TrimSpace(req.Hash), stage, strings.TrimSpace(req.Detail)); err != nil {
		return nil, err
	}
	return &dto.DlpPolicyAckResponse{Accepted: true, Stage: stage}, nil
}

func (s *DlpService) PullPolicy(ctx context.Context, sinceVersion int64, employeeID, machineID string) (*dto.DlpPolicyPullResponse, error) {
	latest, err := s.repo.LatestPolicyVersion(ctx)
	if err != nil {
		return nil, err
	}
	var pauseUntil *time.Time
	if s.deviceRepo != nil && employeeID != "" && machineID != "" {
		pauseUntil, err = s.deviceRepo.GetLockdownPausedUntil(ctx, employeeID, machineID)
		if err != nil {
			return nil, err
		}
	}
	if latest == nil {
		// Complete fail-closed bootstrap shape — clients ValidateForPersistence reject
		// incomplete bundles and keep last-known-good.
		empty, _ := json.Marshal(map[string]any{
			"policyVersion": 0,
			"lockdown":      true,
			"platformAllow": map[string]any{"hosts": []string{}},
			"allow":         map[string]any{"hosts": []string{}, "apps": []any{}},
			"rules":         []any{},
			"shadowDeny":    map[string]any{"domains": []string{}, "publishers": []string{}, "appNames": []string{}},
			"deviceControl": []any{},
		})
		return &dto.DlpPolicyPullResponse{
			PolicyVersion:       0,
			Hash:                "",
			Bundle:              empty,
			Unchanged:           sinceVersion == 0,
			LockdownPausedUntil: pauseUntil,
		}, nil
	}
	pub := latest.PublishedAt
	bundle, err := s.repo.AssembleBundleJSON(ctx, latest.Version)
	if err != nil {
		return nil, err
	}
	// Overlay device-control rules scoped to THIS employee/machine/department on top
	// of the global snapshot already in the bundle (per-device enforcement).
	scoped, err := s.repo.ResolveScopedDeviceControl(ctx, employeeID, machineID)
	if err != nil {
		return nil, err
	}
	hash := latest.BundleHash
	if len(scoped) > 0 {
		if merged, mErr := mergeDeviceControl(bundle, scoped); mErr == nil {
			bundle = merged
			// The published hash covers the global snapshot only. Clients verify the
			// exact bytes they receive, so a per-device overlay needs its own digest —
			// otherwise every scoped device rejects every policy ("SHA-256 mismatch").
			sum := sha256.Sum256(bundle)
			hash = "sha256:" + hex.EncodeToString(sum[:])
		}
	}
	if s.ruleSetOverlay != nil && employeeID != "" {
		if over, applied, oErr := s.ruleSetOverlay(ctx, employeeID, machineID, bundle); oErr != nil {
			log.Printf("[dlp] rule-set overlay for %s failed (org policy used): %v", employeeID, oErr)
		} else if applied {
			bundle = over
			sum := sha256.Sum256(bundle)
			hash = "sha256:" + hex.EncodeToString(sum[:])
		}
	}
	if sinceVersion > 0 && sinceVersion >= latest.Version {
		return &dto.DlpPolicyPullResponse{
			PolicyVersion:       latest.Version,
			Hash:                hash,
			PublishedAt:         &pub,
			Bundle:              bundle,
			Unchanged:           true,
			LockdownPausedUntil: pauseUntil,
		}, nil
	}
	return &dto.DlpPolicyPullResponse{
		PolicyVersion:       latest.Version,
		Hash:                hash,
		PublishedAt:         &pub,
		Bundle:              bundle,
		LockdownPausedUntil: pauseUntil,
	}, nil
}

// mergeDeviceControl appends scoped device-control entries to the bundle's
// "deviceControl" array and re-marshals. Returns the original bundle on any error.
func mergeDeviceControl(bundle json.RawMessage, scoped []map[string]any) (json.RawMessage, error) {
	var m map[string]json.RawMessage
	if err := json.Unmarshal(bundle, &m); err != nil {
		return bundle, err
	}
	existing := make([]map[string]any, 0)
	if raw, ok := m["deviceControl"]; ok && len(raw) > 0 {
		_ = json.Unmarshal(raw, &existing)
	}
	existing = append(existing, scoped...)
	encoded, err := json.Marshal(existing)
	if err != nil {
		return bundle, err
	}
	m["deviceControl"] = encoded
	out, err := json.Marshal(m)
	if err != nil {
		return bundle, err
	}
	return out, nil
}

func (s *DlpService) Health(ctx context.Context, _ dto.DlpHealthRequest) (*dto.DlpHealthResponse, error) {
	latest, err := s.repo.LatestPolicyVersion(ctx)
	if err != nil {
		return nil, err
	}
	ver := int64(0)
	if latest != nil {
		ver = latest.Version
	}
	return &dto.DlpHealthResponse{OK: true, LatestVersion: ver}, nil
}

// ── Alerts ──────────────────────────────────────────────────────────────────

func (s *DlpService) SyncAlerts(ctx context.Context, employeeID, machineID string, req dto.SyncDlpAlertsRequest) (*dto.SyncDlpAlertsResponse, error) {
	items := make([]struct {
		ID            string
		RuleID        *string
		PolicyVersion int64
		Type          string
		Severity      string
		ActionTaken   string
		OccurredAt    time.Time
		Evidence      map[string]string
	}, 0, len(req.Alerts))
	for _, a := range req.Alerts {
		ev := map[string]string(a.Evidence)
		if ev == nil {
			ev = map[string]string{}
		}
		// Empty ruleId must not be cast to uuid — treat as unset.
		ruleID := a.RuleID
		if ruleID != nil && strings.TrimSpace(*ruleID) == "" {
			ruleID = nil
		}
		items = append(items, struct {
			ID            string
			RuleID        *string
			PolicyVersion int64
			Type          string
			Severity      string
			ActionTaken   string
			OccurredAt    time.Time
			Evidence      map[string]string
		}{
			ID: a.ID, RuleID: ruleID, PolicyVersion: a.PolicyVersion,
			Type: a.Type, Severity: a.Severity, ActionTaken: a.ActionTaken,
			OccurredAt: a.OccurredAt.Time, Evidence: ev,
		})
	}
	accepted, rejected, err := s.repo.UpsertAlerts(ctx, employeeID, machineID, items)
	if err != nil {
		return nil, err
	}
	return &dto.SyncDlpAlertsResponse{AcceptedIDs: accepted, RejectedIDs: rejected}, nil
}

func (s *DlpService) ListAlerts(ctx context.Context, f repository.DlpAlertListFilter) (*dto.DlpAlertListResponse, error) {
	alerts, total, err := s.repo.ListAlerts(ctx, f)
	if err != nil {
		return nil, err
	}
	// Counts follow the same filters (minus the status filter) so the status
	// chips on the web page stay meaningful while a status is selected.
	open, inv, res, fp, err := s.repo.AlertStatusCounts(ctx, f)
	if err != nil {
		return nil, err
	}
	types, err := s.repo.AlertTypeCounts(ctx, f)
	if err != nil {
		return nil, err
	}
	out := make([]any, len(alerts))
	for i := range alerts {
		out[i] = alerts[i]
	}
	return &dto.DlpAlertListResponse{
		Alerts: out, Total: total, Page: f.Page, PerPage: f.PerPage,
		Open: open, Investigating: inv, Resolved: res,
		FalsePositive: fp, Types: types,
	}, nil
}

// alertsByPcMaxRows caps the (system, employee) pairs one request reads.
const alertsByPcMaxRows = 2000

// AlertsByPC: alerts per system and, inside each system, per employee (same filters as the list).
func (s *DlpService) AlertsByPC(ctx context.Context, f repository.DlpAlertListFilter) (*dto.AlertsByPcResponse, error) {
	rows, err := s.repo.AlertsByPC(ctx, f, alertsByPcMaxRows)
	if err != nil {
		return nil, err
	}
	resp := GroupAlertsByPC(rows)
	resp.Truncated = len(rows) >= alertsByPcMaxRows
	return resp, nil
}

// GroupAlertsByPC folds (system, employee) counts into systems. Systems: most alerts first, then
// the newest alert, then the name. Employees inside a system: the same order.
func GroupAlertsByPC(rows []repository.AlertPcUserCount) *dto.AlertsByPcResponse {
	byPC := map[string]*dto.AlertPcGroup{}
	order := []string{}
	total := 0
	for _, r := range rows {
		key := strings.ToLower(r.PC)
		g := byPC[key]
		if g == nil {
			g = &dto.AlertPcGroup{PC: r.PC, Users: []dto.AlertUserGroup{}}
			byPC[key] = g
			order = append(order, key)
		}
		g.Total += r.Total
		g.Open += r.Open
		g.Critical += r.Critical
		g.High += r.High
		g.Medium += r.Medium
		g.Low += r.Low
		if r.LastAt.After(g.LastAt) {
			g.LastAt = r.LastAt
		}
		g.Users = append(g.Users, dto.AlertUserGroup{
			EmployeeID: r.EmployeeID, EmployeeName: r.EmployeeName, Total: r.Total, Open: r.Open,
			Critical: r.Critical, High: r.High, Medium: r.Medium, Low: r.Low, LastAt: r.LastAt,
		})
		total += r.Total
	}
	systems := make([]dto.AlertPcGroup, 0, len(order))
	for _, k := range order {
		g := byPC[k]
		sort.SliceStable(g.Users, func(i, j int) bool {
			a, b := g.Users[i], g.Users[j]
			if a.Total != b.Total {
				return a.Total > b.Total
			}
			if !a.LastAt.Equal(b.LastAt) {
				return a.LastAt.After(b.LastAt)
			}
			return a.EmployeeID < b.EmployeeID
		})
		systems = append(systems, *g)
	}
	sort.SliceStable(systems, func(i, j int) bool {
		a, b := systems[i], systems[j]
		if a.Total != b.Total {
			return a.Total > b.Total
		}
		if !a.LastAt.Equal(b.LastAt) {
			return a.LastAt.After(b.LastAt)
		}
		return strings.ToLower(a.PC) < strings.ToLower(b.PC)
	})
	return &dto.AlertsByPcResponse{Systems: systems, Total: total}
}

func (s *DlpService) UpdateAlert(ctx context.Context, id string, req dto.UpdateDlpAlertRequest, changedByUserID string) (*models.DlpAlert, error) {
	if req.Status != nil && !allowedAlertStatuses[*req.Status] {
		return nil, fmt.Errorf("invalid status")
	}
	patch := repository.UpdateAlertPatch{
		Status:        req.Status,
		AssignedTo:    req.AssignedTo,
		Notes:         req.Notes,
		ChangedBy:     changedByUserID,
		ChangedByName: s.repo.UserDisplayName(ctx, changedByUserID),
	}
	if patch.ChangedByName == "" && changedByUserID != "" {
		patch.ChangedByName = "Unknown user"
	}
	a, err := s.repo.UpdateAlert(ctx, id, patch)
	if err != nil {
		return nil, err
	}
	if a == nil {
		return nil, fmt.Errorf("dlp alert not found")
	}
	return a, nil
}

func (s *DlpService) ListAlertHistory(ctx context.Context, alertID string) (*dto.DlpAlertHistoryResponse, error) {
	events, err := s.repo.ListAlertEvents(ctx, alertID)
	if err != nil {
		return nil, err
	}
	out := make([]dto.DlpAlertHistoryEvent, len(events))
	for i, e := range events {
		out[i] = dto.DlpAlertHistoryEvent{
			ID: e.ID, AlertID: e.AlertID, ChangedBy: e.ChangedBy,
			ChangedByName: e.ChangedByName, Field: e.Field,
			OldValue: e.OldValue, NewValue: e.NewValue, CreatedAt: e.CreatedAt,
		}
	}
	return &dto.DlpAlertHistoryResponse{Events: out}, nil
}

// ── Shadow IT ───────────────────────────────────────────────────────────────

func (s *DlpService) ListShadowIt(ctx context.Context, f repository.ShadowItListFilter) (*dto.ShadowItListResponse, error) {
	apps, total, err := s.repo.ListShadowItApps(ctx, f)
	if err != nil {
		return nil, err
	}
	ap, un, ur, err := s.repo.ShadowItStatusCounts(ctx)
	if err != nil {
		return nil, err
	}
	out := make([]any, len(apps))
	for i := range apps {
		out[i] = apps[i]
	}
	return &dto.ShadowItListResponse{
		Apps: out, Total: total, Page: f.Page, PerPage: f.PerPage,
		Approved: ap, Unauthorized: un, UnderReview: ur,
	}, nil
}

func (s *DlpService) UpdateShadowIt(ctx context.Context, id int64, req dto.UpdateShadowItAppRequest) (*models.ShadowItApp, error) {
	auth := req.AuthStatus
	if req.Action != nil {
		switch strings.ToLower(*req.Action) {
		case "approve":
			v := "approved"
			auth = &v
		case "block":
			v := "unauthorized"
			auth = &v
		case "flag":
			v := "under_review"
			auth = &v
		}
	}
	if auth != nil {
		switch *auth {
		case "approved", "unauthorized", "under_review":
		default:
			return nil, fmt.Errorf("invalid authStatus")
		}
	}
	if req.Risk != nil {
		switch *req.Risk {
		case "high", "medium", "low":
		default:
			return nil, fmt.Errorf("invalid risk")
		}
	}
	a, err := s.repo.UpdateShadowItApp(ctx, id, auth, req.Risk)
	if err != nil {
		return nil, err
	}
	if a == nil {
		return nil, fmt.Errorf("shadow it app not found")
	}
	return a, nil
}

// ── Removal codes ───────────────────────────────────────────────────────────

func (s *DlpService) IssueRemovalCode(ctx context.Context, req dto.IssueRemovalCodeRequest, issuedBy *string) (*dto.IssueRemovalCodeResponse, error) {
	machineID := strings.TrimSpace(req.MachineID)
	employeeID := strings.TrimSpace(req.EmployeeID)
	if machineID == "" || employeeID == "" {
		return nil, fmt.Errorf("machineId and employeeId are required")
	}
	purpose := strings.TrimSpace(req.Purpose)
	if purpose == "" {
		purpose = "both"
	}
	if purpose != "stop" && purpose != "uninstall" && purpose != "both" {
		return nil, fmt.Errorf("invalid purpose")
	}
	ttl := req.TTLMinutes
	if ttl <= 0 {
		ttl = s.removalCodeTTLMin
	}
	raw, err := randomRemovalCode()
	if err != nil {
		return nil, err
	}
	hash := repository.HashRemovalToken(raw)
	expires := time.Now().UTC().Add(time.Duration(ttl) * time.Minute)
	if _, err := s.repo.InsertRemovalChallenge(ctx, machineID, employeeID, hash, purpose, expires, issuedBy); err != nil {
		return nil, err
	}
	return &dto.IssueRemovalCodeResponse{
		Code: raw, ExpiresAt: expires, Purpose: purpose, MachineID: machineID,
	}, nil
}

func (s *DlpService) VerifyRemovalCode(ctx context.Context, machineID string, req dto.VerifyRemovalCodeRequest) (*dto.VerifyRemovalCodeResponse, error) {
	code := strings.TrimSpace(req.Code)
	if code == "" || machineID == "" {
		return &dto.VerifyRemovalCodeResponse{Valid: false}, nil
	}
	hash := repository.HashRemovalToken(code)
	ok, purpose, err := s.repo.ConsumeRemovalChallenge(ctx, machineID, hash, strings.TrimSpace(req.Purpose))
	if err != nil {
		return nil, err
	}
	return &dto.VerifyRemovalCodeResponse{Valid: ok, Purpose: purpose, MachineID: machineID}, nil
}

func randomRemovalCode() (string, error) {
	b := make([]byte, 18)
	if _, err := rand.Read(b); err != nil {
		return "", err
	}
	// URL-safe, no padding — easy to type/paste.
	return base64.RawURLEncoding.EncodeToString(b), nil
}
