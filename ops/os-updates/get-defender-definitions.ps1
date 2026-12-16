<#
Downloads Microsoft's newest Defender definition package (mpam-fe.exe) for the offline update
source of the Alpha server.

Run it on ANY PC that has internet (it does not have to be the server), then put the file into
the server's updates folder:   <server>\updates\defender\mpam-fe.exe
Every PC picks it up by itself within about 30 minutes. Run it daily if you can.

  .\get-defender-definitions.ps1                                  # saves into .\defender
  .\get-defender-definitions.ps1 -Destination D:\server\updates\defender
  .\get-defender-definitions.ps1 -Destination E:\                 # a USB stick to carry to the server

Windows updates (.msu) are not downloaded by this script: get them by KB number from
https://www.catalog.update.microsoft.com and copy them into <server>\updates\windows
(or updates\windows\<build> to give a file only to PCs on that Windows build, e.g. 19045).
#>
param(
    [string]$Destination = (Join-Path $PSScriptRoot 'defender'),
    [ValidateSet('x64', 'x86', 'arm64')][string]$Arch = 'x64'
)
$ErrorActionPreference = 'Stop'

# Microsoft's permanent link to the full definition package.
$url = "https://go.microsoft.com/fwlink/?LinkID=121721&arch=$Arch"
$name = if ($Arch -eq 'x64') { 'mpam-fe.exe' } else { "mpam-fe-$Arch.exe" }

New-Item -ItemType Directory -Force -Path $Destination | Out-Null
$tmp = Join-Path $Destination ($name + '.download')
$final = Join-Path $Destination $name

Write-Host "Downloading $name from Microsoft ..."
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$ProgressPreference = 'SilentlyContinue'
Invoke-WebRequest -Uri $url -OutFile $tmp -UseBasicParsing

# Only a file Microsoft signed is kept (the PCs check this again before they run it).
$sig = Get-AuthenticodeSignature -FilePath $tmp
if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation') {
    Remove-Item -LiteralPath $tmp -Force
    throw "The downloaded file is not signed by Microsoft (status: $($sig.Status)). Nothing was saved."
}

Move-Item -LiteralPath $tmp -Destination $final -Force
$item = Get-Item -LiteralPath $final
$ver = $item.VersionInfo.ProductVersion
Write-Host ("Saved {0}  ({1:N0} MB, definitions {2})" -f $final, ($item.Length / 1MB), $ver)
Write-Host "Put this file into the server's  updates\defender  folder (replace the old one)."
