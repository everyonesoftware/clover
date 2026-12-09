using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Clover.Service.Pairing;

internal static class DeviceOverviewTls
{
    private static readonly SslApplicationProtocol Protocol = new("clover-device-overview/1");
    private const SslProtocols Versions = SslProtocols.Tls12 | SslProtocols.Tls13;

    internal static async Task<DeviceOverviewReply> FetchAsync(TcpClient socket, X509Certificate2 identity, string pin, Guid scope,
        Action requireScope, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        int sawCertificate = 0;
        using var tls = new SslStream(socket.GetStream());
        try
        {
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "clover-device-overview",
                ClientCertificates = [identity],
                LocalCertificateSelectionCallback = (_, _, _, _, _) => identity,
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                {
                    Interlocked.Exchange(ref sawCertificate, 1);
                    return cert is not null && Pin(cert) == pin;
                },
                CertificateChainPolicy = ChainPolicy(), EnabledSslProtocols = Versions, ApplicationProtocols = [Protocol],
                AllowTlsResume = false, AllowRenegotiation = false,
            }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested && Volatile.Read(ref sawCertificate) == 0)
        { throw new ConnectionUnavailableException("The peer did not present a TLS identity before the deadline.", error); }
        catch (IOException error) when (Volatile.Read(ref sawCertificate) == 0 && error.InnerException is null or SocketException)
        {
            ct.ThrowIfCancellationRequested();
            throw new ConnectionUnavailableException("The peer disconnected before presenting its TLS identity.", error);
        }
        if (Verify(tls, identity) != pin) throw new AuthenticationException("The device identity did not match enrollment.");
        requireScope();
        await tls.WriteAsync(DeviceOverviewWire.Request(scope), token).ConfigureAwait(false);
        var reply = await DeviceOverviewWire.ReadAsync(tls, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        requireScope();
        return reply;
    }

    internal static async Task ServeAsync(TcpClient socket, X509Certificate2 identity, Func<string, Guid?> authorize,
        Func<bool> sharing, Func<DeviceHardware?> collect, Func<bool, Func<ValueTask>, ValueTask> publish,
        CancellationToken ct)
    {
        using var tls = new SslStream(socket.GetStream());
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificateContext = SslStreamCertificateContext.Create(identity, null, offline: true),
            ClientCertificateRequired = true,
            RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null && authorize(Pin(cert)).HasValue,
            CertificateChainPolicy = ChainPolicy(), EnabledSslProtocols = Versions, ApplicationProtocols = [Protocol],
            AllowTlsResume = false, AllowRenegotiation = false,
        }, ct).ConfigureAwait(false);
        string pin = Verify(tls, identity);
        var request = new byte[17];
        await tls.ReadExactlyAsync(request, ct).ConfigureAwait(false);
        var scope = authorize(pin);
        if (scope is null || !request.AsSpan().SequenceEqual(DeviceOverviewWire.Request(scope.Value)))
            throw new AuthenticationException("The device overview scope did not match enrollment.");

        ct.ThrowIfCancellationRequested();
        bool enabled = sharing();
        var hardware = enabled ? collect() : null;
        var status = !enabled ? DeviceOverviewStatus.SharingOff : hardware is null
            ? DeviceOverviewStatus.InventoryUnavailable : DeviceOverviewStatus.Snapshot;
        byte[] reply = DeviceOverviewWire.Encode(new(status, hardware));
        if (authorize(pin) != scope) throw new AuthenticationException("The device overview scope was retired.");
        ct.ThrowIfCancellationRequested();
        await publish(enabled, () => tls.WriteAsync(reply, ct)).ConfigureAwait(false);
        await tls.ShutdownAsync().WaitAsync(ct).ConfigureAwait(false);
    }

    private static string Verify(SslStream tls, X509Certificate2 identity)
    {
        if (!tls.IsEncrypted || !tls.IsMutuallyAuthenticated || tls.NegotiatedApplicationProtocol != Protocol ||
            tls.SslProtocol is not (SslProtocols.Tls12 or SslProtocols.Tls13) || tls.LocalCertificate is not { } local || Pin(local) != Pin(identity))
            throw new AuthenticationException("Overview requires mutual TLS with the enrolled identity and overview ALPN.");
        using var cert = tls.RemoteCertificate ?? throw new AuthenticationException("Missing peer certificate.");
        var pin = Pin(cert);
        return pin != Pin(identity) ? pin : throw new AuthenticationException("Cannot exchange an overview with this device.");
    }

    internal static string Pin(X509Certificate cert) => cert.GetCertHashString(HashAlgorithmName.SHA256);
    private static X509ChainPolicy ChainPolicy() => new() { DisableCertificateDownloads = true, RevocationMode = X509RevocationMode.NoCheck };
}
