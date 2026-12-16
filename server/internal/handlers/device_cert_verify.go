package handlers

// Per-PC certificate enforcement (device identity, phase 2).
//
// The PCs talk to this server directly over HTTP :8000, not through nginx, so the client
// certificate is checked here instead of with nginx ssl_verify_client: the tracker signs every
// machine-token request with the private key its certificate was issued for (the key never leaves
// the PC) and the server verifies that signature against the PC's live certificate. A device that
// copied a machine token or the install key, but not the key, cannot pose as the seat.
//
// Request headers (added by the tracker service to every "Authorization: Machine" call and to
// /machines/register):
//
//	X-Device-Time  unix seconds
//	X-Device-Sig   base64 ECDSA-P256/SHA-256 (ASN.1 DER) over
//	               "alpha-device-v1\n" + METHOD + "\n" + request URI (path?query) + "\n" + X-Device-Time
//
// DEVICE_CERT_MODE (DEVICE_MTLS_MODE is read as a fallback):
//
//	off      no checks
//	monitor  (default) verify and record the result per PC, never refuse — use it to watch the rollout
//	enforce  a PC must present a valid signature from its live certificate; PCs without one get 401
//	         (they can still reach /self/enroll-cert to enrol), and a PC with a certificate cannot be
//	         re-registered (token rotated) by a device that cannot sign — revoke its cert first.

import (
	"context"
	"crypto/ecdsa"
	"crypto/sha256"
	"crypto/x509"
	"encoding/base64"
	"encoding/pem"
	"errors"
	"log"
	"net/http"
	"os"
	"strconv"
	"strings"
	"time"

	"github.com/jackc/pgx/v5"
	"github.com/labstack/echo/v4"
)

const (
	deviceSigVersion  = "alpha-device-v1"
	deviceSigMaxSkew  = 5 * time.Minute
	deviceKeyCacheTTL = time.Minute
	deviceSeenEvery   = 10 * time.Minute
)

// Verification results (also what is recorded per PC and shown in the rollout report).
const (
	CertOK        = "ok"
	CertNoCert    = "no_cert"  // the PC has not enrolled yet
	CertUnsigned  = "unsigned" // enrolled, but this request carried no signature
	CertBadSig    = "bad_signature"
	CertStaleTime = "bad_time" // timestamp missing / outside ±5 min (PC clock or replayed request)
	CertReplayed  = "replayed"
)

// DeviceCertMode returns off | monitor | enforce.
func DeviceCertMode() string {
	v := strings.ToLower(strings.TrimSpace(os.Getenv("DEVICE_CERT_MODE")))
	if v == "" {
		v = strings.ToLower(strings.TrimSpace(os.Getenv("DEVICE_MTLS_MODE")))
	}
	switch v {
	case "off", "enforce":
		return v
	default:
		return "monitor"
	}
}

type cachedDeviceKey struct {
	pub     *ecdsa.PublicKey // nil = no live certificate
	certID  string
	fetched time.Time
}

// liveKey returns the public key of the PC's newest live (not revoked, not expired) certificate.
func (h *DeviceCertHandler) liveKey(ctx context.Context, machineUUID string) (*ecdsa.PublicKey, string, error) {
	h.keyMu.Lock()
	if k, ok := h.keys[machineUUID]; ok && time.Since(k.fetched) < deviceKeyCacheTTL {
		h.keyMu.Unlock()
		return k.pub, k.certID, nil
	}
	h.keyMu.Unlock()

	var id, certPEM string
	err := h.pool.QueryRow(ctx, `SELECT id::text, cert_pem FROM device_certs
		WHERE machine_uuid = $1::uuid AND revoked_at IS NULL AND not_after > NOW() AND cert_pem <> ''
		ORDER BY created_at DESC LIMIT 1`, machineUUID).Scan(&id, &certPEM)
	var pub *ecdsa.PublicKey
	switch {
	case errors.Is(err, pgx.ErrNoRows):
		id = ""
	case err != nil:
		return nil, "", err
	default:
		pub, err = publicKeyFromCertPEM(certPEM)
		if err != nil {
			return nil, "", err
		}
	}
	h.keyMu.Lock()
	h.keys[machineUUID] = cachedDeviceKey{pub: pub, certID: id, fetched: time.Now()}
	h.keyMu.Unlock()
	return pub, id, nil
}

func (h *DeviceCertHandler) forgetKey(machineUUID string) {
	h.keyMu.Lock()
	delete(h.keys, machineUUID)
	h.keyMu.Unlock()
}

