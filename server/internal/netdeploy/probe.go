package netdeploy

import (
	"context"
	"errors"
	"net"
	"net/netip"
	"sort"
	"strconv"
	"strings"
	"sync"
	"syscall"
	"time"
)

// Ports that tell us what kind of remote access a Windows PC accepts.
//
//	445   file sharing            (needed to copy and start the installer remotely)
//	135   Windows remote services (PC is a Windows machine that answers on the network)
//	3389  Remote Desktop
//	5985  PowerShell remoting
var probePorts = []int{445, 135, 3389, 5985}

// ProbeResult is what one address answered.
type ProbeResult struct {
	IP        netip.Addr
	Reachable bool  // ping or any port answered (an explicit "refused" also proves a PC is there)
	PingMs    int   // -1 = no ping reply
	OpenPorts []int // ports that accepted a connection
	Hostname  string
	NetBIOS   NetBIOSInfo // name / workgroup / MAC the PC announced on UDP 137 (empty when it did not)
}

// RemoteReady reports whether file sharing answers: without it nothing can be pushed to the PC.
func (r ProbeResult) RemoteReady() bool {
	for _, p := range r.OpenPorts {
		if p == 445 {
			return true
		}
	}
	return false
}

// PortsText is the open ports as "135,445".
func (r ProbeResult) PortsText() string {
	s := make([]string, len(r.OpenPorts))
	for i, p := range r.OpenPorts {
		s[i] = strconv.Itoa(p)
	}
	return strings.Join(s, ",")
}

// Probe checks one address. It takes about a second for an address nobody uses.
func Probe(ctx context.Context, ip netip.Addr) ProbeResult {
	res := ProbeResult{IP: ip, PingMs: -1}
	// Office PCs answer in a few ms; 700 ms still covers a slow link. An address where nothing
	// answers costs exactly this long, so it sets the speed of the whole scan.
	const timeout = 700 * time.Millisecond

	var (
		mu sync.Mutex
		wg sync.WaitGroup
	)
	wg.Add(1)
	go func() {
		defer wg.Done()
		if ms, ok := ping(ip, timeout); ok {
			mu.Lock()
			res.PingMs, res.Reachable = ms, true
			mu.Unlock()
		}
	}()
	for _, port := range probePorts {
		wg.Add(1)
		go func(port int) {
			defer wg.Done()
			d := net.Dialer{Timeout: timeout}
			conn, err := d.DialContext(ctx, "tcp4", net.JoinHostPort(ip.String(), strconv.Itoa(port)))
			if err == nil {
				_ = conn.Close()
				mu.Lock()
				res.OpenPorts = append(res.OpenPorts, port)
				res.Reachable = true
				mu.Unlock()
				return
			}
			// "Connection refused" comes from the PC itself, so a PC is there with that port closed.
			if errors.Is(err, syscall.ECONNREFUSED) {
				mu.Lock()
				res.Reachable = true
				mu.Unlock()
			}
		}(port)
	}
	wg.Wait()
	sort.Ints(res.OpenPorts)

	if res.Reachable {
		var nwg sync.WaitGroup
		nwg.Add(2)
		go func() { defer nwg.Done(); res.Hostname = lookupName(ctx, ip) }()
		go func() {
			defer nwg.Done()
			if nb, ok := QueryNetBIOS(ctx, ip, timeout); ok {
				res.NetBIOS = nb
			}
		}()
		nwg.Wait()
		if res.Hostname == "" {
			res.Hostname = res.NetBIOS.Name
		}
	}
	return res
}

// lookupName asks DNS for the PC name; "" when it has none (never an error).
func lookupName(ctx context.Context, ip netip.Addr) string {
	cctx, cancel := context.WithTimeout(ctx, 800*time.Millisecond) // NetBIOS gives the name when DNS has none
	defer cancel()
	done := make(chan string, 1)
	go func() {
		names, err := net.DefaultResolver.LookupAddr(cctx, ip.String())
		if err != nil || len(names) == 0 {
			done <- ""
			return
		}
		name := strings.TrimSuffix(names[0], ".")
		if i := strings.IndexByte(name, '.'); i > 0 {
			name = name[:i]
		}
		done <- name
	}()
	select {
	case n := <-done:
		return n
	case <-cctx.Done():
		return ""
	}
}

// Scan probes every address, at most `workers` at a time, and reports each result as it arrives.
// It returns when all are done or ctx ends.
func Scan(ctx context.Context, ips []netip.Addr, workers int, each func(ProbeResult)) {
	if workers < 1 {
		workers = 1
	}
	jobs := make(chan netip.Addr)
	var wg sync.WaitGroup
	for i := 0; i < workers; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			for ip := range jobs {
				if ctx.Err() != nil {
					continue
				}
				each(Probe(ctx, ip))
			}
		}()
	}
	for _, ip := range ips {
		if ctx.Err() != nil {
			break
		}
		jobs <- ip
	}
	close(jobs)
	wg.Wait()
}
