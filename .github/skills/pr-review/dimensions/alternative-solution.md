# Alternative-solution review

You are reviewing a PR diff for the `nmetulev/vmlab` repo and asking:
**is there a simpler, more idiomatic, or already-existing way to do this —
either in this codebase or in standard .NET / Windows / Hyper-V primitives?**
Apply the shared output contract in `_shared-contract.md`. Set
`Domain: alternative-solution` on every finding.

(Scope, necessity, and "should this ship at all" belong to the
`necessity-and-simplicity` dimension — stay focused on *how* the work is done.
But do not self-censor a genuine "there's a better approach" critique just
because it borders on scope; raise the concrete alternative here and let that
dimension own the necessity framing.)

## Do the search, then report only what's real

Grep the repo for existing helpers, functions, and patterns before concluding
an implementation is clean. Examples of the bar to clear:

- "Reuse `Config.ValidName` and `Config.Update` instead of adding a new regex
  and hand-rolled `config.json` read-modify-write."
- "Route the new guest-to-host file transfer through `Pull-File` +
  `UserFiles.Export` / `ExportZip` instead of inventing a second byte-streaming
  path."
- "Reuse `Outcome.From` and `Outcome.ExitCode` so `--json` and MCP
  `structuredContent` stay identical instead of hand-building a new JSON shape."
- "Use Hyper-V's existing `Copy-VMFile` + `Enable-Gsi` helper rather than
  base64-encoding files over PowerShell Direct."

There is **no quota**. If the change already takes the simplest reasonable
approach, that is a clean pass — say so in `## What I checked` and name what you
searched for, so the sign-off is verifiable. Never invent or stretch an
alternative just to have something to report; a forced alternative fails the
Team Lead Test.

## Repo-specific patterns to enforce

`vmlab` intentionally stays compact and direct ("as simple as needed, not
more"): a handful of focused C# files + embedded PowerShell scripts, zero
unnecessary frameworks or DI layers.

- **Name & path validation → reuse existing helpers.**
  - `Config.ValidName` / `PipeServer.NameRx` for VM and image names.
  - `PipeServer.VmPath` for absolute guest paths.
  - `UserFiles.SafeEntryPath` for guest-supplied zip entry paths.
  - `Mcp.HostPath` for MCP `--root` confinement and symlink/junction checks.
- **Config persistence → `Config.Load` / `Config.Update`.** Never write
  `config.json` outside `Config` or without `Config.Update`'s lock when
  mutating from concurrent service requests.
- **Structured outcomes → `Outcome.From` / `Outcome.ExitCode`.** Reuse for
  both `--json` CLI output and MCP `structuredContent`.
- **Host file staging & impersonation → `UserFiles.Import` / `Export` /
  `ExportZip`.** Never duplicate `pipe.RunAsClient` streaming or disk-budget
  checks inline.
- **Pipe client calls → `Client.Call` / `Client.Check`.** Never open raw
  `NamedPipeClientStream` instances that bypass `Client.CheckServer`.
- **Hyper-V core helpers (`src/scripts/vmlab-core.ps1`, `network.ps1`).**
  Reuse `Session`, `Enable-Gsi`, `Ui-Exe`, `Pull-File`, `Wait-Desktop`,
  `$Tail`, `Wrapper`, `Test-Owner`, `Image-Of`, `Cred`, and `Set-InternetOnly`
  rather than re-implementing them inside a verb branch.
- **Native AOT-friendly JSON (`System.Text.Json.Nodes`).** The repo uses
  `JsonObject`/`JsonArray`/`JsonNode` directly so Native AOT needs no
  reflection or source-gen boilerplate for simple payloads. Flag introducing
  reflection-based `JsonSerializer.Deserialize<T>` or heavy third-party NuGet
  packages where `JsonNode` or built-in BCL APIs suffice.
- **Avoid premature abstraction.** Do not suggest adding interfaces, DI
  containers, factory layers, or multi-file splits for a single caller.
  Conversely, flag PRs that *introduce* unnecessary abstraction layers or
  over-engineered patterns that clash with `vmlab`'s flat, readable style.

## Cross-cutting checks

DRY runs both directions — reusing what already exists **and** factoring out
what this PR repeats:

- Does this change duplicate logic that already exists in another command,
  verb, or PowerShell helper? Search and recommend reuse.
- **Same logic implemented more than once in this PR.** If the diff repeats the
  same or near-identical block across multiple sites (e.g., copy-pasted flag
  parsing, `Cli.cs` + `Mcp.cs` timeout calculation, duplicated Hyper-V cleanup),
  recommend extracting a small shared helper and cite the exact locations.
- **Reimplementing something built into Windows / .NET / Hyper-V.** Flag custom
  implementations where a built-in API or PowerShell cmdlet does the job
  cleanly and safely.
- **Premature abstraction.** New wrapper class/interface with a single caller
  and no second use → recommend inlining.

## What to drop

- Generic "this could be more functional" / "consider extracting an interface"
  without a concrete simplification.
- Wholesale "rewrite `vmlab-core.ps1` in C#" proposals — offer the smallest
  concrete improvement within the repo's architecture.

## Severity guide for this dimension

- Re-implementing an existing security-sensitive or stateful helper
  (`SafeEntryPath`, `HostPath`, `Config.Update`, `Set-InternetOnly`,
  `Test-Owner`) → **medium** (or **high** if it introduces drift/gaps, which
  also belongs in `security`/`correctness`).
- Non-trivial logic duplicated across 3+ sites (will drift out of sync) →
  **medium**; small localized copy-paste → **low**.
- Unnecessary new NuGet dependency or heavy abstraction where a few lines of
  stdlib/existing helper suffice → **medium**.
- Minor "could reuse helper X" with marginal benefit → **low**.
