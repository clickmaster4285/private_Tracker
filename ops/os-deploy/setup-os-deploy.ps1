#Requires -RunAsAdministrator
<#
.SYNOPSIS
  One-time preparation of the Alpha server for OS Deployment (network install of Windows on new PCs).

.DESCRIPTION
  1. Copies the Windows ISO contents to <DeployDir>\windows
  2. Downloads the boot programs (iPXE snponly.efi / ipxe.efi / undionly.kpxe + wimboot) to <DeployDir>\boot
  3. Creates a local account "AlphaDeploy" (random password) and shares <DeployDir>\windows READ-ONLY
     to it as \\<server>\AlphaDeploy  (Windows Setup on the new PCs reads install.wim from there)
  4. Opens Windows Firewall: UDP 67, 4011 (network-boot requests), UDP 69 (TFTP), TCP 445 (share)
     and the API port, all limited to the local network
  5. Prints the lines to put in server\.env

  Run again with a new ISO to replace the Windows files (the account password is then reset too).

.EXAMPLE
  .\setup-os-deploy.ps1 -IsoPath D:\ISO\Win11_24H2_English_x64.iso -ServerIP 192.168.50.248
#>
param(
    [Parameter(Mandatory = $true)][string]$IsoPath,
    [Parameter(Mandatory = $true)][string]$ServerIP,
    [string]$DeployDir = 'D:\AlphaDeploy',
    [int]$ApiPort = 8000,
    [string]$ShareName = 'AlphaDeploy',
    [string]$AccountName = 'AlphaDeploy',
    [switch]$SkipCopy,
    [string]$PeAgent = (Join-Path $PSScriptRoot '..\..\server\bin\alpha-pe.exe')
)
$ErrorActionPreference = 'Stop'

function Step($m) { Write-Host "`n==> $m" -ForegroundColor Cyan }

if (-not (Test-Path $IsoPath)) { throw "ISO not found: $IsoPath" }
$winDir  = Join-Path $DeployDir 'windows'
$bootDir = Join-Path $DeployDir 'boot'
$tftpDir = Join-Path $DeployDir 'tftp'
New-Item -ItemType Directory -Force -Path $winDir, $bootDir, $tftpDir | Out-Null

# ── 1. Windows files ────────────────────────────────────────────────────────
if ($SkipCopy -and (Test-Path "$winDir\sources\setup.exe")) {
    Step "Windows files already in $winDir (SkipCopy)"
} else {
Step "Copying Windows files from $IsoPath (several GB, takes a few minutes)"
$img = Mount-DiskImage -ImagePath (Resolve-Path $IsoPath) -PassThru
try {
    $letter = ($img | Get-Volume).DriveLetter
    if (-not $letter) { throw 'The ISO did not get a drive letter.' }
    robocopy "$($letter):\" $winDir /MIR /R:2 /W:2 /NFL /NDL /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy failed ($LASTEXITCODE)" }
} finally {
    Dismount-DiskImage -ImagePath (Resolve-Path $IsoPath) | Out-Null
}
}
attrib -R "$winDir\*" /S /D | Out-Null
foreach ($f in 'sources\setup.exe', 'sources\boot.wim', 'boot\bcd', 'boot\boot.sdi') {
    if (-not (Test-Path (Join-Path $winDir $f))) { throw "The ISO has no $f - is it a Windows 10/11 x64 ISO?" }
}
if (-not ((Test-Path "$winDir\sources\install.wim") -or (Test-Path "$winDir\sources\install.esd"))) {
    throw 'The ISO has no sources\install.wim / install.esd.'
}
Write-Host 'Editions in this ISO (use one of these names in the web Settings):'
$installImg = @("$winDir\sources\install.wim", "$winDir\sources\install.esd") | Where-Object { Test-Path $_ } | Select-Object -First 1
$lang = 'en-US'
$names = @()
try {
    $editions = @(Get-WindowsImage -ImagePath $installImg -ErrorAction Stop)
    $names = $editions | ForEach-Object { $_.ImageName }
    $first = Get-WindowsImage -ImagePath $installImg -Index $editions[0].ImageIndex -ErrorAction Stop
    if ($first.Languages) { $lang = @($first.Languages)[0] }
} catch {
    Write-Warning "Get-WindowsImage failed ($_), trying dism.exe"
    $info = & dism.exe /English /Get-WimInfo "/WimFile:$installImg" 2>&1
    $names = $info | Where-Object { $_ -match '^Name : ' } | ForEach-Object { ($_ -replace '^Name : ', '').Trim() }
    $info1 = & dism.exe /English /Get-WimInfo "/WimFile:$installImg" /Index:1 2>&1
    $li = [array]::IndexOf($info1, ($info1 | Where-Object { $_ -match '^Languages' } | Select-Object -First 1))
    if ($li -ge 0 -and $info1[$li + 1] -match '([a-z]{2}-[A-Z]{2})') { $lang = $Matches[1] }
}
$names | ForEach-Object { Write-Host "   $_" }
Write-Host "ISO language: $lang"
$names | ConvertTo-Json | Set-Content -Encoding UTF8 (Join-Path $DeployDir 'editions.json')

