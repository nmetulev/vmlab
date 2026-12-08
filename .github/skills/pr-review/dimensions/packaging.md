# Packaging & release-impact review

You are reviewing a PR diff for the `nmetulev/vmlab` repo and asking:
**does this change affect Native AOT compilation, x64/Arm64 builds, embedded
artifacts, Azure Artifact Signing, release automation, or upgrade/downgrade
`setup` behavior?** Apply the shared output contract in `_shared-contract.md`.
Set `Domain: packaging` on every finding.

## Packaging & release surfaces in `nmetulev/vmlab`

| Artifact / surface | Source | Notes |
|--------------------|--------|-------|
| Main CLI / service / MCP binary | `src/vmlab.csproj`, `src/Program.cs` | Single Native AOT exe (`PublishAot=true`, `net10.0-windows`, `InvariantGlobalization=true`) for `win-x64` and `win-arm64`; embeds `src/scripts/*` and `vmlab-ui.exe` (`scripts.vmlab-ui.exe`). |
| Guest UI & recorder binary | `ui/vmlab-ui.csproj` | Native AOT exe (`net10.0-windows10.0.19041.0`) built first per arch (`win-x64`, `win-arm64`), signed before embedding into `vmlab.exe`. Pinned pre-1.0 NuGet packages (`[0.8.0]`). |
| Build script | `build.ps1` | Steps: `Ui` (`out\ui-<arch>\vmlab-ui.exe`), `App` (`dist\vmlab-<arch>.exe` with `-p:VmlabUi=...`), `Sums` (`dist\SHA256SUMS.txt`), `All`. |
| CI workflow | `.github/workflows/ci.yml` | Runs `dotnet test tests/vmlab.Tests -c Release` and Native AOT x64 publish of `vmlab-ui` + `vmlab` on `windows-latest`. |
| Release workflow | `.github/workflows/release.yml` | Triggered on `v*` tags (`-` tags become prereleases). Checks tag matches `const string Version` in `src/Program.cs`, tests, builds unsigned both arches, then in `release` environment signs `vmlab-ui.exe` before embedding, signs `vmlab-x64.exe` & `vmlab-arm64.exe` via Azure Artifact Signing (OIDC), validates Authenticode + timestamp, hashes `SHA256SUMS.txt`, and creates GitHub release using `docs/releases/<tag>.md` if present. |
| Signing helper | `.github/signing/New-CertificateProfile.ps1` | Azure Artifact Signing certificate profile setup helper. |
| Install / upgrade / uninstall | `src/Setup.cs`, `src/Config.cs` | Copies exe to `C:\Program Files\vmlab\vmlab.exe` (`vmlab.exe.*.old` rename-aside dance for running `vmlab mcp`), extracts embedded scripts + `vmlab-ui.exe` to `C:\Program Files\vmlab\scripts\`, preserves/migrates `C:\ProgramData\vmlab\config.json`, cleans up on `uninstall [--purge]`. |

## What to look for

- **Native AOT & trimming compatibility (`PublishAot=true`).**
  - Both `src/vmlab.csproj` and `ui/vmlab-ui.csproj` publish with Native AOT and
    `InvariantGlobalization=true`.
  - Flag unrooted reflection (`JsonSerializer.Serialize/Deserialize<T>` without
    a `JsonSerializerContext`, `Activator.CreateInstance`, dynamic `Assembly`
    loading, reflection-heavy NuGet packages, or culture-specific formatting
    broken under `InvariantGlobalization=true`) that compiles in `dotnet build`
    / `dotnet test` but breaks in `dotnet publish -r win-x64` / `win-arm64` or
    fails at runtime.
  - Verify P/Invoke declarations use `[LibraryImport]` (AOT-friendly) or safe
    blittable structs rather than reflection marshaling that breaks under AOT.
- **x64 & Arm64 parity.**
  - Changes to `build.ps1`, `.csproj` files, `ui/vmlab-ui.csproj`, or
    `release.yml` must work for **both** `win-x64` and `win-arm64`.
  - Remember: `vmlab-ui.exe` embedded into `vmlab-x64.exe` must be x64 and into
    `vmlab-arm64.exe` must be arm64 — never mix architectures or hardcode
    `win-x64` in shared build paths.
- **Embedded resources & script extraction.**
  - `src/vmlab.csproj` embeds `src/scripts\*` as `scripts.%(Filename)%(Extension)`
    and `$(VmlabUi)` as `scripts.vmlab-ui.exe`. If a new script, binary, or
    asset is added (or renamed/removed), verify `Setup.ExtractScripts` extracts
    it cleanly and removes or handles stale scripts on upgrade/downgrade.
  - Note that `ui/vmlab-ui.csproj` deliberately avoids shipping SkiaSharp native
    DLLs (MP4 path only); flag changes that drag in native DLLs incompatible
    with single-file `vmlab-ui.exe` embedding.
- **Version consistency.**
  - `src/Program.cs` has `public const string Version = "..."` (checked by
    `.github/workflows/release.yml` against the git tag) AND `src/vmlab.csproj`
    has `<Version>...</Version>`. If one is bumped, flag if the other is left
    out of sync.
- **Release workflow & Azure Artifact Signing (`.github/workflows/release.yml`,
  `.github/signing/`).**
  - Signing order is critical: `vmlab-ui.exe` **must** be signed in `-Step Ui`
    **before** `-Step App` embeds it into `vmlab.exe`, and `vmlab.exe` **must**
    be signed **before** `-Step Sums` computes `SHA256SUMS.txt`. Flag any change
    that reorders these steps or changes output paths without updating signing
    and `Get-AuthenticodeSignature` checks.
  - Public-log safety: Azure IDs (`AZURE_CLIENT_ID`, `AZURE_TENANT_ID`,
    `AZURE_SUBSCRIPTION_ID`) must remain secrets and never be printed to public
    workflow logs.
  - OIDC permissions (`id-token: write`, `contents: write`) must stay scoped to
    the protected `release` job only — never granted to `build` or `ci.yml`.
- **Upgrade / downgrade & `setup` / `uninstall` cleanup (`src/Setup.cs`,
  `src/Config.cs`).**
  - Existing installs (including v0.4 `master.vhdx` + flat `password` in
    `config.json`) must upgrade smoothly without losing base images, allowed
    users, or breaking running `vmlab mcp` processes (`vmlab.exe.*.old`
    cleanup).
  - `SwapImage` must keep the old image intact and restore `config.json` on
    failure; `Setup.Install` must leave the `vmlab` service running even if an
    update fails.
  - `vmlab uninstall` (with and without `--purge`) must clean up any new files,
    tasks, directories, or registry/PATH entries introduced by the PR.
- **Dependency pinning.**
  - Pre-1.0 packages (`Microsoft.Windows.SDK.BuildTools.WinApp.UIAutomation*`)
    are intentionally exact-pinned (`[0.8.0]`); flag floating versions or
    unverified bumps without checking `vmlab ui` / `vmlab record`.

## What to drop

- Suggestions to bump `Version` on ordinary feature/fix PRs that are not a
  release PR.
- Asking for new packaging formats (MSI/MSIX/npm/winget) outside `vmlab`'s
  single-exe release model unless the PR itself introduces them.

## Severity guide for this dimension

- Breaks Native AOT publish, mixes x64/Arm64 embedded `vmlab-ui.exe`, breaks
  signing/hashing order, or exposes secrets/elevated permissions in public CI →
  **critical**.
- Breaks upgrade from existing `config.json` / `Program Files\vmlab` install,
  leaks uncleaned state in `uninstall`, or mismatches `Version` between
  `Program.cs` and `vmlab.csproj` on a release bump → **high**.
- Missing Arm64 handling in `build.ps1` / `release.yml`, or unpinned pre-1.0
  dependency → **medium**.
- Minor build-script or workflow cleanup → **low**.
