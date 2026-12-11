//go:build windows

// alpha-pe.exe — runs inside the Windows Setup boot image (WinPE) on a PC that network-booted
// from the Alpha server with Microsoft's signed boot manager (Secure Boot stays on).
//
//	alpha-pe.exe <server base URL> <output dir>
//
// It reports the PC (MAC, model, whether disk 0 is empty) to GET /api/v1/pxe/pe and follows
// the answer:
//
//	wait     → show the "waiting" screen, ask again every 10 s (admin clicks Install on the web,
//	           or auto-install approves an EMPTY disk by itself)
//	install  → download install.cmd, autounattend.xml, SetupComplete.cmd into <output dir>; exit 0
//	exit     → this PC is not to be installed: exit 3 (the caller restarts it; the server then
//	           does not answer its network boot, so it starts from its own disk)
//
// Exit codes: 0 install files ready, 3 boot from disk, 1 error.
package main

import (
	"encoding/binary"
	"encoding/json"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/url"
	"os"
	"path/filepath"
	"strings"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"
	"golang.org/x/sys/windows/registry"
)

const (
	ioctlDiskGetDriveLayoutEx = 0x00070050
	ioctlDiskGetLengthInfo    = 0x0007405C
)

// diskState returns "empty" (disk 0 has no partitions), "data" (it has partitions) or
// "none" (no disk 0 visible — missing storage driver or no disk), plus the disk size.
func diskState() (string, int64) {
	name, _ := windows.UTF16PtrFromString(`\\.\PhysicalDrive0`)
	h, err := windows.CreateFile(name, 0, windows.FILE_SHARE_READ|windows.FILE_SHARE_WRITE, nil,
		windows.OPEN_EXISTING, 0, 0)
	if err != nil {
		return "none", 0
	}
	defer windows.CloseHandle(h)

	var size int64
	var ret uint32
	_ = windows.DeviceIoControl(h, ioctlDiskGetLengthInfo, nil, 0, (*byte)(unsafe.Pointer(&size)), 8, &ret, nil)

	buf := make([]byte, 48+144*256)
	if err := windows.DeviceIoControl(h, ioctlDiskGetDriveLayoutEx, nil, 0, &buf[0], uint32(len(buf)), &ret, nil); err != nil {
		// A brand-new disk can have no layout at all.
		return "empty", size
	}
	count := binary.LittleEndian.Uint32(buf[4:8])
	used := 0
	for i := 0; i < int(count) && 48+(i+1)*144 <= len(buf); i++ {
		e := buf[48+i*144:]
		if int64(binary.LittleEndian.Uint64(e[16:24])) > 0 { // PartitionLength
			used++
		}
	}
	if used == 0 {
		return "empty", size
	}
	return "data", size
}

func biosInfo() (mf, product string) {
	k, err := registry.OpenKey(registry.LOCAL_MACHINE, `HARDWARE\DESCRIPTION\System\BIOS`, registry.QUERY_VALUE)
	if err != nil {
		return "", ""
	}
	defer k.Close()
	mf, _, _ = k.GetStringValue("SystemManufacturer")
	product, _, _ = k.GetStringValue("SystemProductName")
	return strings.TrimSpace(mf), strings.TrimSpace(product)
}

// macs returns the hardware addresses of Ethernet adapters that are up.
func macs() []string {
	var out []string
	ifs, _ := net.Interfaces()
	for _, i := range ifs {
		if i.Flags&net.FlagUp == 0 || i.Flags&net.FlagLoopback != 0 || len(i.HardwareAddr) != 6 {
			continue
		}
		out = append(out, strings.ReplaceAll(i.HardwareAddr.String(), ":", "-"))
	}
	return out
}

type answer struct {
	Action  string `json:"action"`
	Token   string `json:"token"`
	Message string `json:"message"`
}

var client = &http.Client{Timeout: 20 * time.Second}

func ask(base string, mac, disk string, size int64, mf, product string) (*answer, error) {
	q := url.Values{"mac": {mac}, "disk": {disk}, "size": {fmt.Sprint(size)}, "mf": {mf}, "product": {product}}
	resp, err := client.Get(base + "/api/v1/pxe/pe?" + q.Encode())
	if err != nil {
		return nil, err
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		return nil, fmt.Errorf("server answered %s", resp.Status)
	}
	var a answer
	if err := json.NewDecoder(io.LimitReader(resp.Body, 64<<10)).Decode(&a); err != nil {
		return nil, err
	}
	return &a, nil
}

func download(base, token, name, dir string) error {
	var lastErr error
	for try := 0; try < 5; try++ {
		resp, err := (&http.Client{Timeout: 60 * time.Second}).Get(base + "/api/v1/pxe/f/" + token + "/" + name)
		if err == nil && resp.StatusCode == http.StatusOK {
			b, err := io.ReadAll(io.LimitReader(resp.Body, 4<<20))
			resp.Body.Close()
			if err == nil {
				return os.WriteFile(filepath.Join(dir, name), b, 0o644)
			}
			lastErr = err
		} else {
			if resp != nil {
				resp.Body.Close()
				lastErr = fmt.Errorf("%s: %s", name, resp.Status)
			} else {
				lastErr = err
			}
		}
		time.Sleep(3 * time.Second)
	}
	return lastErr
}

func main() {
	if len(os.Args) < 3 {
		fmt.Println("usage: alpha-pe.exe <server base URL> <output dir>")
		os.Exit(1)
	}
	base := strings.TrimRight(os.Args[1], "/")
	dir := os.Args[2]

	fmt.Println("==============================================================")
	fmt.Println("  Alpha AI Tracker - OS Deployment")
	fmt.Println("==============================================================")
	disk, size := diskState()
	mf, product := biosInfo()
	fmt.Printf("  PC: %s %s\n", mf, product)
	fmt.Printf("  Disk 0: %s (%.0f GB)\n", map[string]string{"empty": "empty", "data": "has data", "none": "NOT FOUND"}[disk], float64(size)/1e9)

	shown := ""
	for {
		ms := macs()
		if len(ms) == 0 {
			fmt.Println("  Waiting for the network card...")
			time.Sleep(5 * time.Second)
			continue
		}
		var a *answer
		var err error
		for _, m := range ms {
			if a, err = ask(base, m, disk, size, mf, product); err == nil {
				if shown == "" {
					fmt.Printf("  MAC: %s   Server: %s\n\n", m, base)
				}
				break
			}
		}
		if err != nil {
			fmt.Printf("  Cannot reach the Alpha server yet (%v). Retrying...\n", err)
			time.Sleep(10 * time.Second)
			continue
		}
		switch a.Action {
		case "install":
			fmt.Println("  Approved. Downloading the installation files...")
			for _, f := range []string{"install.cmd", "autounattend.xml", "SetupComplete.cmd"} {
				if err := download(base, a.Token, f, dir); err != nil {
					fmt.Printf("  ERROR downloading %s: %v\n", f, err)
					os.Exit(1)
				}
			}
			os.Exit(0)
		case "exit":
			if a.Message != "" {
				fmt.Println("  " + a.Message)
			}
			os.Exit(3)
		default:
			if a.Message != shown {
				fmt.Println("  " + a.Message)
				shown = a.Message
			}
			time.Sleep(10 * time.Second)
		}
	}
}
