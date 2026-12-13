package services

import (
	"bytes"
	"crypto/sha256"
	"encoding/binary"
	"encoding/hex"
	"encoding/json"
	"errors"
	"hash/crc32"
	"image"
	"image/color"
	"image/gif"
	"image/jpeg"
	"image/png"
	"math/rand"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"github.com/alpha-ai-tracker/server/internal/models"
)

// testPicture draws a w×h gradient with some noise (so a JPEG has real entropy data).
func testPicture(w, h int) image.Image {
	img := image.NewRGBA(image.Rect(0, 0, w, h))
	rng := rand.New(rand.NewSource(42))
	for y := 0; y < h; y++ {
		for x := 0; x < w; x++ {
			img.Set(x, y, color.RGBA{uint8(x * 255 / w), uint8(y * 255 / h), uint8(rng.Intn(256)), 255})
		}
	}
	return img
}

func encodeJPEG(t *testing.T, w, h int) []byte {
	t.Helper()
	var buf bytes.Buffer
	if err := jpeg.Encode(&buf, testPicture(w, h), &jpeg.Options{Quality: 85}); err != nil {
		t.Fatalf("jpeg encode: %v", err)
	}
	return buf.Bytes()
}

func encodePNG(t *testing.T, w, h int) []byte {
	t.Helper()
	var buf bytes.Buffer
	if err := png.Encode(&buf, testPicture(w, h)); err != nil {
		t.Fatalf("png encode: %v", err)
	}
	return buf.Bytes()
}

// pngHeaderOnly is a PNG signature + a valid IHDR chunk (correct CRC) claiming w×h, with no image
// data at all: DecodeConfig accepts it, a full decode would fail.
func pngHeaderOnly(w, h uint32) []byte {
	var buf bytes.Buffer
	buf.Write(pngMagic)
	ihdr := make([]byte, 13)
	binary.BigEndian.PutUint32(ihdr[0:4], w)
	binary.BigEndian.PutUint32(ihdr[4:8], h)
	ihdr[8] = 8 // bit depth
	ihdr[9] = 2 // colour type: truecolour
	_ = binary.Write(&buf, binary.BigEndian, uint32(len(ihdr)))
	chunk := append([]byte("IHDR"), ihdr...)
	buf.Write(chunk)
	_ = binary.Write(&buf, binary.BigEndian, crc32.ChecksumIEEE(chunk))
	return buf.Bytes()
}

