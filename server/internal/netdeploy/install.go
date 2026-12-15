package netdeploy

import (
	"bytes"
	"context"
	"errors"
	"fmt"
	"net"
	"net/netip"
	"os"
	"os/exec"
	"runtime"
	"strings"
	"time"
)

// Remote install: the server (Windows) starts this server's own Windows installer on a PC over
// the network with an administrator account of THAT PC. Two ways, tried in order:
//
//	1. PowerShell remoting (WinRM, TCP 5985) — when the PC answers on 5985.
//	2. Windows remote management over DCOM (TCP 135) — Win32_Process.Create, then wait for it.
//
// The command run on the PC downloads the installer from this server (by the server's address
// on the PC's network) into %WINDIR%\Temp and runs it /VERYSILENT; the same thing replaces an
// older tracker. The password is handed to PowerShell through the child's environment only — it
// never appears on a command line, in a log or in the reply. Nothing is stored.

// InstallRequest is one push to one PC.
type InstallRequest struct {
	IP          netip.Addr
	Hostname    string // used as the account's domain part when the user gave none
	User        string // "admin", "PC01\\admin", "DOMAIN\\admin" or "admin@domain"
	Password    string
	DownloadURL string // http://<server address on the PC's network>:<port>/api/v1/downloads/<id>
	UseWinRM    bool   // PC answered on 5985
	UseDCOM     bool   // PC answered on 135
}

// InstallResult says how it went.
type InstallResult struct {
	Method  string // "winrm" | "dcom" | ""
	Message string // plain text for the admin
}

// ServerAddressFor returns the address this server uses to reach ip — the address the PC must
// use to download from us. It sends no packet (a UDP "connect" only picks the route).
func ServerAddressFor(ip netip.Addr) (netip.Addr, error) {
	conn, err := net.DialUDP("udp4", nil, net.UDPAddrFromAddrPort(netip.AddrPortFrom(ip, 9)))
	if err != nil {
		return netip.Addr{}, err
	}
	defer conn.Close()
	la, ok := conn.LocalAddr().(*net.UDPAddr)
	if !ok {
		return netip.Addr{}, errors.New("no local address")
	}
	a, ok := netip.AddrFromSlice(la.IP.To4())
	if !ok {
		return netip.Addr{}, errors.New("no local IPv4 address")
	}
	return a, nil
}

// qualifyUser turns a bare user name into "<pc>\user" so Windows checks it against the PC's own
// accounts (a bare name would be tried against this server's domain).
func qualifyUser(user, pc string) string {
	user = strings.TrimSpace(user)
	if strings.ContainsAny(user, `\@`) || pc == "" {
		return user
	}
	return pc + `\` + user
}

// remoteCommand is the line run ON the PC. Single quotes only, so it survives both transports.
func remoteCommand(url string) string {
	return `powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "` +
		`$ErrorActionPreference='Stop'; ` +
		`[Net.ServicePointManager]::SecurityProtocol=[Net.SecurityProtocolType]::Tls12; ` +
		`$f=Join-Path $env:WINDIR 'Temp\AlphaTrackerSetup.exe'; ` +
		`(New-Object Net.WebClient).DownloadFile('` + url + `',$f); ` +
		`$p=Start-Process -FilePath $f -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART' -Wait -PassThru; ` +
		`exit $p.ExitCode"`
}

// driverScript runs on this server. Inputs come only from environment variables.
// It prints one line "ALPHA-RESULT|<method>|<ok|fail>|<message>" per attempt.
const driverScript = `
$ErrorActionPreference = 'Stop'
$sec  = ConvertTo-SecureString $env:ND_PASS -AsPlainText -Force
$cred = New-Object System.Management.Automation.PSCredential($env:ND_USER, $sec)
$target = $env:ND_TARGET
$url    = $env:ND_URL
$cmd    = $env:ND_CMD
function Say($m, $ok, $msg) { Write-Output ("ALPHA-RESULT|{0}|{1}|{2}" -f $m, $ok, (($msg -replace '[\r\n|]+',' ').Trim())) }

if ($env:ND_WINRM -eq '1') {
  try {
    $code = Invoke-Command -ComputerName $target -Credential $cred -Authentication Negotiate -ErrorAction Stop -ArgumentList $url -ScriptBlock {
      param($u)
      [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
      $f = Join-Path $env:WINDIR 'Temp\AlphaTrackerSetup.exe'
      (New-Object Net.WebClient).DownloadFile($u, $f)
      $p = Start-Process -FilePath $f -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART' -Wait -PassThru
      $p.ExitCode
    }
    if ($code -eq 0) { Say 'winrm' 'ok' 'Installer finished.'; exit 0 }
    Say 'winrm' 'fail' ("Installer exit code $code.")
    exit 0
  } catch { Say 'winrm' 'fail' $_.Exception.Message }
}

if ($env:ND_DCOM -eq '1') {
  try {
    $so = New-CimSessionOption -Protocol Dcom
    $s  = New-CimSession -ComputerName $target -Credential $cred -SessionOption $so -ErrorAction Stop
    try {
      $r = Invoke-CimMethod -CimSession $s -ClassName Win32_Process -MethodName Create -Arguments @{ CommandLine = $cmd } -ErrorAction Stop
      if ($r.ReturnValue -ne 0) { Say 'dcom' 'fail' ("The PC refused to start the installer (code $($r.ReturnValue)).") ; exit 0 }
      $procId = $r.ProcessId
      $deadline = (Get-Date).AddMinutes(15)
      while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 5
        $p = Get-CimInstance -CimSession $s -ClassName Win32_Process -Filter "ProcessId=$procId" -ErrorAction SilentlyContinue
        if (-not $p) { Say 'dcom' 'ok' 'Installer finished.'; exit 0 }
      }
      Say 'dcom' 'fail' 'Still running after 15 minutes.'
    } finally { Remove-CimSession $s -ErrorAction SilentlyContinue }
  } catch { Say 'dcom' 'fail' $_.Exception.Message }
}
`

