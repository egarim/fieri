# Durable approved memory: the skill store (T-FIE-18)

The skill store keeps candidate plans and the approvals they get. Its records live in one file
(`FileSkillStore`) or only in memory (`MemorySkillStore`, for tests and embedding); both are
**append-only**: each operation adds one JSON line, and no line is ever rewritten or deleted. A
candidate is a plan and its **fingerprint**, which is the plan's canonical hash (`PlanFingerprint.Compute`
in lower-case hex, the same hash that run evidence records as `planHash`). A candidate becomes
**Approved** only through a fieri review (see [signed evidence](SIGNED-EVIDENCE.md)) signed by a key
**different from the key that signed the run**. No improvement approves itself.

Code: `src/Fieri.Core/SkillStore.cs` (the abstract `SkillStore` with every rule, `FileSkillStore`,
`MemorySkillStore`, `SkillEntry`, `SkillStatus`, `SkillApproval`,
`SkillReplay`) and `src/Fieri.Cli/Skill.cs` (the `fieri skill` commands). Reviews are checked with the
existing signing primitives (`EvidenceSigning`, `Ed25519`, `CanonicalJson`); the signing code is unchanged.

## Commands

```sh
fieri skill add <plan.json> [--store store.jsonl]
fieri skill approve <fingerprint> --evidence <signed-evidence.json> --review <review.json> [--reviewers keys.json | --reviewers-root dir] [--store store.jsonl]
fieri skill revoke <fingerprint|name> [--reason <text>] [--key reviewer.key (--reviewers keys.json | --reviewers-root dir)] [--store store.jsonl]
fieri skill list [--reviewers keys.json | --reviewers-root dir] [--store store.jsonl]
fieri skill reviewers <keys.json>
fieri skill reviewers --reviewers-root <dir>
fieri skill head [--expect <hash>] [--store store.jsonl]
```

