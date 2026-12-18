# vmlab

Throwaway Windows VMs on Hyper-V, ready in seconds from standby or under a minute cold, for scripts, tests, and AI agents.
Think of it as Windows Sandbox, except you can run several VMs at once, script them, or hand them to an AI agent.

https://github.com/user-attachments/assets/1232d5a7-86bd-4c6d-87e5-c149ed710501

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
   vmlab new demo                                      # fresh VM, desktop ready
   vmlab cp .\myapp demo:C:\myapp                      # copy files in
   vmlab exec demo -- 'C:\myapp\myapp.exe --version'   # run commands on its desktop
   vmlab cp demo:C:\myapp\log.txt .\log.txt            # copy files out
   vmlab rm demo                                       # delete the VM
   ```

## Core commands

| Command | What it does |
|---|---|
| `vmlab new [name]` | Create a fresh VM (`--image`, `--cpu`, `--memory`, `--static-memory`, `--offline`, `--no-secure-boot`, `--provision`) |
| `vmlab exec <vm> -- '<cmd>'` | Run PowerShell on the VM desktop (`--admin`, `--file`, `--timeout`, `--json`) |
| `vmlab cp <src> <dst>` | Copy files or folders between this PC and `<vm>:<path>` (`--json`) |
| `vmlab ui <vm> <cmd> ...` | Drive app UI (`inspect`, `click`, `set-value`, `invoke`, `wait-for`, `send-keys`) |
| `vmlab screenshot <vm> <file.png>` | Save a PNG screenshot (works while `exec` or `ui` is running) |
| `vmlab record <vm> --start` / `--stop <file.mp4>` | Record the VM screen to MP4 in the background |
| `vmlab sleep` / `start` / `stop` / `reset <vm>` | Freeze to 0 MB RAM, wake or start, shut down, or reset to clean desktop |
| `vmlab net <vm> [on\|off]` | Check or toggle VM internet-only network access |
| `vmlab list` / `rm <vm>...` | List your VMs (`--json`) or delete them (`--all`) |
| `vmlab open <vm>` | Open the VM's Hyper-V desktop window |
| `vmlab images` / `image` | Add, list, save, set default, or remove base images (`image add --eval` / `--source`) |
| `vmlab status` | Show service health, active VMs, standby pool, and image expiry |
| `vmlab doctor` | Check CLI, account, Hyper-V, service, pipe access, and recent logs (no admin) |

Run `vmlab <command> --help` for full options and examples.

## Performance

Measured on idle Windows 11 hosts running 1 VM at a time (4 vCPUs, 4 GB Dynamic Memory, fresh trimmed Standard User base image, `vmlab 0.7.0`):

- **x64:** 16-core x64, 64 GB RAM, SSD (Windows 11 Enterprise Evaluation, 26300.9457)
- **Arm64:** 12-core Arm64, 32 GB RAM, NVMe SSD (Windows 11 Enterprise LTSC, 28000.1)

| Operation | x64 | Arm64 |
|---|---|---|
| `vmlab new` (standby) | 11.2 s | 6.8 s |
| `vmlab new` (cold) | 53.5 s | 32.8 s |
| `vmlab exec` (warm desktop, median of 5) | 567 ms | 1.22 s |
| `vmlab exec --admin` (median of 3) | 2.88 s | 2.03 s |
| `vmlab cp` (50 MB random, in / out) | 3.4 s / 3.5 s | 1.2 s / 4.8 s |
| `vmlab screenshot` (1920x1080 PNG) | 1.60 s | 0.58 s |
| `vmlab ui` (`list-windows` / `inspect`) | 183 ms / 681 ms | 242 ms / 348 ms |
| `vmlab sleep` / `vmlab start` | 4.6 s / 12.2 s | 2.0 s / 7.7 s |
| `vmlab reset` | 54.6 s | 31.7 s |
| `vmlab rm` | 2.8 s | 1.5 s |
| Idle VM host RAM (after 30 s) | 2.04 GB | 2.74 GB |

## More docs

- [Setup guide](docs/setup.md) — requirements, installer options, manual downloads and verification, Windows images, `--provision`, multi-user setup, standby pool, Arm64, uninstall, and licensing.
- [Agents, CI & app testing](docs/automation.md) — MCP server (`vmlab mcp`), unattended CI and `--json` outcomes, `vmlab ui`, `vmlab record`, and testing notes.
- [Images & VM lifecycle](docs/images.md) — multiple base images, `image save`, `reset`, `sleep`/`start`/`stop`, `open`, Dynamic Memory, and standby pool.
- [Architecture & building](docs/architecture.md) — how vmlab works, isolation model, and building from source.
- [Security](SECURITY.md) — reporting vulnerabilities and isolation boundaries.

Licensed under the [MIT license](LICENSE).
