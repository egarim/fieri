# Handover: T-FIE-47, read-only MCP skill tools

AI-assisted contribution (Claude Opus 5.5), for review by the project's maintainers.

## What was added

- **`--skill-store <file>`** on the MCP server (`src/Fieri.Mcp/Program.cs`). It names a `FileSkillStore`;
  with it the server adds the tools `list_skills` and `check_skill`. Without it the tool list is unchanged
  (`analyze`, `validate_plan`, `run_plan`), so `McpServerTests` are untouched and still pass.
- **`--reviewers <keys.json>`**, optional and accepted only together with `--skill-store`. It is loaded with
  `TrustedKeys.Load` and set as `SkillStore.Reviewers`. A malformed reviewers file or a store that does not
  load stops the server at startup (exit 1, reason on stderr); `--reviewers` without `--skill-store` is a
  usage error (exit 2). `--policy` stays required.
- **`list_skills`** and **`check_skill`** (`src/Fieri.Mcp/McpServer.cs`) are **read-only**: they call only
  `SkillStore.List`, `Find`, `AnchorRefusal` and `CanReplay`, which read records and never write the store
  or run a step. There is no `add_skill`, `approve_skill`, `revoke_skill` or `run_skill` tool, and calling
  one of those names returns an "Unknown tool" error.
- **`SkillStore.ReplayRefusal`** (`src/Fieri.Core/SkillStore.cs`): a public, get-only property holding the
  reason the most recent replay check on that instance refused (null when allowed or never checked).
  `check_skill` reports it as `replayRefusal`.

The contract is described in [skill store](SKILL-STORE.md#read-only-mcp-tools-t-fie-47) and the README's
MCP section.

## Decisions a reviewer should check

- **Skill names.** Store entries are identified by fingerprint and had no name. `name`, `title` and
  `version` are read from optional top-level members of the stored plan JSON. They are labels only: not
  part of the fingerprint, not signed by the approval, and ignored by the plan codec. `check_skill` accepts a
  name (latest live entry with that label) or a fingerprint (any entry, also revoked).
- **Absent is not an error.** `check_skill` on an unknown name returns `isError: false` with
  `"found": false` and a message.
- **`ReplayRefusal` is per-instance state.** It records the latest check on that `SkillStore` object, so
  concurrent replay checks on one shared instance can overwrite each other's reason. The MCP server handles
  one message at a time, so its own reading is consistent.

## Tests

`tests/Fieri.Tests/McpSkillToolsTests.cs` starts the real server process on a temporary store holding a
skill labelled `demo`:

- `ListSkills_ReturnsSkillsFromStore`, `CheckSkill_KnownName_ReturnsDetails`,
  `CheckSkill_UnknownName_ReturnsNotFound`, `NewTools_AreReadOnly` (also checks the store's bytes do not
  change), `SkillStore_ReplayRefusal_IsPublicReadOnly`, `CheckSkill_WithReviewers_AcceptsOptionalReviewers`;
- `Reviewers_RefusedAtStartup` covers a malformed reviewers file and `--reviewers` without a store.

## Not done

- `docs/IMPLEMENTATION-STATUS.md` was outside this task's paths and does not yet record T-FIE-47.
- The tools have not been tried with a real MCP client; only the JSON-RPC integration tests drive them.
- Nothing here changes R-SEC1: the tools never run a skill.
