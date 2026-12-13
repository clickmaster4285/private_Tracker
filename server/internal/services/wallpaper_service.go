package services

import (
	"bytes"
	"context"
	"crypto/sha256"
	"encoding/binary"
	"encoding/hex"
	"errors"
	"fmt"
	"hash/crc32"
	"image"
	_ "image/jpeg" // registers the JPEG decoder for image.DecodeConfig / image.Decode
	_ "image/png"  // registers the PNG decoder
	"log"
	"os"
	"path/filepath"
	"regexp"
	"strings"
	"sync"
	"time"
	"unicode"
	"unicode/utf8"

	"github.com/alpha-ai-tracker/server/internal/dto"
	"github.com/alpha-ai-tracker/server/internal/models"
	"github.com/alpha-ai-tracker/server/internal/repository"
	"github.com/google/uuid"
)

// WallpaperPermission: the desktop wallpaper lives on Settings → Runtime Policies, so it reuses
// that page's RBAC key (no new catalog entry).
const WallpaperPermission = RuntimeSettingsPermission // "settings/tracking"

// WallpaperStyles are the Windows wallpaper styles a PC understands
// (stretch = recommended: full screen + full picture, nothing cut).
var WallpaperStyles = map[string]bool{
	"fill": true, "fit": true, "stretch": true, "center": true, "tile": true, "span": true,
}

// Picture limits. The minimum keeps thumbnails/icons off 1080p screens; the maximums cap the
// memory a full decode can take (checked from the header BEFORE decoding = no decompression bomb).
const (
	WallpaperMinWidth   = 640
	WallpaperMinHeight  = 480
	WallpaperMaxSide    = 16384
	WallpaperMaxPixels  = 40_000_000
	wallpaperNameMaxLen = 200
)

// wallpaperDecodeBudget is the most memory a full decode may take. The API is built as a
// 32-bit Windows program (2 GB address space): a 40 MP progressive JPEG needs ~300-600 MB to
// decode and a 40 MP 16-bit PNG 320 MB, and running out of memory would stop the whole API.
// Above the budget the picture is checked structurally only (every JPEG segment / every PNG
// chunk and its CRC up to the end marker), which still refuses truncated files.
var wallpaperDecodeBudget int64 = 256 << 20

// Validation errors. Their text is shown to the admin as-is (plain English).
var (
	ErrWallpaperEmpty      = errors.New("The file is empty — choose a JPG or PNG picture")
	ErrWallpaperTooLarge   = errors.New("The picture file is too large")
	ErrWallpaperType       = errors.New("Use a JPG or PNG picture")
	ErrWallpaperCorrupt    = errors.New("The picture could not be read — the file is damaged or incomplete")
	ErrWallpaperDimensions = errors.New("The picture must be at least 640×480 pixels, at most 16384 pixels on each side and at most 40 megapixels")
	ErrWallpaperStyle      = errors.New("Unknown style — use fill, fit, stretch, center, tile or span")
	ErrNoWallpaper         = errors.New("No wallpaper is set")
)

// WallpaperImageInfo is what ValidateWallpaperImage learned from the bytes (never from the file
// name or the browser's Content-Type).
type WallpaperImageInfo struct {
	Sha256      string // lower-case hex of the raw bytes = the file's content address
	ContentType string // image/jpeg | image/png
	Ext         string // .jpg | .png
	Bytes       int64
	Width       int
	Height      int
}

var (
	jpegMagic = []byte{0xFF, 0xD8, 0xFF}
	pngMagic  = []byte{0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A}

	wallpaperShaRe  = regexp.MustCompile(`^[0-9a-f]{64}$`)
	wallpaperFileRe = regexp.MustCompile(`^[0-9a-f]{64}\.(jpg|png)$`)
)

// IsWallpaperSha reports whether s is a 64-character lower-case hex SHA-256 (the only form a
// picture id may take in a URL).
func IsWallpaperSha(s string) bool { return wallpaperShaRe.MatchString(s) }

