# Docs sync review

You are reviewing a PR diff for the `nmetulev/vmlab` repo and asking:
**do the README, architecture docs, built-in CLI help, security docs, and
release notes stay accurate and in sync with this change?** Apply the shared
output contract in `_shared-contract.md`. Set `Domain: docs-and-samples` on
every finding.

This dimension is read-only research — use the `explore` agent type if
available, otherwise standard file reads.

## Documentation surfaces in `nmetulev/vmlab`

- **`README.md`**:
  - Setup & prerequisites (`--image`, `--eval`, `--user`, Windows editions,
    download verification).
  - Commands table (every CLI command, flag, default, and behavior note).
  - Images section (`setup --name`, `image save`, `image default`, `image rm`).
  - Unattended runs & CI (`--json`, `outcome` table, exit codes).
  - AI agent / MCP section (`vmlab mcp`, `--root`, list of MCP tools, 45 s
    `vm_wait` behavior).
  - Test a Windows app (`vmlab ui`, `vmlab record`, pinned
    `WinApp.UIAutomation` version).
  - Good to know (network rules & limits, file/VM isolation, resource defaults,
    uninstall).
  - Build & release instructions.
- **`src/Program.cs` (`Program.Usage()`)** and **`src/Mcp.cs` (`Tools()`)**:
  - Built-in CLI `--help` text and MCP tool descriptions are the primary docs
    humans and AI agents read at runtime.
- **`docs/architecture.md`**:
  - Mermaid diagrams and prose for Setup, runtime components, named pipe &
    impersonation, warm `vmlab-core.ps1` workers, network rules, `exec` / `ui` /
    `record` / `image save` flows.
- **`docs/releases/<tag>.md`**:
  - Release notes consumed directly by `.github/workflows/release.yml` when a
    matching `v*` tag is pushed (check if a release PR or version bump touches
    or omits matching release notes).
- **`SECURITY.md`**:
  - Security reporting guidance and pointer to guaranteed/non-guaranteed
    isolation boundaries in `README.md`.

## What to look for

- **New or changed CLI command / flag / default** in `src/Cli.cs` or
  `src/Setup.cs` missing from:
  - `Program.Usage()` in `src/Program.cs`
  - `README.md` (Commands table and relevant section)
- **New or changed MCP tool / parameter / behavior** in `src/Mcp.cs` missing
  from `README.md` ("Use it from an AI agent") or with misleading tool
  description text in `Mcp.cs`.
- **Changed architectural flow, security guarantee, or limit** (pipe protocol,
  impersonation, network ACLs, disk/output caps, `vmlab-ui.exe` embedding,
  warm worker behavior, `config.json` layout, image lifecycle) that leaves
  `docs/architecture.md` or `README.md` ("Good to know") contradicting reality.
- **Changed pinned dependency or requirement** (e.g., .NET version,
  `WinApp.UIAutomation` version noted in `README.md`, minimum Windows build for
  recording in `ui/vmlab-ui.csproj`) without updating the corresponding doc
  reference.
- **Release notes drift** (if the PR bumps `Version` in `src/Program.cs` /
  `src/vmlab.csproj` or adds/edits `docs/releases/<tag>.md`): verify the
  version, commands, and verify-download instructions match `release.yml`.
- **Broken cross-links or stale examples** (e.g., `README.md` anchors, links to
  `docs/architecture.md`, `SECURITY.md`, `.github/workflows/release.yml`).
- **Public-repo hygiene in docs & examples.** Examples must use generic,
  public values (e.g., public Windows build numbers, generic paths like
  `C:\work` or `.\myapp`) — flag any real machine name, personal username,
  internal build string, internal URL, or Azure ID.

## What to drop

- Unrelated grammar or tone tweaks in untouched sections.
- Asking to document purely internal refactors that do not change user/agent
  behavior or architecture.

## Severity guide for this dimension

- Public-repo hygiene leak (internal build/URL/machine name/ID) in docs →
  **critical** (coordinate with `security`).
- User-visible command, flag, MCP tool, or security limit changed in code while
  `Program.Usage()` / `README.md` / `docs/architecture.md` now states the
  opposite → **high**.
- New command or flag undocumented in `README.md` or `Program.Usage()` →
  **medium**.
- Broken link, stale pinned version note, or minor example drift → **low**.
