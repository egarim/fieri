# Fieri

An agent hands Fieri a plan of steps instead of running shell commands; Fieri checks every step against what it may do before anything runs, runs it, and returns evidence.

**From intention to actuality.** Fieri is an early research runtime for turning structured intentions into analyzable, executable and eventually independently verifiable programs. It is designed to sit underneath AI agents and is independent of any particular LLM, terminal or agent framework.

Created by Jose Manuel Ojeda (Joche Ojeda), [egarim](https://github.com/egarim), creator and principal architect. Contributions made with AI assistance must be accurately attributed.

## Why

An agent that runs shell commands directly has already acted by the time anyone sees what it intended: the command is the plan, and the only record is whatever the shell happened to print. Fieri turns that around. The agent writes down a plan of steps, naming each capability and its arguments. Fieri validates the whole plan and authorizes every step against the capabilities and effects it is allowed to use *before* the first step runs. Only then does it execute the steps, in order, and return structured evidence of what happened: what ran, what did not, exit codes, and errors.

The result is a small, deterministic seam between an agent's intention and the machine: bounded input, explicit permission, and a record that other tools can check. This is a prototype, not a production runtime.

## A worked example

The plan is [`examples/echo.json`](examples/echo.json):

```json
{"steps":[{"id":"one","capability":"echo","arguments":{"message":"From intention to actuality"}}]}
```

From the repository root, run:

```sh
dotnet run --project src/Fieri.Cli -- run examples/echo.json
```

The command exits `0`. This is the output of a real run, not an illustration:

```json
{
  "schemaVersion": "1.0",
  "executor": "Fieri.Core.PlanExecutor",
  "plan": "examples/echo.json",
  "commit": "52851f41ba20c8eb88f33989f41b676eb013d072",
  "planHash": "8e69420e98a7d0c7d07907f8ec64e70b12b2dd227f39e9f1cf6f633acb85276a",
  "status": "Completed",
  "succeeded": true,
  "error": null,
  "capabilities": [
    {
      "name": "echo",
      "version": null,
      "effect": "none",
      "inputSchema": {
        "message": "string"
      },
      "outputSchema": {
        "message": "string"
      }
    }
  ],
  "steps": [
    {
      "name": "one",
      "capability": "echo",
      "command": null,
      "argv": null,
      "result": "passed",
      "exitCode": null,
      "error": null
    }
  ]
}
```

The manifest is printed to stdout and is the same shape recorded in [`docs/run-evidence.json`](docs/run-evidence.json) and described by [`docs/evidence-schema.json`](docs/evidence-schema.json). The `planHash` is the fingerprint of the plan that ran, so a reader can tell whether the evidence belongs to the plan in front of them.

## A refused plan

[`examples/deny-effects.json`](examples/deny-effects.json) declares three steps: a harmless greeting, a step that writes `../outside.txt`, and a step that asks for the network. Fieri checks the whole plan before anything executes, so the later violations stop the first step from running too. The command exits `1` and prints:

```text
fieri: Refused: step 'escape' (echo) writes '../outside.txt' outside its allowed root '/Users/joche/vivarium-code/vivarium-nuvos/fieri/examples/out'.
```

No step ran — not even `greet`, the first one. A plan with an unknown capability is refused the same way, before execution, with a nonzero exit code.

## What works today, and what does not

What works today:

- JSON plans are parsed with bounded depth and step count, fingerprinted, and checked for duplicate or missing IDs.
- Registered capabilities are authorized before any step runs; unknown or denied capabilities fail closed.
- Execution supports cooperative cancellation, stops after a failed capability, and returns structured evidence.
- The CLI can run the trusted `echo` example and compile-check a C# script with Roslyn diagnostics. The script is never executed.
- A preliminary postcondition API, candidate-memory contract, identity optimizer and deliberately disabled script-worker boundary exist as extension points.
- A self-check plan runs restore, build and test through the same checked executor (see below).
- `Fieri.Process.Run` also allows `npm test`, `node --test <files>` and `python3 -m unittest <modules>`, but only in a repository the owner lists in the policy's `trustedRepositories`. Each request becomes an argument array with no shell and no inline code, anything else is refused with a stable code, and the evidence lists each test's name and outcome from TAP or unittest output (T-FIE-29, see [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)). Since T-FIE-33 `fieri run --policy` and the MCP `run_plan` tool use the folder Fieri starts in as that work tree, only when the policy lists exactly that folder; otherwise, or with no policy, such a plan is refused before any step runs.
- `Fieri.Code.Apply` (Write effect, T-FIE-34) applies an already-approved patch on a new local `agent/change-*` branch with one local commit, git hooks off. It never pushes, fetches or touches a remote or `main`, and it does not approve, generate or score patches. It runs only when the `--policy` lists it and has a write root containing the repository (see below).
- An optional MCP stdio server (`src/Fieri.Mcp`) exposes `analyze`, `validate_plan` and `run_plan` over JSON-RPC 2.0, limited by the `--policy` given at startup, and with `--skill-store` (optionally `--reviewers`) the read-only `list_skills` and `check_skill` (see below).
- An optional worker process (`fieri worker --token <token>`) speaks length-framed JSON over stdin/stdout with a 4-byte little-endian length prefix, a 1 MiB message size limit and a per-session token. It is disabled by default and no other command starts it (see below).
- `fieri skill add|approve|revoke|list|reviewers|head` (`add <plan.json>`, `approve <fingerprint> --evidence <signed-evidence.json> --review <review.json> [--reviewers keys.json]`, `revoke <fingerprint> [--reason text]`, `list [--reviewers keys.json]`, `reviewers <keys.json>`, `head [--expect hash]`, each but `reviewers` with an optional `--store store.jsonl`) keeps durable approved memory in an append-only file. It is a store of approved plans, not a sandbox or worker entry point: it never starts a worker or runs C#. A candidate plan is approved only by a fieri review signed by a key different from the run's key; with `--reviewers keys.json`, only a listed reviewer of a different owner approves (T-FIE-37/38). Revocation is by fingerprint, and reuse is checked against the approved plan hash and the current policy (see below).
- `fieri bench` times three fixed cases (a 10-step echo plan, the self-check plan, and 10 direct `echo` processes) and prints JSON with the median and p95 in ms and the commit, SDK, OS, architecture and machine. See [performance](docs/PERFORMANCE.md). It measures only those cases. `fieri bench --direct` (T-FIE-57) also runs the self-check plan's commands (`dotnet restore`, `build`, `test`) directly, without Fieri, and adds an `overhead` object with each command's argv and exit code and the direct timings. Since T-FIE-61 the timed runs are alternating pairs: the plan through Fieri and the same commands directly, Fieri first in one pair and direct first in the next, with the same TRX logger on `dotnet test` on both sides. `overhead.paired` holds the per-pair samples, the medians, `diffMin` and `diffMax` of the per-pair differences (Fieri minus direct), `noiseMs` (their median absolute deviation) and a verdict: `too-few-samples` (under 3 pairs), `within-noise` (the median difference is at most 2 × `noiseMs`), `overhead` or `faster`. Only `overhead.paired` is the overhead measurement; the T-FIE-57 keys stay for compatibility, and their `overheadMs` is not paired (the separate `self-check` case's median minus the direct median).
- `fieri bench-summary run.json...` (T-FIE-62) reads saved paired `bench --direct` JSON files, groups the runs by `sdk`, `os`, `arch` and `machine`, pools each group's per-pair differences and prints one verdict line per group (`too-few-samples`, `within-noise`, `overhead` or `faster`, by the same rule), then an overall verdict, the groups' common verdict or `mixed` when they disagree, and a `scope:` line, `single-machine` or `multi-machine`. It is read-only: it runs no benchmark, starts no process and uses no network. A malformed or non-paired file exits 2 with a diagnostic. See [performance](docs/PERFORMANCE.md).
- An opt-in, **unreviewed** Linux bwrap (bubblewrap) worker sandbox, `WorkerIsolation=bwrap` (T-FIE-32). It is off by default and has no fallback: a non-Linux host or a missing `bwrap` or `prlimit` refuses the run. Running work in it is reachable from code only (`IsolatedWorkerStarter`): no CLI command or MCP tool runs a plan, a skill or C# inside it. The one CLI contact is `fieri worker-call --worker-isolation bwrap`, a diagnostic that starts the sandboxed worker and sends it a single trusted `echo` request (see below); `fieri run`, the skill commands and the MCP server never use the sandbox.
- An opt-in, **unreviewed** macOS Seatbelt worker sandbox, `WorkerIsolation=seatbelt` (T-FIE-59), described in [the macOS worker sandbox](docs/MACOS-WORKER-SANDBOX.md). It is off by default, runs only a trusted worker under `sandbox-exec` with a deny-by-default profile, and refuses with no fallback on any host that is not macOS. Its only CLI contact is the `fieri worker-call --worker-isolation seatbelt` diagnostic. No live Seatbelt test has run on macOS, so it is not evidence of isolation (R-SEC1).
- An opt-in, **unreviewed** Windows Job Object worker mode, `WorkerIsolation=jobobject` (T-FIE-42), described in [Windows worker limits](docs/WINDOWS-WORKER-LIMITS.md). It is off by default, sets process-count, memory and kill-on-close limits on the worker and refuses with no fallback on any host that is not Windows. These are limits, not a sandbox: it does not restrict the file system, the network or the user's rights. Its only CLI contact is the `fieri worker-call --worker-isolation jobobject` diagnostic, and its live tests have not run on Windows, so it is not evidence of isolation (R-SEC1).
- An opt-in, **unreviewed** Windows AppContainer worker mode, `WorkerIsolation=appcontainer` (T-FIE-72, part 1), approved by the owner on 2026-12-15 and recorded in [the AppContainer handover](docs/HANDOVER-APPCONTAINER-1.md). It is off by default and runs only a trusted worker: each start creates a fresh AppContainer profile with no capabilities, grants it the worker root only, puts the worker in a Job Object with the policy's limits, and deletes the profile when the worker is disposed. Off Windows, or when a native step fails, it returns a named `WorkerIsolation=appcontainer refused` message with no fallback to a plain process, bwrap, Seatbelt, MXC or a Job Object alone. Its only CLI contact is the `fieri worker-call --isolation appcontainer` diagnostic. Its escape tests (T-FIE-73: outside-root writes, user-profile reads, loopback TCP and cleanup, described in [the Windows AppContainer worker sandbox](docs/WINDOWS-WORKER-SANDBOX.md)) are Windows-only and have not run on Windows, so they are unverified. It has not been reviewed, so it is not evidence of OS-enforced isolation, and arbitrary or untrusted C# never runs in it (R-SEC1).
- An opt-in, **unreviewed** C# skill runner, `ScriptSkillRunner` (T-FIE-39), described in [running an approved C# skill](docs/CSHARP-EXECUTION.md). It is disabled by default, runs a skill only inside bwrap on Linux after a trust anchor, a reviewer-signed approval and an input-schema check all pass, and is reachable from code only: no CLI command, plan, capability or MCP tool uses it.

None of the bwrap sandbox, the Seatbelt mode, the Job Object mode, the AppContainer mode or the C# skill runner has been independently reviewed (R-SEC1), so none is evidence of isolation. Keep all of them off in real use until that review has been done.

What is still missing:

- A trust anchor for approved memory by default. Without `--reviewers`, the skill store (below) requires that a review signed by a key other than the run's key approves a candidate, but it does not know whose keys those are. With `--reviewers`, the user's own reviewers file is the anchor; Fieri does not write or distribute it.
- A trusted reviewer registry or key distribution. `fieri review` can sign a review with a different key, but deciding whose key to trust is outside the runtime. `fieri key new` creates a key and `fieri key entry` prints its trusted-keys entry (see below), but Fieri does not distribute keys or decide whose keys to trust.
- Performance evidence beyond the executor-overhead bench below.
- A `bench --direct` overhead measurement across machines is still a known gap. Since T-FIE-61 `fieri bench --direct` times alternating pairs with the TRX logger on both sides and judges the median difference against `noiseMs` in `overhead.paired`, but the one recorded paired run (5 pairs, verdict `within-noise`) is from one machine and covers only the self-check plan, so it sets no overhead figure and is not a performance claim. `fieri bench-summary` (T-FIE-62) can now summarise saved runs from many machines, but no second machine's run has been recorded yet. See [performance](docs/PERFORMANCE.md).

Static analysis and `AssemblyLoadContext` are not security boundaries. Roslyn diagnostics, analyzers and loading assemblies into the current process can inform a decision, but they do not isolate untrusted code; treat them as analysis, never as containment.

## Self-check

[`examples/self-check.json`](examples/self-check.json) is a plan whose steps are the repository's own gate: `restore`, `build` and `test`, all through the typed `Fieri.Process.Run` capability. From the repository root, run:

```sh
dotnet run --project src/Fieri.Cli -- run examples/self-check.json
```

The capability is allow-listed: only `dotnet` with the verbs `restore`, `build` and `test` and a bounded set of arguments, with no shell. The plan stops at the first failing step and exits `1`. On success or failure it prints its evidence manifest and writes the same manifest to [`docs/self-check-evidence.json`](docs/self-check-evidence.json), recording the plan, the commit at run time, the plan hash, each step's result and exit code, and — for the test step — the exact test counts.

The factory uses this plan as a self-check gate. A task is finished only when `dotnet build Fieri.slnx -c Release`, `dotnet test Fieri.slnx -c Release` and `dotnet run --project src/Fieri.Cli -- run examples/echo.json` pass, and the self-check runs the first two of those (plus restore) under the same authorization and evidence path. The evidence file lets the next reader see what actually ran and what it returned instead of taking a claim on trust. It records a result; it does not approve it. Independent verification remains a separate step, and no improvement is allowed to approve itself.

## Signed evidence and independent reviews

A run can sign the evidence it produces, a host can sign evidence made elsewhere after checking it, and a different key can sign a review of that evidence. These commands form the contract:

```sh
fieri run --sign run.key examples/echo.json
fieri sign unsigned-evidence.json --key checker.key --out signed.json
fieri verify-evidence [--require host-run] evidence.json
fieri review evidence.json --key reviewer.key
fieri verify-review evidence.review.json --evidence evidence.json [--reviewers keys.json]
```

- `fieri run --sign <keyfile> <plan.json>` keeps the manifest exactly as it is for an unsigned run and adds a signed top-level `signer` public key and a top-level `signature` object: the Ed25519 algorithm, the public key, and a base64 signature. The signature covers the **canonical JSON** of every other evidence field — object keys sorted lexicographically, arrays in order, no insignificant whitespace — so any change to the evidence, including `planHash` or `commit`, invalidates it. Unsigned runs have neither member and are unchanged.
- `fieri sign <evidence.json> --key <keyfile> [--out <signed.json>]` signs evidence produced elsewhere **after checking it, running nothing**. It refuses evidence that is already signed or was altered after signing, evidence that fails `docs/evidence-schema.json`, a `planHash` that does not match the plan it names, and a listed output file whose SHA-256 differs from the recorded value. It then adds `"attestation": "host-checked"` and `"signerRole": "checker"` and signs the result. The signature asserts only those checks: the publication shape, the plan hash and the output hashes matched, and nothing ran on this host. It never records `host-run`.
- `fieri verify-evidence <signed-evidence.json>` needs only the public key the evidence carries. It reports `environment mismatch` when the recorded commit differs from the current checkout, `signature mismatch` when the Ed25519 signature does not verify (for example after tampering or when a different key's signature was substituted), and `plan fingerprint mismatch` when `planHash` does not match the plan named by the evidence. It prints the attestation kind (`host-checked`, or `host-run` for legacy run evidence). With `--require host-run` it refuses host-checked evidence. On success it prints `signature OK`, the attestation and `plan fingerprint OK` and exits `0`.
- `fieri review <signed-evidence.json> --key <reviewer.key>` verifies the evidence signature and signs an attestation with the reviewer's key, writing it next to the evidence as `<name>.review.json` (for example `evidence.review.json`). The review file carries the evidence identity, the reviewer's public key, and a signature over the canonical review content. Using the same key that signed the run is refused as `self-review refused`, and no review file is created or modified.
- `fieri verify-review <review.json> --evidence <e.json> [--reviewers keys.json]` (T-FIE-49) checks an existing review against its evidence with no skill store: both signatures must verify, the review must name exactly that evidence (its signature, `planHash` and `commit`), and a review signed by the key that signed the evidence is refused as `self-review refused`. With `--reviewers keys.json` the review key must be listed with the `reviewer` role, and the evidence key must be listed for a **different owner**; an unlisted reviewer is refused. It exits `0` when the review verifies, `1` when it is refused (the reason on stderr), and `2` for missing or invalid arguments or a file that is not valid JSON. Verification does not store reviews: it reads the files, writes nothing and approves nothing.

Keys are Ed25519 private key files with Unix mode **600** (owner read and write only). A file with looser permissions is refused with a diagnostic that names mode 600, and the plan does not run for `run --sign`. The file may hold the raw 32-byte seed, a base64 32-byte seed, 64 hex characters, or a PKCS#8 Ed25519 key in PEM or DER form. Fieri never distributes keys and never prints private key material.

Two commands make and list a key (T-FIE-48):

```sh
fieri key new dev.key
fieri key entry dev.key --key-id dev-1 --owner ana --role reviewer
```

- `fieri key new <file>` writes a new random 32-byte Ed25519 seed (from the operating system's cryptographic random generator) to `<file>`, created with mode **600**, and prints **only the public key** (base64, one line). It refuses a path that already exists, including a symbolic link, exits non-zero and leaves that file unchanged.
- `fieri key entry <file> --key-id <id> --owner <name> [--role <role>]` prints one trusted-keys entry for the key in `<file>` (mode 600): one line, a JSON array holding `{"keyId", "publicKey", "owner", "roles"}`, with the **public half only**. `--role` is `runner` or `reviewer` and may be repeated; without it the entry has no `roles` and is a runner. It writes no file: adding the entry to a trusted-keys or reviewers file stays the user's own step. Signing and verification use only .NET built-in cryptography and implement Ed25519 as specified by RFC 8032.

Signed evidence is evidence of integrity, not of identity: verification trusts the public key embedded in the file, and `fieri` has no key registry or trust anchor. A review says a second key signed the evidence identity; it is not authentication of a person and it does not approve the run. The full contract, including canonicalization and the review file shape, is in [signed evidence](docs/SIGNED-EVIDENCE.md).

## Durable approved memory

A candidate plan can be stored and later approved, revoked and reused through an append-only skill store:

```sh
fieri skill add examples/echo.json            # prints {"fingerprint": "...", "approved": false, ...}
fieri skill approve <fingerprint> --evidence evidence.json --review evidence.review.json
fieri skill revoke <fingerprint>              # prints {"revoked": true, ...}
fieri skill list
fieri skill reviewers reviewers.json          # checks a reviewers file and prints its keys and roles
fieri skill approve <fingerprint> --evidence evidence.json --review evidence.review.json --reviewers reviewers.json
fieri skill list --reviewers reviewers.json   # reusable only while the approving reviewer is still listed
fieri skill head                              # prints {"head": "<sha-256 of the last record>", ...}
fieri skill head --expect <hash>              # exit 0 only when the head is still that hash
```

- The fingerprint is the plan's canonical hash. A new candidate is pending. Every command prints JSON. Without `--store`, the store is `$FIERI_SKILL_STORE`, or `fieri/skills.jsonl` in the user's local data directory, so the checkout is not modified.
- `approve` needs the run's signed evidence for that exact plan and a `fieri review` of that evidence. If the review is signed by the same key that signed the run, the command refuses with `self-approval refused`, exits 1, and the entry stays pending. When approval succeeds, the store records both the run key and the approving key.
- The store only appends. `revoke` adds a revoked record, and nothing is ever rewritten or deleted. `list` then shows the entry as `revoked: true` and `reusable: false`. Every read checks each approval's signatures again, so an approval line written by hand without a valid review makes the store invalid.
- The records the CLI writes form a hash chain (T-FIE-51, `SkillStore.HashChain`; a store without it, or records written before it, read as before): each one stores `prev`, the SHA-256 of the record line before it. Every read checks the chain, so a record that is removed, edited or moved (a deleted revocation, say) makes the store invalid instead of silently changing an entry's status. `fieri skill head` prints the chain head; save it and later run `fieri skill head --expect <hash>`, which exits 1 and prints both hashes when the store is no longer at that head, which also catches a change to the last record or a cut-off tail.
- A new run is recognised as a stored skill only by `SkillStore.Matches`, which requires an approved, unrevoked entry with the same fingerprint. Before reuse, `SkillStore.TryReplay` (or `CanReplay`, or `ReplayAsync`, which runs nothing when the check fails) must allow every step under the current `--policy`. A narrowed allow-list returns `false` and no plan.
- A revoked skill is no longer listed by `skill list`. Its records stay in the file, and it is never matched or replayed again.
- The store is `FileSkillStore` on disk; `MemorySkillStore` applies the same rules in memory only.
- `--reviewers <keys.json>` (T-FIE-38) gives `approve` and `list` a trust anchor: a trusted-keys file whose entries may carry `"roles": ["reviewer"]`. With it, `approve` is refused (exit 1, nothing written) unless the run key is listed and the review key is listed as a reviewer with a different owner. `list --reviewers` adds `anchorRefusal` to each entry and reports `reusable: false` for an approval whose reviewer is no longer listed or no longer a reviewer. A missing or malformed reviewers file refuses the command with exit 1 and writes nothing. `fieri skill reviewers <keys.json>` checks such a file and prints each key with its roles. Without `--reviewers`, `approve` and `list` behave and print exactly as before.

The store proves that two different keys took part, not who holds them. The full contract is in [skill store](docs/SKILL-STORE.md).

## MCP server (optional)

`src/Fieri.Mcp` is an optional stdio adapter that exposes the same checked execution to MCP clients. It adds nothing to the core runtime: it speaks newline-delimited JSON-RPC 2.0 over stdin/stdout, and nothing reaches stdout except protocol messages (process output and diagnostics go to stderr).

Start it with the caller's policy — the same policy file `fieri run --policy` accepts:

```sh
dotnet run --project src/Fieri.Mcp -- --policy examples/echo-policy.json
```

The equivalent entry point, once the project is packaged as the `fieri` tool, is `fieri mcp --policy <file>`. The policy is loaded once at startup and `run_plan` enforces it for every call: a call cannot add capabilities, write roots or network access, and an extra `policy` field in the call arguments is ignored.

After the `initialize` handshake the server offers exactly three tools (two more, read-only, with `--skill-store`; see below):

- `analyze` — takes `{"script": "..."}` and returns Roslyn compile diagnostics (`severity`, `code`, `message`, `line`, `column`). The script is never executed.
- `validate_plan` — takes a plan object with a `steps` array and returns `{"valid": true|false, "message": "..."}` without running anything. An object without a `steps` array is `valid: false`.
- `run_plan` — takes a plan object with a `steps` array, runs it on the same `PlanExecutor` as the CLI, and returns the published evidence manifest ([`docs/evidence-schema.json`](docs/evidence-schema.json)) as text in `result.content[0].text`. A plan the startup policy refuses comes back as evidence with `"status": "Refused"` and `"succeeded": false`, and no step has run.

A malformed JSON line gets a JSON-RPC parse error (`-32700`), and the same connection keeps serving the next message. The integration tests in `McpServerTests` drive a real server process over stdin/stdout.

**Read-only skill tools (T-FIE-47).** Started with `--skill-store <skills.jsonl>` (and optionally `--reviewers <keys.json>`, the same trust-anchor file as `fieri skill list --reviewers`), the server also offers two read-only tools over that [skill store](docs/SKILL-STORE.md#read-only-mcp-tools-t-fie-47):

```sh
fieri mcp --policy policy.json --skill-store skills.jsonl [--reviewers keys.json]
```

- `list_skills` — takes `{}` and returns the live skills of the store with their `name`, `title`, `version` (optional labels in the stored plan, not part of the fingerprint), `fingerprint`, `status` and capabilities; with `--reviewers`, also `reusable` and `anchorRefusal`.
- `check_skill` — takes `{"name": "..."}` (a name or a fingerprint) and returns that skill's details, including whether the replay check under the startup policy would allow it (`replayable`, `replayRefusal` from `SkillStore.ReplayRefusal`), or `{"found": false, ...}` when it is absent.

Both only read the store: no tool adds, approves, revokes or runs a skill, and there is no `add_skill`, `approve_skill`, `revoke_skill` or `run_skill` tool. Without `--skill-store` the server offers exactly the three tools above. A malformed `--reviewers` file or store stops the server at startup with exit 1. Tests: `McpSkillToolsTests`.

## Applying an approved patch (`Fieri.Code.Apply`)

`Fieri.Code.Apply` (T-FIE-34, code in `src/Fieri.Core/CodeApply.cs`) takes `{"patch": "<unified diff>", "branch": "agent/change-<name>" or "", "message": "...", "push": false}`. In the repository Fieri started in (`fieri run` working folder, or the folder `fieri mcp` started in) it creates a new local branch `agent/change-*` (an empty `branch` gets a generated name) from the current branch's commit, applies the patch to that branch's index and work tree, and makes exactly one local commit. Every git hook is disabled (an empty `core.hooksPath` plus `--no-verify`), the commit is not signed, and the result always reports `"pushed": false`. It never pushes, fetches, adds a remote or opens a pull request, and it never moves `main` or any existing branch. It does not approve, generate or score a patch: the patch must already be approved before the plan runs.

It refuses, with a stable code and without changing anything: a branch outside `agent/change-*` or one that already exists (`branch-not-allowed`, `branch-exists`), `"push": true` (`push-not-allowed`), a path with `..` (`path-parent`), an absolute path (`path-absolute`), a path inside `.git` (`path-git`), a path that is or passes through a symbolic link, or a patch that creates one (`path-symlink`), uncommitted or untracked changes (`dirty-tree`), and a patch whose context does not match the base content (`hunk-mismatch`). It also refuses a start folder that is not the top level of its git repository (`not-repository-root`), so the repository it writes is always the folder the policy granted. If a git step fails after the first write (creating the branch, applying, committing), everything is rolled back: HEAD is back on the original branch, the new branch is deleted, and the index and work tree of the files the patch names match the state before (`commit-failed`). The rollback restores only those files (and removes files and empty folders the patch created); it never resets the whole repository, so other work in the tree is never discarded.

The step runs only with a `--policy` that lists `Fieri.Code.Apply` in `allowedCapabilities` and has a write root that is or contains the repository; otherwise `fieri run` and `run_plan` refuse the plan before any step runs. It is a plan-execution check in the trusted host, not an OS boundary (R-SEC1). Details in [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

## Worker process (optional, not a sandbox)

`fieri worker --token <token>` hosts the T-FIE-21 worker protocol on stdin/stdout. It is opt-in: the default `WorkerConfiguration` is disabled, `fieri run` starts no worker, and only this explicit command enables one. The worker registers only the trusted `echo` capability; it never compiles or runs C#.

Each message is a 4-byte little-endian unsigned length prefix followed by exactly that many UTF-8 bytes of JSON. A request is `{"id": ..., "token": "<session token>", "capability": "echo", "arguments": {"message": "..."}}`; the response carries the same `id` and either a `result` or a structured `error`. The token is checked before the capability is resolved or executed. A declared length above the 1 MiB limit is refused from the prefix alone, before the payload is read or parsed, and the session then ends.

The worker process is not a sandbox. Untrusted code must run only under OS-enforced isolation. `fieri worker-call [--worker-isolation default|mxc|bwrap|jobobject|seatbelt|appcontainer] [--root dir] message` starts a worker in the chosen isolation mode, sends it one `echo` request and prints the answer; it is a diagnostic, not a way to run plans or C#. The `bwrap` mode is the opt-in, unreviewed Linux sandbox described above, and it refuses (exit code 3) rather than fall back to a plain process. The `seatbelt` mode (T-FIE-59, macOS only) and the `jobobject` mode (T-FIE-42, Windows only) are opt-in and unreviewed too, and refuse the same way (exit code 3) on any other host (R-SEC1). The `appcontainer` mode (T-FIE-72, Windows only) is opt-in and unreviewed as well, can also be chosen with `--isolation appcontainer`, and refuses the same way (exit code 3) off Windows; with no switch the call is unchanged and uses the default plain worker. The token is a per-session protocol check, not authentication of a person, and the worker executes only host-registered capabilities.

## Quick start

```sh
dotnet restore Fieri.slnx
dotnet build Fieri.slnx -c Release
dotnet test Fieri.slnx -c Release
dotnet run --project src/Fieri.Cli -- run examples/echo.json
dotnet run --project src/Fieri.Cli -- analyze examples/invalid.csx
dotnet run --project src/Fieri.Cli -- bench --warmup 1 --repeat 1
```

The `analyze` command is expected to return exit code `1`, because the example is intentionally invalid. See [implementation status](docs/IMPLEMENTATION-STATUS.md) for the recorded baseline and [architecture](docs/ARCHITECTURE.md) for the intended boundaries.
Which platforms have really run restore, build and test is recorded in the [verification matrix](docs/VERIFICATION-MATRIX.md); reproduce it locally with `scripts/verify.sh` or `scripts/verify.ps1`.

## Documentation map

- [Architecture](docs/ARCHITECTURE.md) — current components, trust boundaries and target execution flow.
- [Research charter](docs/RESEARCH.md) — hypotheses, measurement rules and non-goals.
- [Potential cost benefits](docs/COST-BENEFITS.md) — where savings might come from and how to prove them.
- [Audit and evidence](docs/AUDIT.md) — what was inspected, what is evidenced, and open risks.
- [Roadmap](docs/ROADMAP.md) — staged work with release gates.
- [Factory handover](docs/FACTORY.md) — implementation order, acceptance gates and the handover prompt.
- [Signed evidence](docs/SIGNED-EVIDENCE.md) — the signed evidence and independent review contract.
- [Skill store](docs/SKILL-STORE.md) — durable approved memory: cross-key approval, revocation and the reuse replay check.
- [Running an approved C# skill](docs/CSHARP-EXECUTION.md) — the opt-in, unreviewed C# skill runner and its checks.
- [Windows AppContainer worker sandbox](docs/WINDOWS-WORKER-SANDBOX.md) — the opt-in, unreviewed AppContainer mode (R-SEC1), its escape tests and whether Windows ran them.
- [Implementation status](docs/IMPLEMENTATION-STATUS.md) — reproducible build, test and CLI records.
- [Verification matrix](docs/VERIFICATION-MATRIX.md) — which platforms have run restore, build and test.
- [Performance](docs/PERFORMANCE.md) — what `fieri bench` measures, one real run, and what it does not show.
- [Licensing](docs/LICENSING.md) — current licensing and contribution constraints.

## Licensing

Fieri is created and led by Jose Manuel Ojeda (Joche Ojeda), [egarim](https://github.com/egarim), as creator and principal architect. AI-assisted contributions are attributed as such. The public repository is AGPL-3.0-only under [LICENSE](LICENSE). Separate commercial licensing is intended, subject to confirmed rights ownership and contributor agreements. The intended IP owner is the founder's Delaware LLC; the exact legal name and chain of title remain to be confirmed. External code contributions must not be merged until an appropriate contributor agreement is approved.
