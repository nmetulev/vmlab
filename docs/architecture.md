# How vmlab works

vmlab is one exe with three jobs: the command line (`vmlab new`, `exec`, …), the MCP server for agents (`vmlab mcp`),
and a Windows service that does the Hyper-V work. Installing vmlab (via the `.msi` installer or `install.ps1`) and building from a local `--source`
ISO/VHDX run elevated; after setup, `vmlab image add --eval` (single-user x64 PCs) and all day-to-day VM commands run
without admin through the service's fixed set of commands.

## 1. Setup and base images

```mermaid
flowchart TD
    A["Install vmlab-x64.msi / vmlab-arm64.msi<br/>or run install.ps1"] --> B["One UAC prompt:<br/>install exe + scripts to Program Files,<br/>update PATH, register & start 'vmlab' service,<br/>enable Hyper-V if needed"]
    B --> C["Create a base image:<br/>vmlab image add --eval (x64, no UAC)<br/>or --source win.iso (admin terminal)"]
    C --> D["Service checks ownership & locks;<br/>stages --source as caller or downloads<br/>Microsoft Eval ISO + checks SHA-256"]
    D --> E["Apply ISO or copy VHDX;<br/>add answer file (vmlab + vmlab-admin),<br/>guest helper, policies offline"]
    E --> F["First boot in build VM (internet-only):<br/>harden C:\vmlab, delete answer file,<br/>trim services, run optional --provision,<br/>seal read-only"]
    F --> G["Atomic swap under Global\vmlab-config;<br/>ready for: vmlab new"]
```

**Install (MSI installer or `install.ps1`, admin once, ~3 seconds):** Run `vmlab-x64.msi` or `vmlab-arm64.msi` (or
`install.ps1`, which downloads, verifies, and runs `msiexec /i ... /qn`). Windows Installer elevates once, stops any
running `vmlab` service, installs `vmlab.exe` and `scripts\*` (including `vmlab-ui.exe`) into `C:\Program Files\vmlab`,
adds `C:\Program Files\vmlab` to Machine `PATH`, creates the **vmlab** Start Menu shortcut, and registers the `vmlab`
`LocalSystem` service. Its deferred post-install step validates `C:\ProgramData\vmlab` ownership and absence of links, probes Hyper-V before
mutating `config.json`, secures `C:\ProgramData\vmlab`, records the installing user's SID in `config.json` (preserving
existing images and `AllowedSids`), enables Hyper-V if needed (scheduling a reboot with exit `3010`), starts and
verifies the `vmlab` service, and then removes any legacy `nmetulev.vmlab` MSIX package and temporary backups.
Upgrading installs the new `.msi` in place, and uninstalling from Windows Installed Apps cleans up standby and
temporary files, removes the `vmlab` service, files, Start Menu shortcut, and Machine `PATH` entry, and preserves user
VMs and base images (pass `VMLAB_PURGE=1` to `msiexec /x` to remove all vmlab VMs and `C:\ProgramData\vmlab`). Day-to-day
standby pool toggling uses `vmlab standby [on|off]` over the named pipe.

**Build a base image (`vmlab image add`):** Once the service is running, `vmlab image add --eval` (no admin needed on
single-user x64 PCs) or `vmlab image add --source <windows.iso | windows.vhdx>` (elevated Administrator terminal) builds
a base image inside the service and streams progress over the named pipe (Ctrl+C cancels the build and cleans up the
temporary build VM and disk):

