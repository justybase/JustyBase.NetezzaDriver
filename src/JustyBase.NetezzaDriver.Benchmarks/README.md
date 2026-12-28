# Benchmarks

BenchmarkDotNet suites for the driver. Most benchmarks need a live Netezza
appliance (`NZ_DEV_*`); `ReplayReaderBench` and the synthetic suites run
offline against recorded fixtures.

> **Historical snapshots.** The tables below were recorded at the dates stated
> in each subsection and are not a current performance claim. Absolute timings
> depend on hardware, runtime, JIT vs NativeAOT and appliance load. Compare
> runs produced by the same harness and configuration; do not compare separate
> BDN invocations to judge a driver change.

## Live verification profile

Set `NZ_DEV_HOST`, `NZ_DEV_DATABASE`, `NZ_DEV_USER`, `NZ_DEV_PASSWORD`
and optionally `NZ_DEV_PORT`. Run from the repository root.

```powershell
dotnet run -c Release -f net10.0 --project src/JustyBase.NetezzaDriver.Benchmarks -- --live-profile --odbc
dotnet run -c Release -f net10.0 --project src/JustyBase.NetezzaDriver.Benchmarks -- --live-profile --stress
```

The first command runs a bulk-insert profile: a million rows are streamed
into a session-local temporary table from an `IAsyncEnumerable` source, then
the same million rows are copied through
`WriteToServerStreamingAsync(DbDataReader)` from a temporary source table on a
second connection; both phases verify count, unique IDs and sum. Pass
`--read-only` to skip this.
The scan uses JUST_DATA..FACTPRODUCTINVENTORY and JUST_DATA.PERF.EVENTS_400K.
It runs 1,000 scalar calls and three measured scans per query after warm-up.
The million-row scan uses UNION ALL to repeat the smaller fact table.
Optional `--odbc` uses the installed NetezzaSQL driver. Allocation counts
cover managed memory only. Wire bytes are available only for NzConnection.

The separate stress profile runs 10, 50 and 100 borrowers for one minute
each on five pooled connections. It measures OpenAsync including validation,
reports managed heap changes after GC, then attempts 100 cancellations and
checks the same session with SELECT 42 after each. Run on a development
appliance during a suitable load window. Avoid competing workloads while
comparing drivers. Use `--cancel-only` to run the cancellation checks alone.

## Streaming bulk insert benchmark

`StreamingBulkBench` measures the client-side encoding of a streaming bulk
insert without a server. Each operation formats and escapes 100,000 rows,
encodes them as UTF-8 and writes the DATA frames plus DONE to `Stream.Null`
through the real `BulkInsertData` streaming path. Scenarios vary the row shape
(integer plus text, escaped text with non-ASCII and surrogate pairs, and
nulls/booleans) and the transfer block size. Allocations include the
asynchronous row source (one `object?[]`, one boxed integer and one string per
row), matching the README example and the live profile.

```bash
dotnet run -c Release --project src/JustyBase.NetezzaDriver.Benchmarks --framework net10.0 -- \
  --filter '*StreamingBulkBench.Stream*'
```

The nightly `perf-replay` job includes these cases in its trend table; rows/s
is derived from the scenario name and bytes per row is BenchmarkDotNet's
managed allocation per operation divided by 100,000.

Sample ShortRun run (2026-12-28, Windows 11 x64, .NET 10 NativeAOT,
AMD Ryzen 7 7840HS; three measured iterations, directional only):

| Scenario | Mean | Allocated | B/row |
|---|---:|---:|---:|
| `IntTxt_100000x2_1M` | 12.98 ms | 11.10 MB | 116.4 |
| `IntTxt_100000x2_64K` | 12.52 ms | 10.17 MB | 106.6 |
| `Escaped_100000x2_1M` | 15.84 ms | 12.63 MB | 132.4 |
| `Nulls_100000x3_1M` | 10.61 ms | 10.34 MB | 108.4 |

The 64 KiB case allocates less because its transfer buffer is 64 KiB instead
of 1 MiB; that difference is fixed per operation, not per row. The nonzero
Gen1/Gen2 counts come from those large buffers and the per-row source arrays.
The B/row figures are close to the 113.1 bytes per row measured end-to-end for
a live million-row streaming insert (which includes the same source iterator).

## Pool soak

`--pool-soak` runs a long-lived mixed checkout workload against a live
appliance and writes one JSON sample per `--sample-seconds` to a JSONL file
plus a `*.summary.json` summary. It covers both the transparent
(`Pooling=true`) and explicit (`NzConnectionPool`) pools. Each operation
times the checkout (`OpenAsync`/`RentAsync`) and the full operation including
return. The mixed workload is 80% `SELECT 42`, 12% reading 10,000 rows, 5% a
cancelled read followed by a `SELECT 42` usability check, and 3% a dirty
`SET CATALOG` statement that forces physical session replacement; `steady`
runs only `SELECT 42`.

