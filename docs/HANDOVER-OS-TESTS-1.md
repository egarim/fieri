# Handover: T-FIE-64 — Tests know their OS, step 1: platform attributes and the eight sandbox/worker test files

Written with AI assistance (Claude) for the Fieri project. Jose Manuel Ojeda is its creator and principal architect.

## What changed

- `tests/Fieri.Tests/PlatformFacts.cs` (new): four xUnit fact attributes. Each runs the test on the OS it
  names and, on any other OS, sets `Skip` to a reason that names that OS, so the test is reported as
  **skipped, not applicable** instead of returning early and being counted as passed. None of them ever
  skips on its own OS.

  | Attribute | Runs on | Skip reason everywhere else |
  | --- | --- | --- |
  | `[LinuxFact]` | Linux | `Skipped, not applicable: the host is not Linux. This test needs Linux.` |
  | `[UnixFact]` | Linux, macOS, FreeBSD | `Skipped, not applicable: the host is not Unix (Linux, macOS or FreeBSD). This test needs a Unix host.` |
  | `[WindowsFact]` | Windows | `Skipped, not applicable: the host is not Windows. This test needs Windows.` |
  | `[MacFact]` | macOS | `Skipped, not applicable: the host is not macOS. This test needs macOS.` |

  `[LinuxFact]` is not sealed: the two existing live-bubblewrap attributes now derive from it and keep
  their own reasons. `[LinuxBwrapFact]` (`BwrapEscapeTests.cs`) skips only off Linux. `[BwrapSandboxFact]`
  (nested in `BwrapWorkerIsolationTests`) also skips on Linux when bwrap cannot create a sandbox; that
  probe is unchanged. The private `WindowsFactAttribute` that `JobObjectWorkerLimitsTests` had is gone,
  and those tests use the shared `[WindowsFact]`.
- The eight test files below: every test in the eight named classes now has exactly one of the four
  attributes. Where a test began with `if (OperatingSystem.IsWindows()) return;`,
  `if (!OperatingSystem.IsLinux()) return;` or `if (!OperatingSystem.IsMacOS()) return;`, that line became
  the matching attribute.
- **Tests that assert on every OS were moved, not skipped.** They now sit in a sibling class at the end of
  the same file (`BwrapEscapeAnyOsTests`, `BwrapWorkerIsolationAnyOsTests`, `JobObjectWorkerLimitsAnyOsTests`,
  `WorkerProcessLimitAnyOsTests`, `WorkerProcessTimeoutAnyOsTests`) with a plain `[Fact]`/`[Theory]` and an
  unchanged body, so they keep running on every host. The helpers they share with the class above went from
  `private` to `internal`. Four tests had OS-independent assertions in front of a `return` for non-Linux hosts:
  `WorkerProcessLimitTests.DefaultTimeoutIs30SecondsAndPerCallOverrides`, and
  `WorkerProcessTimeoutTests.DefaultTimeoutIsThirtySeconds`, `PerCallTimeoutOverridesOptions` and
  `OptionsTimeoutAppliesWhenCallHasNoTimeout`. They are now `[LinuxFact]` with all their assertions kept,
  and the same OS-independent assertions are repeated in a new `TimeoutResolution_OnEveryOs` in each
  `*AnyOsTests` class.
- `tests/Fieri.Tests/OsAwareTestsTests.cs` (new): the meta-tests listed under "Commands run".
- Docs: this file; `docs/VERIFICATION-MATRIX.md` (T-FIE-64 section; the T-FIE-23 and T-FIE-59 paragraphs no
  longer say the tests "return without asserting"); `docs/SANDBOX-ESCAPE-TESTS.md`,
  `docs/WINDOWS-WORKER-LIMITS.md` and `docs/MACOS-WORKER-SANDBOX.md` (where they described the old early returns);
  `docs/IMPLEMENTATION-STATUS.md` (T-FIE-64 entry).
- Nothing under `src/` changed: no runtime sandbox/worker behaviour, security enforcement, allowlist, evidence
  schema or worker protocol, and no new dependency.

## The eight files: attribute and expected skip reason

"Off its OS" means the result on a host the attribute does not name: the test is reported as skipped with
the reason shown, never as passed or failed.

