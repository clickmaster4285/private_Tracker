package handlers

// Files generated for one approved PC (OS Deployment, migration 112). iPXE loads them next to
// wimboot; wimboot places them in X:\Windows\System32 of the Windows Setup boot image.
//
//   winpeshl.ini       replaces the normal Setup start → runs install.cmd
//   install.cmd        waits for the network, connects the read-only Windows share, runs
//                      Setup with autounattend.xml (/noreboot), copies SetupComplete.cmd into
//                      the new Windows and restarts
//   autounattend.xml   wipes disk 0, installs the chosen edition, local admin account, no
//                      setup questions
//   SetupComplete.cmd  runs once as SYSTEM after Windows is installed: deletes the answer files
//                      (they contain the admin password), reports to the server, downloads and
//                      silently installs the Alpha tracker; retries every 15 min until it works

import (
	"bytes"
	"encoding/xml"
	"fmt"
	"regexp"
	"strings"
	"text/template"
)

func xmlEsc(s string) string {
	var b bytes.Buffer
	_ = xml.EscapeText(&b, []byte(s))
	return b.String()
}

// batchEsc makes a value safe inside a double-quoted cmd.exe argument ("" and newlines are
// rejected by validation before this is called).
func batchEsc(s string) string {
	return strings.ReplaceAll(s, "%", "%%")
}

// genericKeys are Microsoft's public generic install keys: they only pick the edition and never
// activate. A PC with its own key in the firmware activates by itself.
var genericKeys = map[string]string{
	"windows 11 pro":        "VK7JG-NPHTM-C97JM-9MPGT-3V66T",
	"windows 10 pro":        "VK7JG-NPHTM-C97JM-9MPGT-3V66T",
	"windows 11 enterprise": "NPPR9-FWDCX-D2C8J-H872K-2YT43",
	"windows 10 enterprise": "NPPR9-FWDCX-D2C8J-H872K-2YT43",
	"windows 11 education":  "YNMGQ-8RYV3-4PGQ3-C8XTP-7CFBY",
	"windows 10 education":  "YNMGQ-8RYV3-4PGQ3-C8XTP-7CFBY",
	"windows 11 home":       "YTMG3-N6DKC-DKB77-7M9GH-8HVX7",
	"windows 10 home":       "YTMG3-N6DKC-DKB77-7M9GH-8HVX7",
}

type unattendData struct {
	UEFI         bool
	Edition      string
	ProductKey   string
	ComputerName string
	TimeZone     string
	AdminUser    string
	AdminPass    string
	Language     string // ISO language, e.g. en-US / en-GB
}

