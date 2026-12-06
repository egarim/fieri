# Architecture and trust boundaries

## Purpose

Fieri separates cognitive generation from deterministic execution. An upstream agent may propose a plan; Fieri is responsible for parsing, analyzing, authorizing, executing and recording the result. The design goal is to make behavior inspectable and reusable without making unsupported security claims.

## Current implementation

```text
JSON plan -> PlanCodec -> analyzers -> Executor -> evidence
C# source -> Roslyn diagnostics --------------------^ (analysis only)
```

- `Fieri.Core` contains plans, fingerprints, capability execution, evidence, verification contracts, optimization contracts, memory contracts (the in-memory candidate store and, since T-FIE-18, the append-only `SkillStore` with its file (`FileSkillStore`) and in-memory (`MemorySkillStore`) forms, whose approvals require a review signed by a key other than the run's; see [SKILL-STORE.md](SKILL-STORE.md)), the optional length-framed worker protocol (since T-FIE-21) and the fail-closed script-worker placeholder.
- `Fieri.Compiler` currently performs Roslyn compilation diagnostics only.
- `Fieri.Cli` exposes `run`, `analyze` and the opt-in `worker` command. Its built-in runtime capability is the trusted `echo` capability.
- `Fieri.Tests` covers the clean baseline, CLI behavior, authorization ordering, cancellation-related boundaries, failure stopping, fingerprint checks, the worker protocol and the disabled script worker.

### Optional worker process (T-FIE-21)

`fieri worker --token <token>` hosts a length-framed JSON protocol over stdin/stdout: a 4-byte little-endian unsigned length prefix followed by that many UTF-8 bytes of JSON. Each request carries a per-session token, an id and a capability call. The token is checked before the capability is resolved or executed; a declared length above the configured 1 MiB limit is refused from the prefix alone, before any payload is read or parsed. `WorkerConfiguration.Default` is disabled, and `PlanExecutor` starts a worker only through an explicitly enabled `WorkerProcessManager`, so ordinary runs start no worker process. `ProcessWorkerLauncher` is the launcher that starts `fieri worker --token <token>` as a separate process when a caller does enable it.

The worker process is not a sandbox. Untrusted code must run only under OS-enforced isolation. The worker handles only host-registered trusted capabilities such as `echo`; it does not compile or run C#, and its token is a per-session protocol check, not authentication of a person.

### Worker call timeout and process-tree cleanup (T-FIE-23)

`WorkerProcessRunner` (in `src/Fieri.Core/WorkerExecution.cs`) runs one worker process per call: it optionally writes one framed request, reads at most one framed response and waits for the worker to exit, all under a per-call timeout. The timeout is resolved by `WorkerExecutionOptions.ResolveTimeout`: the call's timeout, else `WorkerExecutionOptions.CallTimeout`, else the 30 second `DefaultCallTimeout`. A timeout returns `WorkerCallStatus.TimedOut`; caller cancellation is rethrown, not reported as a timeout.

Processes are started through the internal `WorkerProcessTree`, which `ProcessWorkerLauncher` uses too. On Linux it launches the worker through `setsid`, so the worker's PID is also its session and process-group id. On every way out of a call (timeout, exit, cancellation, failure) and on disposal of a launched worker, it kills the live tree with `Process.Kill(entireProcessTree: true)` and then kills every non-zombie process whose `/proc/<pid>/stat` session is the worker's PID, re-checking the session just before each kill and never touching the host's own session. That reaches children orphaned after a clean exit, which a parent-child tree walk can no longer find. A descendant that calls `setsid` itself leaves the session and is not tracked; without `setsid` (non-Linux) only the live tree is killed. This is cleanup, not an isolation boundary (R-SEC1), and time is the only resource limit.

### Opt-in MXC worker isolation spike (T-FIE-30)

`IsolatedWorkerStarter` (in `src/Fieri.Core/WorkerIsolation.cs`) starts the worker in one of two modes. With `WorkerIsolation` unset (the `FIERI_WORKER_ISOLATION` environment variable or `fieri worker-call --worker-isolation`) it calls the plain `IWorkerProcessLauncher` exactly as before and never looks for MXC. With `WorkerIsolation=mxc` it builds a `WorkerPolicy` (allowed root, `WorkerProcessLimits`, timeout), refusing a root with `..` segments or one that resolves through a symbolic link; then it looks for an external Microsoft Execution Containers launcher (`FIERI_MXC_LAUNCHER`, else `mxc` on `PATH`) and passes it `MxcPolicy.ToJson(policy)`. When no launcher is found it refuses, starts no process and does not fall back to an unisolated launch. MXC is never a package reference or a network install. No OS-enforced isolation is verified by this mode and no real MXC run has taken place; findings and the emitted policy are in [MXC-SPIKE.md](MXC-SPIKE.md).

### Opt-in bubblewrap worker sandbox on Linux (T-FIE-32)

`WorkerIsolation=bwrap` (`FIERI_WORKER_ISOLATION=bwrap` or `fieri worker-call --worker-isolation bwrap`) is a third mode of `IsolatedWorkerStarter`. It is **opt-in, off by default, has no fallback, and stays off until an independent review** has verified it on a real host (R-SEC1); `WorkerIsolation.Default` is still the default and the MXC path is unchanged. In order, the starter: refuses when the platform seam (`BwrapSandbox.IsLinuxHost`) reports a non-Linux host; builds the same `WorkerPolicy` as the MXC mode (refusing `..` and symbolic-link roots); looks for `bwrap` and `prlimit` on fully qualified `PATH` entries with an execute bit, refusing when either is absent; and then starts `bwrap` with the argv from `BwrapPolicy.ToArguments` (in `src/Fieri.Core/BwrapIsolation.cs`). Every refusal starts no process and never falls back to the plain launcher or to MXC.

The argv, derived only from the `WorkerPolicy`: `--die-with-parent --new-session --unshare-all --unshare-net --cap-drop ALL --clearenv` (with `PATH`, and `HOME` and `TMPDIR` set to the worker root); `--ro-bind-try` for `/usr`, `/bin`, `/sbin`, `/lib`, `/lib32`, `/lib64` and `/etc`; `--ro-bind` for the worker's own install directories (the CLI passes its directory and the host's directory); `--proc /proc --dev /dev`; one writable `--bind <root> <root>`, placed after every read-only bind; `--chdir <root> --remount-ro /`; then `-- prlimit --nproc=N:N --data=M:M -- <worker command>`, where N is `WorkerProcessLimits.MaxProcesses` and M is `MaxMemoryBytes`. A root of `/` or one containing a system path, a root that is, or contains, `/home`, `/root`, any `/home/<user>`, the host's `$HOME` or the user profile directory (also after following links; bound read-write, the worker could read, change and return secrets such as `~/.ssh`), a read-only path that is the worker root or lies under it (also after following links; it would otherwise be writable through the root's bind), a read-only path that is, or contains, `/home`, `/root`, any `/home/<user>`, the host's `$HOME` or the user profile directory (also after following links; the worker could otherwise read and return secrets such as `~/.ssh`), and a `prlimit` that does not resolve under a read-only system path, are refused. The writable worker root must be a dedicated directory, not a home directory (a subdirectory such as `~/work` is accepted; the starter refuses a home root before it probes PATH). Fieri must likewise be installed in a dedicated directory (a dotnet in `~/.dotnet` is accepted; a CLI or dotnet placed directly in the home directory refuses the run).

