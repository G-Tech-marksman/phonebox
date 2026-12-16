# Fork APK signing

| File | Use |
|------|-----|
| `gtech-debug.keystore` | **Published APKs** (matches working gtech.19 style: `CN=Android Debug`, SHA256withRSA). Alias `androiddebugkey`, password `android`. |
| `gtech-release.keystore` | Optional self-signed key. Do not use for sideload until proven on-device. |

`PHONEBOX_STORE_*` wins when set.

## Sideload rules (from gtech.19 vs failing builds)

1. Sign with **v1 + v2 only** (`apksigner --v3-signing-enabled false`). gtech.19 has no v3; v3 builds failed here.
2. Keep the permission set identical to gtech.19 (no `REQUEST_INSTALL_PACKAGES` / exact-alarm / boot).
3. AppWidget receivers were disabled in gtech.25 after every widget-enabled APK failed to install.

## Install notes

Uninstall any previous PhoneBox first (certs differ across builds), then install the new APK.
