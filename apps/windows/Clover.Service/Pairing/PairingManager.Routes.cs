using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace Clover.Service.Pairing;

internal sealed partial class PairingManager
{
    // Local information only; null means v2 route setup did not run.
    internal PairingRouteOutcome? LastRouteSetup { get; private set; }

    internal PeerRoutes ListRoutes(PairedDevice peer) => peer.NetworkId == Guid.Empty
        ? new(state.ListPeerRoutes(peer.Fingerprint), false)
        : Routes.ListForPeer(ToTrust(peer));

    internal Task<ConnectionRoute> AddRouteAsync(PairedDevice peer, PairingEndpoint endpoint, string address, int port, CancellationToken ct) =>
        RunAsync(async token =>
        {
            var trusted = ToTrust(peer);
            var parsed = PairingDiscovery.ParseManualAddress(address, port, endpoint.Mode);
            var route = new ConnectionRoute(endpoint.Mode, parsed.Host, parsed.Port);
            var snapshot = state.WithPeer(trusted, (active, current, generation) =>
                (Identity: new X509Certificate2(active), Peer: current, Generation: generation));
            using var identity = snapshot.Identity;
            await Routes.CheckAndSaveAsync(route, identity, snapshot.Peer, snapshot.Generation, token, endpoint).ConfigureAwait(false);
            return route;
        }, ct, "Connection check expired.");

    internal Task<ConnectionRoute> TestRoutesAsync(PairedDevice peer, CancellationToken ct) =>
        RunAsync(token => Routes.TestAsync(ToTrust(peer), token), ct, "Connection check expired.");

    internal Task RemoveRouteAsync(PairedDevice peer, ConnectionRoute route, CancellationToken ct) => RunAsync(token =>
    {
        Routes.Remove(ToTrust(peer), route, token);
        return Task.CompletedTask;
    }, ct, "Removing the route timed out.");

    // Replay remains an explicit, temporary offer on the receiving device. This overload
    // serves exactly the selected enrolled identity, even when the receiver is the joiner.
    internal Task HostConnectionsAsync(PairedDevice peer, IReadOnlyList<PairingEndpoint> endpoints, int port,
        Action ready, CancellationToken ct) => RunAsync(async token =>
        {
            var trusted = ToTrust(peer);
            var snapshot = state.WithPeer(trusted, (active, _, generation) => (new X509Certificate2(active), generation));
            using var identity = snapshot.Item1;
            await TrustedListener.RunAsync(state, endpoints, port, CurrentSelected, ready, token, target: trusted,
                refresh: port == AutomaticRouteSetup.Port || !Routes.ListForPeer(trusted).CanAdd ? null :
                    (socket, stream, requireScope, session) => RefreshExchangeAsync(socket, stream, true, identity, trusted,
                        snapshot.generation, _ => { }, requireScope, session)).ConfigureAwait(false);
        }, ct, "Trusted listener expired.");

    internal Task<PairingRouteOutcome> RefreshRoutesAsync(PairedDevice peer, PairingEndpoint endpoint, string address,
        int port, CancellationToken ct) => RunAsync(async token =>
        {
            var trusted = ToTrust(peer);
            var parsed = PairingDiscovery.ParseManualAddress(address, port, endpoint.Mode);
            if (parsed.Port == AutomaticRouteSetup.Port)
                throw new PairingEndpointException("Use the peer's trusted listener port, not automatic check port 48555.");
            var snapshot = state.WithPeer(trusted, (active, _, generation) => (new X509Certificate2(active), generation));
            using var identity = snapshot.Item1;
            if (!Routes.ListForPeer(trusted).CanAdd) throw new PairingEndpointException(TrustedRoutes.OlderPairingNotice);
            PairingRouteOutcome? result = null;
            await TrustedRouteTransport.CheckAsync(new(endpoint.Mode, parsed.Host, parsed.Port), endpoint, identity,
                trusted, PairingNetwork.Current, token, (socket, stream, requireScope, session) => RefreshExchangeAsync(socket, stream,
                    false, identity, trusted, snapshot.generation, outcome => result = outcome, requireScope, session)).ConfigureAwait(false);
            return result is { Completed: true } ? result : throw new IOException("Route refresh did not complete.");
        }, ct, "Route refresh expired.");

    private async Task RefreshExchangeAsync(TcpClient socket, Stream stream, bool host, X509Certificate2 identity,
        TrustRecord trusted, Guid? generation, Action<PairingRouteOutcome> report, Action requireScope, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(AutomaticRouteSetup.Budget);
        var address = (socket.Client.LocalEndPoint as IPEndPoint)?.Address;
        try
        {
            await AutomaticRouteSetup.RunAsync(stream, host, identity, trusted, generation, Routes,
                () => ReceiveCandidates(address), CurrentSelected, report, deadline.Token, publishAfterDone: true,
                requireScope: requireScope).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw new ConnectionUnavailableException("Route refresh expired. Saved routes were kept.", error); }
    }

    private (Action<PairedDevice> Save, PairingRouteExchange Exchange) PrepareEnrollment(TcpClient connection, X509Certificate2 identity)
    {
        var address = (connection.Client.LocalEndPoint as IPEndPoint)?.Address;
        Guid? generation = null;
        return (peer => generation = state.Save(ToTrust(peer), identity), ExchangeAsync);

        async Task ExchangeAsync(Stream stream, bool host, PairedDevice peer, CancellationToken ct)
        {
            await AutomaticRouteSetup.RunAsync(stream, host, identity, ToTrust(peer), generation, Routes,
                () => ReceiveCandidates(address), CurrentSelected, outcome => LastRouteSetup = outcome, ct).ConfigureAwait(false);
        }
    }

    private static TrustRecord ToTrust(PairedDevice peer) => peer.NetworkId == Guid.Empty
        ? throw new PairingEndpointException("This legacy connection action isn't supported for this peer pairing.")
        : new(peer.Name, peer.Fingerprint, peer.NetworkId, peer.IsCoordinator);

    private static IReadOnlyList<PairingEndpoint> ReceiveCandidates(IPAddress? enrollmentAddress)
    {
        var candidates = new List<PairingEndpoint>(2);
        Add(PairingMode.Lan);
        Add(PairingMode.Tailscale);
        return candidates;

        void Add(PairingMode mode)
        {
            try
            {
                var available = PairingNetwork.Current(mode);
                // Prefer the address that actually carried enrollment; without it advertise
                // only an unambiguous address. Binding independently rechecks ingress isolation.
                var endpoint = available.FirstOrDefault(e => e.Scope.Address.Equals(enrollmentAddress)) ??
                    (available.Count == 1 ? available[0] : null);
                if (endpoint is not null) candidates.Add(endpoint);
            }
            catch (NetworkInformationException) { /* No reliable inventory for this mode. */ }
        }
    }
}
