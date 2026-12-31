using JustyBase.NetezzaDriver.Utility;
using Microsoft.Extensions.Logging;
using System.Net.Security;
using System.Runtime.Versioning;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace JustyBase.NetezzaDriver;

internal sealed partial class Handshake
{
    private bool ConnSecureSession(SecurityLevelCode securityLevel)
    {
        short information = HSV2_SSL_NEGOTIATE;
        int currSecLevel = (int)securityLevel;
        if (RequireForwardSecrecy && securityLevel == SecurityLevelCode.OnlyUnsecuredSession)
        {
            throw new NetezzaException(
                "RequireForwardSecrecy needs a TLS session, but an unsecured-only session was requested. " +
                "The connection was closed before authentication.");
        }

        if (RequireForwardSecrecy && securityLevel == SecurityLevelCode.PreferredUnsecured)
            currSecLevel = (int)SecurityLevelCode.PreferredSecuredSession;

        bool tlsEstablished = false;

        while (information != 0)
        {
            short opcode = information;
            if (information == HSV2_SSL_NEGOTIATE)
            {
                _logger?.LogDebug("Security Level requested = {SecurityLevel}", securityLevel);
            }

            PGUtil.WriteInt32(_stream, 2 + 4 + 4);
            PGUtil.WriteInt16(_stream, (short)opcode); //2
            PGUtil.WriteInt32(_stream, currSecLevel);//4
            _stream.Flush();

            var beresp = _stream.ReadByte();
            _logger?.LogDebug("Got response = {Response}", beresp);

            if (beresp == (byte)'S')
            {
                // The backend sends 'S' only in 3 cases
                // Client requests strict SSL and backend supports it.
                // Client requests preferred SSL and backend supports it.
                // Client requests preferred non-SSL, but backend supports only secured sessions.
                if (securityLevel == SecurityLevelCode.OnlyUnsecuredSession)
                {
                    throw new NetezzaException(
                        "The server requires a TLS session, but SecurityLevelCode.OnlyUnsecuredSession was requested.");
                }

                PGUtil.WriteInt32(_stream, 2 + 4);
                PGUtil.WriteInt16(_stream, (short)HSV2_SSL_CONNECT); // 12

                var sslStream = new SslStream(_stream, false);
                AuthenticateTlsClient(sslStream);
                _stream = sslStream;
                _stream.Flush();
                tlsEstablished = true;
                beresp = _stream.ReadByte();
            }

            if (beresp == (byte)'N')
            {
                if (!tlsEstablished && securityLevel == SecurityLevelCode.OnlySecuredSession)
                {
                    throw new NetezzaException(
                        "The server refused a TLS session while SecurityLevelCode.OnlySecuredSession was requested.");
                }

                if (!tlsEstablished && RequireForwardSecrecy)
                {
                    throw new NetezzaException(
                        "RequireForwardSecrecy needs a TLS session, but the server declined TLS. " +
                        "The connection was closed before authentication.");
                }

                if (!tlsEstablished)
                {
                    _logger?.LogDebug("Attempting unsecured session");
                }

                information = 0;
                return true;
            }
            else if (beresp == (byte)'E')
            {
                throw new NetezzaException("The server rejected the TLS security negotiation.");
            }
            else
            {
                throw new NetezzaException($"Unexpected TLS security negotiation response 0x{beresp:X2}.");
            }
        }

        return true;
    }

