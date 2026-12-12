// Kerberos authentication for the AUTH_REQ_KRB5(2) / AUTH_REQ_GSS(7) codes
// the appliance can request, built entirely on
// System.Net.Security.NegotiateAuthentication (.NET 7+) — the BCL's managed
// wrapper over the platform GSSAPI (libgssapi_krb5 on Linux) / SSPI
// (Windows). No third-party Kerberos library and no raw P/Invoke.
//
// Adapted from Smart Associates' SmartWire .NET driver
// (Protocol/KerberosAuth.cs, MIT licensed), which mirrors their JDBC
// driver. The GSS (7) path sends NegotiateAuthentication's tokens as they
// are; the sendauth (2) path strips and re-wraps the public GSS framing
// (see StripGssWrapper/WrapApRep below).
using System.Net;
using System.Net.Security;
using System.Text;

namespace JustyBase.NetezzaDriver;

/// <summary>
/// Kerberos client exchange for NPS authentication codes 2 (KRB5 sendauth)
/// and 7 (GSS). The exchange methods take the wire <see cref="Stream"/>
/// directly (synchronous I/O, also from the async handshake — one-time
/// login cost) and an <see cref="IGssContext"/> so tests can drive the
/// framing with a fake context.
/// </summary>
internal static class KerberosAuth
{
    internal sealed class Options
    {
        public string? Username;
        public string? Password;
        public string? Domain;
        public bool HasExplicitCredential => !string.IsNullOrEmpty(Username);
    }

    internal interface IGssContext
    {
        byte[]? GetOutgoingBlob(byte[]? incoming, out NegotiateAuthenticationStatusCode status);
        bool IsAuthenticated { get; }
        bool IsMutuallyAuthenticated { get; }
    }

    internal sealed class NegotiateContext : IGssContext
    {
        private readonly NegotiateAuthentication _n;
        public NegotiateContext(NegotiateAuthentication n) { _n = n; }
        public byte[]? GetOutgoingBlob(byte[]? incoming, out NegotiateAuthenticationStatusCode status)
            => _n.GetOutgoingBlob(incoming, out status);
        public bool IsAuthenticated => _n.IsAuthenticated;
        public bool IsMutuallyAuthenticated => _n.IsMutuallyAuthenticated;
    }

    /// <summary>
    /// The SPN the appliance expects: "netezza@host" in GSS host-based form
    /// on Linux/macOS; on Windows SSPI takes "netezza/host" (the "@" form is
    /// read as a user principal there and fails).
    /// </summary>
    internal static string BuildSpn(string host) =>
        OperatingSystem.IsWindows() ? $"netezza/{host.Trim('[', ']')}" : $"netezza@{host.Trim('[', ']')}";

    internal static NegotiateAuthentication BeginGssApi(string host, Options opts)
    {
        var clientOptions = new NegotiateAuthenticationClientOptions
        {
            Package = "Kerberos",
            TargetName = BuildSpn(host),
            RequireMutualAuthentication = true,
        };
        if (opts.HasExplicitCredential)
        {
            clientOptions.Credential = new NetworkCredential(opts.Username, opts.Password ?? string.Empty, opts.Domain ?? string.Empty);
        }

        try
        {
            return new NegotiateAuthentication(clientOptions);
        }
        catch (Exception e)
        {
            throw TranslateFailure(e, host);
        }
    }

    // ---- legacy KRB5 sendauth (auth code 2) --------------------------------
    // NegotiateAuthentication emits a standard GSS-API InitialContextToken:
    // 0x60 <len> 06 09 <krb5 OID> 01 00 <AP-REQ>. The bare AP-REQ that
    // sendauth wants is the payload after that public framing; on the way
    // back the server's bare AP-REP (token id 02 00) is wrapped so the
    // BCL stack can verify it.

    private static readonly byte[] Krb5Oid = { 0x2a, 0x86, 0x48, 0x86, 0xf7, 0x12, 0x01, 0x02, 0x02 };

