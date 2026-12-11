# Handover: T-FIE-56 — signed reviewers file pinned by `--reviewers-root`

Written with AI assistance (Claude) for the Fieri project. Jose Manuel Ojeda is its creator and principal architect.

## Status

Implemented and tested. `dotnet build Fieri.slnx -c Release` and `dotnet test Fieri.slnx -c Release` are green.

## What changed

- `src/Fieri.Core/ReviewerRegistry.cs` (new): the `fieri-reviewers/1` envelope. A reviewers root is a
  directory with `root.pub` (the pinned root public key) and `reviewers.signed.json` (the envelope:
  `format`, `root` = `sha256:<hex of the root key>`, `issuedAt`, `expires`, `reviewers`, `signature`).
  `ReviewerRegistry.Sign(...)` builds an envelope in memory; `ReviewerRegistry.FromRoot(dir, now?)`
  verifies it against the pin and returns `Reviewers` (a `TrustedKeys`). It refuses with
  `ReviewerRegistryException` (reason contains `wrong root`, `tampered` or `expired`) and only reads.
- `src/Fieri.Cli/KeyCommand.cs`: `fieri key sign-reviewers <keys.json> --key <root key> --root <dir>
  --expires <time>`. Writes `root.pub` only when absent and refuses a root that pins another key.
- `src/Fieri.Cli/Skill.cs`: `--reviewers-root <dir>` on `approve`, `list`, and `reviewers` (as
  `skill reviewers --reviewers-root dir`), verified before the store is opened. Exclusive with `--reviewers`.
- `src/Fieri.Cli/VerifyReviewCommand.cs`: `--reviewers-root <dir>`, verified before review and evidence are read (exit 2 on refusal).
- Tests: `tests/Fieri.Tests/ReviewerRegistryTests.cs`, `tests/Fieri.Tests/CliReviewerRegistryTests.cs`
  (the seven named acceptance tests, each with a positive control so the refusal is the only difference).
- Docs: `docs/SIGNED-EVIDENCE.md` (envelope, `sign-reviewers`, loading order, refusal before write) and
  `docs/SKILL-STORE.md` (the `--reviewers-root` section and command list).

Not changed: trust-anchor keys and their verification, `TrustedKeys`, SkillStore format, plan execution,
capabilities, isolation.

## Left for a later task

- `src/Fieri.Cli/Program.cs` (outside this task's paths) keeps its top-level usage line, which does not
  mention `key sign-reviewers` or `--reviewers-root`; `fieri key`, `fieri skill` and `fieri verify-review`
  print their own updated usage. README's command list is likewise not updated (outside the paths).
- `docs/IMPLEMENTATION-STATUS.md` does not list T-FIE-56 yet (outside the paths).
- The MCP server's `--reviewers` has no `--reviewers-root` counterpart.
- The pin is the `root.pub` file in the same directory; whoever can write both files can substitute a
  list. A pin given out of band (for example an expected root hash on the command line) would close that.
