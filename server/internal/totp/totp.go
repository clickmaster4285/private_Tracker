// Package totp implements time-based one-time passwords (RFC 6238, HMAC-SHA1, 6 digits,
// 30 s) — the codes shown by Google Authenticator, Microsoft Authenticator and similar
// phone apps. Works with no internet on either side: only the two clocks must agree.
package totp

import (
	"crypto/hmac"
	"crypto/rand"
	"crypto/sha1"
	"crypto/subtle"
	"encoding/base32"
	"encoding/binary"
	"fmt"
	"net/url"
	"strings"
	"time"
)

const (
	Period = 30 // seconds per code
	Digits = 6
)

var b32 = base32.StdEncoding.WithPadding(base32.NoPadding)

// NewSecret returns a random 160-bit secret in base32 (what the phone app stores).
func NewSecret() (string, error) {
	buf := make([]byte, 20)
	if _, err := rand.Read(buf); err != nil {
		return "", err
	}
	return b32.EncodeToString(buf), nil
}

// Step is the 30-second counter for a moment in time.
func Step(t time.Time) int64 { return t.Unix() / Period }

// CodeAt returns the 6-digit code of one step.
func CodeAt(secret string, step int64) (string, error) {
	key, err := b32.DecodeString(strings.ToUpper(strings.ReplaceAll(strings.TrimSpace(secret), " ", "")))
	if err != nil || len(key) == 0 {
		return "", fmt.Errorf("invalid secret")
	}
	var msg [8]byte
	binary.BigEndian.PutUint64(msg[:], uint64(step))
	mac := hmac.New(sha1.New, key)
	mac.Write(msg[:])
	sum := mac.Sum(nil)
	off := sum[len(sum)-1] & 0x0f
	bin := (uint32(sum[off])&0x7f)<<24 | uint32(sum[off+1])<<16 | uint32(sum[off+2])<<8 | uint32(sum[off+3])
	return fmt.Sprintf("%06d", bin%1000000), nil
}

// CleanCode keeps only the digits of what the user typed ("123 456" → "123456").
func CleanCode(code string) string {
	var b strings.Builder
	for _, r := range code {
		if r >= '0' && r <= '9' {
			b.WriteRune(r)
		}
	}
	return b.String()
}

// Verify checks a code against the steps now-skew … now+skew. It returns the matched step,
// which the caller stores so the same code can never be accepted twice (afterStep = the
// last step already used; 0 = none).
func Verify(secret, code string, now time.Time, skew int, afterStep int64) (int64, bool) {
	code = CleanCode(code)
	if len(code) != Digits {
		return 0, false
	}
	cur := Step(now)
	matched, ok := int64(0), false
	for d := -skew; d <= skew; d++ {
		step := cur + int64(d)
		if step <= afterStep {
			continue
		}
		want, err := CodeAt(secret, step)
		if err != nil {
			return 0, false
		}
		if subtle.ConstantTimeCompare([]byte(want), []byte(code)) == 1 && !ok {
			matched, ok = step, true
		}
	}
	return matched, ok
}

// URL is the otpauth:// link a QR code carries for the phone app.
func URL(issuer, account, secret string) string {
	label := url.PathEscape(issuer + ":" + account)
	q := url.Values{}
	q.Set("secret", secret)
	q.Set("issuer", issuer)
	q.Set("algorithm", "SHA1")
	q.Set("digits", fmt.Sprint(Digits))
	q.Set("period", fmt.Sprint(Period))
	return "otpauth://totp/" + label + "?" + q.Encode()
}
