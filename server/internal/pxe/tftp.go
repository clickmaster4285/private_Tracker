package pxe

import (
	"bytes"
	"context"
	"encoding/binary"
	"errors"
	"io"
	"log"
	"net"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"time"
)

const (
	tftpRRQ   = 1
	tftpDATA  = 3
	tftpACK   = 4
	tftpERROR = 5
	tftpOACK  = 6
)

// TFTP serves files read-only (RFC 1350 + blksize / tsize / windowsize options).
//
//   - Allowed names (iPXE programs) come from Dir.
//   - Any file under Root (Microsoft's signed boot manager, BCD, fonts, boot.wim) is served too;
//     paths are cleaned and can never leave Root.
//
// Files are read with ReadAt, so a 600 MB boot.wim to many PCs at once does not load into memory.
type TFTP struct {
	BindIP  string
	Dir     string
	Root    string
	Allowed map[string]bool                        // lower-case file names served from Dir
	OnServe func(remote *net.UDPAddr, file string) // called when a transfer starts
	// OnProgress (optional) reports a transfer that has delivered data: about once a second
	// while it runs (state "running"), then once with "done" or "stopped" (client went silent
	// or aborted part-way). Transfers that end before the first block (size probes) are not reported.
	OnProgress func(remote *net.UDPAddr, file string, sent, total int64, state string)
}

func (t *TFTP) Run(ctx context.Context) error {
	conn, err := net.ListenUDP("udp4", &net.UDPAddr{IP: net.ParseIP(t.BindIP), Port: 69})
	if err != nil {
		return err
	}
	go func() {
		<-ctx.Done()
		conn.Close()
	}()
	buf := make([]byte, 1500)
	for {
		n, from, err := conn.ReadFromUDP(buf)
		if err != nil {
			if ctx.Err() != nil {
				return nil
			}
			time.Sleep(50 * time.Millisecond)
			continue
		}
		if n < 4 || binary.BigEndian.Uint16(buf[:2]) != tftpRRQ {
			continue
		}
		req := make([]byte, n-2)
		copy(req, buf[2:n])
		go t.transfer(ctx, from, req)
	}
}

func tftpErr(conn *net.UDPConn, to *net.UDPAddr, code uint16, msg string) {
	b := make([]byte, 4, 4+len(msg)+1)
	binary.BigEndian.PutUint16(b[0:], tftpERROR)
	binary.BigEndian.PutUint16(b[2:], code)
	b = append(b, msg...)
	b = append(b, 0)
	conn.WriteToUDP(b, to)
}

// resolve maps a requested name to a file on disk, or "".
func (t *TFTP) resolve(req string) string {
	clean := strings.Trim(strings.ReplaceAll(req, "\\", "/"), "/")
	if clean == "" {
		return ""
	}
	if !strings.Contains(clean, "/") && t.Allowed[strings.ToLower(clean)] && t.Dir != "" {
		if p := filepath.Join(t.Dir, strings.ToLower(clean)); fileExists(p) {
			return p
		}
	}
	if t.Root == "" {
		return ""
	}
	parts := strings.Split(clean, "/")
	for _, part := range parts {
		if part == "" || part == "." || part == ".." || strings.ContainsAny(part, ":") {
			return ""
		}
	}
	p := filepath.Join(append([]string{t.Root}, parts...)...)
	rel, err := filepath.Rel(t.Root, p)
	if err != nil || strings.HasPrefix(rel, "..") {
		return ""
	}
	if fileExists(p) {
		return p
	}
	return ""
}

func fileExists(p string) bool {
	st, err := os.Stat(p)
	return err == nil && !st.IsDir()
}

