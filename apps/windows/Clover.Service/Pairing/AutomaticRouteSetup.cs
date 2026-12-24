using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Clover.Service.Pairing;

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

    internal static async Task ExchangeReservedHintAsync(Stream stream, CancellationToken ct)
    {
        var frame = new byte[] { 0x48, 0, 0, 0, 0 };
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
        await stream.ReadExactlyAsync(frame, ct).ConfigureAwait(false);
        if (frame[0] != 0x48) throw new InvalidDataException("Invalid reserved route hint frame.");
    }

    internal static Task<IPAddress?> ExchangePeerLanHintsAsync(Stream stream, IPAddress? local, CancellationToken ct)
        => ExchangeHintAsync(stream, local, 0x4C, PeerQrInvitation.EligibleLan, ct);

    private static async Task<IPAddress?> ExchangeHintAsync(Stream stream, IPAddress? local, byte hint,
        Func<IPAddress, bool> eligible, CancellationToken ct)
    {
        var frame = new byte[5];
        frame[0] = hint;
        if (local is not null && eligible(local)) local.GetAddressBytes().CopyTo(frame, 1);
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
        await stream.ReadExactlyAsync(frame, ct).ConfigureAwait(false);
        var peer = new IPAddress(frame.AsSpan(1));
        if (frame[0] != hint || (!IPAddress.Any.Equals(peer) && !eligible(peer)))
            throw new InvalidDataException("Invalid peer route hint.");
        return IPAddress.Any.Equals(peer) ? null : peer;
    }

    internal static async Task RunPeerAsync(IPAddress enrollmentSource, PairingEndpoint enrollment, Stream stream, bool receiver,
        X509Certificate2 identity, PairingPeer peer, Guid generation, PairingState state,
        Func<PairingMode, IReadOnlyList<PairingEndpoint>> inventory, Func<PairingEndpoint, IReadOnlyList<PairingEndpoint>> current,
        Action requireScope, CancellationToken ct,
        Action<PairingRouteOutcome>? report = null, Func<ConnectionRoute, PairingEndpoint, CancellationToken, Task>? probe = null,
        bool qr = false)
    {
        probe ??= (route, endpoint, token) => TrustedRouteTransport.CheckPeerAsync(route, endpoint, identity, peer,
            e => Available(e.Mode), token);
        var verified = new System.Collections.Concurrent.ConcurrentBag<(ConnectionRoute Route, PairingEndpoint Endpoint)>();
        int attempted = 0, saved = 0;
        bool completed = false;
        var lanStatus = RouteVerification.NotOffered;
        try
        {
            ct.ThrowIfCancellationRequested();
            requireScope();
            RequireEnrollment();

            if (enrollment.Mode != PairingMode.Lan) throw new ConnectionUnavailableException("No LAN enrollment path.");
            var lan = enrollment;
            if (qr) await ExchangePeerLanHintsAsync(stream, lan.Scope.Address, ct).ConfigureAwait(false);
            await ExchangeReservedHintAsync(stream, ct).ConfigureAwait(false);
            requireScope();
            PairingEndpoint[] candidates = Eligible(lan.Scope.Address) &&
                (!qr || (!lan.Scope.Address.Equals(enrollmentSource) && lan.Scope.ContainsHost(enrollmentSource))) ? [lan] : [];
            var sources = new Dictionary<PairingMode, IPAddress> { [PairingMode.Lan] = enrollmentSource };
            await TrustedListener.RunPeerAutomaticAsync(candidates, identity,
                pin => pin == peer.Fingerprint && state.IsCurrentPeerEnrollment(peer, identity, generation), current,
                (offered, token) => ExchangeAsync(stream, receiver, offered, VerifyAsync, token, requireScope, bestEffort: false),
                ct, sources).ConfigureAwait(false);
            var live = verified.Where(result => StillAvailable(result.Endpoint)).ToArray();
            foreach (var lost in verified.Except(live)) lanStatus = RouteVerification.Unavailable;
            state.PublishPeerRoutes(peer, identity, generation, live.Select(result => result.Route).ToArray(), ct, () =>
            {
                requireScope();
                if (live.Any(result => !StillAvailable(result.Endpoint)))
                    throw new ConnectionUnavailableException("The peer check interface changed before publication.");
            });
            saved = live.Length;
            completed = true;

            async Task VerifyAsync(ConnectionRoute route, CancellationToken token)
            {
                Interlocked.Increment(ref attempted);
                var endpoint = lan;
                RouteVerification result;
                try
                {
                    RequireEnrollment();
                    if (route.Host != enrollmentSource.ToString() || !StillAvailable(endpoint))
                        throw new ConnectionUnavailableException("No scoped connection to the advertised endpoint.");
                    await probe(route, endpoint, token).ConfigureAwait(false);
                    RequireEnrollment();
                    verified.Add((route, endpoint));
                    result = RouteVerification.Verified;
                }
                catch (Exception error) when (IsRouteFailure(error) && !token.IsCancellationRequested)
                {
                    result = error is AuthenticationException or InvalidDataException ? RouteVerification.AuthenticationRejected : RouteVerification.Unavailable;
                }
                lanStatus = result;
            }

        }
        finally { report?.Invoke(new(saved, attempted, completed, lanStatus)); }

        IReadOnlyList<PairingEndpoint> Available(PairingMode mode)
        {
            try { return inventory(mode); }
            catch (NetworkInformationException) { return []; }
        }

        bool StillAvailable(PairingEndpoint endpoint) => Available(endpoint.Mode).Any(e => PairingNetwork.SameEndpoint(e, endpoint));

        void RequireEnrollment()
        {
            if (!state.IsCurrentPeerEnrollment(peer, identity, generation))
                throw new AuthenticationException("The peer enrollment changed before route verification.");
        }

    }

    internal static async Task RunAsync(Stream stream, bool host, X509Certificate2 identity, TrustRecord peer, Guid? generation,
        TrustedRoutes routes, Func<IReadOnlyList<PairingEndpoint>> receive, Func<PairingEndpoint, IReadOnlyList<PairingEndpoint>> current,
        Action<PairingRouteOutcome> report, CancellationToken ct, bool publishAfterDone = false, Action? requireScope = null)
    {
        int saved = 0, attempted = 0;
        bool completed = false;
        var lan = RouteVerification.NotOffered;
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
                saved = routes.PublishVerified(verified, identity, peer, generation, ct, requireScope);
                if (saved == 0 && lan == RouteVerification.Verified) lan = RouteVerification.Unavailable;
            }
            completed = true;
        }
        finally { report(new(saved, attempted, completed, lan)); }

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
            catch (Exception error) when (error is OverviewIpException or ConnectionUnavailableException or SocketException or TimeoutException or NetworkInformationException)
            { status = RouteVerification.Unavailable; }
            catch (Exception error) when (error is AuthenticationException or InvalidDataException)
            { status = RouteVerification.AuthenticationRejected; }
            token.ThrowIfCancellationRequested();
            lan = status;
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
        var routes = new List<ConnectionRoute>(1);
        var record = new byte[RecordSize];
        byte previous = 0;
        for (int i = 0; i < header[1]; i++)
        {
            await stream.ReadExactlyAsync(record, ct).ConfigureAwait(false);
            byte mode = record[0];
            var address = new IPAddress(record.AsSpan(1, 4));
            int port = BinaryPrimitives.ReadUInt16BigEndian(record.AsSpan(5));
            if (mode <= previous || mode is not (1 or 2) || port != Port || (mode == 1 && !Eligible(address)))
                throw new InvalidDataException("Invalid automatic route endpoint or order.");
            if (mode == 1) routes.Add(new(PairingMode.Lan, address.ToString(), port));
            previous = mode;
        }
        return routes.ToArray();
    }

    private static byte[] Encode(IReadOnlyList<ConnectionRoute> routes)
    {
        if (routes.Count > 1) throw new ArgumentException("Too many automatic route endpoints.");
        var bytes = new byte[2 + routes.Count * RecordSize];
        bytes[0] = Ready;
        bytes[1] = (byte)routes.Count;
        byte previous = 0;
        int offset = 2;
        foreach (var route in routes.OrderBy(r => r.Mode))
        {
            byte mode = route.Mode == PairingMode.Lan ? (byte)1 : (byte)0;
            if (mode <= previous || route.Port != Port || !IPAddress.TryParse(route.Host, out var address) ||
                route.Host != address.ToString() || !Eligible(address))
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
    private static bool Eligible(IPAddress address) => PairingLanScope.TryCreate(address, 31, 1, out _);

    internal static bool ValidRoutes(IReadOnlyCollection<ConnectionRoute>? routes) => routes is { Count: <= 1 } &&
        routes.All(route => route is { Mode: PairingMode.Lan, Port: Port } && IPAddress.TryParse(route.Host, out var address) &&
            route.Host == address.ToString() && Eligible(address));
}
