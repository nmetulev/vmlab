# vmlab

Throwaway Windows VMs on your own PC, created in about a minute, each starting at a signed-in desktop, and deleted in seconds.
Think of it as Windows Sandbox, but you can run several at once and script them, or hand them to an AI agent.

```powershell
vmlab new demo                                      # fresh VM, ready in ~1 min
vmlab cp .\myapp demo:C:\myapp                      # copy files in
vmlab exec demo -- C:\myapp\myapp.exe --version     # run commands on its desktop
vmlab cp demo:C:\myapp\log.txt .\log.txt            # copy files out
vmlab rm demo                                       # gone
```

## Setup

You need:
- Windows 11 Pro or Enterprise, with Hyper-V. Setup turns Hyper-V on if it's off; you then restart and run setup again.
- A Windows **.iso** or a **sysprepped .vhdx** for the same CPU type as your PC (x64 or Arm64). You bring your own Windows; see [Licensing](#licensing).

Steps:
1. Download `vmlab-x64.exe` or `vmlab-arm64.exe` from [Releases](../../releases) and rename it to `vmlab.exe`.
2. Run:
   ```powershell
   .\vmlab.exe setup --image C:\path\to\windows.iso
   ```
   Approve the admin prompt. Setup builds the base image (5–15 min), installs vmlab, and adds it to your PATH.
3. Open a new terminal and run `vmlab new`.

That's the only admin step. Day to day, vmlab runs **without admin**.

## Commands

| Command | What it does |
|---|---|
| `vmlab new [name]` | Create a fresh VM. Prints its name. |
| `vmlab exec <vm> -- <command>` | Run PowerShell on the VM's desktop. UI apps, automation and screen recording all work. |
| `vmlab exec <vm> --admin -- <command>` | Run as administrator inside the VM, with no UI (installs, certificates). |
| `vmlab exec <vm> --file script.ps1` | Run a script file. |
| `vmlab cp <src> <dst>` | Copy files or folders. Mark the VM side as `<vm>:<path>`. |
| `vmlab shot <vm> screen.png` | Take a screenshot of the VM. |
| `vmlab rm <vm>` | Delete a VM. |
| `vmlab list` | List your VMs. |
| `vmlab status` | Check that vmlab is running. |

## Use it from an AI agent

`vmlab mcp` is an MCP server. For example, in Copilot CLI's `~/.copilot/mcp-config.json`:
```json
{ "mcpServers": { "vmlab": { "type": "local", "command": "vmlab", "args": ["mcp"], "tools": ["*"] } } }
```
The agent gets `vm_new`, `vm_exec`, `vm_copy_in`, `vm_copy_out`, `vm_screenshot` and `vm_rm`, so it can test untrusted code inside a VM instead of on your PC.

## Good to know

- **Internet only.** VMs can reach the internet but not your home or corporate network, your PC, or each other. Hyper-V enforces this, so code inside the VM can't undo it.
- **Your files stay yours.** `cp` and `shot` only read and write files you could open yourself.
- **VMs use your PC's resources.** Each VM takes 4 cores and 4 GB of memory.
- **New Windows image:** run `vmlab setup --image <file>` again. This deletes your existing VMs.
- **Uninstall:** `vmlab uninstall`. Add `--purge` to also delete the base image.

## Licensing

vmlab doesn't include Windows. Every VM runs a Windows installation that needs to be licensed, for example through your organization's volume license, a Visual Studio subscription for dev/test, or the Windows Enterprise evaluation for evaluation use.

## Build

```powershell
.\build.ps1    # creates dist\vmlab-x64.exe and dist\vmlab-arm64.exe (needs the .NET 10 SDK)
```
