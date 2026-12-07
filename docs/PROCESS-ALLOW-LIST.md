# Process allow-list: dotnet restore --source

`Fieri.Process.Run` runs `dotnet` only with the `restore`, `build` or `test` verb, a relative
project or solution path inside the working directory, and a short list of plain options. The
host checks every request against this allow-list (`ProcessPolicy` in
`src/Fieri.Core/SelfCheck.cs`) before any process starts. The argv items are passed one by one to
the process; no shell and no command-line string is involved. This is a plan-execution check, not
an OS boundary (R-SEC1).

This document describes the one package-source form added by T-FIE-36. The other rules of the
allow-list (allowed commands, the other options, and the test-filter policy) are unchanged.

## The accepted form

```
dotnet restore <target> --source <https url> [--source <https url> ...]
```

For example:

```json
{ "command": "dotnet", "argv": ["restore", "App.csproj", "--source", "https://feeds.example.com/v3/index.json"] }
```

`<target>` is checked exactly as before (a relative `.slnx`, `.sln` or `.csproj` path that exists
inside the working directory). The other restore options that were already allowed may still
accompany the sources.

## Constraints

A restore that names a package source is accepted only when all of these hold:

- Each source is given as the two separate arguments `--source` and its URL.
- There are one to eight sources (`ProcessPolicy.MaxRestoreSources`). Nine or more are refused.
- The sources are distinct. The same URL given twice is refused.
- Each URL starts with `https://`. `http://` and every other scheme are refused.
- Each URL has a host. `https:///x` is refused.
- Each URL has no user info: `https://user:pass@host/v3/index.json` is refused (any `@` is refused).
  No credentials of any kind are accepted in the request.
- Each URL has no query (`?token=x`) and no fragment (`#x`).
- Each URL is at most 2048 characters with no whitespace, control characters or `\`.

Every other source form is refused:

- the joined form `--source=https://...`;
- the short option `-s https://...` (and `-s...` in any form);
- `--source` with no URL after it;
- `--source` on `build` or `test`. A package source is allowed only on `restore`.

A refused request names the reason. It is denied before any process starts: `ProcessPolicy.Check`
throws, `ProcessCapability.Preflight` returns the refusal, and a plan run with a `--policy` ends with
status `PolicyDenied` and no step result.

The refusal names the rule only. It never copies the source URL or the refused argument, so a
password, token or other secret in a refused source does not reach the denial reason, the
`PolicyDenied` evidence `Error` or the CLI output.

## Network access is required

A package source reaches the network, so the run policy (`RunPolicy` in `src/Fieri.Core/Policy.cs`)
refuses any step that names a package source unless the policy grants network access
(`"network": true`). The refusal says the step needs network access and that network access is not
granted. A run without any `--policy` grants no network access, so it refuses the step too
(`PolicyDenied`). With `"network": true` the same plan is allowed.

Fieri adds no dependency, network call or external service of its own: it only passes the
accepted URLs to `dotnet restore`.

## What stays the same

- `dotnet build <target> --no-restore` and `dotnet test <target> --no-restore` are accepted as
  before, with or without network access.
- `dotnet restore <target>` without `--source` is accepted as before and needs no network grant
  from the policy.
- The project's check commands are unchanged: `dotnet build Fieri.slnx -c Release` and
  `dotnet test Fieri.slnx -c Release`. The self-check plan does not use `--source`.

The tests are in `tests/Fieri.Tests/RestoreSourcePolicyTests.cs`.
