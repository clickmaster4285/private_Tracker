package handlers

import (
	"encoding/json"
	"net"
	"net/http"
	"os"
	"os/exec"
	"path"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"github.com/labstack/echo/v4"
)

func TestCleanSnapshotPath(t *testing.T) {
	cases := map[string]string{"": "/", "/C/Users/x/": "/C/Users/x", `\C\Users`: "/C/Users", "/C/a/../b": "/C/b"}
	for in, want := range cases {
		if got, ok := cleanSnapshotPath(in); !ok || got != want {
			t.Errorf("cleanSnapshotPath(%q) = %q,%v want %q", in, got, ok, want)
		}
	}
	for _, bad := range []string{"C:/x", "relative", "/a\x00b"} {
		if _, ok := cleanSnapshotPath(bad); ok {
			t.Errorf("cleanSnapshotPath(%q) accepted", bad)
		}
	}
}

func TestBackupAdmission(t *testing.T) {
	a := &backupAdmission{max: 2, active: map[string]time.Time{}}
	if !a.admit("a") || !a.admit("b") {
		t.Fatal("first two PCs must be admitted")
	}
	if a.admit("c") {
		t.Fatal("third PC must wait")
	}
	if !a.admit("a") {
		t.Fatal("an active PC keeps its slot")
	}
	a.active["a"] = time.Now().Add(-resticActiveWin - time.Second)
	if !a.admit("c") {
		t.Fatal("a slot frees up after the active window")
	}
}