// ValidateWallpaperImage checks an uploaded picture from its real content. Order: empty → size →
// magic bytes (JPEG FF D8 FF / PNG 89 50 4E 47 0D 0A 1A 0A) → image.DecodeConfig (its format must
// match the magic) → dimensions (before any full decode, so a tiny file that claims a huge picture
// is refused without allocating it; for PNG the size is read from IHDR first) → structure walk up
// to the end marker (truncated files) → image.Decode when it fits wallpaperDecodeBudget (damaged
// pixel data) → SHA-256.
func ValidateWallpaperImage(data []byte, maxBytes int64) (WallpaperImageInfo, error) {
	var info WallpaperImageInfo
	if len(data) == 0 {
		return info, ErrWallpaperEmpty
	}
	if maxBytes > 0 && int64(len(data)) > maxBytes {
		return info, fmt.Errorf("%w (the limit is %s)", ErrWallpaperTooLarge, FormatWallpaperBytes(maxBytes))
	}

	var format string
	switch {
	case bytes.HasPrefix(data, jpegMagic):
		format, info.ContentType, info.Ext = "jpeg", "image/jpeg", ".jpg"
	case bytes.HasPrefix(data, pngMagic):
		format, info.ContentType, info.Ext = "png", "image/png", ".png"
	default:
		return WallpaperImageInfo{}, ErrWallpaperType
	}

	// PNG: IHDR must be the first chunk; its size is checked before any decoder runs (on a 32-bit
	// build png.DecodeConfig only says "dimension overflow" for a huge claim).
	if format == "png" {
		if len(data) < 24 || string(data[12:16]) != "IHDR" {
			return WallpaperImageInfo{}, ErrWallpaperCorrupt
		}
		w, h := int64(binary.BigEndian.Uint32(data[16:20])), int64(binary.BigEndian.Uint32(data[20:24]))
		if !wallpaperSizeOK(w, h) {
			return WallpaperImageInfo{}, wallpaperDimensionsErr(w, h)
		}
	}

	cfg, gotFormat, err := image.DecodeConfig(bytes.NewReader(data))
	if err != nil {
		return WallpaperImageInfo{}, ErrWallpaperCorrupt
	}
	if gotFormat != format {
		return WallpaperImageInfo{}, ErrWallpaperType
	}
	w, h := cfg.Width, cfg.Height
	if !wallpaperSizeOK(int64(w), int64(h)) {
		return WallpaperImageInfo{}, wallpaperDimensionsErr(int64(w), int64(h))
	}

	var need int64
	if format == "jpeg" {
		need, err = jpegStructure(data)
	} else {
		need, err = pngStructure(data)
	}
	if err != nil {
		return WallpaperImageInfo{}, ErrWallpaperCorrupt
	}
	if need <= wallpaperDecodeBudget {
		if _, decFormat, err := image.Decode(bytes.NewReader(data)); err != nil || decFormat != format {
			return WallpaperImageInfo{}, ErrWallpaperCorrupt
		}
	}

	sum := sha256.Sum256(data)
	info.Sha256 = hex.EncodeToString(sum[:])
	info.Bytes = int64(len(data))
	info.Width, info.Height = w, h
	return info, nil
}

// wallpaperSizeOK: 640×480 ≤ size, each side ≤ 16384, at most 40 megapixels.
func wallpaperSizeOK(w, h int64) bool {
	if w < WallpaperMinWidth || h < WallpaperMinHeight || w > WallpaperMaxSide || h > WallpaperMaxSide {
		return false
	}
	return w*h <= WallpaperMaxPixels
}

func wallpaperDimensionsErr(w, h int64) error {
	return fmt.Errorf("%w (this one is %d×%d)", ErrWallpaperDimensions, w, h)
}