`skill head` prints the store's hash-chain head (T-FIE-51); see
[the hash chain](#the-hash-chain-and-head-pinning-t-fie-51) below.

`--reviewers` and `skill reviewers` are the trust anchor from the command line (T-FIE-38); see
[the trust anchor on the command line](#the-trust-anchor-on-the-command-line-t-fie-38) below.
`--reviewers-root` takes the same anchor from a signed reviewers file (T-FIE-56); see
[the signed reviewers root](#the-signed-reviewers-root---reviewers-root-t-fie-56) below.

Without `--store`, the store is `$FIERI_SKILL_STORE` if that variable is set. Otherwise it is
`fieri/skills.jsonl` in the user's local application data directory (`~/.local/share` on Linux).
That location keeps the store outside the checkout, so running `skill add` from a repository does not
modify that repository. Every command prints JSON on stdout. An entry is printed as `fingerprint`,
`status` (`pending`, `approved` or `revoked`), `approved`, `revoked`, `reusable`, `capabilities`,
`addedAt`, `runKey`, `approvingKey`, `approvedAt`, `revokedAt` and `revokeReason`.

- `add` parses the plan and refuses an invalid plan or a missing or duplicate step id. It appends a
  `candidate` record with the fingerprint and the plan, and prints the entry (`approved: false`) plus
  `added` and `store`. If the plan's fingerprint is already in the store, it appends nothing and prints
  the existing entry with `added: false`. An entry is never replaced.
- `approve` reads the run's signed evidence and a review of it, then checks all of the following. If any
  check fails, it writes nothing, prints the reason on stderr, prints `{"fingerprint", "approved": false,
  "error"}` on stdout, and exits 1:
  1. the entry is Pending (a revoked or already approved entry cannot be approved);
  2. the evidence signature verifies (`EvidenceSigning.TryVerify`), and its signer is the **run key**;
  3. the evidence `planHash` equals the fingerprint, and the evidence records `succeeded: true`;
  4. the review's own signature verifies, and its signing key equals its `reviewerPublicKey`, the
     **approving key**;
  5. the review names this evidence: its `evidenceSignature` and `evidencePlanHash` match;
  6. the approving key differs from the run key. If they are the same, the error is
     `self-approval refused`.

  On success the command appends an `approved` record that holds the evidence, the review, the run key
  and the approving key. It then prints the entry with `approved: true`. In the library,
  `SkillStore.Approve` returns a `SkillApproval` with `Approved` and `Error` and does not throw on a
  refusal. `SkillStore.TryApprove(planJson, evidence, review, out approval)` approves a candidate given as
  its plan. It returns `false` on any refusal, including self-approval, and then writes nothing: the
  candidate record is appended only together with its approval, so a store that was empty stays empty.
- `revoke` appends a `revoked` record for the fingerprint, with an optional reason, and prints the entry
  with `revoked: true`. Earlier records stay in the file. Revoking an entry that is already revoked, or
  an unknown fingerprint, is refused. With `--key` the record is signed and names who revoked it; see
  [signed revocations](#signed-revocations-t-fie-58) below. In place of the fingerprint, `revoke` also takes
  the `name` label of exactly one live skill (T-FIE-58).
- `list` prints `{"store": path, "skills": [entries]}` with the pending and approved entries in the order
  they were added. **A revoked entry is not listed**: after `revoke`, its fingerprint is absent from the
  list. Its records stay in the file, and `SkillStore.Find` still reports it as Revoked. `reusable` is true
  only for an approved entry, and reuse still needs the replay check below.

`SkillCommand.RunAsync(args, stdout, stderr, workingDirectory, store, token)` runs the same handlers on
a store passed in (for example a `MemorySkillStore`); `--store` is then a usage error and `store` prints
as `memory`.

`skill` commands exit 0 on success, 1 on a refusal or an unreadable or invalid store, and 2 on a usage
error. A missing store file counts as an empty store. `add` creates the store file and its directory.

## Re-verification on every read

The status of an entry is computed again from its records each time the store is read. Every
`approved` record is checked again with the same rules as `approve`. The store becomes invalid if it
contains an approval line written by hand without a valid cross-key review, a candidate whose
fingerprint does not match its plan, a duplicate candidate, or an unknown record kind. Reading it then
fails with the line number of the bad record, and every match or replay check returns `false`. If the
store path is a symbolic link, it is refused.

## Reuse: match and replay check

- `SkillStore.Matches(fingerprint, plan)` decides whether a new run is a stored skill. It returns
  `true` only when the plan's fingerprint equals `fingerprint` and that entry is **Approved**. A
  pending, revoked or unknown entry, or a different plan, returns `false`.
- `SkillStore.TryReplay(fingerprint, policy, out skill, out plan, writeBase)` is the replay check before
  reuse (`CanReplay` is the same check without outputs). It returns `true` only when the entry is Approved, its stored plan still has that fingerprint, and every
  step is still within the **current** `RunPolicy`. That means each step's capability is in the
  allow-list, no step uses the network when the policy forbids it (the plan's own `rights.network` is
  checked too), and declared writes stay under the policy's write roots. A policy narrowed after the
  approval returns `false`, for example an allow-list that contains only `noop` when the plan uses `echo`.
  When it returns `true`, `skill` is the approved candidate and `plan` its executable plan. When it returns
  `false` (revoked, pending, unknown, or outside the policy), both are null: no executable plan is produced.
- `SkillStore.ReplayAsync(fingerprint, policy, executor, writeBase)` runs the stored plan on a
  `PlanExecutor` under that policy, but only when the replay check allows it. Otherwise no step runs, and the
  result has `Allowed: false`, a reason, and no evidence.

Any error returns `false` (fail closed). Execution keeps its own checks: the policy, the plan's rights
and the process allow-list.

`SkillStore.ReplayRefusal` (T-FIE-47) is a read-only property: the reason the most recent replay check on
that store instance (`TryReplay`, `CanReplay` or `ReplayAsync`) refused, or null when it allowed the replay
or no check has run yet. Only the replay check sets it; it has no setter, and reading it runs nothing.

## Trust anchor: listed reviewers (T-FIE-37)

Without an anchor, any two different keys can approve. A library caller can narrow that by setting
`SkillStore.Reviewers` to a `TrustedKeys` list (the same type and file format as the known keys of
[signed evidence](SIGNED-EVIDENCE.md)).

**Roles.** Each listed key has roles (`TrustedKeyRole`, a flags enum): `Runner` signs run evidence and
`Reviewer` may approve a skill. A key listed without roles is a **Runner only**: it does not hold the
Reviewer role. In a trusted-keys file, roles are an optional array on the entry:

```json
{"keys": [
  {"keyId": "build-1", "publicKey": "<base64>", "owner": "Ana"},
  {"keyId": "review-1", "publicKey": "<base64>", "owner": "Bea", "roles": ["reviewer"]},
  {"keyId": "both", "publicKey": "<base64>", "owner": "Carla", "roles": ["runner", "reviewer"]}
]}
```

An empty `roles` array or an unknown role refuses the whole file. In code, `TrustedKeys.Create(keys)`
builds a list with the same checks, `new TrustedKey(id, publicKey, owner)` defaults to `Runner`, and
`With(key)` / `Without(keyId)` return changed copies. Existing files without `roles` keep working.

**Approval with an anchor.** On top of every check above, `Approve` and `TryApprove` refuse (write
nothing, `Approved: false`, an `approval refused: ...` error) when:

1. the run key is not in the list (any role): `the run key is not in the trusted keys`;
2. the review key is not in the list: `the review key is not a listed reviewer`;
3. the review key is listed but holds only the Runner role: `... is not a reviewer`;
4. **same owner:** the review key is the run key (the skill's owner key), even when that key is a listed
   reviewer, or the two listed keys name the same `owner` (compared ignoring case). A person cannot
   approve their own run with a second key of their own.

**Replay re-checks.** The anchor is not written into the store. `Matches`, `TryReplay`, `CanReplay` and
`ReplayAsync` check the approved entry's run key and approving key against the **current**
`Reviewers` each time. If the reviewer is removed from the list, or loses the Reviewer role, or the run
key is removed, replay is refused (`replay refused: ...`) and no step runs. The records stay as they
are, so `Find` and `list` still show the entry as approved, and listing the reviewer again allows replay
again. Approvals made before an anchor was set are judged by the same rule once it is set.

**No anchor (the default).** `Reviewers` is null unless set. Approval, matching and replay then behave
exactly as described above (two different keys, `self-approval refused`), and the record format is
unchanged. The `fieri skill` commands set an anchor only when given `--reviewers` (below).

## The trust anchor on the command line (T-FIE-38)

`--reviewers <keys.json>` on `skill approve` and `skill list` loads a trusted-keys file with roles (the
format above) and sets it as `SkillStore.Reviewers` for that one command. The path is relative to the
current folder. The file is loaded **before** the store is opened: a missing, unreadable or malformed
file (not JSON, no keys, a bad key, an empty or unknown role, a repeated key id or public key) makes the
command print `reviewers refused: ...` on stderr and exit 1, and nothing is written. A store that did
not exist is not created.

- `skill approve ... --reviewers keys.json` applies every anchor rule above. An approval whose run key
  is not listed, whose review key is not listed or is listed only as a runner, or whose two keys share an
  owner is refused like any other approval: `approval refused: ...` on stderr, `{"fingerprint",
  "approved": false, "error"}` on stdout, exit 1, no record written, the entry still pending. When the
  approving key is a listed reviewer of a different owner, the approval is recorded as without an anchor.
  The anchor itself is not written into the store.
- `skill list --reviewers keys.json` checks every approved entry against the file as it is **now**
  (`SkillStore.AnchorRefusal`). Each entry gains `anchorRefusal` (null, or the reason the approval no
  longer counts) and its `reusable` is true only for an approved entry whose `anchorRefusal` is null. So
  after a reviewer is removed from the file, or loses the Reviewer role, an approval that reviewer gave
  is still listed as `approved: true` (the records are unchanged) but with `reusable: false`. The listing
  also names the file as `reviewers` (its full path).
- `skill reviewers <keys.json>` loads the file with the same checks and prints `{"reviewers": <full
  path>, "keys": [{"keyId", "owner", "publicKey", "roles", "reviewer"}]}`, where `reviewer` is true for a
  key that may approve. It never opens a store. A bad file exits 1 as above.
- **Without `--reviewers`** nothing changes: `approve` follows the two-different-keys rule only, and
  `list` prints exactly what it printed before (no `anchorRefusal` or `reviewers` fields; `reusable`
  equals `approved`). `add` does not take `--reviewers`; `revoke` takes it only together with `--key`
  (T-FIE-58, [signed revocations](#signed-revocations-t-fie-58)).

`SkillStore.AnchorRefusal(entry)` is the library form of the list check: null when no anchor is set or
the entry is not approved, otherwise the same reason `Matches` and the replay check would refuse with.

## The signed reviewers root: `--reviewers-root` (T-FIE-56)

`--reviewers-root <dir>` on `skill approve`, `skill list` and `skill reviewers` gives the same anchor as
`--reviewers`, but read from a **signed** reviewers file. The directory holds:

- `root.pub`: the pinned root public key (one line, base64 Ed25519). It is placed once, by the first
  `fieri key sign-reviewers` for that directory or by hand, and Fieri never re-pins it.
- `reviewers.signed.json`: a `fieri-reviewers/1` envelope signed by that root key. Its format, and how
  `fieri key sign-reviewers` writes it, are in [SIGNED-EVIDENCE.md](SIGNED-EVIDENCE.md) (section
  "Signed reviewers file").

`ReviewerRegistry.FromRoot(dir)` verifies the envelope and returns its reviewers as a `TrustedKeys`
list. It refuses (`ReviewerRegistryException`) when either file is missing or malformed, when the
envelope is **tampered** (its signature does not verify with the pinned key over the canonical JSON of
every other member), when it is for the **wrong root** (its `root` claim, or its signing key, is not the
key `root.pub` pins), or when it has **expired** (or is not yet valid). It only reads: it writes,
repairs and re-pins nothing.

**Refusal before write.** The CLI verifies the root before it opens the store or reads any other
input. A refused root makes the command print `fieri: skill <verb>: reviewers root refused: <reason>` on
stderr (the reason names `tampered`, `wrong root` or `expired`) and exit 1, with nothing on stdout. No
approval is recorded, a store that did not exist is not created, and no file under the reviewers root
or the working folder is written. When the root verifies:

- `skill approve ... --reviewers-root dir` applies every anchor rule of `--reviewers` with the signed
  reviewers.
- `skill list --reviewers-root dir` adds `anchorRefusal` and the anchored `reusable` exactly as with
  `--reviewers`; the listing names the root as `reviewersRoot` (its full path) instead of `reviewers`.
- `skill reviewers --reviewers-root dir` prints `{"reviewersRoot", "root", "expires", "keys": [...]}`,
  the keys as for `skill reviewers <keys.json>`. It never opens a store.

`--reviewers` and `--reviewers-root` together are a usage error (exit 2). Without `--reviewers-root`
every command behaves as before.

## Signed revocations (T-FIE-58)

A revocation can say who revoked, and a store can insist that only a listed reviewer may revoke.

**Record format.** A signed revocation is a `revoked` record with three more members:

```json
{"kind":"revoked","fingerprint":"<64 hex>","at":"<time>","reason":"retired",
 "revokedBy":"reviewer-a","revokerKey":"<base64 Ed25519 public key>","signature":"<base64 Ed25519 signature>"}
```

- `revokedBy` is the key id of the reviewer, as listed in the reviewers file.
- `revokerKey` is that reviewer's public key.
- `signature` is the Ed25519 signature over the canonical JSON (`CanonicalJson`) of the record without
  `signature` and without the hash-chain `prev`, so a chained store links the record without breaking its
  signature. `SkillStore.RevocationPayload(record)` returns exactly those bytes.

An unsigned record (no `revokedBy`, `revokerKey` or `signature`) is the legacy form and is unchanged.

**Checked on every read.** Like approvals, revocations are checked each time the store is read, with the
store's `Reviewers` and `RequireSignedRevocations`:

- A signed revocation counts only when its signature verifies over its record and, when `Reviewers` is set,
  its `revokerKey` is listed there with the Reviewer role under the key id `revokedBy`. Without `Reviewers`, a
  signed revocation whose signature verifies counts (unless `RequireSignedRevocations` is set), but nothing
  says whose key it is.
- `RequireSignedRevocations` (a `SkillStore` property, false by default): when **true**, an unsigned
  revocation does not count, and neither does a signed one unless `Reviewers` lists its key as above.
  When **false**, legacy unsigned revocations load exactly as before and the entry's `RevokedBy` is null.
  No migration is needed.
- A revocation that does not count is read but revokes nothing: the entry keeps its status (pending or
  approved), and the store still loads. Once an entry is revoked, a later revocation record for it leaves the
  first one in place (before T-FIE-58 a second revocation record made the store refuse to load).

A revoked `SkillEntry` carries `RevokedBy`, `RevokerKey` and `RevocationSignature` (base64;
`RevocationSignatureBytes` decodes it), all null for an unsigned revocation.

**Library.** `SkillStore.Revoke(fingerprint, reason, signingKey, revokedBy)` writes a signed revocation. It
is refused, and nothing is written, when the record would not count under the store's rule (for example the
key is not a listed reviewer). `Revoke(fingerprint, reason)` writes an unsigned one and is refused when
`RequireSignedRevocations` is set.

**Command line.** `fieri skill revoke <fingerprint|name> --key <reviewer key file> --reviewers <keys.json>`
(or `--reviewers-root <dir>`) loads the private key (mode 600) and looks up its public key in the reviewers
file. If the key is not listed with the Reviewer role, the command prints the reason on stderr and
`{"fingerprint", "revoked": false, "error"}` on stdout, exits 1, and writes nothing. Otherwise it appends the
signed record with `revokedBy` set to the listed key id. `--key` without `--reviewers`/`--reviewers-root`, or
either of those without `--key`, is a usage error (exit 2). `revoke` prints the entry plus `name`,
`revokedBy`, `revokerKey` and `revocationSignature`. The CLI does not set `RequireSignedRevocations`; a
library caller chooses it. Tests: `tests/Fieri.Tests/SkillStoreSignedRevocationTests.cs`,
`tests/Fieri.Tests/CliSkillRevokeTests.cs`.

## The hash chain and head pinning (T-FIE-51)

The fold of the records decides each entry's status, so a record that silently disappears changes the
store's meaning: deleting a `revoked` line would bring a withdrawn skill back as approved. To make that
visible, the records form a **hash chain**.

**Opt-in, and old stores unchanged.** The chain has a trusted start only when it is asked for:
`SkillStore.HashChain` (false by default) turns it on, and every store the CLI opens (`fieri skill ...`) has it
on. A store with `HashChain` off writes its records exactly as before, and a store whose records carry no
`prev` reads exactly as before, with nothing to verify. Once any record carries `prev`, the store is chained:
every later append links too, whatever `HashChain` is set to, and every read checks the chain. Turning the
chain on for a store that already has older records starts it at the last of them: the first chained
record's `prev` is the hash of that line.

**Format.** Every chained record has a `prev` member: the SHA-256, in lower-case hex, of the UTF-8 bytes of the
record line before it, exactly as stored (without the newline). The first record's `prev` is
`SkillStore.GenesisHash`, 64 zeros. Blank lines are skipped and are not part of the chain. `prev` is set by
the store when it appends, under the same exclusive access that read the existing lines, so it always
names the head the new record was written after. `SkillStore.RecordHash(line)` computes the hash.

**Invalid-chain detection.** Every read (`List`, `Find`, `Matches`, the replay check, `Head`, every append)
walks the records and, from the first record that carries `prev`, checks each record's `prev` against the
hash of the record before it. A record that is removed, edited or moved anywhere but at the very end breaks the link of the record
after it, and the read fails with `the skill store hash chain is invalid at line N: ...`, so the
remaining records are not accepted. After the chain has started, a record without `prev` is refused the same way.
Records written before the chain started (a store from before T-FIE-51) are not checked; removing the record
right before the chain start still shows, because the first chained record names it. The CLI exits 1
with that message, and every match or replay check returns `false`.

**Head pinning.** The chain cannot show a change to the **last** record, or the loss of records at the end,
because nothing comes after them. The head covers that case. `SkillStore.Head()` is the hash of the last record line
(the genesis hash for an empty store), for an unchained store too. `SkillStore.ContainsHead(hash)` is true when the hash is the head
or the hash of any earlier record in the valid chain (or the genesis hash), that is, when the store is at
that pinned state or has only grown from it by appending. It is false for any other hash. Both throw
`SkillStoreException` when the chain is invalid.

```sh
fieri skill head --store skills.jsonl                    # {"store": ..., "head": "<64 hex>"}, exit 0
fieri skill head --expect <hash> --store skills.jsonl    # exit 0 only when the head is exactly <hash>
```

With `--expect`, the output adds `expected`, `matches` and `containsExpected` (`ContainsHead` of the
expected hash). When the head differs, the command prints `the store head is <head>, expected <hash>.`
on stderr and exits 1, even when the store only grew since the pin (`containsExpected: true`): the pin
is exact. A store with an invalid chain exits 1 with the chain error. Keep the pinned head somewhere the
store's writer cannot change, or it proves nothing.

**Concurrency.** `FileSkillStore` opens the file exclusively to append (`FileShare.None`) and shared-read
to read. On Linux, .NET turns these into `flock` locks. An open that finds the file locked by another
instance or process is retried for up to 30 seconds. Concurrent appends therefore take turns, and they form one
chain. `MemorySkillStore` appends under its own lock.

The chain is not a signature: someone who can write the file can rewrite every line and recompute every
`prev`. Only a head pinned outside the store catches that.

## Read-only MCP tools (T-FIE-47)

The optional MCP server (`src/Fieri.Mcp`) can read a skill store:

```sh
fieri mcp --policy policy.json --skill-store skills.jsonl [--reviewers keys.json]
```

`--skill-store <file>` names the store file (relative to the folder the server starts in). `--reviewers
<keys.json>` is optional, is accepted only together with `--skill-store`, and sets the file as
`SkillStore.Reviewers`, with the same format and checks as on the command line. Both are checked once at
startup: a malformed reviewers file, or a store that does not load (malformed, a symbolic link), prints the
reason on stderr and exits 1 before anything is served; `--reviewers` without `--skill-store` is a usage
error (exit 2). A store file that does not exist is an empty store and is not created. The store is read
again on every call, so records appended by `fieri skill` while the server runs are seen.

With `--skill-store` the server adds two **read-only** tools to `analyze`, `validate_plan` and `run_plan`.
They only read the store's records: nothing is added, approved, revoked or run, and the store file is not
written. There is no `add_skill`, `approve_skill`, `revoke_skill` or `run_skill` tool; approving a skill
stays a `fieri skill approve` step with an independent review (R-NOREG1). Without `--skill-store` the tool
list is unchanged.

- `list_skills` takes `{}` and returns `{"store": <full path>, "reviewers": true|false, "skills": [...]}`
  with the live (pending and approved) entries in the order they were added, like `skill list`.
- `check_skill` takes `{"name": "..."}`, a skill name or a fingerprint. A name matches the `name` label of a
  live entry (the latest added wins; `matches` counts them); a fingerprint matches any entry, also a revoked
  one. A found skill returns `{"found": true, "name", "matches", "skill": {...}}`. An unknown name returns
  `{"found": false, "name", "message": "No skill named '...' is in the store."}`, which is not an error.
  The `skill` object also carries `replayable` and `replayRefusal`: the replay check (`CanReplay`, then
  `ReplayRefusal`) under the startup `--policy`, with the start folder as the write base. It is a check only;
  nothing runs.

Each skill is shown as `name`, `title`, `version`, `fingerprint`, `status`, `capabilities`, `addedAt`,
`approvedAt` and `revokedAt`; with `--reviewers`, also `reusable` and `anchorRefusal` as in `skill list
--reviewers`. `name`, `title` and `version` are optional top-level string (or number) members of the stored
plan JSON, for example `{"name": "demo", "title": "Demo echo skill", "version": "1.2.0", "steps": [...]}`;
they are null when the plan has none. They are **labels only**: the plan codec ignores them and they are not
part of the fingerprint, so two plans that differ only in their labels have the same fingerprint, and the
first one added keeps its labels. A name is not an identity; the fingerprint is. Tests:
`tests/Fieri.Tests/McpSkillToolsTests.cs`.

## What this is not

- **Not a trust anchor by default.** Without `Reviewers`, the store proves that two *different* keys
  took part: one signed the run and one signed the review. It does not prove who holds those keys, so
  whoever holds two keys can approve. With `Reviewers` set, the list is the anchor, but Fieri does not
  write, extend or distribute it: who is listed, and as what, is the user's decision. Key distribution
  and trust decisions stay outside the runtime, as they do for [signed evidence](SIGNED-EVIDENCE.md).
- **Not tamper-proof storage.** Anyone with write access to the file can append lines. Re-verification
  rejects unsigned or self-signed approvals, but not a correctly signed approval made with two keys the
  writer controls. Revocations are signed only when written with a key (T-FIE-58); without
  `RequireSignedRevocations`, an unsigned revocation still counts.
- **Not a sandbox.** Reusing an approved skill does not make a plan safe to run. It only allows the
  plan to be offered to the normal checked executor (R-SEC1).