Limits of the design, all unverified until the review: the memory limit is `RLIMIT_DATA` per process (the .NET runtime does not start under `RLIMIT_AS`), not a cgroup limit on the whole tree; `RLIMIT_NPROC` counts per user namespace only when bwrap really creates one; `/dev` is bwrap's own small in-memory mount. A worker root that contains the worker's own install directory is refused, so the sandbox cannot write files the host later executes. On a host that forbids unprivileged user namespaces (for example Ubuntu with `kernel.apparmor_restrict_unprivileged_userns=1`), bwrap exits at start and the call fails; the CLI then reports a broken pipe rather than bwrap's own message.

### Failure detail in Process.Run evidence (T-FIE-20)

When a `Fieri.Process.Run` step fails, `FailureOutput.Parse` (in `src/Fieri.Core/FailureEvidence.cs`) reads the tool's captured output. For `dotnet test` it lists every failing test's full name with the file and line of its assertion frame; for `dotnet build` it takes the first compiler error's file, line, column, code and message. The result is written as the step's `failureDetail` (documented in `docs/evidence-schema.json` under `$defs/failureDetail`). It is additive: the step's `error` text and other fields are unchanged, and when the output names no test or compiler error the field is absent and `error` remains the explanation. The parser only reads text; it runs nothing.