var unattendTmpl = template.Must(template.New("u").Funcs(template.FuncMap{"x": xmlEsc}).Parse(
	`<?xml version="1.0" encoding="utf-8"?>
<unattend xmlns="urn:schemas-microsoft-com:unattend" xmlns:wcm="http://schemas.microsoft.com/WMIConfig/2002/State">
  <settings pass="windowsPE">
    <component name="Microsoft-Windows-International-Core-WinPE" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS">
      <SetupUILanguage><UILanguage>{{x .Language}}</UILanguage></SetupUILanguage>
      <InputLocale>{{x .Language}}</InputLocale>
      <SystemLocale>{{x .Language}}</SystemLocale>
      <UILanguage>{{x .Language}}</UILanguage>
      <UserLocale>{{x .Language}}</UserLocale>
    </component>
    <component name="Microsoft-Windows-Setup" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS">
      <RunSynchronous>
        <RunSynchronousCommand wcm:action="add"><Order>1</Order><Path>reg add HKLM\SYSTEM\Setup\LabConfig /v BypassTPMCheck /t REG_DWORD /d 1 /f</Path></RunSynchronousCommand>
        <RunSynchronousCommand wcm:action="add"><Order>2</Order><Path>reg add HKLM\SYSTEM\Setup\LabConfig /v BypassSecureBootCheck /t REG_DWORD /d 1 /f</Path></RunSynchronousCommand>
        <RunSynchronousCommand wcm:action="add"><Order>3</Order><Path>reg add HKLM\SYSTEM\Setup\LabConfig /v BypassRAMCheck /t REG_DWORD /d 1 /f</Path></RunSynchronousCommand>
      </RunSynchronous>
      <DiskConfiguration>
        <WillShowUI>OnError</WillShowUI>
        <Disk wcm:action="add">
          <DiskID>0</DiskID>
          <WillWipeDisk>true</WillWipeDisk>
          <CreatePartitions>
{{- if .UEFI}}
            <CreatePartition wcm:action="add"><Order>1</Order><Type>EFI</Type><Size>300</Size></CreatePartition>
            <CreatePartition wcm:action="add"><Order>2</Order><Type>MSR</Type><Size>16</Size></CreatePartition>
            <CreatePartition wcm:action="add"><Order>3</Order><Type>Primary</Type><Extend>true</Extend></CreatePartition>
{{- else}}
            <CreatePartition wcm:action="add"><Order>1</Order><Type>Primary</Type><Size>500</Size></CreatePartition>
            <CreatePartition wcm:action="add"><Order>2</Order><Type>Primary</Type><Extend>true</Extend></CreatePartition>
{{- end}}
          </CreatePartitions>
          <ModifyPartitions>
{{- if .UEFI}}
            <ModifyPartition wcm:action="add"><Order>1</Order><PartitionID>1</PartitionID><Format>FAT32</Format><Label>System</Label></ModifyPartition>
            <ModifyPartition wcm:action="add"><Order>2</Order><PartitionID>2</PartitionID></ModifyPartition>
            <ModifyPartition wcm:action="add"><Order>3</Order><PartitionID>3</PartitionID><Format>NTFS</Format><Label>Windows</Label><Letter>C</Letter></ModifyPartition>
{{- else}}
            <ModifyPartition wcm:action="add"><Order>1</Order><PartitionID>1</PartitionID><Format>NTFS</Format><Label>System</Label><Active>true</Active></ModifyPartition>
            <ModifyPartition wcm:action="add"><Order>2</Order><PartitionID>2</PartitionID><Format>NTFS</Format><Label>Windows</Label><Letter>C</Letter></ModifyPartition>
{{- end}}
          </ModifyPartitions>
        </Disk>
      </DiskConfiguration>
      <ImageInstall>
        <OSImage>
          <InstallFrom><MetaData wcm:action="add"><Key>/IMAGE/NAME</Key><Value>{{x .Edition}}</Value></MetaData></InstallFrom>
          <InstallTo><DiskID>0</DiskID><PartitionID>{{if .UEFI}}3{{else}}2{{end}}</PartitionID></InstallTo>
          <WillShowUI>OnError</WillShowUI>
        </OSImage>
      </ImageInstall>
      <UserData>
        <AcceptEula>true</AcceptEula>
        <FullName>{{x .AdminUser}}</FullName>
        <Organization>Pakistan Customs</Organization>
{{- if .ProductKey}}
        <ProductKey><Key>{{x .ProductKey}}</Key><WillShowUI>OnError</WillShowUI></ProductKey>
{{- end}}
      </UserData>
    </component>
  </settings>
  <settings pass="specialize">
    <component name="Microsoft-Windows-Shell-Setup" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS">
      <ComputerName>{{x .ComputerName}}</ComputerName>
      <TimeZone>{{x .TimeZone}}</TimeZone>
      <RegisteredOrganization>Pakistan Customs</RegisteredOrganization>
    </component>
    <component name="Microsoft-Windows-Deployment" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS">
      <RunSynchronous>
        <RunSynchronousCommand wcm:action="add"><Order>1</Order><Path>reg add HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\OOBE /v BypassNRO /t REG_DWORD /d 1 /f</Path></RunSynchronousCommand>
      </RunSynchronous>
    </component>
  </settings>
  <settings pass="oobeSystem">
    <component name="Microsoft-Windows-International-Core" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS">
      <InputLocale>{{x .Language}}</InputLocale>
      <SystemLocale>{{x .Language}}</SystemLocale>
      <UILanguage>{{x .Language}}</UILanguage>
      <UserLocale>{{x .Language}}</UserLocale>
    </component>
    <component name="Microsoft-Windows-Shell-Setup" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS">
      <OOBE>
        <HideEULAPage>true</HideEULAPage>
        <HideOEMRegistrationScreen>true</HideOEMRegistrationScreen>
        <HideOnlineAccountScreens>true</HideOnlineAccountScreens>
        <HideWirelessSetupInOOBE>true</HideWirelessSetupInOOBE>
        <HideLocalAccountScreen>true</HideLocalAccountScreen>
        <ProtectYourPC>3</ProtectYourPC>
      </OOBE>
      <UserAccounts>
        <LocalAccounts>
          <LocalAccount wcm:action="add">
            <Name>{{x .AdminUser}}</Name>
            <DisplayName>{{x .AdminUser}}</DisplayName>
            <Group>Administrators</Group>
            <Password><Value>{{x .AdminPass}}</Value><PlainText>true</PlainText></Password>
          </LocalAccount>
        </LocalAccounts>
      </UserAccounts>
      <TimeZone>{{x .TimeZone}}</TimeZone>
    </component>
  </settings>
</unattend>
`))

