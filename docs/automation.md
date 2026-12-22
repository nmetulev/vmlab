# Agents, CI, and app testing

This guide covers connecting AI agents via MCP, running unattended CI jobs with `--json`, testing Windows desktop apps with `vmlab ui` and `vmlab record`, and important testing caveats.

## Use vmlab from an AI agent (MCP)

`vmlab mcp` runs a stdio MCP server so AI agents can create, drive, and delete VMs without running untrusted code on your PC.

Example configuration for Copilot CLI (`~/.copilot/mcp-config.json`):
```json
{
  "mcpServers": {
    "vmlab": {
      "type": "local",
      "command": "vmlab",
      "args": ["mcp"],
      "tools": ["*"]
    }
  }
}
```
Restart your agent app after installing vmlab so it sees `vmlab` on `PATH`.

### Restricting host file access (`--root`)

Untrusted code in a VM could print prompt-injection text asking the agent to copy sensitive files (such as `~\.ssh`) into the VM. To prevent this:
- `vmlab mcp` restricts `vm_new` (`provision`), `vm_copy_in`, `vm_copy_out`, `vm_screenshot`, and `vm_record` to one folder on your PC: the working directory where `vmlab mcp` started, or the folder passed via `--root`:
  ```json
  "args": ["mcp", "--root", "C:\\work"]
  ```
  Paths that traverse symlinks or junctions leading outside `--root` are rejected.
- `vmlab mcp` labels stdout and stderr returned from a VM as untrusted data, and strips terminal escape sequences, unsafe control characters, and Unicode BiDi overrides from plain-text VM output (while keeping `structuredContent` raw, matching `--json`).

### Available MCP tools

| Tool | Purpose |
|---|---|
| `vm_new` | Create a VM (`name`, `image`, `cpu`, `memory_gb`, `static_memory`, `offline`, `no_secure_boot`, `provision`) |
| `vm_images` | List base images with id, created timestamp, Windows edition/build, size, default marker, and expiry |
| `vm_list` | List your VMs with state, uptime, CPUs, memory, and image |
| `vm_exec` | Run PowerShell on the VM desktop as Standard User `vmlab` (`timeout_sec`: 10–3600) |
| `vm_exec_admin` | Run PowerShell elevated as `vmlab-admin` with no desktop (`timeout_sec`: 10–3600) |
| `vm_ui` | Drive app UI (`args` array matching `vmlab ui` commands) |
| `vm_copy_in` / `vm_copy_out` | Copy files or folders into or out of the VM (confined to `--root`) |
| `vm_screenshot` | Save a 1920x1080 PNG screenshot of the VM (confined to `--root`) |
| `vm_record` | Start or stop MP4 screen recording (`action`: `start` or `stop`, `host_path`, `fps`, `max_edge`, `cursor`, `duration_sec`) |
| `vm_sleep` / `vm_start` / `vm_stop` / `vm_reset` | Sleep, wake/start, shut down, or reset a VM to clean desktop |
| `vm_net` | Check or toggle internet-only network access on a standard VM (`state`: `on` or `off`; omit to query) |
| `vm_rm` | Delete a VM |
| `vm_wait` | Continue waiting for a call that exceeded 45 seconds using its returned `job` ID |

Calls taking longer than 45 seconds return a `job` ID for `vm_wait` so MCP clients do not time out. `vm_exec`, `vm_exec_admin`, `vm_ui`, `vm_copy_in`, and `vm_copy_out` also return the `--json` outcome object as `structuredContent`.

## Running commands (`exec`)

Put commands in **single quotes** so your host shell passes quotes, pipes (`|`), and `$variables` directly to the VM:
```powershell
vmlab exec demo -- 'Get-Process | Select-Object -First 3'
```
You can also run a local script file:
```powershell
vmlab exec demo --file .\script.ps1 --timeout 900
```