func TestValidateWallpaperImage(t *testing.T) {
	const limit = 10 << 20
	goodJPEG := encodeJPEG(t, 1280, 720)
	goodPNG := encodePNG(t, 1280, 720)

	var gifBuf bytes.Buffer
	if err := gif.Encode(&gifBuf, testPicture(800, 600), nil); err != nil {
		t.Fatalf("gif encode: %v", err)
	}
	randomJPEG := make([]byte, 4096)
	rand.New(rand.NewSource(7)).Read(randomJPEG)
	copy(randomJPEG, jpegMagic)

	tests := []struct {
		name    string
		data    []byte
		max     int64
		wantErr error
		wantCT  string
		wantExt string
		wantW   int
		wantH   int
	}{
		{name: "valid jpeg", data: goodJPEG, max: limit, wantCT: "image/jpeg", wantExt: ".jpg", wantW: 1280, wantH: 720},
		{name: "valid png", data: goodPNG, max: limit, wantCT: "image/png", wantExt: ".png", wantW: 1280, wantH: 720},
		{name: "minimum 640x480 png", data: encodePNG(t, 640, 480), max: limit, wantCT: "image/png", wantExt: ".png", wantW: 640, wantH: 480},
		{name: "portrait 1080x1920 jpeg", data: encodeJPEG(t, 1080, 1920), max: limit, wantCT: "image/jpeg", wantExt: ".jpg", wantW: 1080, wantH: 1920},
		{name: "empty", data: nil, max: limit, wantErr: ErrWallpaperEmpty},
		{name: "over the byte limit", data: goodJPEG, max: int64(len(goodJPEG)) - 1, wantErr: ErrWallpaperTooLarge},
		{name: "gif", data: gifBuf.Bytes(), max: limit, wantErr: ErrWallpaperType},
		{name: "text pretending to be an image", data: []byte("<svg xmlns='http://www.w3.org/2000/svg'/>"), max: limit, wantErr: ErrWallpaperType},
		{name: "random bytes with the jpeg magic", data: randomJPEG, max: limit, wantErr: ErrWallpaperCorrupt},
		{name: "jpeg truncated to half", data: goodJPEG[:len(goodJPEG)/2], max: limit, wantErr: ErrWallpaperCorrupt},
		{name: "png truncated to half", data: goodPNG[:len(goodPNG)/2], max: limit, wantErr: ErrWallpaperCorrupt},
		{name: "100x100 too small", data: encodePNG(t, 100, 100), max: limit, wantErr: ErrWallpaperDimensions},
		{name: "639x480 one pixel too narrow", data: encodePNG(t, 639, 480), max: limit, wantErr: ErrWallpaperDimensions},
		// A tiny file claiming a huge picture is refused from its IHDR before any decoder runs
		// (a decode of this header-only file would report "corrupt" instead).
		{name: "png header claiming 50000x50000", data: pngHeaderOnly(50000, 50000), max: limit, wantErr: ErrWallpaperDimensions},
		{name: "png header claiming 20000 wide", data: pngHeaderOnly(20000, 1000), max: limit, wantErr: ErrWallpaperDimensions},
		{name: "png header claiming 16384x3000 (49 MP)", data: pngHeaderOnly(16384, 3000), max: limit, wantErr: ErrWallpaperDimensions},
		{name: "png header within limits but no image data", data: pngHeaderOnly(1920, 1080), max: limit, wantErr: ErrWallpaperCorrupt},
	}
	for _, tc := range tests {
		t.Run(tc.name, func(t *testing.T) {
			info, err := ValidateWallpaperImage(tc.data, tc.max)
			if tc.wantErr != nil {
				if !errors.Is(err, tc.wantErr) {
					t.Fatalf("err = %v, want %v", err, tc.wantErr)
				}
				if info.Sha256 != "" {
					t.Fatalf("info filled on error: %+v", info)
				}
				return
			}
			if err != nil {
				t.Fatalf("unexpected error: %v", err)
			}
			sum := sha256.Sum256(tc.data)
			if info.Sha256 != hex.EncodeToString(sum[:]) {
				t.Errorf("sha = %s, want %x", info.Sha256, sum)
			}
			if !IsWallpaperSha(info.Sha256) {
				t.Errorf("sha %q is not 64 lower-case hex", info.Sha256)
			}
			if info.ContentType != tc.wantCT || info.Ext != tc.wantExt {
				t.Errorf("type = %s %s, want %s %s", info.ContentType, info.Ext, tc.wantCT, tc.wantExt)
			}
			if info.Width != tc.wantW || info.Height != tc.wantH {
				t.Errorf("size = %dx%d, want %dx%d", info.Width, info.Height, tc.wantW, tc.wantH)
			}
			if info.Bytes != int64(len(tc.data)) {
				t.Errorf("bytes = %d, want %d", info.Bytes, len(tc.data))
			}
		})
	}
}

func TestValidateWallpaperImageShaDeterministic(t *testing.T) {
	data := encodeJPEG(t, 800, 600)
	a, err := ValidateWallpaperImage(data, 10<<20)
	if err != nil {
		t.Fatal(err)
	}
	b, err := ValidateWallpaperImage(append([]byte(nil), data...), 10<<20)
	if err != nil {
		t.Fatal(err)
	}
	if a.Sha256 != b.Sha256 {
		t.Fatalf("same bytes, different sha: %s vs %s", a.Sha256, b.Sha256)
	}
	other := encodePNG(t, 800, 600)
	c, err := ValidateWallpaperImage(other, 10<<20)
	if err != nil {
		t.Fatal(err)
	}
	if c.Sha256 == a.Sha256 {
		t.Fatal("different pictures share a sha")
	}
}

func TestValidateWallpaperImageErrorText(t *testing.T) {
	_, err := ValidateWallpaperImage(encodePNG(t, 100, 100), 10<<20)
	if err == nil || !strings.Contains(err.Error(), "this one is 100×100") {
		t.Fatalf("dimension error should name the size, got %v", err)
	}
	data := encodeJPEG(t, 1280, 720)
	_, err = ValidateWallpaperImage(data, 1<<10)
	if err == nil || !strings.Contains(err.Error(), "the limit is 1 KB") {
		t.Fatalf("size error should name the limit, got %v", err)
	}
}