# ── 2. Boot programs ────────────────────────────────────────────────────────
Step "Downloading boot programs to $bootDir"
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$downloads = @{
    'snponly.efi'   = 'https://boot.ipxe.org/x86_64-efi/snponly.efi'
    'ipxe.efi'      = 'https://boot.ipxe.org/x86_64-efi/ipxe.efi'
    'undionly.kpxe' = 'https://boot.ipxe.org/undionly.kpxe'
    'wimboot'       = 'https://github.com/ipxe/wimboot/releases/latest/download/wimboot'
}
$missing = @()
foreach ($name in $downloads.Keys) {
    $dest = Join-Path $bootDir $name
    if ((Test-Path $dest) -and (Get-Item $dest).Length -ge 10KB) { Write-Host "   $name already there"; continue }
    try {
        Invoke-WebRequest -Uri $downloads[$name] -OutFile $dest -UseBasicParsing
        if ((Get-Item $dest).Length -lt 10KB) { throw 'file too small' }
        Write-Host "   $name OK"
    } catch {
        $missing += $name
        Write-Warning "   $name could not be downloaded ($($downloads[$name])): $_"
    }
}
if ($missing) { Write-Warning "Download these by hand into ${bootDir}: $($missing -join ', ')" }

# ── 2b. Secure Boot network boot (Microsoft's signed boot manager + Windows Setup over TFTP) ──
Step "Building the Secure Boot network-boot files in $tftpDir"
if (-not (Test-Path $PeAgent)) { throw "Alpha helper not found: $PeAgent (build it: go build -o server\bin\alpha-pe.exe ./cmd/pe-agent)" }
$tBoot = Join-Path $tftpDir 'Boot'
New-Item -ItemType Directory -Force -Path $tBoot | Out-Null
# Boot manager resources (fonts, language files) from the ISO's EFI folder.
robocopy (Join-Path $winDir 'efi\microsoft\boot') $tBoot /E /R:1 /W:1 /NFL /NDL /NP /XF bcd BCD | Out-Null
robocopy (Join-Path $winDir 'efi\microsoft\boot\fonts') (Join-Path $tftpDir 'EFI\Microsoft\Boot\Fonts') /E /R:1 /W:1 /NFL /NDL /NP | Out-Null
Copy-Item -Force (Join-Path $winDir 'efi\boot\bootx64.efi') (Join-Path $tftpDir 'bootmgfw.efi')
Copy-Item -Force (Join-Path $winDir 'boot\boot.sdi') (Join-Path $tBoot 'boot.sdi')
$sig = Get-AuthenticodeSignature (Join-Path $tftpDir 'bootmgfw.efi')
Write-Host "   Boot manager signature: $($sig.Status) - $($sig.SignerCertificate.Subject)"
Write-Host "   Signed by: $($sig.SignerCertificate.Issuer)"