    internal static byte[] StripGssWrapper(byte[] t)
    {
        static NetezzaException Bad(string why) => new($"Kerberos: cannot parse the GSS token: {why}");
        if (t.Length < 2 || t[0] != 0x60) throw Bad("it does not start with tag 0x60");
        int pos = 1;
        int outer = ReadDerLength(t, ref pos);
        if (outer != t.Length - pos) throw Bad("the outer length does not match the token");
        if (pos + 2 > t.Length || t[pos] != 0x06) throw Bad("no mechanism OID");
        int oidLen = t[pos + 1];
        pos += 2;
        if (pos + oidLen > t.Length || !t.AsSpan(pos, oidLen).SequenceEqual(Krb5Oid))
            throw Bad("the mechanism is not Kerberos v5");
        pos += oidLen;
        if (pos + 2 > t.Length || t[pos] != 0x01 || t[pos + 1] != 0x00) throw Bad("the token id is not AP-REQ (01 00)");
        pos += 2;
        if (pos >= t.Length || t[pos] != 0x6e) throw Bad("the payload is not an AP-REQ (tag 0x6e)");
        return t[pos..];
    }

    internal static byte[] WrapApRep(byte[] apRep)
    {
        int inner = 2 + Krb5Oid.Length + 2 + apRep.Length;
        var len = EncodeDerLength(inner);
        var r = new byte[1 + len.Length + inner];
        int p = 0;
        r[p++] = 0x60;
        len.CopyTo(r, p); p += len.Length;
        r[p++] = 0x06; r[p++] = (byte)Krb5Oid.Length;
        Krb5Oid.CopyTo(r, p); p += Krb5Oid.Length;
        r[p++] = 0x02; r[p++] = 0x00;
        apRep.CopyTo(r, p);
        return r;
    }

    private static int ReadDerLength(byte[] t, ref int pos)
    {
        if (pos >= t.Length) throw new NetezzaException("Kerberos: cannot parse the GSS token: truncated length");
        int first = t[pos++];
        if ((first & 0x80) == 0) return first;
        int n = first & 0x7f;
        if (n == 0 || n > 3 || pos + n > t.Length)
            throw new NetezzaException("Kerberos: cannot parse the GSS token: bad length");
        int len = 0;
        for (int i = 0; i < n; i++) len = (len << 8) | t[pos++];
        return len;
    }

    private static byte[] EncodeDerLength(int len) =>
        len < 0x80 ? [(byte)len]
        : len < 0x100 ? [(byte)0x81, (byte)len]
        : len < 0x10000 ? [(byte)0x82, (byte)(len >> 8), (byte)len]
        : [(byte)0x83, (byte)(len >> 16), (byte)(len >> 8), (byte)len];

    private static void WriteInt32(Stream s, int v)
    {
        Span<byte> b = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(b, v);
        s.Write(b);
    }

    private static int ReadInt32(Stream s)
    {
        Span<byte> b = stackalloc byte[4];
        s.ReadExactly(b);
        return System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(b);
    }

    private static byte[] ReadN(Stream s, int n)
    {
        if (n < 0 || n > (1 << 20))
            throw new NetezzaException($"Kerberos: token length {n} is out of range");
        var buf = new byte[n];
        s.ReadExactly(buf, 0, n);
        return buf;
    }

    private static int ReadByteExact(Stream s)
    {
        int b = s.ReadByte();
        if (b < 0) throw new NetezzaException("Kerberos: the server closed the connection during authentication");
        return b;
    }

    private static void WriteLenPrefixed(Stream s, byte[] payload)
    {
        WriteInt32(s, payload.Length);
        s.Write(payload, 0, payload.Length);
    }

    private static void SendFramed(Stream s, byte[] payload)
    {
        WriteInt32(s, payload.Length + 4);
        s.Write(payload, 0, payload.Length);
        s.Flush();
    }

