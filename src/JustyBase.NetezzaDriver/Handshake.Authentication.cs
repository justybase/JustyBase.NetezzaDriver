using JustyBase.NetezzaDriver.Utility;
using Microsoft.Extensions.Logging;
using System.Diagnostics.CodeAnalysis;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;

namespace JustyBase.NetezzaDriver;

internal sealed partial class Handshake
{
    // CA5351: MD5 is mandated by the Netezza AUTH_REQ_MD5 handshake - the
    // server asks for exactly this digest of salt+password. It is a protocol
    // compatibility hash, not a credential-storage choice.
    [SuppressMessage("Security", "CA5351:ConnAuthenticate", Justification = "MD5 password hashing is required by the Netezza wire-protocol authentication handshake.")]
    private bool ConnAuthenticate(string password)
    {
        var beresp = _stream.ReadByte();
        _logger?.LogDebug("Got response: {Response}", beresp);

        if (beresp != (byte)BackendMessageCode.AuthenticationRequest)
        {
            _logger?.LogWarning("Authentication error");
            return false;
        }

        _logger?.LogDebug("auth got 'R' - request for password");
        int areq = PGUtil.ReadInt32(_stream);
        _logger?.LogDebug("areq = {Areq}", areq);

        switch (areq)
        {
            case AUTH_REQ_OK:
                // AUTH_OK without a preceding Kerberos exchange proves
                // nothing; refuse it when Kerberos was requested.
                if ((KerberosStrict || KerberosExplicitCredential) && !_krbCompleted)
                {
                    throw new NetezzaException(
                        "server sent AUTH_OK without a Kerberos exchange although Kerberos was " +
                        "requested; the server is not authenticated, refusing to continue");
                }

                _logger?.LogInformation("success");
                return true;

            case AUTH_REQ_PASSWORD:
                {
                    _logger?.LogInformation("Plain password requested");
                    if (KerberosStrict)
                    {
                        throw new NetezzaException(
                            $"the server offered password authentication (code {areq}) although Kerberos=true " +
                            "requires Kerberos mutual authentication; refusing the plaintext/password fallback");
                    }

                    byte[] passwordBytes = Encoding.UTF8.GetBytes(password);
                    PGUtil.WriteInt32(_stream, passwordBytes.Length + 1 + 4);
                    _stream.Write(passwordBytes);
                    _stream.WriteByte((byte)0);
                    _stream.Flush();
                    return true;
                }

            case AUTH_REQ_MD5:
                {
                    _logger?.LogInformation("Password type is MD5");
                    if (KerberosStrict)
                    {
                        throw new NetezzaException(
                            $"the server offered password authentication (code {areq}) although Kerberos=true " +
                            "requires Kerberos mutual authentication; refusing the plaintext/password fallback");
                    }

                    byte[] passwordBytes = Encoding.UTF8.GetBytes(password);
                    byte[] salt = new byte[2];
                    _stream.ReadExactly(salt, 0, 2);
                    var md5encoded = MD5.HashData(salt.Concat(passwordBytes).ToArray());
                    var md5pwd = Convert.ToBase64String(md5encoded);
                    var pwd = md5pwd.TrimEnd('=').ToArray();
                    _logger?.LogDebug("MD5 password response generated");

                    var pwdBytes = Encoding.UTF8.GetBytes(pwd);
                    // Int32 - Message length including self.
                    // String - The password.  Password may be encrypted.
                    PGUtil.WriteInt32(_stream, pwdBytes.Length + 1 + 4);
                    _stream.Write(pwdBytes);
                    _stream.WriteByte((byte)0);
                    _stream.Flush();
                    return true;
                }

            case AUTH_REQ_SHA256:
                {
                    _logger?.LogInformation("Password type is SHA-256");
                    if (KerberosStrict)
                    {
                        throw new NetezzaException(
                            $"the server offered password authentication (code {areq}) although Kerberos=true " +
                            "requires Kerberos mutual authentication; refusing the plaintext/password fallback");
                    }

                    byte[] passwordBytes = Encoding.UTF8.GetBytes(password);
                    byte[] salt = new byte[2];
                    _stream.ReadExactly(salt, 0, 2);
                    var sha256encoded = SHA256.HashData(salt.Concat(passwordBytes).ToArray());
                    var sha256pwd = Convert.ToBase64String(sha256encoded);
                    var pwd = sha256pwd.TrimEnd('=').ToArray();
                    _logger?.LogDebug("SHA256 password response generated");

                    var pwdBytes = Encoding.UTF8.GetBytes(pwd);
                    // Int32 - Message length including self.
                    // String - The password.  Password may be encrypted.
                    PGUtil.WriteInt32(_stream, pwdBytes.Length + 1 + 4);
                    _stream.Write(pwdBytes);
                    _stream.WriteByte((byte)0);
                    _stream.Flush();
                    return true;
                }

            case AUTH_REQ_KRB5:
                LastKerberosAuthCode = AUTH_REQ_KRB5;
                DoKrb5Auth(password);
                return true;

            case AUTH_REQ_GSS:
                LastKerberosAuthCode = AUTH_REQ_GSS;
                DoGssApiAuth(password);
                return true;

            default:
                throw new NetezzaException(
                    $"Unsupported authentication method requested by the server (code {areq}).");
        }
    }

