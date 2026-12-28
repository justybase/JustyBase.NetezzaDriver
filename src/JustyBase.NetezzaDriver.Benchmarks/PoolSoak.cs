using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace JustyBase.NetezzaDriver.Benchmarks;

/// <summary>
/// Long-running pool soak with periodic memory, latency and pool-size
/// samples. Works against a live appliance; see README.md for the run and
/// acceptance procedure.
/// </summary>
internal static class PoolSoak
{
    private const string ReadQuery =
        "SELECT * FROM JUST_DATA..FACTPRODUCTINVENTORY ORDER BY ROWID LIMIT 10000";

    private const string Usage =
        """
        Usage: JustyBase.NetezzaDriver.Benchmarks --pool-soak [options]

          --duration-minutes=N     Run length in minutes (default 240)
          --clients=N              Concurrent clients (default 25)
          --max-pool=N             Maximum pool size (default 10)
          --pool=MODE              transparent or explicit (default transparent)
          --work-mix=MODE          mixed or steady (default mixed)
          --sample-seconds=N       Sampling interval (default 10)
          --forced-gc-minutes=N    Forced GC checkpoint interval; 0 disables (default 60)
          --output=PATH            JSONL output path (default BenchmarkDotNet.Artifacts/pool-soak-<utc>.jsonl)
          --fail-on-warn           Exit with code 1 when the summary reports warnings
          --help                   Show this help

        The appliance connection is read from NZ_DEV_HOST, NZ_DEV_PORT,
        NZ_DEV_DATABASE, NZ_DEV_USER and NZ_DEV_PASSWORD.
        """;

    internal sealed class Options
    {
        public bool Help { get; set; }
        public bool FailOnWarn { get; set; }
        public TimeSpan Duration { get; set; } = TimeSpan.FromMinutes(240);
        public int Clients { get; set; } = 25;
        public int MaxPoolSize { get; set; } = 10;
        public string Pool { get; set; } = "transparent";
        public string WorkMix { get; set; } = "mixed";
        public TimeSpan SampleInterval { get; set; } = TimeSpan.FromSeconds(10);
        public TimeSpan ForcedGcInterval { get; set; } = TimeSpan.FromMinutes(60);
        public string OutputPath { get; set; } = string.Empty;
    }

    public static async Task<int> RunAsync(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Options options;
        try
        {
            options = ParseOptions(args);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine(Usage);
            return 2;
        }

        if (options.Help)
        {
            Console.WriteLine(Usage);
            return 0;
        }

        if (options.OutputPath.Length == 0)
        {
            options.OutputPath = Path.Combine(
                "BenchmarkDotNet.Artifacts",
                $"pool-soak-{DateTime.UtcNow:yyyyMMdd-HHmmss}.jsonl");
        }
        options.OutputPath = Path.GetFullPath(options.OutputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(options.OutputPath)!);

        string database = Env("DATABASE");
        string connectionString = BuildConnectionString(options, database);
        NzConnectionPool? explicitPool = options.Pool == "explicit"
            ? new NzConnectionPool(new NzConnectionStringBuilder(connectionString))
            : null;
        using var snapshotKey = new NzConnection(connectionString);

        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };

        var state = new SoakState(options, connectionString, database, explicitPool, snapshotKey);
        using var process = Process.GetCurrentProcess();
        var warnings = new List<string>();
        var errorSamples = new List<string>();
        var steadyMemory = new List<(double Seconds, long WorkingSetBytes, long PrivateBytes, int Handles)>();
        var steadyP95 = new List<double>();
        var forcedHeap = new List<(double Seconds, long HeapBytes)>();

