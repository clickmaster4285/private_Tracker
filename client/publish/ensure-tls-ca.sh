#!/usr/bin/env bash
# Bake the organisation TLS root CA (public certificate only) into publish/windows/tls/
# so the Windows installer can trust the nginx HTTPS certificate silently
# (installer-windows.iss → InstallOrgTlsCa → certutil -addstore Root).
#
# CA source, first match wins:
#   1. ALPHA_TLS_CA_FILE (environment, then client/.env)   — "none" = do not bundle
#   2. client/certs/rootCA.pem
#   3. $(mkcert -CAROOT)/rootCA.pem
#   4. %LOCALAPPDATA%/mkcert/rootCA.pem
#
# ALPHA_SERVER_URL=https://… with no CA found fails the bake: the installed PCs would
# not trust the server and every login would fail with "SSL connection could not be
# established". For a publicly trusted certificate set ALPHA_TLS_CA_FILE=none.
#
# Extra CAs (e.g. the FortiGate SSL-inspection CA) are ALSO trusted on every PC:
#   every *.pem / *.cer / *.crt in client/certs/extra/, plus ALPHA_TLS_EXTRA_CA_FILES
#   (environment, then client/.env; several paths separated by ';'). They are copied to
#   publish/windows/tls/extra/<name>.pem and the installer adds each one to LocalMachine\Root.
#
# ⚠️ Only public certificates are ever copied. A file containing a PRIVATE KEY is refused.
set -euo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PROJECT_DIR="$(cd "$SCRIPT_DIR/.." && pwd)"
OUT_DIR="${1:?usage: ensure-tls-ca.sh <publish-windows-dir>}"
TLS_DIR="$OUT_DIR/tls"
ENV_FILE="$PROJECT_DIR/.env"

# Always start clean so a stale CA from an earlier bake can never ship.
rm -rf "$TLS_DIR"

env_value() {
  local key="$1"
  [ -f "$ENV_FILE" ] || return 0
  grep -E "^[[:space:]]*${key}=" "$ENV_FILE" | tail -n 1 | sed -E "s/^[[:space:]]*${key}=//; s/[[:space:]]+$//; s/^[\"']//; s/[\"']$//" | tr -d '\r' || true   # key absent → empty, not a pipefail exit
}

# ── Extra CAs (independent of the main root CA below) ─────────────────────────
bundle_extra() {
  local src="$1" name out
  [ -f "$src" ] || { echo "  FAILED: extra CA $src not found." >&2; exit 1; }
  if grep -q "PRIVATE KEY" "$src"; then
    echo "  FAILED: $src contains a PRIVATE KEY — refusing to bundle it." >&2; exit 1
  fi
  name="$(basename "$src")"; name="${name%.*}"
  out="$TLS_DIR/extra/$name.pem"
  mkdir -p "$TLS_DIR/extra"
  if grep -q "BEGIN CERTIFICATE" "$src"; then
    tr -d '\r' < "$src" > "$out"
  elif command -v openssl >/dev/null 2>&1 && openssl x509 -inform DER -in "$src" -out "$out" 2>/dev/null; then
    :  # binary (DER) certificate converted to PEM
  else
    echo "  FAILED: $src is not a certificate (PEM or DER)." >&2; exit 1
  fi
  echo "  TLS CA: extra CA bundled $src → $out"
}
EXTRA_LIST="${ALPHA_TLS_EXTRA_CA_FILES:-$(env_value ALPHA_TLS_EXTRA_CA_FILES)}"
shopt -s nullglob
for f in "$PROJECT_DIR"/certs/extra/*.pem "$PROJECT_DIR"/certs/extra/*.cer "$PROJECT_DIR"/certs/extra/*.crt; do
  bundle_extra "$f"
done
shopt -u nullglob
if [ -n "$EXTRA_LIST" ]; then
  IFS=';' read -ra EXTRA_ARR <<< "$EXTRA_LIST"
  for f in "${EXTRA_ARR[@]}"; do
    f="$(echo "$f" | sed -E 's/^[[:space:]]+|[[:space:]]+$//g')"
    [ -n "$f" ] && bundle_extra "$(cygpath -u "$f" 2>/dev/null || echo "$f")"
  done
fi

SERVER_URL="${ALPHA_SERVER_URL:-$(env_value ALPHA_SERVER_URL)}"
CA_FILE="${ALPHA_TLS_CA_FILE:-$(env_value ALPHA_TLS_CA_FILE)}"

if [ "$(echo "$CA_FILE" | tr '[:upper:]' '[:lower:]')" = "none" ]; then
  echo "  TLS CA: ALPHA_TLS_CA_FILE=none — not bundling a root CA"
  exit 0
fi

if [ -z "$CA_FILE" ]; then
  CANDIDATES=("$PROJECT_DIR/certs/rootCA.pem")
  if command -v mkcert >/dev/null 2>&1; then
    CAROOT="$(mkcert -CAROOT 2>/dev/null | tr -d '\r' || true)"
    [ -z "$CAROOT" ] || CANDIDATES+=("$(cygpath -u "$CAROOT" 2>/dev/null || echo "$CAROOT")/rootCA.pem")
  fi
  if [ -n "${LOCALAPPDATA:-}" ]; then
    CANDIDATES+=("$(cygpath -u "$LOCALAPPDATA" 2>/dev/null || echo "$LOCALAPPDATA")/mkcert/rootCA.pem")
  fi
  for c in "${CANDIDATES[@]}"; do
    if [ -f "$c" ]; then CA_FILE="$c"; break; fi
  done
else
  CA_FILE="$(cygpath -u "$CA_FILE" 2>/dev/null || echo "$CA_FILE")"
fi

IS_HTTPS=false
case "$(echo "$SERVER_URL" | tr '[:upper:]' '[:lower:]')" in
  https://*) IS_HTTPS=true ;;
esac

if [ -z "$CA_FILE" ] || [ ! -f "$CA_FILE" ]; then
  if [ "$IS_HTTPS" = true ]; then
    echo "  FAILED: ALPHA_SERVER_URL=$SERVER_URL is HTTPS but no root CA was found." >&2
    echo "    Set ALPHA_TLS_CA_FILE in client/.env to your rootCA.pem (public cert only)," >&2
    echo "    or ALPHA_TLS_CA_FILE=none if the server certificate is publicly trusted." >&2
    exit 1
  fi
  echo "  TLS CA: none found and server URL is not HTTPS — skipping"
  exit 0
fi

if grep -q "PRIVATE KEY" "$CA_FILE"; then
  echo "  FAILED: $CA_FILE contains a PRIVATE KEY — refusing to bundle it." >&2
  echo "    Point ALPHA_TLS_CA_FILE at rootCA.pem, never rootCA-key.pem." >&2
  exit 1
fi
if ! grep -q "BEGIN CERTIFICATE" "$CA_FILE"; then
  echo "  FAILED: $CA_FILE is not a PEM certificate (no BEGIN CERTIFICATE)." >&2
  exit 1
fi

mkdir -p "$TLS_DIR"
cp "$CA_FILE" "$TLS_DIR/rootCA.pem"
echo "  TLS CA: bundled $CA_FILE → $TLS_DIR/rootCA.pem"
