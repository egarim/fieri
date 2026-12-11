# Signed evidence and independent reviews

A Fieri run can sign its evidence, a checker can sign evidence that was produced elsewhere after
checking it, and a second party can sign a review of that evidence with a different key. This
document is the contract for these commands and for the key files they use. Unsigned runs are
unchanged: `fieri run plan.json` prints exactly the same manifest as before and has no `signature`
member.

Two attestations are distinguished:

- **host-run** — a Fieri host ran the plan and signed the evidence it produced (`fieri run --sign`).
  Evidence signed before this distinction existed carries no `attestation` field and is treated as
  host-run.
- **host-checked** — the host did **not** run anything. It took unsigned evidence made elsewhere,
  checked it (schema, plan hash and output hashes, below) and signed what it checked
  (`fieri sign`). The signature says only that those checks passed; it is not evidence that the plan
  ran on this host.

## Key files

- A key file is an Ed25519 private key. It must have Unix mode **600** (owner read and write only).
  A file with any group or other permission bits is refused with a diagnostic that names mode 600,
  and the plan does not run.
- Accepted contents:
  - the raw 32-byte Ed25519 seed (exactly 32 bytes; what `fieri key new` writes, T-FIE-48),
  - base64 of the 32-byte Ed25519 seed (the canonical form used by the tests),
  - 64 hexadecimal characters of the same seed,
  - a PKCS#8 Ed25519 private key, either PEM (`-----BEGIN PRIVATE KEY-----`) or the same DER bytes
    in base64. This is the format produced by common Ed25519 tools.
- Fieri never copies or distributes keys, and never prints private key material in any output, log,
  error or file. The only command that creates a key is `fieri key new` (below), which writes a new
  mode-600 file and prints the public key alone. Distributing keys and listing them as trusted
  happen outside Fieri.
- Signing and verification use only .NET built-in cryptography (SHA-512 and managed arithmetic) and
  implement Ed25519 as specified by RFC 8032. No external package is added.

On Windows there are no POSIX permission bits, so the mode check is skipped there; the mode-600
requirement applies on Unix platforms.

## `fieri run --sign <keyfile> <plan.json>`

The run behaves exactly like an unsigned run, then adds a top-level `signer` public key and a
top-level `signature` object to the manifest it prints (and to the manifest written at the plan's
`evidence` path, if it declares one):

```json
{
  "schemaVersion": "1.0",
  "...": "the usual evidence fields",
  "signer": "<base64 of the 32-byte public key>",
  "signature": {
    "algorithm": "Ed25519",
    "publicKey": "<base64 of the 32-byte public key>",
    "signature": "<base64 of the 64-byte Ed25519 signature>"
  }
}
```

The signed bytes are the **canonical JSON of every other evidence field** (including `signer`):
object members sorted lexicographically by name with the ordinal comparer, arrays in order, no
insignificant whitespace, and strings escaped only where JSON requires it (so `+`, `/` and
printable non-ASCII text stay literal). The `signature` member itself is excluded. Because the
entire manifest is covered, changing any signed value — `planHash`, `commit`, step results, and so
on — invalidates it. Because `signer` is signed and must equal `signature.publicKey`, replacing the
whole signature object with another key's self-consistent signature is also refused.

The key is loaded and its permissions checked before the plan is read, so an unsafe key file cannot
cause a step to run.

## `fieri sign <evidence.json> --key <keyfile> [--out <signed.json>]`

T-FIE-31: this signs evidence that was **produced elsewhere** after checking it. It never runs a
plan step, a capability or any untrusted C#. The only access to the plan is reading the file named
by the evidence's `plan` field to recompute its fingerprint.

The key is loaded (and its mode-600 requirement enforced) before the evidence is read, so an unsafe
key file cannot sign anything. The command then checks, in this order:

1. **Not already signed.** Evidence that already carries a verifying `signature` is refused as
   `already signed`. Evidence that carries a signature that no longer verifies is refused because it
   was altered after signing. Either way no output is written.