Every sample records completed operations and rate, errors, session
invalidations after a cancelled read (`faulted`, the caller must reconnect),
timeouts, cancellations and rotations, p50/p95/p99/max checkout and operation
latency
from a lock-free histogram, pool total/idle/waiters/active, managed heap, GC
heap size/fragmentation, total allocated bytes, Gen0/1/2 counts, working set,
private memory and handle count. A forced compacting GC with a post-GC heap
reading runs at startup, at each `--forced-gc-minutes` checkpoint, before
pool teardown and after `ClearPool`/explicit pool disposal; `ForcedGc=true`
marks samples whose `ManagedHeapBytes` was taken after that GC.

```powershell
dotnet run -c Release -f net10.0 --project src/JustyBase.NetezzaDriver.Benchmarks -- `
  --pool-soak --duration-minutes=240 --clients=25 --max-pool=10 --pool=transparent `
  --work-mix=mixed --sample-seconds=10 --forced-gc-minutes=60 --output=pool-soak/results.jsonl
```

The summary reports least-squares slopes after the first 10% of the run
(heap slope from forced-GC readings only, working set, private bytes, handles)
and the retained heap after the pool is cleared. Advisory acceptance
thresholds: heap slope <= 1 MiB/h, working-set and private slope <= 2 MiB/h,
handle slope <= 5/h, retained heap after clearing the pool <= max(2 MiB, 10%
of baseline live heap), no unexpected errors, faulted sessions after a
cancelled read or pool timeouts, pool total <= `MaxPoolSize`, last
steady-window p95 <= 2x the first. Runs shorter than 10
minutes report slope and latency-drift warnings as advisory. The process exits
non-zero on warnings only with `--fail-on-warn`. The `pool-soak` GitHub
workflow runs the same command manually on a self-hosted `netezza` runner and
uploads the JSONL and summary artifacts.

## DbDataReader benchmarks

Recorded 2026-07-10 (driver 1.7.0) against a live Netezza appliance on Windows
under the JIT. The CPU and exact .NET patch version were not recorded. The
typed rows use `GetFieldValue<T>`-style access and allocate far less than
`GetValue`-based access.

| Method             | Query                | Mean       | Error     | StdDev    | Gen0      |  Allocated   |
|------------------- |--------------------- |-----------:|----------:|----------:|----------:|-------------:|
| JustyNzDriver      | /*1*/(...)50000 [80] | 123.789 ms | 1.9131 ms | 1.6959 ms |  500.0000 |  5 086.00 KB |
| JustyNzDriverTyped | /*1*/(...)50000 [80] | 121.499 ms | 2.3356 ms | 2.9538 ms |         - |      7.84 KB |
| NzOdbc             | /*1*/(...)50000 [80] | 176.228 ms | 3.2665 ms | 3.0555 ms | 1333.3333 | 12 895.74 KB |
| JustyNzDriver      | /*2*/(...)10000 [67] |   7.581 ms | 0.1515 ms | 0.3026 ms |  132.8125 |  1 131.78 KB |
| JustyNzDriverTyped | /*2*/(...)10000 [67] |   7.276 ms | 0.1408 ms | 0.1880 ms |         - |     19.06 KB |
| NzOdbc             | /*2*/(...)10000 [67] |  14.075 ms | 0.2108 ms | 0.1972 ms |  250.0000 |  2 064.83 KB |


## External table benchmarks

Recorded 2026-07-10 (driver 1.7.0) against the same live appliance and host as
the reader table above; hardware details were not recorded.

| Method                            | Mean    | Error    | StdDev   | Allocated |
|---------------------------------- |--------:|---------:|---------:|----------:|
| ExternalUnloadAndLoadNz           | 1.690 s | 0.0165 s | 0.0138 s |   28.6 KB |
| ExternalUnloadAndLoadOriginalOdbc | 1.683 s | 0.0058 s | 0.0054 s |    7.9 KB |

## Generic field access experiment

`FieldAccessBench` reads the same 100,000 `BIGINT` values from
`JUST_DATA..FACTPRODUCTINVENTORY` and checks a checksum. The following
before/after runs evaluated a direct `GetFieldValue<long>` fast path; the
candidate was removed because the improvement was not consistent across JIT
and NativeAOT and allocation savings did not meet the 10% acceptance threshold.

