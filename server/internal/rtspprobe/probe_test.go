package rtspprobe

import (
	"bufio"
	"context"
	"fmt"
	"net"
	"net/textproto"
	"strings"
	"testing"
	"time"
)

const testSDP = "v=0\r\no=- 0 0 IN IP4 127.0.0.1\r\ns=Media\r\nt=0 0\r\n" +
	"m=video 0 RTP/AVP 96\r\na=rtpmap:96 H265/90000\r\na=control:trackID=1\r\n" +
	"m=audio 0 RTP/AVP 8\r\na=control:trackID=2\r\n"

// fakeRTSP serves one connection: OPTIONS open, DESCRIBE behind Digest auth for admin/secret.
func fakeRTSP(t *testing.T, path string) string {
	t.Helper()
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { ln.Close() })
	go func() {
		for {
			conn, err := ln.Accept()
			if err != nil {
				return
			}
			go serve(conn, path)
		}
	}()
	return ln.Addr().String()
}

func serve(conn net.Conn, path string) {
	defer conn.Close()
	tp := textproto.NewReader(bufio.NewReader(conn))
	for {
		line, err := tp.ReadLine()
		if err != nil {
			return
		}
		hdr, _ := tp.ReadMIMEHeader()
		f := strings.Fields(line)
		method, uri, seq := f[0], f[1], hdr.Get("Cseq")
		reply := func(status string, extra string, body string) {
			fmt.Fprintf(conn, "RTSP/1.0 %s\r\nCSeq: %s\r\n%sContent-Length: %d\r\n\r\n%s", status, seq, extra, len(body), body)
		}
		if method == "OPTIONS" {
			reply("200 OK", "Public: OPTIONS, DESCRIBE\r\n", "")
			continue
		}
		auth := hdr.Get("Authorization")
		if !strings.HasPrefix(auth, "Digest ") {
			reply("401 Unauthorized", `WWW-Authenticate: Basic realm="cam"`+"\r\n"+`WWW-Authenticate: Digest realm="cam", nonce="abc123"`+"\r\n", "")
			continue
		}
		p := parseAuthParams(auth[len("Digest "):])
		want := md5hex(md5hex("admin:cam:secret") + ":abc123:" + md5hex("DESCRIBE:"+p["uri"]))
		if p["response"] != want {
			reply("401 Unauthorized", `WWW-Authenticate: Digest realm="cam", nonce="abc123"`+"\r\n", "")
			continue
		}
		if !strings.HasSuffix(uri, path) {
			reply("404 Not Found", "", "")
			continue
		}
		reply("200 OK", "Content-Type: application/sdp\r\n", testSDP)
	}
}

func TestProbeDigestOnline(t *testing.T) {
	addr := fakeRTSP(t, "/Streaming/Channels/101")
	res := Probe(context.Background(), "rtsp://"+addr+"/Streaming/Channels/101", "admin", "secret", 2*time.Second)
	if res.Status != StatusOnline || res.Codec != "H265" || res.AudioCodec != "PCMA" {
		t.Fatalf("got %+v", res)
	}
}

func TestProbeWrongPassword(t *testing.T) {
	addr := fakeRTSP(t, "/x")
	res := Probe(context.Background(), "rtsp://"+addr+"/x", "admin", "nope", 2*time.Second)
	if res.Status != StatusAuthFailed {
		t.Fatalf("got %+v", res)
	}
}

func TestProbeNoCredentials(t *testing.T) {
	addr := fakeRTSP(t, "/x")
	res := Probe(context.Background(), "rtsp://"+addr+"/x", "", "", 2*time.Second)
	if res.Status != StatusAuthFailed {
		t.Fatalf("got %+v", res)
	}
}

func TestProbeNotFound(t *testing.T) {
	addr := fakeRTSP(t, "/Streaming/Channels/101")
	res := Probe(context.Background(), "rtsp://"+addr+"/Streaming/Channels/901", "admin", "secret", 2*time.Second)
	if res.Status != StatusNotFound {
		t.Fatalf("got %+v", res)
	}
}

func TestProbeOffline(t *testing.T) {
	ln, _ := net.Listen("tcp", "127.0.0.1:0")
	addr := ln.Addr().String()
	ln.Close()
	res := Probe(context.Background(), "rtsp://"+addr+"/x", "", "", time.Second)
	if res.Status != StatusOffline {
		t.Fatalf("got %+v", res)
	}
}

func TestParseSDPH264(t *testing.T) {
	v, a := parseSDP("m=video 0 RTP/AVP 96\na=rtpmap:96 H264/90000\nm=audio 0 RTP/AVP 97\na=rtpmap:97 MPEG4-GENERIC/16000/1\n")
	if v != "H264" || a != "MPEG4-GENERIC" {
		t.Fatalf("got %q %q", v, a)
	}
}
