# JustyBase.NetezzaDriver.Tests

## Test categories
- `Category=Unit` - pure unit tests without database dependency.
- `Category=Integration` - tests requiring a running Netezza instance.
- `Category=Stress` - opt-in, bounded, read-only load against a running Netezza instance.
- `Category=Benchmark` - opt-in timing/throughput checks that require a live instance.

## Configuration (integration tests)
Integration tests read connection settings from environment variables:
- `NZ_DEV_HOST`
- `NZ_DEV_PORT` (default `5480`)
- `NZ_DEV_DB` (or `NZ_DEV_DATABASE`)
- `NZ_DEV_USER`
- `NZ_DEV_PASSWORD`

Live tests fail fast when a required variable is missing. Setting
`NZ_DEV_ALLOW_LAB_DEFAULTS=1` opts into the disposable-lab defaults
(`127.0.0.1`, `JUST_DATA`, `admin`/`password`); do not use it in CI. The test
project targets `net8.0`, `net9.0`, `net10.0` and `net11.0`, so the matching
runtimes must be installed for a full multi-TFM run.

## Running tests
Run unit tests only:
```bash
dotnet test .\src\JustyBase.NetezzaDriver.Tests\JustyBase.NetezzaDriver.Tests.csproj --filter "Category=Unit"
```

Run integration tests only:
```bash
dotnet test .\src\JustyBase.NetezzaDriver.Tests\JustyBase.NetezzaDriver.Tests.csproj --filter "Category=Integration"
```

Run the boundary integration tests, including synchronous/asynchronous reads,
reader reuse, and multi-result handling:
```powershell
dotnet test .\src\JustyBase.NetezzaDriver.Tests\JustyBase.NetezzaDriver.Tests.csproj `
  -c Release `
  --filter "FullyQualifiedName~BackendLengthBoundaryIntegrationTests"
```

Run the exact DIMDATE overflow regression test:
```powershell
dotnet test .\src\JustyBase.NetezzaDriver.Tests\JustyBase.NetezzaDriver.Tests.csproj `
  -c Release `
  --filter "FullyQualifiedName~BackendLengthOverflowReproTests"
```

Set `NZ_PROTOCOL_TRACE=1` to print backend response types and raw protocol
length fields captured by that test. The regression query is intentionally
fixed to `SELECT * FROM JUST_DATA.ADMIN.DIMDATE`.

## Bulk-copy benchmark

The external-table bulk-copy vs row-by-row benchmark is opt-in and only runs
when `NZ_BULK_COPY_BENCHMARK=1` is set:

```powershell
$env:NZ_BULK_COPY_BENCHMARK = "1"
dotnet test .\src\JustyBase.NetezzaDriver.Tests\JustyBase.NetezzaDriver.Tests.csproj `
  -c Release `
  --filter "FullyQualifiedName~BulkCopyPerformanceLiveTests"
```

## Read-only stress test

The stress test is skipped unless `NZ_STRESS=1` is set. It starts four
background connections, executes only read-only queries, and keeps the exact
DIMDATE query running in the foreground across the 500-row boundary.

```powershell
$env:NZ_STRESS = "1"
$env:NZ_STRESS_DURATION_SECONDS = "30"   # 1..300, default 30
$env:NZ_STRESS_WORKERS = "4"              # 1..16, default 4
$env:NZ_STRESS_FOREGROUND_ROUNDS = "10"   # 1..100, default 10

dotnet test .\src\JustyBase.NetezzaDriver.Tests\JustyBase.NetezzaDriver.Tests.csproj `
  -c Release `
  --filter "Category=Stress"
```

The .NET tests use `NZ_DEV_DB` for the database name and do not require ODBC.
One integration test compares representative scalar result values and column
names against `nzpy-extended` as a lightweight reference. It needs Python 3.12
or newer and `nzpy-extended` installed in the selected interpreter:

```bash
python3 -m pip install nzpy-extended==0.7.3
NZPY_EXTENDED_PYTHON=python3 dotnet test src/JustyBase.NetezzaDriver.Tests/JustyBase.NetezzaDriver.Tests.csproj --framework net10.0 --filter "FullyQualifiedName~NzpyExtendedResultCompatibilityTests"
```

The test opens read-only connections and compares fixed literals across
integer, boolean, null, text, decimal, floating-point, date, timestamp, and
time values. It does not need an ODBC installation.
