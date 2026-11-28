# Windows client (agent) — install and connect the phone

This fork ships a **Windows desktop agent** you can download as an installer or a portable EXE. The **Android phone app stays fully supported** — Windows does not replace it. The phone panel connects to the agent on the PC.

## Download (v0.9.29-gtech.10)

| Artifact | Use |
|---|---|
| [PhoneBox-…-win-x64-setup.exe](https://github.com/G-Tech-marksman/phonebox/releases/download/v0.9.29-gtech.10/PhoneBox-0.9.29-gtech.10-win-x64-setup.exe) | **Recommended:** Inno Setup installer (Start Menu + optional start with Windows) |
| [PhoneBoxAgent-…-win-x64.exe](https://github.com/G-Tech-marksman/phonebox/releases/download/v0.9.29-gtech.10/PhoneBoxAgent-0.9.29-gtech.10-win-x64.exe) | Portable: download and run (no install wizard) |
| [PhoneBoxAgent-…-win-x64.zip](https://github.com/G-Tech-marksman/phonebox/releases/download/v0.9.29-gtech.10/PhoneBoxAgent-0.9.29-gtech.10-win-x64.zip) | Same agent + third-party notices |

Release page: https://github.com/G-Tech-marksman/phonebox/releases/tag/v0.9.29-gtech.10

Android APK (unchanged flow): https://github.com/G-Tech-marksman/phonebox/releases/download/apk-manual-pair-3124/PhoneBox.apk

There is no MSI in this release (Inno `.exe` installer covers install/uninstall). MSI can be added later if needed.

## Install on Windows

1. Download **setup.exe** and run it (no administrator required). It installs into `%LOCALAPPDATA%\PhoneBox\app`.
2. Or download the portable **PhoneBoxAgent-…-win-x64.exe**, put it anywhere, and double-click.
3. Allow Windows Firewall for **Private** / VPN networks when prompted (TCP **1766**).
4. Open Settings: tray icon, or browser → `http://127.0.0.1:1766`  
   First launch: create an **Admin** username/password.
5. From another PC on LAN/VPN you can use `http://<this-PC-IP>:1766` (example `http://192.168.1.101:1766`).

Optional PowerShell (same build):

```powershell
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/G-Tech-marksman/phonebox/cursor/apk-manual-pair-link-3124/setup.ps1))) -Yes -Version 0.9.29-gtech.10
```

## Connect the Android phone (unchanged)

1. Install the [PhoneBox APK](https://github.com/G-Tech-marksman/phonebox/releases/download/apk-manual-pair-3124/PhoneBox.apk) on the phone.
2. On the PC: Settings → **Wi-Fi & Tailscale** → enable **Let the phone connect without the USB cable** → **Save** → **Restart to apply**.
3. Confirm **Port** is **1766**. Optionally add a VPN/DDNS name under **Remote hosts to advertise**.
4. **Pair a phone over Wi-Fi**: scan the QR, or use **Connect with link or host** on the phone (host + port `1766` + fingerprint + one-time code).
5. USB pairing still works (adb) and remains TLS-pinned.

Phone Wi-Fi on this fork uses TCP **1766** (HTTP + paired token). USB uses its own TLS port via `adb reverse`.
