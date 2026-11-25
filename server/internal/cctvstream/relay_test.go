package cctvstream

import (
	"bufio"
	"context"
	"encoding/base64"
	"fmt"
	"net"
	"net/textproto"
	"strings"
	"testing"
	"time"

	"github.com/pion/rtp"
	"github.com/pion/webrtc/v4"
)

var (
	testSPS = []byte{0x67, 0x42, 0xe0, 0x1f, 0xda, 0x01}
	testPPS = []byte{0x68, 0xce, 0x3c, 0x80}
)

// fakeCamera speaks just enough RTSP (DESCRIBE/SETUP/PLAY) and then streams one IDR NAL
// per 40 ms over interleaved channel 0. SPS/PPS exist only in the SDP.
func fakeCamera(t *testing.T, codec string) string {
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { ln.Close() })
	sdp := fmt.Sprintf("v=0\r\ns=x\r\nt=0 0\r\nm=video 0 RTP/AVP 96\r\na=rtpmap:96 %s/90000\r\n"+
		"a=fmtp:96 packetization-mode=1;sprop-parameter-sets=%s,%s\r\na=control:trackID=1\r\n",
		codec, base64.StdEncoding.EncodeToString(testSPS), base64.StdEncoding.EncodeToString(testPPS))
	go func() {
		for {
			conn, err := ln.Accept()
			if err != nil {
				return
			}
			go func(conn net.Conn) {
				defer conn.Close()
				tp := textproto.NewReader(bufio.NewReader(conn))
				for {
					line, err := tp.ReadLine()
					if err != nil {
						return
					}
					hdr, _ := tp.ReadMIMEHeader()
					method := strings.Fields(line)[0]
					seq := hdr.Get("Cseq")
					switch method {
					case "DESCRIBE":
						fmt.Fprintf(conn, "RTSP/1.0 200 OK\r\nCSeq: %s\r\nContent-Base: rtsp://%s/live/\r\nContent-Length: %d\r\n\r\n%s", seq, ln.Addr(), len(sdp), sdp)
					case "SETUP":
						fmt.Fprintf(conn, "RTSP/1.0 200 OK\r\nCSeq: %s\r\nSession: 1234;timeout=60\r\nTransport: RTP/AVP/TCP;interleaved=0-1\r\n\r\n", seq)
					case "PLAY":
						fmt.Fprintf(conn, "RTSP/1.0 200 OK\r\nCSeq: %s\r\nSession: 1234\r\n\r\n", seq)
						for i := 0; ; i++ {
							p := rtp.Packet{Header: rtp.Header{Version: 2, PayloadType: 96, SequenceNumber: uint16(500 + i), Timestamp: uint32(i * 3600), Marker: true, SSRC: 7},
								Payload: []byte{0x65, 0x88, 0x84, byte(i)}}
							raw, _ := p.Marshal()
							frame := append([]byte{'$', 0, byte(len(raw) >> 8), byte(len(raw))}, raw...)
							if _, err := conn.Write(frame); err != nil {
								return
							}
							time.Sleep(40 * time.Millisecond)
						}
					default:
						fmt.Fprintf(conn, "RTSP/1.0 200 OK\r\nCSeq: %s\r\n\r\n", seq)
					}
				}
			}(conn)
		}
	}()
	return "rtsp://" + ln.Addr().String() + "/live"
}

func newAPI(t *testing.T) *webrtc.API {
	m := &webrtc.MediaEngine{}
	if err := m.RegisterDefaultCodecs(); err != nil {
		t.Fatal(err)
	}
	return webrtc.NewAPI(webrtc.WithMediaEngine(m))
}

func TestRelayDeliversH264WithParameterSets(t *testing.T) {
	camURL := fakeCamera(t, "H264")
	api := newAPI(t)
	mgr := NewManager(Config{ProbeTimeout: 2 * time.Second, IdleStop: 100 * time.Millisecond},
		func(ctx context.Context, id int64) (Target, error) { return Target{URL: camURL}, nil },
		func() (*webrtc.PeerConnection, error) { return api.NewPeerConnection(webrtc.Configuration{}) })
	defer mgr.Shutdown()

	browser, err := api.NewPeerConnection(webrtc.Configuration{})
	if err != nil {
		t.Fatal(err)
	}
	defer browser.Close()
	if _, err := browser.AddTransceiverFromKind(webrtc.RTPCodecTypeVideo, webrtc.RTPTransceiverInit{Direction: webrtc.RTPTransceiverDirectionRecvonly}); err != nil {
		t.Fatal(err)
	}
	nals := make(chan byte, 64)
	browser.OnTrack(func(tr *webrtc.TrackRemote, _ *webrtc.RTPReceiver) {
		if !strings.EqualFold(tr.Codec().MimeType, webrtc.MimeTypeH264) {
			t.Errorf("codec %s", tr.Codec().MimeType)
		}
		for {
			p, _, err := tr.ReadRTP()
			if err != nil {
				return
			}
			select {
			case nals <- p.Payload[0] & 0x1F:
			default:
			}
		}
	})
	offer, _ := browser.CreateOffer(nil)
	gathered := webrtc.GatheringCompletePromise(browser)
	_ = browser.SetLocalDescription(offer)
	<-gathered

	sid, answer, err := mgr.Watch(context.Background(), 1, browser.LocalDescription().SDP)
	if err != nil {
		t.Fatalf("watch: %v", err)
	}
	if err := browser.SetRemoteDescription(webrtc.SessionDescription{Type: webrtc.SDPTypeAnswer, SDP: answer}); err != nil {
		t.Fatal(err)
	}

	// Expect SPS (7), PPS (8), IDR (5) in that order at the start of a keyframe.
	var seen []byte
	timeout := time.After(10 * time.Second)
	for len(seen) < 6 {
		select {
		case n := <-nals:
			seen = append(seen, n)
		case <-timeout:
			t.Fatalf("no video reached the viewer; got NAL types %v", seen)
		}
	}
	ok := false
	for i := 0; i+2 < len(seen); i++ {
		if seen[i] == 7 && seen[i+1] == 8 && seen[i+2] == 5 {
			ok = true
		}
	}
	if !ok {
		t.Fatalf("SPS/PPS were not injected before the IDR: %v", seen)
	}

	mgr.Close(sid)
	time.Sleep(300 * time.Millisecond)
	mgr.mu.Lock()
	left := len(mgr.relays)
	mgr.mu.Unlock()
	if left != 0 {
		t.Fatalf("relay should stop after the last viewer left, %d still running", left)
	}
}

func TestRelayRejectsH265(t *testing.T) {
	camURL := fakeCamera(t, "H265")
	api := newAPI(t)
	mgr := NewManager(Config{ProbeTimeout: 2 * time.Second},
		func(ctx context.Context, id int64) (Target, error) { return Target{URL: camURL}, nil },
		func() (*webrtc.PeerConnection, error) { return api.NewPeerConnection(webrtc.Configuration{}) })
	defer mgr.Shutdown()
	_, _, err := mgr.Watch(context.Background(), 1, "v=0")
	if err == nil || !strings.Contains(err.Error(), "H265") {
		t.Fatalf("expected an H265 error, got %v", err)
	}
	mgr.mu.Lock()
	defer mgr.mu.Unlock()
	if len(mgr.relays) != 0 {
		t.Fatal("failed relay should be dropped so the next viewer retries")
	}
}
