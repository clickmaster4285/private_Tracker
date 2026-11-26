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
# ⚠️ Only rootCA.pem is ever copied. A file containing a PRIVATE KEY is refused.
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
