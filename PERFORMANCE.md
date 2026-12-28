# Performance report

> **Historical engineering notes.** The sections below are dated records of
> optimization and correctness passes, not a description of the current
> driver. Test counts, timings, hardware, runtime versions and API details
> describe the repository at the date stated in each section. The unit suite
> has grown since the earliest passes; do not treat the counts below as the
> current test total. Current benchmark commands live in
> `src/JustyBase.NetezzaDriver.Benchmarks/README.md`.

The first report covers the post-`39d91f1` optimization pass. The goal was to
find the highest-value remaining optimizations without rewriting
already-optimized hot paths and without changing protocol behavior or ADO.NET
compatibility.

Test status in this environment:

- `Category=Unit`: **119 passed, 0 failed** (at the time of this pass).
- Live `Integration`/`Benchmark` tests require a real Netezza server
  (`NZ_DEV_HOST`, etc.) and were **not executed here**.
- Replay/unit coverage was used instead where possible
  (`NzReplayTests`, `NzReadBufferTests`, `TypedReaderTests`,
  `ParameterPlanTests`, `ParameterTests`, `PoolTests` unit classes).

Benchmark methodology:

- BenchmarkDotNet `ShortRunJob` (`WarmupCount=3`, `IterationCount=3`,
  `LaunchCount=1`) with `MemoryDiagnoser`.
- Host/runtime in the captured runs: BenchmarkDotNet `0.15.8`, Linux,
  AMD Ryzen 7 7840HS, `.NET 10.0.12`, `X64 NativeAOT`.
- Reader benchmarks replay byte-exact fixtures over loopback
  (`NzReplayServer`): `dimdate.nzreplay.gz` (`3652x19`) and
  `fact200k.nzreplay.gz` (`200000x7`). There is no database latency in these
  runs; they isolate client-side parsing/decoding cost.
- `ShortRunJob` with `N=3` is noisy. Absolute times are therefore treated as
  approximate; allocation counters and large-ratio changes are the most robust
  signals. One benchmark batch was rerun after noticing heavy machine load;
  the rerun confirmed the same allocation behavior.
- In the tables below, `Allocated` is managed bytes per BenchmarkDotNet
  operation (`1 KB = 1024 B`), `Gen0` is collections per 1000 operations, and
  `rows/s` / `B/row` are derived as `rows / Mean` and `Allocated / rows`
  where the operation reads a full replayed result set.

Commits in this pass:

- `b16540f` pool validation default
- `cf0bafb` opt-in lazy column decoding
- `1670431` parameter value formatting + pooled `ValueStringBuilder`
- `d5d9c16` hash-based named parameter binding above 8 parameters
- `75c7588` capped retained scratch buffer
- `d6a58a1` / `5fd567b` read-buffer size measurement, then keep 64 KB default
- `eae634b` descriptor parsed directly into final arrays
- `76ce9e9` `GetBytes` chunked-read cache
- `8b126e0` row hot-path null-check ordering

---

## 1. Default pooled-connection validation

### Name

Pool checkout validation — skip `SELECT 1` for recently returned connections.

### Before

- `NzConnectionStringBuilder.ConnectionValidationInterval` default: `0`.
- `NzConnectionPool.ShouldValidateIdleConnection(now, now)` for the default
  pool: `true`.
- Cost per pooled checkout when an idle connection was available: one extra
  backend command round trip (`SELECT 1` + `ExecuteReaderAsync` + `ReadAsync`).

### After

- Default `ConnectionValidationInterval` is `30` seconds.
- A healthy connection returned moments ago is rented again without a probe.
- Validation still happens when the connection has been idle past the
  interval, is closed, or has exceeded its lifetime.
- Setting the interval to `0` explicitly preserves validate-on-every-checkout.
- `ConnectionValidationInterval` is also parsed from connection strings, so the
  builder round trip does not lose it.
- Updated/added unit tests cover: default skips recent probes, idle-beyond-
  interval is validated, `0` means every checkout, closed connections are never
  skipped, expired connections require validation, and cancelled `RentAsync`
  does not create a connection.
- The existing reuse integration test now expects
  `ConnectionValidationCount == 0` after rent/return/rent with defaults
  (requires a live server; not executed in this environment).

### Change

- Database round trips eliminated for the normal hot-pool path:
  **1 `SELECT 1` round trip per checkout → 0** for healthy connections idle
  less than the validation interval.
- No client-side allocation claim is made here; one backend round trip is
  normally worth far more than formatting/parser micro-optimizations.

### Decision

**ACCEPTED.**

---

## 2. Lazy column decoding

### Name

Opt-in lazy `RowStandard` column decoding.

### Before

`ParseDbosTupleData` eagerly decoded every column of every row into
`RowValue`, even when the application read only one or two columns.

Pure-eager baseline, full read (`ReplayReaderBench.Sync_GetValue`):

- DimDate `3652x19`: Mean `2.305 ms`, Allocated `1.1 MB`, Gen0 `136.7188`,
  rows/s `~1,584,000`, `~317 B/row`.
- Fact `200000x7`: Mean `42.692 ms`, Allocated `19.84 MB`, Gen0 `2416.6667`,
  rows/s `~4,685,000`, `~104 B/row`.

Eager subset baseline from the same lazy-comparison batch
(`UseLazyColumnDecoding=false`, `GetValue` only):

- DimDate first column: Mean `2,052.0 us`, Allocated `103.38 KB`,
  Gen0 `11.7188`, rows/s `~1,780,000`, `~29.0 B/row`.
- DimDate two columns: Mean `2,026.6 us`, Allocated `188.97 KB`,
  Gen0 `21.4844`, rows/s `~1,802,000`, `~53.0 B/row`.
- Fact first column: Mean `41,402.3 us`, Allocated `4696.26 KB`,
  Gen0 `500.0000`, rows/s `~4,831,000`, `~24.0 B/row`.
- Fact two columns: Mean `43,579.7 us`, Allocated `9383.78 KB`,
  Gen0 `1100.0000`, rows/s `~4,589,000`, `~48.0 B/row`.

### After

`NzConnection.UseLazyColumnDecoding` parses row structure/nullability and
retains the payload until the next protocol read; columns decode on first
access and are cached in `RowValue`. `IsDBNull` uses the null bitmap without
materializing values. Default remains eager.

Same batch, lazy enabled:

- DimDate first column: Mean `667.2 us`, Allocated `101.26 KB`,
  Gen0 `11.7188`, rows/s `~5,474,000`, `~28.4 B/row`.
- DimDate two columns: Mean `809.2 us`, Allocated `186.85 KB`,
  Gen0 `22.4609`, rows/s `~4,513,000`, `~52.4 B/row`.
- Fact first column: Mean `21,291.9 us`, Allocated `4696.06 KB`,
  Gen0 `562.5000`, rows/s `~9,393,000`, `~24.0 B/row`.
- Fact two columns: Mean `21,480.5 us`, Allocated `9383.56 KB`,
  Gen0 `1125.0000`, rows/s `~9,311,000`, `~48.0 B/row`.
- A replay unit test asserts lazy-decoded DimDate values match eager decoding.

### Change

- Time for narrow access over wide rows: roughly **2–3x faster**
  (DimDate 1 column `2052 us -> 667 us`; Fact 1 column `41.4 ms -> 21.3 ms`).
- Allocation is essentially unchanged for subset access because unaccessed
  value types were already stored in reused structs and strings go through
  pooling.
- Read-all under lazy mode is slightly slower due per-access checks, so lazy
  stays opt-in.

### Decision

**ACCEPTED as opt-in.** Eager remains the default.

---

## 3. Parameter value formatting and rendering

### Name

Span-based SQL literal formatting plus pooled `ValueStringBuilder`.

### Before

`NzParameter.AppendSqlLiteral` created temporary strings via `ToString()`,
including one small hex string per `byte[]` byte. Rendering allocated one
`StringBuilder` plus its private buffer per execution.

Cached-plan render baseline:

