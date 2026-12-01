# Potential cost benefits

Fieri may reduce the cost of agent work by turning repeated, loosely governed tool use into validated execution plans. These are hypotheses, not measured results. The current repository contains no benchmark evidence and should not be marketed as cheaper or faster yet.

## Where savings could come from

| Mechanism | Possible benefit | Required condition |
| --- | --- | --- |
| Plan compilation and reuse | Fewer repeated reasoning and planning calls for recurring tasks | Plans are correct, reusable and independently validated |
| Typed capabilities | Fewer retries caused by malformed arguments or unsupported tools | Capability schemas and useful diagnostics exist |
| Preflight analysis | Fewer failed or partially executed runs | Analysis catches actionable errors before side effects |
| Deterministic execution | Less model involvement during routine multi-step work | The plan covers the task and effects remain observable |
| Failure boundaries | Lower cost from stopping after a known failure instead of continuing blindly | Failure semantics and recovery are explicit |
| Smaller execution models or local models | Lower inference cost for routine decisions | Quality remains acceptable on held-out tasks |
| Evidence and verification | Less rework and manual checking | Evidence is complete and postconditions are independently checked |
| Effect-aware optimization | Fewer redundant reads or pure computations | Purity, dependencies and side effects are proven |

## What must be measured

Compare the same tasks, models, inputs and success criteria across:

1. Conventional agent tool calls.
2. Typed capabilities without reusable plans.
3. Fieri plans without optimization.
4. Reused validated plans.
5. Optimized plans, only after optimization is implemented and proven safe.

Report at least:

- task success and quality, including held-out tasks;
- input and output tokens, inference calls and model cost;
- wall-clock latency, retries and human interventions;
- tool calls, side effects, failures and recovery work;
- plan-authoring and validation cost, amortized over reuse;
- hardware, SDK, model versions, commit SHA and dataset version.

## Break-even model

The relevant comparison is total cost, not only per-run inference cost:

```text
Fieri cost per run = (authoring + validation + maintenance) / successful reuses
                     + execution inference + runtime + recovery
```

Fieri is beneficial only when the reduction in repeated reasoning, retries or side effects exceeds the cost of authoring, validating and maintaining the plan. A benchmark should publish both the one-time and recurring portions, plus failure cases where Fieri costs more.

## Current status

Implemented foundations include plan fingerprints, capability authorization, whole-plan validation, cancellation, failure stopping and structured evidence. The optimizer is identity-only; verification is preliminary; durable memory, capability schemas, production resource governance and benchmark harnesses are not implemented. Therefore all savings above remain prospective.
