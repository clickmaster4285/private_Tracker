package jobs

import (
	"crypto/sha256"
	"crypto/subtle"
	"crypto/tls"
	"crypto/x509"
	"encoding/hex"
	"errors"
	"fmt"
	"net/http"
	"time"
)

// newCIISHTTPClient builds the client for calls to CIIS. CIIS serves HTTPS with a
// self-signed certificate that has no host name or address in it, so the normal check
// cannot pass. With a pin, the connection is accepted only when the server presents
// exactly that certificate; with no pin, normal certificate checking applies.
func newCIISHTTPClient(certSHA256 string) *http.Client {
	client := &http.Client{Timeout: 30 * time.Second}
	if certSHA256 == "" {
		return client
	}
	want, err := hex.DecodeString(certSHA256)
	if err != nil || len(want) != sha256.Size {
		// A bad pin must never mean "accept anything": every HTTPS call fails.
		want = nil
	}
	tr := http.DefaultTransport.(*http.Transport).Clone()
	tr.TLSClientConfig = &tls.Config{
		MinVersion:         tls.VersionTLS12,
		InsecureSkipVerify: true, // replaced by the pin check below
		VerifyPeerCertificate: func(rawCerts [][]byte, _ [][]*x509.Certificate) error {
			return verifyCIISPin(rawCerts, want)
		},
	}
	client.Transport = tr
	return client
}

func verifyCIISPin(rawCerts [][]byte, want []byte) error {
	if want == nil {
		return errors.New("CIIS_TLS_CERT_SHA256 is not a valid SHA-256 (64 hex characters)")
	}
	if len(rawCerts) == 0 {
		return errors.New("CIIS sent no certificate")
	}
	got := sha256.Sum256(rawCerts[0])
	if subtle.ConstantTimeCompare(got[:], want) != 1 {
		return fmt.Errorf("CIIS certificate changed (SHA-256 %s): update CIIS_TLS_CERT_SHA256 if CIIS replaced its certificate", hex.EncodeToString(got[:]))
	}
	return nil
}
