using System.Data.Common;
using System.Data.Odbc;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace JustyBase.NetezzaDriver.Benchmarks;

internal static class LiveProfile
{
    private static string Env(string key) =>
        Environment.GetEnvironmentVariable("NZ_DEV_" + key) is { Length: > 0 } value
            ? value : throw new InvalidOperationException($"Set NZ_DEV_{key}.");

    private static string ConnectionString(bool pool) => new NzConnectionStringBuilder
    {
        Host = Env("HOST"),
        Port = Config.Port,
        UserName = Env("USER"),
        Password = Env("PASSWORD"),
        Database = Env("DATABASE"),
        Pooling = pool,
        MaxPoolSize = 5,
        PoolTimeout = 60,
    }.ConnectionString;

    public static async Task RunAsync(string[] args)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        var token = limit.Token;
        if (args.Contains("--cancel-only"))
        {
            await CancelAsync(token);
            return;
        }
        if (args.Contains("--stress"))
        {
            foreach (int clients in new[] { 10, 50, 100 })
                await PoolAsync(clients, token);
            await CancelAsync(token);
            return;
        }

        await using var db = new NzConnection(ConnectionString(false));
        await db.OpenAsync(token);
        if (!args.Contains("--read-only"))
            await BulkAsync(db, token);
        Scan(db, "managed");
        if (args.Contains("--odbc"))
        {
            var cs = new OdbcConnectionStringBuilder
            {
                Driver = "NetezzaSQL",
                ["servername"] = Env("HOST"),
                ["port"] = Config.Port,
                ["database"] = Env("DATABASE"),
                ["username"] = Env("USER"),
                ["password"] = Env("PASSWORD")
            };
            using var odbc = new OdbcConnection(cs.ConnectionString);
            odbc.Open();
            Scan(odbc, "odbc");
        }
    }

    private static void Summary(string name, List<double> samples)
    {
        samples.Sort();
        double P(double p) => samples[(int)Math.Ceiling(samples.Count * p) - 1];
        Console.WriteLine($"{name} n={samples.Count} ms p50={P(.5):F3} p95={P(.95):F3} p99={P(.99):F3}");
    }

    private static void Scan(DbConnection db, string driver)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandTimeout = 120;
        cmd.CommandText = "SELECT 1";
        _ = cmd.ExecuteScalar();
        var times = new List<double>(1000);
        for (int i = 0; i < 1000; i++)
        {
            long start = Stopwatch.GetTimestamp();
            if (Convert.ToInt32(cmd.ExecuteScalar()) != 1)
                throw new InvalidDataException();
            times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        Summary($"{driver} select1", times);
        const string fact = " FROM JUST_DATA..FACTPRODUCTINVENTORY ORDER BY ROWID LIMIT ";
        foreach (var (test, sql, expected) in new[]
        {
            ("typed", "SELECT PRODUCTKEY::INT, DATEKEY::INT" + fact + "200000", 200000),
            ("boxed", "SELECT * FROM (SELECT * FROM JUST_DATA..FACTPRODUCTINVENTORY " +
                "UNION ALL SELECT * FROM JUST_DATA..FACTPRODUCTINVENTORY) F LIMIT 1000000", 1000000),
            ("wide", LiveEvents400kBench.Query, 400000)
        })
        {
            cmd.CommandText = sql;
            for (int run = 0; run < 4; run++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                long offset = (db as NzConnection)?.ProtocolReadOffset ?? 0;
                long start = Stopwatch.GetTimestamp();
                using var r = cmd.ExecuteReader();
                int count = 0;
                double first = 0;
                int columns = r.FieldCount;
                while (r.Read())
                {
                    if (count++ == 0)
                        first = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    if (test == "typed")
                    {
                        _ = r.GetInt32(0);
                        _ = r.GetInt32(1);
                    }
                    else
                    {
                        for (int i = 0; i < columns; i++)
                            _ = r.GetValue(i);
                    }
                }
                double seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                if (count != expected)
                    throw new InvalidDataException($"{test} expected {expected}, received {count}.");
                if (run == 0) continue;
                string rate = db is NzConnection nz ? $"{(nz.ProtocolReadOffset - offset) / 1e6 / seconds:F1}" : "n/a";
                Console.WriteLine($"{driver} {test} run={run} rows/s={count / seconds:F0} MB/s={rate} first_ms={first:F2} managed_B/row={(double)allocated / count:F1}");
            }
        }
    }

    private static async Task BulkAsync(NzConnection db, CancellationToken token)
    {
        const int count = 1_000_000;
        static async IAsyncEnumerable<object?[]> Rows([EnumeratorCancellation] CancellationToken ct = default)
        {
            for (int i = 0; i < count; i++)
            {
                if ((i & 16383) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Yield();
                }
                yield return [i, $"row-{i}"];
            }
        }
        using var cmd = db.CreateCommand("CREATE TEMP TABLE CS_PROFILE_STREAM (ID INT, TXT NVARCHAR(32))");
        await cmd.ExecuteNonQueryAsync(token);
        var bulk = db.CreateBulkCopy();
        bulk.DestinationTableName = "CS_PROFILE_STREAM";
        bulk.StreamingColumnWidths.Add(10);
        bulk.StreamingColumnWidths.Add(32);
        long before = GC.GetTotalAllocatedBytes(true);
        var sw = Stopwatch.StartNew();
        int sent = await bulk.WriteToServerAsync(Rows(token), token);
        sw.Stop();
        long bytes = GC.GetTotalAllocatedBytes(true) - before;
        cmd.CommandText = "SELECT COUNT(*), SUM(ID::BIGINT), COUNT(DISTINCT ID) FROM CS_PROFILE_STREAM";
        await using var r = await cmd.ExecuteReaderAsync(token);
        if (!await r.ReadAsync(token) || sent != count || Convert.ToInt64(r.GetValue(0)) != count ||
            Convert.ToInt64(r.GetValue(1)) != (long)count * (count - 1) / 2 || Convert.ToInt64(r.GetValue(2)) != count)
            throw new InvalidDataException("Streamed row verification failed.");
        Console.WriteLine($"stream rows={sent} rows/s={sent / sw.Elapsed.TotalSeconds:F0} allocated_B/row={(double)bytes / sent:F1}");

        // Streaming from a DbDataReader on a separate source connection.
        await using var sourceDb = new NzConnection(ConnectionString(false));
        await sourceDb.OpenAsync(token);
        using (var createSource = sourceDb.CreateCommand("CREATE TEMP TABLE CS_PROFILE_SOURCE (ID INT, TXT NVARCHAR(32))"))
            await createSource.ExecuteNonQueryAsync(token);
        var sourceBulk = sourceDb.CreateBulkCopy();
        sourceBulk.DestinationTableName = "CS_PROFILE_SOURCE";
        sourceBulk.StreamingColumnWidths.Add(10);
        sourceBulk.StreamingColumnWidths.Add(32);
        if (await sourceBulk.WriteToServerAsync(Rows(token), token) != count)
            throw new InvalidDataException("Source table fill failed.");

        cmd.CommandText = "CREATE TEMP TABLE CS_PROFILE_STREAM_READER (ID INT, TXT NVARCHAR(32))";
        await cmd.ExecuteNonQueryAsync(token);
        var readerBulk = db.CreateBulkCopy();
        readerBulk.DestinationTableName = "CS_PROFILE_STREAM_READER";
        using var select = sourceDb.CreateCommand("SELECT ID, TXT FROM CS_PROFILE_SOURCE");
        await using var sourceReader = await select.ExecuteReaderAsync(token);
        before = GC.GetTotalAllocatedBytes(true);
        sw.Restart();
        int readerSent = await readerBulk.WriteToServerStreamingAsync(sourceReader, token);
        sw.Stop();
        bytes = GC.GetTotalAllocatedBytes(true) - before;
        cmd.CommandText = "SELECT COUNT(*), SUM(ID::BIGINT), COUNT(DISTINCT ID) FROM CS_PROFILE_STREAM_READER";
        await using var rr = await cmd.ExecuteReaderAsync(token);
        if (!await rr.ReadAsync(token) || readerSent != count || Convert.ToInt64(rr.GetValue(0)) != count ||
            Convert.ToInt64(rr.GetValue(1)) != (long)count * (count - 1) / 2 || Convert.ToInt64(rr.GetValue(2)) != count)
            throw new InvalidDataException("Reader-streamed row verification failed.");
        Console.WriteLine($"stream-reader rows={readerSent} rows/s={readerSent / sw.Elapsed.TotalSeconds:F0} allocated_B/row={(double)bytes / readerSent:F1}");
    }

    private static async Task PoolAsync(int clients, CancellationToken token)
    {
        string cs = ConnectionString(true);
        var samples = new List<double>();
        var sw = Stopwatch.StartNew();
        long initial = GC.GetTotalMemory(true);
        async Task Worker()
        {
            do
            {
                await using var db = new NzConnection(cs);
                long start = Stopwatch.GetTimestamp();
                await db.OpenAsync(token);
                double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                using var cmd = db.CreateCommand("SELECT 42");
                if (Convert.ToInt32(await cmd.ExecuteScalarAsync(token)) != 42)
                    throw new InvalidDataException();
                lock (samples) samples.Add(elapsed);
            } while (sw.Elapsed < TimeSpan.FromSeconds(60));
        }
        try
        {
            await Task.WhenAll(Enumerable.Range(0, clients).Select(_ => Worker()));
            Summary($"pool clients={clients}", samples);
        }
        finally
        {
            using var key = new NzConnection(cs);
            NzConnection.ClearPool(key);
        }
        samples.Clear();
        samples.TrimExcess();
        Console.WriteLine($"heap delta after GC={GC.GetTotalMemory(true) - initial} bytes");
    }

    private static async Task CancelAsync(CancellationToken token)
    {
        await using var db = new NzConnection(ConnectionString(false));
        await db.OpenAsync(token);
        using var check = db.CreateCommand("SELECT 42");
        int cancelled = 0;
        string stage = "";
        async Task Attempt()
        {
            using var cmd = db.CreateCommand("SELECT * FROM JUST_DATA..FACTPRODUCTINVENTORY ORDER BY ROWID LIMIT 200000");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(10);
            try
            {
                stage = "execute";
                await using var reader = await cmd.ExecuteReaderAsync(cts.Token);
                stage = "read";
                try
                {
                    while (await reader.ReadAsync(cts.Token)) { }
                }
                finally
                {
                    stage = "dispose";
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && cts.IsCancellationRequested)
            {
                cancelled++;
            }
            stage = "follow-up";
            if (Convert.ToInt32(await check.ExecuteScalarAsync(token)) != 42)
                throw new InvalidDataException();
        }
        for (int i = 1; i <= 100; i++)
        {
            try
            {
                await Attempt().WaitAsync(TimeSpan.FromSeconds(15), token);
            }
            catch (TimeoutException ex)
            {
                throw new TimeoutException($"Attempt {i} stalled in {stage}. InFlight={db.IsCommandInFlight}, Ready={db.AnswerComplete}", ex);
            }
            if (i % 10 == 0) Console.WriteLine($"Follow-up checks completed: {i}");
        }
        Console.WriteLine($"cancelled={cancelled}/100 follow-ups=100/100");
        if (cancelled != 100) throw new InvalidDataException("Some calls finished before cancellation.");
    }
}