# BCD for a RAM-disk boot of boot.wim over TFTP (fast: 1456-byte blocks, window of 16).
$bcd = Join-Path $tBoot 'BCD'
Remove-Item -Force $bcd -ErrorAction SilentlyContinue
function Bcd([string[]]$a) {
    $out = & bcdedit.exe /store $bcd @a 2>&1
    if ($LASTEXITCODE -ne 0) { throw "bcdedit $($a -join ' ') failed: $out" }
    return $out
}
& bcdedit.exe /createstore $bcd | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'bcdedit /createstore failed' }
Bcd @('/create', '{ramdiskoptions}', '/d', 'Alpha OS Deployment') | Out-Null
Bcd @('/set', '{ramdiskoptions}', 'ramdisksdidevice', 'boot') | Out-Null
Bcd @('/set', '{ramdiskoptions}', 'ramdisksdipath', '\Boot\boot.sdi') | Out-Null
Bcd @('/set', '{ramdiskoptions}', 'ramdisktftpblocksize', '1456') | Out-Null
Bcd @('/set', '{ramdiskoptions}', 'ramdisktftpwindowsize', '16') | Out-Null
$created = Bcd @('/create', '/d', 'Alpha OS Deployment', '/application', 'osloader')
$guid = ([regex]'\{[0-9a-fA-F-]{36}\}').Match(($created -join ' ')).Value
if (-not $guid) { throw "Could not read the new BCD entry id: $created" }
Bcd @('/set', $guid, 'device', 'ramdisk=[boot]\Boot\boot.wim,{ramdiskoptions}') | Out-Null
Bcd @('/set', $guid, 'osdevice', 'ramdisk=[boot]\Boot\boot.wim,{ramdiskoptions}') | Out-Null
Bcd @('/set', $guid, 'path', '\windows\system32\boot\winload.efi') | Out-Null
Bcd @('/set', $guid, 'systemroot', '\windows') | Out-Null
Bcd @('/set', $guid, 'detecthal', 'Yes') | Out-Null
Bcd @('/set', $guid, 'winpe', 'Yes') | Out-Null
Bcd @('/set', $guid, 'locale', $lang) | Out-Null
Bcd @('/create', '{bootmgr}', '/d', 'Alpha OS Deployment') | Out-Null
Bcd @('/set', '{bootmgr}', 'timeout', '0') | Out-Null
Bcd @('/set', '{bootmgr}', 'default', $guid) | Out-Null
Bcd @('/set', '{bootmgr}', 'displayorder', $guid) | Out-Null
Write-Host "   BCD created ($guid)"

# boot.wim with the Alpha helper: Windows Setup starts alpha-start.cmd instead of Setup.
$wim = Join-Path $tBoot 'boot.wim'
Copy-Item -Force (Join-Path $winDir 'sources\boot.wim') $wim
attrib -R $wim | Out-Null
$bootIndex = (Get-WindowsImage -ImagePath $wim | Where-Object { $_.ImageName -match 'Setup' } | Select-Object -First 1).ImageIndex
if (-not $bootIndex) { $bootIndex = 2 }
$mnt = Join-Path $env:TEMP 'alpha-bootwim-mount'
if (Test-Path $mnt) { & dism.exe /Unmount-Image "/MountDir:$mnt" /Discard | Out-Null; Remove-Item -Recurse -Force $mnt -ErrorAction SilentlyContinue }
New-Item -ItemType Directory -Force -Path $mnt | Out-Null
Mount-WindowsImage -ImagePath $wim -Index $bootIndex -Path $mnt | Out-Null
try {
    $sys32 = Join-Path $mnt 'Windows\System32'
    Copy-Item -Force $PeAgent (Join-Path $sys32 'alpha-pe.exe')
    Set-Content -Encoding ASCII -Path (Join-Path $sys32 'winpeshl.ini') -Value "[LaunchApps]`r`n`"%SYSTEMROOT%\System32\cmd.exe`", `"/c %SYSTEMROOT%\System32\alpha-start.cmd`""
    $start = @"
@echo off
title Alpha AI Tracker - OS Deployment
color 1F
echo Starting the network...
wpeinit
wpeutil InitializeNetwork >nul 2>&1
:run
X:\Windows\System32\alpha-pe.exe http://${ServerIP}:$ApiPort X:\Windows\System32
if errorlevel 3 goto disk
if errorlevel 1 goto again
call X:\Windows\System32\install.cmd
goto :eof
:again
echo Something went wrong. Trying again in 20 seconds...
ping -n 21 127.0.0.1 >nul
goto run
:disk
echo This PC will now start from its own disk.
ping -n 8 127.0.0.1 >nul
wpeutil reboot
"@
    Set-Content -Encoding ASCII -Path (Join-Path $sys32 'alpha-start.cmd') -Value $start
    Dismount-WindowsImage -Path $mnt -Save | Out-Null
} catch {
    Dismount-WindowsImage -Path $mnt -Discard -ErrorAction SilentlyContinue | Out-Null
    throw
}
Remove-Item -Recurse -Force $mnt -ErrorAction SilentlyContinue
Write-Host "   boot.wim ready (index $bootIndex, Alpha helper added)"
# Mark the setup image as the one to boot (a RAM disk boots the WIM's boot index).
if ($bootIndex -ne 2) { Write-Warning "Setup image is index $bootIndex; the RAM-disk boots the WIM's boot index." }

