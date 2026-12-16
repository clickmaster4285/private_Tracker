package handlers

// Per-PC client certificates (device identity).
//
// The server owns a small "Alpha Device CA". Each tracker generates a keypair on the PC (the
// private key never leaves it), sends a CSR, and gets back a certificate bound to its machine id.
// Later, nginx verifies that certificate on every connection so a rogue device cannot pose as a
// seat. This file issues, lists and revokes certificates; enforcement (DEVICE_MTLS_MODE=enforce)
// is turned on only once every live PC has enrolled.
//
//	POST /api/v1/machines/self/enroll-cert   (machine token)  {csr} → signed certificate + CA
//	GET  /api/v1/machines/self/device-ca     (machine token)        → the CA certificate (PEM)
//	GET  /api/v1/device-ca/cert              (JWT)                   → the CA certificate, for nginx
//	GET  /api/v1/machines/:id/cert           (JWT)                   → the PC's current cert info
//	POST /api/v1/machines/:id/revoke-cert    (JWT)                   → revoke the PC's certificate

import (
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/sha256"
	"crypto/x509"
	"crypto/x509/pkix"
	"encoding/hex"
	"encoding/pem"
	"fmt"
	"math/big"
	"net/http"
	"strings"
	"sync"
	"time"

	"github.com/alpha-ai-tracker/server/internal/facecrypto"
	"github.com/alpha-ai-tracker/server/internal/services"
	"github.com/jackc/pgx/v5"
	"github.com/jackc/pgx/v5/pgxpool"
	"github.com/labstack/echo/v4"
)

const deviceCertPermission = "device-specs" // issuing/revoking a PC cert sits with the PCs module

// Certificate lifetimes.
const (
	deviceCAValidYears   = 10
	deviceCertValidYears = 2
)

type DeviceCertHandler struct {
	pool    *pgxpool.Pool
	sealKey []byte
	access  *services.AccessChecker

	mu     sync.Mutex
	caCert *x509.Certificate
	caKey  *ecdsa.PrivateKey
	caPEM  string

	// Signature checks (device_cert_verify.go).
	keyMu    sync.Mutex
	keys     map[string]cachedDeviceKey // machine UUID -> live cert public key
	sigMu    sync.Mutex
	sigSeen  map[string]time.Time // recent signatures (replay guard)
	sigSwept time.Time
	seenMu   sync.Mutex
	seen     map[string]time.Time // throttle for recording results
}

func NewDeviceCertHandler(pool *pgxpool.Pool, credentialKey string, access *services.AccessChecker) (*DeviceCertHandler, error) {
	key, err := facecrypto.KeyFromSecret(credentialKey)
	if err != nil {
		return nil, fmt.Errorf("device cert key: %w", err)
	}
	return &DeviceCertHandler{pool: pool, sealKey: key, access: access,
		keys: map[string]cachedDeviceKey{}, sigSeen: map[string]time.Time{}, seen: map[string]time.Time{}}, nil
}

func (h *DeviceCertHandler) guard(c echo.Context) error {
	userID, _ := c.Get("user_id").(string)
	if h.access == nil {
		return apiErr(c, http.StatusInternalServerError, "Access check not configured")
	}
	_, _, ok, err := h.access.Check(c.Request().Context(), userID, deviceCertPermission)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Access check failed")
	}
	if !ok {
		return apiErr(c, http.StatusForbidden, "You do not have access to PC certificates")
	}
	return nil
}

// ─── CA (load once, generate on first use) ───────────────────────────────────

func (h *DeviceCertHandler) ensureCA(c echo.Context) (*x509.Certificate, *ecdsa.PrivateKey, string, error) {
	h.mu.Lock()
	defer h.mu.Unlock()
	if h.caCert != nil {
		return h.caCert, h.caKey, h.caPEM, nil
	}
	ctx := c.Request().Context()

	var certPEM string
	var keyCT, keyNonce []byte
	err := h.pool.QueryRow(ctx, `SELECT cert_pem, key_ct, key_nonce FROM device_ca WHERE id = 1`).Scan(&certPEM, &keyCT, &keyNonce)
	if err == nil {
		keyPEM, derr := facecrypto.Decrypt(h.sealKey, keyCT, keyNonce)
		if derr != nil {
			return nil, nil, "", derr
		}
		cert, key, perr := parseCA(certPEM, string(keyPEM))
		if perr != nil {
			return nil, nil, "", perr
		}
		h.caCert, h.caKey, h.caPEM = cert, key, certPEM
		return cert, key, certPEM, nil
	}
	if err != pgx.ErrNoRows {
		return nil, nil, "", err
	}

	// First run: create the Alpha Device CA.
	cert, key, cPEM, kPEM, gerr := generateCA()
	if gerr != nil {
		return nil, nil, "", gerr
	}
	ct, nonce, serr := facecrypto.Encrypt(h.sealKey, []byte(kPEM))
	if serr != nil {
		return nil, nil, "", serr
	}
	if _, err := h.pool.Exec(ctx, `INSERT INTO device_ca (id, cert_pem, key_ct, key_nonce) VALUES (1, $1, $2, $3)
		ON CONFLICT (id) DO NOTHING`, cPEM, ct, nonce); err != nil {
		return nil, nil, "", err
	}
	// Re-read in case another request won the insert race.
	if err := h.pool.QueryRow(ctx, `SELECT cert_pem, key_ct, key_nonce FROM device_ca WHERE id = 1`).Scan(&certPEM, &keyCT, &keyNonce); err == nil {
		if keyPEM, derr := facecrypto.Decrypt(h.sealKey, keyCT, keyNonce); derr == nil {
			if rc, rk, perr := parseCA(certPEM, string(keyPEM)); perr == nil {
				h.caCert, h.caKey, h.caPEM = rc, rk, certPEM
				return rc, rk, certPEM, nil
			}
		}
	}
	h.caCert, h.caKey, h.caPEM = cert, key, cPEM
	return cert, key, cPEM, nil
}

