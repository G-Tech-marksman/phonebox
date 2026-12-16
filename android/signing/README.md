# Fork APK signing

PhoneBox fork releases ship a **self-signed** APK (`PhoneBox.apk`) so they can be built without the upstream Play keystore.

## Keys

| File | Use |
|------|-----|
| `gtech-release.keystore` | **Preferred** for published APKs. Alias `phonebox`, password `phoneboxgtech`. CN is *not* “Android Debug” (some phones refuse debug-cert sideloads). |
| `gtech-debug.keystore` | Fallback only. |

Release builds pick `PHONEBOX_STORE_*` if set, else `gtech-release.keystore`, else `gtech-debug.keystore`.

## If install fails

1. Uninstall any existing PhoneBox (`net.oxog.phonebox.deskpanel`).
2. On the phone: Settings → allow **Install unknown apps** for Chrome / Files / the browser you use.
3. If Play Protect blocks it, choose **Install anyway** / **More details**.
4. Download again from the GitHub release (file should be ~3 MB, not an HTML page).
5. Pair again after install.
