package services

// Offline Windows + Microsoft Defender update source (migration 127).
//
// The PCs have no internet. An administrator copies Microsoft's own update files into the
// updates folder (OS_UPDATES_DIR, default "updates"):
//
//	defender\mpam-fe.exe          Defender definitions, full package (x64). Other CPU types:
//	                              a name holding "x86" or "arm64" (mpam-fe-arm64.exe).
//	windows\*.msu                 Windows updates for every PC the file name fits.
//	windows\<build>\*.msu         Only for PCs on that Windows build (19045, 22631, 26100 …).
//
// Nothing here knows any update by name: what a file is comes from where it lies and from the
// name Microsoft gave it (kb number, windows10.0 / windows11.0, x64 / x86 / arm64). Whether an
// update really fits a PC is decided by Windows itself when the PC installs it.

import (
	"crypto/sha256"
	"encoding/hex"
	"errors"
	"fmt"
	"io"
	"log"
	"os"
	"path/filepath"
	"regexp"
	"sort"
	"strings"
	"sync"
	"time"
)

// ErrOSUpdateNotFound: the id is not a file in the updates folder (any more).
var ErrOSUpdateNotFound = errors.New("update file not found")

const (
	OSUpdateKindDefender = "defender"
	OSUpdateKindWindows  = "windows"

	osUpdateScanTTL = 30 * time.Second
	// A file changed less than this ago may still be copying: it is not offered yet.
	osUpdateSettle = 45 * time.Second
)

var (
	osUpdateKBRe    = regexp.MustCompile(`(?i)kb(\d{6,8})`)
	osUpdateBuildRe = regexp.MustCompile(`^\d{4,6}$`)
)

// OSUpdateFile is one update file in the folder.
type OSUpdateFile struct {
	ID      int64     `json:"id"`
	Kind    string    `json:"kind"`
	Name    string    `json:"name"`
	KB      string    `json:"kb"`     // "KB5048652" or ""
	Arch    string    `json:"arch"`   // x64 | x86 | arm64 | "" (any)
	Family  string    `json:"family"` // "10" | "11" | "" (any)
	Build   string    `json:"build"`  // sub-folder = Windows build, "" = every build
	Size    int64     `json:"size"`
	SHA256  string    `json:"sha256"`
	ModTime time.Time `json:"modifiedAt"`

	path string
}

// Path is the file on the server's disk.
func (f OSUpdateFile) Path() string { return f.path }

// OSUpdateService lists and serves the files of the updates folder.
type OSUpdateService struct {
	dir string

	mu       sync.Mutex
	files    []OSUpdateFile
	rev      string
	scanned  time.Time
	settling int
	hashes   map[string]string // path|size|mtime → sha256
}

// NewOSUpdateService resolves dir like the releases folder (working dir, then next to the binary).
func NewOSUpdateService(dir string) *OSUpdateService {
	dir = strings.TrimSpace(dir)
	if dir == "" {
		dir = "updates"
	}
	return &OSUpdateService{dir: resolveReleasesDir(dir), hashes: map[string]string{}}
}

// Dir is the absolute updates folder.
func (s *OSUpdateService) Dir() string { return s.dir }

// EnsureDirs creates the folder with its two sub-folders, so an administrator sees where files go.
func (s *OSUpdateService) EnsureDirs() error {
	for _, d := range []string{OSUpdateKindDefender, OSUpdateKindWindows} {
		if err := os.MkdirAll(filepath.Join(s.dir, d), 0o755); err != nil {
			return err
		}
	}
	return nil
}

// Files returns every offered file, the revision of the set, and how many files are still
// being copied (not offered yet).
func (s *OSUpdateService) Files() (files []OSUpdateFile, rev string, settling int) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.scanned.IsZero() || time.Since(s.scanned) >= osUpdateScanTTL {
		s.scanLocked()
	}
	return append([]OSUpdateFile(nil), s.files...), s.rev, s.settling
}

// Lookup returns the file for an id.
func (s *OSUpdateService) Lookup(id int64) (OSUpdateFile, error) {
	files, _, _ := s.Files()
	for _, f := range files {
		if f.ID == id {
			return f, nil
		}
	}
	return OSUpdateFile{}, ErrOSUpdateNotFound
}

// For returns what one PC is offered: the newest definition package for its CPU type and the
// Windows updates whose folder / name fit its build, Windows 10 or 11, and CPU type.
func (s *OSUpdateService) For(build, family, arch string) (defender *OSUpdateFile, windows []OSUpdateFile, rev string) {
	files, rev, _ := s.Files()
	return selectDefender(files, arch), selectWindowsUpdates(files, build, family, arch), rev
}

// selectDefender picks the newest definition package for a CPU type (x64 when the name says nothing).
func selectDefender(files []OSUpdateFile, arch string) *OSUpdateFile {
	arch = normArch(arch)
	var best *OSUpdateFile
	for i := range files {
		f := files[i]
		if f.Kind != OSUpdateKindDefender {
			continue
		}
		fa := f.Arch
		if fa == "" {
			fa = "x64"
		}
		if fa != arch {
			continue
		}
		if best == nil || f.ModTime.After(best.ModTime) {
			best = &files[i]
		}
	}
	return best
}