// withDecodeBudget runs fn with a different full-decode memory budget.
func withDecodeBudget(t *testing.T, budget int64, fn func()) {
	t.Helper()
	saved := wallpaperDecodeBudget
	wallpaperDecodeBudget = budget
	defer func() { wallpaperDecodeBudget = saved }()
	fn()
}

// Truncated / damaged files are refused both with the full decode and with the structure-only
// check used above the memory budget.
func TestValidateWallpaperImageStructure(t *testing.T) {
	jpg := encodeJPEG(t, 1280, 720)
	pngData := encodePNG(t, 1280, 720)
	var grayBuf bytes.Buffer
	if err := jpeg.Encode(&grayBuf, image.NewGray(image.Rect(0, 0, 800, 600)), nil); err != nil {
		t.Fatal(err)
	}
	withTrailer := append(append([]byte(nil), jpg...), []byte("MotionPhoto_Data\x00\x01 trailing bytes")...)
	idat := bytes.Index(pngData, []byte("IDAT"))
	if idat < 0 {
		t.Fatal("no IDAT chunk")
	}
	flipped := append([]byte(nil), pngData...)
	flipped[idat+4+20] ^= 0xFF

	good := map[string][]byte{"jpeg": jpg, "png": pngData, "grey jpeg": grayBuf.Bytes(), "jpeg + data after EOI": withTrailer}
	bad := map[string][]byte{
		"jpeg truncated to half": jpg[:len(jpg)/2],
		"jpeg without EOI":       jpg[:len(jpg)-2],
		"png truncated to half":  pngData[:len(pngData)/2],
		"png without IEND":       pngData[:len(pngData)-12],
		"png damaged IDAT byte":  flipped,
	}
	for _, budget := range []int64{256 << 20, 0} {
		withDecodeBudget(t, budget, func() {
			for name, data := range good {
				if _, err := ValidateWallpaperImage(data, 10<<20); err != nil {
					t.Errorf("budget %d, %s: %v", budget, name, err)
				}
			}
			for name, data := range bad {
				if _, err := ValidateWallpaperImage(data, 10<<20); !errors.Is(err, ErrWallpaperCorrupt) {
					t.Errorf("budget %d, %s: err = %v, want ErrWallpaperCorrupt", budget, name, err)
				}
			}
		})
	}
}

func TestJpegStructureMemoryEstimate(t *testing.T) {
	data := encodeJPEG(t, 1280, 720) // Go writes 4:2:0 YCbCr
	need, err := jpegStructure(data)
	if err != nil {
		t.Fatal(err)
	}
	planes := int64(1280*720 + 2*640*360)
	if need != planes {
		t.Fatalf("baseline 4:2:0 estimate = %d, want %d", need, planes)
	}
	// The same frame marked progressive (SOF0 → SOF2) also keeps int32 coefficients: 5×.
	prog := append([]byte(nil), data...)
	sof := bytes.Index(prog, []byte{0xFF, 0xC0})
	if sof < 0 {
		t.Fatal("no SOF0")
	}
	prog[sof+1] = 0xC2
	if need, err = jpegStructure(prog); err != nil || need != 5*planes {
		t.Fatalf("progressive estimate = %d, %v; want %d", need, err, 5*planes)
	}
	// A 40 MP progressive picture is over the budget → structure-only check.
	if 5*int64(WallpaperMaxPixels)*3/2 <= wallpaperDecodeBudget {
		t.Fatal("budget no longer protects against a 40 MP progressive JPEG")
	}
	for _, bad := range [][]byte{nil, {0xFF, 0xD8}, {0xFF, 0xD8, 0xFF, 0xD9}, []byte("not a jpeg")} {
		if _, err := jpegStructure(bad); err == nil {
			t.Errorf("jpegStructure(%q) accepted", bad)
		}
	}
}

