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
