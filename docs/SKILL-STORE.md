# Durable approved memory: the skill store (T-FIE-18)

The skill store keeps candidate plans and the approvals they get. It lives in one file and is
**append-only**: each operation adds one JSON line, and no line is ever rewritten or deleted. A
candidate becomes **Approved** only through a fieri review (see [signed evidence](SIGNED-EVIDENCE.md))
signed by a key **different from the key that signed the run**. No improvement approves itself.

Code: `src/Fieri.Core/SkillStore.cs` (`FileSkillStore`, `SkillEntry`, `SkillStatus`),
`src/Fieri.Core/Signing.cs` (`EvidenceReview`), `src/Fieri.Cli/Skill.cs` (the `fieri skill` commands).

## Commands

```sh
fieri skill add <plan.json> --fingerprint <fp> --store <store.jsonl>
fieri skill approve <fp> --evidence <signed-evidence.json> --review <review.json> --store <store.jsonl>
fieri skill revoke <fp> [--reason <text>] --store <store.jsonl>
fieri skill list --store <store.jsonl>
```

- `add` parses the plan and refuses an invalid plan, a missing or duplicate step id, and a
  fingerprint the store already holds. It appends a `candidate` record with the fingerprint, the plan,
  and its canonical `planHash` (`PlanFingerprint.Compute`, the same hash run evidence records). The
  entry is **Pending**.
- `approve` reads the run's signed evidence and a review of it, then checks all of these. If any check
  fails, it refuses with exit code 1 and writes nothing:
  1. the entry is Pending (a revoked or already approved entry cannot be approved);
  2. the evidence signature verifies (`EvidenceSigning.TryVerify`), and its signer is the **run key**;
  3. the evidence `planHash` equals the candidate's `planHash`, and the evidence records `succeeded: true`;
  4. the review's own signature verifies, and its signing key equals its `reviewerPublicKey`, the
     **approving key**;
  5. the review names this evidence: its `evidenceSignature` and `evidencePlanHash` match;
  6. the approving key differs from the run key. If they are the same, the command prints
     `self-approval refused`.

  On success the command appends an `approved` record. That record holds the evidence, the review,
  the run key and the approving key.
- `revoke` appends a `revoked` record for the fingerprint, with an optional reason. Earlier records stay
  in the file. Revoking an entry that is already revoked is refused.
- `list` prints one tab-separated line per entry, with a header line:
  `fingerprint`, `status` (`Pending`, `Approved` or `Revoked`), `planHash`, `capabilities`, `approvingKey`.

`skill` commands exit 0 on success, 1 on a refusal or an unreadable or invalid store, and 2 on a usage
error. A missing store file counts as an empty store. `add` creates the store file.

## Re-verification on every read

The status of an entry is computed again from its records each time the store is read. Every
`approved` record is checked again with the same rules as `approve`. An approval line written by hand
without a valid cross-key review, a candidate whose `planHash` does not match its plan, a duplicate
candidate, or an unknown record kind makes the store invalid. Reading it then fails with the line
number of the bad record, and every reuse check returns `false`. If the store path is a symbolic link,
it is refused.

## Reuse: the replay check

`FileSkillStore.CanReuse(fingerprint, plan, policy, writeBase)` must be called before a stored skill is
reused. It returns `true` only when:

- the fingerprint names an **Approved** entry. Pending, Revoked and unknown entries return `false`;
- the plan offered for reuse has **exactly** the approved `planHash`. A different plan under the same
  or another fingerprint returns `false`;
- every step is still within the **current** `RunPolicy`: its capability is allowed, it uses no network
  when the policy forbids it (also checked against the plan's own `rights.network`), and its declared
  writes stay under the policy's write roots. A policy narrowed after the approval, for example one
  that no longer allows `echo`, returns `false`.

Any error returns `false` (fail closed). The replay check does not run the plan. Execution keeps its
own checks: the policy, the plan's rights and the process allow-list.

## What this is not

- **Not a trust anchor.** The store proves that two *different* keys took part: one signed the run and
  one signed the review. It does not prove who holds those keys. Fieri has no key registry, so whoever
  holds two keys can approve. Key distribution and trust decisions stay outside the runtime, as they
  do for [signed evidence](SIGNED-EVIDENCE.md).
- **Not tamper-proof storage.** Anyone with write access to the file can append lines. Re-verification
  rejects unsigned or self-signed approvals, but not a correctly signed approval made with two keys the
  writer controls. Revocations are not signed.
- **Not a sandbox.** Reusing an approved skill does not make a plan safe to run. It only allows the
  plan to be offered to the normal checked executor (R-SEC1).