func selectWindowsUpdates(files []OSUpdateFile, build, family, arch string) []OSUpdateFile {
	arch = normArch(arch)
	out := []OSUpdateFile{}
	for _, f := range files {
		if f.Kind != OSUpdateKindWindows {
			continue
		}
		if f.Build != "" && f.Build != build {
			continue
		}
		if f.Family != "" && family != "" && f.Family != family {
			continue
		}
		if f.Arch != "" && f.Arch != arch {
			continue
		}
		out = append(out, f)
	}
	// Oldest first: servicing-stack updates are published before the cumulative update that needs them.
	sort.SliceStable(out, func(i, j int) bool { return out[i].ModTime.Before(out[j].ModTime) })
	return out
}

func normArch(a string) string {
	switch strings.ToLower(strings.TrimSpace(a)) {
	case "x86", "arm64":
		return strings.ToLower(strings.TrimSpace(a))
	default:
		return "x64"
	}
}

func (s *OSUpdateService) scanLocked() {
	var files []OSUpdateFile
	settling := 0
	seen := map[string]bool{}

	add := func(kind, build, path string, info os.FileInfo) {
		if !info.Mode().IsRegular() || info.Size() == 0 {
			return
		}
		if time.Since(info.ModTime()) < osUpdateSettle {
			settling++
			return
		}
		key := fmt.Sprintf("%s|%d|%d", path, info.Size(), info.ModTime().UnixNano())
		seen[key] = true
		sum, ok := s.hashes[key]
		if !ok {
			var err error
			if sum, err = sha256File(path); err != nil {
				log.Printf("[os-updates] cannot read %s: %v", path, err)
				return
			}
			s.hashes[key] = sum
		}
		rel, _ := filepath.Rel(s.dir, path)
		name := info.Name()
		lower := strings.ToLower(name)
		f := OSUpdateFile{
			ID: assetIDForName(filepath.ToSlash(rel)), Kind: kind, Name: name, Build: build,
			Size: info.Size(), SHA256: sum, ModTime: info.ModTime().UTC(), path: path,
			Arch: archFromName(lower),
		}
		if kind == OSUpdateKindWindows {
			if m := osUpdateKBRe.FindStringSubmatch(lower); m != nil {
				f.KB = "KB" + m[1]
			}
			switch {
			case strings.HasPrefix(lower, "windows11."):
				f.Family = "11"
			case strings.HasPrefix(lower, "windows10."):
				f.Family = "10"
			}
		}
		files = append(files, f)
	}

	// defender\mpam-fe*.exe
	if entries, err := os.ReadDir(filepath.Join(s.dir, OSUpdateKindDefender)); err == nil {
		for _, e := range entries {
			lower := strings.ToLower(e.Name())
			if e.IsDir() || !strings.HasPrefix(lower, "mpam-fe") || !strings.HasSuffix(lower, ".exe") {
				continue
			}
			if info, err := e.Info(); err == nil {
				add(OSUpdateKindDefender, "", filepath.Join(s.dir, OSUpdateKindDefender, e.Name()), info)
			}
		}
	}
	// windows\*.msu and windows\<build>\*.msu
	winDir := filepath.Join(s.dir, OSUpdateKindWindows)
	if entries, err := os.ReadDir(winDir); err == nil {
		for _, e := range entries {
			if e.IsDir() {
				if !osUpdateBuildRe.MatchString(e.Name()) {
					continue
				}
				sub, err := os.ReadDir(filepath.Join(winDir, e.Name()))
				if err != nil {
					continue
				}
				for _, se := range sub {
					if se.IsDir() || !strings.HasSuffix(strings.ToLower(se.Name()), ".msu") {
						continue
					}
					if info, err := se.Info(); err == nil {
						add(OSUpdateKindWindows, e.Name(), filepath.Join(winDir, e.Name(), se.Name()), info)
					}
				}
				continue
			}
			if !strings.HasSuffix(strings.ToLower(e.Name()), ".msu") {
				continue
			}
			if info, err := e.Info(); err == nil {
				add(OSUpdateKindWindows, "", filepath.Join(winDir, e.Name()), info)
			}
		}
	}

	for k := range s.hashes { // forget files that are gone or were replaced
		if !seen[k] {
			delete(s.hashes, k)
		}
	}
	sort.Slice(files, func(i, j int) bool {
		if files[i].Kind != files[j].Kind {
			return files[i].Kind < files[j].Kind
		}
		if files[i].Build != files[j].Build {
			return files[i].Build < files[j].Build
		}
		return files[i].Name < files[j].Name
	})
	h := sha256.New()
	for _, f := range files {
		fmt.Fprintf(h, "%s|%s|%s\n", f.Kind, f.Build, f.SHA256)
	}
	s.files, s.settling, s.scanned = files, settling, time.Now()
	s.rev = hex.EncodeToString(h.Sum(nil))[:16]
	if len(files) == 0 {
		s.rev = ""
	}
}

// archFromName reads the CPU type Microsoft puts into its file names ("…-x64_…", "…-arm64…").
func archFromName(lower string) string {
	for _, a := range []string{"arm64", "x64", "x86"} {
		if i := strings.Index(lower, a); i >= 0 {
			before := i == 0 || !isAlnum(lower[i-1])
			after := i+len(a) >= len(lower) || !isAlnum(lower[i+len(a)])
			if before && after {
				return a
			}
		}
	}
	return ""
}

func isAlnum(b byte) bool {
	return (b >= 'a' && b <= 'z') || (b >= '0' && b <= '9')
}

func sha256File(path string) (string, error) {
	f, err := os.Open(path)
	if err != nil {
		return "", err
	}
	defer f.Close()
	h := sha256.New()
	if _, err := io.Copy(h, f); err != nil {
		return "", err
	}
	return hex.EncodeToString(h.Sum(nil)), nil
}
