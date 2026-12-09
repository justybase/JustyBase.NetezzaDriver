using Dapper;
using JustyBase.NetezzaDriver.TestSupport;
using System.Data.Common;

namespace JustyBase.NetezzaDriver.Tests;

/// <summary>
/// Dapper is a strict consumer of the ADO.NET surface: it creates commands,
/// adds parameters through <see cref="DbCommand.CreateParameter"/>, maps
/// readers through <c>IDataRecord</c> and uses both sync and async execution
/// paths. These tests pin the patterns shown in the Dapper example project.
/// </summary>
[Trait("Category", "Unit")]
public sealed class DapperCompatibilityTests
{
    [Fact]
    public async Task Query_MapsStronglyTypedRowsAndSubstitutesParameters()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = NzReplayServer.Start(fixture);
        await using var connection = Open(server.Port);

        var typed = (await connection.QueryAsync<DimDateRow>(
            "SELECT DATEKEY AS DateKey, ENGLISHDAYNAMEOFWEEK AS EnglishDayNameOfWeek " +
            "FROM JUST_DATA.ADMIN.DIMDATE")).ToList();
        Assert.Equal(fixture.ExpectedRows, typed.Count);
        Assert.Equal(20050101, typed[0].DateKey);
        Assert.Equal("Saturday", typed[0].EnglishDayNameOfWeek);

        var anonymous = (await connection.QueryAsync<DimDateRow>(
            "SELECT DATEKEY AS DateKey, ENGLISHDAYNAMEOFWEEK AS EnglishDayNameOfWeek " +
            "FROM JUST_DATA.ADMIN.DIMDATE WHERE DATEKEY > @minDateKey",
            new { minDateKey = 20000101 })).ToList();
        Assert.Equal(fixture.ExpectedRows, anonymous.Count);
        Assert.Contains("DATEKEY > 20000101", server.Queries[^1], StringComparison.Ordinal);

        var filters = new DynamicParameters();
        filters.Add("minDateKey", 20000102);
        var dynamicRows = (await connection.QueryAsync<DimDateRow>(
            "SELECT DATEKEY AS DateKey, ENGLISHDAYNAMEOFWEEK AS EnglishDayNameOfWeek " +
            "FROM JUST_DATA.ADMIN.DIMDATE WHERE DATEKEY > @minDateKey",
            filters)).ToList();
        Assert.Equal(fixture.ExpectedRows, dynamicRows.Count);
        Assert.Contains("DATEKEY > 20000102", server.Queries[^1], StringComparison.Ordinal);

        int[] ids = [20050101, 20050103];
        var selected = (await connection.QueryAsync<DimDateRow>(
            "SELECT DATEKEY AS DateKey, ENGLISHDAYNAMEOFWEEK AS EnglishDayNameOfWeek " +
            "FROM JUST_DATA.ADMIN.DIMDATE WHERE DATEKEY IN @Ids",
            new { Ids = ids })).ToList();
        Assert.Equal(fixture.ExpectedRows, selected.Count);
        Assert.Contains("DATEKEY IN (20050101,20050103)", server.Queries[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAndScalar_UseTheNormalCommandPaths()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = NzReplayServer.Start(fixture, new NzReplayOptions
        {
            ResponseOverride = (sql, _) => sql.StartsWith("CREATE", StringComparison.OrdinalIgnoreCase)
                ? BackendTestMessages.Success("INSERT 0 1")
                : null,
        });
        await using var connection = Open(server.Port);

        int affected = await connection.ExecuteAsync("CREATE TEMP TABLE dapper_demo (id INTEGER)");
        Assert.Equal(1, affected);
        Assert.Contains("CREATE TEMP TABLE dapper_demo", server.Queries[^1], StringComparison.Ordinal);

        int dateKey = await connection.ExecuteScalarAsync<int>(
            "SELECT DATEKEY FROM JUST_DATA.ADMIN.DIMDATE");
        Assert.Equal(20050101, dateKey); // replay returns the fixture row set; scalar reads the first value
        Assert.Contains("SELECT DATEKEY", server.Queries[^1], StringComparison.Ordinal);
    }

    private static NzConnection Open(int port)
    {
        var connection = new NzConnection(
            "replay",
            "replay",
            "127.0.0.1",
            "JUST_DATA",
            port,
            SecurityLevelCode.OnlyUnsecuredSession)
        {
            CommandTimeout = Timeout.InfiniteTimeSpan,
        };
        connection.Open();
        return connection;
    }

    public sealed class DimDateRow
    {
        public int DateKey { get; set; }
        public string EnglishDayNameOfWeek { get; set; } = string.Empty;
    }
}