func renderUnattend(d unattendData) (string, error) {
	if !regexp.MustCompile(`^[a-zA-Z]{2,3}(-[a-zA-Z0-9]{2,8}){0,2}$`).MatchString(d.Language) {
		d.Language = "en-US"
	}
	var b bytes.Buffer
	err := unattendTmpl.Execute(&b, d)
	return b.String(), err
}

const winpeshlIni = "[LaunchApps]\r\n\"install.cmd\"\r\n"

func renderInstallCmd(share, user, pass string, drivers []driverPkg) string {
	lines := []string{
		`@echo off`,
		`title Alpha AI Tracker - Windows installation`,
		`echo Starting the network...`,
		`wpeinit`,
		`wpeutil InitializeNetwork >nul 2>&1`,
		`set SHARE=` + share,
		`set /a N=0`,
		`:netwait`,
		`set /a N+=1`,
		fmt.Sprintf(`net use "%%SHARE%%" "%s" /user:"%s" >nul 2>&1 && goto connected`, batchEsc(pass), batchEsc(user)),
		`if %N% GEQ 24 goto nonet`,
		`echo Waiting for the network (%N%)...`,
		`ping -n 6 127.0.0.1 >nul`,
		`goto netwait`,
		`:nonet`,
		`echo.`,
		`echo ERROR: cannot open the Windows files at %SHARE%`,
		`echo  - the network card may need a driver that Windows Setup does not have, or`,
		`echo  - the share / its account on the Alpha server is not set up.`,
		`ipconfig`,
		`net use "%SHARE%"`,
		`echo Retrying automatically in 30 seconds...`,
		`ping -n 31 127.0.0.1 >nul`,
		`set /a N=0`,
		`goto netwait`,
		`:connected`,
		`echo Installing Windows. Do not switch the PC off.`,
		`start "" /wait "%SHARE%\sources\setup.exe" /unattend:X:\Windows\System32\autounattend.xml /noreboot`,
		`set RC=%ERRORLEVEL%`,
		`rem Success = a new Windows exists on the disk (Setup's exit code is not reliable).`,
		`set T=`,
		`for %%d in (C D E F G H I J K L M N O P Q R S T U V W Y Z) do if exist %%d:\Windows\System32\config\SYSTEM set T=%%d:`,
		`if not defined T goto setupfail`,
		`mkdir "%T%\Windows\Setup\Scripts" >nul 2>&1`,
		`copy /y X:\Windows\System32\SetupComplete.cmd "%T%\Windows\Setup\Scripts\SetupComplete.cmd" >nul`,
	}
	lines = append(lines, dismDriverLines(drivers)...)
	lines = append(lines,
		`net use "%SHARE%" /delete /y >nul 2>&1`,
		`echo Restarting into the new Windows...`,
		`wpeutil reboot`,
		`goto :eof`,
		`:setupfail`,
		`echo.`,
		`echo ERROR: Windows Setup did not finish (code %RC%). Logs: X:\Windows\Panther\setupact.log`,
		`echo Use "Install again" on the OS Deployment page, then restart this PC.`,
		`pause`,
		`wpeutil reboot`,
		`goto :eof`,
		`:adddrv`,
		`echo   - %~1`,
		`dism.exe /Image:%T%\ /Add-Driver /Driver:"%SHARE%\alpha-drivers\%~1" /Recurse /LogPath:X:\dism-%~1.log >nul 2>&1`,
		`>> "%T%\ProgramData\AlphaDeploy\drivers.txt" echo %~1 %ERRORLEVEL%`,
		`goto :eof`,
	)
	return strings.Join(lines, "\r\n") + "\r\n"
}

