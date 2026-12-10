using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace Clover.Service.Pairing;

internal sealed partial class WindowsDeviceOverview
{
    internal delegate void RoutePublication(PairedDevice peer, X509Certificate2 identity, Guid? generation,
        ConnectionRoute route, CancellationToken ct, Action requireScope);

    private sealed record RecoveryCandidate(DeviceRouteOffer Offer, PairingLanScope? Source = null);
    private sealed class RecoveryJob(Enrollment enrollment)
    {
        internal Enrollment Enrollment { get; } = enrollment;
        internal Queue<RecoveryCandidate> Pending { get; } = new();
        private readonly HashSet<RecoveryCandidate> seen = [];
        internal void Add(RecoveryCandidate candidate)
        {
            if (candidate.Offer.Eligible && seen.Count(c => c.Offer.Mode == candidate.Offer.Mode) < MaxCandidates &&
                seen.Add(candidate)) Pending.Enqueue(candidate);
        }
        internal bool Scan { get; set; }
        internal Task Task { get; set; } = System.Threading.Tasks.Task.CompletedTask;
    }

    private const int MaxStartupPeers = 16, MaxJobs = 24, MaxCandidates = 8;
    private readonly Dictionary<string, RecoveryJob> jobs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<(PairingMode, string), RouteEvidence>> routeEvidence = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim recoverySlots = new(2, 2);
    private CancellationTokenSource scopeWork = new();
    private Timer? networkDebounce;
    private WindowsPairingIngress.RouteWatch? routeWatch;
    private int[] activeInterfaces = [];
    private Socket? recoveryResponder;

    private Task<IReadOnlyList<NearbyDevice>>? scanTask;
    private long scanStarted;
    private long nextBackgroundScan;

    public event Action<PairedDevice>? RoutesChanged;
    public event Action? NetworkChanged;

    public RouteHealth Health(PairedDevice peer)
    {
        lock (gate)
            return IsRetired || scopeWork.IsCancellationRequested ? RouteHealth.Empty :
                new(jobs.ContainsKey(peer.Fingerprint), routeEvidence.TryGetValue(peer.Fingerprint, out var observed)
                ? new Dictionary<(PairingMode, string), RouteEvidence>(observed) : []);
    }

    private void Observe(PairedDevice peer, ConnectionRoute route, RouteEvidence evidence, CancellationToken ct)
    {
        if (publishRoute is null) return;
        lock (gate)
        {
            if (IsRetired || ct.IsCancellationRequested) return;
            if (!routeEvidence.TryGetValue(peer.Fingerprint, out var observed))
                routeEvidence.Add(peer.Fingerprint, observed = []);
            if (observed.Count >= 16 && !observed.ContainsKey((route.Mode, route.Host))) observed.Remove(observed.Keys.First());
            observed[(route.Mode, route.Host)] = evidence;
        }
        RoutesChanged?.Invoke(peer);
    }

    // Called under gate only. Neither a selected peer nor a saved route is needed to serve.
    private void StartRecovery()
    {
        if (IsRetired || publishRoute is null || admissions.Count == 0) return;
        if (fixtureNetwork is null && networkDebounce is null)
        {
            networkDebounce = new(_ => RebindAfterNetworkChange());
            NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
            routeWatch = WindowsPairingIngress.WatchRoutes(index =>
            {
                if (Volatile.Read(ref activeInterfaces).Contains(index)) ScheduleRebind();
            });
        }
        Volatile.Write(ref activeInterfaces, Current(PairingMode.Lan).Concat(Current(PairingMode.Tailscale))
            .Select(e => e.Scope.InterfaceIndex).Distinct().ToArray());
        BindRecoveryResponder();
        QueueKnownPeerRecovery();
    }

    internal void MaintainBackgroundRecovery()
    {
        lock (gate)
        {
            if (IsRetired || publishRoute is null || admissions.Count == 0 || scopeWork.IsCancellationRequested ||
                Environment.TickCount64 < nextBackgroundScan) return;
            QueueKnownPeerRecovery();
        }
    }

