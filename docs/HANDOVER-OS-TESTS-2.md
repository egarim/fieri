# Handover: T-FIE-65 — Tests know their OS, step 2: the other seven files, realpath temp roots, TESTING-ON-MACOS

Written with AI assistance (Claude) for the Fieri project. Jose Manuel Ojeda is its creator and principal architect.

## What changed

Test-only change. Nothing under `src/` changed: no execution, capability, isolation or security behaviour, no
API, CLI or data format. No test was skipped, disabled or weakened.

- `tests/Fieri.Tests/PlatformFacts.cs`: new static class `PlatformFacts` with `ResolvedTempRoot` (the
  realpath-resolved `Path.GetTempPath()`, with a trailing separator), `CreateTempSubdirectory(prefix)` (a fresh
  directory under it), `RealPath(path)` and `HasLinkedComponent(path)`. Why: on macOS `/var` links to
  `/private/var`, so a fixture under the raw temp root has a path that link-resolving production code reports
  differently. See `docs/TESTING-ON-MACOS.md`.
- The seven test files: `Directory.CreateTempSubdirectory(...)` became `PlatformFacts.CreateTempSubdirectory(...)`,
  and the one raw temp root (`Path.Combine(Path.GetTempPath(), ...)` in `SymlinkRefusalTests.cs`) became
  `PlatformFacts.ResolvedTempRoot`. Each file gained `Fixture_is_under_resolved_temp_root`, which branches on
  `OperatingSystem.IsMacOS()`: on macOS with a `/var/folders/` temp path the fixture must start with
  `/private/var/folders/`.
  - `CodeApplyTests.cs`
  - `KeyCommandTests.cs`
  - `SignCommandTests.cs`
  - `SignedEvidenceTests.cs`
  - `SkillStoreTests.cs`
  - `SymlinkRefusalTests.cs`
  - `VerifyKnownKeysTests.cs`
- `tests/Fieri.Tests/OsAwareTestsTests.cs`: now in `namespace Fieri.Tests`. Before, its full test names had no
  leading dot, so the check `dotnet test Fieri.slnx -c Release --filter .OsAwareTestsTests.` matched no test and
  still exited 0. New tests: `ResolvedTempRoot_is_the_realpath_of_the_temp_directory`,
  `ResolvedTempRoot_on_macos_starts_with_private_var_folders`, `RealPath_resolves_linked_ancestors` (`[UnixFact]`),
  `Seven_files_use_resolved_temp_root`, `Os_test_docs_map_the_seven_files`.
- Docs: `docs/TESTING-ON-MACOS.md` (new), this file, `docs/VERIFICATION-MATRIX.md` (T-FIE-65 section),
  `docs/IMPLEMENTATION-STATUS.md` (T-FIE-65 entry).

## Open point for the reviewer: the spec's expression on macOS

The spec asks for a test asserting
`ResolvedTempRoot == (new DirectoryInfo(Path.GetTempPath()).ResolveLinkTarget(true)?.FullName ?? Path.GetFullPath(Path.GetTempPath()))`
and also that on macOS `ResolvedTempRoot` starts with `/private/var/folders/`. Both cannot hold on macOS:
`ResolveLinkTarget` only follows a link at the last component, `/var/folders/.../T` is not itself a link (its
ancestor `/var` is), so the expression returns `/var/folders/.../T/`. `ResolvedTempRoot` is therefore a full
realpath. The test asserts the spec's equality exactly when no component of the temp path is a link (this Linux
host, `/tmp/`, so it ran and passed here). On every host it also asserts that `ResolvedTempRoot` exists, ends in a
separator, has no linked component and names the same directory as `Path.GetTempPath()`.
`RealPath_resolves_linked_ancestors` builds the macOS shape (a link in an ancestor) on any Unix host and shows the
expression returning null for it while `RealPath` resolves it.

## Commands run and real results

Host: .NET SDK 10.0.116, Linux aarch64, from the repository root.

- `dotnet build Fieri.slnx -c Release`: 0 warnings, 0 errors.
- `dotnet test Fieri.slnx -c Release`: Passed 687, Failed 0, Skipped 11, Total 698 (T-FIE-64: Passed 675, Skipped 11, Total 686; the 12 new tests are 7 `Fixture_is_under_resolved_temp_root` and 5 in `OsAwareTestsTests`; the 11 skips are unchanged). Per file: `CodeApplyTests` 29, `KeyCommandTests` 5, `SignCommandTests` 16, `SignedEvidenceTests` 10, `SkillStoreTests` 16, `SymlinkRefusalTests` 10, `VerifyKnownKeysTests` 7 passed, 0 failed, 0 skipped.
- `dotnet test Fieri.slnx -c Release --filter .OsAwareTestsTests.`: Passed 12, Failed 0, Skipped 0, Total 12 (before this change it matched no test).
- To run the affected helper tests: `dotnet test Fieri.slnx -c Release --filter FullyQualifiedName~OsAwareTestsTests`
  (Passed 12, Failed 0, Skipped 0, Total 12).

## Still open

- No macOS run: the `OperatingSystem.IsMacOS()` branches have only run on Linux, where they are not taken.
- Other test files still use `Directory.CreateTempSubdirectory`; none is known to compare those paths with
  resolved ones. A later step can move them if a macOS run shows a failure.
- `ImplementationStatusTests` does not list T-FIE-65; it was not changed here.