    // CA5351: see ConnAuthenticate - MD5 is mandated by the handshake.
    [SuppressMessage("Security", "CA5351:ConnAuthenticateAsync", Justification = "MD5 password hashing is required by the Netezza wire-protocol authentication handshake.")]
    private async Task<bool> ConnAuthenticateAsync(string password, CancellationToken cancellationToken = default)
    {
        var beresp = await ReadByteAsync(cancellationToken).ConfigureAwait(false);
        _logger?.LogDebug("Got response: {Response}", beresp);

        if (beresp != (byte)BackendMessageCode.AuthenticationRequest)
        {
            _logger?.LogWarning("Authentication error");
            return false;
        }

        _logger?.LogDebug("auth got 'R' - request for password");
        int areq = await ReadInt32Async(cancellationToken).ConfigureAwait(false);
        _logger?.LogDebug("areq = {Areq}", areq);

        switch (areq)
        {
            case AUTH_REQ_OK:
                // AUTH_OK without a preceding Kerberos exchange proves
                // nothing; refuse it when Kerberos was requested.
                if ((KerberosStrict || KerberosExplicitCredential) && !_krbCompleted)
                {
                    throw new NetezzaException(
                        "server sent AUTH_OK without a Kerberos exchange although Kerberos was " +
                        "requested; the server is not authenticated, refusing to continue");
                }

                _logger?.LogInformation("success");
                return true;

            case AUTH_REQ_PASSWORD:
                {
                    _logger?.LogInformation("Plain password requested");
                    if (KerberosStrict)
                    {
                        throw new NetezzaException(
                            $"the server offered password authentication (code {areq}) although Kerberos=true " +
                            "requires Kerberos mutual authentication; refusing the plaintext/password fallback");
                    }

                    byte[] passwordBytes = Encoding.UTF8.GetBytes(password);
                    await WriteInt32Async(passwordBytes.Length + 1 + 4, cancellationToken).ConfigureAwait(false);
                    await _stream.WriteAsync(passwordBytes.AsMemory(), cancellationToken).ConfigureAwait(false);
                    await _stream.WriteAsync(new byte[] { 0 }, cancellationToken).ConfigureAwait(false);
                    await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                    return true;
                }

            case AUTH_REQ_MD5:
                {
                    _logger?.LogInformation("Password type is MD5");
                    if (KerberosStrict)
                    {
                        throw new NetezzaException(
                            $"the server offered password authentication (code {areq}) although Kerberos=true " +
                            "requires Kerberos mutual authentication; refusing the plaintext/password fallback");
                    }

                    byte[] passwordBytes = Encoding.UTF8.GetBytes(password);
                    byte[] salt = new byte[2];
                    await _stream.ReadExactlyAsync(salt.AsMemory(0, 2), cancellationToken).ConfigureAwait(false);
                    var md5encoded = MD5.HashData(salt.Concat(passwordBytes).ToArray());
                    var md5pwd = Convert.ToBase64String(md5encoded);
                    var pwd = md5pwd.TrimEnd('=').ToArray();
                    _logger?.LogDebug("MD5 password response generated");

                    var pwdBytes = Encoding.UTF8.GetBytes(pwd);
                    await WriteInt32Async(pwdBytes.Length + 1 + 4, cancellationToken).ConfigureAwait(false);
                    await _stream.WriteAsync(pwdBytes.AsMemory(), cancellationToken).ConfigureAwait(false);
                    await _stream.WriteAsync(new byte[] { 0 }, cancellationToken).ConfigureAwait(false);
                    await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                    return true;
                }

            case AUTH_REQ_SHA256:
                {
                    _logger?.LogInformation("Password type is SHA-256");
                    if (KerberosStrict)
                    {
                        throw new NetezzaException(
                            $"the server offered password authentication (code {areq}) although Kerberos=true " +
                            "requires Kerberos mutual authentication; refusing the plaintext/password fallback");
                    }

                    byte[] passwordBytes = Encoding.UTF8.GetBytes(password);
                    byte[] salt = new byte[2];
                    await _stream.ReadExactlyAsync(salt.AsMemory(0, 2), cancellationToken).ConfigureAwait(false);
                    var sha256encoded = SHA256.HashData(salt.Concat(passwordBytes).ToArray());
                    var sha256pwd = Convert.ToBase64String(sha256encoded);
                    var pwd = sha256pwd.TrimEnd('=').ToArray();
                    _logger?.LogDebug("SHA256 password response generated");

                    var pwdBytes = Encoding.UTF8.GetBytes(pwd);
                    await WriteInt32Async(pwdBytes.Length + 1 + 4, cancellationToken).ConfigureAwait(false);
                    await _stream.WriteAsync(pwdBytes.AsMemory(), cancellationToken).ConfigureAwait(false);
                    await _stream.WriteAsync(new byte[] { 0 }, cancellationToken).ConfigureAwait(false);
                    await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                    return true;
                }

            case AUTH_REQ_KRB5:
                LastKerberosAuthCode = AUTH_REQ_KRB5;
                DoKrb5Auth(password);
                return true;

            case AUTH_REQ_GSS:
                LastKerberosAuthCode = AUTH_REQ_GSS;
                DoGssApiAuth(password);
                return true;

            default:
                throw new NetezzaException(
                    $"Unsupported authentication method requested by the server (code {areq}).");
        }
    }