func publicKeyFromCertPEM(certPEM string) (*ecdsa.PublicKey, error) {
	blk, _ := pem.Decode([]byte(certPEM))
	if blk == nil {
		return nil, errors.New("bad certificate PEM")
	}
	cert, err := x509.ParseCertificate(blk.Bytes)
	if err != nil {
		return nil, err
	}
	pub, ok := cert.PublicKey.(*ecdsa.PublicKey)
	if !ok {
		return nil, errors.New("certificate key is not ECDSA")
	}
	return pub, nil
}

// DeviceSigPayload is the exact byte string the tracker signs.
func DeviceSigPayload(method, requestURI, ts string) []byte {
	return []byte(deviceSigVersion + "\n" + strings.ToUpper(method) + "\n" + requestURI + "\n" + ts)
}

// checkSignature verifies the request's X-Device-* headers against pub.
func (h *DeviceCertHandler) checkSignature(r *http.Request, pub *ecdsa.PublicKey, now time.Time) string {
	sigB64 := strings.TrimSpace(r.Header.Get("X-Device-Sig"))
	tsStr := strings.TrimSpace(r.Header.Get("X-Device-Time"))
	if sigB64 == "" {
		return CertUnsigned
	}
	ts, err := strconv.ParseInt(tsStr, 10, 64)
	if err != nil {
		return CertStaleTime
	}
	if d := now.Sub(time.Unix(ts, 0)); d > deviceSigMaxSkew || d < -deviceSigMaxSkew {
		return CertStaleTime
	}
	sig, err := base64.StdEncoding.DecodeString(sigB64)
	if err != nil || len(sig) > 80 {
		return CertBadSig
	}
	// The tracker signs path?query. A proxy-style request line carries the absolute URL; use its path.
	uri := r.RequestURI
	if !strings.HasPrefix(uri, "/") && r.URL != nil {
		uri = r.URL.RequestURI()
	}
	digest := sha256.Sum256(DeviceSigPayload(r.Method, uri, tsStr))
	if !ecdsa.VerifyASN1(pub, digest[:], sig) {
		return CertBadSig
	}
	// ECDSA signatures are randomised, so a repeat of the same signature is a replay.
	if !h.rememberSig(sigB64, now) {
		return CertReplayed
	}
	return CertOK
}

func (h *DeviceCertHandler) rememberSig(sig string, now time.Time) bool {
	h.sigMu.Lock()
	defer h.sigMu.Unlock()
	if now.Sub(h.sigSwept) > time.Minute {
		for k, t := range h.sigSeen {
			if now.Sub(t) > 2*deviceSigMaxSkew {
				delete(h.sigSeen, k)
			}
		}
		h.sigSwept = now
	}
	if _, dup := h.sigSeen[sig]; dup {
		return false
	}
	h.sigSeen[sig] = now
	return true
}

// VerifyMachineRequest checks a machine-token request and records the outcome for the rollout
// report. It never refuses on its own; callers decide with DeviceCertMode().
func (h *DeviceCertHandler) VerifyMachineRequest(c echo.Context, machineUUID string) string {
	ctx := c.Request().Context()
	pub, certID, err := h.liveKey(ctx, machineUUID)
	if err != nil {
		log.Printf("[device-cert] key lookup for %s: %v", machineUUID, err)
		return CertNoCert
	}
	res := CertNoCert
	if pub != nil {
		res = h.checkSignature(c.Request(), pub, time.Now())
	}
	h.record(machineUUID, certID, res)
	return res
}

// record writes the latest result per PC, at most once per 10 minutes per PC and result.
func (h *DeviceCertHandler) record(machineUUID, certID, res string) {
	key := machineUUID + "|" + res
	now := time.Now()
	h.seenMu.Lock()
	if t, ok := h.seen[key]; ok && now.Sub(t) < deviceSeenEvery {
		h.seenMu.Unlock()
		return
	}
	h.seen[key] = now
	h.seenMu.Unlock()
	go func() {
		ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
		defer cancel()
		if res == CertOK && certID != "" {
			_, _ = h.pool.Exec(ctx, `UPDATE device_certs SET last_verified_at = NOW() WHERE id = $1::uuid`, certID)
		}
		_, _ = h.pool.Exec(ctx, `UPDATE machines SET cert_check = $2, cert_check_at = NOW() WHERE id = $1::uuid`, machineUUID, res)
	}()
}