func TestPngStructureMemoryEstimate(t *testing.T) {
	data := encodePNG(t, 1280, 720) // opaque RGBA → 8-bit RGB → decoded as RGBA
	need, err := pngStructure(data)
	if err != nil {
		t.Fatal(err)
	}
	if want := int64(1280 * 720 * 4); need != want {
		t.Fatalf("estimate = %d, want %d", need, want)
	}
	cases := map[[2]byte]int64{{8, 2}: 4, {16, 2}: 8, {8, 6}: 4, {16, 6}: 8, {8, 0}: 1, {16, 0}: 2, {4, 3}: 1, {8, 4}: 4, {3, 2}: 0, {16, 3}: 0, {8, 5}: 0}
	for in, want := range cases {
		if got := pngDecodedBytesPerPixel(in[0], in[1]); got != want {
			t.Errorf("depth %d type %d → %d, want %d", in[0], in[1], got, want)
		}
	}
}

func TestNormalizeWallpaperStyle(t *testing.T) {
	tests := []struct {
		in, want string
		wantErr  bool
	}{
		{"", "stretch", false},
		{"  ", "stretch", false},
		{"fill", "fill", false},
		{"FILL", "fill", false},
		{"fit", "fit", false},
		{"stretch", "stretch", false},
		{" Fit ", "fit", false},
		{"stretch", "stretch", false},
		{"center", "center", false},
		{"tile", "tile", false},
		{"span", "span", false},
		{"zoom", "", true},
		{"centre", "", true},
		{"fill;rm", "", true},
	}
	for _, tc := range tests {
		got, err := NormalizeWallpaperStyle(tc.in)
		if tc.wantErr {
			if !errors.Is(err, ErrWallpaperStyle) {
				t.Errorf("%q: err = %v, want ErrWallpaperStyle", tc.in, err)
			}
			continue
		}
		if err != nil || got != tc.want {
			t.Errorf("%q → %q, %v; want %q", tc.in, got, err, tc.want)
		}
	}
	for s := range WallpaperStyles {
		if got, err := NormalizeWallpaperStyle(s); err != nil || got != s {
			t.Errorf("style %q not accepted as-is: %q %v", s, got, err)
		}
	}
}

func TestIsWallpaperSha(t *testing.T) {
	good := strings.Repeat("0123456789abcdef", 4)
	cases := map[string]bool{
		good:                         true,
		strings.ToUpper(good):        false, // lower-case only
		good[:63]:                    false,
		good + "0":                   false,
		"":                           false,
		"../" + good[3:]:             false,
		good[:60] + ".jpg":           false,
		strings.Repeat("g", 64):      false,
		good[:32] + "/" + good[33:]:  false,
		good[:32] + "\\" + good[33:]: false,
		strings.Repeat("f", 64):      true,
		strings.Repeat("0", 64):      true,
		good[:63] + "\n":             false,
		good + "\n":                  false,
	}
	for in, want := range cases {
		if got := IsWallpaperSha(in); got != want {
			t.Errorf("IsWallpaperSha(%q) = %v, want %v", in, got, want)
		}
	}
}

func TestWallpaperMachineWireFrom(t *testing.T) {
	inactive := WallpaperMachineWireFrom(models.OrgWallpaper{Style: "fit", Version: 7})
	b, _ := json.Marshal(inactive)
	if string(b) != `{"active":false,"version":7}` {
		t.Fatalf("inactive wire = %s", b)
	}

	sha := strings.Repeat("ab", 32)
	active := WallpaperMachineWireFrom(models.OrgWallpaper{
		Sha256: sha, RelPath: sha + ".jpg", ContentType: "image/jpeg", Bytes: 123456,
		Width: 1920, Height: 1080, Style: "span", OriginalName: "office.jpg", Version: 8,
	})
	b, _ = json.Marshal(active)
	want := `{"active":true,"sha256":"` + sha + `","bytes":123456,"contentType":"image/jpeg","style":"span","version":8}`
	if string(b) != want {
		t.Fatalf("active wire = %s\nwant          %s", b, want)
	}

	// A bad stored style never reaches the PC.
	odd := WallpaperMachineWireFrom(models.OrgWallpaper{Sha256: sha, ContentType: "image/png", Bytes: 1, Style: "zoom", Version: 9})
	if odd.Style != "stretch" {
		t.Fatalf("unknown style sent as %q, want stretch", odd.Style)
	}
}

