package handlers

import (
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/sha256"
	"crypto/x509"
	"crypto/x509/pkix"
	"encoding/base64"
	"encoding/pem"
	"net/http"
	"net/http/httptest"
	"strconv"
	"testing"
	"time"
)

// A request signed the way the tracker signs it verifies; a tampered path, a wrong key, an old
// timestamp and a replay do not.
func TestDeviceRequestSignature(t *testing.T) {
	h := &DeviceCertHandler{sigSeen: map[string]time.Time{}}
	key, _ := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	other, _ := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	now := time.Now()
	sign := func(k *ecdsa.PrivateKey, method, uri string, at time.Time) *http.Request {
		ts := strconv.FormatInt(at.Unix(), 10)
		d := sha256.Sum256(DeviceSigPayload(method, uri, ts))
		sig, _ := ecdsa.SignASN1(rand.Reader, k, d[:])
		r := httptest.NewRequest(method, uri, nil)
		r.Header.Set("X-Device-Time", ts)
		r.Header.Set("X-Device-Sig", base64.StdEncoding.EncodeToString(sig))
		return r
	}
	good := sign(key, "POST", "/api/v1/machines/self/sync?x=1", now)
	if got := h.checkSignature(good, &key.PublicKey, now); got != CertOK {
		t.Fatalf("valid signature: %s", got)
	}
	if got := h.checkSignature(good, &key.PublicKey, now); got != CertReplayed {
		t.Fatalf("replay: %s", got)
	}
	moved := sign(key, "POST", "/api/v1/machines/self/sync", now)
	moved.RequestURI = "/api/v1/machines/self/wait"
	if got := h.checkSignature(moved, &key.PublicKey, now); got != CertBadSig {
		t.Fatalf("tampered path: %s", got)
	}
	if got := h.checkSignature(sign(other, "GET", "/a", now), &key.PublicKey, now); got != CertBadSig {
		t.Fatalf("wrong key: %s", got)
	}
	if got := h.checkSignature(sign(key, "GET", "/a", now.Add(-10*time.Minute)), &key.PublicKey, now); got != CertStaleTime {
		t.Fatalf("old timestamp: %s", got)
	}
	if got := h.checkSignature(httptest.NewRequest("GET", "/a", nil), &key.PublicKey, now); got != CertUnsigned {
		t.Fatalf("unsigned: %s", got)
	}
}

// Full chain: generate the Alpha Device CA, sign a PC's CSR, verify the issued cert chains to it.
func TestDeviceCASignAndVerify(t *testing.T) {
	caCert, caKey, caPEM, caKeyPEM, err := generateCA()
	if err != nil {
		t.Fatal(err)
	}
	if !caCert.IsCA {
		t.Fatal("CA cert is not a CA")
	}
	// The CA round-trips through PEM (as it does through the DB).
	rc, rk, err := parseCA(caPEM, caKeyPEM)
	if err != nil || rc.Subject.CommonName != "Alpha Device CA" || rk.Curve != elliptic.P256() {
		t.Fatalf("CA PEM round-trip failed: %v", err)
	}

	// A PC makes a keypair + CSR.
	pcKey, _ := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	csrDER, err := x509.CreateCertificateRequest(rand.Reader, &x509.CertificateRequest{
		Subject: pkix.Name{CommonName: "pc-1"},
	}, pcKey)
	if err != nil {
		t.Fatal(err)
	}
	csr, err := x509.ParseCertificateRequest(csrDER)
	if err != nil || csr.CheckSignature() != nil {
		t.Fatalf("CSR invalid: %v", err)
	}

	// The server signs it, binding the cert to a machine id.
	now := time.Now()
	leafDER, err := x509.CreateCertificate(rand.Reader, &x509.Certificate{
		SerialNumber: randomSerial(),
		Subject:      pkix.Name{CommonName: "machine-uuid-123"},
		NotBefore:    now.Add(-time.Hour),
		NotAfter:     now.AddDate(deviceCertValidYears, 0, 0),
		KeyUsage:     x509.KeyUsageDigitalSignature,
		ExtKeyUsage:  []x509.ExtKeyUsage{x509.ExtKeyUsageClientAuth},
	}, caCert, csr.PublicKey, caKey)
	if err != nil {
		t.Fatal(err)
	}
	leaf, err := x509.ParseCertificate(leafDER)
	if err != nil {
		t.Fatal(err)
	}

	// nginx would do exactly this: verify the client cert against the CA for client-auth.
	pool := x509.NewCertPool()
	pool.AddCert(caCert)
	if _, err := leaf.Verify(x509.VerifyOptions{
		Roots:     pool,
		KeyUsages: []x509.ExtKeyUsage{x509.ExtKeyUsageClientAuth},
	}); err != nil {
		t.Fatalf("issued cert does not chain to the CA: %v", err)
	}
	if leaf.Subject.CommonName != "machine-uuid-123" {
		t.Fatalf("subject = %q", leaf.Subject.CommonName)
	}

	// A different, untrusted CA must NOT verify.
	otherCA, _, _, _, _ := generateCA()
	otherPool := x509.NewCertPool()
	otherPool.AddCert(otherCA)
	if _, err := leaf.Verify(x509.VerifyOptions{Roots: otherPool, KeyUsages: []x509.ExtKeyUsage{x509.ExtKeyUsageClientAuth}}); err == nil {
		t.Fatal("cert verified against the wrong CA")
	}

	// Sanity: the leaf PEM is parseable.
	if p, _ := pem.Decode(pem.EncodeToMemory(&pem.Block{Type: "CERTIFICATE", Bytes: leafDER})); p == nil {
		t.Fatal("leaf PEM not decodable")
	}
}
