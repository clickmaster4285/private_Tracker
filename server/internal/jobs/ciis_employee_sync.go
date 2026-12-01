package jobs

import (
	"context"
	"crypto/subtle"
	"encoding/json"
	"fmt"
	"io"
	"log"
	"net/http"
	"strings"
	"sync"
	"time"

	"github.com/alpha-ai-tracker/server/internal/config"
	"github.com/alpha-ai-tracker/server/internal/repository"
	"github.com/jackc/pgx/v5/pgxpool"
	"github.com/labstack/echo/v4"
)

// CIISEmployeeSync pulls the employee list from CIIS (its own system and database) over
// HTTP and applies it to Alpha's employees table. CIIS is the master record; Alpha keeps a
// copy. The databases are never connected to each other.
//
// Runs once at start, then every cfg.Interval. A Postgres advisory lock makes sure only one
// Go process runs it at a time. A failed pull changes nothing and is retried next tick.
type CIISEmployeeSync struct {
	cfg     config.CIISSyncConfig
	repo    *repository.CIISSyncRepo
	client  *http.Client
	trigger chan struct{}
	faces   FaceImporter // nil = employees only

	// Open web pages listening on /integration/ciis/events. Each gets a poke the moment a
	// sync changes employees, so the browser reloads the list at once (no polling).
	subsMu sync.Mutex
	subs   map[chan struct{}]struct{}
}

func NewCIISEmployeeSync(pool *pgxpool.Pool, cfg config.CIISSyncConfig, faces FaceImporter) *CIISEmployeeSync {
	if cfg.Interval < time.Minute {
		cfg.Interval = time.Minute
	}
	return &CIISEmployeeSync{
		cfg:     cfg,
		repo:    repository.NewCIISSyncRepo(pool),
		client:  &http.Client{Timeout: 30 * time.Second},
		trigger: make(chan struct{}, 1),
		faces:   faces,
		subs:    make(map[chan struct{}]struct{}),
	}
}

type ciisEmployeeExport struct {
	Source    string                    `json:"source"`
	Count     int                       `json:"count"`
	Employees []repository.CIISEmployee `json:"employees"`
}

// Run performs one pull-and-apply pass.
func (s *CIISEmployeeSync) Run(ctx context.Context) error {
	release, ok, err := s.repo.TryLock(ctx)
	if err != nil {
		return err
	}
	if !ok {
		log.Println("[ciis-sync] another process is syncing; skipping this tick")
		return nil
	}
	defer release()

	runID, err := s.repo.StartRun(ctx)
	if err != nil {
		return fmt.Errorf("start run: %w", err)
	}

	people, fetchErr := s.fetch(ctx)
	var res *repository.CIISSyncResult
	if fetchErr == nil {
		res, err = s.repo.ApplyEmployees(ctx, people, repository.CIISSyncOptions{
			DefaultDepartment: s.cfg.DefaultDepartment,
			EmployeeIDPrefix:  s.cfg.EmployeeIDPrefix,
			EmployeeIDDigits:  s.cfg.EmployeeIDDigits,
			UseCIISCode:       s.cfg.UseCIISCode,
		})
	} else {
		err = fetchErr
	}
	var fc faceCounts
	if err == nil && s.faces != nil {
		fc, err = s.syncFaces(ctx)
	}
	if ferr := s.repo.FinishRun(ctx, runID, res, err); ferr != nil {
		log.Printf("[ciis-sync] could not record run %d: %v", runID, ferr)
	}
	_ = s.repo.RecordFaceCounts(ctx, runID, fc.imported, fc.revoked, fc.failed)
	if fc.imported+fc.revoked > 0 {
		log.Printf("[ciis-sync] faces: imported=%d revoked=%d failed=%d", fc.imported, fc.revoked, fc.failed)
		s.broadcast()
	}
	if err != nil {
		return err
	}
	log.Printf("[ciis-sync] employees: received=%d created=%d updated=%d unchanged=%d deactivated=%d skipped=%d",
		res.Received, res.Created, res.Updated, res.Unchanged, res.Deactivated, len(res.Skipped))
	for _, sk := range res.Skipped {
		log.Printf("[ciis-sync]   skipped CIIS #%s %q: %s", sk.SourceID, sk.Name, sk.Reason)
	}
	if res.Created+res.Updated+res.Deactivated+len(res.Skipped) > 0 {
		s.broadcast()
	}
	return nil
}