### Process test filter (T-FIE-24)

A `fieri run --policy` file may opt in to one filtered `dotnet test` step. Two optional booleans, both false by default, control it:

```json
{
  "allowedCapabilities": ["Fieri.Process.Run"],
  "writeRoots": ["."],
  "network": false,
  "trustedRepository": true,
  "allowTestFilter": true
}
```

The policy must set `allowTestFilter` to true **and** declare `trustedRepository` true. A policy that allows the filter but does not declare the repository trusted refuses the step with a reason saying the repository must be declared trusted. A policy without `allowTestFilter` refuses any test filter, and a run without any `--policy` refuses one too: the allowance is opt-in. With the allowance, a `dotnet test` step must be exactly `dotnet test <project> --filter <value>`: exactly one `--filter`, no other arguments (`--logger`, `--configuration`, `--settings`, `--no-build`, `--blame`, a bare `--` or a second positional argument are all refused), and the value must be one of four forms:

- `Category!=Name`
- `Category=Name`
- `FullyQualifiedName~Name`
- `FullyQualifiedName=Ns.Class.Method`

`Name` matches `[A-Za-z0-9_.]+`. Values outside those forms — for example `Category!=Live&Category=Unit`, `Name~Foo`, `Category=Live|Category=Unit`, an empty `Category=`, `FullyQualifiedName~Fieri Tests` or `FullyQualifiedName~A;B` — are refused before the process runner is invoked, and the reason names the step, the offending value and the four forms. The joined `--filter=value` form, a filter value starting with `-`, no filter, and more than one filter are refused too. `examples/test-filter.json` and `examples/test-filter-policy.json` show an authorized plan.

This is an allow-list check in the trusted host, not an OS boundary. It does not relax R-SEC1: the step still runs only the repository's own reviewed tests, in a project that must resolve inside the working directory. It does not make untrusted or external code safe to run, and it adds no sandbox, no resource limit and no new isolation. Arbitrary code still runs only under independently verified OS-enforced isolation, which does not exist here.

### Node and Python test steps (T-FIE-29)

Besides the `dotnet` allow-list, `Fieri.Process.Run` accepts exactly three test-runner forms, and only in a work tree that the owner listed in the policy's optional `trustedRepositories` (absolute paths, or paths relative to the policy file's folder):

```json
{
  "allowedCapabilities": ["Fieri.Process.Run"],
  "writeRoots": ["."],
  "network": false,
  "trustedRepositories": ["/home/me/src/my-node-app"]
}
```

- `npm test` — exactly that, nothing more (`npm run`, `npm exec`, `npm install` and extra arguments are refused).
- `node --test <files>` — one or more relative `.js`, `.mjs` or `.cjs` files that exist inside the work tree (after resolving symbolic links); the only extra option is `--test-reporter=tap`.
- `python3 -m unittest <modules>` — one or more dotted module names such as `tests.test_sample`; the only extra options are `-v` and `--verbose`.

