package services

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"log"
	"net/http"
	"strings"
	"sync"
	"time"
)

// Face worker status + "validate & embed now" + automatic re-send of stuck jobs.
//
// The API pushes each enrolment job to face_worker (NotifyWorker). If the worker is stopped
// that push is lost and the job stays "pending" forever — the worker does not look for old
// jobs when it starts. Two fixes:
//   * an admin can press "Validate & embed" on the employee page (ReprocessEnrollment);
//   * a sweep every minute re-sends waiting jobs as soon as the worker answers again.

// faceJobLease must match the lease the worker gets (ClaimJobByID, 10 min).
const faceJobLease = 10 * time.Minute

// FaceWorkerStatus is what the web shows next to the enrolment images.
type FaceWorkerStatus struct {
	Configured   bool   `json:"configured"`
	Online       bool   `json:"online"`
	Embedder     bool   `json:"embedder"` // buffalo_l loaded (without it images are only checked, not embedded)
	ModelVersion string `json:"modelVersion,omitempty"`
	Error        string `json:"error,omitempty"`
}

// ErrFaceWorkerOffline means the job was queued but the worker did not answer.
var ErrFaceWorkerOffline = errors.New("face worker is not running")

// WorkerStatus asks face_worker GET /healthz (3 s timeout).
func (s *FaceService) WorkerStatus(ctx context.Context) FaceWorkerStatus {
	if s.workerURL == "" || s.workerAPIKey == "" {
		return FaceWorkerStatus{Error: "FACE_WORKER_URL / FACE_WORKER_API_KEY not set on the API"}
	}
	st := FaceWorkerStatus{Configured: true}
	ctx, cancel := context.WithTimeout(ctx, 3*time.Second)
	defer cancel()
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, s.workerURL+"/healthz", nil)
	if err != nil {
		st.Error = err.Error()
		return st
	}
	resp, err := http.DefaultClient.Do(req)
	if err != nil {
		st.Error = "not reachable at " + s.workerURL
		return st
	}
	defer resp.Body.Close()
	var body struct {
		OK           bool   `json:"ok"`
		Buffalo      bool   `json:"buffalo"`
		ModelVersion string `json:"modelVersion"`
	}
	if resp.StatusCode != http.StatusOK || json.NewDecoder(resp.Body).Decode(&body) != nil || !body.OK {
		st.Error = fmt.Sprintf("unexpected answer (HTTP %d)", resp.StatusCode)
		return st
	}
	st.Online = true
	st.Embedder = body.Buffalo
	st.ModelVersion = body.ModelVersion
	return st
}

// ReprocessEnrollment re-queues one job so the worker validates every image again and
// rebuilds the face prints (pending / stuck / failed / needs more samples / succeeded).
// The job is always left pending; ErrFaceWorkerOffline = queued, but nothing will process it
// until the worker runs (the sweep then sends it automatically).
func (s *FaceService) ReprocessEnrollment(ctx context.Context, routeEmployeeID, jobID, actorUserID string) (FaceWorkerStatus, error) {
	emp, err := s.ResolveEmployeeID(ctx, routeEmployeeID)
	if err != nil {
		return FaceWorkerStatus{}, err
	}
	if emp == nil {
		return FaceWorkerStatus{}, fmt.Errorf("employee not found")
	}
	job, err := s.repo.GetJob(ctx, strings.TrimSpace(jobID))
	if err != nil {
		return FaceWorkerStatus{}, err
	}
	if job == nil {
		return FaceWorkerStatus{}, fmt.Errorf("job not found")
	}
	if job.EmployeeID != emp.EmployeeID {
		return FaceWorkerStatus{}, fmt.Errorf("job belongs to another employee")
	}
	if job.Status == "processing" && job.LockedAt != nil && time.Since(*job.LockedAt) < faceJobLease {
		return FaceWorkerStatus{}, fmt.Errorf("the face worker is processing these images right now — wait a moment")
	}

	if err := s.repo.ReopenJobPending(ctx, job.ID); err != nil {
		return FaceWorkerStatus{}, err
	}
	_ = s.repo.InsertAudit(ctx, emp.EmployeeID, actorUserID, "enroll_reprocess", map[string]any{
		"jobId":      job.ID,
		"fromStatus": job.Status,
	})

	st := s.WorkerStatus(ctx)
	if !st.Online {
		return st, ErrFaceWorkerOffline
	}
	s.NotifyWorker(job.ID)
	return st, nil
}

var (
	faceNotifyMu   sync.Mutex
	faceNotifiedAt = map[string]time.Time{}
)

func (s *FaceService) markNotified(jobID string) {
	faceNotifyMu.Lock()
	faceNotifiedAt[jobID] = time.Now()
	faceNotifyMu.Unlock()
}

// StartStuckJobSweep re-sends waiting jobs to the worker every interval while it is online.
// A job is re-sent at most once per lease window, so a slow worker is not flooded.
func (s *FaceService) StartStuckJobSweep(ctx context.Context, interval time.Duration) {
	if s.workerURL == "" || s.workerAPIKey == "" {
		return
	}
	go func() {
		t := time.NewTicker(interval)
		defer t.Stop()
		wasOnline := true
		for {
			select {
			case <-ctx.Done():
				return
			case <-t.C:
			}
			ids, err := s.repo.ListStuckJobIDs(ctx, faceJobLease, 50)
			if err != nil {
				log.Printf("[face] stuck-job sweep: %v", err)
				continue
			}
			if len(ids) == 0 {
				continue
			}
			st := s.WorkerStatus(ctx)
			if !st.Online {
				if wasOnline {
					log.Printf("[face] %d enrolment job(s) waiting, but face_worker is not reachable (%s)", len(ids), st.Error)
				}
				wasOnline = false
				continue
			}
			wasOnline = true
			now := time.Now()
			faceNotifyMu.Lock()
			var send []string
			for _, id := range ids {
				if last, ok := faceNotifiedAt[id]; ok && now.Sub(last) < faceJobLease {
					continue
				}
				faceNotifiedAt[id] = now
				send = append(send, id)
			}
			for id, at := range faceNotifiedAt {
				if now.Sub(at) > 2*faceJobLease {
					delete(faceNotifiedAt, id)
				}
			}
			faceNotifyMu.Unlock()
			for _, id := range send {
				log.Printf("[face] re-sending waiting enrolment job %s to face_worker", id)
				s.NotifyWorker(id)
			}
		}
	}()
}