func (s *CIISEmployeeSync) subscribe() (chan struct{}, func()) {
	ch := make(chan struct{}, 1)
	s.subsMu.Lock()
	s.subs[ch] = struct{}{}
	s.subsMu.Unlock()
	return ch, func() {
		s.subsMu.Lock()
		delete(s.subs, ch)
		s.subsMu.Unlock()
	}
}

// broadcast pokes every open web page (non-blocking; a page with a poke already queued
// just keeps that one).
func (s *CIISEmployeeSync) broadcast() {
	s.subsMu.Lock()
	defer s.subsMu.Unlock()
	for ch := range s.subs {
		select {
		case ch <- struct{}{}:
		default:
		}
	}
}

// EventsHandler serves GET /api/v1/integration/ciis/events (JWT-protected in main.go) as a
// Server-Sent Events stream. It writes "event: employees-changed" the moment a sync adds,
// updates or removes an employee, plus a comment line every 20 s to keep proxies from
// closing an idle connection. The browser's EventSource reconnects by itself.
func (s *CIISEmployeeSync) EventsHandler(c echo.Context) error {
	w := c.Response()
	flusher, ok := w.Writer.(http.Flusher)
	if !ok {
		return echo.NewHTTPError(http.StatusInternalServerError, "streaming not supported")
	}
	h := w.Header()
	h.Set("Content-Type", "text/event-stream")
	h.Set("Cache-Control", "no-cache, no-transform")
	h.Set("Connection", "keep-alive")
	h.Set("X-Accel-Buffering", "no")
	w.WriteHeader(http.StatusOK)
	if _, err := fmt.Fprint(w, "retry: 2000\n: connected\n\n"); err != nil {
		return nil
	}
	flusher.Flush()

	ch, unsubscribe := s.subscribe()
	defer unsubscribe()
	keepAlive := time.NewTicker(20 * time.Second)
	defer keepAlive.Stop()
	ctx := c.Request().Context()
	for {
		select {
		case <-ctx.Done():
			return nil
		case <-keepAlive.C:
			if _, err := fmt.Fprint(w, ": keep-alive\n\n"); err != nil {
				return nil
			}
		case <-ch:
			if _, err := fmt.Fprintf(w, "event: employees-changed\ndata: {\"at\":%q}\n\n", time.Now().UTC().Format(time.RFC3339Nano)); err != nil {
				return nil
			}
		}
		flusher.Flush()
	}
}

func (s *CIISEmployeeSync) fetch(ctx context.Context) ([]repository.CIISEmployee, error) {
	url := s.cfg.BaseURL + "/api/integration/alpha/employees/"
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, url, nil)
	if err != nil {
		return nil, fmt.Errorf("build request: %w", err)
	}
	req.Header.Set("Authorization", "Bearer "+s.cfg.APIKey)
	req.Header.Set("Accept", "application/json")

	resp, err := s.client.Do(req)
	if err != nil {
		return nil, fmt.Errorf("CIIS unreachable at %s: %w", s.cfg.BaseURL, err)
	}
	defer resp.Body.Close()
	body, err := io.ReadAll(io.LimitReader(resp.Body, 32<<20))
	if err != nil {
		return nil, fmt.Errorf("read CIIS response: %w", err)
	}
	switch {
	case resp.StatusCode == http.StatusUnauthorized || resp.StatusCode == http.StatusForbidden:
		return nil, fmt.Errorf("CIIS rejected the key (HTTP %d): check CIIS_API_KEY matches CIIS ALPHA_INTEGRATION_API_KEY", resp.StatusCode)
	case resp.StatusCode == http.StatusNotFound:
		return nil, fmt.Errorf("CIIS export not found (HTTP 404): ALPHA_INTEGRATION_API_KEY is empty on CIIS or the URL is wrong")
	case resp.StatusCode != http.StatusOK:
		return nil, fmt.Errorf("CIIS returned HTTP %d", resp.StatusCode)
	}

	var out ciisEmployeeExport
	if err := json.Unmarshal(body, &out); err != nil {
		return nil, fmt.Errorf("decode CIIS response: %w", err)
	}
	if out.Source != "ciis" || out.Count != len(out.Employees) {
		return nil, fmt.Errorf("unexpected CIIS response (source=%q count=%d rows=%d)", out.Source, out.Count, len(out.Employees))
	}
	return out.Employees, nil
}

