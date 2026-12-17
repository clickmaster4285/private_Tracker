package handlers

import (
	"encoding/xml"
	"strings"
	"testing"
)

func TestUnattendIsValidXMLAndEscapes(t *testing.T) {
	for _, uefi := range []bool{true, false} {
		x, err := renderUnattend(unattendData{
			UEFI: uefi, Edition: "Windows 11 Pro", ProductKey: genericKeys["windows 11 pro"],
			ComputerName: "CAU-3C4D5E", TimeZone: "Pakistan Standard Time",
			AdminUser: "CAUAdmin", AdminPass: `p<a>ss&"word`,
		})
		if err != nil {
			t.Fatal(err)
		}
		var v any
		if err := xml.Unmarshal([]byte(x), &v); err != nil {
			t.Fatalf("uefi=%v: invalid XML: %v", uefi, err)
		}
		if !strings.Contains(x, "p&lt;a&gt;ss&amp;&#34;word") {
			t.Fatal("password not escaped")
		}
		wantPart := map[bool]string{true: "<PartitionID>3</PartitionID></InstallTo>", false: "<PartitionID>2</PartitionID></InstallTo>"}[uefi]
		if !strings.Contains(x, wantPart) || !strings.Contains(x, "<WillWipeDisk>true</WillWipeDisk>") {
			t.Fatalf("uefi=%v: wrong disk layout", uefi)
		}
	}
}

func TestDeployHelpers(t *testing.T) {
	if normMAC("00-1A-2B-3C-4D-5E") != "001a2b3c4d5e" || normMAC("00:1a") != "" {
		t.Fatal("normMAC")
	}
	if prettyMAC("001a2b3c4d5e") != "00-1A-2B-3C-4D-5E" {
		t.Fatal("prettyMAC")
	}
	if n := computerName("CAU", "", "001a2b3c4d5e"); n != "CAU-3C4D5E" {
		t.Fatalf("computerName = %s", n)
	}
	if n := computerName("CAU", "RECEPTION-01", "001a2b3c4d5e"); n != "RECEPTION-01" {
		t.Fatal("hostname override")
	}
	if !deployTokenRe.MatchString(newDeployToken()) {
		t.Fatal("token format")
	}
	cmd := renderInstallCmd(`\\srv\AlphaDeploy`, `SRV\AlphaDeploy`, "a%b", nil)
	if !strings.Contains(cmd, `"a%%b"`) || !strings.Contains(cmd, "/noreboot") || !strings.Contains(cmd, "\r\n") {
		t.Fatal("install.cmd")
	}
}

func TestComputerNameAcceptsSpecialCharacters(t *testing.T) {
	for _, ok := range []string{"6N-01(D)", "CAU-ACC-01", "ROOM_702", "A.B", "LONG-STANDARD-NAME-OVER-15-CHARS", ""} {
		if msg := computerNameError(ok); msg != "" {
			t.Errorf("%q refused: %s", ok, msg)
		}
	}
	for _, bad := range []string{"A B", `A"B`, `A\B`, "A:B", "A*B", "SPECIAL(NAME)-OVER-15", strings.Repeat("A", 64)} {
		if computerNameError(bad) == "" {
			t.Errorf("%q accepted", bad)
		}
	}
	if n := setupComputerName("CAU", "6N-01(D)", "001a2b3c4d5e"); n != "6N-01D" {
		t.Errorf("setup name = %s", n)
	}
	if n := setupComputerName("CAU", "(((", "001a2b3c4d5e"); n != "CAU-3C4D5E" {
		t.Errorf("setup name fallback = %s", n)
	}
	if n := setupComputerName("CAU", "RECEPTION-01", "001a2b3c4d5e"); n != "RECEPTION-01" {
		t.Errorf("standard name changed: %s", n)
	}
	if netbiosNameFor("RECEPTION-01") != "" || netbiosNameFor("6N-01(D)") != "6N-01(D)" {
		t.Error("netbiosNameFor")
	}
	out := renderSetupComplete("http://x", "0123456789abcdef0123456789abcdef", nil, nil, "50%(D)")
	if !strings.Contains(out, `/v ComputerName /t REG_SZ /d "50%%(D)" /f`) {
		t.Error("SetupComplete does not set the exact name")
	}
}
