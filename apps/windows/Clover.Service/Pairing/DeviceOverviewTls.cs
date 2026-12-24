using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Clover.Service.Pairing;

internal sealed class OverviewWrongPeerException() : AuthenticationException("The device at this address does not match the pairing.");

internal sealed class HealthCompletionTimeoutException(OperationCanceledException cause)
    : OperationCanceledException("The peer replied, but the health exchange did not complete before the deadline.", cause);

internal static class DeviceOverviewTls
{
    private static readonly SslApplicationProtocol V1 = new("clover-device-overview/1");
    private static readonly SslApplicationProtocol V2 = new("clover-device-overview/2");
    private const SslProtocols Versions = SslProtocols.Tls12 | SslProtocols.Tls13;

    internal static async Task<DeviceOverviewReply> FetchAsync(TcpClient socket, X509Certificate2 identity, string pin, Guid scope,
        Action requireScope, CancellationToken ct, bool requireV2 = false)
        => (await ExchangeAsync(socket, identity, pin, scope, requireScope, ct, requireV2, health: false).ConfigureAwait(false)).Reply!;

    internal static async Task<TimeSpan> ProbeAsync(TcpClient socket, X509Certificate2 identity, string pin, Guid scope,
        Action requireScope, CancellationToken ct, TimeProvider? clock = null) =>
        (await ExchangeAsync(socket, identity, pin, scope, requireScope, ct, requireV2: true, health: true, clock).ConfigureAwait(false)).RoundTrip;