// MachineAuthGate is called by MachineAuth after the token matched. It returns false (and has
// written the 401) when enforce mode refuses the request.
func (h *DeviceCertHandler) MachineAuthGate(c echo.Context, machineUUID string) (bool, error) {
	mode := DeviceCertMode()
	if mode == "off" {
		return true, nil
	}
	res := h.VerifyMachineRequest(c, machineUUID)
	c.Set("deviceCertResult", res)
	if res == CertOK || mode != "enforce" {
		return true, nil
	}
	// Enforce: a PC without a certificate may only enrol (and read the CA) — everything else waits.
	if res == CertNoCert && isEnrolPath(c.Request().URL.Path) {
		return true, nil
	}
	log.Printf("[device-cert] refused %s %s for PC %s: %s", c.Request().Method, c.Request().URL.Path, machineUUID, res)
	return false, apiErr(c, http.StatusUnauthorized, "Device certificate check failed ("+res+")")
}

func isEnrolPath(p string) bool {
	return strings.HasSuffix(p, "/machines/self/enroll-cert") || strings.HasSuffix(p, "/machines/self/device-ca") ||
		strings.HasSuffix(p, "/machines/self/device-cert")
}

// RegisterGate protects re-registration (token rotation) of a PC that holds a live certificate:
// the request must be signed by that certificate's key. Returns false when enforce mode refuses.
func (h *DeviceCertHandler) RegisterGate(c echo.Context, hardwareMachineID string) (bool, error) {
	mode := DeviceCertMode()
	if mode == "off" {
		return true, nil
	}
	var uuid string
	err := h.pool.QueryRow(c.Request().Context(), `SELECT id::text FROM machines WHERE machine_id = $1`, hardwareMachineID).Scan(&uuid)
	if err != nil {
		return true, nil // new PC (or lookup failed): nothing to protect yet
	}
	pub, _, err := h.liveKey(c.Request().Context(), uuid)
	if err != nil || pub == nil {
		return true, nil
	}
	res := h.checkSignature(c.Request(), pub, time.Now())
	if res == CertOK {
		return true, nil
	}
	log.Printf("[device-cert] re-registration of PC %s (%s) without its certificate key: %s (mode=%s)", uuid, hardwareMachineID, res, mode)
	if mode != "enforce" {
		return true, nil
	}
	return false, apiErr(c, http.StatusConflict,
		"This PC already has a device certificate. Revoke it on the PCs page before reinstalling on new hardware.")
}

// SelfStatus — GET /api/v1/machines/self/device-cert: the tracker checks whether it must enrol.
func (h *DeviceCertHandler) SelfStatus(c echo.Context) error {
	machineUUID, _ := c.Get("machineUuid").(string)
	var notAfter time.Time
	var revoked *time.Time
	err := h.pool.QueryRow(c.Request().Context(), `SELECT not_after, revoked_at FROM device_certs
		WHERE machine_uuid = $1::uuid AND cert_pem <> '' ORDER BY created_at DESC LIMIT 1`, machineUUID).Scan(&notAfter, &revoked)
	res, _ := c.Get("deviceCertResult").(string)
	if res == "" {
		res = h.VerifyMachineRequest(c, machineUUID)
	}
	out := map[string]any{"mode": DeviceCertMode(), "check": res, "enrolled": false}
	if err == nil {
		status := "active"
		switch {
		case revoked != nil:
			status = "revoked"
		case time.Now().After(notAfter):
			status = "expired"
		}
		out["enrolled"] = status == "active"
		out["status"] = status
		out["notAfter"] = notAfter
	}
	return c.JSON(http.StatusOK, out)
}

// Rollout — GET /api/v1/device-certs/rollout (admin): how far the fleet is, before switching to enforce.
func (h *DeviceCertHandler) Rollout(c echo.Context) error {
	if err := h.guard(c); err != nil {
		return err
	}
	ctx := c.Request().Context()
	type pcRow struct {
		Hostname string     `json:"hostname"`
		Check    string     `json:"check"`
		CheckAt  *time.Time `json:"checkAt"`
		LastSeen *time.Time `json:"lastSeenAt"`
	}
	rows, err := h.pool.Query(ctx, `SELECT m.hostname, COALESCE(m.cert_check, ''), m.cert_check_at, m.last_seen_at
		FROM machines m WHERE m.status = 'active' ORDER BY m.hostname`)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Could not read PCs")
	}
	defer rows.Close()
	counts := map[string]int{}
	var notReady []pcRow
	total := 0
	for rows.Next() {
		var p pcRow
		if err := rows.Scan(&p.Hostname, &p.Check, &p.CheckAt, &p.LastSeen); err != nil {
			continue
		}
		total++
		k := p.Check
		if k == "" {
			k = "not_seen"
		}
		counts[k]++
		if p.Check != CertOK {
			notReady = append(notReady, p)
		}
	}
	return c.JSON(http.StatusOK, map[string]any{
		"mode": DeviceCertMode(), "activePCs": total, "byResult": counts, "notReady": notReady,
	})
}