// jpegStructure walks every JPEG marker from SOI to EOI (data after EOI is ignored). It refuses a
// file that ends early or is malformed and returns the memory Go's decoder needs: the decoded
// planes, plus the CMYK copy for 4 components, plus int32 DCT coefficients when progressive.
func jpegStructure(data []byte) (int64, error) {
	if len(data) < 4 || data[0] != 0xFF || data[1] != 0xD8 {
		return 0, ErrWallpaperCorrupt
	}
	i := 2
	var sawFrame, sawScan, progressive bool
	var samples, width, height int64
	comps := 0
	for {
		// A marker: one or more 0xFF fill bytes, then the marker code.
		if i >= len(data) || data[i] != 0xFF {
			return 0, ErrWallpaperCorrupt
		}
		for i < len(data) && data[i] == 0xFF {
			i++
		}
		if i >= len(data) {
			return 0, ErrWallpaperCorrupt
		}
		m := data[i]
		i++
		switch {
		case m == 0xD9: // EOI
			if !sawFrame || !sawScan {
				return 0, ErrWallpaperCorrupt
			}
			need := samples
			if comps == 4 {
				need += 4 * width * height
			}
			if progressive {
				need += 4 * samples
			}
			return need, nil
		case m >= 0xD0 && m <= 0xD7, m == 0x01: // RSTn / TEM carry no length
			continue
		case m == 0xD8, m == 0x00:
			return 0, ErrWallpaperCorrupt
		}
		if i+2 > len(data) {
			return 0, ErrWallpaperCorrupt
		}
		segLen := int(data[i])<<8 | int(data[i+1])
		if segLen < 2 || segLen > len(data)-i {
			return 0, ErrWallpaperCorrupt
		}
		seg := data[i+2 : i+segLen]
		i += segLen
		switch m {
		case 0xC0, 0xC1, 0xC2: // SOF: baseline, extended sequential, progressive
			if sawFrame || len(seg) < 6 {
				return 0, ErrWallpaperCorrupt
			}
			height, width = int64(seg[1])<<8|int64(seg[2]), int64(seg[3])<<8|int64(seg[4])
			comps = int(seg[5])
			if comps < 1 || comps > 4 || len(seg) < 6+3*comps {
				return 0, ErrWallpaperCorrupt
			}
			var hMax, vMax int64 = 1, 1
			for c := 0; c < comps; c++ {
				hs, vs := int64(seg[7+3*c]>>4), int64(seg[7+3*c]&0x0F)
				if hs < 1 || hs > 4 || vs < 1 || vs > 4 {
					return 0, ErrWallpaperCorrupt
				}
				hMax, vMax = max(hMax, hs), max(vMax, vs)
			}
			for c := 0; c < comps; c++ {
				hs, vs := int64(seg[7+3*c]>>4), int64(seg[7+3*c]&0x0F)
				samples += width * height * hs * vs / (hMax * vMax)
			}
			sawFrame, progressive = true, m == 0xC2
		case 0xDA: // SOS, then entropy-coded data up to the next real marker
			if !sawFrame {
				return 0, ErrWallpaperCorrupt
			}
			sawScan = true
			for {
				j := bytes.IndexByte(data[i:], 0xFF)
				if j < 0 || i+j+1 >= len(data) {
					return 0, ErrWallpaperCorrupt // the file ends inside a scan
				}
				i += j
				if n := data[i+1]; n == 0x00 || (n >= 0xD0 && n <= 0xD7) {
					i += 2 // stuffed 0xFF byte / restart marker
					continue
				} else if n == 0xFF {
					i++ // fill byte before a marker
					continue
				}
				break // a real marker: handled by the outer loop
			}
		}
	}
}

// pngStructure walks every PNG chunk (length + CRC) from IHDR to IEND (data after IEND is
// ignored). It refuses a file that ends early or has a damaged chunk and returns the memory Go's
// decoder needs for the picture.
func pngStructure(data []byte) (int64, error) {
	if !bytes.HasPrefix(data, pngMagic) {
		return 0, ErrWallpaperCorrupt
	}
	i := len(pngMagic)
	var need int64
	first, sawData := true, false
	for {
		if len(data)-i < 12 { // length + type + CRC
			return 0, ErrWallpaperCorrupt
		}
		n := int64(binary.BigEndian.Uint32(data[i : i+4]))
		if n > int64(len(data)-i-12) {
			return 0, ErrWallpaperCorrupt
		}
		end := i + 8 + int(n)
		typ, body := string(data[i+4:i+8]), data[i+8:end]
		if crc32.ChecksumIEEE(data[i+4:end]) != binary.BigEndian.Uint32(data[end:end+4]) {
			return 0, ErrWallpaperCorrupt
		}
		i = end + 4
		if first {
			if typ != "IHDR" || n != 13 {
				return 0, ErrWallpaperCorrupt
			}
			bpp := pngDecodedBytesPerPixel(body[8], body[9])
			if bpp == 0 {
				return 0, ErrWallpaperCorrupt
			}
			w, h := int64(binary.BigEndian.Uint32(body[0:4])), int64(binary.BigEndian.Uint32(body[4:8]))
			if w > WallpaperMaxSide || h > WallpaperMaxSide {
				need = 1 << 62 // far over any budget (and no int64 overflow)
			} else {
				need = w * h * bpp
			}
			if body[12] == 1 {
				need *= 2 // interlaced: each pass is decoded on its own, then copied
			}
			first = false
			continue
		}
		switch typ {
		case "IDAT":
			sawData = true
		case "IEND":
			if !sawData {
				return 0, ErrWallpaperCorrupt
			}
			return need, nil
		}
	}
}