- **Security boundaries:** For `--eval`, the service enforces `https://` and `.microsoft.com` across redirects and verifies Microsoft's published SHA-256 hash (allowed without admin on single-user PCs). For `--source <file>`, an elevated administrator terminal is required on all PCs; the service opens the file under caller impersonation (`RunAsClient`), verifies the handle against links/TOCTOU, and stages it into admin-only storage (staging `.vhdx` directly to the build target to avoid double-copying), while `build-image.ps1` runs the host's `System32\bcdboot.exe` first (falling back to a reparse-checked image `bcdboot.exe` only on admin `--source` ISOs if host `bcdboot` fails, such as older Windows 10 ISOs on 26xxx hosts) and rejects reparse points inside the mounted disk (allowing only CompactOS WOF regular files). For `--provision <file>`, the CLI validates and reads the file under the caller's token (local drive only, `.ps1`/`.dsc.yaml`/`.winget`/`.yaml`, up to 1 MB, no links) and sends its content over the pipe so `LocalSystem` never opens a caller-supplied provision path. On shared multi-user PCs (whenever the allowlist does not
contain solely the caller's own user SID), `--provision`, `image default`, and creating/replacing the default image
require an elevated administrator. Replacing an existing image requires `--force`, drains/blocks concurrent image operations (`new`, `reset`, `image-save`, `image-rm`, `image-default`) via a service swap gate, verifies owner/admin authorization, and never lets a non-admin delete another user's VMs.
- **Image build (`build-image.ps1`):** An ISO's Windows image is applied to a new virtual disk; a sysprepped VHDX is
  copied. With `--eval`, the service downloads Microsoft's Windows 11 Enterprise evaluation ISO from
  `*.microsoft.com` and verifies Microsoft's published SHA-256 hash; the ISO is deleted once the disk is built, and
  `vmlab status` counts down its 90 days. The answer file creates two local accounts with separate random passwords:
  Standard User `vmlab` (`Users` group only, signed in automatically on the interactive desktop) and local
  administrator `vmlab-admin` (`Administrators` group, used over PowerShell Direct for build, `exec --admin`, and file
  transfers), matching the image's language and this PC's system time zone. Offline, it adds the **guest helper**
  script, writes policy registry keys to turn off lock screen, Widgets, GameDVR, and web search, disables the
  screensaver, and removes OneDrive auto-start entries from the Default user profile before first sign-in.
- **First boot and sealing:** Windows boots once in a temporary build VM (`vmlab-image-build-*`) with the same
  internet-only rules as every VM. `build-image.ps1` connects over PowerShell Direct as `vmlab-admin`, disables
  lock-screen and sleep timeouts, switches the guest helper to a logon task running as `vmlab`, locks down `C:\vmlab`
  ACLs, deletes the answer file, disables WinRE Automatic Repair, trims noisy background services (`WSearch`, `SysMain`,
  `DiagTrack`, `UsoSvc`) and Defender exclusions for admin-only helper paths, and runs optional `--provision` elevated
  as `vmlab-admin` (deleting the staged file before sealing). Finally it shuts down the build VM, marks the disk
  read-only, and atomically commits the image and its random password into `C:\ProgramData\vmlab\config.json` under
  `Global\vmlab-config` (keeping the old disk until commit succeeds).

## 2. The pieces at runtime

```mermaid
flowchart LR
    You["You:<br/>vmlab CLI"] --> Pipe
    Agent["AI agent:<br/>vmlab mcp"] --> Pipe
    Pipe["Named pipe \\.\pipe\vmlab<br/>(allowed users only;<br/>client checks it's the service)"] --> Svc["vmlab service<br/>(SYSTEM)"]
    Svc -- "reads/writes as you;<br/>checks names from VMs" --> Files["Your files"]
    Svc --> Core["vmlab-core.ps1<br/>(warm workers;<br/>only your VMs)"]
    Core --> Disk["VM disk: copy-on-write<br/>on a read-only base image"]
    Core --> Net["Default Switch +<br/>internet-only rules<br/>(or no network: --offline)"]
    Core -- "PowerShell Direct<br/>(no network)" --> VM
    subgraph VM["Windows VM"]
        PipeG["\\.\pipe\vmlab-desktop<br/>(hardened single-instance pipe)"] --> Helper["Guest helper<br/>(signed-in desktop)"]
        Helper --> Spare["Warm spare powershell.exe<br/>(1 idle job-worker.ps1)"]
        Helper --> UiExe["vmlab-ui.exe<br/>(vmlab ui: UI Automation;<br/>vmlab record: MP4 in the background)"]
        Admin["Admin jobs<br/>(on-demand elevated job-worker.ps1 in C:\vmlab\admin)"]
    end
```

Both the CLI and the MCP server are thin clients. They send one JSON request over a **named pipe** that only
SYSTEM, admins, and the users added by setup can open. Before sending anything, the client checks that the process at
the other end is the `vmlab` service, so another program can't pose as it while it's stopped. The **vmlab service**
runs as SYSTEM and accepts only a fixed list of commands. When it reads or writes files on your PC (for `cp` and
`screenshot`), it does so **as you** (impersonation), so you can never reach a file you couldn't already open. The MCP
server also limits agents to one folder (`--root`, default: where it started).