    // The Kerberos exchanges run with synchronous stream I/O even when the
    // caller opened asynchronously (one-time login cost, and
    // NegotiateAuthentication itself is synchronous) — the same split the
    // other drivers use between the login exchange and the query channel.
    private void DoKrb5Auth(string password)
    {
        System.Net.Security.NegotiateAuthentication neg;
        try
        {
            neg = KerberosAuth.BeginGssApi(_host, KerberosOptions);
        }
        catch (Exception e)
        {
            throw WrapKerberosFailure(e, AUTH_REQ_KRB5, password);
        }

        try
        {
            KerberosAuth.RunSendauth(new KerberosAuth.NegotiateContext(neg), _stream, _host);
            _krbCompleted = true;
        }
        catch (Exception e)
        {
            throw WrapKerberosFailure(e, AUTH_REQ_KRB5, password);
        }
        finally
        {
            neg.Dispose();
        }
    }

    private void DoGssApiAuth(string password)
    {
        System.Net.Security.NegotiateAuthentication neg;
        try
        {
            neg = KerberosAuth.BeginGssApi(_host, KerberosOptions);
        }
        catch (Exception e)
        {
            throw WrapKerberosFailure(e, AUTH_REQ_GSS, password);
        }

        try
        {
            KerberosAuth.RunGssExchange(
                new KerberosAuth.NegotiateContext(neg),
                _stream,
                _host,
                requireMutualAuthentication: KerberosStrict,
                onCompletedWithoutApRep: () => _logger?.LogWarning(
                    "GSS auth: the server ended the Kerberos exchange without an AP-REP, so its identity is not verified (set Kerberos=true to refuse such a server)"));
            _krbCompleted = true;
        }
        catch (Exception e)
        {
            throw WrapKerberosFailure(e, AUTH_REQ_GSS, password);
        }
        finally
        {
            neg.Dispose();
        }
    }

    // NPS sends the Kerberos codes also for a user name that does not exist.
    // When the caller supplied a password and did not ask for Kerberos, a
    // bare Kerberos error alone points the wrong way after a mistyped name:
    // name both causes, keeping the Kerberos detail attached.
    private Exception WrapKerberosFailure(Exception ex, int code, string password)
    {
        if (!KerberosStrict && !KerberosExplicitCredential && !string.IsNullOrEmpty(password)
            && ex is NetezzaException)
        {
            return new NetezzaException(
                $"the server asks for Kerberos login for user '{_authUser}' (authentication code {code}). " +
                "NPS sends this code also when the user name does not exist: check the user name, " +
                $"or connect with Kerberos (Kerberos=true). Kerberos detail: {ex.Message}",
                ex);
        }

        return ex;
    }
}
