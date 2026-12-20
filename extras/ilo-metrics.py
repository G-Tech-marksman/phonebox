#!/usr/bin/env python3
"""Optional stand-alone HPE iLO collector (ilorest).

Prefer the built-in PhoneBox path: Settings › General › HPE iLO + the HPE iLO widget
(docs/ILO.md). That talks Redfish on the agent host; credentials never leave the PC.

Use this script only when you need ilorest on another machine and want to push JSON
elsewhere (or inspect the same shape the widget shows).
"""
from __future__ import annotations

import json
import subprocess
import sys

# --- CONFIGURATION ---
ILO_IP = "192.168.1.100"  # Leave empty "" if ilorest talks to a local BMC
ILO_USER = "admin"
ILO_PASS = "password"


def run_ilorest(args: list[str]) -> list:
    cmd = ["ilorest"] + args + ["-j"]
    if ILO_IP:
        cmd += ["--url", ILO_IP, "-u", ILO_USER, "-p", ILO_PASS]

    result = subprocess.run(cmd, capture_output=True, text=True)
    if result.returncode != 0:
        if result.stderr.strip():
            print(result.stderr.strip(), file=sys.stderr)
        return []

    # ilorest -j may print one or more JSON values; parse them safely
    data = []
    decoder = json.JSONDecoder()
    text = result.stdout.strip()
    idx = 0
    while idx < len(text):
        while idx < len(text) and text[idx].isspace():
            idx += 1
        if idx >= len(text):
            break
        try:
            obj, next_idx = decoder.raw_decode(text, idx)
            data.append(obj)
            idx = next_idx
        except json.JSONDecodeError:
            idx += 1
    return data


def get_widget_metrics() -> dict:
    procs = run_ilorest(["get", "Socket", "TotalCores", "--selector=Processor."])
    cpu_count = len(procs)
    total_cores = sum(int(p.get("TotalCores") or 0) for p in procs)

    thermals = run_ilorest(["get", "Temperatures", "--selector=Thermal."])
    cpu_temps = {}
    for t_block in thermals:
        for sensor in t_block.get("Temperatures") or []:
            name = sensor.get("Name") or ""
            reading = sensor.get("ReadingCelsius")
            if "CPU" in name.upper() and reading is not None:
                cpu_temps[name] = reading

    drives = run_ilorest(["get", "Id", "Name", "Status/Health", "--selector=Drive."])
    hdd_health_summary = {"OK": 0, "Warning": 0, "Critical": 0, "Unknown": 0}
    drive_details = []
    for d in drives:
        health = (d.get("Status") or {}).get("Health") or "Unknown"
        hdd_health_summary[health] = hdd_health_summary.get(health, 0) + 1
        drive_details.append({"id": d.get("Id"), "name": d.get("Name"), "health": health})

    return {
        "cpu": {
            "sockets": cpu_count,
            "total_cores": total_cores,
            "temperatures_c": cpu_temps,
        },
        "storage": {
            "total_drives": len(drives),
            "health_counts": hdd_health_summary,
            "drives": drive_details,
        },
    }


if __name__ == "__main__":
    print(json.dumps(get_widget_metrics(), indent=2))