        await using var writer = new StreamWriter(
            new FileStream(options.OutputPath, FileMode.Create, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(false))
        {
            AutoFlush = true,
        };

        long baselineHeap = ForceGc();
        forcedHeap.Add((0, baselineHeap));
        double startWorkingSet = process.WorkingSet64;
        DateTime startedUtc = DateTime.UtcNow;
        var stopwatch = Stopwatch.StartNew();
        double durationSeconds = options.Duration.TotalSeconds;
        double warmupSeconds = durationSeconds * 0.1;
        double nextGcSeconds = options.ForcedGcInterval > TimeSpan.Zero
            ? options.ForcedGcInterval.TotalSeconds
            : double.PositiveInfinity;

        long lastCompleted = 0;
        double lastSampleSeconds = 0;
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
        var workers = new Task[options.Clients];
        for (int i = 0; i < workers.Length; i++)
        {
            int workerId = i;
            workers[i] = Task.Run(() => WorkerAsync(state, workerId, runCts.Token));
        }

        try
        {
            int sampleIndex = 0;
            while (true)
            {
                double remaining = durationSeconds - stopwatch.Elapsed.TotalSeconds;
                if (remaining <= 0 || cancellation.IsCancellationRequested)
                    break;

                double delay = Math.Min(options.SampleInterval.TotalSeconds, remaining);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(delay), cancellation.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    break;
                }

                double elapsed = stopwatch.Elapsed.TotalSeconds;
                bool forcedGc = false;
                if (elapsed >= nextGcSeconds)
                {
                    forcedHeap.Add((elapsed, ForceGc()));
                    forcedGc = true;
                    while (nextGcSeconds <= elapsed)
                        nextGcSeconds += options.ForcedGcInterval.TotalSeconds;
                }

                Sample sample = TakeSample(
                    state, process, sampleIndex++, elapsed, lastSampleSeconds, lastCompleted,
                    warmupSeconds, forcedGc, out long completed, out double p95Ms);
                lastCompleted = completed;
                lastSampleSeconds = elapsed;
                if (sample.Phase == "steady")
                {
                    steadyMemory.Add((elapsed, sample.WorkingSetBytes, sample.PrivateMemoryBytes, sample.HandleCount));
                    if (p95Ms > 0)
                        steadyP95.Add(p95Ms);
                }

                await writer.WriteLineAsync(sample.ToJson()).ConfigureAwait(false);
                Console.WriteLine(
                    $"[{TimeSpan.FromSeconds(elapsed):hh\\:mm\\:ss}] completed={sample.Completed} " +
                    $"rate={sample.RatePerSecond:F1}/s err={sample.Errors} timeout={sample.Timeouts} " +
                    $"cancel={sample.Cancels} faulted={sample.Faulted} p50={sample.OpP50Ms:F2}ms p95={sample.OpP95Ms:F2}ms " +
                    $"pool={sample.PoolTotal}/{sample.PoolIdle}/{sample.PoolWaiters} " +
                    $"heap={sample.ManagedHeapBytes / 1048576.0:F1}MB rss={sample.WorkingSetBytes / 1048576.0:F1}MB" +
                    (forcedGc ? " [forced GC]" : string.Empty));
            }
        }
        finally
        {
            runCts.Cancel();
            try
            {
                await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (TimeoutException)
            {
                warnings.Add("workers did not stop within 30 seconds after cancellation");
            }
        }

        double totalSeconds = stopwatch.Elapsed.TotalSeconds;
        errorSamples.AddRange(state.ErrorSamples);

        long heapWithIdlePool = ForceGc();
        forcedHeap.Add((totalSeconds, heapWithIdlePool));

        // Tear the pool down and measure what remains after a forced GC.
        if (explicitPool is not null)
        {
            await explicitPool.DisposeAsync().ConfigureAwait(false);
        }
        else
        {
            NzConnection.ClearPool(snapshotKey);
        }
        long heapAfterClear = ForceGc();
        process.Refresh();
        double workingSetSlope = SlopePerHour(
            steadyMemory.Select(s => (s.Seconds, (double)s.WorkingSetBytes)).ToList());
        double privateSlope = SlopePerHour(
            steadyMemory.Select(s => (s.Seconds, (double)s.PrivateBytes)).ToList());
        double handleSlope = SlopePerHour(
            steadyMemory.Select(s => (s.Seconds, (double)s.Handles)).ToList());
        double? heapSlopeMiB = forcedHeap.Count >= 2
            ? SlopePerHour(forcedHeap.Select(s => (s.Seconds, (double)s.HeapBytes)).ToList()) / 1048576.0
            : null;
        double workingSetSlopeMiB = workingSetSlope / 1048576.0;
        double privateSlopeMiB = privateSlope / 1048576.0;

        long retainedAfterClear = heapAfterClear - baselineHeap;
        long poolRetained = heapWithIdlePool - baselineHeap;
        double maxRetained = Math.Max(2 * 1048576.0, baselineHeap * 0.10);

        if (state.TotalErrors > 0)
            warnings.Add($"{state.TotalErrors} unexpected error(s)");
        if (state.TotalFaulted > 0)
            warnings.Add($"{state.TotalFaulted} cancelled read(s) left the session unusable (reconnect required)");
        if (state.TotalTimeouts > 0)
            warnings.Add($"{state.TotalTimeouts} pool timeout(s)");
        if (state.MaxPoolTotal > options.MaxPoolSize)
            warnings.Add($"pool total {state.MaxPoolTotal} exceeded MaxPoolSize {options.MaxPoolSize}");
        if (retainedAfterClear > maxRetained)
            warnings.Add($"retained heap after clearing the pool is {retainedAfterClear / 1048576.0:F1} MiB (limit {maxRetained / 1048576.0:F1} MiB)");
        bool longRun = options.Duration >= TimeSpan.FromMinutes(10);
        if (!longRun)
        {
            warnings.Add("run shorter than 10 minutes: slope and latency-drift checks are advisory");
        }
        else
        {
            if (heapSlopeMiB is > 1.0)
                warnings.Add($"forced-GC heap slope is {heapSlopeMiB:F2} MiB/h (limit 1 MiB/h)");
            if (workingSetSlopeMiB > 2.0)
                warnings.Add($"working set slope is {workingSetSlopeMiB:F2} MiB/h (limit 2 MiB/h)");
            if (privateSlopeMiB > 2.0)
                warnings.Add($"private memory slope is {privateSlopeMiB:F2} MiB/h (limit 2 MiB/h)");
            if (handleSlope > 5.0)
                warnings.Add($"handle count slope is {handleSlope:F2}/h (limit 5/h)");
            if (steadyP95.Count >= 2 && steadyP95[0] > 0 && steadyP95[^1] > steadyP95[0] * 2)
                warnings.Add($"p95 latency grew from {steadyP95[0]:F2} ms to {steadyP95[^1]:F2} ms (>2x)");
        }

        string status = warnings.Count == 0 ? "pass" : "warn";
        var summary = new Summary(
            startedUtc,
            DateTime.UtcNow,
            totalSeconds,
            options,
            state.TotalCompleted,
            state.TotalErrors,
            state.TotalFaulted,
            state.TotalTimeouts,
            state.TotalCancels,
            state.TotalRotations,
            baselineHeap,
            heapWithIdlePool,
            heapAfterClear,
            retainedAfterClear,
            poolRetained,
            heapSlopeMiB,
            workingSetSlopeMiB,
            privateSlopeMiB,
            handleSlope,
            state.MaxPoolTotal,
            state.MaxPoolWaiters,
            steadyP95.Count > 0 ? steadyP95[0] : 0,
            steadyP95.Count > 0 ? steadyP95[^1] : 0,
            status,
            warnings,
            errorSamples,
            options.OutputPath);
        string summaryPath = Path.ChangeExtension(options.OutputPath, ".summary.json");
        await File.WriteAllTextAsync(summaryPath, summary.ToJson() + "\n").ConfigureAwait(false);
        Console.WriteLine();
        Console.WriteLine(summary.ToConsole());
        return options.FailOnWarn && warnings.Count > 0 ? 1 : 0;
    }

