using System.Buffers.Binary;
using System.Net.Security;
using System.Text;

namespace JustyBase.NetezzaDriver.Tests;

/// <summary>
/// Kerberos exchange framing (sendauth code 2 / GSS code 7) driven with a
/// fake GSS context over in-memory streams, REMOTESOURCE rewriting for
/// ODBC-typed sessions, and Kerberos connection-string handling.
/// </summary>
[Trait("Category", "Unit")]
public sealed class KerberosTests
{
    private sealed class FakeGssContext : KerberosAuth.IGssContext
    {
        private readonly Queue<(byte[]? Out, NegotiateAuthenticationStatusCode Status)> _responses = new();

        public List<byte[]?> Incoming { get; } = [];
        public bool IsAuthenticated { get; set; } = true;
        public bool IsMutuallyAuthenticated { get; set; } = true;

        public void Enqueue(byte[]? outgoing, NegotiateAuthenticationStatusCode status)
            => _responses.Enqueue((outgoing, status));

        public byte[]? GetOutgoingBlob(byte[]? incoming, out NegotiateAuthenticationStatusCode status)
        {
            Incoming.Add(incoming);
            (byte[]? Out, NegotiateAuthenticationStatusCode Status) next = _responses.Dequeue();
            status = next.Status;
            return next.Out;
        }
    }

    private static byte[] GssToken(byte[] apPayload, byte tokenIdLow)
    {
        byte[] oid = { 0x2a, 0x86, 0x48, 0x86, 0xf7, 0x12, 0x01, 0x02, 0x02 };
        int inner = 2 + oid.Length + 2 + apPayload.Length;
        var result = new List<byte> { 0x60 };
        if (inner < 0x80)
            result.Add((byte)inner);
        else if (inner < 0x100)
        {
            result.Add(0x81);
            result.Add((byte)inner);
        }
        else
        {
            result.Add(0x82);
            result.Add((byte)(inner >> 8));
            result.Add((byte)inner);
        }
        result.Add(0x06);
        result.Add((byte)oid.Length);
        result.AddRange(oid);
        result.Add(0x01);
        result.Add(tokenIdLow);
        result.AddRange(apPayload);
        return result.ToArray();
    }