// TestResticRESTBackend runs the real restic client against serveRepo: init, two backups
// (second one incremental), restore, append-only refusal, and server-side local reads.
// Set RESTIC_TEST_BIN to a restic binary to run it.
func TestResticRESTBackend(t *testing.T) {
	bin := os.Getenv("RESTIC_TEST_BIN")
	if bin == "" {
		t.Skip("RESTIC_TEST_BIN not set")
	}
	repo := t.TempDir()
	h := &BackupHandler{}
	e := echo.New()
	serve := func(c echo.Context) error { return h.serveRepo(c, "m1", repo) }
	e.Any("/repo", serve)
	e.Any("/repo/*", serve)
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	srv := &http.Server{Handler: e}
	go srv.Serve(ln)
	defer srv.Close()

	url := "rest:http://" + ln.Addr().String() + "/repo/"
	env := append(os.Environ(), "RESTIC_PASSWORD=test-pw", "RESTIC_CACHE_DIR="+t.TempDir())
	run := func(wantOK bool, args ...string) string {
		cmd := exec.Command(bin, args...)
		cmd.Env = env
		out, err := cmd.CombinedOutput()
		if wantOK && err != nil {
			t.Fatalf("restic %v: %v\n%s", args, err, out)
		}
		if !wantOK && err == nil {
			t.Fatalf("restic %v should have failed:\n%s", args, out)
		}
		return string(out)
	}

	src := t.TempDir()
	big := strings.Repeat("alpha backup test data line\n", 200000) // ~5.4 MB
	if err := os.WriteFile(filepath.Join(src, "big.txt"), []byte(big), 0o600); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(src, "small.txt"), []byte("v1"), 0o600); err != nil {
		t.Fatal(err)
	}

	run(true, "-r", url, "init")
	summary := func(out string) map[string]any {
		for _, line := range strings.Split(out, "\n") {
			var m map[string]any
			if json.Unmarshal([]byte(line), &m) == nil && m["message_type"] == "summary" {
				return m
			}
		}
		t.Fatalf("no summary in:\n%s", out)
		return nil
	}
	s1 := summary(run(true, "-r", url, "backup", "--json", src))
	if err := os.WriteFile(filepath.Join(src, "small.txt"), []byte("v2 changed"), 0o600); err != nil {
		t.Fatal(err)
	}
	s2 := summary(run(true, "-r", url, "backup", "--json", src))
	added1, added2 := s1["data_added"].(float64), s2["data_added"].(float64)
	t.Logf("first backup added %.0f bytes, second %.0f bytes", added1, added2)
	if added2 >= added1/10 {
		t.Fatalf("second backup is not incremental: %.0f vs %.0f", added2, added1)
	}

	// Append-only: the PC cannot delete snapshots.
	run(false, "-r", url, "forget", "--keep-last", "1", "--prune")

	// Read the changed file back through the REST backend (the PC's restore path).
	snapPath := "/" + strings.ReplaceAll(strings.Replace(filepath.Join(src, "small.txt"), ":", "", 1), `\`, "/")
	if got := run(true, "-r", url, "dump", "latest", snapPath); got != "v2 changed" {
		t.Fatalf("dump %s = %q", snapPath, got)
	}

	// The server's own restic reads the same directory as a local repository.
	snaps := run(true, "-r", repo, "snapshots", "--json", "--no-lock")
	var list []map[string]any
	if json.Unmarshal([]byte(snaps), &list) != nil || len(list) != 2 {
		t.Fatalf("local snapshots: %s", snaps)
	}
	// Folder listing the web uses (direct children only after filtering).
	if ls := run(true, "-r", repo, "ls", "--json", "--no-lock", "latest", path.Dir(snapPath)); !strings.Contains(ls, `"name":"small.txt"`) {
		t.Fatalf("ls missing small.txt:\n%s", ls)
	}
	// And the server can prune (it is not append-only for itself).
	run(true, "-r", repo, "forget", "--keep-last", "1", "--prune")
}

// TestResticReadOnlyImport proves a restore through the import route works with ONLY GET / HEAD
// (the PC runs restic --no-lock): restore a whole "drive" and dump one file, while any write is
// refused. Set RESTIC_TEST_BIN to run it.
func TestResticReadOnlyImport(t *testing.T) {
	bin := os.Getenv("RESTIC_TEST_BIN")
	if bin == "" {
		t.Skip("RESTIC_TEST_BIN not set")
	}
	repo := t.TempDir()
	h := &BackupHandler{}
	e := echo.New()
	full := func(c echo.Context) error { return h.serveRepo(c, "src", repo) }
	readOnly := func(c echo.Context) error {
		if m := c.Request().Method; m != http.MethodGet && m != http.MethodHead {
			return c.NoContent(http.StatusForbidden)
		}
		return h.serveRepo(c, "src", repo)
	}
	e.Any("/repo", full)
	e.Any("/repo/*", full)
	e.Any("/import/:grant/*", readOnly)
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	srv := &http.Server{Handler: e}
	go srv.Serve(ln)
	defer srv.Close()
	base := "rest:http://" + ln.Addr().String()
	env := append(os.Environ(), "RESTIC_PASSWORD=pw", "RESTIC_CACHE_DIR="+t.TempDir())
	run := func(wantOK bool, url string, args ...string) string {
		cmd := exec.Command(bin, args...)
		cmd.Env = append(env, "RESTIC_REPOSITORY="+url)
		out, err := cmd.CombinedOutput()
		if wantOK && err != nil {
			t.Fatalf("restic %v: %v\n%s", args, err, out)
		}
		if !wantOK && err == nil {
			t.Fatalf("restic %v should have failed\n%s", args, out)
		}
		return string(out)
	}
	src := t.TempDir()
	if err := os.MkdirAll(filepath.Join(src, "Users", "bob"), 0o755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(src, "Users", "bob", "a.txt"), []byte("hello"), 0o644); err != nil {
		t.Fatal(err)
	}
	run(true, base+"/repo/", "init")
	run(true, base+"/repo/", "backup", src)

	imp := base + "/import/grant123/"
	out := run(true, imp, "--no-lock", "snapshots", "--json")
	var snaps []struct {
		ShortID string   `json:"short_id"`
		Paths   []string `json:"paths"`
	}
	if err := json.Unmarshal([]byte(out[strings.Index(out, "["):]), &snaps); err != nil || len(snaps) != 1 {
		t.Fatalf("snapshots via import: %v %s", err, out)
	}
	// Restore the whole backed-up root (what "restore a drive" does) into a fresh folder.
	root := snaps[0].Paths[0]
	rp := "/" + strings.TrimPrefix(strings.ReplaceAll(strings.Replace(root, ":", "", 1), `\`, "/"), "/")
	dest := t.TempDir()
	run(true, imp, "--no-lock", "restore", snaps[0].ShortID+":"+rp, "--target", dest)
	if b, err := os.ReadFile(filepath.Join(dest, "Users", "bob", "a.txt")); err != nil || string(b) != "hello" {
		t.Fatalf("restored file: %q %v", b, err)
	}
	if got := run(true, imp, "--no-lock", "dump", snaps[0].ShortID, path.Join(rp, "Users", "bob", "a.txt")); !strings.Contains(got, "hello") {
		t.Fatalf("dump via import: %q", got)
	}
	// Any write through the import route is refused.
	run(false, imp, "backup", src)
}