    private static string BuildConnectionString(Options options, string database)
    {
        var builder = new NzConnectionStringBuilder
        {
            Host = Env("HOST"),
            Port = Config.Port,
            UserName = Env("USER"),
            Password = Env("PASSWORD"),
            Database = database,
            Pooling = options.Pool == "transparent",
            MaxPoolSize = options.MaxPoolSize,
            PoolTimeout = 120,
        };
        return builder.ConnectionString;
    }

    private static string Env(string key) =>
        Environment.GetEnvironmentVariable("NZ_DEV_" + key) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"Set NZ_DEV_{key}.");

    internal static Options ParseOptions(string[] args)
    {
        var options = new Options();
        foreach (string arg in args)
        {
            if (arg == "--pool-soak" || arg.Length == 0)
                continue;
            if (arg == "--help" || arg == "-h")
            {
                options.Help = true;
                continue;
            }
            if (arg == "--fail-on-warn")
            {
                options.FailOnWarn = true;
                continue;
            }
            if (!arg.StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"Unexpected argument '{arg}'.");
            int equals = arg.IndexOf('=');
            if (equals < 0)
                throw new ArgumentException($"Option '{arg}' requires a value (use --name=value).");
            string name = arg[2..equals];
            string value = arg[(equals + 1)..];
            switch (name)
            {
                case "duration-minutes":
                    options.Duration = TimeSpan.FromMinutes(ParsePositiveDouble(name, value));
                    break;
                case "clients":
                    options.Clients = ParsePositiveInt(name, value);
                    break;
                case "max-pool":
                    options.MaxPoolSize = ParsePositiveInt(name, value);
                    break;
                case "sample-seconds":
                    options.SampleInterval = TimeSpan.FromSeconds(ParsePositiveDouble(name, value));
                    break;
                case "forced-gc-minutes":
                    options.ForcedGcInterval = TimeSpan.FromMinutes(ParseNonNegativeDouble(name, value));
                    break;
                case "pool":
                    options.Pool = value.ToLowerInvariant() switch
                    {
                        "transparent" or "explicit" => value.ToLowerInvariant(),
                        _ => throw new ArgumentException("--pool must be 'transparent' or 'explicit'."),
                    };
                    break;
                case "work-mix":
                    options.WorkMix = value.ToLowerInvariant() switch
                    {
                        "mixed" or "steady" => value.ToLowerInvariant(),
                        _ => throw new ArgumentException("--work-mix must be 'mixed' or 'steady'."),
                    };
                    break;
                case "output":
                    if (string.IsNullOrWhiteSpace(value))
                        throw new ArgumentException("--output cannot be empty.");
                    options.OutputPath = value;
                    break;
                default:
                    throw new ArgumentException($"Unknown option '--{name}'.");
            }
        }
        return options;
    }

    private static double ParsePositiveDouble(string name, string value)
    {
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double result)
            || !double.IsFinite(result) || result <= 0)
            throw new ArgumentException($"--{name} must be a positive number.");
        return result;
    }

    private static double ParseNonNegativeDouble(string name, string value)
    {
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double result)
            || !double.IsFinite(result) || result < 0)
            throw new ArgumentException($"--{name} must be a non-negative number.");
        return result;
    }

    private static int ParsePositiveInt(string name, string value)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int result)
            || result <= 0)
            throw new ArgumentException($"--{name} must be a positive integer.");
        return result;
    }

    private static async Task WorkerAsync(SoakState state, int workerId, CancellationToken token)
    {
        var random = new Random(workerId * 7919 + 17);
        while (!token.IsCancellationRequested)
        {
            int choice = state.Options.WorkMix == "mixed" ? random.Next(100) : 0;
            long start = Stopwatch.GetTimestamp();
            try
            {
                NzConnection connection;
                PooledNzConnection? lease = null;
                if (state.ExplicitPool is not null)
                {
                    lease = await state.ExplicitPool.RentAsync(token).ConfigureAwait(false);
                    connection = lease.Connection;
                }
                else
                {
                    connection = new NzConnection(state.ConnectionString);
                }

                try
                {
                    if (lease is null)
                        await connection.OpenAsync(token).ConfigureAwait(false);
                    state.CheckoutHistogram.Record(Stopwatch.GetElapsedTime(start).TotalMicroseconds);
                    await RunOperationAsync(connection, state, choice, token).ConfigureAwait(false);
                }
                finally
                {
                    if (lease is not null)
                        await lease.DisposeAsync().ConfigureAwait(false);
                    else
                        await connection.DisposeAsync().ConfigureAwait(false);
                }

                state.OperationHistogram.Record(Stopwatch.GetElapsedTime(start).TotalMicroseconds);
                Interlocked.Increment(ref state.Completed);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                RecordError(state, ex);
            }
        }
    }

    private static async Task RunOperationAsync(
        NzConnection connection, SoakState state, int choice, CancellationToken token)
    {
        if (choice < 80)
        {
            await CheckScalarAsync(connection, token).ConfigureAwait(false);
        }
        else if (choice < 92)
        {
            await ReadRowsAsync(connection, token).ConfigureAwait(false);
        }
        else if (choice < 97)
        {
            await CancelReadAsync(connection, state, token).ConfigureAwait(false);
        }
        else
        {
            using var dirty = connection.CreateCommand(state.DirtyStatement);
            dirty.CommandTimeout = 120;
            await dirty.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            Interlocked.Increment(ref state.Rotations);
        }
    }

    private static async Task CheckScalarAsync(NzConnection connection, CancellationToken token)
    {
        using var command = connection.CreateCommand("SELECT 42");
        command.CommandTimeout = 120;
        object? result = await command.ExecuteScalarAsync(token).ConfigureAwait(false);
        if (Convert.ToInt32(result, CultureInfo.InvariantCulture) != 42)
            throw new InvalidDataException($"SELECT 42 returned '{result}'.");
    }

    private static async Task ReadRowsAsync(NzConnection connection, CancellationToken token)
    {
        using var command = connection.CreateCommand(ReadQuery);
        command.CommandTimeout = 120;
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
        }
    }

    private static async Task CancelReadAsync(NzConnection connection, SoakState state, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        linked.CancelAfter(TimeSpan.FromMilliseconds(5));
        bool cancelled = false;
        try
        {
            using var command = connection.CreateCommand(ReadQuery);
            command.CommandTimeout = 120;
            await using var reader = await command.ExecuteReaderAsync(linked.Token).ConfigureAwait(false);
            while (await reader.ReadAsync(linked.Token).ConfigureAwait(false))
            {
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && linked.IsCancellationRequested)
        {
            cancelled = true;
        }
        catch (NetezzaException) when (!token.IsCancellationRequested && linked.IsCancellationRequested)
        {
            cancelled = true;
        }
        if (cancelled)
            Interlocked.Increment(ref state.Cancels);

        // The session should be usable after a cancelled read. If the driver
        // invalidated it (drain failed), the pool discards it on dispose; count
        // that separately from unexpected errors.
        try
        {
            await CheckScalarAsync(connection, token).ConfigureAwait(false);
        }
        catch (NetezzaException ex) when (IsReconnectRequired(ex))
        {
            Interlocked.Increment(ref state.Faulted);
        }
    }

    private static bool IsReconnectRequired(NetezzaException ex)
        => ex.Message.Contains("cannot be reused", StringComparison.Ordinal)
           || ex.Message.Contains("reconnect is required", StringComparison.Ordinal);

    private static void RecordError(SoakState state, Exception ex)
    {
        bool timeout = ex is TimeoutException
            || (ex is NetezzaException && ex.Message.Contains("pool timeout", StringComparison.OrdinalIgnoreCase));
        if (timeout)
            Interlocked.Increment(ref state.Timeouts);
        else
            Interlocked.Increment(ref state.Errors);
        if (state.ErrorSamples.Count < 20)
            state.ErrorSamples.Enqueue(
                $"{DateTime.UtcNow:O} {ex.GetType().Name}: {ex.Message}");
    }

    private static Sample TakeSample(
        SoakState state,
        Process process,
        int sampleIndex,
        double elapsedSeconds,
        double lastSampleSeconds,
        long lastCompleted,
        double warmupSeconds,
        bool forcedGc,
        out long completed,
        out double p95Ms)
    {
        completed = Interlocked.Read(ref state.Completed);
        double windowSeconds = elapsedSeconds - lastSampleSeconds;
        double rate = windowSeconds > 0 ? (completed - lastCompleted) / windowSeconds : 0;
        HistogramSnapshot checkout = state.CheckoutHistogram.TakeSnapshot();
        HistogramSnapshot operation = state.OperationHistogram.TakeSnapshot();
        p95Ms = operation.P95Microseconds / 1000.0;

        int poolTotal, poolIdle, poolWaiters, poolActive;
        if (state.ExplicitPool is not null)
        {
            poolTotal = state.ExplicitPool.TotalConnections;
            poolIdle = state.ExplicitPool.IdleCount;
            poolActive = state.ExplicitPool.ActiveCount;
            poolWaiters = state.ExplicitPool.PendingRenters;
        }
        else
        {
            var snapshot = NzConnection.GetTransparentPoolSnapshot(state.SnapshotKey);
            poolTotal = snapshot.Total;
            poolIdle = snapshot.Idle;
            poolWaiters = snapshot.Waiters;
            poolActive = snapshot.Total - snapshot.Idle;
        }
        state.MaxPoolTotal = Math.Max(state.MaxPoolTotal, poolTotal);
        state.MaxPoolWaiters = Math.Max(state.MaxPoolWaiters, poolWaiters);

        GCMemoryInfo gcInfo = GC.GetGCMemoryInfo();
        long managedHeap = forcedGc
            ? Math.Max(0, GC.GetTotalMemory(true))
            : Math.Max(0, GC.GetTotalMemory(false));
        process.Refresh();
        int handles = 0;
        try
        {
            handles = process.HandleCount;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
        }

        return new Sample(
            DateTime.UtcNow,
            sampleIndex,
            elapsedSeconds,
            elapsedSeconds < warmupSeconds ? "warmup" : "steady",
            forcedGc,
            completed,
            rate,
            Interlocked.Read(ref state.Errors),
            Interlocked.Read(ref state.Faulted),
            Interlocked.Read(ref state.Timeouts),
            Interlocked.Read(ref state.Cancels),
            Interlocked.Read(ref state.Rotations),
            checkout,
            operation,
            poolTotal,
            poolIdle,
            poolWaiters,
            poolActive,
            managedHeap,
            gcInfo.HeapSizeBytes,
            gcInfo.FragmentedBytes,
            GC.GetTotalAllocatedBytes(precise: false),
            GC.CollectionCount(0),
            GC.CollectionCount(1),
            GC.CollectionCount(2),
            process.WorkingSet64,
            process.PrivateMemorySize64,
            handles);
    }

    private static long ForceGc()
    {
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        return Math.Max(0, GC.GetTotalMemory(true));
    }

    private static double SlopePerHour(IReadOnlyList<(double X, double Y)> points)
    {
        if (points.Count < 2)
            return 0;
        double meanX = 0, meanY = 0;
        for (int i = 0; i < points.Count; i++)
        {
            meanX += points[i].X;
            meanY += points[i].Y;
        }
        meanX /= points.Count;
        meanY /= points.Count;
        double numerator = 0, denominator = 0;
        for (int i = 0; i < points.Count; i++)
        {
            double dx = points[i].X - meanX;
            numerator += dx * (points[i].Y - meanY);
            denominator += dx * dx;
        }
        if (denominator <= 0)
            return 0;
        return numerator / denominator * 3600.0;
    }

    private static string JsonString(string value)
        => "\"" + value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal) + "\"";

    private sealed class SoakState(
        Options options,
        string connectionString,
        string database,
        NzConnectionPool? explicitPool,
        NzConnection snapshotKey)
    {
        internal Options Options { get; } = options;
        internal string ConnectionString { get; } = connectionString;
        internal string DirtyStatement { get; } =
            $"SET CATALOG \"{database.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
        internal NzConnectionPool? ExplicitPool { get; } = explicitPool;
        internal NzConnection SnapshotKey { get; } = snapshotKey;
        internal LatencyHistogram CheckoutHistogram { get; } = new();
        internal LatencyHistogram OperationHistogram { get; } = new();
        internal long Completed;
        internal long Errors;
        internal long Faulted;
        internal long Timeouts;
        internal long Cancels;
        internal long Rotations;
        internal int MaxPoolTotal;
        internal int MaxPoolWaiters;
        internal ConcurrentQueue<string> ErrorSamples { get; } = new();

        internal long TotalCompleted => Interlocked.Read(ref Completed);
        internal long TotalErrors => Interlocked.Read(ref Errors);
        internal long TotalFaulted => Interlocked.Read(ref Faulted);
        internal long TotalTimeouts => Interlocked.Read(ref Timeouts);
        internal long TotalCancels => Interlocked.Read(ref Cancels);
        internal long TotalRotations => Interlocked.Read(ref Rotations);
    }

    private sealed class LatencyHistogram
    {
        private const int ExactLimit = 1024;
        private const int BucketCount = ExactLimit + (32 - 10) * 16;
        private int[] _window = new int[BucketCount];

        internal void Record(double microseconds)
        {
            int index;
            if (double.IsNaN(microseconds) || microseconds <= 0)
                index = 0;
            else if (microseconds < ExactLimit)
                index = (int)Math.Ceiling(microseconds);
            else
            {
                ulong us = microseconds >= uint.MaxValue ? uint.MaxValue : (ulong)Math.Ceiling(microseconds);
                int log = BitOperations.Log2(us);
                int sub = (int)((us >> (log - 4)) & 15);
                index = ExactLimit + (log - 10) * 16 + sub;
            }
            int[] buckets = _window;
            Interlocked.Increment(ref buckets[index]);
        }

        internal HistogramSnapshot TakeSnapshot()
        {
            int[] buckets = Interlocked.Exchange(ref _window, new int[BucketCount]);
            long count = 0;
            int maxIndex = -1;
            for (int i = 0; i < buckets.Length; i++)
            {
                if (buckets[i] == 0)
                    continue;
                count += buckets[i];
                maxIndex = i;
            }
            if (count == 0)
                return default;

            double Percentile(double percentile)
            {
                long target = (long)Math.Ceiling(count * percentile);
                if (target < 1)
                    target = 1;
                long cumulative = 0;
                for (int i = 0; i <= maxIndex; i++)
                {
                    cumulative += buckets[i];
                    if (cumulative >= target)
                        return UpperBoundMicroseconds(i);
                }
                return UpperBoundMicroseconds(maxIndex);
            }

            return new HistogramSnapshot(
                count,
                Percentile(0.50),
                Percentile(0.95),
                Percentile(0.99),
                UpperBoundMicroseconds(maxIndex));
        }

        private static double UpperBoundMicroseconds(int index)
        {
            if (index < ExactLimit)
                return index;
            int offset = index - ExactLimit;
            int log = offset / 16 + 10;
            int sub = offset % 16;
            return (1L << log) + ((long)(sub + 1) << (log - 4));
        }
    }

    internal readonly record struct HistogramSnapshot(
        long Count,
        double P50Microseconds,
        double P95Microseconds,
        double P99Microseconds,
        double MaxMicroseconds)
    {
        internal double P50Ms => P50Microseconds / 1000.0;
        internal double P95Ms => P95Microseconds / 1000.0;
        internal double P99Ms => P99Microseconds / 1000.0;
        internal double MaxMs => MaxMicroseconds / 1000.0;
    }

    private sealed record Sample(
        DateTime TimestampUtc,
        int Index,
        double ElapsedSeconds,
        string Phase,
        bool ForcedGc,
        long Completed,
        double RatePerSecond,
        long Errors,
        long Faulted,
        long Timeouts,
        long Cancels,
        long Rotations,
        HistogramSnapshot Checkout,
        HistogramSnapshot Operation,
        int PoolTotal,
        int PoolIdle,
        int PoolWaiters,
        int PoolActive,
        long ManagedHeapBytes,
        long HeapSizeBytes,
        long FragmentedBytes,
        long TotalAllocatedBytes,
        int Gen0,
        int Gen1,
        int Gen2,
        long WorkingSetBytes,
        long PrivateMemoryBytes,
        int HandleCount)
    {
        internal double OpP50Ms => Operation.P50Ms;
        internal double OpP95Ms => Operation.P95Ms;

        internal string ToJson()
        {
            var sb = new StringBuilder(512);
            sb.Append(
                $"{{\"type\":\"sample\",\"ts\":{JsonString(TimestampUtc.ToString("O", CultureInfo.InvariantCulture))},\"index\":{Index}," +
                $"\"elapsed_s\":{ElapsedSeconds:F3},\"phase\":{JsonString(Phase)},\"forced_gc\":{(ForcedGc ? "true" : "false")}," +
                $"\"completed\":{Completed},\"rate_per_s\":{RatePerSecond:F2},\"errors\":{Errors},\"faulted\":{Faulted},\"timeouts\":{Timeouts}," +
                $"\"cancels\":{Cancels},\"rotations\":{Rotations}," +
                $"\"checkout_p50_ms\":{Checkout.P50Ms:F3},\"checkout_p95_ms\":{Checkout.P95Ms:F3},\"checkout_p99_ms\":{Checkout.P99Ms:F3},\"checkout_max_ms\":{Checkout.MaxMs:F3}," +
                $"\"op_p50_ms\":{Operation.P50Ms:F3},\"op_p95_ms\":{Operation.P95Ms:F3},\"op_p99_ms\":{Operation.P99Ms:F3},\"op_max_ms\":{Operation.MaxMs:F3}," +
                $"\"pool_total\":{PoolTotal},\"pool_idle\":{PoolIdle},\"pool_waiters\":{PoolWaiters},\"pool_active\":{PoolActive}," +
                $"\"managed_heap_bytes\":{ManagedHeapBytes},\"heap_size_bytes\":{HeapSizeBytes},\"fragmented_bytes\":{FragmentedBytes},\"total_allocated_bytes\":{TotalAllocatedBytes}," +
                $"\"gen0\":{Gen0},\"gen1\":{Gen1},\"gen2\":{Gen2}," +
                $"\"working_set_bytes\":{WorkingSetBytes},\"private_memory_bytes\":{PrivateMemoryBytes},\"handle_count\":{HandleCount}}}");
            return sb.ToString();
        }
    }

    private sealed record Summary(
        DateTime StartedUtc,
        DateTime CompletedUtc,
        double DurationSeconds,
        Options Options,
        long TotalCompleted,
        long TotalErrors,
        long TotalFaulted,
        long TotalTimeouts,
        long TotalCancels,
        long TotalRotations,
        long BaselineHeapBytes,
        long HeapWithIdlePoolBytes,
        long HeapAfterClearBytes,
        long RetainedAfterClearBytes,
        long PoolRetainedBytes,
        double? HeapSlopeMiBPerHour,
        double WorkingSetSlopeMiBPerHour,
        double PrivateMemorySlopeMiBPerHour,
        double HandleSlopePerHour,
        int MaxObservedPoolTotal,
        int MaxObservedPoolWaiters,
        double FirstSteadyP95Ms,
        double LastSteadyP95Ms,
        string Status,
        IReadOnlyList<string> Warnings,
        IReadOnlyList<string> ErrorSamples,
        string OutputJsonlPath)
    {
        internal string ToJson()
        {
            var sb = new StringBuilder(1024);
            sb.Append(
                $"{{\"type\":\"summary\",\"started_utc\":{JsonString(StartedUtc.ToString("O", CultureInfo.InvariantCulture))}," +
                $"\"completed_utc\":{JsonString(CompletedUtc.ToString("O", CultureInfo.InvariantCulture))},\"duration_s\":{DurationSeconds:F1}," +
                $"\"clients\":{Options.Clients},\"max_pool\":{Options.MaxPoolSize},\"pool\":{JsonString(Options.Pool)}," +
                $"\"work_mix\":{JsonString(Options.WorkMix)},\"sample_seconds\":{Options.SampleInterval.TotalSeconds:F1}," +
                $"\"total_completed\":{TotalCompleted},\"total_errors\":{TotalErrors},\"total_faulted\":{TotalFaulted},\"total_timeouts\":{TotalTimeouts}," +
                $"\"total_cancels\":{TotalCancels},\"total_rotations\":{TotalRotations}," +
                $"\"baseline_heap_bytes\":{BaselineHeapBytes},\"heap_with_idle_pool_bytes\":{HeapWithIdlePoolBytes}," +
                $"\"heap_after_clear_bytes\":{HeapAfterClearBytes},\"retained_after_clear_bytes\":{RetainedAfterClearBytes}," +
                $"\"pool_retained_bytes\":{PoolRetainedBytes}," +
                $"\"heap_slope_mib_per_h\":{(HeapSlopeMiBPerHour is { } h ? h.ToString("F3", CultureInfo.InvariantCulture) : "null")}," +
                $"\"working_set_slope_mib_per_h\":{WorkingSetSlopeMiBPerHour:F3},\"private_slope_mib_per_h\":{PrivateMemorySlopeMiBPerHour:F3},\"handle_slope_per_h\":{HandleSlopePerHour:F3}," +
                $"\"max_pool_total\":{MaxObservedPoolTotal},\"max_pool_waiters\":{MaxObservedPoolWaiters}," +
                $"\"first_steady_p95_ms\":{FirstSteadyP95Ms:F3},\"last_steady_p95_ms\":{LastSteadyP95Ms:F3}," +
                $"\"status\":{JsonString(Status)},\"warnings\":[");
            for (int i = 0; i < Warnings.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(JsonString(Warnings[i]));
            }
            sb.Append("],\"error_samples\":[");
            for (int i = 0; i < ErrorSamples.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(JsonString(ErrorSamples[i]));
            }
            sb.Append($"],\"output_jsonl\":{JsonString(OutputJsonlPath)}}}");
            return sb.ToString();
        }

        internal string ToConsole()
        {
            var sb = new StringBuilder();
            sb.AppendLine(
                $"pool soak status={Status} duration={DurationSeconds:F0}s clients={Options.Clients} " +
                $"pool={Options.Pool} maxPool={Options.MaxPoolSize} workMix={Options.WorkMix}");
            sb.AppendLine(
                $"completed={TotalCompleted} errors={TotalErrors} faulted={TotalFaulted} timeouts={TotalTimeouts} " +
                $"cancels={TotalCancels} rotations={TotalRotations}");
            sb.AppendLine(
                $"heap baseline={BaselineHeapBytes / 1048576.0:F2} MiB with-idle-pool={HeapWithIdlePoolBytes / 1048576.0:F2} MiB " +
                $"after-clear={HeapAfterClearBytes / 1048576.0:F2} MiB retained={RetainedAfterClearBytes / 1048576.0:F2} MiB " +
                $"pool-retained={PoolRetainedBytes / 1048576.0:F2} MiB");
            string heapSlope = HeapSlopeMiBPerHour is { } h ? $"{h:F2}" : "n/a";
            sb.AppendLine(
                $"slopes MiB/h: forced-gc-heap={heapSlope} working-set={WorkingSetSlopeMiBPerHour:F2} " +
                $"private={PrivateMemorySlopeMiBPerHour:F2} handles/h={HandleSlopePerHour:F2}");
            sb.AppendLine(
                $"pool max total={MaxObservedPoolTotal} max waiters={MaxObservedPoolWaiters} " +
                $"p95 steady first={FirstSteadyP95Ms:F2} ms last={LastSteadyP95Ms:F2} ms");
            if (Warnings.Count > 0)
            {
                sb.AppendLine("warnings:");
                foreach (string warning in Warnings)
                    sb.AppendLine($"  - {warning}");
            }
            if (ErrorSamples.Count > 0)
            {
                sb.AppendLine("first errors:");
                foreach (string error in ErrorSamples)
                    sb.AppendLine($"  - {error}");
            }
            sb.Append($"jsonl: {OutputJsonlPath}");
            return sb.ToString();
        }
    }
}