    private async Task<bool> ConnSecureSessionAsync(SecurityLevelCode securityLevel, CancellationToken cancellationToken = default)
    {
        short information = HSV2_SSL_NEGOTIATE;
        int currSecLevel = (int)securityLevel;
        if (RequireForwardSecrecy && securityLevel == SecurityLevelCode.OnlyUnsecuredSession)
        {
            throw new NetezzaException(
                "RequireForwardSecrecy needs a TLS session, but an unsecured-only session was requested. " +
                "The connection was closed before authentication.");
        }

        if (RequireForwardSecrecy && securityLevel == SecurityLevelCode.PreferredUnsecured)
            currSecLevel = (int)SecurityLevelCode.PreferredSecuredSession;

        bool tlsEstablished = false;

        while (information != 0)
        {
            short opcode = information;
            if (information == HSV2_SSL_NEGOTIATE)
            {
                _logger?.LogDebug("Security Level requested = {SecurityLevel}", securityLevel);
            }

            await WriteInt32Async(2 + 4 + 4, cancellationToken).ConfigureAwait(false);
            await WriteInt16Async(opcode, cancellationToken).ConfigureAwait(false);
            await WriteInt32Async(currSecLevel, cancellationToken).ConfigureAwait(false);
            await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);

            var beresp = await ReadByteAsync(cancellationToken).ConfigureAwait(false);
            _logger?.LogDebug("Got response = {Response}", beresp);

            if (beresp == (byte)'S')
            {
                if (securityLevel == SecurityLevelCode.OnlyUnsecuredSession)
                {
                    throw new NetezzaException(
                        "The server requires a TLS session, but SecurityLevelCode.OnlyUnsecuredSession was requested.");
                }

                await WriteInt32Async(2 + 4, cancellationToken).ConfigureAwait(false);
                await WriteInt16Async(HSV2_SSL_CONNECT, cancellationToken).ConfigureAwait(false);

                var sslStream = new SslStream(_stream, false);
                await AuthenticateTlsClientAsync(sslStream, cancellationToken).ConfigureAwait(false);
                _stream = sslStream;
                await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                tlsEstablished = true;
                beresp = await ReadByteAsync(cancellationToken).ConfigureAwait(false);
            }

            if (beresp == (byte)'N')
            {
                if (!tlsEstablished && securityLevel == SecurityLevelCode.OnlySecuredSession)
                {
                    throw new NetezzaException(
                        "The server refused a TLS session while SecurityLevelCode.OnlySecuredSession was requested.");
                }

                if (!tlsEstablished && RequireForwardSecrecy)
                {
                    throw new NetezzaException(
                        "RequireForwardSecrecy needs a TLS session, but the server declined TLS. " +
                        "The connection was closed before authentication.");
                }

                if (!tlsEstablished)
                {
                    _logger?.LogDebug("Attempting unsecured session");
                }

                information = 0;
                return true;
            }
            else if (beresp == (byte)'E')
            {
                throw new NetezzaException("The server rejected the TLS security negotiation.");
            }
            else
            {
                throw new NetezzaException($"Unexpected TLS security negotiation response 0x{beresp:X2}.");
            }
        }