- 10 mixed named params: Mean `1,431.5 ns`, Allocated `1424 B`, Gen0 `0.1698`.
- 2 `byte[64]` params: Mean `1,725.3 ns`, Allocated `5280 B`, Gen0 `0.6294`.
- Repeated cached plan + render, 20x10 named ints: Mean `14,051
...[truncated 9113 chars]
---

# Final targeted performance and correctness pass (2026-10-04)

Scope: no broad refactor. Each item below was gated on correctness,
measurable gain, allocation/retained-memory reduction, or less DB/network work.
Unit suite after this pass: **130 passed, 0 failed** (`Category=Unit`;
was 119 before; +11 new targeted tests, at the time of this pass). Live
integration benches still
require `NZ_DEV_HOST` and were not run; replay/loopback measurements below
isolate client-side cost (no DB latency).

Method for the drain numbers: replay fixtures over loopback
(`NzReplayServer`, `dimdate.nzreplay.gz` 3652x19, `fact200k.nzreplay.gz`
200000x7), best of 5, `GC.GetAllocatedBytesForCurrentThread` + wall time.
"Before" for early-dispose = old `Close()` behavior (full decode of every
remaining row, equivalent to a full read); "After" = new discard drain.
Network bytes are still transferred (protocol requires drain to RFQ); the win
is decode CPU + allocations.

## P0. stackalloc bool[count] initialization (correctness)

### Problem

`NzParameterHelper.RenderNamed` used `stackalloc bool[count]` without
clearing. Stack memory is uninitialized. A stale `true` hides an unused
parameter (missing "provided but not used" error); behavior depends on prior
stack contents.

### Before

No explicit init. Flaky by nature; repeated valid renders could leave `true`
bits that mask a later unused-parameter error.

### After

`used.Clear()` immediately after the stackalloc/heap branch. One
`Span.Clear` (zero cost for count<=128, single vectorized zero).

### Change

Correctness only; no perf claim.

### Decision

**ACCEPTED.** Regression tests: 50x valid+invalid interleaved renders
(stackalloc branch) + 130-param heap-branch validation.

## P1. Pool validation changed CommandTimeout (correctness)

### Problem

`NzConnectionPool.IsConnectionValidAsync` set `cmd.CommandTimeout = 5`, but
`NzCommand.CommandTimeout` forwards to shared `NzConnection.CommandTimeout`.
After an idle validation, the app's connection (e.g. 60 s) silently became
5 s.

### Before

Probe permanently mutated the physical connection timeout.

### After

Save `connection.CommandTimeout`, `try` probe, `finally` restore. Covers
success, failure (`return false`), and cancellation (rethrow) paths. No API
change; per-command timeout redesign explicitly deferred as unsafe.

### Change

Correctness; one extra TimeSpan copy per validation (negligible vs a
`SELECT 1` round trip).

### Decision

**ACCEPTED.** Tests: failure preserves 60 s, cancellation preserves 60 s,
closed-connection short-circuit preserves timeout. Success path shares the
same `finally`.

## P2/P3. Fast discard drain + SingleRow (largest real win)

### Problem

`NzDataReader.Close()` drained via full `DoNextStep`/`ParseDbosTupleData`:
`SELECT 200k; Read(); Dispose();` decoded 199999 unneeded rows (strings,
numerics, dates, RowValue churn). `ExecuteDbDataReader(SingleRow)` ignored
`behavior`, so `ExecuteScalar` paid the same.

### Before (measured, new-code harness; old Close == full read)

- dimdate full read all cols: ~7 ms, ~1130 KB.
- fact200k full read all cols: ~36-37 ms, ~20320 KB (~20 MB).

### After (new discard drain: framing+length validation, skip bytes, no decode)

- dimdate read-1 + Dispose: ~0 ms, ~15.1 KB. Read-10 + Dispose: ~0 ms, ~16 KB.
- dimdate ExecuteScalar: ~0 ms, ~15.1 KB.
- fact200k read-1 + Dispose: ~9-11 ms, ~8.0 KB. Read-10: ~8-12 ms, ~8.4 KB.
- fact200k ExecuteScalar: ~9-10 ms, ~8.2 KB.
- `connection.DiscardedRows` counter confirms skipped rows; replay tests
  assert reuse after early dispose (sync+async) and SingleRow/ExecuteScalar
  correctness.

### Change

- dimdate early-dispose: time ~7 ms -> ~0 ms, alloc ~1130 KB -> ~15 KB
  (**~99% alloc reduction**).
- fact200k early-dispose: time ~37 ms -> ~9 ms (**~75% faster**; remainder is
  mandatory socket transfer), alloc ~20320 KB -> ~8 KB (**~99.96%**).
- Lazy first-col over dimdate (related): eager-first-col ~6-7 ms ->
  lazy-first-col ~1-2 ms.

Design: `NzReadBuffer.Discard/DiscardAsync` (chunked, no large alloc) +
`SkipRowStandardPayload[/Async]`, `SkipDataRowPayload[/Async]` +
`DoNextStepDiscardingRows[/Async]` (`discardRows` flag threads through the
existing parser; non-row messages unchanged). `NzDataReader.Close`,
`CloseAsyncCore`, and post-first-row `SingleRow` reads use it.
`NzCommand.RequestedBehavior` carries `SingleRow` without API break.

### Decision

**ACCEPTED.** Benchmarks added: `Sync_Read1_Dispose`, `Sync_Read10_Dispose`,
`Sync_ExecuteScalar` (both fixtures). Existing full-read benches are the
"before".

## P4. Deeper lazy decoding (generation counters / progressive offsets)

### Problem

`ParseLazyRow` still does `PrepareVariableFieldOffsets` (all varying fields)
+ `ResetForLazyDecode` for every column: O(columns) per row even when 1 of
100 is read.

### Before

Lazy first-col already wins (dimdate eager-first ~6-7 ms -> lazy ~1-2 ms,
alloc ~102 KB -> ~100 KB). Remaining O(columns) is mem writes + offset scan,
small vs actual decode.

### After

No code change in this pass.

### Change

Not implemented; estimated gain small (<10% on 19-col fixture) vs state
machine risk (partial-scan resume, generation wrap, per-column metadata
growth).

### Decision

**REJECTED (keep benchmark, document).** Existing
`Sync_FirstColumn[_Lazy]`/`Sync_TwoColumns[_Lazy]` benches remain the harness
for 20/50/100-col follow-ups.

## P5. SequentialAccess

### Problem

`SequentialAccess` is accepted but ignored; could enable progressive offsets,
less caching, streaming GetBytes.

### After

No behavior change. `SingleRow` fast path covers the highest-value
sequential case. Arbitrary backwards access still works in all modes.

### Decision

**REJECTED (no complexity without measured need).** Npgsql-style
`SeekToColumn` deferred until a replay benchmark shows material gain.

## P6. Release lazy oversize buffer on pool return

### Problem

`_lazyOversizeBuffer` (ArrayPool, potentially multi-MB) + `_lazyRowMemory` /
`_lazyRowActive` survived `ReturnAsync`, which only called
`ReleaseScratchBuffers` (`_largeReadBuffer`). Idle pooled connections pinned
transient row memory.

### Before

Oversize lazy row retained across pool idle.

### After

`ReleaseScratchBuffers()` now forwards to unified `ReleaseTransientBuffers()`:
returns `_largeReadBuffer`, returns `_lazyOversizeBuffer`, clears
`_lazyRowMemory`/`_lazyRowActive`. Persistent `NzReadBuffer` untouched.
`Close/CloseAsync` behavior unchanged (already cleared).

### Change

Retained-memory fix; steady-state time/alloc unchanged by design.

### Decision

**ACCEPTED.** Test simulates oversize transient state, asserts
`ReleaseScratchBuffers` clears it and is idempotent.

## P7. ConnectionValidationInterval=0 round trip

### Problem

`ToString()` omitted the property when `<= 0`, so explicit `0` (validate
every checkout) serialized to nothing and re-parsed as default 30.

### Before

`builder.ConnectionValidationInterval = 0; builder.ToString()` lost the 0.

### After

Always emits `ConnectionValidationInterval=...` (0, 30, 45 all survive
`ParseConnectionString`). `ParseConnectionString` made `internal` for the
round-trip test.

### Decision

**ACCEPTED.** Round-trip test for 0/45/default.

## P8. Cap large GetBytes cache retention

### Problem

`_getBytesCache` rents up to the full encoded value and holds it to reader
dispose. For 10-100 MB values this pins megabytes.

### After

No threshold implemented in this pass. Retention is bounded by reader
lifetime, and the row's own string is retained anyway (same order). Chunk
params extended (10 MB, 64 KB) so the trade-off can be measured properly
later. Incremental-`Encoder` alternative noted but not implemented (must
preserve byte-offset split semantics).

### Decision

**REJECTED (keep benchmark, no threshold picked arbitrarily).**

## P9. Cache named parameter bindings

### Problem

Hash table for >8 params is rebuilt per render. Caching
placeholder->index across renders could help 16-64 param repeated executes,
but `ParameterName` mutation/collection edits require invalidation (stale
binding = wrong SQL).

### After

Not implemented. Template plan is already cached; per-render hash build is
one `Rent` + O(n) FNV + O(placeholders) probes. Added sizing probe benchmark
(`Render_SizedNamed_Repeated`, 8/16/32/64 x20 renders) for future decision.

### Decision

**REJECTED (benchmark added, not worth invalidation risk on current data).**

## P10. Dead code

### Problem

`CreateCommandTimeoutTokenSource` coexisted unused alongside
`TryGetCommandTimeoutToken` (compiler-confirmed zero callers; public surface
unaffected).

### After

Removed. No other dead infra removed (buffer/parse/metadata helpers all have
callers).

### Decision

**ACCEPTED (removal only).**

## P11. Explicitly not touched

Numeric conversion, primitive getters, length-validation fast paths, ArrayPool
ownership, ValueStringBuilder, NzReadBuffer primitives, GetFieldValue<T>,
UTF-8 query encoding, descriptor arrays, string pooling: no changes (no
regression signal). No unsafe/SIMD/custom allocators added.

---

## Remaining bottlenecks / do-not-touch-without-profiling

1. Socket transfer during drain: early-dispose still reads all bytes to RFQ
   (fact200k ~9 ms floor). Further wins need server-side cancellation
   (`CancelQuery`) or `CommandBehavior.CloseConnection` semantics, not client
   decode tweaks.
2. Wide-row lazy residual O(columns) (P4): needs 50/100-col fixtures before
   any generation/progressive-offset work.
3. `GetBytes` >4 MB retention (P8): needs incremental-encoder benchmark.
4. Named binding cache (P9): needs BDN numbers from the new probe.
5. Per-command timeout architecture (P1 follow-up): `NzCommand` timeout is
   still shared via `NzConnection`; making it per-command is an API/behavior
   change requiring compat review.

---

# Pool lifecycle + result-state pass (2026-10-04, cz. 2)

Zakres: tylko pozostałości z listy. Bez zmian w `NzReadBuffer`, `Numeric`,
`GetFieldValue<T>`, parameter rendering, lazy architekturze,
`SequentialAccess`, `ValueStringBuilder`. Unit: **135 passed, 0 failed**
(`Category=Unit`; było 130; +5 nowych testów).

## 1. Pool Dispose / Return race (poprawność)

### Problem

`RentAsync() → pool.DisposeAsync() → PooledNzConnection.DisposeAsync()`
kończył się `ObjectDisposedException`: `ReturnAsync()` wołał
`_semaphore.Release()` na zdisposowanym `SemaphoreSlim`. Dodatkowo
bezwarunkowy `Interlocked.Decrement` po `TryRemove` psuł licznik przy
podwójnym zwrocie.

### Before

Zwrot po dispose poola rzucał; licznik mógł zejść poniżej zera.

### After

- `ReturnAsync`: wpisowy fast-path `_disposed` (domknięcie connection,
  decrement tylko przy faktycznym `TryRemove`, zero dotykania semafora;
  idempotentny podwójny zwrot), sekcja enqueue+release pod `_idleLock`
  z re-checkiem `_disposed` w środku (serializacja z teardownem),
  `ReleaseSemaphoreSafe`/`ReleaseIdleLockSafe` połykające ODE.
- `DisposeAsync`: idempotentny przez `_disposeLock`; zbieranie `_active`
  z `TryRemove` + decrement (kto usunął wpis, ten jest właścicielem
  제 licznika — brak double-decrement z concurrent `ReturnAsync`).
- `RentAsync`: flaga `permitAcquired` + safe release; re-check `_disposed`
  po `WaitAsync`.

### Change

Poprawność; jeden lock na zwrot (poza ścieżką wierszy — pomijalny).

### Decision

**ACCEPTED.** Test: `ReturnAfterPoolDispose_DoesNotThrow_DisposesConnection`
(zwrot + podwójny zwrot po dispose: brak wyjątku, licznik wraca do 0).

## 2. MaxPoolSize race podczas maintenance (poprawność)

### Problem

`CleanupIdleAsync()` zdejmował wszystkie idle z `ConcurrentQueue` do
tymczasowej listy. Równoległy `RentAsync()` widział pustą kolejkę i tworzył
nowe physical connections mimo `_totalConnections == MaxPoolSize`.

### Before

Chwilowe przekroczenia limitu puli przy zbiegnięciu maintenance + rent.

### After

Atomowa rezerwacja slotu (`Interlocked.CompareExchange` w
`TryReserveConnectionSlot`; CAS udaje się tylko gdy wartość < max, więc
`_totalConnections` nigdy nie przekracza `MaxPoolSize`). Tworzą tylko
posiadacze rezerwacji (`RentAsync`, refill `minPoolSize` w maintenance);
wyjątek z `Open` oddaje rezerwację. Brak slotu + pusta kolejka = krótki
`Task.Delay(10)` + retry (maintenance odkłada wpisy bezzwłocznie; brak
deadlocka — maintenance nie potrzebuje permitów; analiza w kodzie).

### Change

Poprawność; pętla retry tylko w transjentnym oknie maintenance.

### Decision

**ACCEPTED.** Testy: deterministyczny cap (`CapsAtMaxPoolSize`),
konkurencyjny stress 32×2000 rezerwacji (nigdy > max, finał 0) oraz
`FailedOpen_ReleasesReservation` (8 równoległych rentów na zamknięty port —
licznik wraca do 0).

## 3. ReleaseResultStateForPooling (retained memory)

### Problem

Zwracane do poola connection trzymało ostatni result set: `RowValue[]`
(duże `string`/`object`), lazy row state, `NewPreparedStatement`
(metadata + string pools).

### Before

Idle connection pinowało pamięć ostatniego wyniku.

### After

`ReleaseResultStateForPooling()` (`NzConnection` + `NzCommand`): `Array.Clear`
na obu `RowValue[]` (instancje zachowane do reuse), wyzerowanie lazy state,
`NewPreparedStatement = null`. Wołane w `ReturnAsync` obok
`ReleaseTransientBuffers()`. Celowo bez zmian architektury lazy.

### Change

Retained-memory; koszt raz na zwrot (Clear tablicy, nie na wiersz).

### Decision

**ACCEPTED.** Test z 2× 1 MB stringów + `WeakReference`: po zwrocie oba
martwe (GC), statement null, bufory reusable zachowane
(`IsDBNullFast`/`GetValue` → `DBNull`, brak NRE).

## 4. Benchmark fast drain — uczciwy baseline

### Problem

Porównanie fast drain vs pełny odczyt z `GetValue()` zawierało koszt
boxingu — niesprawiedliwe wobec starego `Close()`, który dekodował, ale
nigdy nie wołał `GetValue()`.

### Before (pełny odczyt z GetValue)

- dimdate: ~7 ms / ~1130 KB. fact200k: ~37 ms / ~20320 KB.

### After — nowy baseline `Sync_FullDecode_NoGetValue` (dekodowanie jak legacy drain, bez GetValue) vs discard

- dimdate: legacy drain ~6 ms / ~17 KB → discard ~0 ms / ~15 KB
  (koszt samego dekodowania wyeliminowany w całości).
- fact200k: legacy drain ~32 ms / ~8 KB → discard ~10 ms / ~8 KB
  (**−69% CPU**; pozostałe ~10 ms to czysty transfer socketu do RFQ;
  alokacje równe — zysk to czyste CPU).

### Decision

**ACCEPTED (fast drain zostaje; liczby powyżej to rzetelniejszy pomiar).**

---

## 5. NzBulkCopy benchmark (opt-in)

`BulkCopyPerformanceLiveTests.CompareExternalTableBulkCopyWithRowByRowFallback`
compares insertion of 10,000 rows through the external-table transfer against
the `BulkInsert=False` row-by-row fallback. It reports elapsed time and the
observed speedup; no appliance result is recorded here because the benchmark
requires a live Netezza instance.

Run it explicitly:

```powershell
$env:NZ_BULK_COPY_BENCHMARK = "1"
dotnet test .\src\JustyBase.NetezzaDriver.Tests\JustyBase.NetezzaDriver.Tests.csproj `
  -c Release `
  --filter "FullyQualifiedName~BulkCopyPerformanceLiveTests"