| Runtime | Version | Method | Mean | Allocated |
|---------|---------|--------|-----:|----------:|
| .NET 10 JIT, before | existing cast | 474.5 ms | 60.28 MB |
| .NET 10 JIT, before | `GetFieldValue<long>` | 507.6 ms | 60.28 MB |
| .NET 10 JIT, candidate | `GetFieldValue<long>` | 490.8 ms | 57.99 MB |
| .NET 10 NativeAOT, before | existing cast | 328.5 ms | 60.28 MB |
| .NET 10 NativeAOT, before | `GetFieldValue<long>` | 347.5 ms | 60.28 MB |
| .NET 10 NativeAOT, candidate | `GetFieldValue<long>` | 358.7 ms | 58.00 MB |

Each run used three measured iterations and one warmup. The candidate saved
about 24 bytes per row (3.8% of total measured allocations), while its generic
access time improved 3.3% in JIT and regressed 3.2% in NativeAOT. The timing
spread and opposite direction do not establish a throughput gain. The benchmark
can be rerun with:

```bash
dotnet run -c Release --project src/JustyBase.NetezzaDriver.Benchmarks --framework net10.0 -- \
  --filter '*FieldAccessBench*' --runtimes net10.0 --iterationCount 3 --warmupCount 1
```

## Varying-field offset decoding

`VariableFieldOffsetBench` compares the former repeated prefix walk with the
one-pass offset table on synthetic DBOS rows. This isolates the offset work;
it does not represent end-to-end database throughput. A .NET 10 NativeAOT
ShortRun on an AMD Ryzen 7 7840HS measured:

| Varying fields | Repeated scan | Precomputed offsets | Ratio |
|---------------:|--------------:|--------------------:|------:|
| 8 | 21.29 ns | 15.44 ns | 0.73x |
| 64 | 2.854 us | 154.86 ns | 0.05x |
| 256 | 58.36 us | 657.50 ns | 0.01x |

The benchmark ran three measured iterations per case with no managed
allocations in either method. The sample supports linear scaling for offset
calculation; validate end-to-end impact with the live reader benchmarks for a
representative schema.

Run it with:

```bash
dotnet run -c Release --project src/JustyBase.NetezzaDriver.Benchmarks --framework net10.0 -- \
  --filter '*VariableFieldOffsetBench*'
```

## Read-buffer and row-decode changes (2026)

`NzConnection` now owns a single application-level read buffer
(`NzReadBuffer`) layered directly over the raw `NetworkStream`/`SslStream`.
The public `Open`/`OpenAsync` overloads default to `useBufferedStream: false`;
passing `true` still opts into the legacy `BufferedStream` (which would double
buffer and reintroduced an intermittent socket-read timeout on long result
sets). Protocol primitives are served from the buffer, `RowStandard` payloads
are decoded in place (no per-row copy into `_tmp_buffer`), per-field descriptor
lists are frozen into arrays, the type dispatch is a single `switch`, and the
per-read byte-offset for diagnostics is computed only when debug logging is
enabled.

Synthetic results on .NET 10 NativeAOT, AMD Ryzen 7 7840HS, `ShortRun`, no
server:

| Method | Old | New | Ratio |
|--------|----:|----:|------:|
| Stream.ReadExactly per int32 vs NzReadBuffer in-buffer | 3,731 ns | 1,230 ns | 0.33x |
| Interpolated validation context vs numeric fast check | 28,462 ns | 240 ns | 0.06x |
| Linked CTS per command vs reused `TryReset` (historical design; see below) | 57.9 ns / 144 B | 37.6 ns / 0 B | 0.65x |
| `GetValue` boxing vs `GetFieldValue<int>` | 3.16 ns / 24 B | 0.97 ns / 0 B | 0.31x |
| Reparse parameters per execute vs cached plan | 18,233 ns | 10,850 ns | 0.60x |

The linked-CTS/`TryReset` row is a synthetic allocation comparison from an
earlier timeout design and is retained as historical context. The current
implementation uses `CommandTimeoutScope`: a `Timer` plus an optional
`CancellationTokenSource` created for the operation, not a recycled CTS.
`PoolInfraBenches` still contains the old comparison so the allocation delta
can be reproduced.

`LiveReaderBench` measures the same reader path end-to-end against a live
Netezza instance (50k rows per scenario, `ShortRun`). Before and after the
unified-buffer/decode work the means were within noise:

| Scenario | Before | After |
|----------|-------:|------:|
| MixedWide_50k | 562.6 ms | 552.3 ms |
| Numeric_50k | 2,200.5 ms | 2,226.0 ms |
| Text_50k | 1,332.0 ms | 1,332.5 ms |

The end-to-end result is dominated by backend execution and network round
trips, so the client-side read/decode reductions do not move these totals; they
show up in the isolated microbenchmarks above and removed the intermittent
15 s socket timeouts previously seen while draining large result sets.

```bash
dotnet run -c Release --project src/JustyBase.NetezzaDriver.Benchmarks --framework net10.0 -- \
  --filter '*LiveReaderBench*'
```

## Database-free replay benchmark