// pngDecodedBytesPerPixel is the size of one pixel of the image Go's PNG decoder returns
// (0 = invalid bit depth / colour type).
func pngDecodedBytesPerPixel(depth, colorType byte) int64 {
	switch colorType {
	case 0: // grey
		switch depth {
		case 1, 2, 4, 8:
			return 1
		case 16:
			return 2
		}
	case 3: // palette
		switch depth {
		case 1, 2, 4, 8:
			return 1
		}
	case 2, 4, 6: // RGB, grey + alpha, RGBA
		switch depth {
		case 8:
			return 4
		case 16:
			return 8
		}
	}
	return 0
}

// NormalizeWallpaperStyle: "" → "stretch"; case and spaces ignored; unknown → ErrWallpaperStyle.
func NormalizeWallpaperStyle(s string) (string, error) {
	s = strings.ToLower(strings.TrimSpace(s))
	if s == "" {
		return "stretch", nil
	}
	if !WallpaperStyles[s] {
		return "", ErrWallpaperStyle
	}
	return s, nil
}

// WallpaperMachineWireFrom builds the "wallpaper" object of the PC sync answer.
// No wallpaper → {active:false, version}: the PC restores each account's own wallpaper.
func WallpaperMachineWireFrom(w models.OrgWallpaper) dto.WallpaperMachineWire {
	if !w.Active() {
		return dto.WallpaperMachineWire{Active: false, Version: w.Version}
	}
	style, err := NormalizeWallpaperStyle(w.Style)
	if err != nil {
		style = "stretch"
	}
	return dto.WallpaperMachineWire{
		Active:      true,
		Sha256:      w.Sha256,
		Bytes:       w.Bytes,
		ContentType: w.ContentType,
		Style:       style,
		Version:     w.Version,
	}
}

// FormatWallpaperBytes renders a byte count for messages ("10 MB", "512 KB").
func FormatWallpaperBytes(n int64) string {
	const mib = 1 << 20
	switch {
	case n >= mib:
		if n%mib == 0 {
			return fmt.Sprintf("%d MB", n/mib)
		}
		return fmt.Sprintf("%.1f MB", float64(n)/mib)
	case n >= 1<<10:
		return fmt.Sprintf("%d KB", n>>10)
	default:
		return fmt.Sprintf("%d bytes", n)
	}
}

// cleanWallpaperName keeps only the last path element of the uploaded file name (display only —
// it is never used as a path), drops control characters and caps it at 200 bytes on a rune
// boundary.
func cleanWallpaperName(name string) string {
	name = strings.ReplaceAll(name, "\\", "/")
	if i := strings.LastIndex(name, "/"); i >= 0 {
		name = name[i+1:]
	}
	var b strings.Builder
	for _, r := range name {
		if r == utf8.RuneError || unicode.IsControl(r) {
			continue
		}
		if b.Len()+utf8.RuneLen(r) > wallpaperNameMaxLen {
			break
		}
		b.WriteRune(r)
	}
	out := strings.TrimSpace(b.String())
	if out == "." || out == ".." {
		return ""
	}
	return out
}

// wallpaperUserRef turns the JWT user id into the updated_by value (nil when it is not a UUID).
func wallpaperUserRef(userID string) *string {
	if _, err := uuid.Parse(userID); err != nil {
		return nil
	}
	return &userID
}

// WallpaperService owns the org desktop wallpaper: the org_wallpaper row and the content-addressed
// picture file WALLPAPER_MEDIA_DIR/<sha256>.jpg|.png.
type WallpaperService struct {
	repo     *repository.WallpaperRepo
	dir      string
	maxBytes int64
	notify   func() int // wakes every PC long-poll (machineHandler.NotifyAll); returns PCs woken
	mu       sync.Mutex // one change at a time (also bounds memory: one full decode at a time)
}

// NewWallpaperService builds the service. mediaDir is made absolute (like NewScreenGuardService).
func NewWallpaperService(repo *repository.WallpaperRepo, mediaDir string, maxBytes int64) *WallpaperService {
	if maxBytes <= 0 {
		maxBytes = 10 << 20
	}
	if strings.TrimSpace(mediaDir) == "" {
		mediaDir = "media/wallpaper"
	}
	if abs, err := filepath.Abs(mediaDir); err == nil {
		mediaDir = abs
	}
	return &WallpaperService{repo: repo, dir: mediaDir, maxBytes: maxBytes}
}

