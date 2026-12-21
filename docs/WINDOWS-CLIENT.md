# Windows — agent vs panel (monitor client)

This fork ships **two** Windows desktop programs. They are not interchangeable:

| Role | What it is | Android equivalent |
|---|---|---|
| **Agent** (`PhoneBoxAgent`) | Runs on the PC you want to monitor/control. Hosts Settings + Wi-Fi pair on port **1766**. | *(server side — no APK)* |
| **Panel** (`PhoneBoxPanel`) | Desk monitor UI that **connects to** an agent — view pages, widgets, control. | **PhoneBox.apk** |

Keep the Android APK; keep the agent. The panel is the Windows counterpart of the phone app.

## Download (v5.0.0 agent · Panel v2.0.0)

### Agent (on the PC being monitored)

| Artifact | Use |
|---|---|
| [PhoneBoxAgent-…-win-x64.exe](https://github.com/G-Tech-marksman/phonebox/releases/download/v0.9.29-gtech.44/PhoneBoxAgent-0.9.29-gtech.44-win-x64.exe) | Portable agent EXE |
| [PhoneBoxAgent-…-win-x64.zip](https://github.com/G-Tech-marksman/phonebox/releases/download/v0.9.29-gtech.44/PhoneBoxAgent-0.9.29-gtech.44-win-x64.zip) | Agent + third-party notices (**use this for Updates / setup.ps1**) |
| `PhoneBox-…-win-x64-setup.exe` | Per-user Inno setup (from `release-windows-fork`) |

**gtech.44:** Settings › Wi-Fi **Add to pairing link** saves hosts into the QR/`h=` list immediately; Pair auto-saves first. Still offers LAN + working `vpn.g-tech.tech` when advertise list is empty (gtech.43).

### Panel / monitor client (Windows desk UI — like the APK)

| Artifact | Use |
|---|---|
| [PhoneBoxPanel-…-win-x64.exe](https://github.com/G-Tech-marksman/phonebox/releases/download/v0.9.29-gtech.44/PhoneBoxPanel-0.9.29-gtech.44-win-x64.exe) | Portable panel client (WebView2) |
| [PhoneBoxPanel-…-win-x64.zip](https://github.com/G-Tech-marksman/phonebox/releases/download/v0.9.29-gtech.44/PhoneBoxPanel-0.9.29-gtech.44-win-x64.zip) | Same panel + sibling `www` folder |

Release page: https://github.com/G-Tech-marksman/phonebox/releases/tag/v0.9.29-gtech.44

Android APK (canonical **gtech.19**): https://github.com/G-Tech-marksman/phonebox/releases/download/apk-manual-pair-3124/PhoneBox.apk

Download page: https://htmlpreview.github.io/?https://raw.githubusercontent.com/G-Tech-marksman/phonebox/site/index.html

If Android says **App not installed** over an older PhoneBox: **uninstall** the old app once (signature changed), then install this APK and pair again.

### Android home-screen widgets

1. Long-press the home screen → **Widgets** → **PhoneBox**.
2. Place it, then pick what to show (System, GPU, Sensors, Processes, Sessions, AI quotas, Music, Shortcuts, Network, Overview). You can select several.
3. Resize by long-pressing the widget and dragging the handles.
4. Tap the widget to open PhoneBox; tap **⚙** to change the selection.
5. Data comes from the same paired agent as the app (Wi-Fi/USB). Pair in the app first.

### Update the APK from the phone

The app checks GitHub for a newer release. When one exists, the clock status line shows **⬇ tap to install …** — tap it to download and open the installer (allow “Install unknown apps” for PhoneBox if Android asks). Or download from the website / release page.

## Install the agent

1. Download **setup.exe** and run it (no administrator required). It installs into `%LOCALAPPDATA%\PhoneBox\app`.
2. Or download the portable **PhoneBoxAgent-…-win-x64.exe**, put it anywhere, and double-click.
3. Allow Windows Firewall for **Private** / VPN networks when prompted (TCP **1766**).
4. Open Settings: tray icon, or browser → `http://127.0.0.1:1766`  
   First launch: create an **Admin** username/password.
5. From another PC on LAN/VPN you can use `http://<this-PC-IP>:1766`.

Optional PowerShell (agent):

```powershell
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/G-Tech-marksman/phonebox/cursor/apk-manual-pair-link-3124/setup.ps1))) -Yes -Version 0.9.29-gtech.42
```

## Install the Windows panel (monitor client)

1. Install the [WebView2 Evergreen Runtime](https://developer.microsoft.com/microsoft-edge/webview2/) if Windows does not already have Edge/WebView2.
2. Download **PhoneBoxPanel-…-win-x64.exe** (or the zip) and run it.
3. On first launch, use **File → Sessions…** (or the dialog that opens automatically).

## Modes (left rail)

The Panel EXE matches [windows-panel-v1.0.22](https://github.com/G-Tech-marksman/gtech-it/releases/tag/windows-panel-v1.0.22):

- **Phonebox** (default) — pair agents, stack sessions, embed the desk UI (pair/claim + Bearer proxy).
- **System gauges** — optional host-metrics sessions (CPU / memory / disk / network / DB).

## Sessions (stacked multi-session + show/hide)

In **Phonebox** mode, sessions are listed in the UI (show/hide, reorder, paste `phonebox://pair`):

- **Paste pairing link** + **Add** — paste a `phonebox://pair` link from the agent Settings page.
- **Show / Hide** — hide keeps the pairing but removes that session from the stack; show brings it back.
- **Backup / Restore…** — save or load gauges + phonebox sessions locally (includes tokens; keep private).
- Self-update keeps `sessions.json` / `phonebox-sessions.json` next to the EXE.

### Widget UI after agent Updates

Settings › **Updates → Update now** replaces the **agent** (including embedded widget JS/CSS). Phonebox mode loads the live agent `/panel/` through the Panel proxy, so new widgets appear after the agent updates — you do not need a new Panel EXE just for widget JS. Download a new Panel EXE for rail/shell/updater changes (compare by Panel **counter** in `downloads/PhoneBoxPanel.version`).

## Pair / connect the panel (host + port from anywhere)

Same claim protocol as Android — not limited to local discovery or QR:

1. On the **agent** PC: Settings → **Wi-Fi & Tailscale** → enable **Let the phone connect without the USB cable** → **Save** → **Restart to apply**. Port **1766**.
2. Optionally add a VPN/DDNS/public name under **Remote hosts to advertise**.
3. Open **Pair a phone over Wi-Fi** and note the **fingerprint**, **one-time code**, and/or copy the **phonebox://pair** link.
4. On the **panel** PC (can be another machine on LAN, VPN, or reachable public host):
   - **File → Sessions…** → **Paste** the pair link → **Add**, **and/or**
   - **Add with fields…** / **Connect / Pair…**: type **Host** (LAN IP, Tailscale/`100.x`, or public hostname) + **Port** (`1766`) + **Fingerprint** + **one-time code**.
   - If you paste a link *and* type a host/port, the typed host/port **override** the addresses in the link (so you can retarget a LAN QR to a VPN/public host).
5. Confirm the short check code matches Settings, then **Connect** / **Add**.
6. Later, if the agent’s address changes: **Update host/port** with the same fingerprint (no new code) — same idea as Android.

Pairing is stored under `%APPDATA%\PhoneBox\panel-client.json`.

## Connect the Android phone (unchanged)

1. Install the [PhoneBox APK](https://github.com/G-Tech-marksman/phonebox/releases/download/apk-manual-pair-3124/PhoneBox.apk) (or use **Download latest APK** on the GitHub Pages demo).
2. Agent Settings → Wi-Fi enabled on port **1766**.
3. Scan the QR, or use **Connect with link or host** (host + port + fingerprint + code).
4. USB pairing still works (`adb reverse`) and remains TLS-pinned.

Phone/panel Wi-Fi on this fork uses TCP **1766** (HTTP + paired token). USB uses its own TLS port via `adb reverse`.
