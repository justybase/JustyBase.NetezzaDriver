using JustyBase.NetezzaDriver.TestSupport;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace JustyBase.NetezzaDriver.Tests;

/// <summary>
/// Pins the actual disclosure behaviour of <c>SendClientOsUser</c>: the option
/// must control both places where the local account can reach the appliance -
/// the version-4 handshake field and the client-info statement issued after
/// login. Property parsing alone would not catch a regression that keeps
/// sending the account.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ClientOsUserDisclosureTests
{
    private const short FieldClientOsUser = 16;

    [Fact]
    public void ClientInfoQuery_IncludesOsUsernameWhenDisclosureIsEnabled()
    {
        string sql = NzConnection.BuildClientInfoQuery(sendClientOsUser: true);

        Assert.Contains($"'OS Username: {Environment.UserName}'", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void ClientInfoQuery_OmitsOsUsernameWhenDisclosureIsDisabled()
    {
        string sql = NzConnection.BuildClientInfoQuery(sendClientOsUser: false);

        Assert.DoesNotContain("OS Username:", sql, StringComparison.Ordinal);
        Assert.Contains("'OS Platform:", sql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Version4Handshake_OSUserFieldReflectsTheDisclosureOption(bool sendClientOsUser)
    {
        string value = await RunVersion4HandshakeAndCaptureOsUserAsync(sendClientOsUser, asyncPath: false);

        Assert.Equal(sendClientOsUser ? Environment.UserName : string.Empty, value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Version4HandshakeAsync_OSUserFieldReflectsTheDisclosureOption(bool sendClientOsUser)
    {
        string value = await RunVersion4HandshakeAndCaptureOsUserAsync(sendClientOsUser, asyncPath: true);

        Assert.Equal(sendClientOsUser ? Environment.UserName : string.Empty, value);
    }

    /// <summary>
    /// Runs the version-4 handshake over a loopback socket and returns the
    /// decoded HSV2_CLIENT_OS_USER value the client sent. The handshake sends
    /// nine length-prefixed field packets (user, app name, client OS, host
    /// name, OS user, protocol, remote pid, client type, done); the scripted
    /// peer acknowledges each one except the final packet.
    /// </summary>
    private static async Task<string> RunVersion4HandshakeAndCaptureOsUserAsync(
        bool sendClientOsUser,
        bool asyncPath)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        using TcpClient peer = await listener.AcceptTcpClientAsync();

        string? captured = null;
        Task script = Task.Run(async () =>
        {
            NetworkStream stream = peer.GetStream();
            for (int index = 0; index < 9; index++)
            {
                byte[] packet = await ReadFieldPacketAsync(stream).ConfigureAwait(false);
                short field = BinaryPrimitives.ReadInt16BigEndian(packet);
                if (field == FieldClientOsUser)
                {
                    captured = Encoding.UTF8.GetString(packet[2..^1]); // strip the trailing NUL
                }

                if (index < 8)
                {
                    await stream.WriteAsync(new byte[] { (byte)'N' }).ConfigureAwait(false);
                    await stream.FlushAsync().ConfigureAwait(false);
                }
            }
        });

        var handshake = new Handshake(
            client.Client,
            client.GetStream(),
            "127.0.0.1",
            sslCerFilePath: null,
            loggerFactory: null,
            rejectUnauthorized: false,
            verifyHostname: false)
        {
            SendClientOsUser = sendClientOsUser,
        };

        bool completed = asyncPath
            ? await handshake.ConnSendHandshakeVersion4Async(4, "replay", pgOptions: null)
            : handshake.ConnSendHandshakeVersion4(4, "replay", pgOptions: null);

        Assert.True(completed);
        await script.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.NotNull(captured);
        return captured!;
    }

    private static async Task<byte[]> ReadFieldPacketAsync(NetworkStream stream)
    {
        byte[] header = new byte[4];
        await stream.ReadExactlyAsync(header).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32BigEndian(header);
        byte[] payload = new byte[length - 4];
        if (payload.Length > 0)
        {
            await stream.ReadExactlyAsync(payload).ConfigureAwait(false);
        }

        return payload;
    }
}
