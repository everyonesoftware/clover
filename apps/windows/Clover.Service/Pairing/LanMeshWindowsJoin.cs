using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace Clover.Service.Pairing;

internal sealed partial class WindowsLanMesh
{
    internal sealed record JoinChoice(string Pin, string Name, Guid Generation);
    private Foreground? adminSurface;
    private bool serviceRunning;
    private Task? serviceStopped;

    internal async Task RunServiceAsync(Action ready, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            StartService();
            ready();
            await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
        }
        finally { await StopServiceAsync().ConfigureAwait(false); }
    }

    private void StartService()
    {
        lock (foregroundGate)
        {
            if (serviceRunning || serviceStopped is { IsCompletedSuccessfully: false })
                throw new InvalidOperationException("The LAN mesh host is already running or has not stopped cleanly.");
            serviceStopped = null;
            serviceRunning = true;
            EnsureAdminSurface();
        }
    }

    private void EnsureAdminSurface()
    {
        if (serviceRunning && resetPending is null && adminSurface is null)
        {
            adminSurface = new Foreground(this, testNetwork is null, runPoll: false, adminOnly: true);
            foregrounds.Add(adminSurface);
        }
    }

    private Task StopServiceAsync()
    {
        lock (foregroundGate)
        {
            if (serviceStopped is not null) return serviceStopped;
            serviceRunning = false;
            var retiring = foregrounds.ToArray();
            var reset = resetPending?.Task ?? Task.CompletedTask;
            adminSurface = null;
            return serviceStopped = Task.WhenAll(retiring.Select(s => s.DisposeAsync().AsTask()).Append(reset));
        }
    }

    internal IReadOnlyList<JoinChoice> JoinChoices(CancellationToken ct)
    {
        var result = new List<JoinChoice>();
        foreach (var peer in pairing.ListPeerEnrollments())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var choice = pairing.WithPeerEnrollment(peer.Fingerprint, (_, generation) =>
                    generation is { } id && JoinAddresses(peer.Fingerprint).Any(a => Resolve(a) is not null)
                        ? new JoinChoice(peer.Fingerprint, peer.Name, id) : null);
                if (choice is not null) result.Add(choice);
            }
            catch (Exception error) when (Expected(error)) { /* No usable verified path for this enrollment. */ }
        }
        return result;
    }

    private IPAddress[] JoinAddresses(string pin) => pairing.ListPeerRoutes(pin).Where(r => r.Mode == PairingMode.Lan)
        .Select(r => IPAddress.TryParse(r.Host, out var address) && address.ToString() == r.Host && LanMeshCodec.ValidAddress(address)
            ? address : null).OfType<IPAddress>().Distinct().Take(MaxListeners).ToArray();

    internal async Task JoinAsync(JoinChoice choice, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        long epoch = store.Epoch;
        using var identity = OpenJoinIdentity();
        var localPin = LanMeshCodec.Pin(identity);
        var addresses = WithSelected((active, _) =>
        {
            if (LanMeshCodec.Pin(active) != localPin) throw JoinPairingFailure();
            return JoinAddresses(choice.Pin);
        });
        if (store.Read(identity, epoch) is not null)
            throw new JoinFailure("This device already has a LAN mesh. Leave or reset it before joining another network.");

        bool tried = false;
        foreach (var address in addresses)
        {
            var endpoint = Resolve(address);
            if (endpoint is null) continue;
            TcpClient socket;
            try
            {
                RequireRoute(endpoint, address, null, ct);
                WithSelected((active, _) => LanMeshCodec.Pin(active) == localPin && JoinAddresses(choice.Pin).Contains(address)
                    ? true : throw JoinScopeFailure());
                tried = true;
                socket = await ConnectAsync(endpoint, address, null, ct).ConfigureAwait(false);
            }
            catch (Exception error) when (error is SocketException or TimeoutException or PairingEndpointException or ScopeUnavailable)
            { ct.ThrowIfCancellationRequested(); continue; }

            using (socket)
            {
                LanMeshRoster received;
                try
                {
                    received = await LanMeshProtocol.FetchJoinAsync(socket, identity, choice.Pin, endpoint.Scope.Address, address,
                        RequireSocket, ct).ConfigureAwait(false);
                }
                catch (ScopeUnavailable) { throw JoinScopeFailure(); }
                catch (LanMeshProtocol.RosterRejection)
                {
                    throw new JoinFailure("Membership could not be confirmed. Ask the administrator to check this device’s admission and verified LAN address.");
                }
                catch (AuthenticationException)
                {
                    throw new JoinFailure("Secure join was rejected. Check the administrator pairing and admission on both devices, and update Clover on the administrator.");
                }
                WithSelected((active, _) =>
                {
                    if (LanMeshCodec.Pin(active) != localPin) throw JoinPairingFailure();
                    if (!JoinAddresses(choice.Pin).Contains(address)) throw JoinScopeFailure();
                    try { store.Create(active, received, null, RequireSocket, ct, epoch); }
                    catch (ScopeUnavailable) { throw JoinScopeFailure(); }
                    return true;
                });

                void RequireSocket() => RequireConnectedPath(socket, endpoint, address, null, ct);
            }
            return;
        }
        throw tried ? new JoinFailure("Could not reach the administrator over LAN. Keep Clover running there and check its LAN mesh listener status.") : JoinScopeFailure();

        T WithSelected<T>(Func<X509Certificate2, Guid?, T> use)
        {
            bool current = false;
            try
            {
                return pairing.WithPeerEnrollment(choice.Pin, (active, generation) =>
                {
                    current = generation == choice.Generation;
                    if (!current) throw JoinPairingFailure();
                    return use(active, generation);
                });
            }
            catch (Exception error) when (!current && Expected(error)) { throw JoinPairingFailure(); }
        }

        X509Certificate2 OpenJoinIdentity()
        {
            try { return OpenIdentity(); }
            catch (Exception error) when (Expected(error)) { throw JoinPairingFailure(); }
        }
    }

    private Task<TcpClient> ConnectAsync(PairingEndpoint endpoint, IPAddress address, PairingEndpoint? admin, CancellationToken ct) =>
        network.Loopback is { } fixture ? fixture.Connect(address, ct) :
        PairingDiscovery.ConnectAsync(address.ToString(), () => new[] { endpoint.Scope }, static (_, _) => throw LostPath(),
            LanMeshProtocol.Port, ConnectBudget, ct, PairingMode.Lan,
            _ => { RequireRoute(endpoint, address, admin, ct); return true; });

    private void RequireConnectedPath(TcpClient socket, PairingEndpoint endpoint, IPAddress address, PairingEndpoint? admin, CancellationToken ct)
    {
        RequireRoute(endpoint, address, admin, ct);
        if (network.Loopback is not null) return;
        if (socket.Client is not { LocalEndPoint: IPEndPoint local, RemoteEndPoint: IPEndPoint remote } ||
            !local.Address.Equals(endpoint.Scope.Address) || !remote.Address.Equals(address) || remote.Port != LanMeshProtocol.Port)
            throw LostPath();
    }

    internal async Task ServeSocketAsync(TcpClient socket, PairingEndpoint endpoint, IPAddress remoteAddress, bool adminOnly, CancellationToken ct)
    {
        long epoch = store.Epoch;
        using var identity = OpenIdentity();
        string local = LanMeshCodec.Pin(identity);
        await LanMeshProtocol.ServeAsync(socket, identity,
            pin => store.Read(identity, epoch)?.Roster.Find(pin) is not null,
            (peer, packet, write, deadline) => store.Reply(identity, peer, packet, write, RequirePath, deadline, epoch),
            RequirePath, ct, adminOnly ? ReplyJoin : null).ConfigureAwait(false);

        ValueTask ReplyJoin(string peer, Func<LanMeshRoster, ValueTask> write, CancellationToken deadline) =>
            pairing.WithPeerEnrollment(peer, (active, generation) =>
            {
                if (LanMeshCodec.Pin(active) != local) throw new AuthenticationException();
                return store.ReplyJoin(identity, peer, generation, write, snapshot =>
                {
                    deadline.ThrowIfCancellationRequested();
                    if (!snapshot.Roster.Admin.Address.Equals(endpoint.Scope.Address) ||
                        !remoteAddress.Equals(snapshot.Roster.Find(peer)?.Address)) throw LostPath();
                    RequirePath();
                }, epoch);
            });

        void RequirePath()
        {
            ct.ThrowIfCancellationRequested();
            RequireBinding(endpoint);
            if (network.Loopback is null && (socket.Client is not { LocalEndPoint: IPEndPoint bound, RemoteEndPoint: IPEndPoint peer } ||
                !bound.Address.Equals(endpoint.Scope.Address) || bound.Port != LanMeshProtocol.Port || !peer.Address.Equals(remoteAddress)))
                throw LostPath();
            var snapshot = store.Read(identity, epoch) ?? throw LanMeshStore.NoMesh();
            if (adminOnly != (snapshot.Binding is not null) || adminOnly && !Same(AdminEndpoint(snapshot), endpoint)) throw LostPath();
            RequireRoute(endpoint, remoteAddress, null, ct);
        }
    }
}
