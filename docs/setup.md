# Setup guide

This guide covers requirements, installing or upgrading `vmlab`, getting a Windows image, provisioning base images, multi-user access, and uninstalling.

## Requirements

- **OS:** Windows 10 or 11 Pro, Enterprise, or Education (x64 or Arm64) with Hyper-V.
  - Windows Home does not include Hyper-V.
  - Windows Server lacks the Hyper-V Default Switch that `vmlab` uses.
  - If Hyper-V is off, setup turns it on. Restart your PC and run setup again.
- **Windows image:** A Windows `.iso` or sysprepped `.vhdx` matching your PC's CPU architecture (`x64` or `Arm64`), in any language. On x64 PCs, `--eval` (or `-Eval`) downloads Microsoft's free 90-day Windows 11 Enterprise evaluation ISO automatically.

Only `vmlab setup` and `vmlab uninstall` require administrator rights. Day-to-day commands run **without admin**.

## Install with `install.ps1`

Run `install.ps1` in an **Administrator PowerShell** terminal. It detects your 64-bit Windows CPU architecture (`x64` or `arm64`), resolves the latest or requested GitHub Release tag, downloads `SHA256SUMS.txt` into memory and `vmlab-<arch>.exe` into an administrator-only staging folder under `%SystemRoot%\Temp` over HTTPS, holds a `FileShare.Read` lock across SHA-256 verification, Authenticode publisher/timestamp verification, and `vmlab setup`, cleans up the staging folder, and adds `C:\Program Files\vmlab` to `PATH` in your current PowerShell session.

First-time install on x64 (Administrator PowerShell) with Microsoft's free 90-day Windows 11 Enterprise evaluation (~8 GB):
```powershell
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1))) -Eval
```

First-time install on x64 or Arm64 (Administrator PowerShell) with a local Windows ISO or sysprepped VHDX:
```powershell
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1))) -Image C:\path\to\windows.iso
```

Upgrade an existing `vmlab` install (Administrator PowerShell; keeps your base images):
```powershell
irm https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1 | iex
```

> **Note:** Piping to `iex` runs the script's `param` block in your shell scope. Use `& ([scriptblock]::Create((irm ...)))` when passing flags or to avoid setting parameter variables in your current shell.

### Installer parameters

| Parameter | What it does |
|---|---|
| `-Version <tag>` | Install a specific GitHub Release tag (for example, `v0.5.0`). Defaults to the latest release. |
| `-Eval` | Forward `--eval` to `vmlab setup` (x64 only). |
| `-Image <path>` | Forward `--image <path>` to `vmlab setup` (supports `~` and relative paths). |
| `-Name <name>` | Forward `--name <name>` to `vmlab setup` (requires `-Eval` or `-Image`; 2–40 letters, digits, `.`, `_`, or `-`). |
| `-User <DOMAIN\name>` | Forward `--user <DOMAIN\name>` to `vmlab setup` when installing for another user. |
| `-Standby on\|off` | Forward `--standby` to `vmlab setup` (also accepts `true` or `false`). |
| `-Force` | Forward `--force` to `vmlab setup` when replacing an existing base image that has VMs. |
| `-AllowUnsigned` | Allow installing an older unsigned release (`NotSigned`). Tampered, untrusted, catalog-signed, or third-party signed binaries are still rejected. |

