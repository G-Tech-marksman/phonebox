# Fork APK signing (pinned forever)

| File | Use |
|------|-----|
| `gtech-debug.keystore` | **Only key for published APKs** (and local debug/release). Alias `androiddebugkey`, password `android`. |
| `EXPECTED_CERT_SHA256` | SHA-256 of that key’s certificate. `assemble*` + `tools/verify-phonebox-apk.sh` refuse any other cert. |
| `gtech-release.keystore` | **Do not use** for sideload publishes (different cert → uninstall required). |

## Pin (do not rotate)

```
89764cf74fd55f02dc6849eb53d23ebdab1d21f632368e31b9f5b45ef30f9db4
```

All builds from **gtech.21** onward share this fingerprint so an installed APK can be **updated in place**.  
**gtech.19 and earlier** used a different ephemeral VM debug key (`f94704f2…`) whose private key is **not recoverable**. Updating those installs requires a **one-time uninstall**, then every later fork APK updates without uninstalling.

`PHONEBOX_STORE_*` may override the store file only if the resulting cert still matches `EXPECTED_CERT_SHA256`.

## Sideload rules (from gtech.19 vs failing builds)

1. Sign with **v1 + v2 only** (`apksigner --v3-signing-enabled false`). gtech.19 has no v3.
2. **Never unzip/rezip the APK** before signing — that deflates `resources.arsc` and older Android reports “App not installed.” Sign the Gradle (or zipalign) output in place.
3. Keep the permission set identical to gtech.19 (no `REQUEST_INSTALL_PACKAGES` / exact-alarm / boot).
4. Do **not** register AppWidget receivers in the published APK until sideload is confirmed — known-good gtech.19/29 have no `provides-component:app-widget`; gtech.30/31 that did failed to install here.
5. Before upload: `tools/verify-phonebox-apk.sh dist/PhoneBox.apk [previous.apk]` and `tools/compare-apk-to-known-good.sh dist/PhoneBox.apk`

## Install notes

- **Already on gtech.21+ (this key):** install/update the new APK directly (same certificate).
- **Still on gtech.19 / early debug APKs:** uninstall PhoneBox once, then install the canonical APK. After that, in-app Check/Update stays on this key.
