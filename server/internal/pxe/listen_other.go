//go:build !linux

package pxe

import (
	"context"
	"net"
)

// listenDHCP opens a proxyDHCP port bound to serverIP (Windows delivers PXE broadcasts to it).
func listenDHCP(_ context.Context, serverIP net.IP, port int) (*net.UDPConn, error) {
	return net.ListenUDP("udp4", &net.UDPAddr{IP: serverIP, Port: port})
}
