#!/usr/bin/env bash
# Cross-publish Windows artifacts from Linux:
#   - PhoneBox agent (server on the monitored PC): portable EXE + zip + optional Inno setup
#   - PhoneBox panel (desk monitor client, same role as Android APK): portable EXE + zip
# Does not touch Android.
#
#   ./tools/package-windows-release.sh 0.9.29-gtech.11 [/path/to/out]
#
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
VER="${1:?version, e.g. 0.9.29-gtech.11}"
OUT="${2:-$root/dist}"
mkdir -p "$OUT"
WIN_OUT="${TMPDIR:-/tmp}/phonebox-win-$VER-$$"
PANEL_OUT="${TMPDIR:-/tmp}/phonebox-panel-$VER-$$"
rm -rf "$WIN_OUT" "$PANEL_OUT"
mkdir -p "$WIN_OUT" "$PANEL_OUT"

echo "==> Publish Windows agent WinExe $VER"
dotnet publish "$root/agent/PhoneBox.Agent" -c Release \
  -f net10.0-windows10.0.19041.0 -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:EnableWindowsTargeting=true \
  -p:TargetFrameworks='net10.0-windows10.0.19041.0%3Bnet10.0' \
  -p:Version="$VER" -o "$WIN_OUT" --nologo

echo "==> Publish dedicated Hyper-V helper $VER"
dotnet publish "$root/agent/PhoneBox.HyperVHelper" -c Release \
  -f net10.0-windows10.0.19041.0 -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:EnableWindowsTargeting=true \
  -p:Version="$VER" -o "$WIN_OUT" --nologo

exe="$WIN_OUT/PhoneBoxAgent.exe"
helper="$WIN_OUT/PhoneBoxHyperVHelper.exe"
notices="$WIN_OUT/THIRD-PARTY-NOTICES.txt"
[[ -f "$exe" ]] || { echo "missing $exe" >&2; exit 1; }
[[ -f "$helper" ]] || { echo "missing $helper" >&2; exit 1; }
[[ -f "$notices" ]] || { echo "missing $notices" >&2; exit 1; }

# Bundle LibreHardwareMonitor portable build next to the agent (CPU/GPU sensors on Windows).
LHM_DIR="$WIN_OUT/LibreHardwareMonitor"
"$root/tools/fetch-librehardwaremonitor.sh" --unpack "$LHM_DIR"
[[ -f "$LHM_DIR/LibreHardwareMonitor.exe" ]] || { echo "missing LibreHardwareMonitor.exe after unpack" >&2; exit 1; }
cp -f "$root/extras/LibreHardwareMonitor/LibreHardwareMonitor.zip" "$OUT/LibreHardwareMonitor.zip"
cp -f "$root/extras/LibreHardwareMonitor/VERSION" "$OUT/LibreHardwareMonitor.version"
echo "  bundled LibreHardwareMonitor $(tr -d '[:space:]' <"$root/extras/LibreHardwareMonitor/VERSION")"

cp -f "$exe" "$OUT/PhoneBoxAgent-$VER-win-x64.exe"
(cd "$WIN_OUT" && zip -qr "$OUT/PhoneBoxAgent-$VER-win-x64.zip" .)
echo "  $OUT/PhoneBoxAgent-$VER-win-x64.exe"
echo "  $OUT/PhoneBoxAgent-$VER-win-x64.zip"
echo "  $OUT/LibreHardwareMonitor.zip"

echo "==> Build Windows panel (Go WebView2 rail shell) $VER"
printf '%s\n' "$VER" > "$root/client/PhoneBox.Panel/VERSION"
panel_counter="$(tr -d '[:space:]' <"$root/client/PhoneBox.Panel/COUNTER")"
[[ "$panel_counter" =~ ^[0-9]+$ ]] || { echo "invalid Panel COUNTER" >&2; exit 1; }
"$root/client/PhoneBox.Panel/build-windows.sh" "$PANEL_OUT/PhoneBoxPanel.exe"
panel_exe="$PANEL_OUT/PhoneBoxPanel.exe"
[[ -f "$panel_exe" ]] || { echo "missing $panel_exe" >&2; exit 1; }
cp -f "$panel_exe" "$OUT/PhoneBoxPanel-$VER-win-x64.exe"
printf '%s\n' "$panel_counter" > "$OUT/PhoneBoxPanel.version"
(cd "$PANEL_OUT" && zip -qr "$OUT/PhoneBoxPanel-$VER-win-x64.zip" PhoneBoxPanel.exe)
echo "  $OUT/PhoneBoxPanel-$VER-win-x64.exe (counter #$panel_counter)"
echo "  $OUT/PhoneBoxPanel-$VER-win-x64.zip"
echo "  $OUT/PhoneBoxPanel.version"

# Inno Setup installer via Wine when available (agent only)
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
  wine_exe="Z:${exe}"
  wine_helper="Z:${helper}"
  wine_notices="Z:${notices}"
  wine_out="Z:${OUT}"
  wine_iss="Z:${root}/packaging/windows/PhoneBox.iss"
  wine_lhm="Z:${LHM_DIR}"
  wine "$ISCC" \
    "/DAppVersion=$VER" \
    "/DSourceExe=$wine_exe" \
    "/DSourceHelperExe=$wine_helper" \
    "/DSourceNotices=$wine_notices" \
    "/DSourceLhmDir=$wine_lhm" \
    "/DOutDir=$wine_out" \
    /Qp "$wine_iss"
  setup="$OUT/PhoneBox-$VER-win-x64-setup.exe"
  [[ -f "$setup" ]] || { echo "Inno did not write $setup" >&2; exit 1; }
  echo "  $setup"
else
  echo "==> Skipping Inno setup.exe (Wine/ISCC not found)"
fi

# setup.ps1 / setup.sh expect SHA256SUMS-<ver>.txt (no "-windows" suffix)
(cd "$OUT" && sha256sum \
  "PhoneBoxAgent-$VER-win-x64.exe" \
  "PhoneBoxAgent-$VER-win-x64.zip" \
  "PhoneBoxPanel-$VER-win-x64.exe" \
  "PhoneBoxPanel-$VER-win-x64.zip" \
  "PhoneBox-$VER-win-x64-setup.exe" 2>/dev/null \
  > "SHA256SUMS-$VER.txt" || true)
cp -f "$OUT/SHA256SUMS-$VER.txt" "$OUT/SHA256SUMS-$VER-windows.txt" 2>/dev/null || true
echo "Done. Artifacts in $OUT"
rm -rf "$WIN_OUT" "$PANEL_OUT"
