# Fieri research charter

Fieri is a cognitive execution runtime, not an LLM. Creatura reasons; Fieri formalizes, analyzes, executes and verifies; Sentiora and Telekinesis interact; Unisono connects; Cielo hosts and governs. All integrations are optional.

## Cognitive compilation
Transform repeated reasoning into independently validated reusable programs. Support declarative plans, restricted C# lowering into a common IR, and eventually isolated general-purpose C#. Use Roslyn, LINQ, expression trees, source generators and structured diagnostics. Optimize only proven pure operations; preserve observable effects and dependencies. Static analysis, preflight, runtime enforcement and postcondition verification are distinct layers.

## Research hypotheses
Measure correctness, tokens, inference calls, retries, latency, cost and unintended effects for identical tasks and models: conventional shell; analyzers; typed capabilities; compiled programs; optimization; reusable skills. Include smaller local models and held-out tasks. No claimed performance gains without measurements.

See [COST-BENEFITS.md](COST-BENEFITS.md) for the cost hypotheses and the evidence required before treating any of them as an achieved benefit.

## Self-improvement
Observe recurring failures; propose candidate analyzers or skills; evaluate on independent held-out tests, false positives and performance; require independent approval; version and roll back. Never allow a candidate to certify itself.

## Security
Trusted capabilities only initially. Arbitrary C# requires OS-enforced filesystem, network, process, memory and CPU restrictions. Native AOT core is optional; Roslyn worker uses JIT. No AssemblyLoadContext security claims.
