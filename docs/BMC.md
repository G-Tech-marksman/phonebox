# Servers monitors (HP iLO / Dell iDRAC)

PhoneBox can read **CPU temperature** and **disk health** from out-of-band management controllers over **Redfish** (the DMTF standard both HPE iLO and Dell iDRAC implement).

## How to try

1. Update the **Windows/Linux agent** to a build that includes Servers monitors (this fork, `0.9.29-gtech.58+`).
2. Open **Settings → Servers monitors** (replaces the old Manager nav item; Remote Manager remains under **Updates → Open Manager**).
3. **Add server**: host or IP (no `user:pass@` in the address), HTTPS port (usually `443`), username, password. Pick **HP iLO** / **Dell iDRAC** or leave **Auto**.
4. Click **Test**. You should see CPU °C and a drive count when Redfish + credentials work.
5. **Save** settings.
6. On the phone panel: add the **Servers monitors** widget (Computer category), or on the widgets APK pick the **Servers** home-widget kind.

The **Servers monitors** widget shows **CPU sockets**, **total cores**, **memory** size and health (plus DIMM warnings), **per-CPU temperatures**, and a **drive** summary (count, SSD/HDD split, health). Each drive line includes **size**, **SSD or HDD**, and **health**. Add the separate **Server drives** widget for a drives-only inventory (up to 64 drives per server).

Passwords are stored only in the agent’s owner-only `config.json` (same private file as OBS / Home Assistant / Steam secrets). They are **never** put in URLs and are **not** sent to the phone. Non-desktop clients that load `/api/settings` get passwords stripped; saving without a password keeps the stored one.

## Network requirements

- The **agent PC** must reach the BMC on HTTPS (same LAN, VPN, or routed management network). The phone only talks to the agent.
- Self-signed BMC certificates are accepted **only** for the host:port you configured.
- Prefer a **read-only** BMC account when your firmware allows it.

## Vendor / API notes

| Platform | Redfish | Typical system id | Notes |
| --- | --- | --- | --- |
| **HPE iLO 5 / 6** | Yes | `/redfish/v1/Systems/1` | Thermal under Chassis; drives under Systems → Storage. iLO 4 has more limited Redfish. |
| **Dell iDRAC 9** | Yes | `System.Embedded.1` | Good Redfish coverage. Drive inventory can be large; PhoneBox caps listed drives. |
| **Dell iDRAC 8** | Partial | varies | Some Thermal/Storage paths differ; Test will show what is available. |
| **Older iLO 4 / iDRAC 7** | Limited / none | — | May need firmware upgrade; proprietary APIs are **not** used. |

### Limits and behaviour

- Polling is about every **12 seconds** while a widget or `/api/bmc` is watched; idle BMCs are not hammered.
- Up to **16** BMC servers; up to **64** drives shown per server.
- Concurrent Redfish GETs per refresh (root → Systems/Chassis → Thermal/Storage). Aggressive third-party polling on the same BMC can hit **session or rate limits** (iDRAC especially); keep other tools’ intervals polite.
- CPU temp is chosen from Thermal/Sensors entries whose name/context looks like CPU/Processor (inlet/exhaust/DIMM/HDD sensors are skipped).
- Disk **Health** values come from Redfish `Status.Health` (`OK` / `Warning` / `Critical`). Controllers that only expose virtual disks may list those instead of physical drives.
- Drive **size** is Redfish `CapacityBytes` (with MiB/GiB/GB fallbacks). **SSD / HDD** comes from `MediaType`, or is inferred from NVMe protocol / zero RPM when MediaType is missing.
- **HPE iLO 4/5** physical disks are read from Smart Storage (`Systems/…/SmartStorage/ArrayControllers/…/DiskDrives`), which is what the iLO “Drives” page uses. Standard `Systems/…/Storage` alone often reports none.
- Login failures return a clear error; wrong port or blocked HTTPS usually surfaces as a timeout.

## API (agent)

- `GET /api/bmc` — snapshot for widgets (`servers[]` with `cpuSockets`, `cpuCores`, `memoryGiB`, `memoryHealth`, `memoryModules[]`, `cpuTemps[]`, `drives[]` with `capacityBytes` / `mediaType` / `health`, …). No credentials in the response.
- `POST /api/bmc/test` — body: `{ host, port, username, password, vendor?, id? }`. Empty `password` reuses the saved password for that `id`. Reply includes sockets/cores/memory/temps and drive health counts.
- Memory comes from Redfish `MemorySummary` (total GiB + health) and `Systems/…/Memory` DIMMs (HPE `Oem.Hpe.DIMMStatus` when `Status` is missing).
