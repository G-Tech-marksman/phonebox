#!/usr/bin/env bash
# Verify a PhoneBox APK is safe to publish / install-update over the pinned fork key.
# Usage: tools/verify-phonebox-apk.sh path/to/PhoneBox.apk [path/to/previous.apk]
set -euo pipefail

APK="${1:?usage: $0 PhoneBox.apk [previous.apk]}"
PREV="${2:-}"
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
EXPECTED_FILE="$ROOT/android/signing/EXPECTED_CERT_SHA256"
EXPECTED="$(grep -E '^[0-9a-f]{64}$' "$EXPECTED_FILE" | head -1)"
if [[ -z "$EXPECTED" ]]; then
  echo "FAIL: missing expected cert in $EXPECTED_FILE" >&2
  exit 1
fi

if ! command -v apksigner >/dev/null 2>&1; then
  if [[ -n "${ANDROID_HOME:-}${ANDROID_SDK_ROOT:-}" ]]; then
    SDK="${ANDROID_HOME:-$ANDROID_SDK_ROOT}"
    APKSIGNER="$(ls -1 "$SDK"/build-tools/*/apksigner 2>/dev/null | sort -V | tail -1 || true)"
  fi
  if [[ -z "${APKSIGNER:-}" ]]; then
    echo "FAIL: apksigner not on PATH (set ANDROID_HOME)" >&2
    exit 1
  fi
else
  APKSIGNER=apksigner
fi

VERIFY_OUT="$("$APKSIGNER" verify --print-certs -v "$APK" 2>&1)"
echo "$VERIFY_OUT" | grep -q 'Verified using v1 scheme (JAR signing): true' || {
  echo "FAIL: v1 signature missing" >&2; exit 1; }
echo "$VERIFY_OUT" | grep -q 'Verified using v2 scheme (APK Signature Scheme v2): true' || {
  echo "FAIL: v2 signature missing" >&2; exit 1; }
if echo "$VERIFY_OUT" | grep -q 'Verified using v3 scheme (APK Signature Scheme v3): true'; then
  echo "FAIL: v3 signing enabled (gtech.19-compatible publishes use v1+v2 only)" >&2
  exit 1
fi

GOT="$(echo "$VERIFY_OUT" | awk '/Signer #1 certificate SHA-256 digest:/{print $NF; exit}')"
GOT="${GOT,,}"
if [[ "$GOT" != "$EXPECTED" ]]; then
  echo "FAIL: signer SHA-256 $GOT != pinned $EXPECTED" >&2
  echo "Refusing to publish a key rotation — updates would require uninstall." >&2
  exit 1
fi

python3 - "$APK" <<'PY'
import sys, zipfile
apk = sys.argv[1]
with zipfile.ZipFile(apk) as z:
    info = z.getinfo("resources.arsc")
    if info.compress_type != 0:
        print(f"FAIL: resources.arsc compress_type={info.compress_type} (must be STORED=0)", file=sys.stderr)
        sys.exit(1)
print(f"OK: resources.arsc STORED size={info.file_size}")
PY

if [[ -n "$PREV" ]]; then
  PREV_OUT="$("$APKSIGNER" verify --print-certs "$PREV" 2>&1)"
  PREV_GOT="$(echo "$PREV_OUT" | awk '/Signer #1 certificate SHA-256 digest:/{print $NF; exit}')"
  PREV_GOT="${PREV_GOT,,}"
  if [[ "$PREV_GOT" != "$GOT" ]]; then
    echo "FAIL: new APK cert $GOT does not match previous APK cert $PREV_GOT" >&2
    echo "Update-over-install would fail (INSTALL_FAILED_UPDATE_INCOMPATIBLE)." >&2
    exit 1
  fi
  echo "OK: cert matches previous APK (update path)"
fi

echo "OK: $APK signer=$GOT v1+v2 pinned"
