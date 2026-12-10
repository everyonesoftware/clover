using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;
using ZXing.Common;

namespace Clover.Service.Pairing;

[SupportedOSPlatform("windows")]
internal sealed partial class PairingManager(string directory)
{
    private static readonly TimeSpan OfferLifetime = TimeSpan.FromMinutes(3);
    private readonly PairingState state = new(directory, allowCreate => PairingIdentity.Open(directory, allowCreate));
    private WindowsLanMesh? lanMesh;
    internal WindowsLanMesh LanMesh => lanMesh ??= new(directory, state, allowCreate => PairingIdentity.Open(directory, allowCreate));
    private int inProgress;

    internal IReadOnlyList<PairedDevice> List(out bool peerStoreUnavailable)
    {
        var legacy = state.List().Select(p => new PairedDevice(p.Name, p.Fingerprint, p.NetworkId, p.IsCoordinator)).ToArray();
        try
        {
            var peers = state.ListPeerEnrollments();
            peerStoreUnavailable = false;
            return legacy.Concat(peers.Select(p => new PairedDevice(p.Name, p.Fingerprint, Guid.Empty, false))).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            peerStoreUnavailable = true;
            return legacy;
        }
    }

    internal Task AddPeersAsync(Action<IReadOnlyList<IPAddress>, IReadOnlyList<PeerCandidate>> update,
        Func<CancellationToken, Task<PeerCandidate>> select,
        Func<PairingChallenge, CancellationToken, Task<bool>> confirm, CancellationToken ct,
        Action<ManualPeerProbe>? manualReady = null, Action<TailscaleSearchUpdate>? tailUpdate = null,
        AddDeviceDiagnostics? diagnostics = null) => RunAsync(async token =>
    {
        LastRouteSetup = null;
        using var identity = state.OpenIdentity(out var legacy);
        var known = legacy.Select(p => p.Fingerprint).Concat(state.ListPeerEnrollments().Select(p => p.Fingerprint))
            .ToHashSet(StringComparer.Ordinal);
        await PeerPairingSession.RunAsync(identity, Environment.MachineName, known, PairingNetwork.Current(PairingMode.Lan),
            CurrentSelected, update, select, confirm, (peer, session) => state.SavePeerEnrollment(peer, identity, session), token,
            setupRoutes: (socket, endpoint, stream, receiver, peer, generation, requireScope, session) =>
                AutomaticRouteSetup.RunPeerAsync(((IPEndPoint)socket.Client.RemoteEndPoint!).Address, endpoint, stream,
                    receiver, identity, peer, generation, state,
                    PairingNetwork.Current, CurrentSelected, requireScope, session, WindowsPairingIngress.HasTailRoute,
                    outcome => LastRouteSetup = outcome), manualReady: manualReady,
            tailSearch: new(() => PairingNetwork.Current(PairingMode.Tailscale), CurrentSelected, PairingTailscaleCli.ReadAsync,
                WindowsPairingIngress.UsesExactIPv4Route), tailUpdate: tailUpdate, diagnostics: diagnostics)
            .ConfigureAwait(false);
    }, ct);

    private TrustedRoutes Routes => new(directory, state, (route, selected, identity, peer, ct) =>
        TrustedRouteTransport.CheckAsync(route, selected, identity, peer, PairingNetwork.Current, ct));

    internal CoordinatorRoutes ListRoutes() => Routes.List();

    internal Task<ConnectionRoute> AddRouteAsync(PairingEndpoint endpoint, string address, int port, CancellationToken ct) =>
        RunAsync(token => Routes.AddAsync(endpoint.Mode, address, port, endpoint, token), ct, "Connection check expired.");

    internal Task<ConnectionRoute> TestRoutesAsync(CancellationToken ct) =>
        RunAsync(token => Routes.TestAsync(token), ct, "Connection check expired.");

    internal Task RemoveRouteAsync(ConnectionRoute route, CancellationToken ct) => RunAsync(token =>
    {
        Routes.Remove(route, token);
        return Task.CompletedTask;
    }, ct, "Removing the route timed out.");

    internal Task HostConnectionsAsync(IReadOnlyList<PairingEndpoint> endpoints, int port, Action ready, CancellationToken ct) =>
        RunAsync(token => TrustedListener.RunAsync(state, endpoints, port, CurrentSelected, ready, token),
            ct, "Trusted listener expired.");