func generateCA() (*x509.Certificate, *ecdsa.PrivateKey, string, string, error) {
	key, err := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	if err != nil {
		return nil, nil, "", "", err
	}
	now := time.Now()
	tmpl := &x509.Certificate{
		SerialNumber:          randomSerial(),
		Subject:               pkix.Name{CommonName: "Alpha Device CA", Organization: []string{"CIIS Alpha"}},
		NotBefore:             now.Add(-time.Hour),
		NotAfter:              now.AddDate(deviceCAValidYears, 0, 0),
		IsCA:                  true,
		BasicConstraintsValid: true,
		KeyUsage:              x509.KeyUsageCertSign | x509.KeyUsageCRLSign,
		MaxPathLenZero:        true,
	}
	der, err := x509.CreateCertificate(rand.Reader, tmpl, tmpl, &key.PublicKey, key)
	if err != nil {
		return nil, nil, "", "", err
	}
	cert, err := x509.ParseCertificate(der)
	if err != nil {
		return nil, nil, "", "", err
	}
	certPEM := string(pem.EncodeToMemory(&pem.Block{Type: "CERTIFICATE", Bytes: der}))
	keyDER, err := x509.MarshalECPrivateKey(key)
	if err != nil {
		return nil, nil, "", "", err
	}
	keyPEM := string(pem.EncodeToMemory(&pem.Block{Type: "EC PRIVATE KEY", Bytes: keyDER}))
	return cert, key, certPEM, keyPEM, nil
}

func parseCA(certPEM, keyPEM string) (*x509.Certificate, *ecdsa.PrivateKey, error) {
	cb, _ := pem.Decode([]byte(certPEM))
	kb, _ := pem.Decode([]byte(keyPEM))
	if cb == nil || kb == nil {
		return nil, nil, echoErr("bad CA PEM")
	}
	cert, err := x509.ParseCertificate(cb.Bytes)
	if err != nil {
		return nil, nil, err
	}
	key, err := x509.ParseECPrivateKey(kb.Bytes)
	if err != nil {
		return nil, nil, err
	}
	return cert, key, nil
}

func echoErr(msg string) error { return &simpleErr{msg} }

type simpleErr struct{ s string }

func (e *simpleErr) Error() string { return e.s }

func randomSerial() *big.Int {
	limit := new(big.Int).Lsh(big.NewInt(1), 128)
	n, err := rand.Int(rand.Reader, limit)
	if err != nil {
		return big.NewInt(time.Now().UnixNano())
	}
	return n
}

// ─── enrolment (machine token) ───────────────────────────────────────────────