    // The same bounded jobs and shared LAN scan handle startup, network change,
    // and occasional recovery when a remote peer returns or changes address.
    // Previously verified addresses are not polled for hardware snapshots.
    private void QueueKnownPeerRecovery()
    {
        nextBackgroundScan = Environment.TickCount64 + 60_000;
        foreach (var admission in admissions.Values.Take(MaxStartupPeers))
            _ = QueueRecovery(admission.Peer, admission.Enrollment, [], scan: true);
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs args) => ScheduleRebind();
    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs args) => ScheduleRebind();

    private void ScheduleRebind()
    {
        lock (gate)
        {
            if (IsRetired || networkDebounce is null) return;
            if (!scopeWork.IsCancellationRequested) scopeWork.Cancel();
            networkDebounce.Change(350, Timeout.Infinite);
        }
    }

    private void RebindAfterNetworkChange()
    {
        lock (gate)
        {
            if (IsRetired || !scopeWork.IsCancellationRequested) return;
            recoveryResponder?.Dispose();
            recoveryResponder = null;
            scopeWork.Dispose();
            scopeWork = new();
            scanTask = null;
            jobs.Clear();
            // The last checked result is directional evidence, but not for the new scope.
            routeEvidence.Clear();
            ReconcileListeners();
            StartRecovery();
        }
        NetworkChanged?.Invoke();
    }

    private void RetireRecovery()
    {
        if (networkDebounce is not null)
        {
            NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            networkDebounce.Dispose();
            networkDebounce = null;
        }
        recoveryResponder?.Dispose();
        recoveryResponder = null;
        scopeWork.Cancel();
        scopeWork.Dispose();
        jobs.Clear();
        routeEvidence.Clear();
    }

    private void BindRecoveryResponder()
    {
        if (IsRetired) return;
        var lan = listeners.Keys.Where(e => e.Mode == PairingMode.Lan).ToArray();
        var localPins = admissions.Values.Select(a => a.Enrollment.LocalPin).Distinct(StringComparer.Ordinal).ToArray();
        if (lan.Length == 0 || localPins.Length != 1 || recoveryResponder is not null) return;
        try
        {
            var socket = recoveryResponder = PairingDiscovery.OpenDiscoveryListener(PairingDiscovery.RecoveryUdpPort);
            var ct = scopeWork.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    await PairingDiscovery.AdvertiseAsync("Clover", lan.Select(e => e.Scope).ToArray(), socket,
                        ct, fingerprint: localPins[0], lanLive: Live, recovery: true).ConfigureAwait(false);
                }
                catch (Exception e) when (Expected(e)) { /* Discovery and overview fail independently. */ }
                finally
                {
                    lock (gate)
                    {
                        if (ReferenceEquals(recoveryResponder, socket)) recoveryResponder = null;
                        socket.Dispose();
                    }
                }

                bool Live(PairingLanScope scope, IPAddress address)
                {
                    lock (gate)
                    {
                        if (IsRetired || ct.IsCancellationRequested || !ReferenceEquals(recoveryResponder, socket)) return false;
                        var endpoint = lan.FirstOrDefault(e => e.Scope == scope);
                        return endpoint is not null && listeners.TryGetValue(endpoint, out var listener) && listener.IsListening &&
                            Isolated(endpoint) && InScope(endpoint, address, Current(PairingMode.Lan), strict: true);
                    }
                }
            });
        }
        catch (SocketException) { /* An occupied UDP port must not retire working TCP listeners. */ }
    }

    private Task QueueRecovery(PairedDevice peer, Enrollment enrollment, IReadOnlyList<DeviceRouteOffer> offers, bool scan,
        CancellationToken trigger = default)
    {
        lock (gate)
        {
            if (publishRoute is null || IsRetired || trigger.IsCancellationRequested || scopeWork.IsCancellationRequested ||
                !admissions.TryGetValue(peer.Fingerprint, out var admission) || admission.Enrollment != enrollment ||
                admission.Peer.NetworkId != peer.NetworkId) return Task.CompletedTask;
            bool created = false;
            if (!jobs.TryGetValue(peer.Fingerprint, out var job))
            {
                if (jobs.Count >= MaxJobs) return Task.CompletedTask;
                jobs.Add(peer.Fingerprint, job = new(enrollment));
                created = true;
            }
            if (job.Enrollment != enrollment) return Task.CompletedTask;
            foreach (var offer in offers.Where(o => o.Eligible))
                job.Add(new(offer));
            job.Scan |= scan;
            if (created)
            {
                var ct = scopeWork.Token;
                job.Task = Task.Run(() => RecoverAsync(peer, job, ct));
            }
            return job.Task;
        }
    }

    private async Task RecoverAsync(PairedDevice peer, RecoveryJob job, CancellationToken scope)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(scope);
        budget.CancelAfter(TimeSpan.FromSeconds(14));
        var ct = budget.Token;

        bool scanned = false;
        bool slotted = false;
        try
        {
            RoutesChanged?.Invoke(peer);
            await recoverySlots.WaitAsync(ct).ConfigureAwait(false);
            slotted = true;
            using var identity = WithEnrollment(peer, (cert, enrolled) => enrolled == job.Enrollment
                ? new X509Certificate2(cert) : throw Rejected());
            while (true)
            {
                RecoveryCandidate[] offers;
                Task<IReadOnlyList<NearbyDevice>>? discovery;
                lock (gate)
                {
                    ct.ThrowIfCancellationRequested();
                    if (IsRetired) return;
                    offers = job.Pending.ToArray();
                    job.Pending.Clear();
                    discovery = !scanned && job.Scan ? ScanAsync(scope) : null;
                    if (discovery is not null) scanned = true;
                    if (offers.Length == 0 && discovery is null)
                    {
                        RemoveJob();
                        return;
                    }
                }
                if (discovery is not null)
                {
                    var found = await discovery.WaitAsync(ct).ConfigureAwait(false);
                    lock (gate)
                        foreach (var candidate in FromDiscovery(found)) job.Add(candidate);
                }
                await Task.WhenAll(offers.GroupBy(candidate => candidate.Offer.Mode).Select(VerifyModeAsync)).ConfigureAwait(false);
            }

            async Task VerifyModeAsync(IEnumerable<RecoveryCandidate> candidates)
            {
                foreach (var (offer, source) in candidates)
                {
                    ct.ThrowIfCancellationRequested();
                    var route = new ConnectionRoute(offer.Mode, offer.Address.ToString(), DeviceOverviewWire.Port) { OverviewOnly = true };
                    if (!RecoveredRoutes.Valid(route)) continue;
                    try
                    {
                        if (listRoutes(peer).Routes.Any(r => r.Mode == route.Mode && r.Host == route.Host) &&
                            IsVerified(peer, route)) continue;
                        var (reply, requireScope) = await FetchRouteAsync(peer, job.Enrollment, route, identity, ct,
                            requireStored: false, source).ConfigureAwait(false);
                        if (reply.Status == DeviceOverviewStatus.SharingOff) continue;
                        WithEnrollment(peer, (_, active) =>
                        {
                            if (active != job.Enrollment) throw Rejected();
                            lock (gate)
                            {
                                if (IsRetired || ct.IsCancellationRequested || !jobs.TryGetValue(peer.Fingerprint, out var current) ||
                                    !ReferenceEquals(current, job)) throw Rejected();
                                RequirePublication();
                                publishRoute!(peer, identity, active.Generation, route, ct, RequirePublication);
                            }
                            return true;

                            void RequirePublication()
                            {
                                requireScope();
                                if (IsRetired) throw Rejected();
                            }
                        });
                        Observe(peer, route, RouteEvidence.Verified, ct);
                        lock (gate)
                            foreach (var next in reply.Offers ?? [])
                                if (next != offer) job.Add(new(next));
                    }
                    catch (Exception e) when (Expected(e)) { /* This hint alone failed; it cannot change trust or other routes. */ }
                }
            }
        }
        catch (Exception e) when (Expected(e)) { /* Foreground retirement, timeout or stale enrollment. */ }
        finally
        {
            if (slotted) recoverySlots.Release();
            lock (gate) RemoveJob();
            if (!scope.IsCancellationRequested) RoutesChanged?.Invoke(peer);
        }

        void RemoveJob()
        {
            if (jobs.TryGetValue(peer.Fingerprint, out var active) && ReferenceEquals(active, job)) jobs.Remove(peer.Fingerprint);
        }

        IEnumerable<RecoveryCandidate> FromDiscovery(IReadOnlyList<NearbyDevice> found) => found
            .Where(item => item.Fingerprint == peer.Fingerprint && item.DiscoveryScope.HasValue)
            .Select(item => new RecoveryCandidate(new(PairingMode.Lan, item.Address), item.DiscoveryScope));
    }

    private bool IsVerified(PairedDevice peer, ConnectionRoute route)
    {
        lock (gate) return routeEvidence.TryGetValue(peer.Fingerprint, out var items) &&
            items.GetValueOrDefault((route.Mode, route.Host)) == RouteEvidence.Verified;
    }

    // One shared bounded round per network scope; late peers share that round instead of each broadcasting.
    private Task<IReadOnlyList<NearbyDevice>> ScanAsync(CancellationToken ct)
    {
        long now = Environment.TickCount64;
        if (scanTask is not null && (!scanTask.IsCompleted || now - scanStarted < 1800)) return scanTask;
        scanStarted = now;
        var bindings = Current(PairingMode.Lan).Where(e => e.Scope.Broadcast is not null).Take(MaxListeners).ToArray();
        var known = admissions.Keys.ToHashSet(StringComparer.Ordinal);
        IReadOnlyList<NearbyDevice>? fixtureHints = null;
        if (fixtureNetwork is not null) ReadTestDiscoveryHints(ref fixtureHints);
        if (fixtureHints is not null) return scanTask = Task.FromResult(fixtureHints);
        return scanTask = PairingDiscovery.FindAsync(bindings.Select(e => e.Scope).ToArray(), s => s.Broadcast,
            PairingDiscovery.RecoveryUdpPort, TimeSpan.FromMilliseconds(900), ct, peerMode: true, acceptRecovery: (scope, peerAddress, pin) =>
            {
                if (!known.Contains(pin) || !new DeviceRouteOffer(PairingMode.Lan, peerAddress).Eligible || ct.IsCancellationRequested)
                    return false;
                var endpoint = bindings.FirstOrDefault(e => e.Scope == scope);
                return endpoint is not null && InScope(endpoint, peerAddress, Current(PairingMode.Lan), strict: true);
            }, sendRecovery: (scope, target) =>
                Current(PairingMode.Lan).Any(e => e.Scope == scope) && network.UsesExactRoute(scope, target));
    }

    static partial void ReadTestDiscoveryHints(ref IReadOnlyList<NearbyDevice>? hints);
}
