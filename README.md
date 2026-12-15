# vmlab

Throwaway Windows VMs on Hyper-V with a signed-in desktop (~13 s from standby, ~1.5 min cold), for scripts, tests, and AI agents.
Think of it as Windows Sandbox, except you can run several VMs at once, script them, or hand them to an AI agent.

## Get started

Requires Windows 10 or 11 Pro, Enterprise, or Education (x64 or Arm64) with Hyper-V.

1. **Install vmlab** (~3 seconds, one UAC prompt):
   - **MSIX installer (instant `PATH`, signed releases):** Download [vmlab-x64.msix](https://github.com/nmetulev/vmlab/releases/latest/download/vmlab-x64.msix) (most PCs) or [vmlab-arm64.msix](https://github.com/nmetulev/vmlab/releases/latest/download/vmlab-arm64.msix) (Arm PCs), double-click to install (adds `vmlab` to `PATH` in open terminals), then run `vmlab setup` (or open **vmlab** from the Start Menu) to start the service.
   - **PowerShell one-liner** (any PowerShell terminal; prompts once for UAC and refreshes `PATH` in your current shell):
     ```powershell
     irm https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1 | iex
     ```
   - **Standalone exe:** Download [vmlab-x64.exe](https://github.com/nmetulev/vmlab/releases/latest/download/vmlab-x64.exe) or [vmlab-arm64.exe](https://github.com/nmetulev/vmlab/releases/latest/download/vmlab-arm64.exe) (or browse all [Releases](https://github.com/nmetulev/vmlab/releases)), [verify your download](docs/setup.md#manual-download-and-verification), and double-click it or run `.\vmlab-x64.exe setup`.

   If Hyper-V is off, setup turns it on — restart your PC and run setup again.

2. **Create your first base image** (takes 5–15 min):

   On x64, using Microsoft's free 90-day Windows 11 Enterprise evaluation (normal terminal, no admin needed):
   ```powershell
   vmlab image add --eval
   ```

   On x64 or Arm64, using your own Windows ISO or sysprepped VHDX (run from an Administrator terminal):
   ```powershell
   vmlab image add --source C:\path\to\windows.iso
   ```

3. **Run your first VM** (day-to-day commands need no admin):
   ```powershell
   vmlab new demo                                      # fresh VM (~13 s standby, ~1.5 min cold)
   vmlab cp .\myapp demo:C:\myapp                      # copy files in
   vmlab exec demo -- 'C:\myapp\myapp.exe --version'   # run commands on its desktop
   vmlab cp demo:C:\myapp\log.txt .\log.txt            # copy files out
   vmlab rm demo                                       # delete the VM
   ```

## Measured performance

| Action | Measured time | Notes |
|---|---|---|
| `vmlab new` (standby ready) | 12.7 s | Wakes a pre-warmed standby VM to a signed-in desktop |
| `vmlab new` (cold start) | 98.7 s | Boots from the base image when standby is empty |
| `vmlab exec` (warm desktop) | 789 ms | Median of 3 warm runs (`Write-Output ok`) |
| `vmlab exec --admin` | 2.1 to 2.6 s | On-demand elevated PowerShell (no idle admin RAM) |
| `vmlab cp` (50 MB random file) | 4.1 s in / 4.7 s out | ~12 MB/s in, ~11 MB/s out (incompressible bytes) |
| `vmlab screenshot` | 1.5 s | 1920x1080 PNG capture |
| `vmlab ui` (`list-windows` / `inspect`) | 164 ms / 467 ms | Steady state (Notepad inspect); first call deploys helper (1.5 s) |
| `vmlab sleep` / `start` | 7.9 s / 13.9 s | Frees host RAM from 3.3 GB idle to 0 MB, then wakes |
| `vmlab reset` | 23.4 s | Restores the VM to its clean desktop checkpoint |
| `vmlab rm` | 1.9 to 3.3 s | Stops and deletes the VM and its differencing disk |

Measured on Windows 11 x64 (8 cores, 64 GB RAM, SSD) with a Windows 11 Enterprise VM (4 cores, 4 GB dynamic RAM).

## Core commands

| Command | What it does |
|---|---|
| `vmlab new [name]` | Create a fresh VM (`--image`, `--cpu`, `--memory`, `--static-memory`, `--offline`) |
| `vmlab exec <vm> -- '<cmd>'` | Run PowerShell on the VM desktop (`--admin`, `--file`, `--timeout`, `--json`) |
| `vmlab cp <src> <dst>` | Copy files or folders between this PC and `<vm>:<path>` (`--json`) |
| `vmlab ui <vm> <cmd> ...` | Drive app UI (`inspect`, `click`, `set-value`, `invoke`, `wait-for`, `send-keys`) |
| `vmlab screenshot <vm> <file.png>` | Save a PNG screenshot (works while `exec` or `ui` is running) |
| `vmlab record <vm> --start` / `--stop <file.mp4>` | Record the VM screen to MP4 in the background |
| `vmlab sleep` / `start` / `stop` / `reset <vm>` | Freeze to 0 MB RAM, wake or start, shut down, or reset to clean desktop |
| `vmlab list` / `rm <vm>...` | List your VMs (`--json`) or delete them (`--all`) |
| `vmlab open <vm>` | Open the VM's Hyper-V desktop window |
| `vmlab images` / `image` | Add, list, save, set default, or remove base images (`image add --eval` / `--source`) |
| `vmlab status` | Show service health, active VMs, standby pool, and image expiry |

Run `vmlab <command> --help` for full options and examples.

## More docs

- [Setup guide](docs/setup.md) — requirements, installer options, manual downloads and verification, Windows images, `--provision`, multi-user setup, standby pool, Arm64, uninstall, and licensing.
- [Agents, CI & app testing](docs/automation.md) — MCP server (`vmlab mcp`), unattended CI and `--json` outcomes, `vmlab ui`, `vmlab record`, and testing notes.
- [Images & VM lifecycle](docs/images.md) — multiple base images, `image save`, `reset`, `sleep`/`start`/`stop`, `open`, Dynamic Memory, and standby pool.
- [Architecture & building](docs/architecture.md) — how vmlab works, isolation model, and building from source.
- [Security](SECURITY.md) — reporting vulnerabilities and isolation boundaries.

Licensed under the [MIT license](LICENSE).
