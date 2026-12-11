# Plan format

A plan is one JSON object. Property names are matched ignoring case.

```json
{
  "evidence": "evidence.json",
  "rights": { "writeRoot": ".", "network": false },
  "steps": [
    { "id": "one", "capability": "echo", "arguments": { "message": "From intention to actuality" } }
  ]
}
```

- `steps` (required): an array of at most 1000 steps.
- `evidence` (optional): relative path where a typed run writes its evidence manifest.
- `rights` (optional): `writeRoot` (relative to the plan's folder) and `network`.

Each step has these fields and no others:

| Field | Required | Meaning |
| --- | --- | --- |
| `id` | yes | Step ID; must be present and unique in the plan. |
| `capability` | yes | Name of a registered capability. |
| `arguments` | yes | The capability's arguments; their shape is the capability's own. |
| `inputs` | no | Declared inputs. |
| `outputs` | no | Declared outputs. |
| `effects` | no | `writes` and `network` the step declares; checked against the plan's rights. |

## Strict intake (T-FIE-52)

A plan that is about to run is read with `PlanCodec.ParseStrict`. It is used by `fieri run` and by the
MCP tools `run_plan` and `validate_plan`. It refuses, before any step runs:

- a plan larger than `PlanCodec.MaxPlanBytes` (1 MiB, 1048576 bytes), counted in UTF-8 bytes;
- a property named more than once, compared ignoring case, in the plan object, its `rights`, a step or
  a step's `effects` (for example `capability` and `Capability` in one step);
- a step field that is not in the table above.

`fieri run` then exits with 1 and writes the reason to stderr; `run_plan` returns an error result
(`{"error": "Invalid plan: ..."}`); `validate_plan` returns `"valid": false` with the reason. Nothing runs
and no evidence is written.

Step `arguments` are not checked by intake; each capability validates its own. Unknown top-level
fields (for example a skill's `name`, `title` and `version`) are allowed.

`PlanCodec.Parse` stays lenient: it is used where a plan is read but not run (for example the built-in
self-check plan and the plan check in `fieri verify-evidence`), keeps the last of two properties with the
same name, ignores unknown fields and has no size limit.
