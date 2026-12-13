//go:build linux

package pxe

import (
	"context"
	"fmt"
	"net"
	"syscall"

	"golang.org/x/sys/unix"
)

// listenDHCP opens a proxyDHCP port on Linux.
//
// A PXE client has no IP yet, so it broadcasts to 255.255.255.255:67. Linux does not deliver
// such broadcasts to a socket bound to a unicast address (Windows does), so the socket binds the
// wildcard address instead and is pinned to the interface that owns serverIP (SO_BINDTODEVICE) —
// that also lets replies to 255.255.255.255 leave through that interface on a server without a
// default route.
//
// SO_REUSEADDR (without SO_REUSEPORT) lets dnsmasq on the same machine share port 67 and still
// deliver every broadcast to BOTH sockets. SO_REUSEPORT must not be set: the kernel then
// load-balances each datagram to only one of the two listeners, so Alpha never sees most
// PXEClient discovers (dnsmasq gets the IP lease; the PC never gets a boot file / never
// appears on OS Deployment).
func listenDHCP(ctx context.Context, serverIP net.IP, port int) (*net.UDPConn, error) {
	ifName := interfaceFor(serverIP)
	lc := net.ListenConfig{Control: func(_, _ string, c syscall.RawConn) error {
		var serr error
		if err := c.Control(func(fd uintptr) {
			if serr = unix.SetsockoptInt(int(fd), unix.SOL_SOCKET, unix.SO_REUSEADDR, 1); serr != nil {
				return
			}
			if serr = unix.SetsockoptInt(int(fd), unix.SOL_SOCKET, unix.SO_BROADCAST, 1); serr != nil {
				return
			}
			if ifName != "" {
				serr = unix.BindToDevice(int(fd), ifName)
			}
		}); err != nil {
			return err
		}
		return serr
	}}
	pc, err := lc.ListenPacket(ctx, "udp4", fmt.Sprintf("0.0.0.0:%d", port))
	if err != nil {
		return nil, err
	}
	return pc.(*net.UDPConn), nil
}

// interfaceFor returns the name of the interface that holds ip, or "".
func interfaceFor(ip net.IP) string {
	ifs, err := net.Interfaces()
	if err != nil {
		return ""
	}
	for _, ifc := range ifs {
		addrs, err := ifc.Addrs()
		if err != nil {
			continue
		}
		for _, a := range addrs {
			if n, ok := a.(*net.IPNet); ok && n.IP.Equal(ip) {
				return ifc.Name
			}
		}
	}
	return ""
}
