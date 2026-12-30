# PhoneBox Panel — Windows EXE

Portable Windows desk panel (same role as PhoneBox.apk). Includes the PhoneBox
window/taskbar icon and optional **PIN lock** (File → PIN lock…) so Exit /
title-bar close can require a code. Ported from
[gtech-it `windows-panel-v1.0.22`](https://github.com/G-Tech-marksman/gtech-it/releases/tag/windows-panel-v1.0.22)
(Go + WebView2 + left mode rail), with PhoneBox product naming and fork downloads.

## Modes

- **Phonebox** (default) — paste a `phonebox://pair?…` link, claim, then embed the PhoneBox desk www (synced from `android/.../www`) via a Bearer reverse proxy on port **1766**.
- **System gauges** — optional host-metrics sessions (CPU / memory / disk / network / DB gauges).

## Features kept from PhoneBox Panel (gtech.65+)

- Stacked multi-session show / hide (rail + menus)
- File → **Backup / Restore** of gauges + phonebox sessions (tokens included — keep private)
- Self-update with **progress %** against `downloads/PhoneBoxPanel.exe`
- **Sessions kept on update** (`sessions.json` / `phonebox-sessions.json` next to the EXE are preserved)

## Build

```bash
./client/PhoneBox.Panel/build-windows.sh
# → client/PhoneBox.Panel/PhoneBoxPanel.exe
```

Requires Go 1.24+ (cross-compiles `GOOS=windows`). Target PC needs WebView2 Evergreen.

## Layout

| Path | Role |
|---|---|
| `ui/` | Rail shell (menus, pair modals, gauges grid) |
| `phonebox-www/` | Desk widgets (built from Android `www` + `ehd-bridge.js`) |
| `*.go` | Local HTTP API, pair/claim, agent proxy, updater |

## Version counter

- `VERSION` — Panel release label (semver from **2.0.0** onward).
- `COUNTER` — integer fallback for older update compares (keep in sync with the major when resetting).
- Stable channel file `downloads/PhoneBoxPanel.version` publishes the Panel version (e.g. `2.0.0`).