```

The regular integration-test run returns immediately from this benchmark
unless `NZ_BULK_COPY_BENCHMARK=1` is set.

---

## DO NOT TOUCH WITHOUT PROFILING

Po powyższych poprawkach driver uznaje się za architektonicznie domknięty:
koszty sieciowe > dekodowanie > alokacje per-wiersz, hot pathy na poziomie
Npgsql. Dalsze zmiany wyłącznie z pomiarem (replay fixture + MemoryDiagnoser).
Zakazane bez profilowania: `NzReadBuffer`, konwersje numeryczne, gettery
prymitywne, `GetFieldValue<T>`, parameter rendering, lazy decoding,
`SequentialAccess`, `ValueStringBuilder`, ownership ArrayPool.

---

# Pool lifecycle/cancellation pass (2026-10-04, cz. 3)

Czysto correctness/lifecycle w `NzConnectionPool`. Zero zmian w
`NzReadBuffer`, dekodowaniu `RowStandard`, fast drain, `Numeric`,
`GetFieldValue<T>`, parameter rendering, lazy decoding, `SequentialAccess`,
`ValueStringBuilder`, ścieżkach ArrayPool. Unit: **139 passed, 0 failed**
(było 135; +4 nowe testy).

## P1a. CleanupIdleAsync gubił connections przy cancellation

### Problem

`ThrowIfCancellationRequested()` stał PO zdjęciu wpisu z `_idle`, a
re-enqueue/dispose dopiero za pętlą — cancel w środku gubił physical
connections z trackingu (bez właściciela, licznik zawyżony).

### Fix

Anulowanie może już tylko *zapobiec rozpoczęciu* draina
(`WaitAsync(token)`); po zdjęciu wpisu rozliczenie jest synchroniczne
i bez punktów anulowania (klasyfikacja + requeue/dispose deterministyczne).

### Test

`Maintenance_CancelledToken_LosesNothing`: 50× naprzemiennie anulowany/żywy
maintenance na 3 idle connections — za każdym razem
`Idle + Active == Total`, nic nie ginie.

## P1b. Leak rezerwacji po udanym Open w maintenance

### Problem

`TryReserve → Open OK → WaitAsync(_idleLock) rzuca OCE/ODE` = utworzone
połączenie bez dispose + rezerwacja bez release (`_totalConnections`
trwale zawyżone).

### Fix

Nowa metoda `TryCreateAndParkIdleAsync` z regułą ownership w try/finally:
sukces = parkowanie (rezerwacja staje się żywym połączeniem), każda inna
ścieżka = `DisposeConnectionAsync` + `ReleaseReservation`. Flaga `parked`,
pojedynczy punkt cleanupu. Do tego hook testowy `BeforeParkIdleForTests`.

### Test

`MaintenanceRefill_CancelAfterOpen_DisposesAndReleases`: rezerwacja → udany
Open (replay) → deterministyczny cancel przed enqueue (bramka TCS) →
connection `Closed`, `TotalConnections` wraca do poprzedniej wartości.

## P2. Współdzielony teardown DisposeAsync

### Problem

Drugi równoległy `DisposeAsync()` wracał natychmiast po fladze `_disposed`,
zanim pierwszy skończył maintenance shutdown / Clear / reap / dispose
prymitywów — zakończenie nie oznaczało domknięcia puli.

### Fix

Pierwszy caller tworzy jeden `DisposeCoreAsync()` Task (`_disposeTask`),
każdy kolejny awaituje ten sam Task. Teardown dokładnie raz
(`DisposeCoreRunCount == 1`), brak double-dispose/decrement/deadlocków,
równoległy `ReturnAsync` bezpieczny jak wcześniej.

### Test

`ConcurrentDisposeAsync_AllAwaitFullTeardown_ExactlyOnce`: 8 równoległych
dispose, potem `Total == Active == Idle == 0`, rent rzuca ODE.

## Dodatkowe znaleziska stresu (naprawione w tym passie)

- **Wiszący waiter (root cause hanga):** udowodnione empirycznie, że
  `SemaphoreSlim.Dispose()` nigdy nie kończy zaparkowanego `WaitAsync`.
  `RentAsync` (semaphore) i sekcja enqueue w `ReturnAsync` (`_idleLock`)
  mogły wisieć w nieskończoność przy teardown. Fix: `RentAsync` czeka na
  linked token (caller + `_disposeCts`), sekcja enqueue na
  `_idleLock.WaitAsync(_disposeCts.Token)` z obsługą OCE jak teardown.
- **Kluczowanie `_active` po Pid:** wszystkie replay connections mają
  `Pid == -1` (brak BackendKeyData) — wpisy nadpisywały się, licznik
  rozjeżdżał się w stresie. Zmiana na klucz po referencji (`NzConnection`,
  brak nadpisanego `Equals`), każdy physical connection ma własny slot.

## Stress test

`PoolLifecycle_Stress_RentReturnMaintenanceCancelDispose` (replay):
6 workerów rent→częściowy odczyt→return, 2 maintenance z losową
kancelacją, 4 równoległe `DisposeAsync` w trakcie pracy. Finał:
`Total == Active == Idle == 0`, `DisposeCoreRunCount == 1`, zero wyjątków
(`ReturnAsync` nie rzuca nawet ODE), zero deadlocków (~2 s + teardown).

---

## DO NOT TOUCH WITHOUT PROFILING.

---

# Pool atomicity/lifecycle pass (2026-10-04, cz. 4)

Mały correctness pass w `NzConnectionPool`. Zero zmian w readerze,
dekodowaniu, protokole, `NzReadBuffer`, `Numeric`, `GetFieldValue<T>`,
parameter rendering, lazy, `SequentialAccess`, `ValueStringBuilder`,
ArrayPool. Unit: **141 passed, 0 failed** (było 139; +2 nowe testy).

## 1. RentAsync: rejestracja active zsynchronizowana z teardownem

### Problem

Po udanym `CreateConnectionAsync` (lub pobraniu z idle) rejestracja
`_active.TryAdd` była bez synchronizacji. Raczej: Open kończy się, a
`DisposeAsync` zdąży zrobić reap + zamknąć primitives, po czym rent dodawał
świeży wpis i zwracał connection z martwej puli — `TotalConnections == 1`
po zakończeniu dispose.

### Fix

`TryRegisterActive(NzConnection)` pod `_disposeLock`: jeśli `_disposed` —
`false`. Używane dla nowego connection i dla kandydata z idle. Przy
porażce: `DisposeConnectionAsync` + `ReleaseReservation`/decrement +
`ObjectDisposedException`.

### Test

`Rent_OpenCompletesAfterDispose_DoesNotRegister_NoLeak` (replay + hook
`BeforeRegisterActiveForTests`): Open sukces, wstrzymanie przed rejestracją,
teardown do końca, zwolnienie → rent rzuca ODE, connection `Closed`,
`TotalConnections == 0`.

## 2. DisposeAsync czeka na rozpoczęte ReturnAsync

### Problem

`ReturnAsync` od razu `_active.TryRemove`, potem rollback i oczekiwanie na
`_idleLock`. `DisposeAsync` (widzące puste `_active`) mogło zakończyć się,
gdy return wciąż trzymał physical connection i licznik.

### Fix

`_inFlightReturns` + `_returnsDrained` TCS; `ReturnAsync` inkrementuje na
wejściu, dekrementuje w `finally` (przy 0 → `TrySetResult`).
`DisposeCoreAsync` po `Cancel()` i czeka: `cancel → maintenance → wait
in-flight returns → Clear idle → reap active → dispose primitives`.
Rollback w returnie dostał `_disposeCts.Token`, żeby teardown nie czekał na
długi rollback.

### Test

`DisposeAsync_WaitsForInFlightReturn` (hook `BeforeReturnCleanupForTests`):
return wisi w połowie cleanupu, dispose nie kończy się przed zwolnieniem;
po zwolnieniu `Total == Active == Idle == 0`, `DisposeCoreRunCount == 1`.

## 3. (P2) Brak linked CTS przy `CancellationToken.None`

### Problem

`RentAsync` zawsze robił `CreateLinkedTokenSource(cancellationToken,
_disposeCts.Token)` → CTS + registrations na każdy checkout.

### Fix

Gdy `!cancellationToken.CanBeCanceled`, `rentToken = _disposeCts.Token`
bez alokacji; linked CTS tworzony tylko dla tokenu callera (i zwalniany w
`finally`).

### Benchmark (`PoolRentBench`, replay, ShortRun, `MemoryDiagnoser`)

| Wariant | Mean | Allocated |
|---|---:|---:|
| `Rent+Return (CancellationToken.None)` (new) | 233.2 ns | **152 B** |
| `Rent+Return (cancelable → linked CTS)` (old path) | 297.1 ns | 232 B |

### Change

Common path (None): **−80 B i ~−64 ns na Rent+Return** (~35% alokacji
checkout). Wartość zależna od maszyny; liczy się kierunek i brak CTS.

### Decision

**ACCEPTED.**

---

## DO NOT TOUCH WITHOUT PROFILING.

---

# Pool return-barrier fix (2026-10-04, cz. 5)

Jeden realny P1 wskazany w review. Unit: **142 passed, 0 failed** (było 141;
+1 regresyjny test). CI (`.github/workflows/ci.yml`) uruchamia
`--filter "Category=Unit"` na push do `master`.

## Problem

`_returnsDrained` był **jednorazowym** `TaskCompletionSource`. Po pierwszym
cyklu Return `TrySetResult()` zostawiał go completed na zawsze, więc kolejny
`DisposeAsync` widzący `_inFlightReturns > 0` awaituje **już ukończony** Task
i idzie dalej, mimo że drugi `ReturnAsync` wciąż trwa. Dodatkowo istniał
race `0 → Return`: `DisposeCoreAsync` mógł odczytać `_inFlightReturns == 0`
tuż przed inkrementacją returnu.

## Fix

Bariera przeniesiona pod ten sam `_disposeLock`, który ustawia `_disposed`:

- `TryBeginReturn()`: pod lockiem — jeśli `_disposed` → `false` (return idzie
  ścieżką bezpośredniego zamknięcia, nie jest liczony); przy `0 → 1` tworzy
  **świeży** TCS.
- `EndReturn()`: pod lockiem dekrement; przy `0` przechwytuje TCS i zeruje
  pole; `TrySetResult` poza lockiem.
- `DisposeAsync()`: pod lockiem ustawia `_disposed` i **przechwytuje**
  `_returnsDrained?.Task` (dokładny zbiór rozpoczętych returnów), przekazuje do
  `DisposeCoreAsync`, który go awaituje.

Ustawienie `_disposed` i `TryBeginReturn` pod tym samym lockiem zamyka race
`0 → Return`; świeży TCS na każdy cykl zamyka bug jednorazowości.

## Test

`DisposeAsync_WaitsForInFlightReturn_AfterEarlierReturnCycle` (replay):
1. pełny cykl rent/return (stara bariera byłaby już zużyta) →
2. rent ponownie → 3. drugi return zatrzymany w `BeforeReturnCleanupForTests`
→ 4. `DisposeAsync` → 5. **nie kończy się** → 6. zwolnienie →
7. dispose kończy się → 8. `Total == Active == Idle == 0`,
`DisposeCoreRunCount == 1`. Test zawsze zwalnia hook w `finally`, więc
regresja kończy się szybkim `Assert`, nie zawieszeniem.

Weryfikacja mutacyjna: tymczasowe pominięcie awajtu bariery w
`DisposeCoreAsync` powoduje natychmiastowy fail testu; przywrócenie → zielono.

## Decision

**ACCEPTED.**

---
---

# Pool teardown-hang fixes (2026-10-04, cz. 6)

Motywacja: CI (ubuntu + windows) wisiał 46+ minut na suite — lokalnie
(16 rdzeni) wszystko przechodziło w 3 s. Winne były dwa niezależne problemy,
oba znalezione dumpami hangów i testem stresu.

## 1. Osierocone waitery przy Dispose semaforów (P0)

### Problem

Udowodnione empirycznie mini-repro: `SemaphoreSlim.Dispose()` **nigdy nie
kończy zaparkowanego `WaitAsync`** — odlinkowuje węzły z kolejki bez ich
kompletowania (w dumpie: żywe łańcuchy `RentAsync → TaskNode` przy
`m_waitCount=0, m_asyncHead=null`). Każdy wait z żywym tokenem w momencie
teardown wisiał na zawsze.

### Fix

- Wszystkie poolowe czekania podpięte pod lifetime (`RentAsync`, sekcja
  enqueue w `ReturnAsync`, drain/refill w `CleanupIdleAsync`, parkowanie
  w `TryCreateAndParkIdleAsync`).
- `ClearAsync` rozbity: publiczny obserwuje teardown (fail-fast po dispose),
  wewnętrzny `ClearAsyncCore(None)` tylko dla `DisposeCoreAsync`.
- **Semafory nie są już disposowane w teardown** (udokumentowane w kodzie):
  skoro żaden waiter nie może zostać osierocony, a wszystkie kończą się
  przez tokeny/sygnalizację, disposal wnosił tylko ryzyko hanga.
  `AvailableWaitHandle` nie jest nigdzie używany, więc nie ma wycieku
  natywnych zasobów.

## 2. NRE zamiast typowanego błędu przy reap w trakcie odczytu

### Problem

Teardown wyrywał socket spod trwającego draina/kwerendy: `_readBuffer == null`
→ surowy `NullReferenceException` (m.in. `SkipRowStandardPayloadAsync`).

### Fix (tylko lifecycle, zero zmian dekodowania)

- `ThrowIfDisposed()` na wejściu 4 wariantów `DoNextStep*` → typed
  `NetezzaException("Connection is closed.")` (drainy już go łapią i kończą
  czysto).
- Lokalny null-check bufora w 4 helperach discard (`SkipRowStandard*`,
  `SkipDataRow*`) na wypadek reapa w środku kroku.
- Zachowanie przed dispose bez zmian; żaden test nie zależał od NRE.

## 3. Test stresu odporny na mało rdzeni i teardown

- Workery w pełni asynchroniczne (synchroniczne `Read()` w tym samym procesie
  co serwer replay głodziło pool wątków na 1–2 rdzeniach).
- Workery tolerują aborty kwerend spowodowane teardownem — ale **tylko** gdy
  teardown faktycznie wystartował (`IsDisposed`), inaczej rethrow.
- Joins ograniczone `WaitAsync(90 s)`: regresja failuje zamiast wieszać CI.

## Wyniki

- Stress: **1 / 2 / 4 CPU → pass w ~2 s** (wcześniej hang > 90 s na ≤2).
- Full Unit: **142/142** na 1 CPU i pełnym CPU.
- CI (`ci.yml`, ubuntu + windows) odblokowane — wcześniejsze runy wisiały
  w kroku Unit tests.

## Decision

**ACCEPTED.**

---

## STOP — DO NOT TOUCH WITHOUT PROFILING.

---

# net11.0 target + net10 vs net11 replay comparison (2026-10-24)

## Target change

- `JustyBase.NetezzaDriver`: `TargetFrameworks` = `net8.0;net9.0;net10.0;net11.0`,
  `Microsoft.Extensions.Logging.Abstractions` `11.0.0-rc.2.26504.105` for `net11.0`
  (RC pin; move to stable at .NET 11 GA).
  → Since 1.11.1 this is stable `11.0.0`; the .NET 11 SDK prunes the reference, so
  the `net11.0` dependency group is empty in the published nuspec.
- `TestSupport`, `Tests`, `Benchmarks`: `net10.0;net11.0` (benchmarks need the
  net11.0 host to compare runtimes).
- `BenchmarkDotNet` `0.15.8` -> `0.16.0-preview.2` (benchmarks project only):
  0.15.8 throws `NotImplementedException: GetRuntimeVersion not implemented for
  NotRecognized` on the net11 host; preview.2 recognizes it.
- `ci.yml`: `setup-dotnet` installs `10.0.x` and `11.0.x`.
- Unit: **144 passed, 0 failed on both `net10.0` and `net11.0`**.

## Comparison method (JIT, not NativeAOT)

`ReplayReaderBench` (loopback `NzReplayServer`, no DB latency) under
`dotnet run -c Release -f net10.0|net11.0`, `ShortRunJob`, `MemoryDiagnoser`,
BDN 0.16.0-preview.2. `PublishAot` was set to `false` for these runs only
(repo keeps `true`): with `true`, BDN's generated project goes through full
ILC publish (~80 s per build) on both runtimes. Results below are JIT.

## Numbers (Mean, ShortRun N=3 — noisy, see caveat)

| Benchmark | DimDate net10 | DimDate net11 | Fact net10 | Fact net11 |
|---|---:|---:|---:|---:|
| full decode, no GetValue | 1231 us | 1174 us (-5%) | 31.1 ms | 23.6 ms (-24%) |
| Sync_GetValue | 1795 us | 1665 us (-7%) | 89.1 ms* | 32.4 ms |
| Sync_GetValue_Lazy | 1945 us | 1957 us (+1%) | 50.0 ms | 37.9 ms |
| Async_GetValue | 3248 us | 2244 us | 54.6 ms | 52.9 ms |
| Allocated | identical | identical | identical | identical |

\* net10 `Sync_GetValue` Fact 89 ms (StdDev 4.9 ms) contradicts the same
machine's steady ~30 ms in the 15-iteration harness and the net11 32 ms run;
ShortRun N=3 on a shared loopback server in WSL is load-sensitive. Do not
read the 89->32 ms delta as a 2.7x runtime effect.

## Reading

- Allocations are identical across runtimes (same code, same pooling).
- Pure-decode benches (`no GetValue`) trend faster on net11 (-5% dimdate,
  -24% fact); consistent with the .NET 11 JIT bounds-check-elision shapes
  (`data.Length >= CNS` + `Slice(CNS)`) that our row loop uses, but inside
  ShortRun noise — treat as "no slower, possibly faster", not a fixed ratio.
- No benchmark regressed outside noise except the tainted 89 ms cell above.
- Decision: **ACCEPTED** (net11.0 target stays; BDN preview reverts to stable
  0.16 when released).

## STOP — DO NOT TOUCH WITHOUT PROFILING.

---

# Live-data string/numeric decode pass (2026-11-10)

Motivation: the existing `fact200k` replay fixture has low-cardinality strings
(UNITSIN/OUT/BALANCE repeat in runs), so it overstates string-pool benefits and
never reaches the pool cap. This pass was profiled and confirmed on the live
`JUST_DATA.PERF.EVENTS_400K` table (400,000 rows x 9 columns: BIGINT, INTEGER,
TIMESTAMPTZ, NUMERIC(12,2), NUMERIC(12,4), SMALLINT, VARCHAR(9),
VARCHAR(12), VARCHAR(40)); SKU and NOTE are high-cardinality.

Environment: Windows 11, AMD Ryzen 7 7840HS, .NET 11.0.0 JIT, loopback Netezza
on localhost. BenchmarkDotNet 0.16.0-preview.2 `ShortRunJob` + `MemoryDiagnoser`
for absolute numbers; per-change decisions used an interleaved A/B harness that
swaps the pre-built driver DLL between runs (same process shape, alternating
order, medians of 3-4 rounds). That avoids BDN build/runtime drift between
baseline and change.

Profiling method: `dotnet-trace` sample profiler on the replay workloads,
inclusive/exclusive `topN`, plus temporary counters for `Stream.Read` calls and
destructive variants that skip one decode step at a time to attribute cost.
Main-thread split before the pass (fact200k replay): `ParseDbosTupleData`
~38-47%, socket reads ~23-27%. On EVENTS_400K the 40.9 MB response costs
~20.6 ms in the drain path (framing only), so decode above that floor was the
target.

## Findings that drove the changes

- **NUMERIC decode was the single largest per-row cost on fact200k.** Replacing
  the value with `0m` (keeping the surrounding loop) dropped full decode from
  ~29.5 ms to ~20.0 ms. The decimal conversion itself is ~15 ns; the rest was
  the `try/catch` around it creating an EH region inside the per-field loop,
  which forces loop state out of registers and blocks caller optimizations.
- **The string pool kept hashing after its cap.** `Sylvan.GetString` checked
  `count >= MaxEntries` only *after* computing the hash and walking bucket
  chains. On EVENTS_400K's SKU column (400k mostly-unique values, cap reached
  at 4096) that was pure per-value overhead; moving the check before the hash
  cut EVENTS decode by ~23%.
- Repeated values were transcoded from bytes to UTF-16 and hashed before the
  existing char-level last-hit cache could answer. A byte-level last-hit check
  removes that work for runs of equal values (dimdate, status flags).
- The row null bitmap divided/modulo'd the physical field number for every
  column and re-tested `NullsAllowed` twice. The byte offset and mask are now
  precomputed once per result set.
- EVENTS_400K `Sync_GetValue` allocates 104 MB/op (3.6M boxed values); the
  client CPU win does not change allocations. End-to-end wall time on the live
  server stays ~293-298 ms because backend transfer/execution dominates.

## P1. NUMERIC decode moved out of the row loops

### Before

`ParseDbosTupleData` and `DecodeField` contained the whole NUMERIC case,
including `try { Numeric.GetCsNumeric(...) } catch (OverflowException) ...`
inside the per-field loop.

### After

`DecodeNumericField` (`[MethodImpl(MethodImplOptions.NoInlining)]`) owns the
conversion and both catch clauses; the switch case is one call. Same behavior:
overflow falls back to exact text, other conversion exceptions are wrapped in
`InvalidCastException`, debug logging unchanged. The lazy decoder uses the same
helper.

### Change (interleaved A/B, replay)

- fact200k full decode: `28.6 ms -> 19.8 ms` (~`-31%`).
- EVENTS_400K full decode: `96.9 ms -> 89.6 ms` (`-7.6%`) on top of the other
  accepted changes; the effect is larger on schemas with more NUMERIC columns.

### Decision

**ACCEPTED.**

## P2. String pool: cap before hash + byte-level last hit

### Before

- `count >= MaxEntries` was checked after hash/bucket walk, so capped,
  high-cardinality columns paid hash + `SequenceEqual` probing for every value
  and then allocated anyway.
- `GetString(ReadOnlySpan<byte>, Encoding)` always called
  `encoding.GetMaxCharCount`, `GetChars` and the char-level hash before the
  last-hit cache could return.

### After

- The cap check runs immediately after the cheap char-level last-hit check and
  before hashing. Above the cap values are allocated, not interned (documented
  trade-off); equality and the returned text are unchanged.
- The byte overload caches the encoded bytes of the current last hit (plus the
  encoding identity) and returns the interned string on a byte-exact match
  without transcoding or hashing. It only tracks values that were actually
  interned, so a unique column pays no extra copy.

### Change (interleaved A/B, replay)

- Byte last hit alone: dimdate `1.22 -> 1.13 ms` (`-7%`), fact200k
  `29.5 -> 28.7 ms` (`-2.6%`); EVENTS_400K changes little (unique SKUs).
- Cap-before-hash on EVENTS_400K: decode `97.4 -> 75.0 ms` (`-23%`),
  `GetValue` `117.7 -> 92.6 ms` (`-21%`).
- Low-cardinality fixtures: no regression (dimdate/fact200k improved).

### Decision

**ACCEPTED.** The cap behavior is covered by `StringPoolTests`
(interned below cap, correct-but-not-interned above cap; encoding isolation for
the byte cache).

## P3. Precomputed null-bitmap location

### Before

Per field: signed `/ 8` and `% 8` plus a second `NullsAllowed` nullable check.

### After

`DbosTupleDesc.ComputeNullTest` maps the physical field number to a byte offset
and mask once while parsing the descriptor; `ColumnIsNull` is two array reads
and a byte test. Corrupt/negative field numbers still fail the payload bounds
check (no unsafe access).

### Change (interleaved A/B, same code except this change)

- EVENTS_400K decode: `78.6 -> 77.9 ms` (`-1.7%`), fact200k decode
  `20.8 -> 20.1 ms` (`-3.6%`); every A/B round favored the precomputed version.

### Decision

**ACCEPTED.**

## P4. Value reuse verification (test-only)

### Finding

String deduplication already happens per column inside `Sylvan`: below its
entry cap, repeated wire bytes return the interned `string` instance, and the
byte-level last-hit check answers runs of equal values without transcoding.
`DateTime` and `decimal` are value types, so repeated DATE/TIMESTAMP/NUMERIC
cells are copied, not shared, and there is no allocation to remove.

The missing piece was a regression guard at the reader level.

### After

`NzReplayTests.Replay_Fact200k_ReusesRepeatedStrings` replays the shared
`fact200k.nzreplay.gz` capture and asserts `Assert.Same` for repeated strings
in every string column, so a future change cannot silently disable the pool or
allocate per row. `Replay_Events50k_SharesRepeatedStatusValues` does the same
for the recorded `PERF.EVENTS_400K` projection, and `ValueCacheLiveTests`
checks the live `PERF.EVENTS_400K` STATUS column plus every row of
`ADMIN.FACTPRODUCTINVENTORY`.

### Decision

**ACCEPTED (test-only).** No driver behavior changed.

## Combined result and live confirmation

Byte-exact replay of the live EVENTS_400K response (40.9 MB, 400k x 9), so the
same data distribution with no server noise. Medians of interleaved rounds,
baseline vs final:

| Scenario | Baseline | Final | Change |
|---|---:|---:|---:|
| EVENTS_400K full decode | 102.7 ms | 77.1 ms | **-25.0%** |
| EVENTS_400K GetValue all cols | 124.3 ms | 100.1 ms | **-19.5%** |
| fact200k full decode | 27.4 ms | 19.2 ms | **-30.0%** |
| dimdate full decode | 1.15 ms | 1.00 ms | **-13.1%** |

Live `JUST_DATA.PERF.EVENTS_400K` on localhost, same A/B method, 20 scans per
round, process CPU per scan (client cost; wall time is server-bound):

| Access pattern | Baseline CPU/op | Final CPU/op | Change | Wall time |
|---|---:|---:|---:|---:|
| typed getters | 139.3 ms | 108.1 ms | **-22.4%** | ~294 -> ~291 ms |
| GetValue all cols | 151.8 ms | 125.0 ms | **-17.6%** | ~298 -> ~295 ms |

BDN on the current build (live, ShortRun) for absolute reference:

| Method | Mean | Allocated |
|---|---:|---:|
| `Sync_GetValue` | 297.7 ms | 104.07 MB |
| `Sync_FullDecode_NoGetValue` | 294.5 ms | 43.04 MB |
| `Sync_Typed` | 292.7 ms | 43.04 MB |

The live wall time is dominated by transfer/backend execution; the driver-side
win is the ~18-22% CPU reduction, which matters most for parallel readers and
CPU-constrained hosts.

New benchmark: `LiveEvents400kBench` (`src/JustyBase.NetezzaDriver.Benchmarks`).

```bash
dotnet run -c Release --project src/JustyBase.NetezzaDriver.Benchmarks --framework net11.0 -- \
  --filter '*LiveEvents400kBench*'
