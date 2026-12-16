# Fork APK signing

PhoneBox fork releases ship **debug-signed** APKs (`PhoneBox.apk`) so they can be built without the upstream Play keystore.

`gtech-debug.keystore` is the stable key for this fork (password `android`, alias `androiddebugkey`).  
Release builds use it when `PHONEBOX_STORE_*` is not set, so each new APK can update over the previous one.

**If install fails with “App not installed”** after an older APK from another machine/CI key: uninstall PhoneBox once, then install the new APK (pairing must be done again).