Key behavior:
- **Exit codes:** `exec` returns the script's `exit N`, or else the exit code of the last program it ran. A failed PowerShell cmdlet does not set an exit code by itself — start with `$ErrorActionPreference = 'Stop'` to exit with `1` on any cmdlet error.
- **Timeouts and cancellation:** Default timeout is 600 seconds (10 min); change with `--timeout <sec>` (10–3600). `Ctrl+C` stops the command inside the VM too.
- **Output limit:** Stdout and stderr each keep up to the last 256 KB.
- **Terminal output sanitization:** Interactive CLI output (`exec`, `exec --admin`, `ui`, and `cp`) and plain-text MCP output strip terminal escape sequences, unsafe control characters, and Unicode BiDi overrides from VM output. Pass `--json` (or read MCP `structuredContent`) to get raw, unmodified text.
- **Encoding and environment:** Stdout, stderr, and PowerShell redirection (`>` / `>>` / `Out-File`) default to UTF-8. Each `exec` runs in a fresh process that refreshes persistent Machine and User environment variables (including `Path`) from the registry, while temporary `$env:FOO` assignments stay isolated to that command.
- **Standard User vs. Admin profiles:** On newly built images, `vmlab exec` runs as Standard User `vmlab` (interactive desktop, not in `Administrators`), while `vmlab exec --admin` runs elevated as `vmlab-admin` (no desktop). Because they have separate profiles (`$HOME`, `HKCU`, user `PATH`, `Cert:\CurrentUser`), use `--admin` for machine-wide installs, services, and `Cert:\LocalMachine` certificates, and plain `vmlab exec` for UI apps, UI automation, screen recording, and per-user installs (`Add-AppxPackage`). Older base images built before the Standard User split keep working unchanged and appear as `(legacy admin desktop)` in `vmlab images`; rebuild them with `vmlab image add --source/--eval --force` to adopt the Standard User desktop.

## Unattended runs and CI (`--json`)

Every command exits with `0` on success and non-zero on failure. For `exec` and `ui`, the exit code matches the command inside the VM (`exit 3` exits `vmlab` with `3`).

To distinguish a failing test from a `vmlab` or VM failure, pass `--json` (before or after `<vm>`) to `exec`, `exec --admin`, `ui`, or `cp`. Stdout prints one JSON outcome object:
```powershell
vmlab exec vm1 --json -- 'C:\tests\run.ps1'
# {"vm":"vm1","outcome":"script_failed","exit":3,"timeoutSec":600,"durationSec":41.2,"stdout":"...","stderr":"...","error":null}
```

| `outcome` | Meaning | Process exit code |
|---|---|---|
| `ok` | The command ran and returned `0` (or, for `cp`, the copy succeeded). | `0` |
| `script_failed` | The command ran and returned a non-zero exit code (reported in `exit`). | `exit` |
| `timeout` | `vmlab` stopped the command after `timeoutSec`. | `1` |
| `vm_error` | Could not run or finish: no such VM, VM off, service not running, copy failed. `error` explains why. | `1` |
| `cancelled` | Stopped with `Ctrl+C`. | `130` |

`vmlab cp --json` returns `"exit": null` because file copies do not run a guest process. `--json` keeps `stdout` and `stderr` raw and unmodified without terminal sanitization.

To inspect base images in scripts, pass `--json` to `vmlab images` or `vmlab image list` (returns `[]` when no images exist). Each entry includes an opaque `id` and UTC `created` timestamp (`null` if a legacy image file is missing). Rebuilding an image under the same name assigns a new `id` and `created` value so callers can detect changes:
```powershell
vmlab images --json   # same as: vmlab image list --json
```
```json
[
  {
    "name": "default",
    "id": "7f8c3d2e-9a41-4b5e-8c1a-2e6f0a9b3d4c",
    "created": "2026-04-10T18:22:05Z",
    "windows": "Windows 11 Enterprise, 26100.1742",
    "sizeGB": 19.9,
    "vms": 2,
    "default": true,
    "evalExpires": null,
    "adminUser": "vmlab-admin",
    "exists": true
  }
]
```

A VM stays alive after a failed run until you delete it, so collect logs and screenshots before cleanup:
```powershell
vmlab exec vm1 --json -- 'C:\tests\run.ps1' > result.json
vmlab cp vm1:C:\tests\logs .\artifacts\logs
vmlab screenshot vm1 .\artifacts\screen.png
vmlab rm vm1
```

## Test a Windows app (`ui`, `record`, `screenshot`)