// SetNotifier sets the push used after every change (upload, style, remove).
func (s *WallpaperService) SetNotifier(fn func() int) { s.notify = fn }

func (s *WallpaperService) MediaDir() string { return s.dir }
func (s *WallpaperService) MaxBytes() int64  { return s.maxBytes }

func (s *WallpaperService) wake() int {
	if s.notify == nil {
		return 0
	}
	return s.notify()
}

// filePath returns the absolute path of a stored picture. Only "<64 hex>.jpg|.png" is accepted and
// the result must stay inside the media folder (ScreenGuardService.SnapshotPath check), so a path
// can never leave it.
func (s *WallpaperService) filePath(rel string) (string, error) {
	if !wallpaperFileRe.MatchString(rel) {
		return "", errors.New("invalid wallpaper file name")
	}
	abs := filepath.Join(s.dir, rel)
	if !strings.HasPrefix(filepath.Clean(abs), filepath.Clean(s.dir)+string(filepath.Separator)) {
		return "", errors.New("invalid path")
	}
	return abs, nil
}

// fileReady reports whether the picture of w is on disk with the stored size.
func (s *WallpaperService) fileReady(w models.OrgWallpaper) (string, os.FileInfo, bool) {
	p, err := s.filePath(w.RelPath)
	if err != nil {
		return "", nil, false
	}
	fi, err := os.Stat(p)
	if err != nil || !fi.Mode().IsRegular() || fi.Size() != w.Bytes {
		return "", nil, false
	}
	return p, fi, true
}

// Get returns the wallpaper for the web, with how many PCs applied it.
func (s *WallpaperService) Get(ctx context.Context) (*dto.WallpaperResponse, error) {
	w, err := s.repo.Get(ctx)
	if err != nil {
		return nil, err
	}
	style, serr := NormalizeWallpaperStyle(w.Style)
	if serr != nil {
		style = "stretch"
	}
	resp := &dto.WallpaperResponse{
		Active:        w.Active(),
		Sha256:        w.Sha256,
		ContentType:   w.ContentType,
		Bytes:         w.Bytes,
		Width:         w.Width,
		Height:        w.Height,
		Style:         style,
		OriginalName:  w.OriginalName,
		Version:       w.Version,
		UpdatedAt:     w.UpdatedAt,
		UpdatedBy:     w.UpdatedBy,
		UpdatedByName: w.UpdatedByName,
	}
	if !w.Active() {
		return resp, nil
	}
	if _, _, ok := s.fileReady(w); !ok {
		resp.FileMissing = true
	}
	applied, failed, notSupported, online, total, err := s.repo.Coverage(ctx, w.Sha256)
	if err != nil {
		return nil, err
	}
	resp.AppliedPcs, resp.FailedPcs, resp.NotSupportedPcs = applied, failed, notSupported
	resp.OnlinePcs, resp.TotalPcs = online, total
	return resp, nil
}

// Upload validates the picture, stores it as <sha256><ext>, makes it the org wallpaper (version +1),
// removes older pictures and wakes every PC.
func (s *WallpaperService) Upload(ctx context.Context, userID string, data []byte, originalName, style string) (*dto.WallpaperResponse, error) {
	s.mu.Lock()
	defer s.mu.Unlock()

	info, err := ValidateWallpaperImage(data, s.maxBytes)
	if err != nil {
		return nil, err
	}
	st, err := NormalizeWallpaperStyle(style)
	if err != nil {
		return nil, err
	}
	rel := info.Sha256 + info.Ext
	if err := s.writeFile(rel, data); err != nil {
		return nil, fmt.Errorf("save wallpaper file: %w", err)
	}
	w := models.OrgWallpaper{
		Sha256:       info.Sha256,
		RelPath:      rel,
		ContentType:  info.ContentType,
		Bytes:        info.Bytes,
		Width:        info.Width,
		Height:       info.Height,
		Style:        st,
		OriginalName: cleanWallpaperName(originalName),
	}
	if err := s.repo.Set(ctx, w, wallpaperUserRef(userID)); err != nil {
		return nil, err
	}
	s.cleanup(rel)
	n := s.wake()
	log.Printf("[wallpaper] uploaded sha=%s… %dx%d %dB style=%s — woke %d PC(s)",
		info.Sha256[:12], info.Width, info.Height, info.Bytes, st, n)
	return s.Get(ctx)
}