| Test file | Class | Attribute used (tests) | Expected skip reason off its OS | Tests moved to the every-OS sibling |
| --- | --- | --- | --- | --- |
| `BwrapEscapeTests.cs` | `BwrapEscapeTests` | `[LinuxFact]` through `[LinuxBwrapFact]` (5 live bwrap tests); `[UnixFact]` (`LiveProof_CatchesWorkerThatRanWithoutSandbox`, needs `/bin/sh` as a fake bwrap) | `Skipped: the host is not Linux. Live bubblewrap (bwrap) sandbox tests run only on Linux.`; `[UnixFact]` reason above on Windows | `Bwrap_Argv_OmitsHostHomeBind`, `LinuxBwrapFact_SkipsOnlyOffLinux` |
| `BwrapWorkerIsolationTests.cs` | `BwrapWorkerIsolationTests` | `[UnixFact]` (5 argv tests on POSIX paths); `[LinuxFact]` through `[BwrapSandboxFact]` (3 live sandbox tests) | `[UnixFact]` reason above on Windows; `Not run: the host is not Linux, so bubblewrap cannot run.` off Linux (and, on Linux, the probe's reason when bwrap cannot create a sandbox) | `Bwrap_mode_refuses_when_bwrap_absent`, `Bwrap_mode_refuses_on_non_linux_host`, `Default_isolation_is_not_bwrap`, `Cli_bwrap_without_bwrap_exits_nonzero` |
| `JobObjectWorkerLimitsTests.cs` | `JobObjectWorkerLimitsTests` | `[WindowsFact]` (5 live Job Object tests); `[UnixFact]` (`Refuses_JobObject_OnNonWindows`) | `Skipped, not applicable: the host is not Windows. This test needs Windows.`; `[UnixFact]` reason above on Windows | the parse, unknown-value, refusal-with-fake-host, default and limit-mapping tests (6 methods, 9 cases) |
| `SeatbeltEscapeTests.cs` | `SeatbeltEscapeTests` | `[MacFact]` (3 live `sandbox-exec` tests); `[UnixFact]` (`EscapeProfile_DeniesNetworkAndOutsideWrites`, SBPL takes POSIX paths) | `Skipped, not applicable: the host is not macOS. This test needs macOS.`; `[UnixFact]` reason above on Windows | none |
| `ScriptSkillEscapeTests.cs` | `ScriptSkillEscapeTests` | `[LinuxFact]` through `[LinuxBwrapFact]` (10 live tests); `[UnixFact]` (5 fake-starter tests) | `Skipped: the host is not Linux. Live bubblewrap (bwrap) sandbox tests run only on Linux.`; `[UnixFact]` reason above on Windows | none (see "Open point") |
| `ScriptSkillExecutionTests.cs` | `ScriptSkillExecutionTests` | `[UnixFact]` (all 9) | `Skipped, not applicable: the host is not Unix (Linux, macOS or FreeBSD). This test needs a Unix host.` | none (see "Open point") |
| `WorkerProcessLimitTests.cs` | `WorkerProcessLimitTests` | `[LinuxFact]` (4; `/bin/sh`, `setsid`, `/proc`) | `Skipped, not applicable: the host is not Linux. This test needs Linux.` | `NonPositiveTimeoutIsRejected`, plus the new `TimeoutResolution_OnEveryOs` |
| `WorkerProcessTimeoutTests.cs` | `WorkerProcessTimeoutTests` | `[LinuxFact]` (9; `/bin/sh`, `/proc`) | `Skipped, not applicable: the host is not Linux. This test needs Linux.` | `NonPositiveTimeoutsAreRejected`, plus the new `TimeoutResolution_OnEveryOs` |

## Open point for the reviewer

The fake-starter tests in `ScriptSkillExecutionTests` (9) and `ScriptSkillEscapeTests` (5) were plain
`[Fact]`s. Their fixture is a Linux host: it writes `#!/bin/sh` stand-ins for `bwrap` and `dotnet`, gives
them Unix file modes, and passes POSIX tool paths. They are now `[UnixFact]`. That means they are **skipped,
not applicable, on Windows**, where they used to be expected to pass. No Windows run of this suite has ever
been recorded (`docs/VERIFICATION-MATRIX.md`, every Windows row "Not run"), so no recorded result is lost, and on
Linux and macOS nothing changes. They stayed in their classes because the spec requires every test in those
two classes to carry a platform attribute, and moving all nine out would leave `ScriptSkillExecutionTests`
empty. If the reviewer wants them on Windows too, step 2 can move them, with their instance fixture, to
`*AnyOsTests` siblings. No other test that ran on any OS now skips there.

## Commands run and real results

Host: .NET SDK 10.0.116, Linux aarch64, from the repository root.

- `dotnet build Fieri.slnx -c Release`: 0 warnings, 0 errors.
- `dotnet test Fieri.slnx -c Release`: Passed 675, Failed 0, Skipped 11, Total 686. Before this change: Passed 669,
  Skipped 8, Total 677. The 3 extra skips are the `[MacFact]` live Seatbelt tests. Before, they returned at once
  and were counted as passed. The other 8 skips are the same as before: 3 `[BwrapSandboxFact]`, because this host
  cannot create a bwrap sandbox, and 5 `[WindowsFact]`. The 9 new tests are 7 in `OsAwareTestsTests` and 2
  `TimeoutResolution_OnEveryOs`.
- `OsAwareTestsTests` (7/7): `LinuxFact_skips_unless_linux`, `UnixFact_skips_unless_unix`,
  `WindowsFact_skips_unless_windows`, `MacFact_skips_unless_macos` check `Skip` on the real host and test both
  branches through an internal constructor that stands in for the host check (null when the OS matches;
  otherwise the reason, naming the OS). `Eight_worker_sandbox_classes_use_platform_attributes` reflects over the
  test assembly. It requires each of the eight classes to have test methods, each carrying exactly one of
  `LinuxFactAttribute`, `UnixFactAttribute`, `WindowsFactAttribute`, `MacFactAttribute` and no other test
  attribute. `Specialised_linux_attributes_are_linux_facts` and `Os_test_docs_map_the_eight_files` check
  the derived attributes and these docs.
- Per class on this host (passed/skipped): `BwrapEscapeTests` 6/0, `BwrapWorkerIsolationTests` 5/3,
  `JobObjectWorkerLimitsTests` 1/5, `SeatbeltEscapeTests` 1/3, `ScriptSkillEscapeTests` 15/0,
  `ScriptSkillExecutionTests` 9/0, `WorkerProcessLimitTests` 4/0, `WorkerProcessTimeoutTests` 9/0;
  `*AnyOsTests` siblings 2 + 4 + 9 + 2 + 2, all passed.

## Still open

- Step 2 and later: the other test files that still return early on some OS.
- No macOS or Windows run: the `[MacFact]` and `[WindowsFact]` tests have still not run anywhere.
- `ImplementationStatusTests` does not list T-FIE-64; it was not changed here.