2. **Schema.** The evidence must validate against `docs/evidence-schema.json`: the required
   `schemaVersion` and `steps`, and every required step field. A missing or wrongly typed field is
   refused with the schema error that names it. The check uses only the schema embedded in
   Fieri.Core at build time (a byte-for-byte copy of `docs/evidence-schema.json` from the Fieri
   source). A `docs/evidence-schema.json` in the working folder or any parent folder is ignored,
   so the folder being checked cannot loosen the check, and there is no option or environment
   variable to pick another schema file.
3. **Plan hash.** The recorded `planHash` must equal the fingerprint recomputed from the plan named
   by the evidence's `plan` field, resolved inside the working directory. This is the same check
   `verify-evidence` makes.
4. **Output hashes.** If the evidence lists output files, each listed file must still hash to the
   recorded value. The optional top-level `outputs` array is:

   ```json
   "outputs": [
     { "path": "build/app.dll", "sha256": "<64 lowercase hex characters>" }
   ]
   ```

   Each `path` is relative to the working directory, like `plan`. A missing file, a file that
   resolves outside the working directory, or a SHA-256 that differs from the recorded value is
   refused as `output hash mismatch`. When the evidence lists no outputs there is nothing to check
   here; output hashes are checked against listed output files when present.

After every check passes, the command adds `"attestation": "host-checked"` and
`"signerRole": "checker"` to the evidence, signs the canonical JSON of all other fields with the
given key (the same Ed25519 signature and canonicalization as `run --sign`), and writes the signed
evidence. The signed payload never records `host-run`: this host did not run the plan. The output
goes to the `--out` path, or next to the input as `<name>.signed.json` when `--out` is omitted. The
write uses the same symlink-refusing sequence as run evidence. On any refusal the command exits `1`,
prints the reason on stderr, and writes no output file.

**What the signature asserts.** Exactly the three checks above and nothing else: the evidence
matched the published schema built into Fieri.Core, its plan hash matched the plan it names, and every listed output hash
matched the file on disk. The signed bytes record `"attestation": "host-checked"` and
`"signerRole": "checker"`; the sign command records and checks **no signing policy**. The signature
asserts those checks and nothing run: it does **not** assert that the plan ran on this host, that
the plan's effects were observed, or that the evidence is true beyond those checks.

## `fieri verify-evidence <signed-evidence.json>`

Verification needs only the public key carried by the evidence. It checks, in this order:

1. The evidence has a `signature` object.
2. The recorded `commit` matches the current checkout's commit. A difference is reported as
   `environment mismatch`.
3. The Ed25519 signature verifies over the canonical JSON of the other fields. A mismatch is
   reported as `signature mismatch`.
4. The recorded `planHash` equals the fingerprint recomputed from the plan named by the evidence's
   `plan` field, resolved inside the working directory. A difference is reported as
   `plan fingerprint mismatch`.

The `attestation` field is part of the signed bytes. On success it exits `0` and prints the
attestation kind next to the other confirmations:

```text
fieri: signature OK
fieri: attestation: host-checked
fieri: plan fingerprint OK
```

Evidence with no `attestation` field (the legacy `run --sign` path) is reported as `host-run`. A
present `attestation` must be a non-empty string equal to `host-run` or `host-checked`; any other
value (a number, an empty string or `null`) is refused with a reason naming the malformed
attestation, so bad evidence fails closed instead of being reported as `host-run`. With
`--require host-run` the command refuses evidence whose attestation is `host-checked`, exits `1` and
states why (`attestation required host-run: this evidence is host-checked; the host checked evidence
made elsewhere and did not run the plan.`). This lets a caller who needs a run on this host reject a
signature that only records checks. `--require` accepts only `host-run`; any other value is a usage
error.

On any failure it exits `1`, prints a diagnostic on stderr, and prints no `OK` confirmation. The
evidence is never re-signed or modified.

## `fieri review <signed-evidence.json> --key <reviewer.key>`

A reviewer signs an attestation of the signed evidence with a key that is different from the run's
signing key. The evidence's own signature is verified first, and the reviewer key must also have
mode 600.

The review is written next to the evidence, with the `.json` suffix replaced by `.review.json`:

```text
signed.json  ->  signed.review.json
```

The review file contains the evidence identity (path, plan hash, commit and signature), the
reviewer's public key, and a `signature` object over the canonical JSON of the review's other
fields (same canonicalization rules as evidence):

