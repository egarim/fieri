# Fieri

**From intention to actuality.**

Fieri is an early research runtime for turning structured intentions into analyzable, executable and eventually independently verifiable programs. It is designed to sit underneath AI agents and is independent of any particular LLM, terminal or agent framework.

Conceived and led by Jose Manuel Ojeda (Joche Ojeda), [egarim](https://github.com/egarim). Contributions made with AI assistance must be accurately attributed.

## What exists today

The current repository is a working prototype, not a production runtime:

- JSON plans are parsed with bounded depth and step count, fingerprinted, and checked for duplicate or missing IDs.
- Registered capabilities are authorized before any step runs; unknown or denied capabilities fail closed.
- Execution supports cooperative cancellation, stops after a failed capability, and returns structured evidence.
- The CLI can run the trusted `echo` example and compile-check a C# script with Roslyn diagnostics. The script is never executed.
- A preliminary postcondition API, candidate-memory contract, identity optimizer and deliberately disabled script-worker boundary exist as extension points.

The current implementation does not provide an OS sandbox, arbitrary C# execution, durable approved memory, MCP integration, independent reviewer authentication or performance evidence. Static analysis and `AssemblyLoadContext` are not security boundaries.

## Quick start

```sh
dotnet restore Fieri.slnx
dotnet build Fieri.slnx -c Release
dotnet test Fieri.slnx -c Release
dotnet run --project src/Fieri.Cli -- run examples/echo.json
dotnet run --project src/Fieri.Cli -- analyze examples/invalid.csx
```

The final command is expected to return exit code `1`, because the example is intentionally invalid. See [implementation status](docs/IMPLEMENTATION-STATUS.md) for the recorded baseline and [architecture](docs/ARCHITECTURE.md) for the intended boundaries.
Which platforms have really run restore, build and test is recorded in the [verification matrix](docs/VERIFICATION-MATRIX.md); reproduce it locally with `scripts/verify.sh` or `scripts/verify.ps1`.

## Documentation map

- [Architecture](docs/ARCHITECTURE.md) — current components, trust boundaries and target execution flow.
- [Research charter](docs/RESEARCH.md) — hypotheses, measurement rules and non-goals.
- [Potential cost benefits](docs/COST-BENEFITS.md) — where savings might come from and how to prove them.
- [Audit and evidence](docs/AUDIT.md) — what was inspected, what is evidenced, and open risks.
- [Roadmap](docs/ROADMAP.md) — staged work with release gates.
- [Factory handover](docs/FACTORY.md) — implementation order, acceptance gates and the handover prompt.
- [Implementation status](docs/IMPLEMENTATION-STATUS.md) — reproducible build, test and CLI records.
- [Verification matrix](docs/VERIFICATION-MATRIX.md) — which platforms have run restore, build and test.
- [Licensing](docs/LICENSING.md) — current licensing and contribution constraints.

## Licensing

The public repository is AGPL-3.0-only under [LICENSE](LICENSE). Separate commercial licensing is intended, subject to confirmed rights ownership and contributor agreements. The intended IP owner is the founder's Delaware LLC; the exact legal name and chain of title remain to be confirmed. External code contributions must not be merged until an appropriate contributor agreement is approved.