    /// <summary>
    /// The legacy krb5_sendauth exchange (auth code 2):
    /// C->S [len]"KRB5_SENDAUTH_V1.0\0" [len]"netezza\0", S->C ack 0,
    /// C->S [len]bare AP-REQ, S->C status word + [len]bare AP-REP.
    /// The AP-REP is verified against the context; mutual authentication
    /// is required before this returns.
    /// </summary>
    internal static void RunSendauth(IGssContext neg, Stream stream, string host)
    {
        byte[]? init = neg.GetOutgoingBlob(null, out var status);
        if (status == NegotiateAuthenticationStatusCode.Completed)
        {
            throw new NetezzaException(
                "Kerberos: the security context completed before the AP-REP; refusing (mutual authentication is required)");
        }

        if (status != NegotiateAuthenticationStatusCode.ContinueNeeded)
            throw TranslateStatusFailure(status, host);
        if (init is not { Length: > 0 })
            throw new NetezzaException("Kerberos: the security context produced no AP-REQ");

        byte[] apReq = StripGssWrapper(init);

        WriteLenPrefixed(stream, Encoding.UTF8.GetBytes("KRB5_SENDAUTH_V1.0\0"));
        WriteLenPrefixed(stream, Encoding.UTF8.GetBytes("netezza\0"));
        stream.Flush();
        int ack = ReadByteExact(stream);
        if (ack != 0)
            throw new NetezzaException($"KRB5 sendauth: the server refused the version strings (ack byte {ack})");
        WriteLenPrefixed(stream, apReq);
        stream.Flush();

        _ = ReadInt32(stream); // status word ahead of the AP-REP (0 on success)
        int n = ReadInt32(stream);
        if (n <= 0 || n > (1 << 20))
            throw new NetezzaException($"KRB5 sendauth: AP-REP length {n} is out of range");
        byte[] apRep = ReadN(stream, n);
        neg.GetOutgoingBlob(WrapApRep(apRep), out status);
        if (status != NegotiateAuthenticationStatusCode.Completed)
        {
            throw new NetezzaException(
                $"Kerberos: AP-REP verification failed ({status}); the server is not authenticated, refusing to continue");
        }

        if (!neg.IsAuthenticated)
            throw new NetezzaException("Kerberos: the security context is not complete after the AP-REP; server not authenticated");
        if (!neg.IsMutuallyAuthenticated)
            throw new NetezzaException("Kerberos: the context is not mutually authenticated; the server did not prove its identity");
    }

    private const int MaxGssRounds = 8;

    /// <summary>
    /// The AUTH_REQ_GSS (7) exchange: tokens go straight onto the wire with
    /// the normal length framing; continuation frames are 'R' + int32 code
    /// (8 = GSS_CONTINUE with int32 length + token, 0 = AUTH_OK). Returns
    /// true when the server sent an AP-REP (mutual proof verified), false
    /// when it ended with AUTH_OK and no token (identity not proven —
    /// the caller decides whether that is acceptable).
    /// </summary>
    internal static bool RunGssExchange(IGssContext neg, Stream stream, string host, bool requireMutualAuthentication, Action? onCompletedWithoutApRep)
    {
        byte[]? outgoing = neg.GetOutgoingBlob(null, out var status);
        if (status != NegotiateAuthenticationStatusCode.Completed
            && status != NegotiateAuthenticationStatusCode.ContinueNeeded)
        {
            throw TranslateStatusFailure(status, host);
        }

        if (outgoing is { Length: > 0 })
            SendFramed(stream, outgoing);

        bool serverSentToken = false;
        int rounds = 0;
        while (true)
        {
            int t = ReadByteExact(stream);
            if (t != 'R')
                throw new NetezzaException($"GSS auth: expected 'R' continuation, got 0x{t:x2}");
            int c = ReadInt32(stream);
            if (c == 0)
            {
                if (serverSentToken)
                {
                    if (!neg.IsAuthenticated)
                    {
                        throw new NetezzaException(
                            "GSS auth: the security context is not complete; refusing AUTH_OK from an unauthenticated server");
                    }

                    if (!neg.IsMutuallyAuthenticated)
                    {
                        throw new NetezzaException(
                            "GSS auth: the context is not mutually authenticated; the server did not prove its identity");
                    }

                    return true;
                }

                if (requireMutualAuthentication)
                {
                    throw new NetezzaException(
                        "GSS auth: the server sent AUTH_OK without an AP-REP, so it did not prove its identity; " +
                        "Kerberos=true requires mutual authentication, refusing the connection");
                }

                onCompletedWithoutApRep?.Invoke();
                return false;
            }

            if (c != 8)
                throw new NetezzaException($"GSS auth: unexpected code {c} (expected GSS_CONTINUE=8 or OK=0)");
            if (++rounds > MaxGssRounds)
                throw new NetezzaException($"GSS auth: more than {MaxGssRounds} continuation rounds; refusing");

            serverSentToken = true;
            byte[] serverToken = ReadN(stream, ReadInt32(stream));
            byte[]? next = neg.GetOutgoingBlob(serverToken, out status);
            if (status != NegotiateAuthenticationStatusCode.Completed
                && status != NegotiateAuthenticationStatusCode.ContinueNeeded)
            {
                throw TranslateStatusFailure(status, host);
            }

            if (next is { Length: > 0 })
                SendFramed(stream, next);
        }
    }