Build and sign an MSIX on your PC (for example, `winapp package .\MyApp.csproj --cert devcert.pfx`), then install and launch it in a VM:
```powershell
vmlab new vm1
vmlab cp .\MyApp.msix vm1:C:\pkg\MyApp.msix
vmlab cp .\devcert.pfx vm1:C:\pkg\devcert.pfx
vmlab exec vm1 --admin -- 'Import-PfxCertificate C:\pkg\devcert.pfx -CertStoreLocation Cert:\LocalMachine\TrustedPeople -Password (ConvertTo-SecureString password -AsPlainText -Force)'
vmlab exec vm1 -- 'Add-AppxPackage C:\pkg\MyApp.msix; Start-Process "shell:AppsFolder\$((Get-AppxPackage <Name>).PackageFamilyName)!App"'
vmlab screenshot vm1 app.png
```
- `<Name>` is the `Identity Name` in `Package.appxmanifest`.
- Missing frameworks (such as the Windows App Runtime) install automatically from the Store.
- Windows will not reinstall the same package version over itself: remove the old build first (`Get-AppxPackage <Name> | Remove-AppxPackage`) or start from a clean VM (`vmlab reset` or `vmlab rm` + `vmlab new`).
- `vmlab screenshot` bypasses the per-VM lock and works even while `exec` or `ui` is running on the same VM.

### Drive app UI (`vmlab ui`)

`vmlab ui` runs the same commands, selectors, and options as `winapp ui` with nothing to install inside the VM. Failing steps exit non-zero:
```powershell
vmlab ui vm1 inspect -a MyApp -i                                       # list interactive controls and selectors
vmlab ui vm1 set-value NameBox "Ada" -a MyApp                          # label, AutomationId, or inspect slug
vmlab ui vm1 invoke Greet -a MyApp
vmlab ui vm1 wait-for Result --value "Hello, Ada!" -a MyApp            # waits up to 5 s (-t <ms>)
vmlab ui vm1 send-keys "ctrl+a text=Grace" -a MyApp --via send-input   # --no-activate skips bringing app to front
vmlab ui vm1 send-keys win                                             # omit -a/-w to send global shortcuts or type into focus
vmlab ui vm1 click Greet -a MyApp                                      # or --at x,y [--no-activate]
```
Run `vmlab ui vm1 --help` for the full command reference. Agents pass the same arguments via `vm_ui`, for example `{"vm":"vm1","args":["invoke","Greet","-a","MyApp"]}`.

`vmlab ui` uses [Microsoft.Windows.SDK.BuildTools.WinApp.UIAutomation](https://www.nuget.org/packages/Microsoft.Windows.SDK.BuildTools.WinApp.UIAutomation), the engine behind `winapp ui` (pinned to `0.8.0` while pre-1.0).

### Record the VM screen (`vmlab record`)

Start recording before running `exec` or `ui`. `--start` returns immediately while recording runs in the background; `--start` and `--stop` themselves wait for any active command on that VM:
```powershell
vmlab record vm1 --start --cursor          # returns immediately
vmlab ui vm1 invoke Greet -a MyApp         # run your test steps
vmlab record vm1 --stop .\test.mp4         # Saved .\test.mp4: 34.6 s, 519 frames (15 fps), 1920x1080, 2.5 MB
```
Options for `--start`:
- `--fps <n>` — frames per second (default `15`).
- `--max-edge <px>` — scale longest side to at most `<px>` pixels.
- `--cursor` — draw the mouse pointer (does not draw click rings).
- `--duration-sec <n>` — stop automatically after `<n>` seconds.

Agents use `vm_record` with `action` set to `start` and `stop`. Only one recording runs per VM at a time.

## Testing notes

- **Developer Mode is on by default** (`AllowDevelopmentWithoutDevLicense = 1`), so loose MSIX registration works out of the box. To test non-Developer-Mode behavior, turn it off live without a reboot:
  ```powershell
  vmlab exec <vm> --admin -- "reg add HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock /v AllowDevelopmentWithoutDevLicense /t REG_DWORD /d 0 /f"
  ```
- **Restart open shells after installing vmlab.** Already-open terminals and agent shells do not inherit the updated Machine `PATH` until restarted. Until then, call `C:\Program Files\vmlab\vmlab.exe` directly.
- **Screen recordings default to `15 fps`.** You can change the rate with `--fps`, up to the VM's software capture limit. Recordings are for visual verification, not frame-rate benchmarking.
- **No GPU inside VMs.** Hyper-V VMs render in software (WARP), so GPU and rendering benchmarks do not reflect real hardware.
- **VMs share host CPU.** Heavy builds or other work on your PC skew timing measurements inside a VM.
- **Evaluation desktop watermark.** Windows 11 24H2/25H2 evaluation images keep a `26100` desktop watermark even after servicing to `26300.xxxx`. Run `vmlab new` or `vmlab list` to see the real build number.
- **Screenshot color depth.** `vmlab screenshot` uses Hyper-V's thumbnail API (16-bit color), so smooth gradients can show banding.
