using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Clover.Service.Pairing;

internal sealed class WindowsLanMesh(string directory, PairingState pairing, Func<bool, X509Certificate2> openIdentity,
    WindowsLanMesh.Network? testNetwork = null)
{
    // Only the fixture injects interface observations and a loopback exchange.
    // Production binds actual adapter addresses and verifies ingress and routes.
    internal sealed record Network(Func<IReadOnlyList<PairingEndpoint>> Current, Func<int, bool> Isolated,
        Func<int, IPAddress, bool> BestInterface, Func<PairingLanScope, IPAddress, bool> OnLink,
        Func<X509Certificate2, LanMeshRoster, LanMeshMember, CancellationToken, Task<LanMeshRoster>>? LoopbackFetch = null);
    internal sealed record Admission(string Pin, string Name, Guid Generation, IPAddress Address);
    internal sealed record Status(LanMeshRoster? Roster, string? LocalPin, bool Listening, IReadOnlySet<string> Verified, long Epoch);
    private readonly Network network = testNetwork ?? new(() => PairingNetwork.Current(PairingMode.Lan)
        .Where(e => WindowsPairingIngress.IsPhysicalLan(e.Scope.InterfaceIndex)).ToArray(),
        WindowsPairingIngress.IsIsolated, WindowsPairingIngress.UsesBestIPv4Interface, WindowsPairingIngress.UsesOnLinkIPv4Route);
    private readonly LanMeshStore store = new(directory);
    private readonly object foregroundGate = new();
    private readonly HashSet<Foreground> foregrounds = [];
    private TaskCompletionSource? resetPending;
    private const int MaxListeners = 8;
    private static readonly TimeSpan ConnectBudget = TimeSpan.FromSeconds(3);

    internal IReadOnlyList<PairingEndpoint> Bindings() => Endpoints().Where(IsIsolated).ToArray();

    internal void Create(PairingEndpoint selected, string name, CancellationToken ct)
    {
        long epoch = store.Epoch;
        ct.ThrowIfCancellationRequested();
        RequireBinding(selected);
        using var identity = OpenForCreate();
        var roster = LanMeshCodec.Create(identity, name, selected.Scope.Address);
        store.Create(identity, roster, new(selected.AdapterId, selected.Scope.PrefixLength),
            () => RequireBinding(selected), ct, epoch);
    }

    internal IReadOnlyList<Admission> Candidates(CancellationToken ct)
    {
        using var identity = openIdentity(false);
        var snapshot = store.Read(identity) ?? throw LanMeshStore.NoMesh();
        if (snapshot.Binding is null) return [];
        var bound = AdminEndpoint(snapshot) ?? throw new IOException("The administrator’s selected LAN binding is not available.");
        var result = new List<Admission>();
        foreach (var peer in pairing.ListPeerEnrollments())
        {
            ct.ThrowIfCancellationRequested();
            if (snapshot.Roster.Find(peer.Fingerprint) is not null) continue;
            try
            {
                var admission = pairing.WithPeerEnrollment(peer.Fingerprint, (active, generation) =>
                    FindAdmission(peer, active, generation, identity, bound));
                if (admission is not null) result.Add(admission);
            }
            catch (Exception error) when (Expected(error)) { /* No current verified LAN evidence for this enrollment. */ }
        }
        return result;
    }

    internal void Admit(Admission approval, CancellationToken ct)
    {
        long epoch = store.Epoch;
        // PairingState can nest the mesh store; store callbacks must not acquire PairingState.
        pairing.WithPeerEnrollment(approval.Pin, (identity, generation) =>
        {
            var peer = pairing.ListPeerEnrollments().Single(p => p.Fingerprint == approval.Pin);
            var snapshot = store.Read(identity, epoch) ?? throw LanMeshStore.NoMesh();
            var selected = AdminEndpoint(snapshot) ?? throw LostPath();
            if (FindAdmission(peer, identity, generation, identity, selected) != approval)
                throw new IOException("The approved peer enrollment or verified LAN address changed. Refresh the list.");
            store.Admit(identity, new(approval.Pin, approval.Name, approval.Address), active =>
            {
                if (!Same(AdminEndpoint(active), selected)) throw LostPath();
                RequireRoute(selected, approval.Address, selected, ct);
            }, ct, epoch);
            return true;
        });
    }

    internal void Remove(string memberPin, CancellationToken ct, long expectedEpoch)
    {
        using var identity = OpenIdentity();
        store.Remove(identity, memberPin, ct, expectedEpoch);
    }

    internal async Task ResetLocalAsync(bool administrator, CancellationToken ct, long expectedEpoch)
    {
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Foreground[] retiring;
        lock (foregroundGate)
        {
            if (resetPending is not null) throw new IOException("The local LAN mesh is already being cleared.");
            resetPending = pending;
            retiring = foregrounds.ToArray();
        }
        try
        {
            // Include foregrounds still draining from a closed window, and block new
            // windows until retirement and the durable deletion have both settled.
            await Task.WhenAll(retiring.Select(s => s.DisposeAsync().AsTask())).ConfigureAwait(false);
            await Task.Run(() =>
            {
                using var identity = OpenIdentity();
                store.ResetLocal(identity, administrator, ct, expectedEpoch);
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            lock (foregroundGate)
            {
                resetPending = null;
                pending.SetResult();
            }
        }
    }

    private Admission? FindAdmission(PairingPeer peer, X509Certificate2 active, Guid? generation,
        X509Certificate2 identity, PairingEndpoint bound)
    {
        if (generation is not { } id || LanMeshCodec.Pin(active) != LanMeshCodec.Pin(identity)) return null;
        // Route recovery retains previous verified paths after the preferred one.
        foreach (var route in pairing.ListPeerRoutes(peer.Fingerprint))
            if (route.Mode == PairingMode.Lan && IPAddress.TryParse(route.Host, out var address) &&
                address.ToString() == route.Host && Same(Resolve(address), bound))
                return new(peer.Fingerprint, peer.Name, id, address);
        return null;
    }

    internal string Export(string memberPin)
    {
        using var identity = openIdentity(false);
        var snapshot = store.Read(identity) ?? throw LanMeshStore.NoMesh();
        if (snapshot.Binding is null || memberPin == snapshot.Roster.AdminPin || snapshot.Roster.Find(memberPin) is null)
            throw new IOException("Select an admitted member to copy an invitation.");
        return LanMeshCodec.Export(snapshot.Roster);
    }

    internal Task JoinAsync(string text, CancellationToken ct) => JoinCoreAsync(text, async (identity, offer, token) =>
    {
        var (received, endpoint) = await FetchAsync(identity, offer, offer.Admin, null, token).ConfigureAwait(false);
        return (received, () => RequireRoute(endpoint, offer.Admin.Address, null, token));
    }, ct);

    // The portable fixture uses the same explicit Join/persistence boundary with its
    // loopback protocol exchange; the app never supplies an alternative transport.
    internal async Task JoinCoreAsync(string text,
        Func<X509Certificate2, LanMeshRoster, CancellationToken, Task<(LanMeshRoster Roster, Action RequirePath)>> exchange,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        long epoch = store.Epoch;
        LanMeshRoster offer;
        try { offer = LanMeshCodec.Import(text); }
        catch (Exception error) when (Expected(error))
        { throw new JoinFailure("Invalid invitation. Ask the administrator to copy a fresh invitation for this device."); }

        using var identity = OpenJoinIdentity();
        string local = LanMeshCodec.Pin(identity);
        if (store.Read(identity, epoch) is not null)
            throw new JoinFailure("This device already has a LAN mesh. Leave or reset it before joining another network.");
        if (local == offer.AdminPin || offer.Find(local) is null)
            throw new JoinFailure("This device is not admitted in the invitation. Ask the administrator to admit it and copy a fresh invitation.");
        var generation = WithAdministratorPairing(static (_, gen) => gen);

        LanMeshRoster received;
        Action requirePath;
        try { (received, requirePath) = await exchange(identity, offer, ct).ConfigureAwait(false); }
        catch (Exception error) when (Expected(error))
        {
            ct.ThrowIfCancellationRequested();
            throw error switch
            {
                ScopeUnavailable or NetworkInformationException or PairingEndpointException => JoinScopeFailure(),
                LanMeshProtocol.RosterRejection or InvalidDataException => JoinRosterFailure(),
                AuthenticationException => new JoinFailure("TLS authentication failed. Verify the direct administrator pairing on both devices and use a fresh invitation."),
                _ => new JoinFailure("Could not connect on the scoped LAN route. Keep Devices open on the administrator and check that it is listening for direct LAN checks."),
            };
        }

        try { LanMeshProtocol.ValidateAgainst(offer, received, local, offer.AdminPin, allowStale: false); }
        catch (AuthenticationException) { throw JoinRosterFailure(); }
        if (!offer.Admin.Address.Equals(received.Admin.Address)) throw JoinRosterFailure();
        WithAdministratorPairing((active, generationNow) =>
        {
            if (generationNow != generation) throw JoinPairingFailure();
            try { store.Create(active, received, null, requirePath, ct, epoch); }
            catch (ScopeUnavailable) { throw JoinScopeFailure(); }
            return true;
        });

        T WithAdministratorPairing<T>(Func<X509Certificate2, Guid?, T> use)
        {
            // Classify pairing reads, never read or mutate the roster under any reversed lock order.
            bool admitted = false;
            try
            {
                return pairing.WithPeerEnrollment(offer.AdminPin, (active, gen) =>
                {
                    admitted = LanMeshCodec.Pin(active) == local;
                    if (!admitted) throw new AuthenticationException();
                    return use(active, gen);
                });
            }
            catch (Exception error) when (!admitted && Expected(error))
            { throw JoinPairingFailure(); }
        }

        X509Certificate2 OpenJoinIdentity()
        {
            try { return openIdentity(false); }
            catch (Exception error) when (Expected(error)) { throw JoinPairingFailure(); }
        }
    }

    private async Task<(LanMeshRoster Roster, PairingEndpoint Endpoint)> FetchAsync(X509Certificate2 identity,
        LanMeshRoster roster, LanMeshMember target, PairingEndpoint? admin, CancellationToken ct)
    {
        var endpoint = Resolve(target.Address) ?? throw LostPath();
        if (admin is not null && !Same(admin, endpoint)) throw LostPath();
        if (network.LoopbackFetch is { } fetch)
            return (await fetch(identity, roster, target, ct).ConfigureAwait(false), endpoint);
        using var socket = await PairingDiscovery.ConnectAsync(target.Address.ToString(), () => new[] { endpoint.Scope },
            static (_, _) => throw LostPath(), LanMeshProtocol.Port, ConnectBudget, ct, PairingMode.Lan,
            _ => { RequireRoute(endpoint, target.Address, admin, ct); return true; }).ConfigureAwait(false);
        var reply = await LanMeshProtocol.FetchAsync(socket, identity, roster, target.Pin, () =>
        {
            RequireRoute(endpoint, target.Address, admin, ct);
            if (socket.Client is not { LocalEndPoint: IPEndPoint local, RemoteEndPoint: IPEndPoint remote } ||
                !local.Address.Equals(endpoint.Scope.Address) || !remote.Address.Equals(target.Address) ||
                remote.Port != LanMeshProtocol.Port) throw LostPath();
        }, ct).ConfigureAwait(false);
        return (reply, endpoint);
    }

    private X509Certificate2 OpenForCreate() => pairing.OpenIdentity(out _);
    private X509Certificate2 OpenIdentity() => openIdentity(false);
    private X509Certificate2? OpenExisting() => store.HasRecord() ? OpenIdentity() : null;

    private IReadOnlyList<PairingEndpoint> Endpoints() => network.Current().Where(e => e.Mode == PairingMode.Lan &&
        LanMeshCodec.ValidAddress(e.Scope.Address) && PairingLanScope.TryCreate(e.Scope.Address, e.Scope.PrefixLength,
            e.Scope.InterfaceIndex, out _)).ToArray();
    private bool IsIsolated(PairingEndpoint endpoint) => network.Isolated(endpoint.Scope.InterfaceIndex);
    private PairingEndpoint? AdminEndpoint(LanMeshStore.Snapshot snapshot) => snapshot.Binding is { } b
        ? Endpoints().FirstOrDefault(e => e.AdapterId == b.AdapterId && e.Scope.PrefixLength == b.PrefixLength &&
            e.Scope.Address.Equals(snapshot.Roster.Admin.Address) && IsIsolated(e)) : null;
    private static bool Same(PairingEndpoint? a, PairingEndpoint b) => a is not null && PairingNetwork.SameEndpoint(a, b);
    private void RequireBinding(PairingEndpoint expected)
    {
        if (!Bindings().Any(e => Same(e, expected))) throw LostPath();
    }
    private PairingEndpoint? Resolve(IPAddress address)
    {
        if (!LanMeshCodec.ValidAddress(address)) return null;
        var local = Endpoints();
        if (local.Any(e => e.Scope.Address.Equals(address))) return null;
        var scopes = local.Where(e => e.Scope.ContainsHost(address)).Take(2).ToArray();
        if (scopes is not [var scope] || !network.BestInterface(scope.Scope.InterfaceIndex, address) ||
            !network.OnLink(scope.Scope, address)) return null;
        return scope;
    }
    private void RequireRoute(PairingEndpoint endpoint, IPAddress address, PairingEndpoint? admin, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Same(Resolve(address), endpoint) || admin is not null && (!Same(admin, endpoint) || !IsIsolated(admin))) throw LostPath();
    }
    private sealed class ScopeUnavailable() : IOException("A unique current on-link LAN path is not available.");
    internal sealed class JoinFailure(string message) : IOException(message);
    private static ScopeUnavailable LostPath() => new();
    private static JoinFailure JoinPairingFailure() => new("Administrator pairing missing or changed. Use Add Device to confirm a direct pairing with the administrator on both devices.");
    private static JoinFailure JoinScopeFailure() => new("Scoped LAN route unavailable. Connect both devices to the same local Wi-Fi or Ethernet network and check the administrator’s selected LAN address.");
    private static JoinFailure JoinRosterFailure() => new("Roster rejected or not received. Ask the administrator to check that this device is still a member and copy a fresh invitation.");
    internal static bool Expected(Exception error) => error is IOException or InvalidDataException or AuthenticationException or
        SocketException or NetworkInformationException or UnauthorizedAccessException or CryptographicException or
        PairingEndpointException or TimeoutException or OperationCanceledException or ObjectDisposedException or InvalidOperationException;

    internal Foreground? OpenForeground(out Task? pendingReset)
    {
        lock (foregroundGate)
        {
            pendingReset = resetPending?.Task;
            if (pendingReset is not null) return null;
            var foreground = new Foreground(this, testNetwork is null);
            foregrounds.Add(foreground);
            return foreground;
        }
    }

    internal sealed class Foreground : IAsyncDisposable
    {
        private readonly WindowsLanMesh owner;
        private readonly object gate = new();
        private readonly CancellationTokenSource lifetime = new();
        private readonly CancellationToken token;
        private readonly SemaphoreSlim outgoing = new(1, 1);
        private readonly Dictionary<PairingEndpoint, Listener> listeners = [];
        private readonly Dictionary<string, Evidence> evidence = new(StringComparer.Ordinal);
        // Retry eligibility lasts for this foreground only; it is not path evidence.
        private readonly HashSet<(long Epoch, string Pin)> previouslyVerified = [];
        private readonly WindowsPairingIngress.RouteWatch? routeWatch;
        private readonly bool watchNetwork;
        private readonly Task reconcile, poll;
        private readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int next;
        private long scopeVersion;
        private bool closed;
        private sealed record Listener(PairingDiscovery.PairingTcpListener Socket, CancellationTokenSource Lifetime, Task Run);
        private sealed record Evidence(long Epoch, IPAddress Address, PairingEndpoint Endpoint);

        internal Foreground(WindowsLanMesh owner, bool watchNetwork, bool runPoll = true)
        {
            this.owner = owner;
            token = lifetime.Token;
            this.watchNetwork = watchNetwork;
            if (watchNetwork)
            {
                NetworkChange.NetworkAddressChanged += NetworkChanged;
                routeWatch = WindowsPairingIngress.WatchRoutes(_ => InvalidateEvidence());
            }
            reconcile = Task.Run(ReconcileAsync);
            poll = runPoll ? Task.Run(PollAsync) : Task.CompletedTask;
        }

        private void NetworkChanged(object? sender, EventArgs e) => InvalidateEvidence();
        private void InvalidateEvidence()
        {
            lock (gate) { scopeVersion++; evidence.Clear(); }
        }

        internal Status Read()
        {
            long epoch = owner.store.Epoch;
            using var identity = owner.OpenExisting();
            var snapshot = identity is null ? null : owner.store.Read(identity, epoch);
            if (snapshot is null) return new(null, null, false, new HashSet<string>(), epoch);
            var admin = owner.AdminEndpoint(snapshot);
            lock (gate)
            {
                foreach (var (pin, proof) in evidence.ToArray())
                {
                    if (proof.Epoch != epoch || !proof.Address.Equals(snapshot.Roster.Find(pin)?.Address) ||
                        !Same(owner.Resolve(proof.Address), proof.Endpoint) || snapshot.Binding is not null && !Same(admin, proof.Endpoint))
                        evidence.Remove(pin);
                }
                var current = snapshot.Binding is null ? owner.Bindings() : admin is null ? Array.Empty<PairingEndpoint>() : new[] { admin };
                return new(snapshot.Roster, LanMeshCodec.Pin(identity!), !closed && listeners.Any(item => item.Value.Socket.IsListening &&
                    current.Any(endpoint => Same(endpoint, item.Key))),
                    evidence.Keys.ToHashSet(StringComparer.Ordinal), epoch);
            }
        }

        internal async Task CheckAsync(string pin, CancellationToken ct, bool periodic = false)
        {
            long epoch = owner.store.Epoch;
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(token, ct);
            var cancel = operation.Token;
            bool entered = periodic ? await outgoing.WaitAsync(0, cancel).ConfigureAwait(false) :
                await outgoing.WaitAsync(TimeSpan.FromSeconds(9), cancel).ConfigureAwait(false);
            if (!entered)
            {
                if (periodic) return;
                throw new IOException("Another LAN mesh check is still running.");
            }
            try
            {
                long started;
                lock (gate) started = scopeVersion;
                using var identity = owner.OpenIdentity();
                var snapshot = owner.store.Read(identity, epoch) ?? throw LanMeshStore.NoMesh();
                var member = snapshot.Roster.Find(pin) ?? throw new IOException("The selected device is not a member.");
                var admin = owner.AdminEndpoint(snapshot);
                if (snapshot.Binding is not null && admin is null) throw LostPath();
                var (received, endpoint) = await owner.FetchAsync(identity, snapshot.Roster, member, admin, cancel).ConfigureAwait(false);
                // The reply cannot predate the packet this exchange sent. A separate
                // exchange may already have durably published a newer revision.
                var durable = owner.store.Accept(identity, pin, received, true, RequirePath, cancel, epoch);
                lock (gate)
                {
                    RequirePath();
                    if (started != scopeVersion || epoch != owner.store.Epoch || !member.Address.Equals(durable.Find(pin)?.Address)) throw LostPath();
                    evidence[pin] = new(epoch, member.Address, endpoint);
                    previouslyVerified.Add((epoch, pin));
                }

                void RequirePath() => owner.RequireRoute(endpoint, member.Address, admin, cancel);
            }
            catch
            {
                lock (gate) evidence.Remove(pin);
                throw;
            }
            finally { outgoing.Release(); }
        }

        private async Task PollAsync()
        {
            while (!token.IsCancellationRequested)
            {
                await PollOnceAsync().ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(4), token).ConfigureAwait(false);
            }
        }

        internal async Task PollOnceAsync()
        {
            try
            {
                var status = Read();
                if (status.Roster is not { } roster) return;
                string[] allowed;
                lock (gate)
                    allowed = roster.Members.Select(member => member.Pin).Where(pin => pin != status.LocalPin &&
                        (pin == roster.AdminPin || previouslyVerified.Contains((status.Epoch, pin))))
                        .Order(StringComparer.Ordinal).ToArray();
                if (allowed.Length == 0) return;
                if (next >= allowed.Length) next = 0;
                await CheckAsync(allowed[next++], token, periodic: true).ConfigureAwait(false);
            }
            catch (Exception error) when (Expected(error)) { /* Evidence, not membership, is affected. */ }
        }

        private async Task ReconcileAsync()
        {
            while (!token.IsCancellationRequested)
            {
                PairingEndpoint[] desired = [];
                try
                {
                    using var identity = owner.OpenExisting();
                    if (identity is not null && owner.store.Read(identity) is { } snapshot)
                        desired = snapshot.Binding is null ? owner.Bindings().Take(MaxListeners).ToArray() :
                            owner.AdminEndpoint(snapshot) is { } admin ? [admin] : [];
                }
                catch (Exception error) when (Expected(error)) { /* Fail closed. */ }
                var retiring = new List<Listener>();
                lock (gate)
                {
                    foreach (var (endpoint, listener) in listeners.ToArray())
                    {
                        if (!closed && !listener.Run.IsCompleted && desired.Any(e => Same(e, endpoint))) continue;
                        listeners.Remove(endpoint);
                        listener.Lifetime.Cancel();
                        listener.Socket.Dispose();
                        retiring.Add(listener);
                    }
                    if (!closed)
                        foreach (var endpoint in desired)
                        {
                            if (listeners.Keys.Any(e => Same(e, endpoint))) continue;
                            try
                            {
                                owner.RequireBinding(endpoint);
                                var listener = PairingDiscovery.ListenManual(endpoint, LanMeshProtocol.Port);
                                var life = CancellationTokenSource.CreateLinkedTokenSource(token);
                                var listenToken = life.Token;
                                listeners.Add(endpoint, new(listener, life, Task.Run(() => ListenAsync(endpoint, listener, listenToken))));
                            }
                            catch (Exception error) when (Expected(error)) { /* Do not open an unrestricted replacement. */ }
                        }
                }
                foreach (var listener in retiring) await FinishAsync(listener).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
            }
        }

        private async Task ListenAsync(PairingEndpoint endpoint, PairingDiscovery.PairingTcpListener listener, CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    using var socket = await PairingDiscovery.AcceptSelectedAsync(listener, endpoint, () =>
                    {
                        owner.RequireBinding(endpoint);
                        return owner.Endpoints();
                    }, ct).ConfigureAwait(false);
                    try
                    {
                        var connection = socket.Client;
                        PairingDiscovery.SetOutgoingInterface(connection, endpoint.Scope.InterfaceIndex);
                        connection.Ttl = 1;
                        long epoch = owner.store.Epoch;
                        using var identity = owner.OpenIdentity();
                        await LanMeshProtocol.ServeAsync(socket, identity,
                            pin => owner.store.Read(identity, epoch)?.Roster.Find(pin) is not null,
                            (peer, packet, write, deadline) => owner.store.Reply(identity, peer, packet, write, RequirePath, deadline, epoch),
                            RequirePath, ct).ConfigureAwait(false);

                        void RequirePath()
                        {
                            ct.ThrowIfCancellationRequested();
                            owner.RequireBinding(endpoint);
                            if (socket.Client is not { LocalEndPoint: IPEndPoint local, RemoteEndPoint: IPEndPoint remote } ||
                                !local.Address.Equals(endpoint.Scope.Address)) throw LostPath();
                            var snapshot = owner.store.Read(identity, epoch) ?? throw LanMeshStore.NoMesh();
                            if (snapshot.Binding is not null && !Same(owner.AdminEndpoint(snapshot), endpoint)) throw LostPath();
                            owner.RequireRoute(endpoint, remote.Address, null, ct);
                        }
                    }
                    catch (Exception error) when (Expected(error)) { /* An invalid session cannot retire the listener. */ }
                }
            }
            catch (Exception error) when (Expected(error)) { /* Reconciliation rechecks the exact binding. */ }
            finally { listener.Dispose(); }
        }

        public ValueTask DisposeAsync()
        {
            Listener[] retiring;
            lock (gate)
            {
                if (closed) return new(stopped.Task);
                closed = true;
                evidence.Clear();
                previouslyVerified.Clear();
                retiring = listeners.Values.ToArray();
                listeners.Clear();
                lifetime.Cancel();
                foreach (var listener in retiring) listener.Socket.Dispose();
            }
            _ = DrainAsync(retiring);
            return new(stopped.Task);
        }

        private async Task DrainAsync(Listener[] retiring)
        {
            Exception? failure = null;
            try
            {
                if (watchNetwork) NetworkChange.NetworkAddressChanged -= NetworkChanged;
                routeWatch?.Dispose();
                foreach (var listener in retiring) await FinishAsync(listener).ConfigureAwait(false);
                try { await Task.WhenAll(poll, reconcile).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                await outgoing.WaitAsync().ConfigureAwait(false);
                outgoing.Release();
                lifetime.Dispose();
            }
            catch (Exception error) { failure = error; }
            lock (owner.foregroundGate)
            {
                owner.foregrounds.Remove(this);
                if (failure is null) stopped.SetResult();
                else stopped.SetException(failure);
            }
        }

        private static async Task FinishAsync(Listener listener)
        {
            try { await listener.Run.ConfigureAwait(false); }
            finally { listener.Lifetime.Dispose(); }
        }
    }
}
