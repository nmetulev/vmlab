# Images and VM lifecycle

This guide covers managing multiple base images, saving derived images, resetting or sleeping VMs, opening a VM window, and configuring memory and the standby pool.

## Base images

A base image is the read-only Windows disk that new VMs start from. After installing vmlab, build your first image (named `default` by default) or add more images with `vmlab image add` (`--eval` runs without admin on x64; `--source` requires an Administrator terminal):
```powershell
vmlab image add --eval                                                    # x64: free 90-day Windows 11 Eval (no admin)
vmlab image add --source C:\iso\win10-ltsc-2021.iso --name win10-ltsc     # add a second image (Administrator terminal)
vmlab new t1 --image win10-ltsc                                           # omit --image to use the default
vmlab image list                                                          # (same as 'vmlab images')
#   default        * Windows 11 Enterprise, 26100.1742                 19.9 GB  2 VMs
#   win10-ltsc       Windows 10 Enterprise LTSC Evaluation, 19044.1288  8.3 GB  2 VMs
```

- `*` marks the default image used by `vmlab new`.
- `vmlab list`, `vmlab new`, and MCP `vm_new` report each VM's image name and Windows build so test results can be traced back.
- Rebuilding an existing image (`vmlab image add --source <file> --name <name> --force` or `--eval --force`) deletes only the VMs created from that image. VMs from other images are untouched. On multi-user PCs, non-admin users cannot overwrite another user's image or delete another user's VMs.
- Base images built before the Standard User split keep working unchanged and are marked `(legacy admin desktop)` in `vmlab images`. Rebuild them with `vmlab image add --source/--eval --force` to adopt the Standard User `vmlab` desktop.

Pass `--json` to `vmlab images` or `vmlab image list` for machine-readable output (returns `[]` when no images exist). Each entry includes an opaque `id` and UTC `created` timestamp that change whenever an image is rebuilt or saved:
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

### Save a prepared VM as an image

