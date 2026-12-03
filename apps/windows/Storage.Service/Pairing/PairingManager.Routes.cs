using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace Storage.Service.Pairing;

internal sealed partial class PairingManager
{
    // Local information only; null means v2 route setup did not run.
    internal PairingRouteOutcome? LastRouteSetup { get; private set; }

    internal PeerRoutes ListRoutes(PairedDevice peer) => Routes.ListForPeer(ToTrust(peer));

    internal Task<ConnectionRoute> AddRouteAsync(PairedDevice peer, PairingEndpoint endpoint, string address, int port, CancellationToken ct) =>
        RunAsync(async token =>
        {
            var parsed = PairingDiscovery.ParseManualAddress(address, port, endpoint.Mode);
            var route = new ConnectionRoute(endpoint.Mode, parsed.Host, parsed.Port);
            var snapshot = state.WithPeer(ToTrust(peer), (active, current, generation) =>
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
        Action ready, CancellationToken ct) => RunAsync(token =>
        TrustedListener.RunAsync(state, endpoints, port, CurrentSelected, ready, token, target: ToTrust(peer)),
        ct, "Trusted listener expired.");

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

    private static TrustRecord ToTrust(PairedDevice peer) => new(peer.Name, peer.Fingerprint, peer.NetworkId, peer.IsCoordinator);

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
