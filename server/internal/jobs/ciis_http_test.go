package jobs

import (
	"crypto/sha256"
	"testing"
)

func TestVerifyCIISPin(t *testing.T) {
	cert := []byte("certificate bytes")
	sum := sha256.Sum256(cert)
	if err := verifyCIISPin([][]byte{cert}, sum[:]); err != nil {
		t.Fatalf("matching certificate refused: %v", err)
	}
	if err := verifyCIISPin([][]byte{[]byte("other")}, sum[:]); err == nil {
		t.Fatal("different certificate accepted")
	}
	if err := verifyCIISPin(nil, sum[:]); err == nil {
		t.Fatal("no certificate accepted")
	}
	if err := verifyCIISPin([][]byte{cert}, nil); err == nil {
		t.Fatal("invalid pin accepted")
	}
}
