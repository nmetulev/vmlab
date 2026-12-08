# Shared output contract

Every dimension sub-agent must follow this output contract.

## Header line

Start with exactly one line:

```
# <dimension name>: <N> findings
```

Where `<dimension name>` is one of: `security`, `correctness`, `cli-ux`,
`alternative-solution`, `necessity-and-simplicity`, `test-coverage`,
`docs-and-samples`, `packaging`, `multi-model`.

## Per-finding block

Each finding is a level-2 heading followed by labeled bullets:

```markdown
## <relative file path>:<start_line>-<end_line>
- **Severity**: critical | high | medium | low
- **Confidence**: high | medium | low
- **Validation**: static-only (needs runtime confirmation) | validated
- **Domain**: <dimension name>
- **Finding**: <one-line statement of what is wrong>
- **Evidence**: <specific code evidence — quote 1-3 lines, cite line refs in the diff>
- **Recommendation**: <concrete actionable next step>
```

Notes:

- File paths are relative to the repo root (no leading `./`).
- Line numbers refer to the **post-change** file (the right side of the diff).
  For `working` / `staged` / `all` scopes this means the working-tree or staged
  state, not a committed version.
- For findings that span discontiguous regions, emit them as separate findings.
- **Validation** starts as `static-only (needs runtime confirmation)` for every
  finding you emit — you are reading the diff, not running it. The orchestrator
  flips it to `validated` in the Validate phase when a runtime check confirms
  the finding, and drops the finding if a runtime check refutes it.

## Trailing "what I checked" note

After the findings (or in place of them when there are zero), include:

```markdown
## What I checked
- <one bullet per area inspected, e.g., "All new verbs and pipe handling in src/Service.cs">
- <e.g., "PowerShell Direct invocation sites in src/scripts/vmlab-core.ps1">
- <e.g., "Public-repo hygiene across changed code, comments, and docs">
```

This appears in the orchestrator's `Coverage notes` section so the contributor
can see scope, not just verdict.

## The Team Lead Test (mandatory signal-to-noise gate)

Before emitting a finding, ask: *"Would a senior maintainer of `nmetulev/vmlab`
keep this comment in a PR review, or delete it as noise?"* If you would delete
it, do not emit it.

Specifically, **drop**:

- Style, formatting, brace placement, naming preferences.
- Suggestions to "consider adding a comment" without a substantive reason.
- Speculative hypotheticals not grounded in the diff.
- Restatements of what the code does.
- Anything the C# compiler or .NET 10 SDK analyzers already flag at build time.

**Keep**:

- Bugs, logic errors, race conditions, Hyper-V / PowerShell 5.1 edge cases.
- Security issues and public-repo hygiene leaks (never suppressed, even at low
  confidence).
- CLI / `--json` / MCP UX inconsistencies users or agents will notice.
- Missing tests for real behavior introduced or changed by the diff.
- Doc, help-text, Native AOT, or release/signing drift caused by this change.

## No quotas — a clean result is a valid result

No dimension is required to produce a finding. Zero findings is a legitimate,
valuable outcome that tells the contributor this area is solid. **Never invent,
inflate, or lower the bar on a finding just to avoid an empty report** — a
manufactured finding fails the Team Lead Test by definition. When you have
nothing to flag, say so and record what you checked in `## What I checked`.

## Severity guide

| Severity | Meaning |
|----------|---------|
| critical | Will break users, bypass a security/isolation boundary, corrupt VM/image state, leak secrets/internal identifiers, or block release. Must fix before merge. |
| high     | Real bug, real security/UX issue, or real coverage gap. Should fix before merge. |
| medium   | Worth fixing but not a blocker; may be deferred with a note. |
| low      | Minor improvement; only emit if the improvement is concrete and actionable. |

## Confidence guide

- **high**: Full chain visible in the diff (cause + effect both present).
- **medium**: One half visible; the other half inferred from repo context you read.
- **low**: Pattern resembles a known issue but key elements not verifiable.

Security and public-repo hygiene findings are **never** suppressed by low
confidence — emit them anyway.
