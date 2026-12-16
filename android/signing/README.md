# Fork APK signing

| File | Use |
|------|-----|
| `gtech-release.keystore` | Published APKs. Alias `phonebox`, password `phoneboxgtech`. **Must be SHA256withRSA** (not SHA384) — some phones reject SHA-384 certs on sideload. |
| `gtech-debug.keystore` | Fallback only. |

`PHONEBOX_STORE_*` wins when set.

## Install notes

gtech.19 used a different debug key. To install a newer fork APK: **uninstall PhoneBox first**, then install the new file.