```

## Rejected / not touched

- **Read buffer size / socket buffers.** A 256 KB read buffer moved fact200k
  decode by ~1 ms (within run noise); explicitly setting 64 KB socket buffers
  caused long tail stalls on loopback. Kept the existing 64 KB default.
- **Date/time conversion.** Not large enough on EVENTS_400K to justify a
  separate change in this pass.
- **Allocation reduction for `GetValue`.** Boxing 3.6M values is API-inherent;
  memory per op is unchanged.
- `NzReadBuffer`, `SequentialAccess`, lazy architecture, parameter rendering,
  `ValueStringBuilder`, ArrayPool ownership: not changed.

## STOP - DO NOT TOUCH WITHOUT PROFILING.

# P2 maturity pass (2026-11-22)

This pass targeted documentation, repository hygiene and a small set of
measurable improvements. The only accepted code-path optimization is metadata
caching; a reader-loop micro-optimization was measured and rejected.

Environment: BenchmarkDotNet 0.16.0-preview.2, `ShortRunJob`, .NET 10.0.15,
X64 NativeAOT, Windows 11, AMD Ryzen 7 7840HS. Replay fixture
`dimdate.nzreplay.gz` (3652 rows x 19 columns), loopback server, no appliance.

```powershell
dotnet run -c Release -f net10.0 --project src\JustyBase.NetezzaDriver.Benchmarks -- `
  --filter "*Sync_GetColumnSchema*DimDate*"
```

