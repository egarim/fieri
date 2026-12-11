# Handover: T-FIE-51 — skill store hash chain and `fieri skill head`

Written with AI assistance (Claude) for the Fieri project. Jose Manuel Ojeda is its creator and principal architect.

## Status

Implemented and tested. `dotnet build` and the full `dotnet test` of `Fieri.slnx` (Release) are green.

Round 1 left one failure: `SkillStoreTrustAnchorTests.NoAnchorBehavesAsBefore` asserts that an approval
record on a default `MemorySkillStore` has exactly the members it had before. The person's answer was to
keep reads (and writes) without a trusted start unchanged. So the chain is opt-in: `SkillStore.HashChain`
is false by default, and a store with it off writes and reads exactly as before. Every store the CLI opens
has it on. That test is unchanged and passes.

## What changed

- `src/Fieri.Core/SkillStore.cs`
  - `HashChain` (default false): the trusted start. When it is on, every appended record gets `prev`, the SHA-256
    (lower-case hex) of the previous record line as stored, or `SkillStore.GenesisHash` (64 zeros) for the
    first record. It is set inside `AppendRecords`, under the same exclusive access that read the existing lines.
  - Once any record carries `prev`, the store is chained: later appends link too (even from an instance
    with `HashChain` off), and every load checks, from the first record with `prev` onward, that each `prev`
    is the hash of the record before it (blank lines skipped). A wrong `prev`, or a missing one after the
    chain has started, throws `SkillStoreException("the skill store hash chain is invalid at line N: ...")`.
    Records before the chain start (an older store) are read as before. On such a store the first chained
    record links to the last older line.
  - New public API: `GenesisHash`, `RecordHash(line)`, `Head()`, `ContainsHead(hash)`, `HashChain`.
  - `FileSkillStore`: the writer now opens with `FileShare.None` and the reader with `FileShare.Read`. Before,
    the writer used `FileShare.Read`, which on Linux is a shared `flock`, so two writers could read the
    same head. An open that finds the file locked is retried for up to 30 s.
- `src/Fieri.Cli/Skill.cs`: the store file the CLI opens has `HashChain = true`. A store passed in by a
  caller keeps its own setting. New verb `fieri skill head [--expect hash] [--store store.jsonl]`. It prints
  `{store, head}`. With `--expect` it adds `expected`, `matches` and `containsExpected`. On a mismatch it
  exits 1 and writes both hashes to stderr.
- `tests/Fieri.Tests/SkillStoreChainTests.cs` (new).
- `docs/SKILL-STORE.md` (new section "The hash chain and head pinning (T-FIE-51)", command list) and
  `README.md` (`skill head` in the command list, the examples and the durable-memory bullets).

Not changed: plan execution, capability registry, isolation, policy, signing, trust anchors, evidence
schemas, the other skill commands' behaviour.

## Test proof

- `dotnet build Fieri.slnx -c Release`: 0 warnings, 0 errors.
- `dotnet test Fieri.slnx -c Release`: 565 passed, 8 skipped, 0 failed (including `NoAnchorBehavesAsBefore`).
- `dotnet test Fieri.slnx -c Release --filter .SkillStoreChainTests.DeletedRevocationIsDetectedWhenNotLast`: passed (1/1).
- `dotnet test Fieri.slnx -c Release --filter .SkillStoreChainTests.ConcurrentAppendsStayChained`: passed (1/1).
- `dotnet test Fieri.slnx -c Release --filter .SkillStoreChainTests.SkillHeadPrintsHeadAndMatchingExpectExitsZero`: passed (1/1).
- All 17 `SkillStoreChainTests` pass:
  - deletion (not the last record, and the first), and edit and reorder without recomputing the successor's link;
  - a chained record that drops its `prev`, and an edited last record caught by the head;
  - concurrent appends (16 `FileSkillStore` instances on one file, and a `MemorySkillStore`);
  - `Head` and `ContainsHead`;
  - a store without `HashChain` (no `prev` written, read as before), and turning the chain on for a store with older records;
  - the CLI: `skill add` writes a chained record; `skill head` and `--expect` with a match and a mismatch; a broken chain; usage.
