package services

import (
	"os"
	"path/filepath"
	"testing"
	"time"
)

func writeOld(t *testing.T, path, body string, age time.Duration) {
	t.Helper()
	if err := os.MkdirAll(filepath.Dir(path), 0o755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(path, []byte(body), 0o644); err != nil {
		t.Fatal(err)
	}
	ts := time.Now().Add(-age)
	if err := os.Chtimes(path, ts, ts); err != nil {
		t.Fatal(err)
	}
}

func TestOSUpdateServiceSelectsByFolderAndName(t *testing.T) {
	dir := t.TempDir()
	s := NewOSUpdateService(dir)
	if err := s.EnsureDirs(); err != nil {
		t.Fatal(err)
	}
	writeOld(t, filepath.Join(dir, "defender", "mpam-fe.exe"), "defs-x64", 2*time.Hour)
	writeOld(t, filepath.Join(dir, "defender", "mpam-fe-arm64.exe"), "defs-arm", 2*time.Hour)
	writeOld(t, filepath.Join(dir, "defender", "readme.txt"), "x", 2*time.Hour)
	writeOld(t, filepath.Join(dir, "windows", "windows10.0-kb5048652-x64_abc.msu"), "w10", 3*time.Hour)
	writeOld(t, filepath.Join(dir, "windows", "windows11.0-kb5048667-x64_def.msu"), "w11", 2*time.Hour)
	writeOld(t, filepath.Join(dir, "windows", "26100", "windows11.0-kb5043080-x64_ghi.msu"), "w11-24h2", 5*time.Hour)
	writeOld(t, filepath.Join(dir, "windows", "notes", "x.msu"), "ignored", 5*time.Hour) // not a build folder
	writeOld(t, filepath.Join(dir, "windows", "still-copying-kb5000001-x64.msu"), "new", 0)

	files, rev, settling := s.Files()
	if len(files) != 5 || rev == "" || settling != 1 {
		t.Fatalf("files=%d rev=%q settling=%d", len(files), rev, settling)
	}

	def, win, _ := s.For("19045", "10", "x64")
	if def == nil || def.Name != "mpam-fe.exe" || len(def.SHA256) != 64 {
		t.Fatalf("defender for x64 = %+v", def)
	}
	if len(win) != 1 || win[0].KB != "KB5048652" || win[0].Family != "10" || win[0].Arch != "x64" {
		t.Fatalf("windows 10 PC got %+v", win)
	}

	def, win, _ = s.For("26100", "11", "arm64")
	if def == nil || def.Name != "mpam-fe-arm64.exe" {
		t.Fatalf("defender for arm64 = %+v", def)
	}
	if len(win) != 0 {
		t.Fatalf("arm64 PC must not get x64 updates: %+v", win)
	}

	_, win, _ = s.For("26100", "11", "x64")
	if len(win) != 2 || win[0].KB != "KB5043080" || win[1].KB != "KB5048667" {
		t.Fatalf("24H2 PC should get the build folder file first (older), then the general one: %+v", win)
	}
	_, win, _ = s.For("22631", "11", "x64")
	if len(win) != 1 || win[0].KB != "KB5048667" {
		t.Fatalf("23H2 PC must not get the 26100 folder: %+v", win)
	}

	if _, err := s.Lookup(win[0].ID); err != nil {
		t.Fatalf("lookup: %v", err)
	}
	if _, err := s.Lookup(12345); err != ErrOSUpdateNotFound {
		t.Fatalf("unknown id: %v", err)
	}
}

func TestOSUpdateRevChangesWithFiles(t *testing.T) {
	dir := t.TempDir()
	s := NewOSUpdateService(dir)
	_ = s.EnsureDirs()
	if _, rev, _ := s.Files(); rev != "" {
		t.Fatalf("empty folder rev = %q", rev)
	}
	writeOld(t, filepath.Join(dir, "defender", "mpam-fe.exe"), "a", time.Hour)
	s.scanned = time.Time{}
	_, rev1, _ := s.Files()
	writeOld(t, filepath.Join(dir, "defender", "mpam-fe.exe"), "b", 50*time.Minute)
	s.scanned = time.Time{}
	_, rev2, _ := s.Files()
	if rev1 == "" || rev1 == rev2 {
		t.Fatalf("rev must change when the package is replaced: %q %q", rev1, rev2)
	}
}

func TestArchFromName(t *testing.T) {
	for name, want := range map[string]string{
		"windows10.0-kb5048652-x64_abc.msu": "x64",
		"windows11.0-kb1-arm64_x.msu":       "arm64",
		"mpam-fe.exe":                       "",
		"mpam-fe-x86.exe":                   "x86",
		"box64files.msu":                    "",
	} {
		if got := archFromName(name); got != want {
			t.Errorf("%s: got %q want %q", name, got, want)
		}
	}
}
