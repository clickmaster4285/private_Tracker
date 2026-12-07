#!/usr/bin/env bash
# Bundles restic.exe (PC Backup engine, BackupWorker) into <publish-windows>/Service/tools/.
# The version and SHA-256 are pinned: a different download fails the bake instead of shipping
# an unknown binary that runs as SYSTEM on every PC. restic is BSD-2-Clause — its licence text is
# shipped next to the exe as required.
#
# Bump: set RESTIC_VERSION + RESTIC_ZIP_SHA256 from https://github.com/restic/restic/releases
# (SHA256SUMS of restic_<ver>_windows_amd64.zip).
set -euo pipefail
OUT_DIR="${1:?usage: ensure-restic.sh <publish-windows-dir>}"
RESTIC_VERSION="0.20.0"
RESTIC_ZIP_SHA256="bba9061c3dce081701ab353ec8cb73a78be73b71a538aad560f2d1067602b7fe"

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
CACHE_DIR="$SCRIPT_DIR/.cache/restic-$RESTIC_VERSION"
ZIP="$CACHE_DIR/restic_${RESTIC_VERSION}_windows_amd64.zip"
DEST="$OUT_DIR/Service/tools"
mkdir -p "$CACHE_DIR" "$DEST"

sha_ok() { [ -f "$ZIP" ] && [ "$(sha256sum "$ZIP" | cut -d' ' -f1)" = "$RESTIC_ZIP_SHA256" ]; }

if ! sha_ok; then
  echo "  Downloading restic $RESTIC_VERSION..."
  curl -fsSL -o "$ZIP.part" \
    "https://github.com/restic/restic/releases/download/v$RESTIC_VERSION/restic_${RESTIC_VERSION}_windows_amd64.zip"
  mv -f "$ZIP.part" "$ZIP"
  if ! sha_ok; then
    echo "ERROR: restic zip SHA-256 mismatch — refusing to bundle it." >&2
    rm -f "$ZIP"
    exit 1
  fi
fi

TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT
unzip -q -o "$ZIP" -d "$TMP"
EXE="$(find "$TMP" -maxdepth 1 -name 'restic*.exe' | head -1)"
if [ -z "$EXE" ] || [ ! -s "$EXE" ]; then
  echo "ERROR: restic.exe not found in $ZIP" >&2
  exit 1
fi
cp -f "$EXE" "$DEST/restic.exe"

LICENSE="$CACHE_DIR/LICENSE"
if [ ! -s "$LICENSE" ]; then
  curl -fsSL -o "$LICENSE" "https://raw.githubusercontent.com/restic/restic/v$RESTIC_VERSION/LICENSE"
fi
cp -f "$LICENSE" "$DEST/restic-LICENSE.txt"
echo "  ✓ restic $RESTIC_VERSION → $DEST/restic.exe"