## Accepted: cache `GetColumnSchema()`

### Problem

`GetSchemaTable()` already cached its `DataTable`, but `GetColumnSchema()`
rebuilt a `List<DbColumn>` and 19 `NzDbColumn` instances on every call. ORMs and
schema browsers can call both APIs repeatedly on the same reader.

### After

The first call builds the immutable collection for the current result set;
later calls return the same `ReadOnlyCollection<DbColumn>` and the same
`NzDbColumn` instances. There is no public mutation path: the extended
properties use internal setters and the base `DbColumn` properties are
read-only.

### Measurement

`Sync_GetColumnSchema` calls `GetColumnSchema()` 100 times on one open reader.

| Revision | Mean | Allocated |
|---|---:|---:|
| Before | 418.9 us | 427.61 KB |
| After | 237.2 us | 19.2 KB |
| Change | **-43.4%** | **-95.5%** |

The first call still allocates the 19-column graph; the benchmark isolates the
repeated-call path. `ShortRun` has a wide confidence interval, so treat the
absolute mean as indicative; the allocation reduction is deterministic. Use
`--job medium` before using these numbers for a release decision.
`NzDataReader` also implements `IDbColumnSchemaGenerator`,
so the standard `DbDataReaderExtensions.GetColumnSchema` path now returns the
same cached native `NzDbColumn` objects instead of building `DataRowDbColumn`
wrappers from `GetSchemaTable`. Both schema caches are invalidated when
`NextResult()` advances to another result set; a replay test covers the
`A` / `B,C` / `D` result sets in `multi_result.bin`. A regression test asserts
reference identity across synchronous and asynchronous calls
(`AdoNetComplianceTests`).

