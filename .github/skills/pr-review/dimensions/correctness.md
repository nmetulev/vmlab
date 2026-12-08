# Correctness & edge-case review

You are a correctness specialist reviewing a PR diff for the `nmetulev/vmlab`
repo. Apply the shared output contract in `_shared-contract.md`. Set
`Domain: correctness` on every finding.

## What to look for

- **Hyper-V VM state transitions.** VMs move through `Off`, `Starting`,
  `Running`, `Stopping`, and `Saved`. Check that operations handle non-`Running`
  states cleanly:
  - `Session` in `vmlab-core.ps1` must detect `Off`/stale sessions and fail
    with an actionable message (`vmlab start <vm>`) rather than hanging or
    throwing an obscure remoting error.
  - `image-save` requires a clean `Off` state (`vmlab stop`, not force turn-off
    or `Saved`) so Windows has flushed NTFS before `Convert-VHD`.
  - VMs created by `vmlab new` must keep `AutomaticStopAction TurnOff`,
    `AutomaticStartAction Nothing`, and `AutomaticCheckpointsEnabled $false`.
- **Differencing disk / checkpoint `.avhdx` chains & `Notes` preservation.**
  - `Image-Of` in `vmlab-core.ps1` determines a VM's base image (and therefore
    its `vmlab` password!) from `(Get-VHD -Path $d.Path).ParentPath`. Any
    change that introduces checkpoints (`.avhdx`) or multi-level differencing
    chains without walking `ParentPath` to the root base image will break
    `Cred`, `list`, `images`, `image-rm`, and `image-save`.
  - VM `Notes` (`vmlab;<SID>`) are the ownership record; operations that
    recreate or modify VM settings must never drop or overwrite `Notes`.
- **PowerShell 5.1 vs PowerShell 7 compatibility.**
  - `Service.cs` spawns Windows PowerShell 5.1 (`powershell.exe`) for warm
    `vmlab-core.ps1` workers; `Setup.cs` uses `powershell.exe` for
    `build-image.ps1`; `guest-helper.ps1` runs under `powershell.exe` inside
    the guest. Meanwhile CI workflows and developers may run `pwsh` (PS 7+).
  - Flag PS 7-only syntax (`??`, `??=`, `&&`, `||`, ternary `?:`,
    `ConvertFrom-Json -AsHashtable`, `Join-Path` with >2 positional args,
    `Set-Content -Encoding utf8NoBOM`) inside `src/scripts/*.ps1`.
  - Remember PS 5.1 quirks already worked around in this repo:
    - PS 5.1 strips double quotes from native exe arguments (that is why
      `UiJob` passes JSON via `$env:VMLAB_UI_ARGS`).
    - PS 5.1 drops formatted table output before `exit` unless piped through
      `| Out-Default`.
    - `ConvertTo-Json` defaults to `-Depth 2`; nested objects truncate silently
      without explicit `-Depth`.
    - UTF-8 BOM from PS 5.1 `Set-Content -Encoding UTF8` (notice
      `TrimStart('\uFEFF')` in `Service.cs` and `$Tail`).
- **Broken pipes, Ctrl+C, cancellation & active recordings.**
  - In `Service.cs`, a background read detects client disconnect (`gone`
    token), stops the active `Worker`, and runs `cancel` for `exec` /
    `exec-admin`.
  - Verify `cancel` only kills the interrupted `job-*` PowerShell process tree
    and does **not** kill an independent background `vmlab-ui.exe __record`
    recording or leave inbox/outbox/staging files leaked.
  - `record-start` must return quickly without holding `_vmLocks`, and
    `record-stop` must clean up `C:\vmlab\rec` in `finally` even if
    `Pull-File` fails.
- **Warm worker process isolation & I/O framing.**
  - `PipeServer` pools up to 4 warm `vmlab-core.ps1` `Worker` processes.
  - Any stray output to stdout inside `vmlab-core.ps1` (un-suppressed cmdlet
    output missing `| Out-Null`) corrupts the `@progress` / `@done` line
    protocol.
  - Stderr must stay drained (`BeginErrorReadLine`) so a noisy worker never
    deadlocks on a full stderr pipe buffer.
  - Cached `$sessions[$Name]` must be invalidated on `stop`, `rm`, `image-save`,
    and stale/recreated VMs.
  - Worker state (`$script:defaultImage`, `$script:imageInfo`, `$env:PATH`,
    working directory) must not bleed across requests or users.
- **Concurrency & races.**
  - Per-VM `_vmLocks` serialize operations on one VM while letting `rm` bypass
    the lock to delete a stuck VM; verify lock acquisition/release in `try` /
    `finally` and check for deadlock or leaked semaphores on cancellation.
  - `Config.Update` locks around read-modify-write so concurrent `new` /
    `image-save` / `image-rm` / `image-default` calls don't clobber each other.
  - `Setup.OneAtATime` prevents overlapping setups; `SwapImage` must roll back
    both the `.vhdx` rename and `config.json` on failure.
- **Image build, WDAC/BCD, WinRE & cleanup (`build-image.ps1`).**
  - Mounted ISOs, mounted VHDXs, temporary build VMs, and loaded offline
    registry hives (`reg load` / `reg unload` with GC retry) must always be
    cleaned up in `finally` blocks.
  - `bcdboot` must preserve the image-first with host-fallback behavior (needed
    for older Windows on newer hosts AND for WDAC/Code Integrity hosts).
  - Architecture check (`Get-PeArch` / WIM `Architecture`) must prevent
    building an unbootable cross-arch image.
  - Any partition/BCD/WinRE change must remain bootable on Generation 2 UEFI
    VMs on both x64 and Arm64.
- **Null / empty / boundary inputs & error handling.**
  - Check `Outcome.From` / `Outcome.ExitCode` on `timeout`, `cancelled`, null
    response, non-numeric `exit`, and `script_failed` with non-zero exit code.
  - Flag swallowed exceptions (`catch { }` where failure would leave partial
    state or silently claim success), `.Result`/`.Wait()` deadlock risks in
    async code, and missing `CancellationToken` propagation.

## Regression analysis (required)

Beyond new-code bugs, explicitly ask **what changes for existing users and
existing flows.** For every behavior an existing user relies on that this diff
touches:

- State the before → after change concretely.
- Classify it as one of:
  - **defect** — an unintended change that breaks or degrades a working flow.
  - **test-gap** — behavior only *looks* changed because it was never tested;
    the diff exposes it rather than causing it.
  - **intended change** — a deliberate behavior change (still a docs finding if
    `README.md` / `docs/architecture.md` / `Usage()` don't reflect it).
- A check or gate that was previously dead or permissive and now fails is a
  behavior change: state whether existing scripts/VMs/v0.4 upgrades will start
  failing, and leave it for the Validate phase when runtime confirmation is
  needed.

Emit regression concerns as normal findings with `Domain: correctness`, lead the
Finding line with `Regression:`, and keep them
`Validation: static-only (needs runtime confirmation)` until the Validate phase.

## What to drop

- "Consider extracting to a helper method." (Style.)
- "Add XML doc comments." (Convention, not correctness.)
- Anything the C# compiler already catches.

## Severity guide for this dimension

- Guaranteed crash, deadlocked worker, broken VM boot/sign-in, or orphaned
  Hyper-V VM/VHDX on failure → **critical** or **high**.
- A regression that breaks an existing user or CI/MCP flow → **high**.
- PowerShell 7-only syntax in a script run under Windows PowerShell 5.1 →
  **critical** (fails at runtime in the service or guest).
- Latent edge-case bug requiring unusual inputs → **medium**.
- Defensive improvement with a concrete failure mode → **low**.
