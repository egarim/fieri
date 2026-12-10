# Handover: T-FIE-48, `fieri key new` and `fieri key entry`

AI-assisted contribution (Claude Opus 5.5), for review by the project's maintainers.

## Status

Complete. All four acceptance tests in `tests/Fieri.Tests/KeyCommandTests.cs` pass, and
`dotnet build Fieri.slnx -c Release` (0 warnings, 0 errors) and `dotnet test Fieri.slnx -c Release`
(Passed 505, Failed 0, Skipped 8, Total 513) were run; the record is in
[implementation status](IMPLEMENTATION-STATUS.md).

## What was added

- **`KeyGeneration.CreateNew(path)`** (`src/Fieri.Core/KeyGeneration.cs`): 32 bytes from
  `RandomNumberGenerator` written raw to a file opened with `FileMode.CreateNew` (O_EXCL, so an existing
  file or symbolic link is refused and never followed) and `UnixCreateMode` 600, then set to exactly 600.
  A failed write deletes the partial file. It returns the key loaded back with `SigningKey.Load`, so a
  file that does not load as a mode-600 key never counts as created successfully.
- **`SigningKey.Load`** accepts a file of exactly 32 bytes as the raw seed. No existing text form is 32
  bytes long (base64 of a seed is 44 characters, hex 64), so no existing key file reads differently.
- **`fieri key new <file>`** prints only the base64 public key. **`fieri key entry <file> --key-id <id>
  --owner <name> [--role runner|reviewer]`** prints one line, a one-element JSON array holding the
  entry, checked with `TrustedKeys.Parse` before it is printed, and writes no file
  (`src/Fieri.Cli/KeyCommand.cs`, dispatched from `Program.cs`).

## Decisions a reviewer should check

- **Raw seed file.** The acceptance criteria ask for a 32-byte file, so the seed is stored raw rather than
  as base64 text. That is why `SigningKey.Load` gained the raw form.
- **Entry shape.** `key entry` prints `[{...}]` rather than a bare object, so the line is itself a
  trusted-keys file that `TrustedKeys.Parse` reads unchanged; the element is what to paste into an
  existing `"keys"` list. `TrustedKeys.cs` was outside this task's paths and is unchanged.
- **No self-trust.** Neither command edits a trusted-keys or reviewers file (R-NOREG1). Signing and trust
  policy semantics are unchanged.
- **Docs wording.** README and `docs/SIGNED-EVIDENCE.md` said "Fieri never generates keys"; that sentence
  now says `fieri key new` is the only command that creates one.

## Not done

- The mode-600 check is skipped on Windows (no POSIX bits); the Windows path is untested.
