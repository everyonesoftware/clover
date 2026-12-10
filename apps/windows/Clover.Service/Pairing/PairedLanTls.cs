using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace Clover.Service.Pairing;

internal static class PairedLanTls
{
    internal const int Port = 48558;
    private static readonly SslApplicationProtocol Alpn = new("clover-paired-lan/1");
    private static readonly SslApplicationProtocol Introduced = new("clover-introduced-pair/1");
    private const SslProtocols Versions = SslProtocols.Tls12 | SslProtocols.Tls13;

    internal static async Task FetchAsync(TcpClient socket, X509Certificate2 identity, string target, Func<CancellationToken, byte[]> send,
        Action<string, PairedLanStatement[], CancellationToken> merge, Action requirePath, CancellationToken ct)
    {
        using var deadline = Deadline(ct);
        var token = deadline.Token;
        using var abort = token.Register(socket.Dispose);
        requirePath();
        using var tls = new SslStream(socket.GetStream(), leaveInnerStreamOpen: true);
        await AuthenticateClientAsync(tls, identity, target, Alpn, token).ConfigureAwait(false);
        if (Verify(tls, identity) != target) throw Rejected();
        requirePath();
        await tls.WriteAsync(send(token), token).ConfigureAwait(false);
        var statements = await PairedLanCodec.ReadBundleAsync(tls, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        requirePath();
        merge(target, statements, token);
    }

    internal static async Task ServeAsync(TcpClient socket, X509Certificate2 identity, Func<string, bool> authorize,
        Func<string, PairedLanStatement[], CancellationToken, byte[]> merge, Action requirePath, CancellationToken ct,
        Func<SslStream, string, Task>? receiveIntroduced = null)
    {
        using var deadline = Deadline(ct);
        var token = deadline.Token;
        using var abort = token.Register(socket.Dispose);
        string local = PairedLanCodec.Pin(identity);
        requirePath();
        using var tls = new SslStream(socket.GetStream(), leaveInnerStreamOpen: true);
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificateContext = SslStreamCertificateContext.Create(identity, null, offline: true),
            ClientCertificateRequired = true,
            RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null && PairedLanCodec.Pin(cert) is var pin &&
                pin != local && authorize(pin),
            CertificateChainPolicy = ChainPolicy(), EnabledSslProtocols = Versions, ApplicationProtocols = [Alpn, Introduced],
            AllowTlsResume = false, AllowRenegotiation = false,
        }, token).ConfigureAwait(false);
        if (tls.NegotiatedApplicationProtocol == Introduced)
        {
            var introducedPeer = Verify(tls, identity, Introduced);
            token.ThrowIfCancellationRequested();
            abort.Dispose();
            requirePath();
            if (receiveIntroduced is null || !authorize(introducedPeer)) throw Rejected();
            await receiveIntroduced(tls, introducedPeer).ConfigureAwait(false);
            return;
        }
        var peer = Verify(tls, identity);
        if (!authorize(peer)) throw Rejected();
        var statements = await PairedLanCodec.ReadBundleAsync(tls, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        requirePath();
        var reply = merge(peer, statements, token);
        token.ThrowIfCancellationRequested();
        requirePath();
        if (!authorize(peer)) throw Rejected();
        await tls.WriteAsync(reply, token).ConfigureAwait(false);
    }

    internal static async Task<PairingPeer> RequestIntroducedAsync(TcpClient socket, X509Certificate2 identity,
        string target, Action requirePath, Func<SslStream, Task<PairingPeer>> exchange, CancellationToken ct)
    {
        using var tls = new SslStream(socket.GetStream(), leaveInnerStreamOpen: true);
        using (var deadline = Deadline(ct))
        {
            using var abort = deadline.Token.Register(socket.Dispose);
            requirePath();
            await AuthenticateClientAsync(tls, identity, target, Introduced, deadline.Token).ConfigureAwait(false);
            if (Verify(tls, identity, Introduced) != target) throw Rejected();
            deadline.Token.ThrowIfCancellationRequested();
        }
        requirePath();
        return await exchange(tls).ConfigureAwait(false);
    }

    private static Task AuthenticateClientAsync(SslStream tls, X509Certificate2 identity, string target,
        SslApplicationProtocol alpn, CancellationToken ct) => tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
    {
        TargetHost = "clover-paired-lan", ClientCertificates = [identity],
        LocalCertificateSelectionCallback = (_, _, _, _, _) => identity,
        RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null && PairedLanCodec.Pin(cert) == target,
        CertificateChainPolicy = ChainPolicy(), EnabledSslProtocols = Versions, ApplicationProtocols = [alpn],
        AllowTlsResume = false, AllowRenegotiation = false,
    }, ct);

    private static string Verify(SslStream tls, X509Certificate2 identity, SslApplicationProtocol? expected = null)
    {
        string local = PairedLanCodec.Pin(identity);
        if (!tls.IsEncrypted || !tls.IsMutuallyAuthenticated || tls.NegotiatedApplicationProtocol != (expected ?? Alpn) ||
            tls.SslProtocol is not (SslProtocols.Tls12 or SslProtocols.Tls13) ||
            tls.LocalCertificate is not { } chosen || PairedLanCodec.Pin(chosen) != local) throw Rejected();
        using var cert = tls.RemoteCertificate ?? throw Rejected();
        var pin = PairedLanCodec.Pin(cert);
        return pin != local ? pin : throw Rejected();
    }

    private static X509ChainPolicy ChainPolicy() => new() { DisableCertificateDownloads = true, RevocationMode = X509RevocationMode.NoCheck };
    private static AuthenticationException Rejected() => new("Paired LAN mutual leaf authentication or authorization did not match.");

    private static CancellationTokenSource Deadline(CancellationToken ct)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        return budget;
    }
}