The list is empty by default, so no repository is trusted until the owner adds it; a subdirectory of a listed root is not trusted, and trust is never inferred from `package.json` or any other file. `TestRunnerPolicy` (in `src/Fieri.Core/TestRunners.cs`) turns an accepted request into an executable plus an argument array; `TestRunnerProcess` starts it directly with `ProcessStartInfo.ArgumentList` and `UseShellExecute = false` (no shell), adds `--test-reporter=tap` for node and `-v` for python3, and removes `NODE_OPTIONS`, `PYTHONSTARTUP` and `PYTHONINSPECT` from the child environment. Every other command (shells such as `sh -c`, other runners, a path instead of a bare name) and every inline-code option (`node -e/-p/--eval/--require/--import/--loader`, `python3 -c`) is refused, as are absolute paths, `..`, missing test files, control characters, whitespace and shell metacharacters (`;`, `&`, `|`, `$`, backtick, redirections, quotes) inside an argument. Each refusal has a stable code (`shell-not-allowed`, `command-not-allowed`, `untrusted-repository`, `inline-code`, `npm-command-not-allowed`, `argument-not-allowed`, `control-character`, `shell-metacharacter`, `absolute-path`, `path-outside-work-tree`, `invalid-test-file`, `test-file-not-found`, `invalid-module-name`, `missing-arguments`, `invalid-input`) written in brackets before the plain reason, and happens in preflight (`RunPolicy.Violation` with `PlanExecutor.WorkTree`) before any step runs; the capability handler checks again before its runner is called. Without a policy these steps are refused.

`TapResultParser` reads TAP (`ok` passed, `not ok` failed, `# SKIP`/`# TODO` skipped; YAML diagnostic blocks are skipped and node `describe` suites are not counted as tests). `UnittestResultParser` reads `unittest -v` output into dotted names with outcome passed, failed, errored or skipped, plus the `Ran N tests` count. The step's `tests.results` lists every test as `{name, outcome}`; `TestRunnerStep` returns the same as a `ProcessRunStepEvidence` with status Completed, Failed or Refused (a refused step has its code, its reason and an empty tests array).

This is a plan-execution allow-list in the trusted host, not an OS boundary, and it does not relax R-SEC1: the repository's own test code (and, for `npm test`, its `test` script, which npm runs through its own shell) runs with the host's rights, which is why the owner must list the repository. It adds no sandbox and no isolation, and it does not install Node, npm or Python or fetch packages. The API is `ProcessCapability.Register(..., trustedRepositories, testRunner)` with `PlanExecutor { WorkTree = ... }`; since T-FIE-33 the CLI and the MCP server use it (next section).

### Start folder as work tree (T-FIE-33)