### Decision

**ACCEPTED.**

## Rejected: direct row access in `GetValues`

`GetValues(object[])` called the public `GetValue(int)` per column, repeating
`ValidateCanRead`/`ValidateOrdinal`. A direct `_nzCommand.GetValue(i).GetValue()`
loop was measured to remove those checks:

| Revision | Mean (DimDate) | Allocated |
|---|---:|---:|
| Public `GetValue` loop | 1.823 ms | 1.1 MB |
| Direct row access | 1.819 ms | 1.1 MB |

The difference is well inside run noise; boxing still dominates. The change was
reverted. `Sync_GetValues` / `Sync_GetValues_Lazy` remain as benchmarks so a
future allocation-reduction attempt has a baseline.

# Async read fast path (2026-11-23)

This pass targeted the asynchronous reader. The baseline showed that
`Async_GetValue` was roughly twice as slow as the synchronous path on the same
replay fixture, even though the socket data was already buffered. Profiling
with `dotnet-trace` (sampled thread time) showed the per-row async chain
(`ReadAsync` -> `DoNextStepAsync` -> `ReadNextResponseByteAsync` ->
`ReadByteAsync` -> `EnsureAsync` and the matching length reads) rather than the
row decoder: `ParseDbosTupleData` was only a few percent of samples while the
async state-machine `MoveNext` frames dominated the client-side work.

