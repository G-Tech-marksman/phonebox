# HPE iLO widget

PhoneBox can show **CPU sockets, cores, CPU temperatures and drive health** from an HPE iLO (or compatible Redfish BMC) on the desk panel.

## Set up

1. Open the agent Settings › **General** › **HPE iLO**.
2. Turn **Connect to iLO** on.
3. Enter the BMC **address** (IP, hostname, or `https://…`), **username** and **password**.
4. Leave **Trust iLO’s certificate** on unless you terminate TLS with a trusted cert.
5. Tap **Test** — you should see something like `OK — 2 CPU · 32 cores · 4 drives`.
6. **Save**, then in **Pages** add the **HPE iLO** widget from the Computer category.

Credentials stay on the PC. The phone only receives the metrics snapshot (`/api/ilo`).

## How it works

The agent polls Redfish (`/redfish/v1/…`) while a phone is looking at the widget:

- Processors → socket count and total cores  
- Chassis Thermal → CPU temperature sensors  
- Storage / Drives → drive list and `Status.Health`

Your older `ilorest` script is still fine as a stand-alone collector; for PhoneBox, prefer this Settings-backed path so the panel stays in sync without a separate push job.

## Optional: push from a script

If you cannot use Redfish from the agent host, you can still POST the same JSON to a [webhook](GUIDE.md#webhooks) key and show it with a **Pushed value** widget. The dedicated iLO widget expects the agent’s `/api/ilo` feed instead.
