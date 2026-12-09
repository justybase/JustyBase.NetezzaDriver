using JustyBase.NetezzaDriver;
using JustyBase.NetezzaDriver.TestSupport;
using System.Data.Common;

// NativeAOT smoke test: exercises the public driver surface that trimming
// commonly breaks (factory creation, connection-string parsing, sync/async
// readers, typed field access) without a live appliance, by replaying a
// recorded Netezza response over loopback. Exit code 0 = pass.

static void Check(bool condition, string what)
{
    if (!condition)
    {
        throw new InvalidOperationException($"AOT smoke check failed: {what}");
    }
}

try
{
    // Provider factory + builder round-trip (reflection-free paths).
    DbConnection viaFactory = NzFactory.Instance.CreateConnection()!;
    Check(viaFactory is NzConnection, "NzFactory.CreateConnection returns NzConnection");
    DbParameter viaFactoryParam = NzFactory.Instance.CreateParameter()!;
    Check(viaFactoryParam is NzParameter, "NzFactory.CreateParameter returns NzParameter");

    var builder = new NzConnectionStringBuilder
    {
        Host = "127.0.0.1",
        Database = "JUST_DATA",
        UserName = "replay",
        Password = "p;ass",
        SslMode = SslMode.Disable,
        SendClientOsUser = false,
    };
    var reparsed = new NzConnectionStringBuilder(builder.ConnectionString);
    Check(!reparsed.SendClientOsUser, "connection string round-trips SendClientOsUser=false");
    Check(reparsed.ConnectionString.Contains("SendClientOsUser=False", StringComparison.OrdinalIgnoreCase),
        "round-tripped connection string carries SendClientOsUser");
    Check(builder.SafeConnectionString.Contains("Password=********", StringComparison.Ordinal),
        "SafeConnectionString redacts the password");

    // Replay-backed sync + async reads through the real wire protocol.
    NzReplayFixture fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
    await using var server = NzReplayServer.Start(fixture);
    using var connection = new NzConnection(
        "replay", "replay", "127.0.0.1", "JUST_DATA", server.Port, SecurityLevelCode.OnlyUnsecuredSession);
    connection.Open();

    long syncRows = 0;
    using (var command = connection.CreateCommand(fixture.Query))
    using (var reader = command.ExecuteReader())
    {
        Check(reader.FieldCount == fixture.ExpectedColumns, "sync reader column count");
        while (reader.Read())
        {
            syncRows++;
            if (syncRows == 1)
            {
                // dimdate column 0 is an INTEGER calendar key.
                _ = reader.GetFieldValue<int>(0);
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    Type fieldType = reader.GetFieldType(i);
                    if (fieldType == typeof(string))
                    {
                        _ = reader.GetFieldValue<string>(i);
                    }
                    else if (fieldType == typeof(DateTime))
                    {
                        _ = reader.GetFieldValue<DateTime>(i);
                    }
                }
            }
        }
    }
    Check(syncRows == fixture.ExpectedRows, $"sync reader row count ({syncRows})");

    long asyncRows = 0;
    await using (var command = connection.CreateCommand(fixture.Query))
    await using (var reader = await command.ExecuteReaderAsync())
    {
        while (await reader.ReadAsync())
        {
            asyncRows++;
        }
    }
    Check(asyncRows == fixture.ExpectedRows, $"async reader row count ({asyncRows})");

    Console.WriteLine($"AOT-SMOKE-OK rows={syncRows}");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"AOT-SMOKE-FAIL {ex}");
    return 1;
}
