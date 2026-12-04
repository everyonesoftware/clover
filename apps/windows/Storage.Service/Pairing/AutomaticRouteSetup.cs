using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Storage.Service.Pairing;

internal static class AutomaticRouteSetup
{
    internal const int Port = 48555;
    private const byte Ready = 0x52;
    private const byte Done = 0x44;
    private const int RecordSize = 7;
    internal static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    internal static bool IsRouteFailure(Exception error) => error is IOException or InvalidDataException or
        ArgumentException or AuthenticationException or SocketException or TimeoutException or OperationCanceledException or
        UnauthorizedAccessException or CryptographicException or NetworkInformationException;

    internal static async Task RunAsync(Stream stream, bool host, X509Certificate2 identity, TrustRecord peer, Guid? generation,
        TrustedRoutes routes, Func<IReadOnlyList<PairingEndpoint>> receive, Func<PairingEndpoint, IReadOnlyList<PairingEndpoint>> current,
        Action<PairingRouteOutcome> report, CancellationToken ct, bool publishAfterDone = false, Action? requireScope = null)
    {
        int saved = 0, attempted = 0;
        bool completed = false;
        var lan = RouteVerification.NotOffered;
        var tailscale = RouteVerification.NotOffered;
        var verified = new System.Collections.Concurrent.ConcurrentBag<ConnectionRoute>();
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!routes.IsCurrent(identity, peer, generation))
                throw new AuthenticationException("The pairing changed before automatic route setup.");
            await TrustedListener.RunAutomaticAsync(receive(), identity, peer.NetworkId,
                pin => pin == peer.Fingerprint && routes.IsCurrent(identity, peer, generation), current,
                (advertised, token) => ExchangeAsync(stream, host, advertised, VerifyAsync, token, requireScope,
                    bestEffort: !publishAfterDone), ct).ConfigureAwait(false);
            if (publishAfterDone)
            {
                routes.PublishVerified(verified, identity, peer, generation, ct, requireScope);
                saved = verified.Count;
            }
            completed = true;
        }
        finally { report(new(saved, attempted, completed, lan, tailscale)); }

        async Task VerifyAsync(ConnectionRoute route, CancellationToken token)
        {
            Interlocked.Increment(ref attempted);
            RouteVerification status;
            try
            {
                if (publishAfterDone)
                {
                    await routes.VerifyAsync(route, identity, peer, generation, token).ConfigureAwait(false);
                    verified.Add(route);
                }
                else
                {
                    await routes.CheckAndSaveAsync(route, identity, peer, generation, token).ConfigureAwait(false);
                    Interlocked.Increment(ref saved);
                }
                status = RouteVerification.Verified;
            }
            catch (Exception error) when (error is ConnectionUnavailableException or SocketException or TimeoutException or NetworkInformationException)
            { status = RouteVerification.Unavailable; }
            catch (Exception error) when (error is AuthenticationException or InvalidDataException)
            { status = RouteVerification.AuthenticationRejected; }
            token.ThrowIfCancellationRequested();
            // Valid Ready has at most one offer per mode. Each worker owns one result.
            if (route.Mode == PairingMode.Lan) lan = status;
            else tailscale = status;
        }
    }

    internal static async Task ExchangeAsync(Stream stream, bool host, IReadOnlyList<ConnectionRoute> advertised,
        Func<ConnectionRoute, CancellationToken, Task> verifyAndSave, CancellationToken ct, Action? requireScope = null,
        bool bestEffort = true)
    {
        requireScope?.Invoke();
        if (host) await stream.WriteAsync(Encode(advertised), ct).ConfigureAwait(false);
        var routes = await ReadReadyAsync(stream, ct).ConfigureAwait(false);
        requireScope?.Invoke();
        if (!host) await stream.WriteAsync(Encode(advertised), ct).ConfigureAwait(false);

        // The two modes are independent. Reject a bad pin on one endpoint without replacing
        // it or retrying unscoped; a different explicitly advertised mode is a separate check.
        await Task.WhenAll(routes.Select(VerifyAsync)).ConfigureAwait(false);
        requireScope?.Invoke();
        await stream.WriteAsync(new byte[] { Done }, ct).ConfigureAwait(false);
        var done = new byte[1];
        await stream.ReadExactlyAsync(done, ct).ConfigureAwait(false);
        if (done[0] != Done) throw new InvalidDataException("Unexpected automatic route completion message.");

        async Task VerifyAsync(ConnectionRoute route)
        {
            ct.ThrowIfCancellationRequested();
            try { await verifyAndSave(route, ct).ConfigureAwait(false); }
            catch (Exception error) when (bestEffort && IsRouteFailure(error) && !ct.IsCancellationRequested) { }
        }
    }

    private static async Task<ConnectionRoute[]> ReadReadyAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[2];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        if (header[0] != Ready || header[1] > 2) throw new InvalidDataException("Invalid automatic route header.");
        var routes = new ConnectionRoute[header[1]];
        var record = new byte[RecordSize];
        byte previous = 0;
        for (int i = 0; i < routes.Length; i++)
        {
            await stream.ReadExactlyAsync(record, ct).ConfigureAwait(false);
            byte mode = record[0];
            var address = new IPAddress(record.AsSpan(1, 4));
            int port = BinaryPrimitives.ReadUInt16BigEndian(record.AsSpan(5));
            if (mode <= previous || !Eligible(mode, address) || port != Port)
                throw new InvalidDataException("Invalid automatic route endpoint or order.");
            routes[i] = new(mode == 1 ? PairingMode.Lan : PairingMode.Tailscale, address.ToString(), port);
            previous = mode;
        }
        return routes;
    }

    private static byte[] Encode(IReadOnlyList<ConnectionRoute> routes)
    {
        if (routes.Count > 2) throw new ArgumentException("Too many automatic route endpoints.");
        var bytes = new byte[2 + routes.Count * RecordSize];
        bytes[0] = Ready;
        bytes[1] = (byte)routes.Count;
        byte previous = 0;
        int offset = 2;
        foreach (var route in routes.OrderBy(r => r.Mode))
        {
            byte mode = route.Mode switch { PairingMode.Lan => 1, PairingMode.Tailscale => 2, _ => 0 };
            if (mode <= previous || route.Port != Port || !IPAddress.TryParse(route.Host, out var address) ||
                route.Host != address.ToString() || !Eligible(mode, address))
                throw new ArgumentException("Invalid local automatic route endpoint.");
            bytes[offset] = mode;
            address.GetAddressBytes().CopyTo(bytes, offset + 1);
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(offset + 5), Port);
            offset += RecordSize;
            previous = mode;
        }
        return bytes;
    }

    // No remote subnet mask is asserted on the wire. The scoped connector still
    // has to prove direct LAN membership (including host/broadcast checks).
    private static bool Eligible(byte mode, IPAddress address) => mode switch
    {
        1 => PairingLanScope.TryCreate(address, 31, 1, out _),
        2 => PairingNetwork.IsTailscaleDevice(address),
        _ => false,
    };
}
