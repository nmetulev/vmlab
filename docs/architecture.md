# How vmlab works

vmlab is one exe with three jobs: the command line (`vmlab new`, `exec`, …), the MCP server for agents (`vmlab mcp`),
and a Windows service that does the Hyper-V work. Everything that needs admin rights happens once, during setup.
After that you never need admin: the service does the privileged work, but only through a fixed set of commands.

## 1. Setup

```mermaid
flowchart TD
    A["You run<br/>vmlab-x64.exe setup --image win.iso"] --> B{"Image file<br/>exists?"}
    B -- no --> X["Error, nothing changed"]
    B -- yes --> C["One UAC prompt:<br/>setup re-runs as admin"]
    C --> D{"Hyper-V on?"}
    D -- no --> E["Turn Hyper-V on;<br/>restart and run setup again"]
    D -- yes --> F["Build the base disk<br/>from the ISO or VHDX"]
    F --> G["Add answer file:<br/>vmlab account, auto sign-in,<br/>this PC's time zone"]
    G --> H["First boot in a build VM:<br/>Windows setup + sign-in"]
    H --> I["Start the guest helper<br/>from a logon task;<br/>shut down; disk read-only"]
    I --> J["Copy itself to<br/>Program Files\vmlab\vmlab.exe"]
    J --> K["Start the 'vmlab' service;<br/>add vmlab to PATH"]
    K --> L["Open a new terminal:<br/>vmlab new"]
```

You download `vmlab-x64.exe` (or `vmlab-arm64.exe`) and run it with `setup`. It checks the image file first, then asks
for admin rights once. If Hyper-V is off, it turns it on and asks you to restart.

Then it builds the **base disk** (`C:\ProgramData\vmlab\images\master.vhdx`). An ISO's Windows image is applied to a
new virtual disk; a sysprepped VHDX is copied. Setup adds an answer file so Windows signs in automatically as a
local `vmlab` account, never locks, and uses this PC's time zone (Hyper-V gives VMs a clock in that zone). It also adds a
small **guest helper** script.

Windows then boots once in a temporary VM to finish its own setup. Setup switches the guest helper to a logon task,
shuts the VM down, and makes the disk read-only. Finally setup copies itself to `C:\Program Files\vmlab\vmlab.exe`,
saves who may use vmlab plus a random VM password in `C:\ProgramData\vmlab\config.json` (only SYSTEM and admins can
read it), starts the `vmlab` service, and adds vmlab to your PATH. Running setup again without `--image` just updates
vmlab and keeps the base disk.

## 2. The pieces at runtime

```mermaid
flowchart LR
    You["You:<br/>vmlab CLI"] --> Pipe
    Agent["AI agent:<br/>vmlab mcp"] --> Pipe
    Pipe["Named pipe \\.\pipe\vmlab<br/>(allowed users only)"] --> Svc["vmlab service<br/>(SYSTEM)"]
    Svc -- "reads/writes as you" --> Files["Your files"]
    Svc --> Core["vmlab-core.ps1<br/>(warm workers)"]
    Core --> Disk["VM disk: copy-on-write<br/>on read-only master.vhdx"]
    Core --> Net["Default Switch +<br/>internet-only rules"]
    Core -- "PowerShell Direct<br/>(no network)" --> VM
    subgraph VM["Windows VM"]
        Inbox["C:\vmlab\inbox"] --> Helper["Guest helper<br/>(signed-in desktop)"]
        Helper --> Outbox["C:\vmlab\outbox"]
        Admin["Admin jobs<br/>(elevated, no desktop)"]
    end
```

Both the CLI and the MCP server are thin clients. They send one JSON request over a **named pipe** that only
SYSTEM, admins, and the users added by setup can open. The **vmlab service** runs as SYSTEM and accepts only a fixed
list of commands. When it reads or writes files on your PC (for `cp` and `screenshot`), it does so **as you**
(impersonation), so you can never reach a file you couldn't already open.

The service hands each request to **vmlab-core.ps1**, which does the Hyper-V work. A few of these stay running as warm
workers, with the Hyper-V module loaded and a PowerShell Direct session open per VM, so most commands take well under a
second:

- A new VM gets a **copy-on-write disk** on top of the read-only base disk. It starts in seconds, uses little space,
  and deleting it throws away every change. VMs are turned off, not saved, when your PC shuts down, and don't come back.
- The VM is on Hyper-V's Default Switch with **internet-only rules** enforced by Hyper-V, so it can't reach your
  network, your PC, or other VMs. Code inside the VM can't undo them.
- vmlab-core talks to the VM over **PowerShell Direct**, which goes through Hyper-V itself rather than the network.
  Copies into the VM use Hyper-V's `Copy-VMFile`, which is also host-to-VM only, so the VM can't use it to reach your PC.

Inside the VM, the **guest helper** starts when the `vmlab` account signs in, so it runs on the real desktop where
UI apps and UI automation work. It watches `C:\vmlab\inbox` for jobs and writes their output and exit code to
`C:\vmlab\outbox`. Admin jobs (`exec --admin`) don't go through the helper: vmlab-core runs them elevated over
PowerShell Direct, without a desktop.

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
    Svc->>Core: run exec (script saved to a staging folder)
    Core->>Helper: is the helper running? (else: error right away)
    Core->>Helper: write job.script.ps1 + wrapper job.ps1 to the inbox
    Helper->>Helper: run the job (UTF-8 output, exit code, time limit)
    Helper-->>Core: job.out, job.err, job.exit in the outbox
    Core-->>Svc: result JSON
    Svc-->>CLI: stdout, stderr, exit code
    Note over CLI,Svc: Ctrl+C closes the pipe: the service stops Core and kills the job in the VM
```

The CLI sends the request and waits. If another command is already running on that VM, the service says so and
queues this one. vmlab-core checks that the guest helper is alive, so a broken VM fails at once instead of after the
time limit. It then drops two files into the VM: your script, and a small wrapper that makes output UTF-8 and the exit
code that of your script's `exit N` (or else the last program it ran).

The helper runs the job on the desktop, kills it if it runs past the time limit (default 10 minutes, `--timeout`),
and writes the output and exit code to the outbox. vmlab-core reads them back, and the CLI prints them and exits with
the same code, so a failing test fails your script too. If you press Ctrl+C, the pipe closes. The service notices,
stops vmlab-core, and kills the job inside the VM, so the next command doesn't have to wait for it.