func (h *DeviceCertHandler) Enroll(c echo.Context) error {
	machineUUID, _ := c.Get("machineUuid").(string)
	if machineUUID == "" {
		return apiErr(c, http.StatusUnauthorized, "Unknown machine")
	}
	var body struct {
		CSR string `json:"csr"`
	}
	if err := c.Bind(&body); err != nil {
		return apiErr(c, http.StatusBadRequest, "Could not read the request")
	}
	blk, _ := pem.Decode([]byte(strings.TrimSpace(body.CSR)))
	if blk == nil {
		return apiErr(c, http.StatusBadRequest, "A certificate request (CSR) in PEM form is required")
	}
	csr, err := x509.ParseCertificateRequest(blk.Bytes)
	if err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid CSR")
	}
	if err := csr.CheckSignature(); err != nil {
		return apiErr(c, http.StatusBadRequest, "The CSR signature does not verify")
	}
	if pk, ok := csr.PublicKey.(*ecdsa.PublicKey); !ok || pk.Curve != elliptic.P256() {
		return apiErr(c, http.StatusBadRequest, "The CSR key must be ECDSA P-256")
	}
	// A PC that already holds a live certificate may only replace it with a request signed by that
	// certificate's key; otherwise a copied machine token could swap in an attacker's key.
	// (A PC that lost its key — new disk, re-imaged — needs its certificate revoked on the PCs page.)
	if pub, _, kerr := h.liveKey(c.Request().Context(), machineUUID); kerr == nil && pub != nil {
		if res, _ := c.Get("deviceCertResult").(string); res != CertOK {
			return apiErr(c, http.StatusConflict,
				"This PC already has a device certificate and this request is not signed by its key ("+res+"). Revoke the certificate on the PCs page to enrol again.")
		}
	}

	caCert, caKey, caPEM, err := h.ensureCA(c)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Device CA not available")
	}

	now := time.Now()
	serial := randomSerial()
	tmpl := &x509.Certificate{
		SerialNumber: serial,
		Subject:      pkix.Name{CommonName: machineUUID, Organization: []string{"CIIS Alpha Device"}},
		NotBefore:    now.Add(-time.Hour),
		NotAfter:     now.AddDate(deviceCertValidYears, 0, 0),
		KeyUsage:     x509.KeyUsageDigitalSignature,
		ExtKeyUsage:  []x509.ExtKeyUsage{x509.ExtKeyUsageClientAuth},
	}
	der, err := x509.CreateCertificate(rand.Reader, tmpl, caCert, csr.PublicKey, caKey)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Could not sign the certificate")
	}
	certPEM := string(pem.EncodeToMemory(&pem.Block{Type: "CERTIFICATE", Bytes: der}))
	sum := sha256.Sum256(der)
	fp := hex.EncodeToString(sum[:])

	ctx := c.Request().Context()
	// Supersede any earlier live cert for this PC, then record the new one.
	_, _ = h.pool.Exec(ctx, `UPDATE device_certs SET revoked_at = NOW(), revoked_by = 'superseded'
		WHERE machine_uuid = $1::uuid AND revoked_at IS NULL`, machineUUID)
	if _, err := h.pool.Exec(ctx, `INSERT INTO device_certs
		(machine_uuid, serial, fingerprint, subject, not_before, not_after, cert_pem)
		VALUES ($1::uuid, $2, $3, $4, $5, $6, $7)`,
		machineUUID, serial.Text(16), fp, machineUUID, tmpl.NotBefore, tmpl.NotAfter, certPEM); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Could not record the certificate")
	}
	h.forgetKey(machineUUID)

	return c.JSON(http.StatusOK, map[string]any{
		"certificate":   certPEM,
		"caCertificate": caPEM,
		"serial":        serial.Text(16),
		"fingerprint":   fp,
		"notAfter":      tmpl.NotAfter,
	})
}

// DeviceCA returns the CA certificate (PEM) to a PC (machine token).
func (h *DeviceCertHandler) DeviceCA(c echo.Context) error {
	_, _, caPEM, err := h.ensureCA(c)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Device CA not available")
	}
	return c.JSON(http.StatusOK, map[string]string{"caCertificate": caPEM})
}

// ─── admin ───────────────────────────────────────────────────────────────────

// CADownload serves the CA certificate as a .pem file for the nginx client-cert config.
func (h *DeviceCertHandler) CADownload(c echo.Context) error {
	if err := h.guard(c); err != nil {
		return err
	}
	_, _, caPEM, err := h.ensureCA(c)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Device CA not available")
	}
	c.Response().Header().Set("Content-Disposition", `attachment; filename="alpha-device-ca.pem"`)
	return c.Blob(http.StatusOK, "application/x-pem-file", []byte(caPEM))
}

// MachineCert returns the PC's current certificate state.
func (h *DeviceCertHandler) MachineCert(c echo.Context) error {
	if err := h.guard(c); err != nil {
		return err
	}
	id := c.Param("id")
	var serial, fp, subject string
	var notBefore, notAfter time.Time
	var revokedAt *time.Time
	err := h.pool.QueryRow(c.Request().Context(), `SELECT serial, fingerprint, subject, not_before, not_after, revoked_at
		FROM device_certs WHERE machine_uuid = $1::uuid ORDER BY created_at DESC LIMIT 1`, id).
		Scan(&serial, &fp, &subject, &notBefore, &notAfter, &revokedAt)
	if err == pgx.ErrNoRows {
		return c.JSON(http.StatusOK, map[string]any{"enrolled": false})
	}
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Could not read the certificate")
	}
	status := "active"
	switch {
	case revokedAt != nil:
		status = "revoked"
	case time.Now().After(notAfter):
		status = "expired"
	}
	return c.JSON(http.StatusOK, map[string]any{
		"enrolled": true, "serial": serial, "fingerprint": fp, "subject": subject,
		"notBefore": notBefore, "notAfter": notAfter, "status": status,
	})
}

// RevokeCert revokes the PC's live certificate (e.g. a stolen or re-imaged PC).
func (h *DeviceCertHandler) RevokeCert(c echo.Context) error {
	if err := h.guard(c); err != nil {
		return err
	}
	id := c.Param("id")
	by, _ := c.Get("user_id").(string)
	tag, err := h.pool.Exec(c.Request().Context(), `UPDATE device_certs SET revoked_at = NOW(), revoked_by = $2
		WHERE machine_uuid = $1::uuid AND revoked_at IS NULL`, id, by)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Could not revoke the certificate")
	}
	h.forgetKey(id)
	return c.JSON(http.StatusOK, map[string]any{"revoked": tag.RowsAffected()})
}
