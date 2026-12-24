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

    private const int MaxBackgroundPeers = 16, MaxJobs = 24, MaxCandidates = 8;
    private const int RecoveryConcurrency = 2, RecoveryBudgetMs = 14_000;
    // Allow a full queue to drain (including one wave of scheduling slack),
    // but do not leave obsolete waiters alive indefinitely under enrollment churn.
    private const int RecoveryQueueMs = ((MaxJobs - 1) / RecoveryConcurrency + 1) * RecoveryBudgetMs;
    private readonly Dictionary<string, RecoveryJob> jobs = new(StringComparer.Ordinal);
    private sealed record RouteObservation(RouteEvidence Evidence, long At);
    private readonly Dictionary<string, Dictionary<(PairingMode, string), RouteObservation>> routeEvidence = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim recoverySlots = new(RecoveryConcurrency, RecoveryConcurrency);
    private CancellationTokenSource scopeWork = new();
    private Timer? networkDebounce;
    private WindowsPairingIngress.RouteWatch? routeWatch;
    private int[] activeInterfaces = [];
    private Socket? recoveryResponder;

    private Task<IReadOnlyList<NearbyDevice>>? scanTask;
    private IReadOnlySet<string> scanPeers = new HashSet<string>();
    private long scanStarted;
    private const int ScanReuseMs = 1_800;
    private static readonly int[] RecoveryDelaysMs = [2_000, 4_000, 8_000, 16_000, 30_000, 60_000];
    private Timer? backgroundRecovery;
    private Task backgroundRound = Task.CompletedTask;
    private int retryStep;
    private string? lastBackgroundPeer;

    public event Action<PairedDevice>? RoutesChanged;
    public event Action<PairedDevice, ConnectionRoute>? RouteRecovered;
    public event Action? NetworkChanged;

    public RouteHealth Health(PairedDevice peer)
    {
        lock (gate)
        {
            if (IsRetired || scopeWork.IsCancellationRequested) return RouteHealth.Empty;
            var pin = peer.Fingerprint;
            var check = healthChecks.GetValueOrDefault(pin);
            return new(jobs.ContainsKey(pin), routeEvidence.TryGetValue(pin, out var observed)
                ? observed.ToDictionary(item => item.Key, item => item.Value.Evidence) : [], check?.Checking,
                check is { Misses: > 0, Checking: null } ? (int)Math.Clamp(check.Due - RecoveryClock(), 0, int.MaxValue) : null,
                check?.Preferred);
        }
    }

    private void Observe(PairedDevice peer, Enrollment enrollment, ConnectionRoute route, RouteEvidence evidence, CancellationToken ct,
        Action? requireScope = null, RecoveryJob? recovery = null)
    {
        bool notify = WithEnrollment(peer, (persisted, active) =>
        {
            if (active != enrollment || (recovery is null && !listRoutes(peer).Routes.Contains(route))) return false;
            if (recovery is not null && state.ReadIpPreferences(persisted, peer.Fingerprint, peer.NetworkId, active.Generation)
                .Suppressed.Contains(route.Host)) return false;
            lock (gate)
            {
                var pin = peer.Fingerprint;
                if (IsRetired || ct.IsCancellationRequested || scopeWork.IsCancellationRequested ||
                    recovery is not null && (!ReferenceEquals(jobs.GetValueOrDefault(pin), recovery) ||
                    admissions.GetValueOrDefault(pin)?.Enrollment != recovery.Enrollment)) return false;
                requireScope?.Invoke();
                SetObservation(peer, route, evidence);
                if (healthChecks.TryGetValue(pin, out var check) && check.Enrollment == active)
                {
                    if (evidence == RouteEvidence.Verified) MarkOutbound(check, pin, route, path: null);
                    else if (evidence is RouteEvidence.Unavailable or RouteEvidence.Rejected)
                    {
                        check.Misses = Math.Max(1, check.Misses);
                        check.Due = Math.Min(check.Due, RecoveryClock() + 1_000);
                    }
                    ArmHealth();
                }
                return true;
            }
        });
        if (!notify) return;
        RoutesChanged?.Invoke(peer);
        if (recovery is not null) RouteRecovered?.Invoke(peer, route);
    }

    private void SetObservation(PairedDevice peer, ConnectionRoute route, RouteEvidence evidence)
    {
        if (!routeEvidence.TryGetValue(peer.Fingerprint, out var observed)) routeEvidence.Add(peer.Fingerprint, observed = []);
        if (observed.Count >= 16 && !observed.ContainsKey((route.Mode, route.Host))) observed.Remove(observed.Keys.First());
        observed[(route.Mode, route.Host)] = new(evidence, RecoveryClock());
    }

    private bool IsSavedHealthManaged(PairedDevice peer)
    {
        lock (gate) return healthChecks.ContainsKey(peer.Fingerprint);
    }

    // Called under gate only. Neither a selected peer nor a saved route is needed to serve.
    private void StartRecovery()
    {
        if (IsRetired || publishRoute is null || scopeWork.IsCancellationRequested) return;
        if (admissions.Count == 0)
        {
            backgroundRecovery?.Change(Timeout.Infinite, Timeout.Infinite);
            return;
        }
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
        Volatile.Write(ref activeInterfaces, Current(PairingMode.Lan)
            .Select(e => e.Scope.InterfaceIndex).Distinct().ToArray());
        BindRecoveryResponder();
        backgroundRecovery ??= new(_ => MaintainBackgroundRecovery());
        retryStep = 0;
        QueueKnownPeerRecovery();
    }

    private void MaintainBackgroundRecovery()
    {
        lock (gate)
        {
            if (IsRetired || admissions.Count == 0 || scopeWork.IsCancellationRequested) return;
            if (!backgroundRound.IsCompleted)
            {
                backgroundRecovery!.Change(RecoveryDelaysMs[0], Timeout.Infinite);
                return;
            }
            QueueKnownPeerRecovery();
        }
    }

    // One-shot scheduling is independent of the tray's slower enrollment refresh.
    // Only one background batch runs at a time; steady-state discovery remains bounded.
    private void QueueKnownPeerRecovery()
    {
        var pins = admissions.Keys.Order(StringComparer.Ordinal).ToArray();
        int start = lastBackgroundPeer is null ? 0 : Array.FindIndex(pins,
            pin => StringComparer.Ordinal.Compare(pin, lastBackgroundPeer) > 0);
        if (start < 0) start = 0;
        var batch = new List<Task>();
        foreach (var pin in pins.Skip(start).Take(MaxBackgroundPeers))
        {
            if (jobs.Count >= MaxJobs && !jobs.ContainsKey(pin)) break;
            var admission = admissions[pin];
            batch.Add(QueueRecovery(admission.Peer, admission.Enrollment, [], scan: true));
            lastBackgroundPeer = pin;
        }
        backgroundRound = Task.WhenAll(batch);
        if (batch.Count == 0)
        {
            backgroundRecovery!.Change(RecoveryDelaysMs[0], Timeout.Infinite);
            return;
        }
        backgroundRecovery!.Change(RecoveryDelaysMs[retryStep], Timeout.Infinite);
        if (retryStep < RecoveryDelaysMs.Length - 1) retryStep++;
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs args) => ScheduleRebind();
    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs args) => ScheduleRebind();

    private void ScheduleRebind()
    {
        lock (gate)
        {
            if (IsRetired || networkDebounce is null || scopeWork.IsCancellationRequested) return;
            // Coalesce the rest of this burst without moving the first rebind deadline.
            scopeWork.Cancel();
            healthTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            backgroundRecovery?.Change(Timeout.Infinite, Timeout.Infinite);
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
            backgroundRound = Task.CompletedTask;
            jobs.Clear();
            // The last checked result is directional evidence, but not for the new scope.
            routeEvidence.Clear();
            healthChecks.Clear();
            ReconcileListeners();
            StartRecovery();
            ReconcileHealth();
        }
        NetworkChanged?.Invoke();
    }

    private void RetireRecovery()
    {
        backgroundRecovery?.Dispose();
        backgroundRecovery = null;
        healthTimer?.Dispose();
        healthTimer = null;
        healthChecks.Clear();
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
            int port = PairingDiscovery.RecoveryUdpPort;
            if (fixtureNetwork is not null) ReadTestRecoveryPort(ref port);
            var socket = recoveryResponder = PairingDiscovery.OpenDiscoveryListener(port);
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
                // Register in admission order, not whichever worker reaches the semaphore first.
                var slot = recoverySlots.WaitAsync(RecoveryQueueMs, ct);
                job.Task = Task.Run(() => RecoverAsync(peer, job, slot, ct));
            }
            return job.Task;
        }
    }

    private async Task RecoverAsync(PairedDevice peer, RecoveryJob job, Task<bool> slot, CancellationToken scope)
    {
        bool scanned = false;
        bool slotted = false;
        try
        {
            try { RoutesChanged?.Invoke(peer); }
            finally { slotted = await slot.ConfigureAwait(false); }
            if (!slotted) return;
            // Waiting behind a slow peer must not consume any of this peer's probe budget.
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(scope);
            budget.CancelAfter(RecoveryBudgetMs);
            var ct = budget.Token;
            ct.ThrowIfCancellationRequested();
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
                    discovery = !scanned && job.Scan ? ScanAsync(peer.Fingerprint, job, scope, ct) : null;
                    if (discovery is not null) scanned = true;
                    if (offers.Length == 0 && discovery is null)
                    {
                        RemoveJob();
                        return;
                    }
                }
                if (discovery is not null)
                {
                    var found = await discovery.ConfigureAwait(false);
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
                            (IsSavedHealthManaged(peer) || IsVerified(peer, route, fresh: source.HasValue))) continue;
                        var (reply, requireScope) = await FetchRouteAsync(peer, job.Enrollment, route, identity, ct,
                            requireStored: false, source).ConfigureAwait(false);
                        if (reply.Status == DeviceOverviewStatus.SharingOff) continue;
                        WithEnrollment(peer, (persisted, active) =>
                        {
                            if (active != job.Enrollment) throw Rejected();
                            state.ReadIpPreferences(persisted, peer.Fingerprint, peer.NetworkId, active.Generation).RequireAutomatic(route.Host);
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
                        Observe(peer, job.Enrollment, route, RouteEvidence.Verified, ct, requireScope, job);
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

    private bool IsVerified(PairedDevice peer, ConnectionRoute route, bool fresh = false)
    {
        // Old evidence must not indefinitely suppress a new pinned LAN probe.
        lock (gate) return routeEvidence.TryGetValue(peer.Fingerprint, out var items) &&
            items.GetValueOrDefault((route.Mode, route.Host)) is { Evidence: RouteEvidence.Verified } proof &&
            (!fresh || RecoveryClock() - proof.At < 60_000);
    }

    private long RecoveryClock()
    {
        long now = Environment.TickCount64;
        if (fixtureNetwork is not null) ReadTestRecoveryClock(ref now);
        return now;
    }

    // Share one round per scope. A late job outside the current cohort waits for
    // the next round instead of silently missing a reply the scanner filtered out.
    private async Task<IReadOnlyList<NearbyDevice>> ScanAsync(string pin, RecoveryJob job, CancellationToken scope, CancellationToken ct)
    {
        while (true)
        {
            Task<IReadOnlyList<NearbyDevice>> round;
            bool covered;
            int wait;
            lock (gate)
            {
                ct.ThrowIfCancellationRequested();
                if (IsRetired || jobs.GetValueOrDefault(pin) != job) throw Rejected();
                long now = RecoveryClock(), remaining = ScanReuseMs - (now - scanStarted);
                if (scanTask is null || scanTask.IsCompleted && remaining <= 0)
                {
                    scanStarted = now;
                    scanPeers = jobs.Where(item => item.Value.Scan).Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
                    scanTask = StartScan(scope, scanPeers);
                }
                round = scanTask;
                covered = scanPeers.Contains(pin);
                wait = round.IsCompleted && remaining > 0 ? (int)remaining : 0;
            }
            if (covered) return await round.WaitAsync(ct).ConfigureAwait(false);
            if (wait > 0) await Task.Delay(wait, ct).ConfigureAwait(false);
            else await round.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private Task<IReadOnlyList<NearbyDevice>> StartScan(CancellationToken ct, IReadOnlySet<string> known)
    {
        var bindings = Current(PairingMode.Lan).Where(e => e.Scope.Broadcast is not null).Take(MaxListeners).ToArray();
        IReadOnlyList<NearbyDevice>? fixtureHints = null;
        if (fixtureNetwork is not null) ReadTestDiscoveryHints(known, ref fixtureHints);
        if (fixtureHints is not null) return Task.FromResult(fixtureHints);
        return PairingDiscovery.FindAsync(bindings.Select(e => e.Scope).ToArray(), s => s.Broadcast,
            PairingDiscovery.RecoveryUdpPort, TimeSpan.FromMilliseconds(900), ct, peerMode: true, acceptRecovery: (scope, peerAddress, pin) =>
            {
                if (!known.Contains(pin) || !new DeviceRouteOffer(PairingMode.Lan, peerAddress).Eligible || ct.IsCancellationRequested)
                    return false;
                var endpoint = bindings.FirstOrDefault(e => e.Scope == scope);
                return endpoint is not null && InScope(endpoint, peerAddress, Current(PairingMode.Lan), strict: true);
            }, sendRecovery: (scope, target) =>
                Current(PairingMode.Lan).Any(e => e.Scope == scope) && network.UsesExactRoute(scope, target));
    }

    static partial void ReadTestDiscoveryHints(IReadOnlySet<string> known, ref IReadOnlyList<NearbyDevice>? hints);
    static partial void ReadTestRecoveryClock(ref long now);
    static partial void ReadTestRecoveryPort(ref int port);
}
