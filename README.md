# Fieri

**From intention to actuality.**

A programmable execution environment for artificial cognition.

Conceived and led by Jose Manuel Ojeda (Joche Ojeda), [egarim](https://github.com/egarim). AI-assisted contributions must be accurately attributed.

Fieri aims to turn intentions into analyzable, executable, independently verifiable programs. It is independent of any LLM, terminal or agent framework.

## Architecture

C#/.NET 10; Windows, Linux and macOS, x64 and ARM64. Roslyn scripting and diagnostics; typed capabilities; inspectable plan IR; effect-aware optimization; governed execution; independent verification; validated procedural memory. Arbitrary C# execution requires OS-enforced isolation; static analysis is not a sandbox.

## Status

Early research and implementation. No build, test or security certification is implied. See [factory handover](docs/FACTORY.md). Which platforms have really run restore, build and test is recorded in the [verification matrix](docs/VERIFICATION-MATRIX.md); reproduce it locally with `scripts/verify.sh` or `scripts/verify.ps1`.

## Licensing

AGPL-3.0 under LICENSE. Separate commercial licensing is intended, subject to confirmed rights ownership and contributor agreements. The intended IP owner is the founder's Delaware LLC; exact legal name and assignments remain to be confirmed. External code contributions must not be merged until an appropriate contributor agreement is approved.
