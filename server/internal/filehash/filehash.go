// Package filehash returns the SHA-256 of large, rarely-changing files (ONNX models served to PCs),
// cached by path + size + modification time so each file is hashed once per change.
package filehash

import (
	"crypto/sha256"
	"encoding/hex"
	"io"
	"os"
	"sync"
	"time"
)

type entry struct {
	size int64
	mod  time.Time
	sum  string
}

var (
	mu    sync.Mutex
	cache = map[string]entry{}
)

// SHA256 returns the lowercase hex SHA-256 of the file at path ("" on error).
func SHA256(path string) string {
	st, err := os.Stat(path)
	if err != nil || st.IsDir() {
		return ""
	}
	mu.Lock()
	if e, ok := cache[path]; ok && e.size == st.Size() && e.mod.Equal(st.ModTime()) {
		mu.Unlock()
		return e.sum
	}
	mu.Unlock()

	f, err := os.Open(path)
	if err != nil {
		return ""
	}
	defer f.Close()
	h := sha256.New()
	if _, err := io.Copy(h, f); err != nil {
		return ""
	}
	sum := hex.EncodeToString(h.Sum(nil))
	mu.Lock()
	cache[path] = entry{size: st.Size(), mod: st.ModTime(), sum: sum}
	mu.Unlock()
	return sum
}

// Header is the response header carrying the full file's SHA-256 (hex) on model downloads.
const Header = "X-Content-SHA256"
