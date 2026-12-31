using JustyBase.NetezzaDriver.TestSupport;
using System.Reflection;

namespace JustyBase.NetezzaDriver.Tests;

[Collection("Timing")]
[Trait("Category", "Unit")]
public sealed class MetadataCancellationTests
{
    [Fact]
    public void EveryMetaAsyncMethod_HasCancellationTokenTwin_AndKeepsOriginalSignature()
    {
        var methods = typeof(NzMetadata)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.Name.EndsWith("Async", StringComparison.Ordinal))
            .ToArray();
        var originals = methods
            .Where(m => m.GetParameters().LastOrDefault()?.ParameterType != typeof(CancellationToken))
            .ToArray();
        var withToken = methods
            .Where(m => m.GetParameters().LastOrDefault()?.ParameterType == typeof(CancellationToken))
            .ToArray();

        Assert.NotEmpty(originals);
        Assert.Equal(originals.Length, withToken.Length);
        foreach (var original in originals)
        {
            var originalTypes = original.GetParameters().Select(p => p.ParameterType).ToArray();
            Assert.Contains(withToken, twin =>
                twin.Name == original.Name
                && twin.ReturnType == original.ReturnType
                && twin.GetParameters().Select(p => p.ParameterType).SequenceEqual(
                    [.. originalTypes, typeof(CancellationToken)]));
        }
    }

    [Fact]
    public async Task PreCancelledToken_CancelsMetaQueries()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = NzReplayServer.Start(fixture);
        await using var connection = OpenConnection(server.Port);
        var meta = connection.Meta;

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var token = cts.Token;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => meta.GetSchemasAsync(token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => meta.GetCurrentDatabaseAsync(token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => meta.GetTableDdlAsync("SOME_TABLE", "ADMIN", null, token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => meta.GetTablesAsync("ADMIN", null, token));
    }

    private static NzConnection OpenConnection(int port)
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
            ConnectionTimeoutDuration = TimeSpan.FromSeconds(5),
        };
        connection.Open();
        return connection;
    }
}