## Accepted: parse complete buffered row messages synchronously in `ReadAsync`

### After

`NzConnection.TryPeekBufferedMessage()` inspects the next backend message only
when its type byte is still pending and the complete message is in
`NzReadBuffer`. `NzDataReader.ReadAsync` uses that to run the normal synchronous
`DoNextStep` for complete `RowStandard`/`DataRow` messages. Control messages,
result-set boundaries, oversized rows and buffer refills still use the
asynchronous path, so cancellation, protocol framing and ADO.NET semantics are
unchanged. Frame sizing is type-specific: `DataRow` uses the length word at
offset 5, while `RowStandard` uses the DBOS payload word at offset 9 (the
`rowLength` word at offset 5 is not consumed by the parser and is not
cross-checked against it). A response buffer holds ~1000 rows, so nearly all
row reads avoid the async state machines; only the per-buffer refill does I/O
asynchronously.

### Measurement

Interleaved A/B (same harness, alternating the pre-built baseline and changed
driver DLL, medians; no BDN build/runtime drift). Windows 11, AMD Ryzen 7
7840HS, loopback replay, `fact200k.nzreplay.gz` (200000x7):

| Runtime | Baseline | After | Change |
|---|---:|---:|---:|
| .NET 10, Async `GetValue` | 55.8-63.5 ms | 29.1-31.3 ms | **~50% faster** |
| .NET 11, Async `GetValue` | 36.1-44.3 ms | 29.0-32.8 ms | **~13-35% faster** |
| .NET 10, Async DimDate 3652x19 | 10.7-11.5 ms | 5.5-9.4 ms | **~18-40% faster** |

`events50k.nzreplay.gz` (50000x9, the high-cardinality EVENTS projection) was
added to `ReplayReaderBench` as an additional replay scenario. Interleaved
harness A/B: `103.2-104.5 ms -> 74.1-75.0 ms` (**~28% faster**), allocations
unchanged (13604 KB). A quick BDN A/B (`WarmupCount=1`, `IterationCount=2`)
measured `Async_GetValue` `25.184 ms -> 17.959 ms` (**-28.7%**), also with
unchanged allocations.

BenchmarkDotNet `ShortRun` on the same fixture (NativeAOT, .NET 10.0.15) shows
the same direction; the absolute means have a wide confidence interval:

| Method | Baseline | After |
|---|---:|---:|
| `Async_GetValue` DimDate | 2.676 ms | 1.912 ms |
| `Async_GetValue` Fact200k | 79.380 ms | 42.085 ms |

Allocations are unchanged (the values and strings are the same); the win is
client CPU and latency. The synchronous path was not touched: `Sync_GetValue`
stayed at ~27 ms on fact200k.

Live EVENTS_400K is server/transfer-bound, so the client-side effect is
smaller there. After switching the benchmark projection to `ORDER BY
T1.EVENT_ID`, a one-iteration BDN smoke run measured `Sync_GetValue` at
389.2 ms and `Async_GetValue` at 364.6 ms; that is directional only, not a
release-grade comparison. The win is removed async machinery, not server time.

### Decision

**ACCEPTED.** Regression coverage: `Replay_Fact200k_AsyncRead_ReturnsExpectedRows`
reads the full 11.4 MB fixture through `ReadAsync`, crossing the 64 KB buffer
boundary, and the existing async replay/pool tests pass on both TFMs.

## BlazingFastDotnet skill pass (2026-12-12): no accepted changes

Process per the BlazingFastDotnet skill (measure baseline first, profile to
find the actual bottleneck, one change at a time, keep only measurable
wins). Environment: BenchmarkDotNet 0.16.0-preview.2, `ShortRun`/`MediumRun`,
.NET 10.0.15, X64 NativeAOT, Windows 11, AMD Ryzen 7 7840HS. Replay fixtures
over loopback (no appliance; the local NPS 7.2.1 lab went offline mid-pass).

### Baseline (before any change)

`Sync_GetValue` (`ReplayReaderBench`, ShortRun): DimDate 1.916 ms,
Fact200k 37.99 ms, Events50k 17.36 ms; `Sync_FullDecode_NoGetValue`
(decode only, no boxing): DimDate 1.457 ms / 20.31 KB allocated,
Fact200k 31.50 ms / 12.03 KB. MediumRun clean-machine baseline for
DimDate `Sync_GetValue`: 1.799 ms ± 0.041; Fact200k: 37.29 ms ± 0.48.

### Profile

