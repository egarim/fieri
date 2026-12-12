# Handover: T-FIE-58 — signed skill revocations

Written with AI assistance (Claude) for the Fieri project. Jose Manuel Ojeda is its creator and principal architect.

## Status

Implemented and tested. `dotnet build Fieri.slnx -c Release` and `dotnet test Fieri.slnx -c Release` are green.

## What changed

- `src/Fieri.Core/SkillStore.cs`: a `revoked` record may carry `revokedBy` (reviewer key id), `revokerKey`
  (base64 Ed25519 public key) and `signature` (Ed25519 over the canonical JSON of the record without
  `signature` and `prev`; `SkillStore.RevocationPayload`). Every read checks it against `Reviewers` and the new
  `RequireSignedRevocations` property. A revocation that does not count (bad signature, key not a listed
  reviewer under that key id, unsigned while signatures are required) revokes nothing; the store still loads.
  `SkillEntry` gains `RevokedBy`, `RevokerKey`, `RevocationSignature` (and `RevocationSignatureBytes`).
  New `Revoke(fingerprint, reason, signingKey, revokedBy)`; the unsigned `Revoke` is refused when
  signatures are required.
- `src/Fieri.Cli/Skill.cs`: `fieri skill revoke` takes `--key` together with `--reviewers` or
  `--reviewers-root`; an unlisted key exits 1 and writes nothing. `revoke` also accepts the `name` label of
  exactly one live skill in place of the fingerprint, and prints `name`, `revokedBy`, `revokerKey`,
  `revocationSignature`. `skill list` output is unchanged.
- Tests: `tests/Fieri.Tests/SkillStoreSignedRevocationTests.cs`, `tests/Fieri.Tests/CliSkillRevokeTests.cs`.
- Docs: `docs/SKILL-STORE.md` ("Signed revocations (T-FIE-58)").

## Backward compatibility

**Legacy unsigned revocations still load when `RequireSignedRevocations` is false** (the default): the entry
is revoked and `RevokedBy` is null. No migration is forced. Only a reader that sets the flag ignores them
(`UnsignedRevocationStillLoadsWhenRequireSignedRevocationsFalse`,
`UnsignedRevocationRejectedWhenRequireSignedRevocationsTrue`).

One behaviour changed on purpose: a second revocation record for an already revoked entry no longer makes the
store refuse to load; the first revocation that counts stands. This keeps a store readable when writers used
different rules (one wrote unsigned, a stricter one then wrote a signed revocation).

## Notes on the acceptance criteria

- The spec names the skill `sample`. Skills are identified by fingerprint; the tests use a plan whose `name`
  label is `sample`. The store tests address it by its fingerprint; the CLI tests run
  `skill revoke sample --key reviewer-a.key --reviewers reviewers.json`, resolved through the name label.
  The CLI tests also pass `--store skills.jsonl` so they never touch the user's default store.

## Left for a later task

- The CLI never sets `RequireSignedRevocations`; there is no `--require-signed-revocations` option for
  `list`/`head`, and the MCP server does not expose it. A library caller sets it.
- An approval record after a revocation that counts under one rule but not another still makes the store
  refuse to load under the rule where the revocation counts (`approved while Revoked`), as before T-FIE-58.
  The CLI cannot produce that (revoked entries are not approved again), but a mixed-rule writer could.
- `src/Fieri.Cli/Program.cs` top-level usage, README and `docs/IMPLEMENTATION-STATUS.md` are outside this
  task's paths and do not mention signed revocations yet.