```json
{
  "schemaVersion": "1.0",
  "kind": "review",
  "evidence": "signed.json",
  "evidencePlanHash": "<planHash of the reviewed evidence>",
  "evidenceCommit": "<commit of the reviewed evidence>",
  "evidenceSignature": "<base64 signature of the reviewed evidence>",
  "reviewerPublicKey": "<base64 of the reviewer's public key>",
  "signature": {
    "algorithm": "Ed25519",
    "publicKey": "<base64 of the reviewer's public key>",
    "signature": "<base64 of the review signature>"
  }
}
```

The review file is written with the same symlink-refusing safe write used for evidence: the content
goes to a new temporary file that is renamed over the target, and a symbolic link already present
at `<name>.review.json` is refused rather than followed, leaving its target untouched.

If the reviewer key is the same key that signed the evidence, the command exits `1`, prints
`self-review refused`, and does not create or modify any review file.

## `fieri verify-review <review.json> --evidence <e.json> [--reviewers keys.json | --reviewers-root dir]`

T-FIE-49: checks a review that `fieri review` wrote against the signed evidence it reviews, without a skill
store. The options may come before or after the review path. The check is `ReviewVerification.Verify`
in Fieri.Core, which takes the two JSON objects and an optional key list; the command only reads files and
prints the result. It runs, in this order:

1. **Evidence signature.** The evidence must verify as in `verify-evidence` (`evidence signature mismatch`
   otherwise). The commit and plan fingerprint are **not** compared with a checkout or plan file here; use
   `verify-evidence` for that.
2. **Review signature.** The review must have `"kind": "review"`, an Ed25519 `signature` whose public key
   equals `reviewerPublicKey`, and that signature must cover the canonical JSON of every other review
   member (`review signature mismatch` otherwise).
3. **Evidence binding.** The review's `evidenceSignature`, `evidencePlanHash` and `evidenceCommit` must
   equal the evidence's signature, `planHash` and `commit` (`evidence mismatch` otherwise). The review's
   `evidence` path is informational and is not compared.
4. **No self-review.** A review signed by the key that signed the evidence is refused as
   `self-review refused`.
5. **Reviewers file (optional).** With `--reviewers keys.json` (a trusted-keys file, as for
   `fieri skill --reviewers`), the review key must be listed with the `reviewer` role
   (`unlisted reviewer` otherwise), the evidence key must be listed so that its owner is known, and the
   two owners must differ (compared case-insensitively; the same owner is `self-review refused`). On
   success the listed reviewer and evidence key are printed. `--reviewers-root dir` (T-FIE-56; not
   together with `--reviewers`) takes the reviewers from a signed `fieri-reviewers/1` envelope instead
   (see "Signed reviewers file" below); a tampered, wrong-root or expired envelope is refused with
   `fieri: reviewers root refused: <reason>` on stderr and exit `2`, before the review or evidence is
   read and with no file written:

   ```text
   fieri: evidence signature OK
   fieri: review signature OK
   fieri: review matches the evidence
   fieri: reviewed by listed reviewer 'bo-review' (owner: Bo) for evidence key 'ana-run' (owner: Ana)
   ```

Exit codes: `0` when the review verifies; `1` when it is refused, with `fieri: review refused: <reason>` on
stderr and nothing on stdout; `2` for missing or invalid arguments (no review file, no `--evidence`, an
unknown option) or an input or reviewers file that cannot be read or is not valid JSON, with the usage or
the error on stderr.

Verification does not store reviews. It writes no file, keeps no record of the review, evidence or keys,
and approves nothing: approving a skill stays with `fieri skill approve`. It never creates or signs a
review.

## What this does and does not prove

A valid signature shows that the holder of the corresponding private key produced the evidence (or
the review) and that the signed bytes have not changed since. It does not, by itself, establish who
should be trusted: verification uses the public key embedded in the file, and there is no key
registry or trust anchor in the runtime. A review is an attestation that a second key signed the
evidence identity above; it is not authentication of a person, and it does not approve the run.
Deciding which keys to trust remains with the caller.

## Known keys: `fieri verify-evidence --trusted-keys <keys.json> <signed-evidence.json>`