// Trigger asks for a sync now (CIIS pinged us after an employee change). Non-blocking:
// pings that arrive while a sync is already queued collapse into that one sync.
func (s *CIISEmployeeSync) Trigger() {
	select {
	case s.trigger <- struct{}{}:
	default:
	}
}

// ciisRetryAfter is how soon a failed sync is retried (e.g. CIIS still starting up after a
// reboot), instead of waiting for the next full interval.
const ciisRetryAfter = 10 * time.Second

// Start runs one pass immediately, then one every interval and one per Trigger, until ctx
// is cancelled. A failed pass is retried after ciisRetryAfter until it succeeds. Open web
// pages are told whenever the sync goes from failing to working (or back), so the
// Employees page status line changes at once.
func (s *CIISEmployeeSync) Start(ctx context.Context) {
	go func() {
		ticker := time.NewTicker(s.cfg.Interval)
		defer ticker.Stop()
		retry := time.NewTimer(time.Hour)
		retry.Stop()
		defer retry.Stop()
		failing := false

		run := func() {
			err := s.Run(ctx)
			if err != nil {
				log.Printf("[ciis-sync] error: %v (retrying in %s)", err, ciisRetryAfter)
				retry.Reset(ciisRetryAfter)
			} else if failing {
				log.Println("[ciis-sync] CIIS reachable again; sync recovered")
			}
			if (err != nil) != failing {
				failing = err != nil
				s.broadcast()
			}
		}

		run()
		for {
			select {
			case <-ctx.Done():
				return
			case <-ticker.C:
			case <-retry.C:
			case <-s.trigger:
				log.Println("[ciis-sync] CIIS reported an employee change; syncing now")
			}
			run()
		}
	}()
}

// NotifyHandler serves POST /api/v1/integration/ciis/employees-changed. CIIS calls it after
// a staff save or delete. The body carries no employee data: it only starts a sync, and the
// sync pulls the list from CIIS. Auth: Bearer <CIIS_API_KEY> (the same shared key CIIS
// checks on its export). Answers 202 at once; the sync runs in the background.
func (s *CIISEmployeeSync) NotifyHandler(w http.ResponseWriter, r *http.Request) {
	auth := r.Header.Get("Authorization")
	const p = "Bearer "
	if len(auth) <= len(p) || !strings.EqualFold(auth[:len(p)], p) ||
		subtle.ConstantTimeCompare([]byte(strings.TrimSpace(auth[len(p):])), []byte(s.cfg.APIKey)) != 1 {
		http.Error(w, `{"code":"UNAUTHORIZED","message":"invalid integration key"}`, http.StatusUnauthorized)
		return
	}
	s.Trigger()
	w.Header().Set("Content-Type", "application/json")
	w.WriteHeader(http.StatusAccepted)
	_, _ = w.Write([]byte(`{"status":"sync queued"}`))
}

// StatusHandler serves GET /api/v1/integration/ciis/status for the web Employees page
// (JWT-protected in main.go). Works with the sync off too, so the page can say so.
func StatusHandler(pool *pgxpool.Pool, enabled bool) echo.HandlerFunc {
	repo := repository.NewCIISSyncRepo(pool)
	return func(c echo.Context) error {
		st, err := repo.Status(c.Request().Context())
		if err != nil {
			return echo.NewHTTPError(http.StatusInternalServerError, "could not read CIIS sync status")
		}
		st.Enabled = enabled
		return c.JSON(http.StatusOK, st)
	}
}