func TestCleanWallpaperName(t *testing.T) {
	cases := map[string]string{
		"office.jpg":                        "office.jpg",
		`C:\Users\amir\Pictures\office.jpg`: "office.jpg",
		"../../etc/passwd":                  "passwd",
		"  spaced name.png  ":               "spaced name.png",
		"bad\x00name\r\n.jpg":               "badname.jpg",
		"..":                                "",
		"":                                  "",
		strings.Repeat("é", 150) + ".jpg":   strings.Repeat("é", 100), // 200 bytes, cut on a rune boundary
	}
	for in, want := range cases {
		if got := cleanWallpaperName(in); got != want {
			t.Errorf("cleanWallpaperName(%q) = %q, want %q", in, got, want)
		}
	}
}

func TestFormatWallpaperBytes(t *testing.T) {
	cases := map[int64]string{10 << 20: "10 MB", 3 << 19: "1.5 MB", 2048: "2 KB", 512: "512 bytes"}
	for in, want := range cases {
		if got := FormatWallpaperBytes(in); got != want {
			t.Errorf("FormatWallpaperBytes(%d) = %q, want %q", in, got, want)
		}
	}
}

func TestWallpaperFilePathStaysInFolder(t *testing.T) {
	s := NewWallpaperService(nil, t.TempDir(), 0)
	sha := strings.Repeat("0a", 32)
	p, err := s.filePath(sha + ".png")
	if err != nil {
		t.Fatalf("valid name refused: %v", err)
	}
	if filepath.Dir(p) != filepath.Clean(s.MediaDir()) {
		t.Fatalf("path %s is not directly inside %s", p, s.MediaDir())
	}
	for _, bad := range []string{
		"", "../" + sha + ".png", sha + ".gif", sha + ".png/../x", "..\\" + sha + ".jpg",
		strings.ToUpper(sha) + ".jpg", sha, "/etc/passwd", `C:\Windows\win.ini`,
	} {
		if _, err := s.filePath(bad); err == nil {
			t.Errorf("filePath(%q) accepted", bad)
		}
	}
}

func TestWallpaperWriteFileAndCleanup(t *testing.T) {
	dir := t.TempDir()
	s := NewWallpaperService(nil, dir, 0)
	data := encodePNG(t, 640, 480)
	info, err := ValidateWallpaperImage(data, s.MaxBytes())
	if err != nil {
		t.Fatal(err)
	}
	rel := info.Sha256 + info.Ext
	if err := s.writeFile(rel, data); err != nil {
		t.Fatalf("writeFile: %v", err)
	}
	got, err := os.ReadFile(filepath.Join(dir, rel))
	if err != nil || !bytes.Equal(got, data) {
		t.Fatalf("stored file differs (err %v)", err)
	}
	// Writing the same picture again keeps the file (content-addressed).
	if err := s.writeFile(rel, data); err != nil {
		t.Fatalf("second writeFile: %v", err)
	}

	old := strings.Repeat("1", 64) + ".jpg"
	leftover := strings.Repeat("2", 64) + ".png.123456.tmp"
	foreign := "README.txt"
	for _, n := range []string{old, leftover, foreign} {
		if err := os.WriteFile(filepath.Join(dir, n), []byte("x"), 0o644); err != nil {
			t.Fatal(err)
		}
	}
	s.cleanup(rel)
	exists := func(n string) bool { _, err := os.Stat(filepath.Join(dir, n)); return err == nil }
	if !exists(rel) {
		t.Error("current picture was deleted")
	}
	if exists(old) || exists(leftover) {
		t.Error("old picture / leftover temp file not deleted")
	}
	if !exists(foreign) {
		t.Error("a file the service did not write was deleted")
	}
	entries, _ := os.ReadDir(dir)
	for _, e := range entries {
		if strings.HasSuffix(e.Name(), ".tmp") {
			t.Errorf("temp file left behind: %s", e.Name())
		}
	}

	s.cleanup("") // Remove: every stored picture goes
	if exists(rel) {
		t.Error("cleanup(\"\") kept the picture")
	}
	if !exists(foreign) {
		t.Error("cleanup(\"\") deleted a foreign file")
	}
}

func TestWallpaperUserRef(t *testing.T) {
	if wallpaperUserRef("") != nil || wallpaperUserRef("not-a-uuid") != nil {
		t.Fatal("non-UUID user id must map to nil (updated_by NULL)")
	}
	id := "3f2504e0-4f89-11d3-9a0c-0305e82c3301"
	if p := wallpaperUserRef(id); p == nil || *p != id {
		t.Fatalf("uuid not kept: %v", p)
	}
}
