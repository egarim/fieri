# Signed evidence and independent reviews

A Fieri run can sign its evidence, and a second party can sign a review of that evidence with a
different key. This document is the contract for the three commands and for the key files they use.
Unsigned runs are unchanged: `fieri run plan.json` prints exactly the same manifest as before and
has no `signature` member.

## Key files

- A key file is an Ed25519 private key. It must have Unix mode **600** (owner read and write only).
  A file with any group or other permission bits is refused with a diagnostic that names mode 600,
  and the plan does not run.
- Accepted contents:
  - base64 of the 32-byte Ed25519 seed (the canonical form used by the tests),
  - 64 hexadecimal characters of the same seed,
  - a PKCS#8 Ed25519 private key, either PEM (`-----BEGIN PRIVATE KEY-----`) or the same DER bytes
    in base64. This is the format produced by common Ed25519 tools.
- Fieri never generates, copies or distributes keys, and never prints private key material in any
  output, log, error or file. Key creation and distribution happen outside Fieri.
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

On success it exits `0` and prints:

```text
fieri: signature OK
fieri: plan fingerprint OK
```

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

## What this does and does not prove

A valid signature shows that the holder of the corresponding private key produced the evidence (or
the review) and that the signed bytes have not changed since. It does not, by itself, establish who
should be trusted: verification uses the public key embedded in the file, and there is no key
registry or trust anchor in the runtime. A review is an attestation that a second key signed the
evidence identity above; it is not authentication of a person, and it does not approve the run.
Deciding which keys to trust remains with the caller.