func (t *TFTP) transfer(ctx context.Context, to *net.UDPAddr, req []byte) {
	fields := bytes.Split(req, []byte{0})
	if len(fields) < 2 {
		return
	}
	conn, err := net.ListenUDP("udp4", &net.UDPAddr{IP: net.ParseIP(t.BindIP), Port: 0})
	if err != nil {
		return
	}
	defer conn.Close()

	name := string(fields[0])
	path := t.resolve(name)
	if path == "" {
		tftpErr(conn, to, 1, "file not found")
		return
	}
	f, err := os.Open(path)
	if err != nil {
		tftpErr(conn, to, 1, "file not found")
		return
	}
	defer f.Close()
	st, err := f.Stat()
	if err != nil {
		return
	}
	size := st.Size()
	if t.OnServe != nil {
		t.OnServe(to, name)
	}

	blk, window := 512, 1
	var oack []byte
	for i := 2; i+1 < len(fields); i += 2 {
		opt := strings.ToLower(string(fields[i]))
		val := string(fields[i+1])
		switch opt {
		case "blksize":
			if v, err := strconv.Atoi(val); err == nil && v >= 8 {
				if v > 1468 {
					v = 1468 // fits one Ethernet frame
				}
				blk = v
				oack = append(oack, "blksize\x00"+strconv.Itoa(v)+"\x00"...)
			}
		case "tsize":
			oack = append(oack, "tsize\x00"+strconv.FormatInt(size, 10)+"\x00"...)
		case "windowsize":
			if v, err := strconv.Atoi(val); err == nil && v >= 1 {
				if v > 64 {
					v = 64
				}
				window = v
				oack = append(oack, "windowsize\x00"+strconv.Itoa(v)+"\x00"...)
			}
		}
	}

	ackBuf := make([]byte, 516)
	// readAck waits for an ACK from the client; returns the block number, or ok=false on timeout.
	readAck := func(deadline time.Time) (uint16, bool, error) {
		for {
			conn.SetReadDeadline(deadline)
			n, from, err := conn.ReadFromUDP(ackBuf)
			if err != nil {
				var ne net.Error
				if errors.As(err, &ne) && ne.Timeout() {
					return 0, false, nil
				}
				return 0, false, err
			}
			if !from.IP.Equal(to.IP) || from.Port != to.Port || n < 4 {
				continue
			}
			switch binary.BigEndian.Uint16(ackBuf[:2]) {
			case tftpERROR:
				return 0, false, io.EOF
			case tftpACK:
				return binary.BigEndian.Uint16(ackBuf[2:4]), true, nil
			}
		}
	}

	if len(oack) > 0 {
		pkt := append([]byte{0, tftpOACK}, oack...)
		acked := false
		for try := 0; try < 6 && !acked; try++ {
			if _, err := conn.WriteToUDP(pkt, to); err != nil {
				return
			}
			deadline := time.Now().Add(2 * time.Second)
			for {
				b, ok, err := readAck(deadline)
				if err != nil {
					return // client aborted (normal for a tsize probe)
				}
				if !ok {
					break
				}
				if b == 0 {
					acked = true
					break
				}
			}
		}
		if !acked {
			return
		}
	}

	// Blocks are numbered from 1; seq is the 0-based block index (block number = uint16(seq+1)).
	total := size/int64(blk) + 1 // the last block is shorter than blk (may be empty)
	data := make([]byte, 4+blk)
	sendBlock := func(seq int64) error {
		off := seq * int64(blk)
		n := 0
		if off < size {
			var err error
			n, err = f.ReadAt(data[4:4+blk], off)
			if err != nil && err != io.EOF {
				return err
			}
		}
		binary.BigEndian.PutUint16(data[0:], tftpDATA)
		binary.BigEndian.PutUint16(data[2:], uint16(seq+1))
		_, err := conn.WriteToUDP(data[:4+n], to)
		return err
	}

	base := int64(0) // first block not yet acknowledged
	retries := 0
	sentBytes := func() int64 {
		if b := base * int64(blk); b < size {
			return b
		}
		return size
	}
	lastReport := time.Time{}
	if t.OnProgress != nil {
		defer func() {
			if base == 0 {
				return // size probe / never started
			}
			state := "stopped"
			if base >= total {
				state = "done"
			}
			t.OnProgress(to, name, sentBytes(), size, state)
		}()
	}
	for base < total {
		if t.OnProgress != nil && base > 0 && time.Since(lastReport) >= time.Second {
			lastReport = time.Now()
			t.OnProgress(to, name, sentBytes(), size, "running")
		}
		if ctx.Err() != nil {
			return
		}
		end := base + int64(window)
		if end > total {
			end = total
		}
		for seq := base; seq < end; seq++ {
			if err := sendBlock(seq); err != nil {
				return
			}
		}
		deadline := time.Now().Add(2 * time.Second)
		progressed := false
		for !progressed {
			b, ok, err := readAck(deadline)
			if err != nil {
				return
			}
			if !ok {
				break // timeout: resend the window
			}
			// Which block in the current window does this ACK confirm?
			for seq := end - 1; seq >= base; seq-- {
				if uint16(seq+1) == b {
					base = seq + 1
					progressed = true
					break
				}
			}
		}
		if progressed {
			retries = 0
		} else if retries++; retries > 30 {
			// ~60 s of silence (2 s per try). 8 tries (~18 s) dropped a 630 MB boot.wim
			// three-quarters through on a lab PC that paused briefly.
			log.Printf("[pxe] tftp: %s to %s timed out at block %d", name, to, base)
			return
		}
	}
}

// WakeOnLAN sends a magic packet for mac (12 hex digits) to the LAN broadcast addresses.
func WakeOnLAN(bindIP string, mac []byte) error {
	if len(mac) != 6 {
		return errors.New("bad MAC")
	}
	pkt := bytes.Repeat([]byte{0xff}, 6)
	for i := 0; i < 16; i++ {
		pkt = append(pkt, mac...)
	}
	conn, err := net.ListenUDP("udp4", &net.UDPAddr{IP: net.ParseIP(bindIP), Port: 0})
	if err != nil {
		return err
	}
	defer conn.Close()
	targets := []net.IP{net.IPv4bcast}
	if ip := net.ParseIP(bindIP).To4(); ip != nil {
		targets = append(targets, net.IPv4(ip[0], ip[1], ip[2], 255)) // assumes a /24 office LAN
	}
	var lastErr error
	for _, dst := range targets {
		for _, port := range []int{9, 7} {
			if _, err := conn.WriteToUDP(pkt, &net.UDPAddr{IP: dst, Port: port}); err != nil {
				lastErr = err
			}
		}
	}
	return lastErr
}
