# Handover: T-FIE-49, `fieri verify-review`

AI-assisted contribution (Claude Opus 5.5), for review by the project's maintainers.

## Status

Complete. The six acceptance tests in `tests/Fieri.Tests/VerifyReviewTests.cs` pass under both
`dotnet test tests/Fieri.Tests/Fieri.Tests.csproj -c Release --filter VerifyReview` and
`dotnet test Fieri.slnx -c Release --filter .VerifyReviewTests.`; `dotnet build Fieri.slnx -c Release`
(0 warnings, 0 errors) and `dotnet test Fieri.slnx -c Release` (Passed 548, Failed 0, Skipped 8,
Total 556) were run on this branch.

## What was added

- **`ReviewVerification.Verify(review, evidence, reviewers?)`** (`src/Fieri.Core/ReviewVerification.cs`)
  returns a `ReviewVerificationResult` (`Succeeded`, `Error`, `ExitCode` 0/1, the two public keys and,
  with a reviewers list, the matching listed keys). In order, it checks the evidence signature, the review
  signature, that the review's `evidenceSignature`, `evidencePlanHash` and `evidenceCommit` equal the
  evidence's, that the review key is not the evidence key, and with a reviewers list that the review key
  is listed as a reviewer and the evidence key is listed for a different owner.
- **`fieri verify-review <review.json> --evidence <e.json> [--reviewers keys.json]`**
  (`src/Fieri.Cli/VerifyReviewCommand.cs`, dispatched from `Program.cs`, which also lists it in the usage
  text). Exit 0 when the review verifies, 1 when it is refused, 2 for usage errors and input files that cannot
  be read or are not valid JSON.
- README and `docs/SIGNED-EVIDENCE.md` describe the command and state that verification does not store
  reviews.

## Decisions a reviewer should check

- **SkillStore unchanged.** Its review-signature check (`TryVerifyReview`) and owner rule (`CheckAnchor`)
  are private, and `SkillStore.cs` is out of scope, so `ReviewVerification` repeats the same rules rather
  than sharing code. A later task could make SkillStore call `ReviewVerification`, so the rules live in one place.
- **Evidence key must be listed.** With `--reviewers`, an evidence key that is not in the file is refused,
  because "a different owner" cannot be checked without its owner. This matches the skill store's anchor
  rule (the run key must be listed).
- **Same owner counts as self-review.** Owners are compared trimmed and case-insensitively, as in the skill store.
- **Exit 2 for unreadable inputs.** A missing file, malformed JSON or a malformed or missing reviewers file
  exits 2 (an input problem), not 1 (a refused review).
- **No checkout checks.** Unlike `verify-evidence`, the command does not compare the evidence's commit
  with the checkout or recompute the plan fingerprint. It checks only the review against the evidence it is given.

## Not done

- `docs/IMPLEMENTATION-STATUS.md` is outside this task's paths and was not updated.
- The MCP server has no matching tool.