Example installing a specific release tag (`-Version` selects the release binary while loading `install.ps1` from `main`; to pin the installer script itself or review it before running, fetch `install.ps1` from a specific release tag or commit, or use [manual download and verification](#manual-download-and-verification)):
```powershell
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1))) -Version v0.5.0 -Eval
```

## Manual download and verification

1. Download `vmlab-x64.exe` (most PCs) or `vmlab-arm64.exe` (Arm64 PCs) and `SHA256SUMS.txt` from [Releases](https://github.com/nmetulev/vmlab/releases).
2. Verify the SHA-256 hash before running setup:
   ```powershell
   Get-FileHash .\vmlab-x64.exe   # Hash must match vmlab-x64.exe in SHA256SUMS.txt
   ```
   Releases are built and published by [GitHub Actions](../.github/workflows/release.yml) from the tagged source, not on anyone's PC. Each release links to the workflow run that built it.
3. For signed releases, verify the Authenticode signature, publisher, and trusted timestamp:
   ```powershell
   Get-AuthenticodeSignature .\vmlab-x64.exe | Format-List Status, SignerCertificate, TimeStamperCertificate
   ```
   Confirm `Status` is `Valid`, `TimeStamperCertificate` is present, and `SignerCertificate.Subject` matches the publisher listed in the release notes.
   Older unsigned releases may trigger Windows SmartScreen ("Windows protected your PC"). If the SHA-256 hash matches `SHA256SUMS.txt`, choose **More info → Run anyway**.
4. Run setup from the download folder:
   ```powershell
   .\vmlab-x64.exe setup --image C:\path\to\windows.iso
   ```
   Or on x64 with Microsoft's free 90-day evaluation:
   ```powershell
   .\vmlab-x64.exe setup --eval
   ```
   Approve the admin prompt. Setup builds the base image (5–15 min), installs `C:\Program Files\vmlab\vmlab.exe`, starts the `vmlab` service, and adds `vmlab` to Machine `PATH`. You can delete the downloaded file afterwards.
5. Open a new terminal and run `vmlab new`.

## Where to get a Windows image

`vmlab` does not include Windows and never downloads it from anywhere except Microsoft. Choose the source that matches your license:

| Source | Good for | How |
|---|---|---|
| **Windows 11 Enterprise evaluation** | Trying `vmlab` and short tests. Free, expires after 90 days, for evaluation only. x64 only. | `vmlab setup --eval` downloads the en-US ISO from Microsoft's [Evaluation Center](https://www.microsoft.com/evalcenter/evaluate-windows-11-enterprise) and verifies Microsoft's published SHA-256 hash. `vmlab status` shows days left. `vmlab setup --eval --force` starts a new 90-day period (deletes VMs using that image). After expiry, Windows shuts down every hour. |
| **Visual Studio subscription** | Development and testing, if you have a subscription. | Download a Windows 11 ISO (x64 or Arm64) from [my.visualstudio.com](https://my.visualstudio.com/Downloads), then run `vmlab setup --image <iso>`. |
| **Organization volume license** | Work use covered by your company's agreement. | Request Windows 11 Enterprise media from your IT team, usually via the [Microsoft 365 admin center](https://admin.microsoft.com). |
| **Retail Windows 11** | Personal use. Each VM is a separate Windows installation and needs its own license. | Download the [Windows 11 ISO](https://www.microsoft.com/software-download/windows11) or [Arm64 ISO](https://www.microsoft.com/software-download/windows11arm64). |

Microsoft's ready-made "Windows 11 development environment" VMs are no longer available (discontinued in October 2024). This table is a practical guide, not legal advice; your license terms govern what you may run.

## Arm64 notes

- Use `vmlab-arm64.exe` (or `install.ps1 -Image <arm64.iso>`).
- `--eval` is **x64 only** because Microsoft's Evaluation Center only publishes x64 Windows 11 Enterprise evaluation ISOs.
- Pass a Windows Arm64 `.iso` or sysprepped Arm64 `.vhdx` via `--image` (or `-Image`). x64 Windows images cannot boot on Arm64 Hyper-V hosts.

## Provisioning base images

To automate repeatable base-image builds from an ISO, VHDX, or `--eval`, pass `--provision <file>` to `vmlab setup` (run `vmlab setup` directly; `install.ps1` does not forward `--provision`):

```powershell
# PowerShell provisioning script (for example, turning Developer Mode off or applying custom Windows settings)
vmlab setup --eval --name clean-retail --provision .\clean-retail.ps1

# WinGet Configuration file (runs winget configure -f <file> --accept-configuration-agreements --disable-interactivity)
vmlab setup --eval --name dev-box --provision .\dev-box.dsc.yaml
```

Supported file extensions: `.ps1`, `.dsc.yaml`, `.winget`, and `.yaml` (must be a local file, not a UNC path, directory, or symlink/junction).

- Setup runs the provisioning file elevated as `vmlab-admin` during first boot, right before sealing the image, and deletes the staged file before sealing.
- Because `vmlab-admin` has a separate user profile from the interactive Standard User `vmlab`, use `--provision` for machine-wide changes (`HKLM`, machine-scope installs). For per-user `vmlab` desktop settings or per-user MSIX apps, customize a VM with `vmlab exec` and save it with `vmlab image save` (see [Images & VM lifecycle](images.md#save-a-prepared-vm-as-an-image)).
- If the script or `winget configure` exits non-zero — or if `winget.exe` is not installed on that Windows image (such as Windows LTSC) — setup aborts, deletes the build VM and temporary disk, and leaves existing images untouched.

## Multi-user PCs (`--user`)

To allow another local or domain user on this PC to use `vmlab`, run as admin:
```powershell
vmlab setup --user <DOMAIN\name>
```
Each user sees and controls only their own VMs. Elevated administrators can manage any VM.

## Standby pool (`--standby`)

`vmlab` can keep one saved-state standby VM (0 GB idle RAM) for the default image so `vmlab new` returns in seconds:
```powershell
vmlab setup --standby on
vmlab setup --standby off
```
Standby defaults to **on** on single-user PCs and **off** on multi-user/shared hosts. Run `vmlab status` to inspect standby state, and see [Images & VM lifecycle](images.md#standby-pool) for full behavior and low-RAM safeguards.

## Updating vmlab and rebuilding images

- **Update `vmlab` without touching images:** Run `irm https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1 | iex` in an Administrator PowerShell terminal, or run `.\vmlab-x64.exe setup` with no `--image` or `--eval`.
- **Rebuild an image:** Run `vmlab setup --image <file>` (or `--eval`) with `--name <name>` for any image other than `default`. Rebuilding deletes only the VMs made from that image, and requires `--force` if any exist.
- **Check evaluation expiry:** Run `vmlab status` to see days remaining on an evaluation image.

## Security and isolation boundaries

- **Internet only by default:** VMs reach the internet through Hyper-V's Default Switch, but Hyper-V ACLs block private IPv4 ranges (`10.x`, `172.16-31.x`, `192.168.x`, link-local), your PC, other VMs, multicast, and all IPv6 in both directions. Code inside the VM cannot undo these rules. **Limit:** company servers on **public** IP addresses reached over a host VPN look like normal internet addresses and are not blocked. Use `vmlab new --offline` for VMs with no network adapter at all.
- **Your files stay yours:** `cp` and `screenshot` run impersonated as your Windows account, so `vmlab` only reads or writes files you could open yourself. File paths sent by a VM cannot escape the destination folder.
- **Your VMs are yours:** Other standard users on this PC cannot see or use your VMs (elevated administrators can).
- **Resource protection:** VMs default to 4 cores and 4 GB max Dynamic Memory (1 GB min, 2 GB startup, 20% buffer). `vmlab new` refuses to create a VM when host memory or disk space runs low.

For architectural details, see [docs/architecture.md](architecture.md).

## Uninstall

```powershell
vmlab uninstall                 # removes the vmlab service and binaries, keeping base images (stops with an error if VMs exist)
vmlab uninstall --force         # also deletes all vmlab VMs on this PC
vmlab uninstall --purge         # also deletes base images and C:\ProgramData\vmlab (combine with --force if VMs exist)
```

## Licensing

`vmlab` is licensed under the [MIT license](../LICENSE). To report a security issue, see [SECURITY.md](../SECURITY.md).

`vmlab` does not include Windows. Every VM runs a Windows installation that must be licensed appropriately — for example through your organization's volume license, a Visual Studio subscription for dev/test, or the Windows 11 Enterprise evaluation for evaluation use.