`ReplayReaderBench` removes the live database from the equation entirely. A real
query response is recorded byte-for-byte through `RecordingProxy`, split into one
server segment per frontend query, and stored as a `.nzreplay.gz` fixture.
`NzReplayServer` replays those segments over a loopback TCP socket, so the driver
follows its normal socket/handshake code paths with no database or real network
latency. One connection is opened once and reused; the final segment is repeated
for subsequent identical queries. `ReplayReaderBench` and `NzReplayTests`
(`Category=Unit`) use the same fixtures, so the client read path can be measured
and regression-tested without `NZ_DEV_HOST`.

Recording fixtures (requires a live server; writes to
`src/JustyBase.NetezzaDriver.TestSupport/Fixtures`):

```bash
dotnet run -c Release --project tools/NzReplayCapture
```

Running the replay benchmark and the database-free replay tests:

```bash
dotnet run -c Release --project src/JustyBase.NetezzaDriver.Benchmarks --framework net10.0 -- \
  --filter '*ReplayReaderBench*'
dotnet test src/JustyBase.NetezzaDriver.Tests/JustyBase.NetezzaDriver.Tests.csproj -c Release \
  --filter 'FullyQualifiedName~NzReplayTests'
```

Measured on .NET 10 NativeAOT, AMD Ryzen 7 7840HS, `ShortRun`, loopback replay,
`GetValue` over every column:

| Scenario | Old (HEAD 1.9.3) | New | Speedup | Allocated old | Allocated new |
|----------|-----------------:|----:|--------:|--------------:|--------------:|
| DimDate 3,652 x 19 | 21.98 ms | 2.384 ms | ~9.2x | 3.23 MB | 1.10 MB |
| Fact 200,000 x 7 | 1,098.82 ms | 47.134 ms | ~23x | 138.87 MB | 19.84 MB |

The baseline is the legacy read path with `useBufferedStream: false`. The legacy
`BufferedStream` default cannot run the request-paced replay because it throws
when a write follows a read that left its internal buffer non-empty; that
limitation is one of the reasons the read path now owns a single application
buffer. These numbers isolate client read/decode cost; they do not represent
end-to-end query time, which stays dominated by the backend (see
`LiveReaderBench` above).



## Live EVENTS_400K benchmark (2026-11-10)

`LiveEvents400kBench` reads `JUST_DATA.PERF.EVENTS_400K` (400,000 rows, 9
columns: BIGINT, INTEGER, TIMESTAMPTZ, NUMERIC(12,2), NUMERIC(12,4), SMALLINT,
three VARCHARs) with an explicit `EVENT_ID` projection ordered by `EVENT_ID`.
Unlike `fact200k.nzreplay.gz`, its SKU/NOTE columns are high-cardinality, so it
exercises the string-pool cap and realistic mixed decode. It needs a live
Netezza instance (`NZ_DEV_HOST`, `NZ_DEV_PORT`, `NZ_DEV_DB`, `NZ_DEV_USER`,
`NZ_DEV_PASSWORD`).

```bash
dotnet run -c Release --project src/JustyBase.NetezzaDriver.Benchmarks --framework net11.0 -- \
  --filter '*LiveEvents400kBench*'
```

Current build, live localhost, .NET 11 JIT, `ShortRun` + `MemoryDiagnoser`:

| Method | Mean | Allocated |
|--------|-----:|----------:|
| `Sync_GetValue` | 297.7 ms | 104.07 MB |
| `Sync_FullDecode_NoGetValue` | 294.5 ms | 43.04 MB |
| `Sync_Typed` | 292.7 ms | 43.04 MB |

`Async_GetValue` was added on 2026-11-23. The async row path now parses buffered
row messages synchronously, so it no longer pays one async state machine per
row. Live wall time remains backend/transfer-bound (a single-iteration smoke
run measured 364.6 ms vs 389.2 ms for `Sync_GetValue`; treat that as directional
only). See `PERFORMANCE.md` for the offline interleaved A/B numbers.
`ReplayReaderBench` also includes the recorded `Events_50000x9` fixture for a
high-cardinality, appliance-free comparison.

The wall time is dominated by the backend/transfer, so do not compare separate
BDN runs to judge a driver change. Interleaved A/B runs of the same scan
(baseline driver DLL vs change, alternating order) measured the client-side
effect of the 2026-11-10 pass:

| Access pattern | Baseline CPU/scan | After CPU/scan | Change |
|----------------|------------------:|---------------:|-------:|
| typed getters | 139.3 ms | 108.1 ms | -22.4% |
| `GetValue` all | 151.8 ms | 125.0 ms | -17.6% |

See `PERFORMANCE.md` for the replay numbers and the individual changes
(numeric decode helper, string-pool cap/last hit, precomputed null bitmap).
