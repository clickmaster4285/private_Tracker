package jobs

import (
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"io"
	"log"
	"net/http"
	"sort"
	"strconv"
	"strings"

	"github.com/alpha-ai-tracker/server/internal/services"
)

// CIIS face sync: after every employee sync, Alpha copies each CIIS employee's face
// enrollment (photos + InsightFace buffalo_l embeddings, the same model Alpha uses) into its
// own database, so the person can unlock their PC and be marked present by the attendance
// cameras without enrolling again in Alpha. CIIS is the master:
//   - new or changed CIIS enrollment → imported as the active Alpha profile (replaces any
//     earlier one, including one enrolled in Alpha);
//   - CIIS enrollment removed, or the person deleted in CIIS → the CIIS-imported profile is
//     revoked (a profile enrolled in Alpha itself is then left alone).

// FaceImporter stores a ready-made face profile (photos + buffalo_l embeddings) for an
// employee and makes it the active one. Implemented by services.FaceService.
type FaceImporter interface {
	ImportExternalProfile(ctx context.Context, employeeID, actor string, items []services.ExternalFaceItem) (string, error)
}

type ciisFaceEntry struct {
	ID          int64     `json:"id"`
	Model       string    `json:"model"`
	Embedding   []float32 `json:"embedding"`
	Quality     *float64  `json:"quality"`
	ContentType string    `json:"contentType"`
}

type ciisFacePerson struct {
	SourceID string          `json:"sourceId"`
	Entries  []ciisFaceEntry `json:"entries"`
}

type ciisFaceExport struct {
	Source string           `json:"source"`
	Model  string           `json:"model"`
	People []ciisFacePerson `json:"people"`
}

type faceCounts struct{ imported, revoked, failed int }

// ciisFingerprint identifies a set of CIIS face entries. CIIS deletes and recreates the
// entries whenever it retrains a person, so new ids = new enrollment.
func ciisFingerprint(entries []ciisFaceEntry) string {
	ids := make([]string, 0, len(entries))
	for _, e := range entries {
		ids = append(ids, strconv.FormatInt(e.ID, 10)+":"+e.Model)
	}
	sort.Strings(ids)
	sum := sha256.Sum256([]byte(strings.Join(ids, ",")))
	return hex.EncodeToString(sum[:16])
}

func (s *CIISEmployeeSync) syncFaces(ctx context.Context) (faceCounts, error) {
	var fc faceCounts
	export, err := s.fetchFaces(ctx)
	if err != nil {
		return fc, err
	}
	byPerson := make(map[string][]ciisFaceEntry, len(export.People))
	for _, p := range export.People {
		var ok []ciisFaceEntry
		for _, e := range p.Entries {
			if len(e.Embedding) == services.BuffaloDims {
				ok = append(ok, e)
			}
		}
		byPerson[strings.TrimSpace(p.SourceID)] = ok
	}

	targets, err := s.repo.ListCIISFaceTargets(ctx)
	if err != nil {
		return fc, err
	}
	for _, t := range targets {
		entries := byPerson[t.SourceID]
		if t.Deleted || len(entries) == 0 {
			if t.ActiveSource == "ciis" && t.ActiveProfileID != "" {
				if err := s.repo.RevokeCIISProfile(ctx, t.ActiveProfileID); err != nil {
					log.Printf("[ciis-sync] revoke face of %s: %v", t.EmployeeID, err)
					fc.failed++
					continue
				}
				fc.revoked++
			}
			continue
		}
		fp := ciisFingerprint(entries)
		if t.ActiveSource == "ciis" && t.ActiveRef == fp {
			continue // already have exactly this enrollment
		}

		items := make([]services.ExternalFaceItem, 0, len(entries))
		for _, e := range entries {
			img, ct, err := s.fetchFaceImage(ctx, e.ID)
			if err != nil {
				log.Printf("[ciis-sync] face image %d of %s: %v", e.ID, t.EmployeeID, err)
				continue
			}
			q := 0.0
			if e.Quality != nil {
				q = *e.Quality
			}
			items = append(items, services.ExternalFaceItem{
				Image: img, ContentType: ct, PoseID: "front", QualityScore: q, Vector: e.Embedding,
			})
		}
		if len(items) == 0 {
			fc.failed++
			continue
		}
		profileID, err := s.faces.ImportExternalProfile(ctx, t.EmployeeID, "ciis_sync", items)
		if err != nil {
			log.Printf("[ciis-sync] import face of %s: %v", t.EmployeeID, err)
			fc.failed++
			continue
		}
		if err := s.repo.MarkProfileFromCIIS(ctx, profileID, fp); err != nil {
			log.Printf("[ciis-sync] tag face profile of %s: %v", t.EmployeeID, err)
		}
		log.Printf("[ciis-sync] face of %s imported from CIIS (%d photos)", t.EmployeeID, len(items))
		fc.imported++
	}
	return fc, nil
}

func (s *CIISEmployeeSync) ciisGet(ctx context.Context, path string, limit int64) ([]byte, string, error) {
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, s.cfg.BaseURL+path, nil)
	if err != nil {
		return nil, "", err
	}
	req.Header.Set("Authorization", "Bearer "+s.cfg.APIKey)
	resp, err := s.client.Do(req)
	if err != nil {
		return nil, "", fmt.Errorf("CIIS unreachable at %s: %w", s.cfg.BaseURL, err)
	}
	defer resp.Body.Close()
	body, err := io.ReadAll(io.LimitReader(resp.Body, limit))
	if err != nil {
		return nil, "", err
	}
	if resp.StatusCode != http.StatusOK {
		return nil, "", fmt.Errorf("CIIS %s returned HTTP %d", path, resp.StatusCode)
	}
	return body, resp.Header.Get("Content-Type"), nil
}

func (s *CIISEmployeeSync) fetchFaces(ctx context.Context) (*ciisFaceExport, error) {
	body, _, err := s.ciisGet(ctx, "/api/integration/alpha/faces/", 64<<20)
	if err != nil {
		return nil, err
	}
	var out ciisFaceExport
	if err := json.Unmarshal(body, &out); err != nil {
		return nil, fmt.Errorf("decode CIIS faces: %w", err)
	}
	if out.Source != "ciis" {
		return nil, fmt.Errorf("unexpected CIIS faces response")
	}
	return &out, nil
}

func (s *CIISEmployeeSync) fetchFaceImage(ctx context.Context, entryID int64) ([]byte, string, error) {
	body, ct, err := s.ciisGet(ctx, fmt.Sprintf("/api/integration/alpha/faces/%d/image/", entryID), 8<<20)
	if err != nil {
		return nil, "", err
	}
	if i := strings.Index(ct, ";"); i >= 0 {
		ct = ct[:i]
	}
	ct = strings.TrimSpace(strings.ToLower(ct))
	if ct == "" || ct == "application/octet-stream" {
		ct = http.DetectContentType(body)
	}
	return body, ct, nil
}
