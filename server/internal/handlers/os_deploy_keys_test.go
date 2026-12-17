package handlers

import (
	"context"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"github.com/alpha-ai-tracker/server/internal/config"
)

func TestParseKeysFindsDistinctKeysInAnyText(t *testing.T) {
	text := "PC,Key\r\n1,abcde-fghij-klmno-pqrst-uvwxy\r\n2,ABCDE-FGHIJ-KLMNO-PQRST-UVWXY\n" +
		"VK7JG-NPHTM-C97JM-9MPGT-3V66T ; junk 12345-6789 ABCDE-FGHIJ\n"
	got := parseKeys(text)
	want := []string{"ABCDE-FGHIJ-KLMNO-PQRST-UVWXY", "VK7JG-NPHTM-C97JM-9MPGT-3V66T"}
	if strings.Join(got, ",") != strings.Join(want, ",") {
		t.Fatalf("parseKeys = %v, want %v", got, want)
	}
	if m := maskKey("VK7JG-NPHTM-C97JM-9MPGT-3V66T"); m != "*****-*****-*****-*****-3V66T" {
		t.Fatalf("maskKey = %q", m)
	}
}

func TestStaticIPRules(t *testing.T) {
	h := &OSDeployHandler{cfg: config.OSDeployConfig{ServerIP: "192.168.50.253", DHCPRange: "192.168.50.150-192.168.50.180"}}
	for _, bad := range []string{"192.168.50.253", "192.168.51.10", "192.168.50.0", "192.168.50.255", "192.168.50.160", "nope"} {
		if _, err := h.validStaticIP(context.Background(), bad, 1, 24, ""); err == nil {
			t.Errorf("%s accepted", bad)
		}
	}
	if v, err := h.validStaticIP(context.Background(), "", 1, 24, ""); err != nil || v != "" {
		t.Errorf("empty = %q, %v", v, err)
	}
}

func TestSetupCompleteSwitchesToStaticIPLast(t *testing.T) {
	plain := renderSetupComplete("http://192.168.50.253:8000", "0123456789abcdef0123456789abcdef", nil, nil, "")
	if strings.Contains(plain, "New-NetIPAddress") {
		t.Fatal("static IP step without a static IP")
	}
	sn := &staticNet{MAC: "38-A7-46-93-3D-F3", IP: "192.168.50.21", Prefix: 24, DNS: []string{"192.168.50.1"}}
	out := renderSetupComplete("http://192.168.50.253:8000", "0123456789abcdef0123456789abcdef", sn, nil, "")
	for _, want := range []string{"'38-A7-46-93-3D-F3'", "-IPAddress '192.168.50.21' -PrefixLength 24", "-ServerAddresses '192.168.50.1'"} {
		if !strings.Contains(out, want) {
			t.Errorf("missing %q", want)
		}
	}
	if strings.Contains(out, "-DefaultGateway") {
		t.Error("gateway added although none set")
	}
	if strings.Index(out, "status=installed") > strings.Index(out, "New-NetIPAddress") {
		t.Error("static IP must be applied after the tracker install is reported")
	}
	if strings.Contains(out, "%") && strings.Contains(staticIPCommand(sn), "%") {
		t.Error("cmd would expand % inside the PowerShell command")
	}
}

func TestDriverPackagesFromFolder(t *testing.T) {
	dir := t.TempDir()
	write := func(name, body string) {
		if err := os.WriteFile(filepath.Join(dir, name), []byte(body), 0o644); err != nil {
			t.Fatal(err)
		}
	}
	write("n4etn0920us14cmp.exe", "x")
	write("n2vdo8826us14cmp.exe", "x")
	write("n4blt3012us14cmp (1).exe", "x") // copy with a space: ignored
	write("o75jy09usa.exe", "x")           // BIOS flash: skipped by drivers.txt
	write("custom.exe", "x")
	write("readme.txt", "x")
	write("drivers.txt", "# comment\no75jy09usa.exe | skip\ncustom.exe | /S /quiet\nbad.exe | & del c:\\\n")
	h := &OSDeployHandler{cfg: config.OSDeployConfig{DriversDir: dir}}
	pk := h.driverPackages()
	names := []string{}
	for _, p := range pk {
		names = append(names, p.Name+"="+p.Args)
	}
	want := "custom.exe=/S /quiet,n2vdo8826us14cmp.exe=" + defaultDriverArgs + ",n4etn0920us14cmp.exe=" + defaultDriverArgs
	if strings.Join(names, ",") != want {
		t.Fatalf("packages = %v\nwant %s", names, want)
	}
	ic := renderInstallCmd(`\\srv\AlphaDeploy`, `alphadeploy`, "pw", pk)
	iCopy, iDism, iReboot := strings.Index(ic, "SetupComplete.cmd"), strings.Index(ic, "call :adddrv n2vdo8826us14cmp\r\n"), strings.Index(ic, "wpeutil reboot")
	if !(iCopy < iDism && iDism < iReboot) || !strings.Contains(ic, `/Add-Driver /Driver:"%SHARE%\alpha-drivers\%~1" /Recurse`) {
		t.Fatalf("install.cmd: DISM step missing or out of order (copy=%d dism=%d reboot=%d)", iCopy, iDism, iReboot)
	}
	out := renderSetupComplete("http://192.168.50.253:8000", "0123456789abcdef0123456789abcdef",
		&staticNet{MAC: "38-A7-46-93-3D-F3", IP: "192.168.50.21", Prefix: 24}, pk, "")
	iTracker, iReport, iStatic := strings.Index(out, "status=installed"), strings.Index(out, "call :drvrep"), strings.Index(out, "New-NetIPAddress")
	if !(iTracker < iReport && iReport < iStatic) || !strings.Contains(out, "set DN=3") {
		t.Fatalf("SetupComplete order tracker=%d report=%d static=%d", iTracker, iReport, iStatic)
	}
	if strings.Contains(out, "shutdown.exe") || strings.Contains(out, "/api/v1/pxe/driver/") {
		t.Fatal("first start must not run vendor installers or restart any more")
	}
}
