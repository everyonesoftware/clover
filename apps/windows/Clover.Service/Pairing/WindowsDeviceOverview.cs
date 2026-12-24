using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Clover.Service.Pairing;

// One owner lifetime (the Windows tray in production); this does not participate in pairing.
internal sealed partial class WindowsDeviceOverview(PairingState state, Func<PairedDevice, PeerRoutes> listRoutes,
    Func<DeviceHardware?> readHardware, WindowsDeviceOverview.Network? fixtureNetwork = null,
    WindowsDeviceOverview.RoutePublication? publishRoute = null) : IDeviceOverviewSurface
{
    internal sealed record Network(Func<PairingMode, IReadOnlyList<PairingEndpoint>> Current, Func<int, bool> IsIsolated,
        Func<int, IPAddress, bool> UsesBestInterface, Func<PairingLanScope, IPAddress, bool> UsesExactRoute);

    private readonly Network network = fixtureNetwork ?? new(PairingNetwork.Current, WindowsPairingIngress.IsIsolated,
        WindowsPairingIngress.UsesBestIPv4Interface, WindowsPairingIngress.UsesOnLinkIPv4Route);
    private const int MaxListeners = 8;
    private static readonly SemaphoreSlim InventorySlot = new(1, 1);
    private readonly object gate = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<PairingEndpoint, PairingDiscovery.PairingTcpListener> listeners = [];
    private readonly Dictionary<TcpClient, PairingDiscovery.PairingTcpListener> activeClients = [];
    private IReadOnlyDictionary<string, Admission> admissions = new Dictionary<string, Admission>();
    private Task starting = Task.CompletedTask;
    private bool closed;
    private bool retirementRequested;
    private CancellationToken ownerLifetime;
    // Read under gate. Either stop signal closes publication before the owner
    // can acquire any cleanup locks and drain the listeners.
    private bool IsRetired => closed || Volatile.Read(ref retirementRequested) || ownerLifetime.IsCancellationRequested;

    internal void SignalRetirement() => Volatile.Write(ref retirementRequested, true);

    internal void BindOwnerLifetime(CancellationToken ct)
    {
        lock (gate) ownerLifetime = ct;
    }


    private sealed record Enrollment(Guid? Generation, string LocalPin);
    private sealed record Admission(PairedDevice Peer, Enrollment Enrollment);

    public Task StartAsync(IReadOnlyList<PairedDevice> peers)
    {
        lock (gate) return IsRetired ? Task.CompletedTask : starting = Task.Run(() => Start(peers));
    }

    private void Start(IReadOnlyList<PairedDevice> peers)
    {
        var candidates = new Dictionary<string, Admission>(StringComparer.Ordinal);
        foreach (var peer in peers)
        {
            lock (gate) { if (IsRetired) return; }
            try
            {
                var enrollment = WithEnrollment(peer, (_, enrolled) => enrolled);
                candidates.TryAdd(peer.Fingerprint, new(peer, enrollment));
            }
            catch (Exception error) when (Expected(error)) { /* No reliable enrollment. */ }
        }
        if (fixtureNetwork is not null) BeforeTestAdmission();
        lock (gate)
        {
            if (IsRetired) return;
            bool changed = candidates.Count != admissions.Count || candidates.Any(p => admissions.GetValueOrDefault(p.Key) != p.Value);
            foreach (var (pin, previous) in admissions)
            {
                if (candidates.GetValueOrDefault(pin) == previous) continue;
                jobs.Remove(pin);
                routeEvidence.Remove(pin);
            }
            admissions = candidates;
            ReconcileHealth();
            if (ReconcileListeners() || changed)
            {
                recoveryResponder?.Dispose();
                recoveryResponder = null;
                StartRecovery();
            }
            else if (recoveryResponder is null && publishRoute is not null) BindRecoveryResponder();
        }
    }

    static partial void BeforeTestAdmission();

    // gate held. Compare address, prefix, adapter id and interface index, not the display name.
    private bool ReconcileListeners()
    {
        bool changed = false;
        PairingEndpoint[] desired = admissions.Count == 0 ? [] :
            Current(PairingMode.Lan).Where(Isolated).Take(MaxListeners).ToArray();
        foreach (var (endpoint, listener) in listeners.ToArray())
        {
            if (listener.IsListening && desired.Any(e => PairingNetwork.SameEndpoint(e, endpoint))) continue;
            listeners.Remove(endpoint);
            changed = true;
            foreach (var (socket, owner) in activeClients)
                if (ReferenceEquals(owner, listener)) socket.Dispose();
            listener.Dispose();
        }
        foreach (var endpoint in desired)
        {
            if (IsRetired) break;
            if (listeners.Keys.Any(e => PairingNetwork.SameEndpoint(e, endpoint))) continue;
            try
            {
                if (!Isolated(endpoint) || !Current(endpoint.Mode).Any(e => PairingNetwork.SameEndpoint(e, endpoint))) continue;
                var listener = PairingDiscovery.ListenManual(endpoint, DeviceOverviewWire.Port);
                listeners.Add(endpoint, listener);
                changed = true;
                var token = lifetime.Token;
                _ = Task.Run(() => ListenAsync(endpoint, listener, token));
            }
            catch (Exception error) when (Expected(error)) { /* Bind other usable addresses independently. */ }
        }
        return changed;
    }

    private IReadOnlyList<PairingEndpoint> Current(PairingMode mode)
    {
        try { return network.Current(mode); }
        catch (Exception error) when (Expected(error)) { return []; }
    }

    private bool Isolated(PairingEndpoint endpoint)
    {
        try { return network.IsIsolated(endpoint.Scope.InterfaceIndex); }
        catch (Exception error) when (Expected(error)) { return false; }
    }

    private bool Owns(PairingEndpoint endpoint, PairingDiscovery.PairingTcpListener listener) =>
        !IsRetired && listeners.TryGetValue(endpoint, out var current) && ReferenceEquals(current, listener);

    private IReadOnlyList<DeviceRouteOffer> LiveOffers() => listeners.Where(item => item.Value.IsListening)
        .Select(item => (item.Key, Offer: new DeviceRouteOffer(item.Key.Mode, item.Key.Scope.Address)))
        .Where(item => item.Offer.Eligible && Isolated(item.Key) && Current(item.Key.Mode)
            .Any(e => PairingNetwork.SameEndpoint(e, item.Key)))
        .Select(item => item.Offer).Distinct().ToArray();

    public Task<DeviceOverviewReply> RequestAsync(PairedDevice peer, CancellationToken cancellation) =>
        ReadOverviewAsync(peer, preferred: null, recheck: false, cancellation);

    public Task<DeviceOverviewReply> RecheckAsync(PairedDevice peer, ConnectionRoute? preferred, CancellationToken cancellation) =>
        ReadOverviewAsync(peer, preferred, recheck: true, cancellation);

    private Task<DeviceOverviewReply> ReadOverviewAsync(PairedDevice peer, ConnectionRoute? preferred, bool recheck,
        CancellationToken cancellation) => Task.Run(async () =>
    {
        using var request = LinkRequest(cancellation, out var scope);
        using var tracked = TrackOverview(peer);
        var ct = request.Token;
        ct.ThrowIfCancellationRequested();
        Task? pendingHealth;
        lock (gate) pendingHealth = runningHealth.GetValueOrDefault(peer.Fingerprint);
        if (pendingHealth is not null) await pendingHealth.WaitAsync(ct).ConfigureAwait(false);
        var (certificate, enrollment, routes) = WithEnrollment(peer, (identity, enrolled) =>
        {
            var saved = listRoutes(peer).Routes;
            return (new X509Certificate2(identity), enrolled, saved);
        });
        using var identity = certificate;
        var unavailable = new List<ConnectionRoute>();
        var attempted = new HashSet<(PairingMode, string)>();
        var reply = await ReadSaved(routes).ConfigureAwait(false);
        if (reply is not null)
        {
            var offers = reply.Status == DeviceOverviewStatus.SharingOff ? [] : reply.Offers ?? [];
            ct.ThrowIfCancellationRequested();
            if (!recheck)
                _ = RecoverAfterStartupAsync(peer, enrollment, offers, scan: reply.Status != DeviceOverviewStatus.SharingOff, scope);
            RequireLiveRequest();
            return reply;
        }
        if (recheck)
        {
            // Show loss immediately rather than waiting for a shared discovery job.
            // Kick recovery once on loss; further offline checks only try saved routes.
            if (preferred is not null) _ = RecoverAfterStartupAsync(peer, enrollment, [], scan: true, scope);
            throw new ConnectionUnavailableException("No saved route could reach the device overview.");
        }
        // An immediate selection can race the foreground listener startup. Don't
        // declare no route until its bounded recovery round can accept this peer.
        Task ready;
        lock (gate) ready = starting;
        await ready.WaitAsync(ct).ConfigureAwait(false);
        await QueueRecovery(peer, enrollment, [], scan: true, trigger: ct).WaitAsync(ct).ConfigureAwait(false);
        var refreshed = WithEnrollment(peer, (_, active) => active == enrollment ? listRoutes(peer).Routes
            : throw new IOException("The overview enrollment was retired."));
        reply = await ReadSaved(refreshed, allowReverified: true).ConfigureAwait(false)
            ?? throw new ConnectionUnavailableException("No saved route could reach the device overview.");
        if (reply.Status != DeviceOverviewStatus.SharingOff && reply.Offers is { Count: > 0 } refreshedOffers)
            _ = RecoverAfterStartupAsync(peer, enrollment, refreshedOffers, scan: false, scope);
        RequireLiveRequest();
        return reply;

        void RequireLiveRequest()
        {
            lock (gate)
            {
                ct.ThrowIfCancellationRequested();
                if (IsRetired) throw new OperationCanceledException(ownerLifetime);
            }
        }

        async Task<DeviceOverviewReply?> ReadSaved(IReadOnlyList<ConnectionRoute> candidates, bool allowReverified = false)
        {
            var phase = new HashSet<(PairingMode, string)>();
            foreach (var route in candidates.Where(r => r.Mode == PairingMode.Lan)
                .OrderByDescending(r => r == preferred).ThenByDescending(r => r.OverviewOnly))
            {
                ct.ThrowIfCancellationRequested();
                var target = (route.Mode, route.Host);
                if (!phase.Add(target) || (!attempted.Add(target) && !(allowReverified && route.OverviewOnly && IsVerified(peer, route)))) continue;
                try
                {
                    var observation = await FetchRouteAsync(peer, enrollment, route, identity, ct, requireStored: true).ConfigureAwait(false);
                    Observe(peer, enrollment, route, observation.Reply.Status == DeviceOverviewStatus.SharingOff
                        ? RouteEvidence.LegacySharingOff : RouteEvidence.Verified, ct, observation.RequireLiveScope);
                    return observation.Reply with { RouteUsed = route, Unavailable = unavailable.AsReadOnly() };
                }
                catch (ConnectionUnavailableException) { unavailable.Add(route); Observe(peer, enrollment, route, RouteEvidence.Unavailable, ct); }
                catch (Exception error) when (Expected(error) && !ct.IsCancellationRequested)
                {
                    Observe(peer, enrollment, route, RouteEvidence.Rejected, ct);
                    throw;
                }
            }
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }, cancellation);

    private async Task RecoverAfterStartupAsync(PairedDevice peer, Enrollment enrollment, IReadOnlyList<DeviceRouteOffer> offers,
        bool scan, CancellationToken scope)
    {
        Task ready;
        lock (gate)
        {
            if (IsRetired) return;
            ready = starting;
        }
        try
        {
            await ready.WaitAsync(scope).ConfigureAwait(false);
            _ = QueueRecovery(peer, enrollment, offers, scan, trigger: scope);
        }
        catch (Exception error) when (Expected(error)) { /* Startup or the network scope was retired. */ }
    }

    private async Task<(DeviceOverviewReply Reply, Action RequireLiveScope)> FetchRouteAsync(PairedDevice peer,
        Enrollment enrollment, ConnectionRoute route, X509Certificate2 identity, CancellationToken ct,
        bool requireStored, PairingLanScope? source = null, bool manual = false)
    {
        var candidates = network.Current(route.Mode);
        if (source is { } exact) candidates = candidates.Where(e => e.Scope == exact).ToArray();
        var destination = route;
        // The partial call has no production implementation and is erased in the shipping assembly.
        if (fixtureNetwork is not null) TranslateTestDestination(route, ref destination);
        bool strict = !requireStored || route.OverviewOnly;
        IPAddress? selectedAddress = null;
        using var socket = await ConnectAsync(destination, candidates, ct, strict, (address, _) => selectedAddress = address,
            () => RequireEnrollment(selectedAddress!)).ConfigureAwait(false);
        const string retired = "The selected overview transport was retired.";
        if (socket.Client.LocalEndPoint is not IPEndPoint local || socket.Client.RemoteEndPoint is not IPEndPoint remote ||
            remote.Port != DeviceOverviewWire.Port || !remote.Address.Equals(selectedAddress))
            throw new IOException(retired);
        var bound = candidates.FirstOrDefault(endpoint => endpoint.Scope.Address.Equals(local.Address)) ?? throw new IOException(retired);
        bool ScopeLive() => InScope(bound, remote.Address, network.Current(route.Mode), strict);
        RequireCurrent(beforeTls: true);
        var reply = await DeviceOverviewTls.FetchAsync(socket, identity, peer.Fingerprint, peer.NetworkId,
            () => RequireCurrent(beforeTls: false), ct, requireV2: !requireStored).ConfigureAwait(false);
        return (reply, () => { ct.ThrowIfCancellationRequested(); if (!ScopeLive()) throw new IOException(retired); });

        void RequireCurrent(bool beforeTls)
        {
            ct.ThrowIfCancellationRequested();
            bool scoped = ScopeLive();
            if (!scoped && !beforeTls) throw new IOException(retired);
            // Transport loss must not mask revoked enrollment or an explicitly retired saved route.
            if (!RequireEnrollment(remote.Address)) throw new IOException(retired);
            ct.ThrowIfCancellationRequested();
            if (!scoped) throw new ConnectionUnavailableException(retired);
        }

        bool RequireEnrollment(IPAddress address) => WithEnrollment(peer, (current, active) =>
        {
            if (active != enrollment || requireStored && !listRoutes(peer).Routes.Contains(route))
                throw new IOException("The overview enrollment or route was retired.");
            return manual || !state.ReadIpPreferences(current, peer.Fingerprint, peer.NetworkId, active.Generation)
                .Suppressed.Contains(strict ? route.Host : address.ToString());
        });
    }

    static partial void TranslateTestDestination(ConnectionRoute route, ref ConnectionRoute destination);

    private CancellationTokenSource LinkRequest(CancellationToken cancellation, out CancellationToken scope)
    {
        lock (gate)
        {
            if (IsRetired) throw new OperationCanceledException(cancellation);
            scope = scopeWork.Token;
            return CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token, scope);
        }
    }

    private async Task<TcpClient> ConnectAsync(ConnectionRoute route, IReadOnlyList<PairingEndpoint> candidates, CancellationToken ct, bool strict,
        Action<IPAddress, PairingLanScope>? pathSelected = null, Func<bool>? allowConnect = null)
    {
        try
        {
            IReadOnlyList<PairingLanScope> Scopes()
            {
                var current = network.Current(route.Mode).Where(e => candidates.Any(o => PairingNetwork.SameEndpoint(o, e))).ToArray();
                if (strict)
                    return IPAddress.TryParse(route.Host, out var target)
                        ? current.Where(e => InScope(e, target, current, strict)).Select(e => e.Scope).ToArray() : [];
                return current.Select(e => e.Scope).ToArray();
            }
            return await PairingDiscovery.ConnectAsync(route.Host, Scopes, DeviceOverviewWire.Port,
                TimeSpan.FromSeconds(4), ct, route.Mode, beforeConnect: scope =>
                {
                    return (allowConnect?.Invoke() ?? true) && (!strict || Scopes().Contains(scope));
                },
                pathSelected: pathSelected).ConfigureAwait(false);
        }
        catch (Exception error) when (error is NoScopedPairingRouteException or SocketException or TimeoutException)
        {
            ct.ThrowIfCancellationRequested();
            throw new ConnectionUnavailableException("No scoped transport reached the saved device address.", error);
        }
    }

    public void Dispose()
    {
        WindowsPairingIngress.RouteWatch? watch;
        lock (gate)
        {
            if (closed) return;
            closed = true;
            watch = routeWatch;
            routeWatch = null;
            RetireRecovery();
            foreach (var socket in activeClients.Keys) socket.Dispose();
            activeClients.Clear();
            foreach (var listener in listeners.Values) listener.Dispose();
            listeners.Clear();
            admissions = new Dictionary<string, Admission>();
        }
        // Windows drains native callbacks during cancellation; they must not wait on a held gate.
        watch?.Dispose();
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
                    await ServeAsync(socket, connection, endpoint, listener, deadline.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (Expected(error)) { /* Rejected peers do not retire a working listener. */ }
            }
        }
        catch (Exception error) when (Expected(error)) { /* Fail closed until Devices is reopened. */ }
        finally
        {
            lock (gate)
            {
                if (Owns(endpoint, listener)) listeners.Remove(endpoint);
                listener.Dispose();
            }
        }

        IReadOnlyList<PairingEndpoint> CurrentIngress() => network.IsIsolated(endpoint.Scope.InterfaceIndex)
            ? network.Current(endpoint.Mode) : throw new PairingEndpointException("Device overview ingress lost isolation.");
    }

    private async Task ServeAsync(TcpClient socket, Socket connection, PairingEndpoint endpoint,
        PairingDiscovery.PairingTcpListener listener, CancellationToken ct)
    {
        IReadOnlyDictionary<string, Admission> candidates;
        CancellationToken scope;
        lock (gate)
        {
            if (!Owns(endpoint, listener)) return;
            candidates = admissions;
            scope = scopeWork.Token;
            activeClients.Add(socket, listener);
        }
        string localPin;
        Admission? selected = null;

        try
        {
            RequireIngress();
            // Open only an existing identity through a still-current enrollment. The TLS
            // client leaf subsequently chooses which enrollment authorizes this response.
            using var identity = OpenResponderIdentity(candidates.Values, ct);
            if (identity is null) return;
            localPin = DeviceOverviewTls.Pin(identity);
            await DeviceOverviewTls.ServeAsync(socket, identity, Authorize, CollectIfActive,
                write =>
                {
                    var admission = selected ?? throw Rejected();
                    return ValidateEnrollment(admission, () =>
                    {
                        lock (gate)
                        {
                            if (!Owns(endpoint, listener) || admissions.GetValueOrDefault(admission.Peer.Fingerprint) != admission) throw Rejected();
                            scope.ThrowIfCancellationRequested();
                            RequireIngress();
                            ct.ThrowIfCancellationRequested();
                            // Serialize write initiation with enrollment and listener retirement.
                            // Never await socket I/O under these locks.
                            return write();
                        }
                    });
                }, ct, LiveOffers,
                () => { if (IsRetired) throw Rejected(); },
                requireHealthScope: () =>
                {
                    scope.ThrowIfCancellationRequested();
                    if (connection.RemoteEndPoint is not IPEndPoint remote ||
                        !InScope(endpoint, remote.Address, network.Current(endpoint.Mode), strict: true)) throw Rejected();
                },
                healthReceipt: () => NoteHealthReceipt(selected!, endpoint, ((IPEndPoint)connection.RemoteEndPoint!).Address)).ConfigureAwait(false);
        }
        finally { lock (gate) activeClients.Remove(socket); }

        DeviceHardware? CollectIfActive()
        {
            lock (gate)
            {
                if (!Owns(endpoint, listener) || ct.IsCancellationRequested) return null;
            }
            return Collect();
        }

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
                        if (!Owns(endpoint, listener) || scope.IsCancellationRequested || admissions.GetValueOrDefault(pin) != match) return null;
                        selected = match;
                        return match.Peer.NetworkId;
                    }
                });
            }
            catch (Exception error) when (Expected(error)) { return null; }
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
                !InScope(endpoint, remote.Address, network.Current(endpoint.Mode))) throw Rejected();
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

    private bool InScope(PairingEndpoint endpoint, IPAddress peer, IReadOnlyList<PairingEndpoint> current, bool strict = false) =>
        PairingNetwork.AllowsPeer(endpoint, endpoint.Scope.Address, peer, current) &&
        network.UsesBestInterface(endpoint.Scope.InterfaceIndex, peer) &&
        (!strict || network.UsesExactRoute(endpoint.Scope, peer));

    private DeviceHardware? Collect()
    {
        if (!InventorySlot.Wait(0)) return null;
        try { return readHardware(); }
        catch (Exception error) when (Expected(error)) { return null; }
        finally { InventorySlot.Release(); }
    }

    private static AuthenticationException Rejected() => new("Device overview enrollment, route or listener is no longer active.");
    private static bool Expected(Exception error) => error is IOException or InvalidDataException or AuthenticationException or
        SocketException or NetworkInformationException or PairingEndpointException or UnauthorizedAccessException or CryptographicException or
        OperationCanceledException or InvalidOperationException;
}
