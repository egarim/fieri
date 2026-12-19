# Handover: T-FIE-73 — Windows AppContainer mode, owner-approved, unreviewed, part 2: escape tests and docs (#64)

Written with AI assistance (Claude) for the Fieri project. Jose Manuel Ojeda is its creator and principal architect.

## Status

Tests and docs only; nothing under `src/` changed. The AppContainer mode stays **opt-in, unreviewed and
bound by R-SEC1**. The four `[WindowsFact]` escape tests **have not run on Windows**: on this Linux aarch64
host (.NET SDK 10.0.116) they were reported as skipped, not applicable, so their Windows result is unverified.

- `dotnet build Fieri.slnx -c Release`: 0 errors.
- `dotnet test Fieri.slnx -c Release`: Passed 744, Failed 0, Skipped 15, Total 759 (T-FIE-72 left 742 passed and
  11 skipped; the 2 new passes are `FakeIsolationIgnoringEscapeIsCaught` and
  `ReadmeClaimsAppContainerIsOptInAndUnreviewed`, the 4 new skips are the `[WindowsFact]` tests).
- `dotnet test Fieri.slnx -c Release --filter FullyQualifiedName~AppContainerEscape`: Passed 1, Failed 0, Skipped 4, Total 5.
- `dotnet test Fieri.slnx -c Release --filter FullyQualifiedName~ReadmeClaimsTests`: Passed 11, Failed 0, Skipped 0, Total 11.

## What changed

- `tests/Fieri.Tests/AppContainerEscapeTests.cs` (new): `WriteOutsideRootIsDenied`, `UserProfileReadIsDenied`,
  `LoopbackTcpIsDenied` and `CleanupRemovesResourcesWithControls` (`[WindowsFact]`) start the real AppContainer
  through `AppContainerIsolation` and `WindowsAppContainerNative` and run `cmd.exe` on a probe script in the
  worker root. A shared judge reads the side effects (the outside file, the listener's backlog) and the
  output (the secret, success markers); every run must show the started marker and the control file under
  the root, and must create and delete exactly one profile. `FakeIsolationIgnoringEscapeIsCaught` (`[Fact]`,
  every OS) runs the same probes and judge against fakes: one that reports success while performing each
  escape, one that leaks its profile and one that never runs are caught; an honest fake passes.
- `tests/Fieri.Tests/ReadmeClaimsTests.cs`: `ReadmeClaimsAppContainerIsOptInAndUnreviewed`.
- `docs/WINDOWS-WORKER-SANDBOX.md` (new); `README.md`, `docs/AUDIT.md`, `docs/ROADMAP.md`,
  `docs/SANDBOX-ESCAPE-TESTS.md`, `docs/VERIFICATION-MATRIX.md` and `docs/IMPLEMENTATION-STATUS.md` name the
  mode as opt-in, unreviewed and under R-SEC1, and record that Windows has not run its escape tests.

## For whoever runs them on Windows

Run `dotnet test Fieri.slnx -c Release --filter FullyQualifiedName~AppContainerEscape` on Windows 10 1803 or
later (the loopback test needs `%SystemRoot%\System32\curl.exe`; without it the test fails rather than
passing vacuously). Record the Windows version, architecture, SDK, commit and the five results in
`docs/WINDOWS-WORKER-SANDBOX.md` and `docs/VERIFICATION-MATRIX.md`. Things that could fail for reasons other
than an escape, because none of it has run yet: the P/Invoke layouts, `cmd.exe` reaching a worker root under
`%TEMP%` inside the user profile, and the process check in the cleanup test (it diffs `cmd.exe` process ids,
so a long-lived `cmd.exe` started by something else at the same moment could disturb it).

## Remaining limits

- No independent review of the mode (R-SEC1); a passing Windows run would not change that.
- Only the listed cases are probed: named objects, the registry and files readable by
  `ALL APPLICATION PACKAGES` are not; the probes run `cmd.exe` and `curl.exe`, not Fieri's .NET worker.
