#!/usr/bin/env bash
# Download a pinned LibreHardwareMonitor portable zip into extras/ (and optionally unpack for packaging).
# Usage:
#   ./tools/fetch-librehardwaremonitor.sh              # zip only under extras/LibreHardwareMonitor/
#   ./tools/fetch-librehardwaremonitor.sh --unpack DIR  # also extract into DIR (e.g. publish output)
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# Pin a known release so packaging is reproducible. Bump deliberately when updating.
LHM_VERSION="${PHONEBOX_LHM_VERSION:-0.9.6}"
LHM_TAG="v${LHM_VERSION}"
LHM_URL="${PHONEBOX_LHM_URL:-https://github.com/LibreHardwareMonitor/LibreHardwareMonitor/releases/download/${LHM_TAG}/LibreHardwareMonitor.zip}"
dest_dir="$root/extras/LibreHardwareMonitor"
zip_path="$dest_dir/LibreHardwareMonitor.zip"
mkdir -p "$dest_dir"

unpack=""
while [[ $# -gt 0 ]]; do
  case "$1" in
    --unpack) unpack="${2:?}"; shift 2 ;;
    *) echo "unknown arg: $1" >&2; exit 2 ;;
  esac
done

need_download=1
if [[ -f "$zip_path" && -f "$dest_dir/VERSION" ]]; then
  if [[ "$(tr -d '[:space:]' <"$dest_dir/VERSION")" == "$LHM_VERSION" ]]; then
    need_download=0
  fi
fi

if [[ "$need_download" -eq 1 ]]; then
  echo "==> Fetching LibreHardwareMonitor $LHM_TAG"
  tmp="$(mktemp)"
  curl -fsSL -o "$tmp" "$LHM_URL"
  mv -f "$tmp" "$zip_path"
  printf '%s\n' "$LHM_VERSION" >"$dest_dir/VERSION"
  cat >"$dest_dir/README.md" <<EOF
# LibreHardwareMonitor (bundled)

Pinned portable build **${LHM_VERSION}** from
https://github.com/LibreHardwareMonitor/LibreHardwareMonitor/releases/tag/${LHM_TAG}

PhoneBox reads \`http://127.0.0.1:8085/data.json\` when LHM's remote web server is running.
The Windows agent zip / installer places this folder next to \`PhoneBoxAgent.exe\` as
\`LibreHardwareMonitor/\`. Start \`LibreHardwareMonitor.exe\` as administrator, then
**Options › Remote Web Server › Run** (port **8085**).

Stable download mirror (after publish):
https://github.com/G-Tech-marksman/phonebox/releases/download/downloads/LibreHardwareMonitor.zip

Re-fetch: \`./tools/fetch-librehardwaremonitor.sh\`
EOF
else
  echo "==> LibreHardwareMonitor $LHM_VERSION already present"
fi

if [[ -n "$unpack" ]]; then
  mkdir -p "$unpack"
  rm -rf "$unpack"/*
  unzip -q -o "$zip_path" -d "$unpack"
  echo "  unpacked → $unpack"
fi

echo "  $zip_path"