The service hands each request to **vmlab-core.ps1**, which does the Hyper-V work. A few of these stay running as warm
workers, with the Hyper-V module loaded and a PowerShell Direct session open per VM, so most commands take well under a
second:

- Each VM records who created it, and only that user (or an elevated admin) can use it. While a provisioned VM is booting or running `--provision` / `vmlab up`, it holds `vmlab-provisioning;<Owner>` Notes and reports `Provisioning` in `vmlab list` until provisioning succeeds and promotes it to `vmlab;<Owner>`.
- A new VM gets a **copy-on-write disk** on top of a read-only base image (its parent disk chain is also how vmlab knows,
  later, which image and password a VM has). `vmlab image save` merges a stopped VM's disk with its image into a new
  image. New VMs and the standby VM use **Hyper-V Dynamic Memory** by default (min `min(1 GB, MemGB)`, startup
  `min(2 GB, MemGB)`, max `MemGB`, 20% buffer), configured before first boot and before capturing `vmlab-clean` so
  `vmlab reset` preserves it. Passing `--static-memory` (MCP `static_memory: true`) pins the full `MemGB` up front and
  bypasses standby. `vmlab list` reports accurate configured max RAM (`MemoryMaximum` for Dynamic Memory, `MemoryStartup`
  for static) and currently assigned RAM (`MemoryAssigned`) rather than `MemoryStartup`. When standby is enabled
  (default on single-user PCs, default off on multi-user/shared hosts; toggle with `vmlab standby on|off`), the
  service keeps at most one **saved-state standby VM** (0 GB idle RAM, hidden from `vmlab list` and `list --json`, keyed
  on the default image's name, file identity, current gateway, helper version, and memory mode, replenished only after
  60 s of real idleness; on hosts with `<= 16 GB` total physical RAM, replenishment also skips while any user VM is
  running/active, and any in-flight standby build is cancelled and pruned before a foreground `new`/`start`/`reset`
  starts so both never hold RAM together, resuming once VMs are slept, stopped, or removed). Default `vmlab new` claims
  it atomically in a few seconds; `--offline`, `--static-memory`, `--no-secure-boot`,
  custom `--cpu`/`--memory`, or non-default `--image` boot cold without checkpoint overhead. `vmlab reset` restores a
  VM's `vmlab-clean` Hyper-V Standard Checkpoint in seconds (journaling VM ownership in `C:\ProgramData\vmlab` before
  restore so an interrupted reset recovers automatically, or recreating a cold VM's differencing disk and snapshotting
  it lazily for future resets). Startup gates PowerShell Direct on Hyper-V `Heartbeat == OK`, caches the opened session,
  and disables WinRE Automatic Repair so repeated hard power-offs never strand `vmlab start`.
- The VM is on Hyper-V's Default Switch with **internet-only rules** enforced by Hyper-V in both directions: private
  IPv4 ranges (so your PC and other VMs too), multicast, broadcast and all IPv6 are blocked; only DNS and DHCP with the
  switch's gateway are allowed. Code inside the VM can't undo them. Public addresses your PC routes over a VPN are not
  blocked. `--offline` VMs have no network adapter at all.
