# Running an approved C# skill (T-FIE-39)

`ScriptSkillRunner` in `src/Fieri.Compiler/ScriptSkill.cs` runs a C# skill, but only when **every** check
below passes. Any failed check refuses the run before anything is compiled or a process is started.

**Opt-in, off by default.** A runner with default options (`ScriptSkillOptions.Enabled = false`) refuses
every run with `ScriptSkillOutcome.Disabled` and starts nothing. No command, plan, capability, CLI verb or
MCP tool uses the runner. Turning it on is a caller's explicit choice in code.

**bwrap only, no unsandboxed fallback.** A skill runs only inside bubblewrap (bwrap) on Linux. If the host
is not Linux, or `bwrap`, `prlimit` or `dotnet` cannot be found, or the work root is not usable, the run is
refused with `SandboxUnavailable`. It is never run as a plain process, never through MXC or another
launcher, and never in the host process.

> R-SEC1: the bwrap sandbox has **not** been verified independently (see the T-FIE-32 entry in
> `docs/IMPLEMENTATION-STATUS.md`). Keep the runner disabled in real use until that review has been done.
> The tests for this feature use a counting stand-in for the process starter. They prove the refusals and
> the bwrap argument list, but they do not run a real sandbox.

## What a skill is

A `ScriptSkill(Name, Author, Source, InputSchema)` is a C# program written with top-level statements. It
reads its input as JSON from standard input and writes its result to standard output. `System`,
`System.IO`, `System.Linq`, `System.Collections.Generic`, `System.Text.Json` and `System.Text.Json.Nodes`
are imported for it. The only references are the shared framework's assemblies.

## The checks, in order

1. **Enabled.** `ScriptSkillOptions.Enabled` must be true. Otherwise the result is `Disabled`.
2. **Trust anchor.** `ScriptSkillOptions.TrustAnchor` must be set. Otherwise the result is `NoTrustAnchor`,
   with a reason that names the missing trust anchor. The anchor is a `TrustedKeys` list (the same format as
   `--trusted-keys` and the skill store's `Reviewers`, T-FIE-28/T-FIE-37). Only a key listed with the
   `reviewer` role can approve a skill. Without an anchor, no approval can be verified, so nothing runs.
3. **Approval record.** The caller passes the approval record text with the skill. `ScriptSkillApproval.Sign`
   writes the record, and `ScriptSkillApproval.Verify` checks it. If any of the following fails, the result
   is `VerificationFailed`:
   - The record is canonical JSON: members sorted, no whitespace, minimal escaping. It holds `kind`
     (`script-skill-approval`), `version` (1), `skill`, `author`, `sourceSha256` (SHA-256 of the UTF-8
     source), `inputSchemaSha256` (SHA-256 of the canonical schema JSON), `reviewerPublicKey` and a
     `signature` object (`algorithm`, `publicKey`, `signature`).
   - Only the exact text that was signed is accepted. The record is parsed, written again in canonical form,
     and compared byte for byte, and every base64 value must be in canonical base64. As a result, a change
     to any single byte is refused, including bytes that change no value.
   - The Ed25519 signature must cover the canonical form of every member except `signature`, and it must be
     made by `reviewerPublicKey`.
   - The signing key must be listed in the trust anchor with the Reviewer role. A key that is not listed, or
     that is listed only as a runner, is refused.
   - The reviewer's owner must differ from the skill's `Author` (R-NOREG1: no skill approves itself).
   - The record must name this skill's name, author, source hash and input schema hash. A changed source or
     schema needs a new approval.
4. **Input schema.** The input must match the skill's `InputSchema`. Otherwise the result is
   `InputRejected`, and the reason gives the JSON path, for example a missing required field or a field of
   the wrong type. The schema's root must be `"type": "object"`. The supported keywords are `type` (object,
   array, string, number, integer, boolean, null, or an array of these), `properties`, `required`,
   `additionalProperties` (true or false), `items`, `enum`, `title` and `description`. Any other keyword makes
   the check fail closed, so a constraint is never silently ignored.
5. **Sandbox.** The host must be Linux, `bwrap` and `dotnet` must be found on PATH (or set with
   `DotnetPath`), and `prlimit` must be found (or set with `PrlimitPath`) under a read-only system path. The
   `WorkRoot` must be a dedicated existing directory: not `/`, not a system path, and not a home directory
   (`BwrapPolicy.CheckWritableRoot`).

## How the skill runs

1. A fresh directory `run-<id>` is created under `WorkRoot`. Roslyn compiles the source to
   `fieri-skill-<hash>.dll` and writes a `runtimeconfig.json` next to it. The assembly is only written to
   disk. It is **never loaded into the host process**. The tests check that
   `AppDomain.CurrentDomain.GetAssemblies()` holds no skill assembly after a run or a refusal. If the source
   does not compile, the result is `CompileFailed` and nothing starts.
2. The bwrap argument list comes from Fieri.Core's `BwrapPolicy.ToArguments`, the same policy as the
   T-FIE-32 worker sandbox. It uses `--unshare-all --unshare-net`, `--clearenv`, read-only system paths,
   and the run directory as the only writable bind. `prlimit` applies the process and memory limits
   (`Limits`). After `--`, the command is `dotnet fieri-skill-<hash>.dll`. The runner checks again that the
   options contain `--unshare-net` and do not contain `--share-net`, and it refuses otherwise. If `dotnet`
   is not under a system path, its directory is bound read-only. As for the worker, a home directory is
   refused.
3. The input is written to the skill's standard input as canonical JSON. The run is killed with its process
   tree after `Timeout` (30 seconds by default). The result holds the exit code, standard output and
   standard error. The run directory is deleted afterwards.

## Limits

- The bwrap sandbox itself is not independently verified (R-SEC1). This feature is off by default until it is.
- Approval covers one exact source and schema. Any change needs a new reviewer signature.
- Revoking an approval works by removing the reviewer's key from the trust anchor, or by not passing the
  record. There is no separate revocation list for script skills.
- The skill gets no network, and it can write only in its own run directory.