// RemoteInstall pushes the installer to one PC. It blocks until the installer finished on the PC
// (or failed / timed out); call it from a goroutine.
func RemoteInstall(ctx context.Context, req InstallRequest) InstallResult {
	if runtime.GOOS != "windows" {
		return InstallResult{Message: "Remote install needs the server to run on Windows."}
	}
	if !req.UseWinRM && !req.UseDCOM {
		return InstallResult{Message: "The PC does not accept remote management (neither port 5985 nor 135 answers). " +
			"Use the install command on the PC instead."}
	}
	cctx, cancel := context.WithTimeout(ctx, 20*time.Minute)
	defer cancel()

	// The script holds no secret (those come from the environment), so a temp file is fine.
	// -File runs it as a whole; piping it to -Command - would run it line by line.
	sf, err := os.CreateTemp("", "alpha-netdeploy-*.ps1")
	if err != nil {
		return InstallResult{Message: "Could not prepare the remote install: " + err.Error()}
	}
	scriptPath := sf.Name()
	defer os.Remove(scriptPath)
	if _, err := sf.WriteString(driverScript); err != nil {
		sf.Close()
		return InstallResult{Message: "Could not prepare the remote install: " + err.Error()}
	}
	sf.Close()

	cmd := exec.CommandContext(cctx, "powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
		"-File", scriptPath)
	flag := func(b bool) string {
		if b {
			return "1"
		}
		return "0"
	}
	cmd.Env = append(os.Environ(),
		"ND_USER="+qualifyUser(req.User, firstNonEmpty(req.Hostname, req.IP.String())),
		"ND_PASS="+req.Password,
		"ND_TARGET="+req.IP.String(),
		"ND_URL="+req.DownloadURL,
		"ND_CMD="+remoteCommand(req.DownloadURL),
		"ND_WINRM="+flag(req.UseWinRM),
		"ND_DCOM="+flag(req.UseDCOM),
	)
	var out bytes.Buffer
	cmd.Stdout = &out
	cmd.Stderr = &out
	runErr := cmd.Run()

	var tried []string
	for _, line := range strings.Split(out.String(), "\n") {
		line = strings.TrimSpace(line)
		if !strings.HasPrefix(line, "ALPHA-RESULT|") {
			continue
		}
		parts := strings.SplitN(line, "|", 4)
		if len(parts) < 4 {
			continue
		}
		if parts[2] == "ok" {
			return InstallResult{Method: parts[1], Message: parts[3]}
		}
		tried = append(tried, fmt.Sprintf("%s: %s", methodName(parts[1]), friendlyError(parts[3])))
	}
	if len(tried) == 0 {
		if cctx.Err() != nil {
			return InstallResult{Message: "Timed out after 20 minutes."}
		}
		msg := "Remote install could not start"
		if runErr != nil {
			msg += ": " + runErr.Error()
		}
		return InstallResult{Message: msg}
	}
	return InstallResult{Message: strings.Join(tried, " · ")}
}

func methodName(m string) string {
	switch m {
	case "winrm":
		return "PowerShell remoting"
	case "dcom":
		return "Remote management (DCOM)"
	}
	return m
}

// friendlyError adds the usual fix to Windows' remote-access errors.
func friendlyError(msg string) string {
	l := strings.ToLower(msg)
	switch {
	case strings.Contains(l, "access is denied") || strings.Contains(l, "access denied") || strings.Contains(l, "0x80070005"):
		return msg + " (Use an administrator of that PC. A local, non-built-in admin is blocked by Windows' remote UAC " +
			"unless LocalAccountTokenFilterPolicy=1 on the PC; a domain admin or the built-in Administrator works.)"
	case strings.Contains(l, "trustedhosts"):
		return msg + " (PowerShell remoting by IP needs the PC in this server's TrustedHosts; DCOM is tried as well.)"
	case strings.Contains(l, "rpc server is unavailable") || strings.Contains(l, "0x800706ba"):
		return msg + " (The PC's firewall blocks remote management.)"
	case strings.Contains(l, "user name or password is incorrect") || strings.Contains(l, "logon failure"):
		return "Wrong user name or password for that PC."
	}
	return msg
}

func firstNonEmpty(a ...string) string {
	for _, s := range a {
		if strings.TrimSpace(s) != "" {
			return s
		}
	}
	return ""
}