- vmlab-core talks to the VM over **PowerShell Direct**, which goes through Hyper-V itself rather than the network.
  Copies into the VM use Hyper-V's `Copy-VMFile` (host-to-VM only, so the VM can't use it to reach your PC) staged
  through admin-only `C:\vmlab\admin\in\` and written via handle-verified `FILE_FLAG_OPEN_REPARSE_POINT` opens so
  desktop junctions or symlinks can't redirect privileged writes. Copies out of the VM read with guest administrator
  privileges (so logs anywhere in the VM can be collected) and come back in 4 MB chunks with transient-error retries
  (and adaptive per-chunk GZip with host-side decompressed size bounds for compressible files, or `Fastest` zip
  compression for folders) into a staging file the service names. The service then unpacks them as you, after checking
  that every file name stays inside the folder you copy to. So a VM never decides which file on your PC gets written.

Inside the VM, the **guest helper** starts when the Standard User `vmlab` account signs in (launched under
`conhost.exe --headless` so Windows 11 doesn't attach its console to Windows Terminal), so it runs on the real desktop
(not in `Administrators`) where UI apps and UI automation work. It listens on a single hardened local named pipe
(`\\.\pipe\vmlab-desktop`, `FILE_FLAG_FIRST_PIPE_INSTANCE`, max 1 instance, `SYSTEM` + `Administrators` FullControl and
signed-in user ReadWrite-only ACL, client-side `TokenImpersonationLevel.Identification` + `GetNamedPipeServerProcessId`
verified against admin-only `C:\vmlab\admin\helper.pid`). Desktop `exec` (as Standard User `vmlab`) runs each job in a
**pre-spawned warm spare `powershell.exe` child process** (1 idle spare of `C:\vmlab\job-worker.ps1`, refilled
asynchronously while a job runs) so desktop commands avoid PowerShell startup on the hot path while keeping idle RAM
low. Elevated `exec --admin` (over PowerShell Direct as `vmlab-admin`, or `vmlab` on older single-account base images)
launches admin-only `C:\vmlab\admin\job-worker.ps1` on demand (0 idle admin spares). Both preserve full OS-process
isolation (`Add-Type`, `[Console]::WriteLine`, `[Environment]::Exit(N)`, default CWD `C:\Windows\System32`). `vmlab ui`
and `vmlab record --start` launch `vmlab-ui.exe` directly over the pipe, and Ctrl+C uses per-job cancel flags/PIDs so
cancelling an `exec` never interrupts a running recording. On already-built base images, vmlab auto-upgrades the helper
and migrates its `vmlab-guest` logon task to `conhost.exe --headless` on first connect, recovering a dead helper via
`schtasks /run /tn vmlab-guest` and failing fast if it cannot be recovered.

`vmlab ui` is a desktop job too. vmlab.exe carries a small `vmlab-ui.exe` (built on the UI Automation engine behind
`winapp ui`), which setup installs next to the scripts. The first `vmlab ui` call on a VM copies it in with
`Copy-VMFile`, into a folder named after its content hash, so a newer vmlab brings its own copy. The job then runs it
with your arguments, passed as JSON so no shell can change them on the way.

`vmlab record --start` uses the same `vmlab-ui.exe`: a short desktop job starts it in the background as a recorder
of the whole screen, and returns once the first frame is captured. Start recording before running `exec` or `ui`:
`record --start` and `record --stop` use PowerShell Direct and the guest helper, so they wait for the per-VM lock,
while the recording itself runs detached in the VM so subsequent `exec` and `ui` commands run without waiting. `--stop`
writes a stop flag in read-only `C:\vmlab\cancel\record.stop` that the recorder watches; it finishes the MP4, and vmlab
copies it out the same way as `cp` (as plain bytes, rejecting reparse points, saved as you via an atomic sibling temp
file that preserves existing destination ACLs). If the pull or host export fails, the completed recording stays in
`C:\vmlab\rec` so `record --stop` can be retried to another path; once the destination file is committed, vmlab sends
an internal `record-ack` under the per-VM lock to delete only the matching `recordingId`. Only one recording per VM
runs at a time.

`vmlab screenshot` bypasses the per-VM lock and runs concurrently even while `exec` or `ui` is active on the same VM:
it reads the display directly through Hyper-V's host-side WMI `GetVirtualSystemThumbnailImage` API without touching
PowerShell Direct or the guest helper, and does not claim worker PSSession affinity for that VM.

Three more ways to manage a VM: `vmlab sleep` checks free host disk space (requiring VM memory + 5 GB reserve), saves a
running VM's memory to disk (`Save-VM`, 0 MB RAM / 0% CPU), and evicts cached host sessions/CIM handles so idle VMs keep
their full desktop state and wake in ~8–10 s via `vmlab start` (commands like `exec`/`ui`/`cp`/`screenshot` fail fast on
a sleeping VM with a wake hint). `vmlab stop` shuts Windows
down cleanly and keeps the disk, so `vmlab start` brings it back with everything copied into it. `vmlab open` starts
Hyper-V's Virtual Machine Connection on your desktop (that needs Hyper-V rights); by default, vmlab reconnects any
detached `vmlab` session to the local console (using a temporary `S-1-5-18` SYSTEM scheduled task `vmlab-tscon-recover`
running `tscon`), removes `vmlab` from `Remote Desktop Users`, and turns Remote Desktop services off in the VM so the
window opens directly to the signed-in Basic Session desktop. Passing `--enhanced` checks that host Enhanced Session
Mode is enabled, enforces `fDenyTSConnections = 1` (keeping TCP 3389 closed over VMBus), enables guest audio and
microphone redirection (`fDisableCam = 0`, `fDisableAudioCapture = 0`), grants `vmlab` `Remote Desktop Users` access
by SID (`S-1-5-32-555`), sets a per-VM random `vmlab` password synced with LSA `DefaultPassword` on two-account images,
and pre-configures the user's `vmconnect.rdp.<vm-guid>.config` for speaker and microphone redirection.
## 3. What happens on `vmlab exec`

```mermaid
sequenceDiagram
    participant CLI as vmlab CLI
    participant Svc as vmlab service
    participant Core as vmlab-core.ps1
    participant Helper as Guest helper (VM desktop)
    CLI->>Svc: {"verb":"exec","name":"vm1","script":...}
    opt another command is running on vm1
        Svc-->>CLI: progress: "vm1 is busy, waiting"
    end
    Svc->>Core: run exec as you (script saved to a staging folder)
    Core->>Core: is vm1 yours? (else: "no VM named vm1")
    Core->>Helper: connect to \\.\pipe\vmlab-desktop + verify helper PID (restart via logon task if dead, else fail fast)
    Helper->>Helper: run script in a pre-spawned warm spare (job-worker.ps1)
    Helper-->>Core: JSON response (exit code, stdout, stderr)
    Core-->>Svc: result JSON
    Svc-->>CLI: stdout, stderr, exit code
    Note over CLI,Svc: Ctrl+C closes the pipe: the service stops Core and writes a per-job cancel flag in C:\vmlab\cancel