T-FIE-28 adds a local trust anchor that the caller supplies. With `--trusted-keys` (before or
after the evidence path), evidence is accepted only when its Ed25519 signature verifies **and** the
key that signed it is listed in the trusted-keys file. Without the option, `verify-evidence` behaves
exactly as described above.

The trusted-keys file is JSON, either an object with a `keys` array or the array itself. Each entry
names a registered computer by key id, its base64 32-byte Ed25519 public key, and the owner's name:

```json
{
  "keys": [
    { "keyId": "alpha", "publicKey": "<base64 of the 32-byte public key>", "owner": "Ada Lovelace" }
  ]
}
```

The file holds public keys only. Fieri reads it and never writes, extends or distributes it, and the
runtime cannot add its own key to it; deciding which computers are listed stays with the user.

The list is loaded before the evidence is read. Each of these refuses with exit `1`, a plain reason
on stderr (`trusted keys refused: ...`), and no evidence is accepted:

- the file does not exist (`was not found`),
- the file is not valid JSON (`is not valid JSON`),
- it is not an array or an object with a `keys` array, or it lists no keys,
- an entry has no `keyId` or `owner`, or its `publicKey` is not a base64 32-byte Ed25519 key,
- a key id or a public key is listed twice.

One bad entry refuses the whole list, so a partly valid file never accepts evidence.

With a valid list the checks of the plain command run in the same order, and the signer check runs
right after the signature check:

- Evidence altered after signing (one byte is enough) is refused as `signature mismatch: the Ed25519
  signature does not verify ...`, and no key is named as the signer.
- Evidence whose signature verifies but whose key is not listed is refused as
  `unknown key: no listed key in '<keys.json>' matches the key that signed the evidence.`, and no
  key is named as the signer.

On success it exits `0` and names the listed key and its owner:

```text
fieri: signature OK
fieri: signed by known key 'alpha' (owner: Ada Lovelace)
fieri: plan fingerprint OK
```

## `fieri public-key <keyfile>`

Prints the base64 32-byte Ed25519 public key of a private key file, and nothing else, so it can be
copied into a trusted-keys file. The key file must meet the same rules as for `--sign` (mode 600,
same accepted formats). The seed is held only in memory and is never printed. A missing key file
(`was not found`) or a file that holds no supported key (`is not a supported Ed25519 private key`)
is refused with exit `1`, a reason on stderr and nothing on stdout.

With `--trusted-keys`, the limitation in the previous section is narrowed: a wholly re-signed file
is still internally valid, but it is refused unless the key that re-signed it is one the user listed.
A listed key shows which registered computer signed; it still does not approve the run.

## `fieri key new <file>` and `fieri key entry <file>` (T-FIE-48)

```sh
fieri key new dev.key
fieri key entry dev.key --key-id dev-1 --owner ana --role reviewer
```

`fieri key new <file>` creates a private key:

- 32 random bytes from the operating system's cryptographic random generator
  (`RandomNumberGenerator`) are the Ed25519 seed. They are written raw, so the file is exactly
  32 bytes long.
- The file is created new with mode **600** (owner read and write only; the mode is set when the
  file is created, then set to exactly 600 so the umask cannot leave it different). On Windows there
  are no permission bits, as for every key file.
- A path that already exists is refused: a file, a directory or a symbolic link (the link is not
  followed and its target is not created). The command exits `1` with `already exists` on stderr,
  prints nothing on stdout, and the existing file's bytes are unchanged.
- On success stdout is **one line: the base64 public key**, the same line `fieri public-key` prints
  for that file. The seed is never printed, logged or returned; it is cleared from memory after use.

`fieri key entry <file> --key-id <id> --owner <name> [--role <role>]` prints the trusted-keys entry for
an existing key file (mode 600, any accepted format):

```text
[{"keyId":"dev-1","publicKey":"<base64 32 bytes>","owner":"ana","roles":["reviewer"]}]
```

- The line is a one-element JSON array, so it is itself a valid trusted-keys file, and its element
  is the entry to add to an existing `"keys"` list. It holds the **public half only**.
