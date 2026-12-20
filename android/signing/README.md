# Fork APK signing

| File | Use |
|------|-----|
| `gtech-debug.keystore` | **Published APKs** (matches working gtech.19 style: `CN=Android Debug`, SHA256withRSA). Alias `androiddebugkey`, password `android`. |
| `gtech-release.keystore` | Optional self-signed key. Do not use for sideload until proven on-device. |

`PHONEBOX_STORE_*` wins when set.

## Sideload rules (from gtech.19 vs failing builds)

1. Sign with **v1 + v2 only** (`apksigner --v3-signing-enabled false`). gtech.19 has no v3.
2. **Never unzip/rezip the APK** before signing — that deflates `resources.arsc` and older Android reports “App not installed.” Sign the Gradle (or zipalign) output in place.
3. Keep the permission set identical to gtech.19 (no `REQUEST_INSTALL_PACKAGES` / exact-alarm / boot).
4. **Lean** flavor (default): no AppWidget receivers — matches known-good g19 shape.
5. **Widgets** flavor: registers AppWidgets; publish as `PhoneBoxWidgets.apk` only. Never overwrite the locked g19 canonical download.

## Install notes

- Lean / g19 canonical: keep using `apk-manual-pair-3124/PhoneBox.apk`.
- Widgets channel: uninstall a g19 build once (different cert), then install `PhoneBoxWidgets.apk` (fork key). Same applicationId as lean, so it replaces the desk panel app.