```

The CLI sends the request and waits. If another command is already running on that VM, the service says so and
queues this one. vmlab-core verifies ownership and connects over PowerShell Direct to the guest helper's hardened
local named pipe (`\\.\pipe\vmlab-desktop`), checking the pipe server's PID against admin-only
`C:\vmlab\admin\helper.pid` so a broken or squatted helper is caught immediately.

The helper dispatches the script to a pre-spawned warm spare `powershell.exe` child (`job-worker.ps1`), which refreshes
persistent Machine and User environment variables (including `Path`) from the registry, defaults redirection (`>` /
`>>` / `Out-File`) and console output to UTF-8 with full OS-process isolation, and returns its exit code
plus up to the last 256 KB of stdout and stderr over the pipe. The CLI prints them and exits with the same code, so a
failing test fails your script too. If you press Ctrl+C, the pipe closes. The service notices, stops vmlab-core, and
cancels only that job (writing a per-job flag under read-only `C:\vmlab\cancel\` for desktop jobs, or terminating the
admin PID stored under `C:\vmlab\admin\` for `--admin` jobs) so any active screen recording keeps running untouched.

`exec`, `ui` and `cp` can also return one JSON result (`--json`, and MCP's structuredContent): `outcome` says whether
the command ran (`ok`, `script_failed` with the script's own `exit`) or vmlab couldn't run it (`timeout`, `vm_error`,
`cancelled`), so a failing test and a broken VM never look the same.

## 4. Build and release

```powershell
.\build.ps1    # creates dist\vmlab-x64.msi, dist\vmlab-arm64.msi, and dist\SHA256SUMS.txt
dotnet test tests\vmlab.Tests
```

Release builds use Native AOT and WiX Toolset v5 (pinned in `.config\dotnet-tools.json` and restored automatically via
`dotnet tool restore`), so besides the .NET 10 SDK they need Visual Studio's "Desktop development with C++" with the
x64 and ARM64 build tools. `dotnet build` alone does not need them. To build a single-architecture `.msi` locally on an
x64-only dev machine, run `.\packaging\msi\Build-Msi.ps1 -X64Exe <path-to-vmlab.exe> -X64UiExe <path-to-vmlab-ui.exe>`.

To release, set the version in `src/Program.cs`, `src/vmlab.csproj`, and `ui/vmlab-ui.csproj`, optionally write release notes in
`docs/releases/<tag>.md`, and push a tag (`git tag v0.9.0; git push origin v0.9.0`; a tag with a `-`, such as
`v0.9.0-rc1`, is published as a prerelease). The [release workflow](../.github/workflows/release.yml) tests and builds
both `.msi` installers, waits for approval on the `release` environment, signs `vmlab-ui.exe` and `vmlab.exe` before
packing into the `.msi` packages, signs both `.msi` installers with Azure Artifact Signing, and publishes the release with
`SHA256SUMS.txt`.