        return true;
    }

    private SslClientAuthenticationOptions CreateSslClientOptions()
    {
        var options = new SslClientAuthenticationOptions
        {
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            AllowRenegotiation = false,
            TargetHost = _tlsTargetHost,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            RemoteCertificateValidationCallback = UserCertificateValidationCallback,
        };

        // On Linux the offered cipher list otherwise comes from the host
        // OpenSSL configuration, and a host without a system list (or with
        // static-RSA suites filtered out) cannot reach NPS 7.2, which
        // needs TLS_RSA_WITH_AES_256_CBC_SHA256. Offer our own list there:
        // TLS 1.3 and ECDHE/DHE suites first, then the static RSA suites
        // NPS 7.2 requires. Windows/macOS keep the OS defaults, whose
        // policy already includes what NPS needs.
        if (OperatingSystem.IsLinux())
        {
            try
            {
                options.CipherSuitesPolicy = GetLinuxCipherSuitesPolicy();
            }
            catch (Exception ex) when (ex is PlatformNotSupportedException or InvalidOperationException)
            {
                _logger?.LogWarning(ex, "TLS cipher suite policy could not be applied; keeping the OS default list.");
            }
        }

        return options;
    }

    private static CipherSuitesPolicy? _linuxCipherSuitesPolicy;

    [SupportedOSPlatform("linux")]
    private static CipherSuitesPolicy GetLinuxCipherSuitesPolicy()
        => _linuxCipherSuitesPolicy ??= new CipherSuitesPolicy(
        [
            TlsCipherSuite.TLS_AES_256_GCM_SHA384,
            TlsCipherSuite.TLS_AES_128_GCM_SHA256,
            TlsCipherSuite.TLS_CHACHA20_POLY1305_SHA256,
            TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384,
            TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256,
            TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_256_CBC_SHA384,
            TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_CBC_SHA256,
            TlsCipherSuite.TLS_ECDHE_RSA_WITH_CHACHA20_POLY1305_SHA256,
            TlsCipherSuite.TLS_DHE_RSA_WITH_AES_256_GCM_SHA384,
            TlsCipherSuite.TLS_DHE_RSA_WITH_AES_128_GCM_SHA256,
            TlsCipherSuite.TLS_DHE_RSA_WITH_AES_256_CBC_SHA256,
            TlsCipherSuite.TLS_DHE_RSA_WITH_AES_128_CBC_SHA256,
            TlsCipherSuite.TLS_RSA_WITH_AES_256_GCM_SHA384,
            TlsCipherSuite.TLS_RSA_WITH_AES_128_GCM_SHA256,
            TlsCipherSuite.TLS_RSA_WITH_AES_256_CBC_SHA256,
            TlsCipherSuite.TLS_RSA_WITH_AES_128_CBC_SHA256,
        ]);

    private void AuthenticateTlsClient(SslStream sslStream)
    {
        try
        {
            sslStream.AuthenticateAsClient(CreateSslClientOptions());
        }
        catch (AuthenticationException ex)
        {
            sslStream.Dispose();
            throw WrapTlsAuthenticationFailure(ex);
        }
        catch
        {
            sslStream.Dispose();
            throw;
        }

        ValidateForwardSecrecy(sslStream);
    }

    private async Task AuthenticateTlsClientAsync(SslStream sslStream, CancellationToken cancellationToken)
    {
        try
        {
            await sslStream.AuthenticateAsClientAsync(CreateSslClientOptions(), cancellationToken).ConfigureAwait(false);
        }
        catch (AuthenticationException ex)
        {
            sslStream.Dispose();
            throw WrapTlsAuthenticationFailure(ex);
        }
        catch
        {
            sslStream.Dispose();
            throw;
        }

        ValidateForwardSecrecy(sslStream);
    }

    private NetezzaException WrapTlsAuthenticationFailure(AuthenticationException ex)
    {
        if (_certificateError is not null)
        {
            return new NetezzaException(
                $"TLS certificate validation failed: {_certificateError}",
                ex);
        }

        if (_certificateCallbackInvoked)
        {
            return new NetezzaException(
                $"TLS certificate validation failed: {ex.Message} Set SslCertFilePath to the appliance CA PEM file if the chain is private.",
                ex);
        }

        // The callback never ran: negotiation itself failed (no shared
        // protocol version or cipher suite), which is a different problem
        // from a rejected certificate and must not be reported as one.
        return new NetezzaException(
            $"TLS handshake failed before certificate validation (no shared protocol version or cipher suite): {ex.Message}",
            ex);
    }

    private void ValidateForwardSecrecy(SslStream sslStream)
    {
        TlsCipherSuite suite;
        try
        {
            suite = sslStream.NegotiatedCipherSuite;
        }
        catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException)
        {
            return;
        }

        // Static RSA key exchange (TLS_RSA_WITH_*) has no forward secrecy:
        // anyone recording the session and later obtaining the server's RSA
        // key can decrypt it. TLS 1.3 and ECDHE/DHE suites do.
        bool hasForwardSecrecy = !suite.ToString().StartsWith("TLS_RSA_WITH_", StringComparison.Ordinal);
        if (hasForwardSecrecy)
            return;

        if (RequireForwardSecrecy)
        {
            sslStream.Dispose();
            throw new NetezzaException(
                $"Refusing TLS session without forward secrecy: negotiated cipher suite {suite} uses static RSA key exchange. " +
                "The connection was closed before authentication; use an appliance generation or configuration that offers ECDHE/DHE suites.");
        }

        _logger?.LogWarning(
            "TLS session negotiated without forward secrecy (cipher suite {CipherSuite}); recorded traffic can be decrypted if the server's RSA key is later obtained. Set RequireForwardSecrecy=true to refuse such sessions.",
            suite);
    }

    internal bool UserCertificateValidationCallback(
        object sender,
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors sslPolicyErrors)
    {
        _certificateCallbackInvoked = true;

        if (!_rejectUnauthorized)
        {
            _logger?.LogWarning(
                "TLS certificate validation is disabled; accepting policy errors {SslPolicyErrors}.",
                sslPolicyErrors);
            return true;
        }

        if (certificate is null
            || (sslPolicyErrors & SslPolicyErrors.RemoteCertificateNotAvailable) != 0)
        {
            _logger?.LogError("TLS peer did not provide a usable server certificate.");
            _certificateError = "the server did not provide a usable certificate";
            return false;
        }

        // SslStream owns the peer certificate. Dispose only a conversion we created.
        using var converted = certificate is X509Certificate2 ? null : new X509Certificate2(certificate);
        var peer = converted ?? (X509Certificate2)certificate;

        if (_verifyHostname)
        {
            // Windows can report only a chain error even when the name is wrong.
            // Rebuilding trust against a PEM file does not validate the endpoint.
            try
            {
                if ((sslPolicyErrors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0
                    || !peer.MatchesHostname(_tlsTargetHost))
                {
                    _logger?.LogError("TLS server certificate does not match host '{Host}'.", _tlsTargetHost);
                    _certificateError = DescribeCertificateProblem(peer, SslPolicyErrors.RemoteCertificateNameMismatch);
                    return false;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or CryptographicException)
            {
                _logger?.LogError(ex, "Cannot validate TLS certificate for host '{Host}'.", _tlsTargetHost);
                _certificateError = $"unable to verify the certificate for host '{_tlsTargetHost}'";
                return false;
            }
        }

        X509Certificate2Collection caCertificates = GetCaCertificates();
        if (caCertificates.Count > 0)
        {
            bool trusted = ValidateWithCustomTrust(peer, caCertificates);
            if (!trusted)
                _certificateError = DescribeCertificateProblem(peer, SslPolicyErrors.RemoteCertificateChainErrors);
            return trusted;
        }

        if ((sslPolicyErrors & SslPolicyErrors.RemoteCertificateChainErrors) != 0)
        {
            _logger?.LogError(
                "TLS certificate chain validation failed with policy errors: {SslPolicyErrors}.",
                sslPolicyErrors);
            if (chain is not null)
            {
                foreach (X509ChainStatus item in chain.ChainStatus)
                {
                    _logger?.LogError("ValidateServerCertificate {Message}", item.StatusInformation);
                }
            }
            _certificateError = DescribeCertificateProblem(peer, SslPolicyErrors.RemoteCertificateChainErrors);
            return false;
        }

        return true;
    }

    // Human-readable certificate problem for the exception the caller sees:
    // SslStream's own failure text does not name the cause. Includes the
    // SAN DNS/IP names when the mismatch is a name problem, the expiry date
    // only when the certificate is actually expired, and a pointer at
    // SslCertFilePath for untrusted chains.
    private string DescribeCertificateProblem(X509Certificate2 cert, SslPolicyErrors sslPolicyErrors)
    {
        try
        {
            var parts = new List<string>();

            if ((sslPolicyErrors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0)
            {
                var san = cert.Extensions.OfType<X509SubjectAlternativeNameExtension>().FirstOrDefault();
                string dnsNames = san is null ? string.Empty : string.Join(", ", san.EnumerateDnsNames());
                string ipAddresses = san is null
                    ? string.Empty
                    : string.Join(", ", san.EnumerateIPAddresses().Select(static ip => ip.ToString()));
                parts.Add(
                    $"host '{_tlsTargetHost}' does not match the certificate " +
                    $"(DNS names: {(dnsNames.Length > 0 ? dnsNames : "<none>")}; IP addresses: {(ipAddresses.Length > 0 ? ipAddresses : "<none>")})");
            }

            if ((sslPolicyErrors & SslPolicyErrors.RemoteCertificateChainErrors) != 0)
            {
                parts.Add(_sslCerFilePath is null
                    ? "the certificate chain is not trusted; set SslCertFilePath to the appliance CA PEM file"
                    : "the certificate chain does not validate against the configured CA PEM (SslCertFilePath)");
            }

            if (cert.NotAfter < DateTime.Now)
            {
                parts.Add($"the certificate expired on {cert.NotAfter:yyyy-MM-dd}");
            }

            return parts.Count > 0
                ? string.Join("; ", parts)
                : "the certificate was rejected by policy";
        }
        catch (Exception)
        {
            return "the certificate was rejected by policy";
        }
    }

    private bool ValidateWithCustomTrust(
        X509Certificate2 serverCertificate,
        X509Certificate2Collection caCertificates)
    {
        using var customChain = new X509Chain();
        customChain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        customChain.ChainPolicy.CustomTrustStore.AddRange(caCertificates);
        customChain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        customChain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
        // A custom chain bypasses SslStream's own application-policy check;
        // require the server-authentication EKU explicitly.
        customChain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));

        bool valid = customChain.Build(serverCertificate);
        if (!valid)
        {
            _logger?.LogError("TLS certificate is not trusted by the configured CA bundle.");
            foreach (X509ChainStatus item in customChain.ChainStatus)
            {
                _logger?.LogError("ValidateServerCertificate {Message}", item.StatusInformation);
            }
        }

        return valid;
    }

    private readonly object _caCertificateSync = new();
    private X509Certificate2Collection? _caCertificates;

    private X509Certificate2Collection GetCaCertificates()
    {
        if (string.IsNullOrWhiteSpace(_sslCerFilePath))
        {
            return [];
        }

        lock (_caCertificateSync)
        {
            if (_caCertificates is not null)
            {
                return _caCertificates;
            }

            var certificates = new X509Certificate2Collection();
            try
            {
                certificates.ImportFromPemFile(_sslCerFilePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                throw new NetezzaException(
                    $"Unable to load the TLS CA certificate '{_sslCerFilePath}': {ex.Message}",
                    ex);
            }

            if (certificates.Count == 0)
            {
                throw new NetezzaException(
                    $"The TLS CA certificate file '{_sslCerFilePath}' does not contain a PEM certificate.");
            }

            _caCertificates = certificates;
            return _caCertificates;
        }
    }
}