    internal Task HostAsync(Func<PairingChallenge, CancellationToken, Task<bool>> confirm, CancellationToken ct,
        PairingEndpoint? endpoint = null, int port = PairingDiscovery.TcpPort) => RunAsync(async token =>
    {
        LastRouteSetup = null;
        using var identity = state.OpenIdentity(out var known);
        if (known.Any(p => p.IsCoordinator)) throw new IOException("Add devices from your Clover network’s hosting PC.");
        var network = PairingState.HostedNetworkId(identity);
        var mode = endpoint?.Mode ?? PairingMode.Lan;
        if (endpoint is not null && !CurrentSelected(endpoint).Any(e => PairingNetwork.SameEndpoint(e, endpoint)))
            throw new PairingEndpointException("The selected adapter or address is no longer available.");
        var local = endpoint is null ? PairingDiscovery.LocalAddresses() : new[] { endpoint.Scope.Address };
        if (local.Count == 0) throw new IOException("No local IPv4 address is available. Connect to a local network and try again.");
        if (port is < 1 or > 65535 || (endpoint is null && port != PairingDiscovery.TcpPort))
            throw new PairingEndpointException("Choose an adapter and a valid TCP port for a manual offer.");
        using var listener = PairingDiscovery.ListenManual(endpoint, port);
        using var advertise = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task offer = PairingNetwork.Advertises(mode, port) ? AdvertiseBestEffortAsync(advertise.Token, endpoint) : Task.CompletedTask;
        TcpClient? peer = null;
        try
        {
            try
            {
                peer = endpoint is null
                    ? await PairingDiscovery.AcceptLocalAsync(listener, local, PairingLanScope.Current, token).ConfigureAwait(false)
                    : await PairingDiscovery.AcceptSelectedAsync(listener, endpoint, () => CurrentSelected(endpoint), token).ConfigureAwait(false);
                // Set on the accepted socket as well; don't depend on option inheritance.
                if (endpoint is not null) PairingDiscovery.SetOutgoingInterface(peer.Client, endpoint.Scope.InterfaceIndex);
            }
            finally
            {
                listener.Stop();
                await advertise.CancelAsync().ConfigureAwait(false);
                await offer.ConfigureAwait(false);
            }
            var setup = PrepareEnrollment(peer, identity);
            await PairingProtocol.HostAsync(peer, identity, Environment.MachineName, network, confirm,
                setup.Save, token, setup.Exchange).ConfigureAwait(false);
        }
        finally { peer?.Dispose(); }
    }, ct);

    private static IReadOnlyList<PairingEndpoint> CurrentSelected(PairingEndpoint endpoint)
    {
        if (!WindowsPairingIngress.IsIsolated(endpoint.Scope.InterfaceIndex))
            throw new PairingEndpointException("Windows could not isolate the selected adapter. Check IPv4 weak-host receive settings on other adapters.");
        return PairingNetwork.Current(endpoint.Mode);
    }

    internal Task HostQrAsync(IPAddress address, Action<BitMatrix?> display,
        Func<PairingChallenge, CancellationToken, Task<bool>> confirm, CancellationToken ct) => RunAsync(async token =>
    {
        LastRouteSetup = null;
        if (!PairingDiscovery.LocalAddresses().Contains(address)) throw new IOException("The selected local address is no longer available.");
        using var identity = state.OpenIdentity(out var known);
        if (known.Any(p => p.IsCoordinator)) throw new IOException("Add devices from your Clover network’s hosting PC.");
        var network = PairingState.HostedNetworkId(identity);
        using var offer = new PairingQrOffer(address, identity, network, DateTimeOffset.UtcNow + OfferLifetime);
        using var listener = new TcpListener(address, PairingDiscovery.TcpPort) { ExclusiveAddressUse = true };
        listener.Start(backlog: 1);
        display(offer.Render());
        // Only this interface and one admitted TCP session; no UDP announcements and
        // no alternate ALPN on the active QR listener.
        using var peer = await PairingDiscovery.AcceptLocalAsync(listener, new[] { address }, PairingLanScope.Current, token).ConfigureAwait(false);
        listener.Stop();
        display(null);
        var setup = PrepareEnrollment(peer, identity);
        await PairingProtocol.HostQrAsync(peer, identity, Environment.MachineName, offer, confirm,
            setup.Save, token, setup.Exchange).ConfigureAwait(false);
    }, ct);

    internal Task JoinAsync(string hostOrAddress, Func<PairingChallenge, CancellationToken, Task<bool>> confirm, CancellationToken ct,
        PairingEndpoint? endpoint = null, int port = PairingDiscovery.TcpPort) => RunAsync(async token =>
    {
        LastRouteSetup = null;
        using var identity = state.OpenIdentity(out var known);
        if (known.Any(p => !p.IsCoordinator)) throw new IOException("This PC already hosts a Clover network.");
        using var peer = await PairingDiscovery.ConnectAsync(hostOrAddress, endpoint?.Mode ?? PairingMode.Lan,
            port, endpoint, token).ConfigureAwait(false);
        var previous = known.SingleOrDefault();
        var expected = previous is null ? null : new PairedDevice(previous.Name, previous.Fingerprint, previous.NetworkId, true);
        var setup = PrepareEnrollment(peer, identity);
        await PairingProtocol.JoinAsync(peer, identity, Environment.MachineName, confirm,
            setup.Save, token, expected, setup.Exchange).ConfigureAwait(false);
    }, ct);

    private Task RunAsync(Func<CancellationToken, Task> run, CancellationToken caller,
        string expired = "Pairing expired. Start a new attempt on both devices.") => RunAsync(async token =>
    {
        await run(token).ConfigureAwait(false);
        return true;
    }, caller, expired);

    private async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> run, CancellationToken caller,
        string expired = "Pairing expired. Start a new attempt on both devices.")
    {
        if (Interlocked.CompareExchange(ref inProgress, 1, 0) != 0)
            throw new IOException("A pairing or connection operation is still active. Try again in a moment.");
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(caller);
            deadline.CancelAfter(OfferLifetime);
            try { return await Task.Run(() => run(deadline.Token), deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !caller.IsCancellationRequested)
            { throw new TimeoutException(expired); }
        }
        finally { Volatile.Write(ref inProgress, 0); }
    }

    private static async Task AdvertiseBestEffortAsync(CancellationToken ct, PairingEndpoint? endpoint)
    {
        try { await PairingDiscovery.AdvertiseAsync(Environment.MachineName, ct, endpoint).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (SocketException) { /* Manual connections can still work when UDP discovery is unavailable. */ }
    }
}
