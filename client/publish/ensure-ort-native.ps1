# Ensure the OnnxRuntime natives sit next to client.exe.
#
# The client uses the DirectML build of ORT (Microsoft.ML.OnnxRuntime.DirectML): the phone worker
# (ScreenGuard) runs on an NVIDIA card when the PC has one; face lock / Face Gate use the CPU provider
# of the same runtime. That onnxruntime.dll LINKS DirectML.dll - without DirectML.dll beside it the
# runtime does not load at all and the face lock breaks on every PC (the 2.4.0 incident). So:
#   * onnxruntime.dll beside client.exe must be the DirectML build (replaced if a stale CPU copy is there),
#   * DirectML.dll must be beside it,
#   (onnxruntime_providers_shared.dll is not needed by the DirectML build),
# otherwise this script FAILS and no installer is built.
param(
    [Parameter(Mandatory = $false)]
    [string]$OutDir = $env:ALPHA_ORT_OUTDIR
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($OutDir)) {
    Write-Error "usage: ensure-ort-native.ps1 -OutDir <dir> (or set ALPHA_ORT_OUTDIR)"
    exit 1
}
$OutDir = $OutDir.TrimEnd('\', '/')
if (-not (Test-Path -LiteralPath $OutDir -PathType Container)) {
    Write-Error "ensure-ort-native: publish dir missing: $OutDir"
    exit 1
}

$nugetRoot = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE ".nuget\packages" }

function Find-InPackage([string]$package, [string]$name, [string]$pathPattern) {
    $root = Join-Path $nugetRoot $package
    if (-not (Test-Path $root)) { return $null }
    $hits = Get-ChildItem -Path $root -Recurse -Filter $name -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match $pathPattern } |
        Sort-Object FullName -Descending
    if ($hits) { return $hits[0].FullName }
    return $null
}

# True when this onnxruntime.dll is the DirectML build (it imports DirectML.dll).
function Test-DmlBuild([string]$path) {
    if (-not (Test-Path -LiteralPath $path)) { return $false }
    $bytes = [System.IO.File]::ReadAllBytes($path)
    $text = [System.Text.Encoding]::ASCII.GetString($bytes)
    return $text.Contains("DirectML.dll")
}

# 1. onnxruntime.dll - the DirectML build, beside client.exe.
$ort = Join-Path $OutDir "onnxruntime.dll"
if (-not (Test-DmlBuild $ort)) {
    $src = @(
        (Join-Path $OutDir "runtimes\win-x64\native\onnxruntime.dll"),
        (Find-InPackage "microsoft.ml.onnxruntime.directml" "onnxruntime.dll" '\\runtimes\\win-x64\\native\\')
    ) | Where-Object { $_ -and (Test-DmlBuild $_) } | Select-Object -First 1
    if (-not $src) {
        Write-Error "ensure-ort-native: no DirectML onnxruntime.dll found (runtimes\win-x64\native or NuGet microsoft.ml.onnxruntime.directml)."
        exit 1
    }
    Copy-Item -LiteralPath $src -Destination $ort -Force
    Write-Host "  onnxruntime.dll = DirectML build (from $src)"
}

# 2. onnxruntime_providers_shared.dll - only the CPU package had it; the DirectML build does not use it.
$shared = Join-Path $OutDir "onnxruntime_providers_shared.dll"

# 3. DirectML.dll - REQUIRED by the DirectML onnxruntime.dll.
$dml = Join-Path $OutDir "DirectML.dll"
$dmlSrc = Find-InPackage "microsoft.ai.directml" "DirectML.dll" '\\bin\\x64-win\\'
if ($dmlSrc -and (-not (Test-Path -LiteralPath $dml) -or (Get-Item -LiteralPath $dml).Length -ne (Get-Item -LiteralPath $dmlSrc).Length)) {
    Copy-Item -LiteralPath $dmlSrc -Destination $dml -Force
    Write-Host "  copied DirectML.dll (from $dmlSrc)"
}

$missing = @()
if (-not (Test-DmlBuild $ort)) { $missing += "onnxruntime.dll (DirectML build)" }
if (-not (Test-Path -LiteralPath $dml)) { $missing += "DirectML.dll" }
if ($missing.Count -gt 0) {
    Write-Error ("ensure-ort-native: missing beside client.exe in {0}: {1} - refusing to continue (the face lock would not load)." -f $OutDir, ($missing -join ", "))
    exit 1
}

Write-Host ("  OK onnxruntime.dll ({0:N0} bytes, DirectML build)" -f (Get-Item -LiteralPath $ort).Length)
if (Test-Path -LiteralPath $shared) { Write-Host "  (onnxruntime_providers_shared.dll present - not used by the DirectML build)" }
Write-Host ("  OK DirectML.dll ({0:N0} bytes)" -f (Get-Item -LiteralPath $dml).Length)
exit 0
