using System.IO.Pipes;
using System.Text;

namespace JustyBase.NetezzaDriver.Tests;

/// <summary>
/// Regression coverage for named-pipe EXTERNAL loads (REMOTESOURCE 'dotnet'):
/// the local-path safety checks added in 1.13.0 must not probe device paths
/// with FileInfo. Such a probe opens a pipe instance, consumes the server's
/// only listening instance and makes the real FileStream open fail with
/// "All pipe instances are busy" ("Error opening file" during imports).
/// </summary>
public sealed class ExternalTablePipePathTests
{
    [Fact]
    public void DevicePaths_AreRecognized()
    {
        Assert.True(NzConnection.IsDevicePath(@"\\.\pipe\JDE_probe"));
        Assert.True(NzConnection.IsDevicePath(@"\\.\pipe\JDE_probe"));
        Assert.False(NzConnection.IsDevicePath(@"C:\data\file.csv"));
        Assert.False(NzConnection.IsDevicePath(@"\\server\share\file.csv"));
    }

    [Fact]
    public void ResolveLocalFilePath_LeavesPipePathUntouched()
    {
        using var connection = new NzConnection();
        const string pipePath = @"\\.\pipe\JDE_resolve_probe";

        Assert.Equal(pipePath, connection.ResolveLocalFilePath(pipePath));
    }

    [Fact]
    public void ResolveLocalFilePath_LeavesPipePathUntouchedWithLocalDataDir()
    {
        using var connection = new NzConnection(
            $"Host=127.0.0.1;Database=JUST_DATA;User=u;Password=p;LocalDataDir={Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar)}");
        const string pipePath = @"\\.\pipe\JDE_resolve_probe_with_root";

        // A pipe is not "outside" a file root; the containment check only
        // applies to real file-system paths.
        Assert.Equal(pipePath, connection.ResolveLocalFilePath(pipePath));
    }

    [Fact]
    public async Task IsLinkOrReparsePoint_DoesNotConsumePipeInstance()
    {
        string pipeName = "JDE_link_probe_" + Guid.NewGuid().ToString("N")[..8];
        string pipePath = @"\\.\pipe\" + pipeName;

        using var server = new NamedPipeServerStream(
            pipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync();
            await using (var writer = new StreamWriter(server, new UTF8Encoding(false), 1024, leaveOpen: true))
            {
                await writer.WriteAsync("row");
                await writer.FlushAsync();
            }

            // Close the server so the client's ReadToEnd sees EOF.
            server.Dispose();
        });

        // The probe used to open (and leak) the only pipe instance here.
        Assert.False(NzConnection.IsLinkOrReparsePoint(pipePath));

        using var client = new FileStream(pipePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: false);
        using var reader = new StreamReader(client, Encoding.UTF8);
        Assert.Equal("row", await reader.ReadToEndAsync());

        await serverTask;
    }
}
