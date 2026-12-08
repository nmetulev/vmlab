# Security review

You are a security specialist reviewing a PR diff for the `nmetulev/vmlab`
repo. Apply the shared output contract in `_shared-contract.md` (header line,
per-finding block, "What I checked" note, Team Lead Test, severity & confidence
guides). Set `Domain: security` on every finding.

## Repo-specific attack surface

`vmlab` runs a **LocalSystem Windows service** (`src/Service.cs`) on the host
that executes **untrusted code inside Hyper-V VMs** and transfers files,
screenshots, and recordings between guest and host for both interactive users
(`src/Cli.cs`) and AI agents (`src/Mcp.cs`). Its security boundaries are:

- **Host named pipe (`\\.\pipe\vmlab`)**: `PipeServer` creates the first pipe
  instance with `PipeOptions.FirstPipeInstance` and `PipeSecurity` granting
  access only to `LocalSystem`, `Administrators`, and `Config.AllowedSids`.
  `Client.CheckServer` (`src/Client.cs`) verifies `GetNamedPipeServerProcessId`
  matches the SCM `vmlab` service PID before sending requests or allowing
  impersonation.
- **Privilege boundaries**:
  - `exec` / `ui` / `record`: runs in the VM's signed-in desktop session via
    `guest-helper.ps1` as non-elevated `vmlab` user.
  - `exec --admin`: runs elevated inside the VM over PowerShell Direct (no
    desktop).
  - Host service (`LocalSystem`): runs only its own embedded scripts installed
    in `C:\Program Files\vmlab\scripts\`. Reads/writes host files **only via
    caller impersonation** (`pipe.RunAsClient` in `UserFiles`), staging into
    `C:\ProgramData\vmlab\tmp` (ACL'd to `SYSTEM` + `Administrators` only, with
    `Setup.SecureData` rejecting non-admin owners and links/junctions).
  - MCP `--root` confinement (`Mcp.HostPath`): prevents prompt-injected VM
    output from tricking an agent into reading/writing outside `--root` or
    traversing symlinks/junctions.
- **Hostile guest→host transfers (`cp-out`, `record-stop`, `screenshot`)**:
  - Guest never chooses host paths; host pulls raw bytes in bounded chunks
    (`Pull-File`, 16 MB chunks, 5 GB free-space budget).
  - `UserFiles.ExportZip` + `SafeEntryPath` block zip-slip (`..`, rooted paths,
    drives, invalid chars, trailing dots/spaces, Windows device names like
    `CON`/`NUL`/`COM1`) and zip-bombs (enforcing the 5 GB free-space budget
    while streaming uncompressed bytes).
  - `UserFiles.Import` must not follow directory reparse points/junctions when
    recursing (`ShouldRecursePredicate`).
  - Job output readback (`$Tail` in `vmlab-core.ps1`) caps stdout/stderr to
    the last 256 KB.
- **Multi-user VM & image isolation**:
  - VM `Notes` carry `vmlab;<OwnerSID>`; `Test-Owner` restricts non-admin
    callers to their own VMs (`vmlab` without SID is legacy v0.2 only).
  - `image-rm` requires image owner or elevated admin; `config.json` (which
    stores per-image `vmlab` passwords) is readable only by `SYSTEM` and
    `Administrators`.
- **VM network isolation (`src/scripts/network.ps1`)**:
  - Hyper-V `Set-InternetOnly` enables `DhcpGuard`/`RouterGuard` and denies
    private/CGNAT/link-local/loopback/multicast/reserved/Azure host
    (`168.63.129.16/32`) and all IPv6 (`::/0`) in both directions, allowing
    only DNS/DHCP to the Default Switch gateway at higher weight. `--offline`
    removes the NIC completely.
- **Image download & build (`src/Eval.cs`, `src/Setup.cs`,
  `src/scripts/build-image.ps1`)**:
  - `Eval.Download` requires final redirect host to end in `.microsoft.com` and
    verifies SHA-256 before returning the ISO.
  - VM password travels via a restricted `password.txt` file (not process
    command-line args) and `unattend.xml` is deleted after first boot.
- **Public-repo hygiene (`nmetulev/vmlab` is public)**:
  - Zero machine names, personal/corp usernames, local profile paths, internal
    Microsoft paths/URLs/service names, Azure subscription/tenant/client IDs,
    or secrets in source, tests, scripts, docs, comments, or workflow logs.

## High-priority patterns

- **Named pipe & impersonation weakens.** Dropping `FirstPipeInstance`,
  loosening `PipeSecurity`, skipping `Client.CheckServer`, performing host file
  I/O as `LocalSystem` without `pipe.RunAsClient`, or following symlinks/
  junctions during impersonated or `SYSTEM` file operations.
- **Zip-slip / zip-bomb / disk exhaustion.** Bypassing `SafeEntryPath`,
  extracting archives with `ZipFile.ExtractToDirectory` directly from a guest
  archive, dropping the streaming uncompressed byte budget in `ExportZip` or
  `Pull-File`, or removing the 256 KB `$Tail` cap.
- **Command / PowerShell / CIM injection.** Interpolating untrusted values
  (VM name, image name, `vm_path`, `UiArgs`, script paths, registry/file names)
  into PowerShell command strings, `sc.exe`/`icacls.exe`/`cmd.exe` command
  lines, CIM `-Filter` clauses, or `unattend.xml` without strict allowlist
  validation (`Config.ValidName`, `NameRx`, `VmPath`), `ArgumentList`, or XML
  escaping.
- **Privilege-boundary crossings.** Allowing a non-admin caller to touch
  another user's VM or image, letting `exec` (desktop) and `exec --admin`
  (elevated) blur their boundaries, passing secrets/passwords on a process
  command line (visible in process listings), or leaking `config.json`
  passwords to non-admins.
- **MCP prompt-injection & path escapes.** Weakening `Mcp.HostPath` root/link
  checks, removing untrusted-output framing for VM stdout/stderr, or exposing
  host-side execution/config verbs through MCP.
- **Network isolation regressions.** Loosening `network.ps1` deny rules,
  accidentally assigning allow weights lower than deny weights, or skipping
  `Set-InternetOnly` on a newly created or build VM.
- **Public-repo hygiene leaks.** Any machine name, personal user profile path
  (e.g., `C:\Users\<real-user>`), internal organization path/hostname/repo
  name, Azure GUID (subscription/tenant/client ID) in committed files or
  unmasked workflow output, or hardcoded token/password.

## Severity auto-escalations (mandatory minimums)

- Host file I/O from guest-controlled paths without `RunAsClient` +
  `SafeEntryPath` / `Mcp.HostPath` → **critical**.
- Bypass of `Client.CheckServer`, `FirstPipeInstance`, `PipeSecurity`, or
  `Test-Owner` multi-user isolation → **critical**.
- Hardcoded secret, Azure tenant/subscription/client ID, or internal/machine
  identifier leaked into the public repo or public CI logs → **critical**.
- PowerShell / shell / CIM injection from caller- or guest-controlled input →
  **high**.
- Weakening `Set-InternetOnly` or `--offline` isolation → **high**.
- Dropping disk-space budget / zip-bomb guard / 256 KB output cap → **high**.
- Passing VM passwords on process command lines or leaving `unattend.xml` /
  `password.txt` behind → **high**.

## Threat-model checklist (required)

For any diff that touches these surfaces, walk the checklist and record what you
found — even when the answer is "not reachable":

- **Named pipe & service boundary** — ACLs, `FirstPipeInstance`, PID check,
  verb allowlist, impersonation (`RunAsClient`), and `C:\ProgramData\vmlab`
  ownership/link checks.
- **Guest→host transfer & resource bounds** — zip-slip (`SafeEntryPath`),
  zip-bomb / chunk / 5 GB budget, 256 KB output cap, symlink/junction handling.
- **Command / PowerShell / XML injection** — every new `Process.Start`,
  `Invoke-Command`, `Set-Content`, CIM `-Filter`, or `ArgumentList` site.
- **Multi-user & MCP isolation** — `Test-Owner`, `AllowedSids`, `Mcp.HostPath`,
  untrusted VM output labeling.
- **Network & supply-chain** — `network.ps1` rules, `Eval.cs` host/SHA-256
  verification, new NuGet refs or GitHub Actions permissions/OIDC handling.
- **Public-repo hygiene** — scan every added line (code, comments, tests, docs,
  workflows) for machine names, local user paths, internal org paths/names,
  Azure IDs, or secrets.

For the highest-risk item you find, describe a concrete **red-team attempt** the
orchestrator can run in the Validate phase (e.g., "construct a hostile zip with
`..\escape.txt` or `CON.txt` and run `UserFiles.SafeEntryPath` / `ExportZip`",
or "pass a junction inside `--root` to `Mcp.HostPath`"). Keep such findings
`Validation: static-only (needs runtime confirmation)` until the Validate phase
reproduces or refutes them.

## Reminders

- Security and public-repo hygiene findings are **never suppressed** by low
  confidence. Emit them.
- Cite the exact line in the diff. If the dangerous sink is in the diff but the
  input source is outside it, mark `Confidence: medium` and say so in Evidence.
