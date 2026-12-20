# PhoneBox Panel (Windows)

Portable Windows desk panel — **same UX as [gtech-it `windows-panel-v1.0.22`](https://github.com/G-Tech-marksman/gtech-it/releases/tag/windows-panel-v1.0.22)** (Phonebox rail / menus / pair+claim / proxy), branded for PhoneBox.

Architecture (from that release):

- Single WebView2 window + local HTTP server
- Left rail: **Phonebox** (default) and optional **System gauges**
- Phonebox menus: **File / Session / View / Update**
- Paste `phonebox://pair?…` → confirm check code → **Save & Connect** claims `POST /api/pair/claim`, stores Wi‑Fi token
- Embeds PhoneBox desk `www` and reverse-proxies `/api/phonebox/agent/{id}/…` with `Authorization: Bearer`
- Multi-session: Add creates a new slot; same fingerprint upserts; show/hide; Backup/Restore via Update flows as in the HTML UI
- Self-update against stable `downloads/PhoneBoxPanel.exe` (+ `.version`)

## Build

```bash
./client/windows-panel/build-windows.sh /path/to/PhoneBoxPanel.exe
```

Needs Go 1.22+ (`GOTOOLCHAIN=auto` pulls a newer toolchain if required). Cross-compiles `GOOS=windows` with `CGO_ENABLED=0`.

`phonebox-www/` is filled at build time from `android/app/src/main/assets/www` (plus `ehd-bridge.js`).

## Run (Windows)

Requires WebView2 runtime. Sessions save next to the EXE: `phonebox-sessions.json`, `sessions.json`, `panel-settings.json`.
