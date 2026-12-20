#!/usr/bin/env bash
# Cross-compile portable Windows amd64 PhoneBoxPanel.exe (WebView2 shell + rail UI).
# Syncs desk www from android assets and injects the agent proxy bridge before embed.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO="$(cd "$ROOT/../.." && pwd)"
OUT="${1:-$ROOT/PhoneBoxPanel.exe}"
WWW_SRC="${REPO}/android/app/src/main/assets/www"
WWW_DST="${ROOT}/phonebox-www"
export PATH="${GOTOOLCHAIN_PATH:-/usr/local/go-panel/go/bin}:/usr/local/go/bin:${PATH}"

if [[ ! -f "$WWW_SRC/index.html" ]]; then
  echo "missing panel www at $WWW_SRC" >&2
  exit 1
fi

rm -rf "$WWW_DST"
mkdir -p "$WWW_DST"
cp -a "$WWW_SRC"/. "$WWW_DST"/
rm -f "$WWW_DST/www.zip"
cp -f "$ROOT/ehd-bridge.js" "$WWW_DST/ehd-bridge.js"
python3 - "$WWW_DST/index.html" <<'PY'
import sys
from pathlib import Path
p = Path(sys.argv[1])
t = p.read_text(encoding='utf-8')
if 'ehd-bridge.js' not in t:
    t = t.replace(
        '<script src="compat.js"></script>',
        '<script src="ehd-bridge.js"></script>\n<script src="compat.js"></script>',
    )
    p.write_text(t, encoding='utf-8')
PY

cd "$ROOT"
GOOS=windows GOARCH=amd64 CGO_ENABLED=0 go build -trimpath -ldflags="-s -w -H windowsgui" -o "$OUT" .
echo "Built $OUT ($(du -h "$OUT" | awk '{print $1}'))"