`fieri run --policy policy.json plan.json` and the MCP `run_plan` tool take the folder Fieri starts in (the CLI's working directory; the folder `fieri mcp` was started in) as the work tree of these steps. `StartFolderTrust` (in `src/Fieri.Core/SelfCheck.cs`) gives `PlanExecutor.WorkTree` that folder, and registers `Fieri.Process.Run` with the policy's trusted list, only when the start folder's full path (symbolic links resolved, no trailing separator) is exactly one of the policy's `trustedRepositories` entries. A subfolder or a parent of an entry is not trusted, and there are no new trust fields, wildcards or patterns.

A plan with an `npm`, `node` or `python3` step (or any other non-`dotnet` command) is refused before any step runs when there is no policy or the start folder is not listed. The CLI then prints a manifest with `"status": "Refused"`, `"succeeded": false`, an `error` that starts with `Refused:` and carries the `[untrusted-repository]` code, and every step `not-run`, and exits 1; the plan's evidence file is written only where the policy allows it. `run_plan` returns the same manifest as an error result (`isError: true`). A server built without a policy refuses every `run_plan` call; `fieri mcp` itself still requires `--policy` and exits nonzero when the file is missing. Plans without such steps run exactly as before. The test runners' output goes to stderr (CLI) or the server log, never to the JSON-RPC stream. This does not change R-SEC1: the trusted repository's own tests run with the host's rights.

### Applying an approved patch: `Fieri.Code.Apply` (T-FIE-34)

`CodeApplyCapability` (in `src/Fieri.Core/CodeApply.cs`) registers `Fieri.Code.Apply` with the Write effect; `fieri run` (`Program.BuildTypedRegistry`) and the MCP `run_plan` tool (`McpServer.BuildRegistry`) both register it on the folder they started in. Input `{patch, branch, message, push}`, output `{applied, code, message, branch, commit, baseCommit, pushed}`; a refusal is a failed step whose error starts with `[code]` and whose output carries the same code. `pushed` is always false.

`CodeApply.Apply` does every check before it writes anything, in this order: the request (`push` must be false: `push-not-allowed`; the branch must match `agent/change-<letters, digits, . _ ->`, without `..` or a `.lock` ending, and pass `git check-ref-format`: `branch-not-allowed`; a non-empty patch of at most 1 MiB: `invalid-patch`), the repository (a work tree with HEAD on a named branch that has a commit: `not-a-repository`, `detached-head`; the start folder must be the repository top level, `git rev-parse --show-prefix` empty, so the policy check on the start folder and the write target are the same directory: `not-repository-root`; the branch must not exist: `branch-exists`), every path the patch names, read from its headers and again from `git apply --numstat -z` (`..` segment: `path-parent`; absolute or drive path: `path-absolute`; a `.git` segment in any case: `path-git`; a path that is or passes through an existing symbolic link, or a `120000` mode: `path-symlink`; quoted or empty segments: `path-invalid`), a clean tree including untracked files (`dirty-tree`), and `git apply --check --index` (`hunk-mismatch`).

Then it writes: `git branch --no-track <branch> <base>`, `git symbolic-ref HEAD refs/heads/<branch>` (no checkout, since the tree is the same), `git apply --index`, and `git commit --no-verify --no-gpg-sign`, and it checks that the new commit's parent is the base commit. HEAD stays on the new branch after success; `main` and every other branch are untouched. If any of these steps fails, the rollback puts HEAD back on the original branch, restores only the paths the patch names (`git checkout <base> -- <path>` for a path in the base commit; `git rm --cached` and a file delete for a path the patch created, plus the folders it created when they are empty again; all with `--literal-pathspecs`), deletes the new branch and reports `commit-failed`; the message says if the rollback could not be completed. There is no repository-wide `reset --hard`: a change made elsewhere in the tree while the apply ran is kept. Once the first write has started it is not cancelled, so a rollback always follows a failure.

Git runs as a child process with an argument list, never a shell, with `core.hooksPath` set to a fresh empty folder (so no hook runs, including checkout and post-commit hooks), `core.fsmonitor=false`, `commit.gpgSign=false`, no prompts, and the `GIT_*` location and config variables removed. The patch is written to a temporary file outside the repository. No command talks to a remote; nothing pushes or fetches.

Policy: `CodeApplyCapability.PolicyRefusal` runs before any step in the CLI and in `run_plan`. The Write effect is granted only by a `--policy` that lists `Fieri.Code.Apply` in `allowedCapabilities` and has a write root equal to or containing the repository; with no policy it is never granted. The executor's own policy and effect checks (`RunPolicy.Violation`, declared writes for a Write capability) still apply, and unknown capabilities stay denied. This capability applies a patch someone already approved; it does not approve, generate or score patches (R-NOREG1), and it is a check in the trusted host, not an OS boundary (R-SEC1).

## Trust model

The trusted host may execute only registered capabilities that are explicitly allowed for a plan. The executor validates the complete plan before invoking the first capability, so a later denied step cannot follow an earlier side effect. Capability metadata is descriptive and does not grant permission.

The current host must not accept hostile C# or treat compiler diagnostics as containment. General C# execution belongs in a separate OS-enforced worker with bounded IPC, resource limits and process-tree cleanup. That worker is intentionally disabled until independently verified. The per-call timeout and process-tree cleanup of T-FIE-23 are pieces of that, not the OS-enforced isolation itself.

## Target flow

```text
proposal -> immutable snapshot -> static analysis -> preflight authorization
         -> effect-aware optimization -> governed execution -> evidence
         -> independent postcondition verification -> candidate review/storage
```

Each arrow is a separate contract. Optimization must preserve observable effects. Verification must bind to the execution identity and environment, and a candidate must never approve itself. Durable memory is an approved, revocable artifact—not proof merely because a fingerprint matches.

## Out of scope for the current release

MCP and named ecosystem adapters, arbitrary C# execution, OS sandboxing, a trust anchor for approved memory (the skill store checks that different keys were used, not whose keys they are), semantic code fixes, production-grade resource governance and comparative performance claims are roadmap items. See [ROADMAP.md](ROADMAP.md).
