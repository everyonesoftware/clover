using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Clover.Service.Pairing;

internal sealed class ConnectionUnavailableException(string message, Exception? cause = null) : IOException(message, cause);

// The caller owns the bounded TCP session. This protocol never enrolls a device or transfers data.
internal static class TrustedConnectionProtocol
{
    private static readonly SslApplicationProtocol Protocol = new("storage-connection/1");
    private static readonly SslApplicationProtocol RefreshProtocol = new("storage-route-refresh/1");
    private static readonly SslApplicationProtocol PeerProtocol = new("storage-peer-connection/1");
    private const SslProtocols Versions = SslProtocols.Tls12 | SslProtocols.Tls13;

    internal static Task ReplyPeerAsync(TcpClient connection, X509Certificate2 identity, Func<string, bool> isEnrolled,
        CancellationToken ct) => ReplyCoreAsync(connection, identity, PeerMessage(), PeerProtocol, isEnrolled, ct, null);

    internal static Task CheckPeerAsync(TcpClient connection, X509Certificate2 identity, string pin,
        CancellationToken ct, TimeSpan? timeBudget = null) => CheckCoreAsync(connection, identity, PeerMessage(),
            PeerProtocol, pin, ct, timeBudget, null);

    internal static Task ReplyAsync(TcpClient connection, X509Certificate2 identity, Guid network,
        Func<string, bool> isEnrolled, CancellationToken ct, Func<Stream, CancellationToken, Task>? refresh = null) =>
        ReplyCoreAsync(connection, identity, Message(network), Protocol, isEnrolled, ct, refresh);

