#!/usr/bin/env bash
# Cross-compile portable PhoneBoxPanel.exe (WebView2 + local HTTP panel).
# UX port of gtech-it windows-panel-v1.0.22 (Phonebox rail / menus / pair+claim / proxy).
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO="$(cd "$ROOT/../.." && pwd)"
WWW_SRC="${WWW_SRC:-$REPO/android/app/src/main/assets/www}"
OUT="${1:-$ROOT/PhoneBoxPanel.exe}"
export PATH="/usr/local/go/bin:${PATH}"
export GOTOOLCHAIN="${GOTOOLCHAIN:-auto}"

if [[ ! -d "$WWW_SRC" ]]; then
  echo "missing PhoneBox www assets: $WWW_SRC" >&2
  exit 1
fi

BRIDGE_JS="$ROOT/ehd-bridge.js"
BRIDGE_SRC_TXT="$ROOT/EHD_SOURCE.txt"
rm -rf "$ROOT/phonebox-www"
mkdir -p "$ROOT/phonebox-www"
cp -a "$WWW_SRC"/. "$ROOT/phonebox-www/"
if [[ -f "$BRIDGE_JS" ]]; then
  cp -f "$BRIDGE_JS" "$ROOT/phonebox-www/ehd-bridge.js"
fi
if [[ -f "$BRIDGE_SRC_TXT" ]]; then
  cp -f "$BRIDGE_SRC_TXT" "$ROOT/phonebox-www/EHD_SOURCE.txt"
fi

cd "$ROOT"
GOOS=windows GOARCH=amd64 CGO_ENABLED=0 go build -trimpath -ldflags="-s -w -H windowsgui" -o "$OUT" .
echo "Built $OUT ($(du -h "$OUT" | awk '{print $1}'))"