// SetStyle changes how the picture is placed (fill/fit/…); ErrNoWallpaper when none is set.
func (s *WallpaperService) SetStyle(ctx context.Context, userID, style string) (*dto.WallpaperResponse, error) {
	st, err := NormalizeWallpaperStyle(style)
	if err != nil {
		return nil, err
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	ok, err := s.repo.SetStyle(ctx, st, wallpaperUserRef(userID))
	if err != nil {
		return nil, err
	}
	if !ok {
		return nil, ErrNoWallpaper
	}
	n := s.wake()
	log.Printf("[wallpaper] style=%s — woke %d PC(s)", st, n)
	return s.Get(ctx)
}

// Remove clears the org wallpaper (each PC restores every account's own wallpaper) and deletes the
// stored pictures.
func (s *WallpaperService) Remove(ctx context.Context, userID string) (*dto.WallpaperResponse, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if err := s.repo.Clear(ctx, wallpaperUserRef(userID)); err != nil {
		return nil, err
	}
	s.cleanup("")
	n := s.wake()
	log.Printf("[wallpaper] removed — woke %d PC(s)", n)
	return s.Get(ctx)
}

// CurrentFile returns the current picture file. ok=false when no wallpaper is set or its file is
// missing / not the stored size; err only for database errors.
func (s *WallpaperService) CurrentFile(ctx context.Context) (abs, contentType, sha string, mod time.Time, ok bool, err error) {
	w, err := s.repo.Get(ctx)
	if err != nil {
		return "", "", "", time.Time{}, false, err
	}
	if !w.Active() {
		return "", "", "", time.Time{}, false, nil
	}
	p, fi, ready := s.fileReady(w)
	if !ready {
		return "", "", "", time.Time{}, false, nil
	}
	return p, w.ContentType, w.Sha256, fi.ModTime(), true, nil
}

// ForMachine is the "wallpaper" object of POST /machines/self/sync (one read of org_wallpaper).
func (s *WallpaperService) ForMachine(ctx context.Context) (*dto.WallpaperMachineWire, error) {
	w, err := s.repo.Get(ctx)
	if err != nil {
		return nil, err
	}
	wire := WallpaperMachineWireFrom(w)
	return &wire, nil
}

// writeFile stores data as dir/rel atomically (temp file + rename). The name is the content's
// SHA-256, so an existing file of the same size is the same picture and is kept.
func (s *WallpaperService) writeFile(rel string, data []byte) error {
	final, err := s.filePath(rel)
	if err != nil {
		return err
	}
	if err := os.MkdirAll(s.dir, 0o755); err != nil {
		return err
	}
	if fi, err := os.Stat(final); err == nil && fi.Mode().IsRegular() && fi.Size() == int64(len(data)) {
		return nil
	}
	tmp, err := os.CreateTemp(s.dir, rel+".*.tmp")
	if err != nil {
		return err
	}
	tmpName := tmp.Name()
	if _, err := tmp.Write(data); err != nil {
		_ = tmp.Close()
		_ = os.Remove(tmpName)
		return err
	}
	if err := tmp.Sync(); err != nil {
		_ = tmp.Close()
		_ = os.Remove(tmpName)
		return err
	}
	if err := tmp.Close(); err != nil {
		_ = os.Remove(tmpName)
		return err
	}
	if err := os.Rename(tmpName, final); err != nil {
		_ = os.Remove(tmpName)
		return err
	}
	return nil
}

// cleanup deletes every stored picture except keep ("" = all) plus leftover temp files. Only files
// this service writes are touched. Best effort: on Windows a file that is being downloaded cannot
// be deleted — it is retried at the next change.
func (s *WallpaperService) cleanup(keep string) {
	entries, err := os.ReadDir(s.dir)
	if err != nil {
		if !os.IsNotExist(err) {
			log.Printf("[wallpaper] cleanup: read %s: %v", s.dir, err)
		}
		return
	}
	for _, e := range entries {
		name := e.Name()
		if e.IsDir() || name == keep {
			continue
		}
		ours := wallpaperFileRe.MatchString(name)
		if !ours && strings.HasSuffix(name, ".tmp") && len(name) > 68 && wallpaperFileRe.MatchString(name[:68]) {
			ours = true // <sha>.<ext>.<random>.tmp left by a crash
		}
		if !ours {
			continue
		}
		if err := os.Remove(filepath.Join(s.dir, name)); err != nil && !os.IsNotExist(err) {
			log.Printf("[wallpaper] cleanup: remove %s: %v (retried at the next change)", name, err)
		}
	}
}
