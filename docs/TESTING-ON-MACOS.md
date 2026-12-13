# Testing on macOS

Written with AI assistance (Claude) for the Fieri project. Jose Manuel Ojeda is its creator and principal architect.

How the test suite (`tests/Fieri.Tests`) deals with macOS. Run it as on any other OS, from the repository root:

```
dotnet build Fieri.slnx -c Release
dotnet test Fieri.slnx -c Release
```

## Platform-specific tests

Tests that only mean something on one OS carry `[LinuxFact]`, `[UnixFact]`, `[WindowsFact]` or `[MacFact]`
(`tests/Fieri.Tests/PlatformFacts.cs`, T-FIE-64). On macOS the `[LinuxFact]` and `[WindowsFact]` tests are
reported as skipped, not applicable; `[UnixFact]` and `[MacFact]` tests run. See `docs/HANDOVER-OS-TESTS-1.md`.

## Temp-root assertions use realpath-resolved paths

On macOS `Path.GetTempPath()` returns `/var/folders/<xx>/<yyyy>/T/`, and `/var` is a symbolic link to
`/private/var`. Production code resolves links before it compares paths (for example
`ProcessPolicy.ResolveLinks`, `CodeApply.PathRefusal`, and `git rev-parse`, which prints
`/private/var/folders/...`). A test that created its fixture under the raw `Path.GetTempPath()` therefore held a
path that production code sees differently, and its path comparisons failed on macOS although they pass on Linux,
where `/tmp` is not a link.

Since T-FIE-65 these tests use `PlatformFacts.ResolvedTempRoot` (`tests/Fieri.Tests/PlatformFacts.cs`):

- `PlatformFacts.ResolvedTempRoot`: `Path.GetTempPath()` with every symbolic link resolved component by component
  (realpath), ending in a directory separator. On Linux usually `/tmp/`; on macOS `/private/var/folders/.../T/`.
- `PlatformFacts.CreateTempSubdirectory(prefix)`: like `Directory.CreateTempSubdirectory`, but under
  `ResolvedTempRoot`, so the fixture path has no linked component.
- `PlatformFacts.RealPath(path)` and `PlatformFacts.HasLinkedComponent(path)`: the resolver behind it. It is written
  in the test project, independent of the production resolver, so the tests do not check `src/` against itself.

Note: `new DirectoryInfo(Path.GetTempPath()).ResolveLinkTarget(true)` is not enough on macOS. It only follows a
link at the last component, and `.../T` itself is not a link, so it returns null and the path stays
`/var/folders/...`. `ResolvedTempRoot` equals that expression exactly where no ancestor of the temp directory is a
link (Linux `/tmp/`), and `OsAwareTestsTests` checks both.

The seven test files that create their fixtures under `ResolvedTempRoot`:

| Test file | Fixture |
| --- | --- |
| `CodeApplyTests.cs` | `dir` (`fieri-codeapply-`), a temporary git repository |
| `KeyCommandTests.cs` | `dir` (`fieri-key-`) |
| `SignCommandTests.cs` | `dir` (`fieri-sign-`) |
| `SignedEvidenceTests.cs` | `dir` (`fieri-signed-`) |
| `SkillStoreTests.cs` | `dir` (`fieri-skill-`) |
| `SymlinkRefusalTests.cs` | `TempDirectory` (`fieri-symlink-test-`), the symlink probe, and the evidence link target formerly under `Path.GetTempPath()` |
| `VerifyKnownKeysTests.cs` | `dir` (`fieri-known-keys-`) |

Each of them has `Fixture_is_under_resolved_temp_root`: the fixture starts with `ResolvedTempRoot` and is its own
realpath, and when `OperatingSystem.IsMacOS()` and the temp path starts with `/var/folders/`, the fixture starts
with `/private/var/folders/`.

## Not yet verified

No macOS run of the suite is recorded (`docs/VERIFICATION-MATRIX.md`). The macOS branches above have run only
on Linux, where they are not taken. Other test files still create fixtures under the raw temp root; they are not
known to compare those paths with resolved ones, and are left for later steps.