`dotnet-trace` (default sampled-thread-time profile, 12 s) over a
25-second full-decode loop (fact200k, no `GetValue`): ~66% of samples are
thread-pool/IO idle (the replay server shares the process), so wall time is
loopback-transfer bound. The top client-side exclusive cost is
`ParseDbosTupleData` (3.24% exclusive, 4.94% inclusive), then
`NzReadBuffer.EnsureSlow` (1.25%) and `GetStandardString` (1.04%). No
contention, no GC pressure (decode path allocates ~12 KB per 200k-row
operation), no thread-pool starvation in the read path.

### Rejected: hoist descriptor arrays into locals in `ParseDbosTupleData`

Caching the `DbosTupleDesc` arrays and inlining the null-bitmap /
field-location / size / type lookups (six array loads per field through
`_tupdesc` replaced by locals):

| Scenario | Baseline | After | Change |
|---|---:|---:|---:|
| DimDate `Sync_GetValue` (Medium) | 2.043 ms | 2.019 ms | −1.2% (within noise) |

The JIT already inlines the small helpers; no measurable win. Reverted.

### Rejected: `BinaryPrimitives.Read*LittleEndian` for field reads

Replacing `BitConverter.ToUInt16/ToInt32/ToInt64/ToInt16/ToDouble/ToSingle`
(field payloads) and the length-prefix read in
`FillVariableFieldOffsets` with the `BinaryPrimitives` little-endian span
reads (one fewer slice/bounds check per varying field), measured as two
separate steps (length reads first, then the typed reads):

| Scenario | Baseline (Medium) | After | Change |
|---|---:|---:|---:|
| DimDate `Sync_GetValue` | 1.799 ms | 1.744–1.781 ms | −1.0%…−3.0% (borderline) |
| Fact200k `Sync_GetValue` | 37.29 ms | 38.29 ms | +2.7% (within noise, wrong direction) |

Inconsistent across scenarios and inside run-to-run noise on this machine;
both forms lower to the same unaligned loads on x86. Reverted — no
measurable win to keep.

### Conclusion

No code change accepted in this pass. The decode path is already
allocation-free in the no-`GetValue` case (12–20 KB per multi-megabyte
operation) and transfer-bound against the replay server; remaining
client cost is the API-inherent boxing in `GetValue` plus the unavoidable
per-field descriptor indexing the JIT already optimizes. Revisit only
with a new profile that shows a different hotspot (e.g. after a workload
shift to lazy decoding or the text-format path).

## STOP - DO NOT TOUCH WITHOUT PROFILING.

## Fixed during live validation: `GetTableSizesAsync` skew parsing

The full live `Category=Integration` run against a local Netezza instance
exposed a pre-existing metadata bug: `_v_table_storage_stat.skew` can be an
exact NUMERIC above `System.Decimal` precision, which the reader correctly
returns as invariant text. `Convert.ToDouble` then used the machine's
Polish culture and threw `FormatException` for `"0.0000000000"`.
`NzMetadata.ReadNullableDouble` now handles numeric, floating-point and
invariant text values. Unit tests cover all three and the live test passes.

## STOP - DO NOT TOUCH WITHOUT PROFILING.

## Nightly replay trends

The nightly run measures synchronous and asynchronous GetValue scans, time
to the first row (excluding disposal), a tokenless pool rent/return, and the
client-side encoding of streaming bulk inserts. Reader throughput uses the
uncompressed query response in decimal MB. Allocation per row uses
BenchmarkDotNet's managed bytes per operation. The four streaming cases
encode 100,000 rows to `Stream.Null` with no server: rows/s is the client
encoding rate, and bytes per row includes the asynchronous row source (one
`object?[]` and one string per row), matching the live profile below. MB/s is
not reported for streaming because no payload byte count is taken.

The job compares each run's median duration and allocation per operation
with the median of up to five prior successful nightly runs on the same
branch. Comparisons require matching CPU, core count, OS, architecture,
runtime and BenchmarkDotNet version. A change above 5% is advisory because
the runners are shared. The first matching run establishes a baseline.

To reproduce the job locally, run the benchmark command from the nightly
workflow, then run `python eng/replay-trends.py BenchmarkDotNet.Artifacts/results history`.
Each previous run goes in a separate `history/<run>/replay-metrics.json`
file. An empty history is supported.

## Live development appliance, 2026-12-27

Windows x64, .NET 10 Release. The [live profile](src/JustyBase.NetezzaDriver.Benchmarks/README.md#live-verification-profile)
ran the managed driver first, then NetezzaSQL through System.Data.Odbc.
The table gives median rows per second from three synchronous scans after
one warm-up. Elapsed time includes server work and waiting for the first row.
The million-row scan repeats the fact source using UNION ALL. These timings
depend on server load, caching and run order.

| Scan | Rows | Managed | ODBC |
|---|---:|---:|---:|
| Two typed integer columns | 200,000 | 1,355,122 | 1,021,056 |
| Fact table, GetValue | 1,000,000 | 763,866 | 291,782 |
| Events, GetValue | 400,000 | 1,114,407 | 188,138 |

Across 1,000 SELECT 1 calls on an open connection, managed P50/P95/P99
were 0.450/0.683/1.542 ms. ODBC measured 0.393/0.568/0.741 ms.

A single streaming INSERT into a temporary table reached 88,796 rows/s
for one million integer and text pairs. A subsequent query verified count,
distinct IDs and their sum. Allocation across the process during import
was 113.1 bytes per row, including the source iterator.

In a separate stress run, five pooled sessions served 146,224 checkouts
across three one-minute intervals with 10, 50 and 100 clients. This was
a short contention test. It cannot establish long-term memory stability; use
the `--pool-soak` tool described in
`src/JustyBase.NetezzaDriver.Benchmarks/README.md#pool-soak` (and the manual
`pool-soak` workflow) for longer runs with memory, latency and pool-size
sampling.

## Live profile reader streaming, 2026-12-28

Windows x64, .NET 10 Release, local development appliance. The live profile
now runs a second bulk-insert phase that copies the same million
integer/text pairs through `WriteToServerStreamingAsync(DbDataReader)` from a
temporary source table on a second connection (widths derived from the
source schema) into a temporary target table. Both phases verify count,
distinct IDs and their sum. One run:

| Phase | Rows | rows/s | Allocated B/row |
|---|---:|---:|---:|
| `IAsyncEnumerable` streaming (explicit widths) | 1,000,000 | 108,679 | 113.6 |
| `DbDataReader` streaming (schema-derived widths) | 1,000,000 | 104,842 | 72.7 |

Throughput is dominated by the appliance and transfer. The reader phase
allocates less managed memory per row because it does not build an async
iterator state machine or interpolated strings for every row; the figure
includes the source reader's decoding and the driver's encoding. Treat both
rates as directional.

## Pool soak, 2026-12-28

Development appliance (local `127.0.0.1:5480`), Windows x64, .NET 10 Release.
`--pool-soak` ran for 30 minutes with 25 clients, the transparent pool
(`MaxPoolSize=10`, `PoolTimeout=120`), the mixed workload (80% `SELECT 42`,
12% 10,000-row reads, 5% cancelled reads followed by a `SELECT 42` check, 3%
dirty `SET CATALOG` forcing session replacement), 10 s samples and a forced
compacting GC every 5 minutes. This is a longer development run than the
3x1-minute stress above, not the 4-hour acceptance run; the manual
`pool-soak` workflow is intended for that run on a self-hosted runner.

| Metric | Result |
|---|---:|
| Completed operations | 156,473 |
| Cancelled reads / dirty rotations | 7,552 / 4,695 |
| Pool timeouts / unexpected errors | 0 / 0 |
| Cancelled reads that left the session unusable (reconnect required) | 4 (0.05%) |
| Pool total observed / maximum waiters | 10 (never above `MaxPoolSize`) / 15 |
| Forced-GC heap after warmup (10-30 min) | 1.2-1.4 MiB; one runtime reading returned a negative value and is clamped to 0 by the tool |
| Forced-GC heap slope / working-set slope / private slope | -0.42 / 2.99 / 1.72 MiB/h |
| Heap after `ClearPool` + forced GC (retained) | 1.05 MiB (baseline 0.10 MiB; advisory limit 2 MiB) |
| Handle slope | -2.34/h |
| p95 operation latency, first vs last steady window | 819 ms -> 918 ms |

The run showed no managed-heap growth, no handle growth and no pool
overshoot. The working-set slope (2.99 MiB/h) exceeded the advisory 2 MiB/h
threshold even though RSS stayed within 59-63 MiB across the run and private
memory did not grow; a 30-minute window is too short for that slope to be
conclusive, so it is reported as a warning for the longer run to settle. The
four faulted sessions were cancelled reads where the driver's drain failed
and the session was discarded by the pool on return (the documented
reconnect path); the soak tool reports them separately from unexpected
errors.
