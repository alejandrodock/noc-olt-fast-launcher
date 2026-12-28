# NOC OLT Fast Launcher

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![Platform: Windows .NET 4.x x64](https://img.shields.io/badge/Platform-Windows%20.NET%204.x%20x64-512BD4.svg)]()
[![Domain: GPON / Telecom NOC](https://img.shields.io/badge/Domain-GPON%20OLT%20NOC-008080.svg)]()

A lightweight Windows `.NET` desktop control panel and interactive SSH/Telnet terminal engine designed for **Network Operations Center (NOC)** engineers managing multi-vendor **GPON Optical Line Terminals (OLTs)** — including **ZTE C300/C320**, **ZTE TITAN (C600)**, **Softel GCOM**, and web-managed OLTs.

Built with zero external NuGet dependencies (compiles natively with Windows `.NET Framework 4.x` `csc.exe`) and a minimal ~40 MB RAM footprint for 24/7 NOC shifts.

---

## Live Application Screenshot

*Running `NOC_OLT_Panel.exe` against the sanitized RFC 5737 example inventory (`192.0.2.11–192.0.2.14`):*

![NOC OLT Panel Live Screenshot](docs/screenshots/noc-olt-panel-dashboard.png)

---

## Core Engineering Features

- **Fast Automated Login (`0.4–3.0 s`)**: Eliminates slow default interactive login overhead across ZTE C300/C320, TITAN, and Softel devices using native RFC-854 Telnet negotiation and fast SSH profiles.
- **Silent Anti-60 s Idle Keepalive**: Many ZTE GPON OLTs terminate idle sessions after 60 s of keyboard inactivity regardless of transport-layer SSH/Telnet keepalives. `olt-connect.exe` injects a silent NUL byte (`0x00`) every 25 s of keyboard inactivity to keep troubleshooting sessions alive indefinitely without terminal clutter.
- **Windows DPAPI Credential Protection**: Passwords in `config/olts.json` are encrypted with per-user Windows **DPAPI** (`ProtectedData`, `CurrentUser` scope) — zero plaintext passwords on disk.
- **Vendor-Aware Command History & Prefix Autocomplete**: Preloads vendor-filtered GPON CLI commands (`config/commands.json`) into `Up/Down Arrow` history with prefix jumping (`show pon` + `↑`), toggleable via `F2` and hot-reloadable via `F5`.
- **Live Reachability Dashboard (`NocPanel.cs`)**: Dark-mode WinForms UI featuring instant search/filtering, regional tabs, parallel ICMP + TCP port checks every 30 s, one-click connect, inline credential editing, and one-key `Enter` reconnect on link drops.

---

## Repository Structure

```text
noc-olt-fast-launcher/
├── src/
│   ├── NocPanel.cs                  # Lightweight dark-mode WinForms NOC dashboard
│   └── OltConnect.cs                # Native RFC-854 Telnet/SSH engine, DPAPI helper, anti-60s keepalive, history engine
├── config/
│   ├── olts.example.json            # Sanitized OLT inventory template (RFC 5737 documentation IPs)
│   └── commands.json                # Vendor-scoped GPON diagnostic CLI command presets
├── scripts/
│   ├── build.ps1                    # Compiles bin\olt-connect.exe & bin\NOC_OLT_Panel.exe via csc.exe
│   └── edit-credentials.ps1         # Interactive PowerShell DPAPI credential manager
├── docs/screenshots/                # Verified application screenshots
├── .gitignore                       # Blocks config/olts.json and compiled binaries
├── LICENSE                          # MIT License
└── README.md
```

---

## Build & Setup (Windows)

```powershell
# 1. Compile native x64 binaries (no Visual Studio or NuGet required)
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1

# 2. Create your local inventory from the sanitized template (ignored by Git)
Copy-Item config\olts.example.json config\olts.json

# 3. Encrypt per-OLT credentials locally with Windows DPAPI
powershell -ExecutionPolicy Bypass -File .\scripts\edit-credentials.ps1

# 4. Launch the graphical NOC panel or interactive CLI menu
.\bin\NOC_OLT_Panel.exe
.\bin\olt-connect.exe menu
```

> **Security Note:** `config/olts.json` is listed in `.gitignore`. Never commit real operator IP addresses, host keys, or DPAPI blobs to version control.

---

## Author & License

Developed by **Ivan Alejandro Mendoza Mendoza** (`iamendoza@ieee.org`). Licensed under the [MIT License](LICENSE).