    private static byte[] I32(int v)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(b, v);
        return b;
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var result = new List<byte>();
        foreach (var p in parts)
            result.AddRange(p);
        return result.ToArray();
    }

    private static List<byte[]> ReadLenPrefixedAll(byte[] data)
    {
        var result = new List<byte[]>();
        int pos = 0;
        while (pos < data.Length)
        {
            int len = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(pos));
            pos += 4;
            result.Add(data[pos..(pos + len)]);
            pos += len;
        }
        return result;
    }

    [Fact]
    public void Sendauth_Exchange_SendsVersionStringsAndBareApReq_AndVerifiesApRep()
    {
        byte[] apReq = [0x6e, 0x03, 0x01, 0x02, 0x03];
        byte[] apRep = [0x6f, 0x04, 0x09, 0x08, 0x07, 0x06];
        var context = new FakeGssContext();
        context.Enqueue(GssToken(apReq, 0x00), NegotiateAuthenticationStatusCode.ContinueNeeded);
        context.Enqueue(null, NegotiateAuthenticationStatusCode.Completed);

        var serverBytes = Concat(
            new byte[] { 0 },                       // ack
            I32(0),                                 // status word
            I32(apRep.Length), apRep);             // AP-REP
        using var stream = new MemoryStream();
        stream.Write(serverBytes, 0, serverBytes.Length);
        stream.Position = 0;
        var wire = new MemoryStream();

        // RunSendauth reads and writes the same stream; use a duplex pair by
        // running it on a combined buffer: preload server bytes after output
        // is not possible on MemoryStream, so emulate with a PipeStream-like
        // approach: write server bytes into wire input via a custom stream.
        using var duplex = new DuplexStream(serverBytes);
        KerberosAuth.RunSendauth(context, duplex, "nps.example.com");

        var sent = ReadLenPrefixedAll(duplex.Written);
        Assert.Equal(3, sent.Count);
        Assert.Equal("KRB5_SENDAUTH_V1.0\0", Encoding.UTF8.GetString(sent[0]));
        Assert.Equal("netezza\0", Encoding.UTF8.GetString(sent[1]));
        Assert.Equal(apReq, sent[2]);

        // The AP-REP was wrapped in GSS framing for verification.
        byte[]? wrapped = context.Incoming[1];
        Assert.NotNull(wrapped);
        Assert.Equal(0x60, wrapped![0]);
        Assert.Equal(apRep, wrapped.AsSpan(wrapped.Length - apRep.Length).ToArray());
        _ = wire;
    }

    [Fact]
    public void Sendauth_RequiresMutualAuthentication()
    {
        byte[] apReq = [0x6e, 0x01, 0xAA];
        byte[] apRep = [0x6f, 0x01, 0xBB];
        var context = new FakeGssContext { IsMutuallyAuthenticated = false };
        context.Enqueue(GssToken(apReq, 0x00), NegotiateAuthenticationStatusCode.ContinueNeeded);
        context.Enqueue(null, NegotiateAuthenticationStatusCode.Completed);

        var serverBytes = Concat(new byte[] { 0 }, I32(0), I32(apRep.Length), apRep);
        using var duplex = new DuplexStream(serverBytes);

        var error = Assert.Throws<NetezzaException>(
            () => KerberosAuth.RunSendauth(context, duplex, "nps.example.com"));
        Assert.Contains("not mutually authenticated", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Sendauth_CompletedContextBeforeApRep_IsRefused()
    {
        var context = new FakeGssContext();
        context.Enqueue(GssToken([0x6e], 0x00), NegotiateAuthenticationStatusCode.Completed);
        using var duplex = new DuplexStream([]);

        var error = Assert.Throws<NetezzaException>(
            () => KerberosAuth.RunSendauth(context, duplex, "nps.example.com"));
        Assert.Contains("completed before the AP-REP", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GssExchange_CompletesWithApRep()
    {
        byte[] initToken = [0x60, 0x03, 0x01, 0x02, 0x03];
        byte[] serverToken = [0x60, 0x04, 0x09, 0x08, 0x07, 0x06];
        var context = new FakeGssContext();
        context.Enqueue(initToken, NegotiateAuthenticationStatusCode.ContinueNeeded);
        context.Enqueue(null, NegotiateAuthenticationStatusCode.Completed);

        var serverBytes = Concat(
            [(byte)'R'], I32(8), I32(serverToken.Length), serverToken,
            [(byte)'R'], I32(0));
        using var duplex = new DuplexStream(serverBytes);

        bool withoutApRep = KerberosAuth.RunGssExchange(
            context, duplex, "nps.example.com",
            requireMutualAuthentication: true,
            onCompletedWithoutApRep: () => Assert.Fail("AP-REP was sent, so this must not fire"));

        Assert.True(withoutApRep);
        // First framed send is exactly the init token with the total-length prefix.
        var sent = duplex.Written;
        Assert.Equal(initToken.Length + 4, BinaryPrimitives.ReadInt32BigEndian(sent.AsSpan(0)));
        Assert.Equal(initToken, sent.AsSpan(4).ToArray());
        Assert.Equal(serverToken, context.Incoming[1]);
    }

    [Fact]
    public void GssExchange_WithoutApRep_StrictRefusesNonStrictWarns()
    {
        byte[] initToken = [0x60, 0x03, 0x01, 0x02, 0x03];
        byte[] serverBytes = Concat([(byte)'R'], I32(0));

        var strictContext = new FakeGssContext();
        strictContext.Enqueue(initToken, NegotiateAuthenticationStatusCode.ContinueNeeded);
        using (var duplex = new DuplexStream(serverBytes))
        {
            var error = Assert.Throws<NetezzaException>(() => KerberosAuth.RunGssExchange(
                strictContext, duplex, "nps.example.com",
                requireMutualAuthentication: true,
                onCompletedWithoutApRep: null));
            Assert.Contains("without an AP-REP", error.Message, StringComparison.Ordinal);
        }

        var laxContext = new FakeGssContext();
        laxContext.Enqueue(initToken, NegotiateAuthenticationStatusCode.ContinueNeeded);
        bool warned = false;
        using var duplex2 = new DuplexStream(serverBytes);
        bool mutual = KerberosAuth.RunGssExchange(
            laxContext, duplex2, "nps.example.com",
            requireMutualAuthentication: false,
            onCompletedWithoutApRep: () => warned = true);
        Assert.False(mutual);
        Assert.True(warned);
    }

    [Theory]
    [InlineData("CREATE EXTERNAL TABLE t USING (REMOTESOURCE 'jdbc' DELIMITER '|') AS SELECT 1",
        "CREATE EXTERNAL TABLE t USING (REMOTESOURCE 'odbc' DELIMITER '|') AS SELECT 1")]
    [InlineData("INSERT INTO t SELECT * FROM EXTERNAL 'f' USING (REMOTESOURCE jdbc DELIMITER '|')",
        "INSERT INTO t SELECT * FROM EXTERNAL 'f' USING (REMOTESOURCE odbc DELIMITER '|')")]
    [InlineData("CREATE EXTERNAL TABLE t USING (REMOTESOURCE 'dotnet') AS SELECT 1",
        "CREATE EXTERNAL TABLE t USING (REMOTESOURCE 'odbc') AS SELECT 1")]
    [InlineData("SELECT * FROM EXTERNAL 'f' USING (REMOTESOURCE 'jdbc') -- REMOTESOURCE 'jdbc'",
        "SELECT * FROM EXTERNAL 'f' USING (REMOTESOURCE 'odbc') -- REMOTESOURCE 'jdbc'")]
    [InlineData("SELECT 'REMOTESOURCE jdbc' FROM EXTERNAL x", "SELECT 'REMOTESOURCE jdbc' FROM EXTERNAL x")]
    [InlineData("SELECT REMOTESOURCE jdbc", "SELECT REMOTESOURCE jdbc")]
    public void RemoteSourceRewrite_Cases(string sql, string expected)
    {
        Assert.Equal(expected, RemoteSourceRewrite.Rewrite(sql));
    }

    [Fact]
    public void KerberosConnectionString_ParsesRoundTripsAndMakesPasswordOptional()
    {
        using var connection = new NzConnection(
            "Host=nps.example.com;Database=SYSTEM;User=alice;Kerberos=true;" +
            "KerberosUsername=alice;KerberosDomain=EXAMPLE.COM");
        Assert.True(connection.KerberosEnabledConfigured);
        Assert.Contains("KerberosUsername=alice", connection.ConnectionString, StringComparison.Ordinal);
        Assert.Contains("KerberosDomain=EXAMPLE.COM", connection.ConnectionString, StringComparison.Ordinal);

        using var withPassword = new NzConnection(
            "Host=nps.example.com;Database=SYSTEM;User=svc;KerberosUsername=svc;KerberosPassword=s3cret");
        Assert.DoesNotContain("s3cret", withPassword.SafeConnectionString, StringComparison.Ordinal);
        Assert.Contains("KerberosUsername=svc", withPassword.SafeConnectionString, StringComparison.Ordinal);
    }

    [Fact]
    public void KerberosConnectionString_InvalidBooleanIsRejected()
    {
        Assert.Throws<NetezzaException>(() => new NzConnection(
            "Host=h;Database=d;User=u;Password=p;Kerberos=maybe"));
    }

    [Fact]
    public void EffectiveClientType_OdbcOnlyWhenKerberosRequestedAtUnspecifedType()
    {
        using var plain = new NzConnection("Host=h;Database=d;User=u;Password=p");
        Assert.Equal(ClientTypeId.SqlDotnet, plain.EffectiveClientType(ClientTypeId.SqlDotnet));

        using var kerberos = new NzConnection("Host=h;Database=d;User=u;Kerberos=true");
        Assert.Equal(ClientTypeId.SqlOdbc, kerberos.EffectiveClientType(ClientTypeId.SqlDotnet));
        // An explicitly requested type is caller intent and is preserved.
        Assert.Equal(ClientTypeId.SqlJdbc, kerberos.EffectiveClientType(ClientTypeId.SqlJdbc));
    }

    private sealed class DuplexStream : Stream
    {
        private readonly MemoryStream _input;
        private readonly MemoryStream _written = new();

        public DuplexStream(byte[] serverBytes)
        {
            _input = new MemoryStream(serverBytes);
        }

        public byte[] Written => _written.ToArray();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _input.Length;
        public override long Position { get => _input.Position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => _input.Read(buffer, offset, count);
        public override void Write(byte[] buffer, int offset, int count) => _written.Write(buffer, offset, count);
        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