- `--role` is `runner` or `reviewer` and may be given twice for both. Without `--role` the entry has
  no `roles` member, which `TrustedKeys` reads as runner only. An unknown role, or a missing
  `--key-id` or `--owner`, is a usage error (exit `2`, nothing on stdout).
- The printed line is checked with the same `TrustedKeys` parser that will later read it.
- It **writes no file**. Fieri does not add the key to any trusted-keys or reviewers file: deciding
  that a key is trusted stays a person's step (R-NOREG1).

## Signed reviewers file: `fieri-reviewers/1` and `fieri key sign-reviewers` (T-FIE-56)

A reviewers file can be signed by a **root key**, so a changed list is detected rather than trusted.
The signed form lives in a *reviewers root* directory named by `--reviewers-root` (on `fieri skill
approve|list|reviewers` and `fieri verify-review`):

```text
<dir>/root.pub                 the pinned root public key: one line, base64 Ed25519 (32 bytes)
<dir>/reviewers.signed.json    the fieri-reviewers/1 envelope
```

The envelope:

```json
{
  "format": "fieri-reviewers/1",
  "root": "sha256:<lower-case hex SHA-256 of the root public key>",
  "issuedAt": "2026-12-11T10:00:00Z",
  "expires": "2027-12-11T00:00:00Z",
  "reviewers": [ {"keyId": "bo-review", "publicKey": "<base64>", "owner": "Bo", "roles": ["reviewer"]} ],
  "signature": {"algorithm": "Ed25519", "publicKey": "<root public key, base64>", "signature": "<base64>"}
}
```

`reviewers` is a trusted-keys list in the usual format (with roles). The signature covers the
canonical JSON (`CanonicalJson`) of every member except `signature`, so the list, the root claim and both
times are all signed.

### `fieri key sign-reviewers <keys.json> --key <root key file> --root <dir> --expires <time>`

```sh
fieri key new root-signing-key
fieri key sign-reviewers reviewers.json --key root-signing-key --root reviewers-root --expires 2027-12-11T00:00:00Z
```

- `keys.json` is checked with the `TrustedKeys` parser first; a bad file is refused (exit `1`).
- `--key` is a mode-600 private key file, as for `--sign`. It is the root key and is never printed.
- `--expires` must be an ISO-8601 time in the future (otherwise exit `2`, nothing written); `issuedAt` is
  the current UTC time.
- The command creates `<dir>` if needed, writes `root.pub` **only when the root has none**, and writes
  `reviewers.signed.json` (through a temporary file, then a rename). When `root.pub` already pins a
  different key the command is refused (exit `1`) and neither file changes: a root is never re-pinned.
- On success stdout is one JSON line: `format`, `root`, `reviewersRoot`, `envelope`, `issuedAt`,
  `expires` and the number of `reviewers`.

Signing a reviewers file is the user's act with their own root key. Fieri never signs one by itself,
and the command approves nothing (R-NOREG1).

### Loading: `ReviewerRegistry.FromRoot(dir)`

Loading reads `root.pub` and the envelope and refuses, with `ReviewerRegistryException`, in this order:

1. a missing root directory, `root.pub` or envelope, or one that is not valid (a `root.pub` that is not a
   32-byte key, an envelope that is not a JSON object or whose `format` is not `fieri-reviewers/1`);
2. **wrong root**: the `root` claim is not the SHA-256 of the pinned key, or the envelope is signed by
   another key;
3. **tampered**: the signature does not verify with the pinned key (a single changed byte anywhere in
   the signed members is enough);
4. **expired**: the current time is at or after `expires` (or before `issuedAt`);
5. a `reviewers` list that the `TrustedKeys` parser refuses.

**Refusal before write.** Loading only reads; it never rewrites, repairs or re-pins a file. Every command
that takes `--reviewers-root` loads the root before it opens a store or reads the review and evidence, so
a refused root writes nothing: no approval record, no new store file, no file under the root. `skill`
commands exit `1` with `reviewers root refused: <reason>`; `verify-review` exits `2`, like a bad
`--reviewers` file.

The pin is `root.pub`: whoever can replace both `root.pub` and the envelope can still substitute a list,
so keep the reviewers root where only its owner can write, as for any trusted-keys file.
