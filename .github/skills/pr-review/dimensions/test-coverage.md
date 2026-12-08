# Test coverage review

You are reviewing a PR diff for the `nmetulev/vmlab` repo and asking:
**are the changes adequately covered by real, behavioral tests?** Apply the
shared output contract in `_shared-contract.md`. Set `Domain: test-coverage` on
every finding.

## Test surfaces in this repo

- **Unit tests (`tests/vmlab.Tests/`):** xUnit (`dotnet test tests\vmlab.Tests`).
  Both `src/vmlab.csproj` and `ui/vmlab-ui.csproj` expose internals via
  `<InternalsVisibleTo Include="vmlab.Tests" />`.
- Existing focused test files include:
  - `HostileZips.cs`, `ZipNames.cs` (zip-slip, Windows device names, hostile archives)
  - `McpTests.cs` (`Mcp.HostPath` confinement, symlinks/junctions, MCP formatting)
  - `PipeOwner.cs` (`Client.ServerPid` / pipe server identity checks)
  - `Owners.cs` (VM/image ownership isolation)
  - `Images.cs` (`Config.Parse`, v0.4 `master.vhdx` migration, `Config.ValidName`)
  - `SetupHelpers.cs` (setup helpers and quoting/safety)
  - `UiArgs.cs`, `Recording.cs` (`Cli.UiTimeout`, UI args, recording helpers)
  - `EvalCenter.cs` (Evaluation Center lookup parsing)
- **CI (`.github/workflows/ci.yml`):** runs `dotnet test tests/vmlab.Tests -c Release`
  on `windows-latest` (without Hyper-V VMs or admin elevation).

## What to look for

- **New behavior or bug fix with no tests.**
  - New CLI parser branch, flag validation, `Outcome` mapping, `Config` field /
    migration, `Mcp` tool / path check, `UserFiles` rule, or `Setup`/`Eval`
    logic should have focused unit tests covering happy path + key edge/error
    cases.
  - Bug fixes should include a regression test that would have failed before the
    fix (when the logic is unit-testable without Hyper-V).
- **Real behavioral tests vs. static string checks.**
  - Flag "tests" that merely read a `.ps1` or `.cs` file as text and assert
    `Assert.Contains("some snippet", source)` when the actual behavior could be
    executed directly (e.g., calling an `internal` C# method or invoking a
    pure PowerShell helper function in isolation). Static string assertions are
    brittle on refactors and give false confidence that the code works.
  - Where a PowerShell helper (like `Test-Owner` or `Set-InternetOnly` rule
    construction) or C# helper (`Outcome.From`, `Mcp.HostPath`,
    `UserFiles.SafeEntryPath`) can be tested by executing it with real inputs,
    recommend behavioral tests instead of source-text greps.
- **Edge cases not tested.** If a correctness or security dimension flagged an
  edge case (null/empty, hostile zip entry, symlink/junction, invalid name,
  `timeout`/`cancelled` outcome, v0.4 `config.json` upgrade, PowerShell 5.1
  quoting), check whether a test covers it.
- **Hermetic / CI-safe tests.**
  - `dotnet test tests/vmlab.Tests` must pass on `windows-latest` GitHub
    runners without Hyper-V, without admin rights, without an installed `vmlab`
    service, and without mutating `C:\ProgramData\vmlab` or `C:\Program Files\vmlab`.
  - Flag new tests that depend on live Hyper-V VMs, elevated privileges,
    hardcoded local paths/machine names, or uncleaned temp files / directories
    (use unique temp dirs cleaned up in `finally` / `Dispose`).
  - Flag live-network tests that run unconditionally and will flake CI when
    external pages change (or verify they are mocked/guarded cleanly).
- **Security-boundary coverage.** Any change to `SafeEntryPath`, `ExportZip`,
  `HostPath`, `CheckServer`, `Test-Owner`, `VmPath`, or `ValidName` must have
  adversarial negative test cases (traversal, null bytes, device names,
  symlinks, wrong owner, wrong PID).

## What to drop

- "Increase coverage to 100%" without naming a specific uncovered scenario.
- Asking for unit tests on trivial wrappers around Hyper-V cmdlets that can
  only be verified against a live Hyper-V host (note those as runtime
  validation prerequisites instead of demanding mock-heavy unit tests).
- Asking for tests that merely restate constants or trivial property getters.

## Severity guide for this dimension

- New security-boundary or parser/protocol logic with zero tests → **high**.
- Tests that pollute machine state, require Hyper-V/admin unconditionally, or
  break `windows-latest` CI → **high**.
- Bug fix or new edge case missing a regression test, or relying on brittle
  source-string matching instead of testing behavior → **medium**.
- Minor edge-case gap in an otherwise well-tested change → **low**.
