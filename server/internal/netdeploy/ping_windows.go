//go:build windows

package netdeploy

import (
	"net/netip"
	"syscall"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"
)

var (
	iphlpapi            = windows.NewLazySystemDLL("iphlpapi.dll")
	procIcmpCreateFile  = iphlpapi.NewProc("IcmpCreateFile")
	procIcmpSendEcho    = iphlpapi.NewProc("IcmpSendEcho")
	procIcmpCloseHandle = iphlpapi.NewProc("IcmpCloseHandle")
)

// icmpEchoReply is ICMP_ECHO_REPLY (64-bit layout).
type icmpEchoReply struct {
	Address       uint32
	Status        uint32
	RoundTripTime uint32
	DataSize      uint16
	Reserved      uint16
	Data          uintptr
	Options       [8]byte
}

// ping sends one echo request through Windows' own ICMP API (no administrator rights needed).
func ping(ip netip.Addr, timeout time.Duration) (ms int, ok bool) {
	h, _, _ := procIcmpCreateFile.Call()
	if h == 0 || h == uintptr(syscall.InvalidHandle) {
		return -1, false
	}
	defer procIcmpCloseHandle.Call(h)

	b := ip.As4()
	// IPAddr is the four address bytes in memory order.
	dest := *(*uint32)(unsafe.Pointer(&b[0]))
	payload := []byte("alpha-scan")
	reply := make([]byte, int(unsafe.Sizeof(icmpEchoReply{}))+len(payload)+8)

	n, _, _ := procIcmpSendEcho.Call(
		h,
		uintptr(dest),
		uintptr(unsafe.Pointer(&payload[0])),
		uintptr(len(payload)),
		0,
		uintptr(unsafe.Pointer(&reply[0])),
		uintptr(len(reply)),
		uintptr(timeout.Milliseconds()),
	)
	if n == 0 {
		return -1, false
	}
	r := (*icmpEchoReply)(unsafe.Pointer(&reply[0]))
	if r.Status != 0 { // IP_SUCCESS
		return -1, false
	}
	return int(r.RoundTripTime), true
}