    private static async Task<(DeviceOverviewReply? Reply, TimeSpan RoundTrip)> ExchangeAsync(TcpClient socket, X509Certificate2 identity, string pin, Guid scope,
        Action requireScope, CancellationToken ct, bool requireV2, bool health, TimeProvider? clock = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        int sawCertificate = 0;
        bool wrongPeer = false;
        using var tls = new SslStream(socket.GetStream());
        if (health) requireScope();
        token.ThrowIfCancellationRequested();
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
                    wrongPeer = cert is not null && Pin(cert) != pin;
                    return cert is not null && !wrongPeer;
                },
                CertificateChainPolicy = ChainPolicy(), EnabledSslProtocols = Versions, ApplicationProtocols = health ? [V2] : [V2, V1],
                AllowTlsResume = false, AllowRenegotiation = false,
            }, token).ConfigureAwait(false);
        }
        catch (Exception error) when (wrongPeer && error is AuthenticationException or IOException)
        { ct.ThrowIfCancellationRequested(); throw new OverviewWrongPeerException(); }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested && Volatile.Read(ref sawCertificate) == 0)
        { throw new ConnectionUnavailableException("The peer did not present a TLS identity before the deadline.", error); }
        catch (IOException error) when (Volatile.Read(ref sawCertificate) == 0 && error.InnerException is null or SocketException)
        {
            ct.ThrowIfCancellationRequested();
            throw new ConnectionUnavailableException("The peer disconnected before presenting its TLS identity.", error);
        }
        if (Verify(tls, identity) != pin) throw new AuthenticationException("The device identity did not match enrollment.");
        bool version2 = tls.NegotiatedApplicationProtocol == V2;
        if (requireV2 && !version2) throw new AuthenticationException("A new overview route requires protocol version 2.");
        var request = DeviceOverviewWire.Request(scope, health);
        requireScope();
        token.ThrowIfCancellationRequested();
        clock ??= TimeProvider.System;
        long sentAt = health ? clock.GetTimestamp() : 0;
        await tls.WriteAsync(request, token).ConfigureAwait(false);
        if (health)
        {
            var frame = new byte[1];
            await tls.ReadExactlyAsync(frame, token).ConfigureAwait(false);
            var roundTrip = clock.GetElapsedTime(sentAt);
            if (frame[0] != 2) throw new InvalidDataException("Invalid device health response.");
            try
            {
                token.ThrowIfCancellationRequested();
                requireScope();
                frame[0] = 3;
                await tls.WriteAsync(frame, token).ConfigureAwait(false);
                await tls.FlushAsync(token).ConfigureAwait(false);
                if (await tls.ReadAsync(frame, token).ConfigureAwait(false) != 1 || frame[0] != 4)
                    throw new InvalidDataException("Missing or invalid device health completion.");
                if (await tls.ReadAsync(frame, token).ConfigureAwait(false) != 0)
                    throw new InvalidDataException("Unexpected bytes after device health completion.");
                token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException error) when (token.IsCancellationRequested && error.CancellationToken == token)
            {
                throw new HealthCompletionTimeoutException(error);
            }
            requireScope();
            return (null, roundTrip);
        }
        var reply = await DeviceOverviewWire.ReadAsync(tls, token, version2).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        requireScope();
        return (reply, default);
    }

    internal static async Task ServeAsync(TcpClient socket, X509Certificate2 identity, Func<string, Guid?> authorize,
        Func<DeviceHardware?> collect, Func<Func<ValueTask>, ValueTask> publish,
        CancellationToken ct, Func<IReadOnlyList<DeviceRouteOffer>>? liveOffers = null,
        Action? requirePublication = null, Action? requireHealthScope = null, Action? healthReceipt = null)
    {
        using var tls = new SslStream(socket.GetStream());
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificateContext = SslStreamCertificateContext.Create(identity, null, offline: true),
            ClientCertificateRequired = true,
            RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null && authorize(Pin(cert)).HasValue,
            CertificateChainPolicy = ChainPolicy(), EnabledSslProtocols = Versions, ApplicationProtocols = [V2, V1],
            AllowTlsResume = false, AllowRenegotiation = false,
        }, ct).ConfigureAwait(false);
        string pin = Verify(tls, identity);
        var request = new byte[17];
        await tls.ReadExactlyAsync(request, ct).ConfigureAwait(false);
        var scope = authorize(pin);
        bool health = request[0] == 2 && tls.NegotiatedApplicationProtocol == V2;
        if (scope is null || !request.AsSpan().SequenceEqual(DeviceOverviewWire.Request(scope.Value, health)))
            throw new AuthenticationException("The device overview scope did not match enrollment.");

        if (health)
        {
            await publish(() =>
            {
                requireHealthScope?.Invoke();
                ct.ThrowIfCancellationRequested();
                return tls.WriteAsync(new byte[] { 2 }, ct);
            }).ConfigureAwait(false);
            await tls.FlushAsync(ct).ConfigureAwait(false);
            await tls.ReadExactlyAsync(request.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (request[0] != 3) throw new InvalidDataException("Invalid device health receipt.");
            if (authorize(pin) != scope) throw new AuthenticationException("The device health scope was retired.");
            await publish(() =>
            {
                requireHealthScope?.Invoke();
                ct.ThrowIfCancellationRequested();
                healthReceipt?.Invoke();
                return tls.WriteAsync(new byte[] { 4 }, ct);
            }).ConfigureAwait(false);
            await tls.ShutdownAsync().WaitAsync(ct).ConfigureAwait(false);
            return;
        }

        ct.ThrowIfCancellationRequested();
        var hardware = collect();
        if (authorize(pin) != scope) throw new AuthenticationException("The device overview scope was retired.");
        ct.ThrowIfCancellationRequested();
        await publish(() =>
        {
            var status = hardware is null ? DeviceOverviewStatus.InventoryUnavailable : DeviceOverviewStatus.Snapshot;
            var reply = DeviceOverviewWire.Encode(new(status, hardware));
            if (tls.NegotiatedApplicationProtocol == V2)
                reply = DeviceOverviewWire.AddOffers(reply, liveOffers?.Invoke() ?? []);
            // Offer collection can run native scope checks. Recheck the owner after them.
            requirePublication?.Invoke();
            ct.ThrowIfCancellationRequested();
            return tls.WriteAsync(reply, ct);
        }).ConfigureAwait(false);
        await tls.ShutdownAsync().WaitAsync(ct).ConfigureAwait(false);
    }

    private static string Verify(SslStream tls, X509Certificate2 identity)
    {
        if (!tls.IsEncrypted || !tls.IsMutuallyAuthenticated || (tls.NegotiatedApplicationProtocol != V1 && tls.NegotiatedApplicationProtocol != V2) ||
            tls.SslProtocol is not (SslProtocols.Tls12 or SslProtocols.Tls13) || tls.LocalCertificate is not { } local || Pin(local) != Pin(identity))
            throw new AuthenticationException("Overview requires mutual TLS with the enrolled identity and overview ALPN.");
        using var cert = tls.RemoteCertificate ?? throw new AuthenticationException("Missing peer certificate.");
        var pin = Pin(cert);
        return pin != Pin(identity) ? pin : throw new AuthenticationException("Cannot exchange an overview with this device.");
    }

    internal static string Pin(X509Certificate cert) => cert.GetCertHashString(HashAlgorithmName.SHA256);
    private static X509ChainPolicy ChainPolicy() => new() { DisableCertificateDownloads = true, RevocationMode = X509RevocationMode.NoCheck };
}