// staticIPCommand switches the network card with sn.MAC to the static address. It runs last,
// after the tracker is installed, so the install itself always uses the DHCP address.
func staticIPCommand(sn *staticNet) string {
	ps := fmt.Sprintf(`$a = Get-NetAdapter -Physical | Where-Object { $_.MacAddress -eq '%s' } | Select-Object -First 1; `+
		`if (-not $a) { exit 3 }; `+
		`Set-NetIPInterface -InterfaceIndex $a.ifIndex -AddressFamily IPv4 -Dhcp Disabled; `+
		`Get-NetIPAddress -InterfaceIndex $a.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue | Remove-NetIPAddress -Confirm:$false -ErrorAction SilentlyContinue; `+
		`Get-NetRoute -InterfaceIndex $a.ifIndex -DestinationPrefix 0.0.0.0/0 -ErrorAction SilentlyContinue | Remove-NetRoute -Confirm:$false -ErrorAction SilentlyContinue; `,
		sn.MAC)
	ps += fmt.Sprintf(`New-NetIPAddress -InterfaceIndex $a.ifIndex -IPAddress '%s' -PrefixLength %d`, sn.IP, sn.Prefix)
	if sn.Gateway != "" {
		ps += fmt.Sprintf(` -DefaultGateway '%s'`, sn.Gateway)
	}
	ps += ` | Out-Null; `
	if len(sn.DNS) > 0 {
		ps += fmt.Sprintf(`Set-DnsClientServerAddress -InterfaceIndex $a.ifIndex -ServerAddresses '%s'; `, strings.Join(sn.DNS, "','"))
	} else {
		ps += `Set-DnsClientServerAddress -InterfaceIndex $a.ifIndex -ResetServerAddresses; `
	}
	ps += `exit 0`
	return `powershell.exe -NoProfile -ExecutionPolicy Bypass -Command "` + ps + `"`
}

