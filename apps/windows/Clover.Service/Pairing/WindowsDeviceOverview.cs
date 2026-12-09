using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Clover.Service.Pairing;

// One foreground Devices lifetime; this does not participate in pairing or Browser IPC.
internal sealed class WindowsDeviceOverview(PairingState state, Func<PairedDevice, PeerRoutes> listRoutes,
    Func<DeviceHardware?> readHardware, WindowsDeviceOverview.Network? fixtureNetwork = null) : IDeviceOverviewSurface
{
    internal sealed record Network(Func<PairingMode, IReadOnlyList<PairingEndpoint>> Current, Func<int, bool> IsIsolated,
        Func<int, IPAddress, bool> UsesBestInterface, Func<PairingLanScope, IPAddress, bool> UsesExactRoute);

    private readonly Network network = fixtureNetwork ?? new(PairingNetwork.Current, WindowsPairingIngress.IsIsolated,
        WindowsPairingIngress.UsesBestIPv4Interface, WindowsPairingIngress.UsesExactIPv4Route);
    private const int MaxListeners = 8;
    private static readonly SemaphoreSlim InventorySlot = new(1, 1);
    private readonly object gate = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<PairingEndpoint, PairingDiscovery.PairingTcpListener> listeners = [];
    private readonly Dictionary<PairedDevice, Grant> grants = [];
    private IReadOnlyDictionary<string, Admission> admissions = new Dictionary<string, Admission>();
    private bool closed;

    private sealed record Enrollment(Guid? Generation, string LocalPin);
    private sealed record Admission(PairedDevice Peer, Enrollment Enrollment);
    private sealed class Grant { internal readonly HashSet<TcpClient> Clients = []; }

    public Task StartAsync(IReadOnlyList<PairedDevice> peers) => Task.Run(() =>
    {
        var candidates = new Dictionary<string, Admission>(StringComparer.Ordinal);
        foreach (var peer in peers)
        {
            lock (gate) { if (closed) return; }
            try
            {
                var enrollment = WithEnrollment(peer, (_, enrolled) => enrolled);
                candidates.TryAdd(peer.Fingerprint, new(peer, enrollment));
            }
            catch (Exception error) when (Expected(error)) { /* No reliable enrollment. */ }
        }
        if (candidates.Count == 0) return;
        lock (gate)
        {
            if (closed) return;
            admissions = candidates;
            // Outbound verification is directional. Bind isolated local endpoints here;
            // an inbound peer must prove a live source scope and an enrolled TLS leaf.
            foreach (var mode in new[] { PairingMode.Tailscale, PairingMode.Lan })
            {
                IReadOnlyList<PairingEndpoint> endpoints;
                try { endpoints = network.Current(mode); }
                catch (Exception error) when (Expected(error)) { continue; }
                foreach (var endpoint in endpoints)
                {
                    if (listeners.Count == MaxListeners) return;
                    Bind(endpoint);
                }
            }

            void Bind(PairingEndpoint endpoint)
            {
                try
                {
                    if (listeners.ContainsKey(endpoint) || !network.IsIsolated(endpoint.Scope.InterfaceIndex) ||
                        !network.Current(endpoint.Mode).Any(e => PairingNetwork.SameEndpoint(e, endpoint))) return;
                    var listener = PairingDiscovery.ListenManual(endpoint, DeviceOverviewWire.Port);
                    listeners.Add(endpoint, listener);
                    var token = lifetime.Token;
                    _ = Task.Run(() => ListenAsync(endpoint, listener, token));
                }
                catch (Exception error) when (Expected(error)) { /* Another usable mode can still bind independently. */ }
            }
        }
    });

    public Task<DeviceOverviewReply> RequestAsync(PairedDevice peer, CancellationToken cancellation) => Task.Run(async () =>
    {
        using var request = LinkRequest(cancellation);
        var ct = request.Token;
        ct.ThrowIfCancellationRequested();
        var (certificate, enrollment, routes) = WithEnrollment(peer, (identity, enrolled) =>
        {
            var saved = listRoutes(peer).Routes;
            return (new X509Certificate2(identity), enrolled, saved);
        });
        using var identity = certificate;
        foreach (var route in routes.OrderBy(r => r.Mode == PairingMode.Lan ? 0 : 1))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var candidates = network.Current(route.Mode);
                using var socket = await ConnectAsync(route, candidates, ct).ConfigureAwait(false);
                RequireCurrent(beforeTls: true);
                return await DeviceOverviewTls.FetchAsync(socket, identity, peer.Fingerprint, peer.NetworkId,
                    () => RequireCurrent(beforeTls: false), ct).ConfigureAwait(false);

                void RequireCurrent(bool beforeTls)
                {
                    ct.ThrowIfCancellationRequested();
                    const string retired = "The selected overview transport was retired.";
                    if (socket.Client.LocalEndPoint is not IPEndPoint local || socket.Client.RemoteEndPoint is not IPEndPoint remote ||
                        remote.Port != DeviceOverviewWire.Port)
                        throw new IOException(retired);
                    var bound = candidates.FirstOrDefault(endpoint => endpoint.Scope.Address.Equals(local.Address))
                        ?? throw new IOException(retired);
                    bool scoped = InScope(bound, remote.Address, network.Current(route.Mode));
                    if (!scoped && !beforeTls) throw new IOException(retired);
                    // Scope loss must not mask a retired enrollment or saved route.
                    WithEnrollment(peer, (_, active) => active == enrollment && listRoutes(peer).Routes.Contains(route)
                        ? true : throw new IOException("The overview enrollment or route was retired."));
                    ct.ThrowIfCancellationRequested();
                    if (!scoped) throw new ConnectionUnavailableException(retired);
                }
            }
            catch (ConnectionUnavailableException) { /* Only pre-identity unavailability can fall back to another saved mode. */ }
        }
        ct.ThrowIfCancellationRequested();
        throw new ConnectionUnavailableException("No saved route could reach the device overview.");
    }, cancellation);

    private CancellationTokenSource LinkRequest(CancellationToken cancellation)
    {
        lock (gate)
        {
            if (closed) throw new OperationCanceledException(cancellation);
            return CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
        }
    }

    private async Task<TcpClient> ConnectAsync(ConnectionRoute route, IReadOnlyList<PairingEndpoint> candidates, CancellationToken ct)
    {
        try
        {
            IReadOnlyList<PairingLanScope> Scopes()
            {
                var current = network.Current(route.Mode).Where(e => candidates.Any(o => PairingNetwork.SameEndpoint(o, e))).ToArray();
                if (route.Mode == PairingMode.Tailscale && (current.Length != 1 || !IPAddress.TryParse(route.Host, out var tail) ||
                    !InScope(current[0], tail, current))) return [];
                return current.Select(e => e.Scope).ToArray();
            }
            return await PairingDiscovery.ConnectAsync(route.Host, Scopes, DeviceOverviewWire.Port,
                TimeSpan.FromSeconds(4), ct, route.Mode).ConfigureAwait(false);
        }
        catch (Exception error) when (error is NoScopedPairingRouteException or SocketException or TimeoutException)
        {
            ct.ThrowIfCancellationRequested();
            throw new ConnectionUnavailableException("No scoped transport reached the saved device address.", error);
        }
    }

    public bool CanShare(PairedDevice peer)
    {
        lock (gate) return !closed && listeners.Count != 0 && admissions.TryGetValue(peer.Fingerprint, out var admission) && admission.Peer == peer;
    }

    public bool IsSharing(PairedDevice peer) { lock (gate) return grants.ContainsKey(peer); }

    public void SetSharing(PairedDevice peer, bool enabled)
    {
        lock (gate)
        {
            if (enabled)
            {
                if (CanShare(peer)) grants.TryAdd(peer, new Grant());
            }
            else if (grants.Remove(peer, out var grant))
                foreach (var socket in grant.Clients) socket.Dispose();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (closed) return;
            closed = true;
            foreach (var grant in grants.Values)
                foreach (var socket in grant.Clients) socket.Dispose();
            grants.Clear();
            foreach (var listener in listeners.Values) listener.Dispose();
            listeners.Clear();
            admissions = new Dictionary<string, Admission>();
        }
        lifetime.Cancel();
        lifetime.Dispose();
    }

    private async Task ListenAsync(PairingEndpoint endpoint, PairingDiscovery.PairingTcpListener listener, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                using var socket = await PairingDiscovery.AcceptSelectedAsync(listener, endpoint, CurrentIngress, ct).ConfigureAwait(false);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                using var abort = deadline.Token.Register(socket.Dispose);
                try
                {
                    var connection = socket.Client ?? throw Rejected();
                    PairingDiscovery.SetOutgoingInterface(connection, endpoint.Scope.InterfaceIndex);
                    if (endpoint.Mode == PairingMode.Lan) connection.Ttl = 1;
                    await ServeAsync(socket, connection, endpoint, deadline.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (Expected(error)) { /* Rejected peers do not retire a working listener. */ }
            }
        }
        catch (Exception error) when (Expected(error)) { /* Fail closed until Devices is reopened. */ }
        finally
        {
            lock (gate)
            {
                listeners.Remove(endpoint);
                listener.Dispose();
            }
        }

        IReadOnlyList<PairingEndpoint> CurrentIngress() => network.IsIsolated(endpoint.Scope.InterfaceIndex)
            ? network.Current(endpoint.Mode) : throw new PairingEndpointException("Device overview ingress lost isolation.");
    }

    private async Task ServeAsync(TcpClient socket, Socket connection, PairingEndpoint endpoint, CancellationToken ct)
    {
        IReadOnlyDictionary<string, Admission> candidates;
        lock (gate)
        {
            if (closed || !listeners.ContainsKey(endpoint)) return;
            candidates = admissions;
        }
        RequireIngress();
        // Open only an existing identity through a still-current enrollment. The TLS
        // client leaf subsequently chooses which enrollment authorizes this response.
        using var identity = OpenResponderIdentity(candidates.Values, ct);
        if (identity is null) return;
        var localPin = DeviceOverviewTls.Pin(identity);
        Admission? selected = null;
        Grant? lease = null;
        try
        {
            await DeviceOverviewTls.ServeAsync(socket, identity, Authorize, Sharing, Collect,
                (enabled, write) =>
                {
                    var admission = selected ?? throw Rejected();
                    return ValidateEnrollment(admission, () =>
                    {
                        lock (gate)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (closed || !listeners.ContainsKey(endpoint) ||
                                (enabled && (lease is null || !ReferenceEquals(grants.GetValueOrDefault(admission.Peer), lease))) ||
                                (!enabled && grants.ContainsKey(admission.Peer))) throw Rejected();
                            RequireIngress();
                            // Start the only TLS write while enrollment and grant publication are serialized.
                            // Never await socket I/O under these locks.
                            return write();
                        }
                    });
                }, ct).ConfigureAwait(false);
        }
        finally { lock (gate) lease?.Clients.Remove(socket); }

        Guid? Authorize(string pin)
        {
            if (!candidates.TryGetValue(pin, out var match)) return null;
            try
            {
                return ValidateEnrollment<Guid?>(match, () =>
                {
                    RequireIngress();
                    lock (gate)
                    {
                        if (closed || !listeners.ContainsKey(endpoint)) return null;
                        selected = match;
                        return match.Peer.NetworkId;
                    }
                });
            }
            catch (Exception error) when (Expected(error)) { return null; }
        }

        bool Sharing()
        {
            lock (gate)
            {
                if (closed || selected is null) throw Rejected();
                if (!grants.TryGetValue(selected.Peer, out lease)) return false;
                lease.Clients.Add(socket);
                return true;
            }
        }

        T ValidateEnrollment<T>(Admission admission, Func<T> use) => WithEnrollment(admission.Peer, (_, active) =>
        {
            if (admission.Enrollment != active || active.LocalPin != localPin) throw Rejected();
            return use();
        });

        void RequireIngress()
        {
            ct.ThrowIfCancellationRequested();
            if (connection.LocalEndPoint is not IPEndPoint local || !local.Address.Equals(endpoint.Scope.Address) ||
                connection.RemoteEndPoint is not IPEndPoint remote || !network.IsIsolated(endpoint.Scope.InterfaceIndex) ||
                !InScope(endpoint, remote.Address, network.Current(endpoint.Mode)) ||
                (endpoint.Mode == PairingMode.Tailscale && !network.UsesExactRoute(endpoint.Scope, remote.Address))) throw Rejected();
        }
    }

    private X509Certificate2? OpenResponderIdentity(IEnumerable<Admission> candidates, CancellationToken ct)
    {
        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var certificate = WithEnrollment<X509Certificate2?>(candidate.Peer, (identity, active) =>
                    active == candidate.Enrollment ? new X509Certificate2(identity) : null);
                if (certificate is not null) return certificate;
            }
            catch (Exception error) when (Expected(error)) { /* Try a different still-enrolled identity. */ }
        }
        return null;
    }

    private T WithEnrollment<T>(PairedDevice peer, Func<X509Certificate2, Enrollment, T> use)
    {
        return peer.NetworkId == Guid.Empty
            ? state.WithPeerEnrollment(peer.Fingerprint, Read)
            : state.WithPeer(new(peer.Name, peer.Fingerprint, peer.NetworkId, peer.IsCoordinator), (identity, _, generation) => Read(identity, generation));

        // Invoked inside the state lock, including when a validated response starts a write.
        T Read(X509Certificate2 identity, Guid? generation)
        {
            // Null is the original enrollment namespace, not a wildcard. Unpair retires
            // that namespace: saving the same leaf again uses a non-null generation.
            if (!identity.HasPrivateKey || generation == Guid.Empty) throw Rejected();
            return use(identity, new(generation, DeviceOverviewTls.Pin(identity)));
        }
    }

    private bool InScope(PairingEndpoint endpoint, IPAddress peer, IReadOnlyList<PairingEndpoint> current) =>
        PairingNetwork.AllowsPeer(endpoint, endpoint.Scope.Address, peer, current) &&
        network.UsesBestInterface(endpoint.Scope.InterfaceIndex, peer);

    private DeviceHardware? Collect()
    {
        if (!InventorySlot.Wait(0)) return null;
        try { return readHardware(); }
        catch (Exception error) when (Expected(error)) { return null; }
        finally { InventorySlot.Release(); }
    }

    private static AuthenticationException Rejected() => new("Device overview enrollment, route or sharing is no longer active.");
    private static bool Expected(Exception error) => error is IOException or InvalidDataException or AuthenticationException or
        SocketException or NetworkInformationException or PairingEndpointException or UnauthorizedAccessException or CryptographicException or
        OperationCanceledException or InvalidOperationException;
}
