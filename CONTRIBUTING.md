# Contributing

Thanks for helping improve `JustyBase.NetezzaDriver`. The project favours small,
reviewable changes with offline tests; most behaviour can be verified without a
Netezza appliance.

## Prerequisites

- .NET SDK 11.0.100 or a newer 11.0.x feature band (`global.json` pins 11).
- The .NET 8, 9, 10 and 11 runtimes for the full multi-TFM test run. The SDK
  ships one runtime; CI installs all four, and `dotnet test` without `-f`
  executes the test project on `net8.0`, `net9.0`, `net10.0` and `net11.0`.
- PowerShell 7 for the coverage gate.
- Optional: a Netezza appliance for integration and benchmark tests.

## Repository layout

| Path | Purpose |
|---|---|
| `src/JustyBase.NetezzaDriver` | Driver assembly and public API. |
| `src/JustyBase.NetezzaDriver.Tests` | Unit, replay, integration and benchmark tests. |
| `src/JustyBase.NetezzaDriver.TestSupport` | Replay server and wire fixtures. |
| `src/JustyBase.NetezzaDriver.Benchmarks` | BenchmarkDotNet suites. |
| `src/examples` | Runnable console examples (core and Dapper). |
| `src/docs` | Focused user documentation. |
| `tools/JustyBase.NetezzaDriver.Conformance` | Cross-driver conformance runner. |
| `tools/JustyBase.NetezzaDriver.AotSmoke` | NativeAOT publish/run smoke program. |
| `tools/NzReplayCapture` | Fixture recorder for the replay server. |
| `eng` | Coverage script and offline conformance cases. |

## Local gates

Run these before opening a pull request:

```powershell
dotnet restore .\src\JustyBase.NetezzaDriver.slnx
dotnet build .\src\JustyBase.NetezzaDriver.slnx -c Release --no-restore
dotnet format .\src\JustyBase.NetezzaDriver.slnx --verify-no-changes --no-restore
dotnet test .\src\JustyBase.NetezzaDriver.Tests\JustyBase.NetezzaDriver.Tests.csproj `
  -c Release --filter "Category=Unit"
```

The test command above runs on every target framework. Add `-f net10.0` for a
faster single-TFM loop while iterating.

Coverage gate:

```powershell
Remove-Item -Recurse -Force TestResults\coverage -ErrorAction SilentlyContinue
dotnet test .\src\JustyBase.NetezzaDriver.Tests\JustyBase.NetezzaDriver.Tests.csproj `
  -c Release -f net10.0 --filter "Category=Unit" `
  --collect:"XPlat Code Coverage" --results-directory TestResults\coverage
pwsh .\eng\check-coverage.ps1 -ResultsDirectory TestResults\coverage
```

The net10.0 coverage job checks the driver assembly only. The minimum
line rates are 70% overall and 80% for protocol primitives. Both groups
require 60% branch coverage. Run `pwsh ./eng/test-coverage.ps1` to check
merging across partial classes and repeated reports.

Nightly jobs (`.github/workflows/nightly.yml`, not part of the PR gate) run
an extended fuzz campaign (`NZ_FUZZ_ITERATIONS=100000`), live integration
tests when `NZ_DEV_*` secrets are configured, an experimental Stryker
mutation run over the protocol primitives, and a replay benchmark that
flags time or allocation increases above 5% for review.
Test collections run in parallel in the Unit suite. Classes that share the live appliance stay in the `Sequential` collection.

Offline conformance (handshake failures, no appliance):

```powershell
dotnet run --project .\tools\JustyBase.NetezzaDriver.Conformance `
  -c Release -- --profile handshake --offline --cases-dir eng\conformance\cases
```

CI runs the same gates as the PR workflow (`ci.yml`): formatting on Linux;
restore, build and multi-TFM unit tests on Linux and Windows; pack and
ApiCompat against the last shipped NuGet package on Linux; a NativeAOT
publish/run smoke; the coverage gate on `net10.0`; and the offline conformance
profile. `APICOMPAT_BASELINE_VERSION` in `ci.yml` must be bumped after each
release.

## Test categories

| Category | Requirements | Purpose |
|---|---|---|
| `Unit` | None | Deterministic, offline. Replay fixtures, protocol fuzzing, option parsing, TLS with a private CA. |
| `Integration` | `NZ_DEV_*` | Real appliance: SQL, metadata, pooling, bulk copy, TLS. |
| `Stress` | Appliance | Large payload boundaries and long-running checks. |
| `Benchmark` | Appliance | Performance checks inside the test project. |

Live tests read `NZ_DEV_HOST`, `NZ_DEV_PORT`, `NZ_DEV_DB` (or
`NZ_DEV_DATABASE`), `NZ_DEV_USER` and `NZ_DEV_PASSWORD`. They fail fast rather
than falling back to a hard-coded lab password. `NZ_DEV_ALLOW_LAB_DEFAULTS=1`
opts into the local defaults (`127.0.0.1`, `JUST_DATA`, `admin`/`password`) for
a disposable lab.

## Benchmarks

Replay benchmarks run offline against byte-exact recorded responses:

```powershell
dotnet run -c Release -f net10.0 --project .\src\JustyBase.NetezzaDriver.Benchmarks `
  -- --filter "*ReplayReaderBench*"
```

Live benchmarks require the same `NZ_DEV_*` variables:

```powershell
dotnet run -c Release -f net10.0 --project .\src\JustyBase.NetezzaDriver.Benchmarks `
  -- --filter "*AsyncReaderBench*"
```

For a performance change, include:

- the benchmark name and exact command;
- before/after mean, standard deviation and allocations;
- whether the change affects allocations, throughput or both;
- confirmation that protocol behaviour, ADO.NET semantics and tests are
  unchanged.

Do not tune a hot path without a measurement. `PERFORMANCE.md` records earlier
experiments and the reasons some apparently obvious optimizations were rejected.

## Change expectations

- Add or update a unit test for every behaviour change. Prefer a replay fixture
  when the backend protocol is involved.
- Update the relevant document in `src/docs` and the README when a public option
  or contract changes.
- Keep changes scoped. A refactor and a behaviour change belong in separate
  commits.
- Follow the existing C# style; `dotnet format` is authoritative.
- Public API additions should be AOT-friendly and must not require native
  dependencies.

## Commit messages

Use a short imperative subject, optionally with a scope:

```text
feat: add sslmode parity
fix(reader): keep FieldCount at zero for DDL
docs: document connection options
perf: reduce DBOS string allocations
```

Explain user-visible behaviour changes and the validation performed in the body.

## Reporting issues

Include the driver version, .NET version, server version, a minimal reproducer
and whether the connection used `SslMode`/`CharVarcharEncoding`. Never paste a
real password; use `SafeConnectionString` or redact it manually.