    private static async Task ReplyCoreAsync(TcpClient connection, X509Certificate2 identity, byte[] expected,
        SslApplicationProtocol protocol, Func<string, bool> isEnrolled, CancellationToken ct, Func<Stream, CancellationToken, Task>? refresh)
    {
        using var tls = new SslStream(connection.GetStream());
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificateContext = SslStreamCertificateContext.Create(identity, null, offline: true),
            ClientCertificateRequired = true,
            RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null && isEnrolled(Fingerprint(cert)),
            CertificateChainPolicy = ChainPolicy(),
            EnabledSslProtocols = Versions,
            ApplicationProtocols = refresh is null ? [protocol] : [RefreshProtocol, protocol],
            AllowTlsResume = false,
            AllowRenegotiation = false,
        }, ct).ConfigureAwait(false);
        bool refreshing = refresh is not null && tls.NegotiatedApplicationProtocol == RefreshProtocol;
        string peer = VerifyTls(tls, identity, refreshing ? RefreshProtocol : protocol);
        var request = new byte[expected.Length];
        await tls.ReadExactlyAsync(request, ct).ConfigureAwait(false);
        if (!request.AsSpan().SequenceEqual(expected)) throw new InvalidDataException("Wrong trusted connection network or message.");
        if (!isEnrolled(peer)) throw new AuthenticationException("The device is no longer enrolled on this Clover network.");
        await tls.WriteAsync(expected, ct).ConfigureAwait(false);
        if (protocol == PeerProtocol) await tls.ShutdownAsync().WaitAsync(ct).ConfigureAwait(false);
        if (refreshing) await refresh!(tls, ct).ConfigureAwait(false);
    }

    internal static Task CheckAsync(TcpClient connection, X509Certificate2 identity, Guid network,
        string coordinatorFingerprint, CancellationToken ct, TimeSpan? timeBudget = null,
        Func<Stream, CancellationToken, Task>? refresh = null) => CheckCoreAsync(connection, identity, Message(network),
        refresh is null ? Protocol : RefreshProtocol, coordinatorFingerprint, ct, timeBudget, refresh);

    private static async Task CheckCoreAsync(TcpClient connection, X509Certificate2 identity, byte[] request,
        SslApplicationProtocol protocol, string coordinatorFingerprint, CancellationToken ct, TimeSpan? timeBudget,
        Func<Stream, CancellationToken, Task>? refresh)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeBudget is { } budget) deadline.CancelAfter(budget);
        var token = deadline.Token;
        int sawCertificate = 0;

        using var tls = new SslStream(connection.GetStream());
        try
        {
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "storage-connection",
                ClientCertificates = [identity],
                LocalCertificateSelectionCallback = (_, _, _, _, _) => identity,
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                {
                    Interlocked.Exchange(ref sawCertificate, 1);
                    return cert is not null && Fingerprint(cert) == coordinatorFingerprint;
                },
                CertificateChainPolicy = ChainPolicy(),
                EnabledSslProtocols = Versions,
                ApplicationProtocols = [protocol],
                AllowTlsResume = false,
                AllowRenegotiation = false,
            }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested &&
            Volatile.Read(ref sawCertificate) == 0)
        {
            throw new ConnectionUnavailableException("The coordinator did not respond before TLS timed out.", error);
        }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new AuthenticationException("The coordinator TLS identity check did not finish.", error);
        }
        catch (IOException error)
        {
            ct.ThrowIfCancellationRequested();
            // A transport EOF/reset before certificate validation is distinct from TLS
            // alerts and any interruption after a certificate has been presented.
            if (Volatile.Read(ref sawCertificate) == 0 &&
                error.InnerException is null or SocketException)
                throw new ConnectionUnavailableException("The peer disconnected before presenting its certificate.", error);
            throw new AuthenticationException("The peer did not complete TLS authentication.", error);
        }
        if (VerifyTls(tls, identity, protocol) != coordinatorFingerprint)
            throw new AuthenticationException("The coordinator certificate did not match the saved fingerprint.");

        try
        {
            await tls.WriteAsync(request, token).ConfigureAwait(false);
            var reply = new byte[request.Length];
            await tls.ReadExactlyAsync(reply, token).ConfigureAwait(false);
            if (!reply.AsSpan().SequenceEqual(request) ||
                (refresh is null && await tls.ReadAsync(new byte[1], token).ConfigureAwait(false) != 0))
                throw new InvalidDataException("The coordinator returned a different network or invalid response.");
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new InvalidDataException("The authenticated coordinator did not finish its reply.", error);
        }
        catch (IOException error)
        {
            ct.ThrowIfCancellationRequested();
            throw new InvalidDataException("The authenticated coordinator did not return a complete reply for this network.", error);
        }
        if (refresh is not null) await refresh(tls, ct).ConfigureAwait(false);
    }

    private static string VerifyTls(SslStream tls, X509Certificate2 identity, SslApplicationProtocol protocol)
    {
        if (!tls.IsEncrypted || !tls.IsMutuallyAuthenticated || tls.NegotiatedApplicationProtocol != protocol ||
            tls.LocalCertificate is not { } local || Fingerprint(local) != Fingerprint(identity))
            throw new AuthenticationException("Trusted connections require both device certificates and connection protocol version 1.");
        using var peer = tls.RemoteCertificate ?? throw new AuthenticationException("Missing peer certificate.");
        string fingerprint = Fingerprint(peer);
        if (fingerprint == Fingerprint(identity)) throw new AuthenticationException("Cannot check a connection to this device.");
        return fingerprint;
    }

    private static X509ChainPolicy ChainPolicy() => new()
    {
        DisableCertificateDownloads = true,
        RevocationMode = X509RevocationMode.NoCheck,
    };

    private static string Fingerprint(X509Certificate cert) => cert.GetCertHashString(HashAlgorithmName.SHA256);

    private static byte[] PeerMessage() => [1, ..new byte[16]];

    private static byte[] Message(Guid network)
    {
        if (network == Guid.Empty) throw new ArgumentException("Missing Clover network identity.", nameof(network));
        var message = new byte[17];
        message[0] = 1;
        network.TryWriteBytes(message.AsSpan(1), bigEndian: true, out _);
        return message;
    }
}