// netbiosName, when not empty, is a computer name with special characters (e.g. "6N-01(D)") that
// Windows Setup cannot take: it is written as the NetBIOS name and shows after the next restart.
func renderSetupComplete(base, token string, sn *staticNet, drivers []driverPkg, netbiosName string) string {
	lines := []string{
		`@echo off`,
		`setlocal`,
		`set DIR=%ProgramData%\AlphaDeploy`,
		`set LOG=%DIR%\deploy.log`,
		`set BASE=` + base,
		`set TOKEN=` + token,
		`mkdir "%DIR%" >nul 2>&1`,
		`echo [%DATE% %TIME%] start >> "%LOG%"`,
	}
	if netbiosName != "" {
		// '"' is never in a stored name (computerNameError); '%' must be doubled in a batch file.
		lines = append(lines,
			`reg add "HKLM\SYSTEM\CurrentControlSet\Control\ComputerName\ComputerName" /v ComputerName /t REG_SZ /d "`+
				strings.ReplaceAll(netbiosName, "%", "%%")+`" /f >nul 2>&1`,
			`echo [%DATE% %TIME%] computer name set, exit %ERRORLEVEL% (shows after restart) >> "%LOG%"`,
		)
	}
	lines = append(lines,
		`rem The answer files hold the admin password: remove them.`,
		`del /f /q "%WINDIR%\Panther\unattend.xml" "%WINDIR%\Panther\unattend-original.xml" "%WINDIR%\Panther\Unattend\unattend.xml" "%WINDIR%\System32\Sysprep\unattend.xml" >nul 2>&1`,
		`if /i not "%~f0"=="%DIR%\firstboot.cmd" copy /y "%~f0" "%DIR%\firstboot.cmd" >nul`,
		`set /a N=0`,
		`:net`,
		`set /a N+=1`,
		`curl.exe -s -f -m 15 -o nul "%BASE%/api/v1/pxe/r/%TOKEN%?status=windows_ready&host=%COMPUTERNAME%" && goto online`,
		`if %N% GEQ 12 goto later`,
		`ping -n 16 127.0.0.1 >nul`,
		`goto net`,
		`:online`,
		`echo [%DATE% %TIME%] online >> "%LOG%"`,
		`curl.exe -s -f -m 900 -o "%DIR%\AlphaSetup.exe" "%BASE%/api/v1/pxe/tracker/%TOKEN%"`,
		`if errorlevel 1 goto nosetup`,
		`"%DIR%\AlphaSetup.exe" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /LOG="%DIR%\tracker-setup.log"`,
		`set RC=%ERRORLEVEL%`,
		`echo [%DATE% %TIME%] tracker setup exit %RC% >> "%LOG%"`,
		`if not "%RC%"=="0" goto setupfail`,
		`curl.exe -s -m 15 -o nul "%BASE%/api/v1/pxe/r/%TOKEN%?status=installed&host=%COMPUTERNAME%"`,
		`del /f /q "%DIR%\AlphaSetup.exe" >nul 2>&1`,
		`schtasks /delete /tn AlphaDeployFirstBoot /f >nul 2>&1`,
	)
	// Drivers were added to this Windows by DISM during setup (install.cmd); report the result.
	lines = append(lines, driverReportLines(drivers)...)
	if sn != nil {
		lines = append(lines,
			`echo [%DATE% %TIME%] switching to static IP `+sn.IP+` >> "%LOG%"`,
			staticIPCommand(sn),
			`echo [%DATE% %TIME%] static IP exit %ERRORLEVEL% >> "%LOG%"`,
		)
	}
	lines = append(lines,
		`exit /b 0`,
		`:nosetup`,
		`curl.exe -s -m 15 -o nul "%BASE%/api/v1/pxe/r/%TOKEN%?status=failed&msg=tracker_download_failed&host=%COMPUTERNAME%"`,
		`goto later`,
		`:setupfail`,
		`curl.exe -s -m 15 -o nul "%BASE%/api/v1/pxe/r/%TOKEN%?status=failed&msg=tracker_setup_exit_%RC%&host=%COMPUTERNAME%"`,
		`:later`,
		`echo [%DATE% %TIME%] will retry >> "%LOG%"`,
		`schtasks /create /tn AlphaDeployFirstBoot /ru SYSTEM /sc minute /mo 15 /rl highest /tr "cmd /c \"%DIR%\firstboot.cmd\"" /f >nul 2>&1`,
		`exit /b 0`,
		`:drvrep`,
		`set /a DI+=1`,
		`curl.exe -s -m 15 -o nul "%BASE%/api/v1/pxe/r/%TOKEN%?status=drivers&n=%DN%&i=%DI%&last=%1.exe&code=%2"`,
		`goto :eof`,
	)
	return strings.Join(lines, "\r\n") + "\r\n"
}
