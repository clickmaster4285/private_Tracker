#!/usr/bin/env bash
# Wrapper so build-installer.sh (Git Bash) can bundle VCRUNTIME140 into publish/windows.
set -euo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
OUT_DIR="${1:?usage: ensure-vpx-native.sh <publish-windows-dir>}"

if command -v powershell.exe >/dev/null 2>&1; then
  powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$(cygpath -w "$SCRIPT_DIR/ensure-vpx-native.ps1" 2>/dev/null || echo "$SCRIPT_DIR/ensure-vpx-native.ps1")" -OutDir "$(cygpath -w "$OUT_DIR" 2>/dev/null || echo "$OUT_DIR")"
  exit $?
fi

if command -v pwsh >/dev/null 2>&1; then
  pwsh -NoProfile -ExecutionPolicy Bypass -File "$SCRIPT_DIR/ensure-vpx-native.ps1" -OutDir "$OUT_DIR"
  exit $?
fi

# No PowerShell (Linux build host, often offline): bundle vc_redist.x64/x86.exe from a local
# cache. The installer + VcRedistBootstrap install the system VC++ runtime from {app}\redist;
# without it the tracker cannot start on a clean PC, so a missing x64 redist fails the bake.
# Cache: $ALPHA_VC_REDIST_DIR, else client/obj/vc-redist-cache (same cache the .ps1 uses).
# Fill it once from https://aka.ms/vs/17/release/vc_redist.x64.exe (+ x86).
PROJECT_DIR="$(cd "$SCRIPT_DIR/.." && pwd)"
CACHE_DIR="${ALPHA_VC_REDIST_DIR:-$PROJECT_DIR/obj/vc-redist-cache}"
mkdir -p "$OUT_DIR/redist"
echo "  PowerShell not found; bundling vc_redist from $CACHE_DIR (app-local CRT DLLs skipped)"
for name in vc_redist.x64.exe vc_redist.x86.exe; do
  dest="$OUT_DIR/redist/$name"
  src="$CACHE_DIR/$name"
  if [ -f "$dest" ] && [ "$(stat -c %s "$dest")" -gt 1048576 ]; then
    echo "  ✓ $name (already present)"
  elif [ -f "$src" ] && [ "$(stat -c %s "$src")" -gt 1048576 ]; then
    cp -f "$src" "$dest"
    echo "  ✓ $name ($(($(stat -c %s "$dest") / 1048576)) MB, from cache)"
  elif [ "$name" = vc_redist.x64.exe ]; then
    echo "ERROR: ensure-vpx-native: $name not found in $CACHE_DIR — the tracker cannot start on a" >&2
    echo "       clean PC without it. Download https://aka.ms/vs/17/release/$name into that folder." >&2
    exit 1
  else
    echo "  WARN: $name not in $CACHE_DIR (optional)" >&2
  fi
done
exit 0
