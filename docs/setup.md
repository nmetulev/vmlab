# Setup guide

This guide covers requirements, installing or upgrading `vmlab`, getting a Windows image, provisioning base images, multi-user access, and uninstalling.

## Requirements

- **OS:** Windows 10 or 11 Pro, Enterprise, or Education (x64 or Arm64) with Hyper-V.
  - Windows Home does not include Hyper-V.
  - Windows Server lacks the Hyper-V Default Switch that `vmlab` uses.
  - If Hyper-V is off, setup turns it on and exits with code `3010` (restart required). Restart your PC and run setup again.
- **Windows image:** A Windows `.iso` or sysprepped `.vhdx` matching your PC's CPU architecture (`x64` or `Arm64`), in any language. On x64 PCs, `vmlab image add --eval` downloads Microsoft's free 90-day Windows 11 Enterprise evaluation ISO automatically.

Only `vmlab setup`, `vmlab uninstall`, and building from a local `--source` ISO/VHDX require administrator rights. Creating a base image with `vmlab image add --eval` (x64, single-user PC) and all day-to-day VM commands run **without admin** through the `vmlab` service.

## Install with MSIX (instant `PATH`)

1. Download [vmlab-x64.msix](https://github.com/nmetulev/vmlab/releases/latest/download/vmlab-x64.msix) (most PCs) or [vmlab-arm64.msix](https://github.com/nmetulev/vmlab/releases/latest/download/vmlab-arm64.msix) (Arm PCs), or browse [Releases](https://github.com/nmetulev/vmlab/releases).
2. Double-click the downloaded `.msix` file and click **Install** in Windows App Installer.
   - `vmlab` appears in Windows **Installed Apps** and registers a `WindowsApps` execution alias, so `vmlab` works immediately in **already-open terminals** without restarting them.
3. Run `vmlab setup` in any terminal (or open **vmlab** from the Start Menu and press Enter) and approve the admin prompt.
   - Setup installs and starts the `vmlab` background service at `C:\Program Files\vmlab\vmlab.exe` (~3 seconds) without adding a duplicate entry to Machine `PATH`.
   - Opening **vmlab** from the Start Menu sets up or updates the background service when needed, then keeps the terminal open in an interactive PowerShell session with helpful commands.
   - **Migrating from standalone `.exe` or `install.ps1`:** On single-user PCs, packaged `vmlab setup` automatically removes the old `C:\Program Files\vmlab` entry from Machine `PATH` so the `WindowsApps` alias takes precedence; open a new terminal after setup finishes so the updated `PATH` takes effect. (If `vmlab` in your current terminal still points to the old binary, open **vmlab** from the Start Menu or run `& "$env:LOCALAPPDATA\Microsoft\WindowsApps\vmlab.exe" setup`.)
4. Create your first base image (5–15 min):
   ```powershell
   vmlab image add --eval                           # x64: Microsoft's free 90-day Windows 11 Enterprise eval (no admin)
   vmlab image add --source C:\path\to\windows.iso  # x64 or Arm64: your own Windows ISO or sysprepped VHDX (admin terminal)
   ```

## Install with `install.ps1`

Run `install.ps1` from any PowerShell terminal to install or upgrade `vmlab`. If you are not already elevated, it validates your flags first, prompts once via UAC (never staging downloads in user-writable `%TEMP%`), streams progress into your terminal, and refreshes `PATH` in your current PowerShell session:
```powershell
irm https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1 | iex
```

Then create your first base image right from the same terminal:
```powershell
vmlab image add --eval                           # x64: Microsoft's free 90-day Windows 11 Enterprise eval (no admin)
vmlab image add --source C:\path\to\windows.iso  # x64 or Arm64: your own Windows ISO or sysprepped VHDX (admin terminal)
```

> **Note:** Piping to `iex` runs the script's `param` block in your shell scope. Use `& ([scriptblock]::Create((irm ...)))` when passing flags (such as `-Version v0.6.0` or `-Standby off`) to avoid setting parameter variables in your current shell. To run a pinned release tag, commit, or locally reviewed copy of `install.ps1`, open an Administrator PowerShell terminal and run it directly. When targeting `v0.6.0` or earlier (`-Version v0.6.0`), `-Eval` and `-Image <path>` (local drive without symlink or junction segments) remain supported.

## Manual download and verification

1. Download `vmlab-x64.msix` or `vmlab-arm64.msix` (or the standalone `vmlab-x64.exe` / `vmlab-arm64.exe`) and `SHA256SUMS.txt` from [Releases](https://github.com/nmetulev/vmlab/releases).
2. Verify the SHA-256 hash before running setup:
   ```powershell
   Get-FileHash .\vmlab-x64.msix   # or .\vmlab-arm64.msix / .\vmlab-x64.exe (hash must match SHA256SUMS.txt)
   ```
   Releases are built and published by [GitHub Actions](../.github/workflows/release.yml) from the tagged source, not on anyone's PC. Each release links to the workflow run that built it.
3. For signed releases, verify the Authenticode signature, publisher, and trusted timestamp:
   ```powershell
   Get-AuthenticodeSignature .\vmlab-x64.msix | Format-List Status, SignerCertificate, TimeStamperCertificate
   Get-AuthenticodeSignature .\vmlab-x64.exe | Format-List Status, SignerCertificate, TimeStamperCertificate
   ```
   Confirm `Status` is `Valid`, `TimeStamperCertificate` is present, and `SignerCertificate.Subject` matches the publisher listed in the release notes.
   Older unsigned releases may trigger Windows SmartScreen ("Windows protected your PC"). If the SHA-256 hash matches `SHA256SUMS.txt`, choose **More info → Run anyway**.
4. **Install `vmlab`:**
   - For `.msix` (`vmlab-x64.msix` or `vmlab-arm64.msix`): double-click it to install with App Installer, then run `vmlab setup` (or open **vmlab** from the Start Menu to set up the service and open a ready terminal).
   - For standalone `.exe`: double-click `vmlab-x64.exe` (or `vmlab-arm64.exe`) and press Enter at the prompt, or run `.\vmlab-x64.exe setup`.
   Approve the admin prompt. Setup enables Hyper-V if needed (asking you to restart if it just turned Hyper-V on), installs the service at `C:\Program Files\vmlab\vmlab.exe` (and adds `C:\Program Files\vmlab` to Machine `PATH` for standalone `.exe` installs), and starts the `vmlab` service (~3 seconds). You can delete the downloaded file afterwards.
5. Create your first base image (5-15 min; if you ran standalone setup from an already-open terminal, open a new terminal first so the updated `PATH` takes effect):
   ```powershell
   vmlab image add --eval                           # x64: free 90-day Windows 11 Enterprise eval (no admin)
   vmlab image add --source C:\path\to\windows.iso  # x64 or Arm64: local Windows 10/11 ISO or VHDX (admin terminal)
   ```
6. Run `vmlab new`.

During `vmlab image add`, the terminal shows elapsed time and the current build step. For `--eval`, the ISO download reports MiB transferred and average speed, plus a percentage and estimated time remaining when the server supplies the file size. The estimate covers the download only. Progress goes to stderr, with periodic updates when redirected. The final result goes to stdout.

## Where to get a Windows image

`vmlab` does not include Windows and never downloads it from anywhere except Microsoft. Choose the source that matches your license:

| Source | Good for | How |
|---|---|---|
| **Windows 11 Enterprise evaluation** | Trying `vmlab` and short tests. Free, expires after 90 days, for evaluation only. x64 only. | `vmlab image add --eval` downloads the en-US ISO from Microsoft's [Evaluation Center](https://www.microsoft.com/evalcenter/evaluate-windows-11-enterprise) and verifies Microsoft's published SHA-256 hash. `vmlab status` shows days left. After expiry, Windows shuts down every hour. To start a new 90-day period, build a new `--eval` image under another name and reapply any customizations (replacing an image with `--force` deletes its VMs). |
| **Visual Studio subscription** | Development and testing, if you have a subscription. | Download a Windows 11 ISO (x64 or Arm64) from [my.visualstudio.com](https://my.visualstudio.com/Downloads), then run `vmlab image add --source <iso>`. |
| **Organization volume license** | Work use covered by your company's agreement. | Request Windows 11 Enterprise media from your IT team, usually via the [Microsoft 365 admin center](https://admin.microsoft.com). |
| **Retail Windows 11** | Personal use. Each VM is a separate Windows installation and needs its own license. | Download the [Windows 11 ISO](https://www.microsoft.com/software-download/windows11) or [Arm64 ISO](https://www.microsoft.com/software-download/windows11arm64). |

Microsoft's ready-made "Windows 11 development environment" VMs are no longer available (discontinued in October 2024). This table is a practical guide, not legal advice; your license terms govern what you may run.

## Arm64 notes

- Use `vmlab-arm64.msix`, `install.ps1`, or `vmlab-arm64.exe`.
- `--eval` is **x64 only** because Microsoft's Evaluation Center only publishes x64 Windows 11 Enterprise evaluation ISOs.
- Pass a Windows Arm64 `.iso` or sysprepped Arm64 `.vhdx` via `vmlab image add --source <arm64.iso>`. x64 Windows images cannot boot on Arm64 Hyper-V hosts.

## Provisioning base images

To automate repeatable base-image builds from an ISO, VHDX, or `--eval`, pass `--provision <file>` to `vmlab image add`:

```powershell
# PowerShell provisioning script (for example, turning Developer Mode off or applying custom Windows settings)
vmlab image add --eval --name clean-retail --provision .\clean-retail.ps1

# WinGet Configuration file (runs winget configure -f <file> --accept-configuration-agreements --disable-interactivity)
vmlab image add --eval --name dev-box --provision .\dev-box.dsc.yaml
```

Supported file extensions: `.ps1`, `.dsc.yaml`, `.winget`, and `.yaml` (must be a local file up to 1 MB, not a UNC path, directory, or symlink/junction). The CLI reads the file under your user account and sends its validated content to the service so the service never opens an arbitrary host path as `SYSTEM`.

- The build runs the provisioning file elevated as `vmlab-admin` during first boot, right before sealing the image, and deletes the staged file before sealing.
- Because `vmlab-admin` has a separate user profile from the interactive Standard User `vmlab`, use `--provision` for machine-wide changes (`HKLM`, machine-scope installs). For per-user `vmlab` desktop settings or per-user MSIX apps, customize a VM with `vmlab exec` and save it with `vmlab image save` (see [Images & VM lifecycle](images.md#save-a-prepared-vm-as-an-image)).
- If the script or `winget configure` exits non-zero — or if `winget.exe` is not installed on that Windows image (such as Windows LTSC) — the build aborts, deletes the build VM and temporary disk, and leaves existing images untouched.
- To apply a `.dsc.yaml`, `.winget`, `.yaml`, or `.ps1` file to an individual VM without rebuilding a base image, pass `--provision <file>` to `vmlab new` (see [Provision a new VM](images.md#provision-a-new-vm---provision)). Because `vmlab new --provision` modifies only your own throwaway VM, it requires no host administrator rights.

## Multi-user PCs (`--user`)

To allow another local or domain user on this PC to use `vmlab`, run as admin:
```powershell
vmlab setup --user <DOMAIN\name>
```
Each user sees and controls only their own VMs. Elevated administrators can manage any VM.
On shared multi-user PCs:
- Creating or replacing the machine-wide default image, changing the default (`vmlab image default`), and using `--provision` or `--source` require an elevated administrator terminal.
- Non-admin users can still build their own named `--eval` images, and cannot overwrite another user's base image or use `--force` to delete another user's VMs.
- All allowed users on a shared PC have read access to `C:\ProgramData\vmlab\logs\service.log` (which records service requests and outcomes, without VM output or secrets), and `vmlab doctor` prints its recent entries.
- The MSIX package installs **per user** when installed via App Installer. On a shared PC, each added user should install `vmlab-x64.msix` (or `vmlab-arm64.msix`), run `C:\Program Files\vmlab\vmlab.exe`, or have an administrator provision the package machine-wide with `Add-AppxProvisionedPackage`.

## Standby pool (`--standby`)

`vmlab` can keep one saved-state standby VM (0 GB idle RAM) for the default image so `vmlab new` returns in seconds:
```powershell
vmlab setup --standby on
vmlab setup --standby off
```
Standby defaults to **on** on single-user PCs and **off** on multi-user/shared hosts. Run `vmlab status` to inspect standby state, and see [Images & VM lifecycle](images.md#standby-pool) for full behavior and low-RAM safeguards.

## Updating vmlab and rebuilding images

- **Update `vmlab` without touching images:**
  - If installed via MSIX: install the new `vmlab-x64.msix` (or `vmlab-arm64.msix`), then run `vmlab setup` to update the background service. Until the service matches the new CLI version, `vmlab` commands stop and prompt you to run `vmlab setup` (`vmlab status` still runs and reports both versions; see [issue #74](https://github.com/nmetulev/vmlab/issues/74)). On a shared PC where `C:\Program Files\vmlab` is still in Machine `PATH`, open **vmlab** from the Start Menu or run `& "$env:LOCALAPPDATA\Microsoft\WindowsApps\vmlab.exe" setup` so the new MSIX binary runs instead of the old one.
    - **Upgrading from `v0.7.0-rc1` or `v0.7.0-rc2` (`vmlab.msixbundle`):** Windows does not allow an in-place upgrade from a `.msixbundle` to a standalone `.msix` package. First remove **vmlab** in Windows **Settings → Apps → Installed apps** (or run `Get-AppxPackage nmetulev.vmlab | Remove-AppxPackage`), then install `vmlab-x64.msix` or `vmlab-arm64.msix` and run `vmlab setup`. Removing the MSIX app keeps your `vmlab` service, base images, and VMs intact (do not run `vmlab uninstall`).
  - Otherwise: run `irm https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1 | iex`, or download the new `.exe` and run `.\vmlab-x64.exe setup`.
- **Rebuild an image:** Run `vmlab image add --source <file> --force` (or `--eval --force`) with `--name <name>` for any image other than `default`. Rebuilding replaces the image and deletes only the VMs made from it. To keep a customized or saved image and its VMs, build a new image under another name and reapply your customizations.
- **Check evaluation expiry:** Run `vmlab status` to see days remaining on an evaluation image.

## Security and isolation boundaries

- **Internet only by default:** VMs reach the internet through Hyper-V's Default Switch, but Hyper-V ACLs block private IPv4 ranges (`10.x`, `172.16-31.x`, `192.168.x`, link-local), your PC, other VMs, multicast, and all IPv6 in both directions. Code inside the VM cannot undo these rules. **Limit:** company servers on **public** IP addresses reached over a host VPN look like normal internet addresses and are not blocked. Use `vmlab new --offline` for VMs with no network adapter at all (they cannot be connected later). On standard VMs, run `vmlab net <vm> off`, `vmlab net <vm> on`, or `vmlab net <vm>` to disconnect, reconnect internet-only access, or check the current state. `vmlab reset` keeps the VM's current network state.
- **Your files stay yours:** `cp` and `screenshot` run impersonated as your Windows account, so `vmlab` only reads or writes files you could open yourself. File paths sent by a VM cannot escape the destination folder.
- **Sanitized terminal output:** Interactive CLI and plain-text MCP output strip terminal escape sequences, unsafe control characters, and Unicode BiDi overrides from VM output. Pass `--json` (or read MCP `structuredContent`) when you need raw, unmodified text.
- **Your VMs are yours:** Other standard users on this PC cannot see or use your VMs (elevated administrators can).
- **Resource protection:** VMs default to 4 cores and 4 GB max Dynamic Memory (1 GB min, 2 GB startup, 20% buffer). `vmlab new` refuses to create a VM when host memory or disk space runs low.

For architectural details, see [docs/architecture.md](architecture.md).

## Troubleshooting (`vmlab doctor`)

Run `vmlab doctor` (or `vmlab --doctor`) to inspect your installation without administrator rights:

```powershell
vmlab doctor
```

It prints a read-only summary of the active CLI binary and `PATH` resolution, your Windows account and `Hyper-V Administrators` membership, the `vmms` and `vmlab` service states, a named-pipe `ping` check, the last 10 lines of `C:\ProgramData\vmlab\logs\service.log` (if readable), and a suggested next step when something needs attention. On shared PCs, all allowed users can read `C:\ProgramData\vmlab\logs\service.log`, so `vmlab doctor` includes those recent service log lines.

## Uninstall

```powershell
vmlab uninstall                 # removes the vmlab service and binaries, keeping base images (stops with an error if VMs exist)
vmlab uninstall --force         # also deletes all vmlab VMs on this PC
vmlab uninstall --purge         # also deletes base images and C:\ProgramData\vmlab (combine with --force if VMs exist)
```

If you installed `vmlab` from an `.msix` package, run `vmlab uninstall` manually to remove the background service, and also uninstall **vmlab** from Windows **Settings → Apps → Installed apps** to remove the MSIX package and its `WindowsApps` alias (removing the MSIX app alone does not remove the background service; see [issue #74](https://github.com/nmetulev/vmlab/issues/74)).

## Licensing

`vmlab` is licensed under the [MIT license](../LICENSE). To report a security issue, see [SECURITY.md](../SECURITY.md).

`vmlab` does not include Windows. Every VM runs a Windows installation that must be licensed appropriately — for example through your organization's volume license, a Visual Studio subscription for dev/test, or the Windows 11 Enterprise evaluation for evaluation use.
