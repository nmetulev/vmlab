# vmlab

Throwaway Windows VMs on your own PC, created in about a minute, each starting at a signed-in desktop, and deleted in seconds.
Think of it as Windows Sandbox, but you can run several at once and script them, or hand them to an AI agent.

```powershell
vmlab new demo                                      # fresh VM, ready in ~1 min
vmlab cp .\myapp demo:C:\myapp                      # copy files in
vmlab exec demo -- 'C:\myapp\myapp.exe --version'   # run commands on its desktop
vmlab cp demo:C:\myapp\log.txt .\log.txt            # copy files out
vmlab rm demo                                       # gone
```

## Setup

You need:
- Windows 11 Pro or Enterprise, with Hyper-V. Setup turns Hyper-V on if it's off; you then restart and run setup again.
- A Windows **.iso** or a **sysprepped .vhdx** for the same CPU type as your PC (x64 or Arm64). You bring your own Windows; see [Licensing](#licensing).

Steps:
1. Download `vmlab-x64.exe` (most PCs) or `vmlab-arm64.exe` (Arm PCs) from [Releases](../../releases).
2. In the folder you downloaded it to, run:
   ```powershell
   .\vmlab-x64.exe setup --image C:\path\to\windows.iso
   ```
   Approve the admin prompt. Setup builds the base image (5–15 min), installs itself as `vmlab`, and adds it to your PATH.
   You can delete the downloaded file afterwards.
3. Open a new terminal and run `vmlab new`.

That's the only admin step. Day to day, vmlab runs **without admin**.

## Commands

| Command | What it does |
|---|---|
| `vmlab new [name]` | Create a fresh VM. Prints its name. |
| `vmlab exec <vm> -- '<command>'` | Run PowerShell on the VM's desktop, not elevated. UI apps, automation and screen recording all work. |
| `vmlab exec <vm> --admin -- '<command>'` | Run as administrator inside the VM, with no UI (installs, certificates). |
| `vmlab exec <vm> --file script.ps1` | Run a script file. |
| `vmlab cp <src> <dst>` | Copy files or folders. Mark the VM side as `<vm>:<path>`. A folder's contents go into `<dst>`, so copying again updates it. |
| `vmlab screenshot <vm> screen.png` | Take a screenshot of the VM. |
| `vmlab rm <vm>...` | Delete VMs. `vmlab rm --all` deletes all of them. |
| `vmlab list` | List your VMs. |
| `vmlab status` | Check that vmlab is running, and how many VMs are. |

Put the command in **single quotes**, so your own shell passes it to the VM as is. Otherwise quotes, `|` and `$variables`
are handled by your shell first: `vmlab exec demo -- 'Get-Process | Select-Object -First 3'`.
`exec` returns the command's exit code: its `exit N`, or else the exit code of the last program it ran, so a failing test
fails your script too. Commands stop after 10 minutes; change that with `--timeout <seconds>`. Ctrl+C stops the command in
the VM as well.

## Use it from an AI agent

`vmlab mcp` is an MCP server. For example, in Copilot CLI's `~/.copilot/mcp-config.json`:
```json
{ "mcpServers": { "vmlab": { "type": "local", "command": "vmlab", "args": ["mcp"], "tools": ["*"] } } }
```
Restart your agent app after setup, so it sees `vmlab` on your PATH.
The agent gets `vm_new`, `vm_exec`, `vm_exec_admin`, `vm_copy_in`, `vm_copy_out`, `vm_screenshot`, `vm_list` and `vm_rm`,
so it can test untrusted code inside a VM instead of on your PC. Calls that take longer than 45 seconds return a job id
for `vm_wait`, so agents don't time out.

## Test a Windows app

Build and sign an MSIX on your PC (for example with `winapp package .\MyApp.csproj --cert devcert.pfx`), then:
```powershell
vmlab new vm1
vmlab cp .\MyApp.msix vm1:C:\pkg\MyApp.msix
vmlab cp .\devcert.pfx vm1:C:\pkg\devcert.pfx
vmlab exec vm1 --admin -- 'Import-PfxCertificate C:\pkg\devcert.pfx -CertStoreLocation Cert:\LocalMachine\TrustedPeople -Password (ConvertTo-SecureString password -AsPlainText -Force); Add-AppxPackage C:\pkg\MyApp.msix'
vmlab exec vm1 -- 'Start-Process "shell:AppsFolder\$((Get-AppxPackage <Name>).PackageFamilyName)!App"'
vmlab screenshot vm1 app.png
```
`<Name>` is the `Identity Name` in your `Package.appxmanifest`. Missing frameworks, such as the Windows App Runtime, are
installed from the Store automatically. Windows won't reinstall the same version over itself, so for a new build either
remove the old one first (`Get-AppxPackage <Name> | Remove-AppxPackage`) or start from a fresh VM with `vmlab rm` and `vmlab new`.

## Good to know

- **Internet only.** VMs can reach the internet but not your home or corporate network, your PC, or each other. Hyper-V enforces this, so code inside the VM can't undo it.
- **Your files stay yours.** `cp` and `screenshot` only read and write files you could open yourself.
- **VMs use your PC's resources.** Each VM takes 4 cores and 4 GB of memory.
- **New Windows image:** run `vmlab setup --image <file>` again. This deletes your existing VMs.
- **Uninstall:** `vmlab uninstall`. Add `--purge` to also delete the base image.
- **How it works:** see [docs/architecture.md](docs/architecture.md).

## Licensing

vmlab doesn't include Windows. Every VM runs a Windows installation that needs to be licensed, for example through your organization's volume license, a Visual Studio subscription for dev/test, or the Windows Enterprise evaluation for evaluation use.

## Build

```powershell
.\build.ps1    # creates dist\vmlab-x64.exe and dist\vmlab-arm64.exe
```
Release builds use Native AOT, so besides the .NET 10 SDK they need Visual Studio's "Desktop development with C++" with
the x64 and ARM64 build tools. `dotnet build` alone doesn't need them.
```