    internal static NetezzaException? IpHostFailure(string host, object detail, Exception? inner = null)
    {
        string h = host.Trim('[', ']');
        if (!IPAddress.TryParse(h, out _)) return null;
        string msg =
            $"Kerberos: the host '{host}' is an IP address, so the SPN 'netezza/{host}' is not in the KDC. " +
            "Kerberos needs the appliance FQDN that matches the server's principal (netezza/<fqdn>) " +
            $"as Host. If the connection still fails with the FQDN, check the ticket with klist. [{detail}]";
        return inner is null ? new NetezzaException(msg) : new NetezzaException(msg, inner);
    }

    internal static Exception TranslateStatusFailure(NegotiateAuthenticationStatusCode status, string host)
    {
        if (IpHostFailure(host, $"status={status}") is { } ip)
            return ip;

        return status switch
        {
            NegotiateAuthenticationStatusCode.CredentialsExpired =>
                new NetezzaException("Kerberos ticket expired — run kinit and retry."),
            NegotiateAuthenticationStatusCode.InvalidCredentials or
            NegotiateAuthenticationStatusCode.UnknownCredentials or
            NegotiateAuthenticationStatusCode.GenericFailure =>
                new NetezzaException(
                    "No Kerberos ticket found — run kinit and retry (or configure an explicit " +
                    "principal/password via the KerberosUsername/KerberosPassword connection-string " +
                    $"properties for unattended use). [status={status}]"),
            NegotiateAuthenticationStatusCode.TargetUnknown =>
                new NetezzaException(
                    $"Kerberos SPN 'netezza/{host}' not found in the KDC — check that '{host}' is the " +
                    "appliance's FQDN exactly as it appears in the appliance's own keytab."),
            NegotiateAuthenticationStatusCode.InvalidToken =>
                new NetezzaException(
                    "Kerberos: mutual-auth verification failed — the server's AP-REP did not validate " +
                    "against our security context."),
            _ => new NetezzaException($"Kerberos authentication failed: {status}"),
        };
    }

    internal static Exception TranslateFailure(Exception e, string host)
    {
        string m = e.Message ?? string.Empty;
        if (IpHostFailure(host, m, e) is { } ip
            && !m.Contains("expired", StringComparison.OrdinalIgnoreCase)
            && !m.Contains("Clock skew", StringComparison.OrdinalIgnoreCase))
        {
            return ip;
        }

        if (m.Contains("No Kerberos credentials available", StringComparison.OrdinalIgnoreCase)
            || m.Contains("credentials cache", StringComparison.OrdinalIgnoreCase)
            || m.Contains("No credentials", StringComparison.OrdinalIgnoreCase))
        {
            return new NetezzaException(
                "No Kerberos ticket found — run kinit and retry (or configure an explicit " +
                "principal/password via the KerberosUsername/KerberosPassword connection-string " +
                "properties for unattended use).", e);
        }

        if (m.Contains("credentials have expired", StringComparison.OrdinalIgnoreCase)
            || m.Contains("Ticket expired", StringComparison.OrdinalIgnoreCase))
        {
            return new NetezzaException("Kerberos ticket expired — run kinit and retry.", e);
        }

        if (m.Contains("Server not found in Kerberos database", StringComparison.OrdinalIgnoreCase)
            || m.Contains("Cannot find KDC", StringComparison.OrdinalIgnoreCase))
        {
            return new NetezzaException(
                $"Kerberos SPN 'netezza/{host}' not found in the KDC — check that '{host}' is the " +
                "appliance's FQDN exactly as it appears in the appliance's own keytab.", e);
        }

        if (m.Contains("Clock skew", StringComparison.OrdinalIgnoreCase))
            return new NetezzaException("Kerberos authentication failed: clock skew too great between this host and the KDC.", e);

        return new NetezzaException($"Kerberos authentication failed: {m}", e);
    }
}