To build a derived image in ~2 minutes without reinstalling Windows from an ISO, customize a VM, shut it down cleanly with `vmlab stop`, and save it:
```powershell
vmlab new prep
vmlab exec prep --admin -- 'choco install git -y'
vmlab stop prep
vmlab image save prep --name with-tools
```
New VMs from `with-tools` start with everything saved on `prep`'s disk.
- The VM must be stopped cleanly with `vmlab stop` first so Windows flushes all writes to disk.
- Saved images are not sysprepped: they keep the same guest accounts and password as the source image.
- Images saved from a Windows evaluation image keep the source image's 90-day evaluation expiry. When it expires, build a new image under another name and reapply any customizations; replacing an image deletes its VMs.
- Use `vmlab image save` for per-user `vmlab` desktop customizations or fast derived images. For repeatable automated builds from an ISO/VHDX with machine-wide settings, use `vmlab image add --provision` (see [Setup guide](setup.md#provisioning-base-images)).

### Provision a new VM (`--provision`)

To apply a checked-in WinGet Configuration file (`.dsc.yaml`, `.winget`, `.yaml`) or PowerShell script (`.ps1`) to a new VM without rebuilding a base image, pass `--provision <file>` to `vmlab new`:
```powershell
# Boot a fresh VM (using standby when available) and apply a WinGet Configuration file
vmlab new dev --provision .\dev-box.dsc.yaml

# Optional: save the provisioned VM as a reusable base image for fast subsequent launches
vmlab stop dev
vmlab image save dev --name dev-box
vmlab new --image dev-box
```

- Supported file types are `.dsc.yaml`, `.winget`, `.yaml`, and `.ps1` (local file up to 1 MB, no UNC paths or symlinks/junctions). The CLI reads the file under your account and sends it to the service.
- Provisioning runs elevated as `vmlab-admin` right after the VM desktop is ready, then deletes the staged file inside the VM.
- Because provisioning affects only your own throwaway VM, no administrator rights are required on the host (including on shared PCs).
- If provisioning fails or is cancelled, `vmlab` deletes the throwaway VM and its disk so no half-built VM is left behind.
- `vmlab reset` returns the VM to its base image, not the provisioned state. Use `vmlab stop` and `vmlab image save` to keep provisioned changes across new VMs and resets.
- Default `vmlab new --provision` requests still claim a standby VM when available and run provisioning after wake.

### Project environments with `vmlab up` (`vmlab.json`)

Check in a `.vmlab/vmlab.json` (or root `vmlab.json`) file so teammates can clone a repository and bring up a consistent Windows VM with one command:
```json
{
  "name": "web-dev",
  "image": "default",
  "cpu": 4,
  "memoryGB": 8,
  "winget": [
    "Microsoft.DotNet.SDK.10",
    "OpenJS.NodeJS.LTS"
  ],
  "postCreateCommand": "dotnet --info"
}
```
```powershell
vmlab up                             # create the VM, install WinGet packages, run postCreateCommand
vmlab up                             # idempotent: starts an off/sleeping VM or reports it is running
vmlab up --recreate                  # delete the existing VM and rebuild it from vmlab.json
vmlab up --file .\ci\vmlab.json      # use a specific config file
vmlab up --json                      # print one JSON result object to stdout
```

Supported `vmlab.json` fields (unknown properties are rejected to catch typos):
- `name` (optional string): VM name (2 to 40 letters, digits, `.`, `_`, or `-`). If omitted, `vmlab` derives a sanitized name from the project folder.
- `image` (optional string): base image name. Omit or set `"default"` to use the default image.
- `cpu` (optional integer, `1` to `16`): virtual CPUs.
- `memoryGB` (optional integer, `2` to `32`): maximum RAM in GB.
- `staticMemory` (optional boolean): pin full RAM up front instead of Dynamic Memory.
- `offline` (optional boolean): disable all network access (cannot be combined with `winget`).
- `noSecureBoot` (optional boolean): disable UEFI Secure Boot.
- `winget` (optional string array): WinGet package IDs. `vmlab` generates an in-memory PowerShell provisioning script (`winget.ps1`) that runs elevated as `vmlab-admin` and installs each package with `--scope machine` so dual-scope tools (such as VS Code, Python, .NET SDK, Node.js, and 7-Zip) are available to desktop user `vmlab`. User-only packages fail loudly instead of silently installing under `vmlab-admin`; install user-scoped packages in `postCreateCommand` so they install under desktop user `vmlab`.
- `provision` (optional string): relative path inside the project folder to a `.dsc.yaml`, `.winget`, `.yaml`, or `.ps1` file, resolved relative to the `vmlab.json` folder (rooted paths and escapes above the project root are rejected). Cannot be combined with `winget`.
- `postCreateCommand` (optional string): PowerShell command run inside the VM as Standard User `vmlab` right after creation or `--recreate`. It does not re-run when `vmlab up` starts an existing VM.

Notes:
- When `--file` is omitted, `vmlab up` checks `.vmlab\vmlab.json` and `vmlab.json` in the current folder (local disk files only; symlinks, junctions, and UNC paths are rejected). If both exist, pass `--file <path>` to choose one.
- Edits to `vmlab.json` (such as `image`, `cpu`, `memoryGB`, or `staticMemory`) only apply when you recreate the VM with `vmlab up --recreate`. When reusing an existing VM, `vmlab up` warns on drift and fails if `vmlab.json` sets `"offline": true` while the existing VM still has network access enabled.
- If `postCreateCommand` fails, `vmlab up` prints its output, deletes the half-initialized VM (matching `vmlab new --provision`), and returns the command's non-zero exit code so retrying `vmlab up` starts clean.

### Switch default or remove an image

```powershell
vmlab image default with-tools   # make with-tools the default for 'vmlab new'
vmlab image rm win10-ltsc        # delete an image that no VM uses
```

## VM lifecycle (`reset`, `sleep`, `stop`, `start`)

| Command | Effect on RAM / CPU | Effect on disk / state | When to use |
|---|---|---|---|
| `vmlab reset <vm>` | Stays running | Wipes all changes back to clean post-boot desktop in seconds | Repeat clean tests without `rm` + `new` |
| `vmlab sleep <vm>` | 0 MB RAM, 0% CPU | Saves RAM to disk; keeps open apps and files | Pause idle VMs and wake fast (~8–10 s) with `vmlab start` |
| `vmlab stop <vm>` | 0 MB RAM, 0% CPU | Clean Windows shutdown; keeps disk and copied files | Prepare a VM for `vmlab image save` or save disk space vs. `sleep` |
| `vmlab start <vm>` | Running | Boots a stopped VM or wakes a sleeping VM to its desktop | Resume a stopped or sleeping VM |

Notes:
- `vmlab sleep` checks free host disk space first (requiring VM memory + 5 GB reserve). Running `exec`, `ui`, `cp`, or `screenshot` on a sleeping VM fails fast with a hint to run `vmlab start`.
- When your PC restarts, running VMs power off without a guest shutdown (run `vmlab stop` or `vmlab sleep` first if you need to keep unsaved state); sleeping VMs remain saved on disk.
- `vmlab reset` restores the VM's `vmlab-clean` Hyper-V Standard Checkpoint (or recreates a cold VM's differencing disk and snapshots it lazily for future resets).

## Open a VM's window (`vmlab open`)

`vmlab open <vm>` opens the VM in Hyper-V's Virtual Machine Connection (`vmconnect.exe`), already signed in as `vmlab`, so you can inspect or debug interactively. Closing the window leaves the VM running.

- Requires Hyper-V access (membership in the `Hyper-V Administrators` group, or an elevated admin terminal).
- By default, `vmlab open <vm>` disables Remote Desktop services in the VM so the window opens directly to the signed-in Basic Session desktop without asking for a password.
- If you open a VM from Hyper-V Manager and it asks for a password, turn off **View > Enhanced session**.
- If you need guest administrator credentials (for a UAC prompt inside the VM), the admin account is `vmlab-admin` (`vmlab` on legacy single-account images). Its random per-image password is stored in `C:\ProgramData\vmlab\config.json` (readable by administrators only):
  ```powershell
  (Get-Content C:\ProgramData\vmlab\config.json | ConvertFrom-Json).images.default.password   # run in an admin terminal
  ```

### Enhanced Session Mode for audio and microphone (`--enhanced`)

Pass `--enhanced` when you need speaker playback or microphone recording inside the VM:

```powershell
vmlab open myvm --enhanced
```

When you pass `--enhanced`, `vmlab`:

- Verifies Hyper-V Enhanced Session Mode is enabled on the host (if it is off, an administrator must run `Set-VMHost -EnableEnhancedSessionMode $true` once).
- Enforces `fDenyTSConnections = 1` before starting `TermService`, `vmicrdv` (when present), and Windows audio services inside the VM so TCP port 3389 stays closed (Enhanced Session runs over VMBus only).
- Sets `fDisableCam = 0` (audio playback) and `fDisableAudioCapture = 0` (microphone capture) in the guest RDP settings, and adds `vmlab` to the local `Remote Desktop Users` group (`S-1-5-32-555`).
- On modern two-account images (`vmlab-admin` + `vmlab`), generates a fresh per-VM random password for `vmlab`, syncs Windows `AutoAdminLogon` (LSA `DefaultPassword`, with no plaintext registry password), and prints the sign-in password to your terminal (never written to `service.log`). Each `--enhanced` call rotates `vmlab`'s local password, which can reset local DPAPI secrets on that throwaway VM. On legacy single-account images, no per-VM password is generated; sign in with the image password from `C:\ProgramData\vmlab\config.json` (from an Administrator terminal) or rebuild the image.
- Pre-configures `%APPDATA%\Microsoft\Windows\Hyper-V\Client\1.0\vmconnect.rdp.<vm-guid>.config` to enable audio playback and microphone capture while preserving your existing display and consent settings.

To return the VM to Basic Session afterward (for example before running `vmlab ui`, `vmlab screenshot`, or `vmlab image save`), run `vmlab open <vm>` without `--enhanced`. `vmlab` reconnects `vmlab`'s desktop session to the local console, removes `vmlab` from `Remote Desktop Users`, and disables Remote Desktop services again. Run `vmlab open <vm>` or `vmlab reset <vm>` before `vmlab image save` so `--enhanced` state is not baked into saved base images. Running `vmlab reset <vm>` reverts all guest changes back to the clean base image.

## Dynamic Memory and `--static-memory`

By default, new VMs use **Hyper-V Dynamic Memory** so idle VMs consume less host RAM:
- **Minimum:** `min(1 GB, --memory)`
- **Startup:** `min(2 GB, --memory)`
- **Maximum:** `--memory` (default `4` GB, range `2`–`32` GB)
- **Buffer:** 20%

Pass `--static-memory` (or MCP `static_memory: true`) to pin the full `--memory` allocation up front for workloads sensitive to memory ballooning:
```powershell
vmlab new bench --memory 8 --static-memory
```

`vmlab list` displays both assigned and configured max memory. `vmlab list --json` includes `memGB`, `memAssignedMB`, and `dynamicMemory`.

## Secure Boot (`--no-secure-boot`)

New Generation 2 VMs boot with UEFI Secure Boot enabled by default. Pass `--no-secure-boot` (or MCP `no_secure_boot: true`) to disable UEFI Secure Boot on the VM, for example when loading test-signed drivers or custom OS binaries:
```powershell
vmlab new driver-test --no-secure-boot
```

Secure Boot stays off across `vmlab stop`, `vmlab start`, `vmlab sleep`, and `vmlab reset`. `vmlab image save` saves only the disk image, not VM firmware settings.

## Standby pool

When enabled, `vmlab` keeps at most one **saved-state standby VM** (0 GB idle RAM, hidden from `vmlab list`) built from the default image. A default `vmlab new` claims it atomically and resumes in seconds instead of booting cold.

- **Defaults:** Enabled by default on single-user PCs; disabled by default on multi-user/shared hosts.
- **Toggle:** `vmlab standby on|off` (inspect with `vmlab standby` or `vmlab status`).
- **When standby is bypassed:** VMs created with `--offline`, `--static-memory`, `--no-secure-boot`, custom `--cpu` or `--memory`, or a non-default `--image` boot cold without using the standby VM.
- **Low-RAM safeguard:** Standby replenishes after 60 seconds of idleness. On PCs with 16 GB or less total RAM, replenishment waits until no user VMs are running (and any in-flight standby build is cancelled before a foreground `new`, `start`, or `reset`) so background standby never competes for RAM with active VMs.
