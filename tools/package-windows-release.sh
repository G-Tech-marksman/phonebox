#!/usr/bin/env bash
# Cross-publish the Windows WinExe agent from Linux and, when Wine + Inno Setup are
# available, build PhoneBox-<ver>-win-x64-setup.exe. Always writes a portable
# PhoneBoxAgent-<ver>-win-x64.exe (same binary) plus the zip. Does not touch Android.
#
#   ./tools/package-windows-release.sh 0.9.29-gtech.10 [/path/to/out]
#
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
VER="${1:?version, e.g. 0.9.29-gtech.10}"
OUT="${2:-$root/dist}"
mkdir -p "$OUT"
WIN_OUT="${TMPDIR:-/tmp}/phonebox-win-$VER-$$"
rm -rf "$WIN_OUT"
mkdir -p "$WIN_OUT"

echo "==> Publish Windows WinExe $VER"
dotnet publish "$root/agent/PhoneBox.Agent" -c Release \
  -f net10.0-windows10.0.19041.0 -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:EnableWindowsTargeting=true \
  -p:TargetFrameworks='net10.0-windows10.0.19041.0%3Bnet10.0' \
  -p:Version="$VER" -o "$WIN_OUT" --nologo

exe="$WIN_OUT/PhoneBoxAgent.exe"
notices="$WIN_OUT/THIRD-PARTY-NOTICES.txt"
[[ -f "$exe" ]] || { echo "missing $exe" >&2; exit 1; }
[[ -f "$notices" ]] || { echo "missing $notices" >&2; exit 1; }

# Portable / direct-download EXE (no unzip needed) + zip with notices
cp -f "$exe" "$OUT/PhoneBoxAgent-$VER-win-x64.exe"
(cd "$WIN_OUT" && zip -qr "$OUT/PhoneBoxAgent-$VER-win-x64.zip" .)
echo "  $OUT/PhoneBoxAgent-$VER-win-x64.exe"
echo "  $OUT/PhoneBoxAgent-$VER-win-x64.zip"

# Inno Setup installer via Wine when available
ISCC=""
WINEPREFIX="${WINEPREFIX:-$HOME/.wine-inno}"
if command -v wine >/dev/null 2>&1; then
  for cand in \
    "$WINEPREFIX/drive_c/InnoSetup/ISCC.exe" \
    "$WINEPREFIX/drive_c/Program Files/Inno Setup 7/ISCC.exe" \
    "$WINEPREFIX/drive_c/Program Files/Inno Setup 6/ISCC.exe" \
    "$WINEPREFIX/drive_c/Program Files (x86)/Inno Setup 6/ISCC.exe"
  do
    if [[ -f "$cand" ]]; then ISCC="$cand"; break; fi
  done
fi

if [[ -n "$ISCC" ]]; then
  echo "==> Inno Setup installer via Wine ($ISCC)"
  export WINEPREFIX WINEARCH=win64 WINEDLLOVERRIDES="mscoree,mshtml="
  # Wine paths: Z: maps to /
  wine_exe="Z:${exe}"
  wine_notices="Z:${notices}"
  wine_out="Z:${OUT}"
  wine_iss="Z:${root}/packaging/windows/PhoneBox.iss"
  wine "$ISCC" \
    "/DAppVersion=$VER" \
    "/DSourceExe=$wine_exe" \
    "/DSourceNotices=$wine_notices" \
    "/DOutDir=$wine_out" \
    /Qp "$wine_iss"
  setup="$OUT/PhoneBox-$VER-win-x64-setup.exe"
  [[ -f "$setup" ]] || { echo "Inno did not write $setup" >&2; exit 1; }
  echo "  $setup"
else
  echo "==> Skipping Inno setup.exe (Wine/ISCC not found)"
fi

(cd "$OUT" && sha256sum \
  "PhoneBoxAgent-$VER-win-x64.exe" \
  "PhoneBoxAgent-$VER-win-x64.zip" \
  "PhoneBox-$VER-win-x64-setup.exe" 2>/dev/null \
  > "SHA256SUMS-$VER-windows.txt" || true)
echo "Done. Artifacts in $OUT"