# ── 3. Account + read-only share ────────────────────────────────────────────
Step "Creating account $AccountName and share \\$ServerIP\$ShareName (read-only)"
$chars = (48..57) + (65..90) + (97..122)
$plain = -join (1..24 | ForEach-Object { [char]($chars | Get-Random) })
$secure = ConvertTo-SecureString $plain -AsPlainText -Force
if (Get-LocalUser -Name $AccountName -ErrorAction SilentlyContinue) {
    Set-LocalUser -Name $AccountName -Password $secure -PasswordNeverExpires $true
} else {
    New-LocalUser -Name $AccountName -Password $secure -PasswordNeverExpires -UserMayNotChangePassword `
        -Description 'Alpha OS Deployment (read-only Windows files)' | Out-Null
}
icacls $winDir /grant "${AccountName}:(OI)(CI)RX" /T /C /Q | Out-Null
if (Get-SmbShare -Name $ShareName -ErrorAction SilentlyContinue) { Remove-SmbShare -Name $ShareName -Force }
New-SmbShare -Name $ShareName -Path $winDir -ReadAccess $AccountName | Out-Null

# ── 4. Firewall ─────────────────────────────────────────────────────────────
Step 'Opening the firewall for the local network'
$rules = @(
    @{ Name = 'Alpha OS Deploy - PXE DHCP (UDP 67,4011)'; Protocol = 'UDP'; Port = @(67, 4011) },
    @{ Name = 'Alpha OS Deploy - TFTP (UDP 69)';         Protocol = 'UDP'; Port = @(69) },
    @{ Name = 'Alpha OS Deploy - Windows share (TCP 445)'; Protocol = 'TCP'; Port = @(445) },
    @{ Name = "Alpha OS Deploy - API (TCP $ApiPort)";    Protocol = 'TCP'; Port = @($ApiPort) }
)
foreach ($r in $rules) {
    Get-NetFirewallRule -DisplayName $r.Name -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    New-NetFirewallRule -DisplayName $r.Name -Direction Inbound -Action Allow -Protocol $r.Protocol `
        -LocalPort $r.Port -RemoteAddress LocalSubnet -Profile Any | Out-Null
}
# TFTP sends from a random port: allow the API program's UDP traffic from the LAN too.
$exe = Get-Process -Name 'alpha-ai-server' -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty Path
if ($exe) {
    $n = 'Alpha OS Deploy - API program UDP'
    Get-NetFirewallRule -DisplayName $n -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    New-NetFirewallRule -DisplayName $n -Direction Inbound -Action Allow -Protocol UDP -Program $exe `
        -RemoteAddress LocalSubnet -Profile Any | Out-Null
}

# ── 5. Another network-boot server on the LAN? ──────────────────────────────
if (Get-Service -Name WDSServer -ErrorAction SilentlyContinue | Where-Object Status -eq 'Running') {
    Write-Warning 'Windows Deployment Services (WDSServer) is running on this PC and uses the same ports. Stop it first.'
}

Step 'Done. Add these lines to server\.env, then restart the API AS ADMINISTRATOR:'
@"
PXE_ENABLED=true
PXE_SERVER_IP=$ServerIP
PXE_HTTP_BASE=http://${ServerIP}:$ApiPort
PXE_BOOT_DIR=$bootDir
PXE_SOURCE_DIR=$winDir
PXE_SMB_SHARE=\\$ServerIP\$ShareName
PXE_SMB_USER=$env:COMPUTERNAME\$AccountName
PXE_SMB_PASSWORD=$plain
PXE_LANGUAGE=$lang
PXE_TFTP_DIR=$tftpDir
PXE_UEFI_MODE=signed
"@ | Tee-Object -FilePath (Join-Path $DeployDir 'server-env.txt') | Write-Host -ForegroundColor Yellow
Write-Host "`nThen open the web page Device Specs -> OS Deployment, set the admin password in Settings and switch Network boot on."
