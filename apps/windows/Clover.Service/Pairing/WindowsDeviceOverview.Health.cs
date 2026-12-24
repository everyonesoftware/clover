using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace Clover.Service.Pairing;

internal sealed partial class WindowsDeviceOverview
{
    private sealed record HealthPath(ConnectionRoute Route, PairingEndpoint Endpoint, IPAddress Remote);
    private sealed class RetiredHealthPathException : OperationCanceledException;
    private sealed class PeerCheck(Enrollment enrollment, long due)
    {
        internal readonly Enrollment Enrollment = enrollment;
        internal long Due = due;
        internal long OutboundAt;
        internal long InboundAt = long.MinValue;
        internal HealthPath? OutboundPath;
        internal ConnectionRoute? Preferred;
        internal ConnectionRoute? Checking;
        internal int Misses;
        internal bool Manual;
    }

    private const int VisibleHealthMs = 5_000, IdleHealthMs = 60_000, OutboundLimitMs = 110_000;
    private const int MaxHealthWorkers = 4;
    private static readonly int[] LostHealthMs = [1_000, 2_000, 5_000, 10_000];
    private readonly Dictionary<string, PeerCheck> healthChecks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task> runningHealth = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> readingOverviews = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> visibleHealth = new(StringComparer.Ordinal);
    private Timer? healthTimer;

    internal void EnableHealth()
    {
        lock (gate)
        {
            if (IsRetired) return;
            healthTimer ??= new(_ => RunHealth());
            ReconcileHealth();
        }
    }

    // gate held. Enrollment/scope changes replace checks, not their in-flight workers.
    private void ReconcileHealth()
    {
        if (healthTimer is null || IsRetired || scopeWork.IsCancellationRequested) return;
        foreach (var pin in healthChecks.Keys.ToArray())
            if (admissions.GetValueOrDefault(pin)?.Enrollment != healthChecks[pin].Enrollment) healthChecks.Remove(pin);
        long now = RecoveryClock();
        foreach (var (pin, admission) in admissions)
            healthChecks.TryAdd(pin, new(admission.Enrollment, now + Random.Shared.Next(100, 1_000)));
        ArmHealth();
    }

    internal void ChangeHealthVisibility(PairedDevice peer, bool visible)
    {
        lock (gate)
        {
            if (IsRetired) return;
            var pin = peer.Fingerprint;
            int count = visibleHealth.GetValueOrDefault(pin) + (visible ? 1 : -1);
            if (count <= 0) visibleHealth.Remove(pin);
            else visibleHealth[pin] = count;
            if (healthChecks.TryGetValue(pin, out var check) && !check.Manual)
            {
                long now = RecoveryClock();
                if (visible && count == 1) check.Due = Math.Min(check.Due, now + VisibleHealthMs);
                if (!visible && count == 0 && check.Misses == 0 && check.Preferred is not null)
                    check.Due = Math.Max(check.Due, check.OutboundAt + HealthyDelay(pin));
            }
            ArmHealth();
        }
    }

    public void RetryRoutes(PairedDevice peer)
    {
        lock (gate)
        {
            if (IsRetired || scopeWork.IsCancellationRequested || !healthChecks.TryGetValue(peer.Fingerprint, out var check) ||
                runningHealth.ContainsKey(peer.Fingerprint)) return;
            check.Manual = true;
            check.Due = RecoveryClock();
            ArmHealth();
        }
    }

    private int HealthyDelay(string pin) => visibleHealth.ContainsKey(pin) ? VisibleHealthMs : IdleHealthMs + Random.Shared.Next(-6_000, 6_001);

    private void ArmHealth()
    {
        if (healthTimer is null || IsRetired || scopeWork.IsCancellationRequested || HealthSlotsUsed >= MaxHealthWorkers) return;
        long due = healthChecks.Where(x => !HealthBusy(x.Key))
            .Select(x => x.Value.Due).DefaultIfEmpty(long.MaxValue).Min();
        healthTimer.Change(due == long.MaxValue ? Timeout.Infinite : (int)Math.Clamp(due - RecoveryClock(), 0, int.MaxValue), Timeout.Infinite);
    }

    private void RunHealth()
    {
        lock (gate)
        {
            if (IsRetired || scopeWork.IsCancellationRequested) return;
            long now = RecoveryClock();
            var ct = scopeWork.Token;
            foreach (var (pin, check) in healthChecks.OrderBy(x => x.Value.Due))
            {
                if (HealthSlotsUsed >= MaxHealthWorkers || check.Due > now) break;
                if (HealthBusy(pin)) continue;
                var peer = admissions[pin].Peer;
                runningHealth.Add(pin, Task.Run(() => CheckPeerAsync(peer, check, ct)));
            }
            ArmHealth();
        }
    }

    private async Task CheckPeerAsync(PairedDevice peer, PeerCheck check, CancellationToken scope)
    {
        var pin = peer.Fingerprint;
        bool attempted = false;
        bool recovered = false, scan = false;
        ConnectionRoute? succeeded = null;
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(scope);
            budget.CancelAfter(TimeSpan.FromSeconds(9));
            var ct = budget.Token;
            var (certificate, routes) = WithEnrollment(peer, (identity, enrollment) => enrollment == check.Enrollment
                ? (new X509Certificate2(identity), listRoutes(peer).Routes.Where(r => r.Mode == PairingMode.Lan).DistinctBy(r => r.Host).ToArray())
                : throw Rejected());
            using var identity = certificate;
            var failures = new List<(HealthPath Path, RouteEvidence Evidence)>();
            foreach (var route in routes.OrderByDescending(r => r == check.Preferred).ThenByDescending(r => r.OverviewOnly))
            {
                var candidates = Current(route.Mode);
                if (!attempted && MayDefer(route, candidates)) return;
                lock (gate)
                {
                    RequireCheck();
                    check.Checking = route;
                    attempted = true;
                }
                RoutesChanged?.Invoke(peer);
                HealthPath? attemptedPath = null;
                try
                {
                    ct.ThrowIfCancellationRequested();
                    var target = route;
                    if (fixtureNetwork is not null) TranslateTestDestination(route, ref target);
                    using var socket = await ConnectAsync(target, candidates, ct, strict: true, pathSelected: (address, localScope) =>
                    {
                        var endpoint = candidates.First(e => e.Scope == localScope);
                        attemptedPath = new(route, endpoint, address);
                    }, allowConnect: () => WithEnrollment(peer, (_, enrollment) =>
                    {
                        if (enrollment != check.Enrollment || !listRoutes(peer).Routes.Contains(route)) throw new RetiredHealthPathException();
                        return true;
                    })).ConfigureAwait(false);
                    if (socket.Client.LocalEndPoint is not IPEndPoint local || socket.Client.RemoteEndPoint is not IPEndPoint remote ||
                        remote.Port != DeviceOverviewWire.Port) throw Rejected();
                    if (attemptedPath is not { } path || !path.Endpoint.Scope.Address.Equals(local.Address) || !path.Remote.Equals(remote.Address))
                        throw Rejected();
                    RequirePath();
                    try
                    {
                        await DeviceOverviewTls.ProbeAsync(socket, identity, pin, peer.NetworkId, RequirePath, ct).ConfigureAwait(false);
                    }
                    catch (Exception e) when (Expected(e) && !scope.IsCancellationRequested)
                    {
                        // A mid-flight local route retirement is not a peer failure.
                        RequireExactScope();
                        throw;
                    }
                    WithEnrollment(peer, (_, enrollment) =>
                    {
                        var saved = listRoutes(peer).Routes;
                        if (enrollment != check.Enrollment || !saved.Contains(route)) throw Rejected();
                        lock (gate)
                        {
                            RequireCheck();
                            RequireExactScope();
                            ct.ThrowIfCancellationRequested();
                            recovered = PreviousEvidence(pin, route) != RouteEvidence.Verified;
                            foreach (var (failed, evidence) in failures)
                                if (saved.Contains(failed.Route) && PathLive(failed)) SetObservation(peer, failed.Route, evidence);
                            SetObservation(peer, route, RouteEvidence.Verified);
                            MarkOutbound(check, pin, route, path);
                            succeeded = route;
                        }
                        return true;
                    });
                    return;

                    void RequireExactScope()
                    {
                        if (!PathLive(path)) throw new RetiredHealthPathException();
                    }
                    void RequirePath()
                    {
                        ct.ThrowIfCancellationRequested();
                        WithEnrollment(peer, (_, enrollment) =>
                        {
                            if (enrollment != check.Enrollment || !listRoutes(peer).Routes.Contains(route)) throw Rejected();
                            lock (gate) { RequireCheck(); RequireExactScope(); }
                            return true;
                        });
                    }
                }
                catch (Exception e) when (Expected(e) && !scope.IsCancellationRequested)
                {
                    // A failed connect may not return a socket. Attribute a failure only to the
                    // exact path selected for that attempt, not to another live binding.
                    if (e is RetiredHealthPathException || attemptedPath is not { } path || !PathLive(path)) continue;
                    bool transport = e is ConnectionUnavailableException or OperationCanceledException;
                    failures.Add((path, transport ? RouteEvidence.Unavailable : RouteEvidence.Rejected));
                    if (!transport || ct.IsCancellationRequested) break;
                }
            }
            WithEnrollment(peer, (_, enrollment) =>
            {
                if (enrollment != check.Enrollment) throw Rejected();
                var saved = listRoutes(peer).Routes;
                lock (gate)
                {
                    RequireCheck();
                    var now = RecoveryClock();
                    var liveFailures = failures.Where(x => saved.Contains(x.Path.Route) && PathLive(x.Path)).ToArray();
                    if (liveFailures.Length == 0 && routes.Length > 0)
                    {
                        check.Due = now + HealthyDelay(pin);
                        scan = check.Manual;
                        return true;
                    }
                    check.Misses++;
                    bool confirm = check.Misses == 1 && liveFailures.Length > 0 && liveFailures.All(x => x.Evidence == RouteEvidence.Unavailable) &&
                        liveFailures.Any(x => PreviousEvidence(pin, x.Path.Route) == RouteEvidence.Verified);
                    if (!confirm)
                        foreach (var (failed, evidence) in liveFailures) SetObservation(peer, failed.Route, evidence);
                    scan = check.Manual || !confirm && (check.Misses <= 2 && liveFailures.All(x => x.Evidence == RouteEvidence.Unavailable));
                    if (routes.Length == 0 || !visibleHealth.ContainsKey(pin) && check.Misses > 6)
                        check.Due = now + IdleHealthMs + Random.Shared.Next(-6_000, 6_001);
                    else if (confirm) check.Due = now + 250;
                    else
                    {
                        int delay = LostHealthMs[Math.Clamp(check.Misses - (check.Preferred is null ? 1 : 2), 0, LostHealthMs.Length - 1)];
                        check.Due = now + delay + Random.Shared.Next(-delay / 10, delay / 10 + 1);
                    }
                }
                return true;
            });
        }
        catch (Exception e) when (Expected(e))
        {
            lock (gate)
                if (!IsRetired && !scope.IsCancellationRequested && healthChecks.GetValueOrDefault(pin) == check)
                    check.Due = RecoveryClock() + IdleHealthMs;
        }
        finally
        {
            bool notify;
            lock (gate)
            {
                runningHealth.Remove(pin);
                notify = !IsRetired && !scope.IsCancellationRequested && healthChecks.GetValueOrDefault(pin) == check;
                if (notify) { check.Checking = null; check.Manual = false; }
                ArmHealth();
            }
            if (notify)
            {
                if (scan) _ = QueueRecovery(peer, check.Enrollment, [], scan: true, trigger: scope);
                RoutesChanged?.Invoke(peer);
                if (recovered && succeeded is not null) RouteRecovered?.Invoke(peer, succeeded);
            }
        }

        void RequireCheck()
        {
            scope.ThrowIfCancellationRequested();
            if (IsRetired || healthChecks.GetValueOrDefault(pin) != check) throw Rejected();
        }

        bool PathLive(HealthPath path) => InScope(path.Endpoint, path.Remote, Current(path.Route.Mode), strict: true);

        bool MayDefer(ConnectionRoute route, IReadOnlyList<PairingEndpoint> candidates)
        {
            lock (gate)
            {
                RequireCheck();
                if (visibleHealth.ContainsKey(pin) || check.Manual || check.Misses != 0 || check.OutboundPath is not { } path || route != path.Route ||
                    PreviousEvidence(pin, route) != RouteEvidence.Verified || check.InboundAt <= check.OutboundAt ||
                    !path.Remote.ToString().Equals(route.Host, StringComparison.Ordinal)) return false;
                long now = RecoveryClock(), latest = check.OutboundAt + OutboundLimitMs;
                long due = Math.Min(latest, check.InboundAt + IdleHealthMs);
                if (now >= due) return false;
                var exact = candidates.Where(e => InScope(e, path.Remote, candidates, strict: true)).Take(2).ToArray();
                if (exact.Length != 1 || !PairingNetwork.SameEndpoint(exact[0], path.Endpoint)) return false;
                check.Due = due;
                return true;
            }
        }
    }

    private RouteEvidence PreviousEvidence(string pin, ConnectionRoute route) =>
        routeEvidence.GetValueOrDefault(pin)?.GetValueOrDefault((route.Mode, route.Host))?.Evidence ?? RouteEvidence.NeverVerified;

    private void MarkOutbound(PeerCheck check, string pin, ConnectionRoute route, HealthPath? path)
    {
        check.OutboundAt = RecoveryClock();
        check.OutboundPath = path;
        check.InboundAt = long.MinValue;
        check.Preferred = route;
        check.Misses = 0;
        check.Due = check.OutboundAt + HealthyDelay(pin);
    }

    // Record the receipt independently. Do not read saved routes, promote a path,
    // clear a local failure, or use an incoming TCP connection as outbound proof.
    private void NoteHealthReceipt(Admission admission, PairingEndpoint endpoint, IPAddress remote)
    {
        if (healthChecks.TryGetValue(admission.Peer.Fingerprint, out var check) && check.Enrollment == admission.Enrollment &&
            check.OutboundPath is { } proven && proven.Remote.Equals(remote) && PairingNetwork.SameEndpoint(proven.Endpoint, endpoint))
            check.InboundAt = RecoveryClock();
    }

    private IDisposable TrackOverview(PairedDevice peer)
    {
        lock (gate) readingOverviews[peer.Fingerprint] = readingOverviews.GetValueOrDefault(peer.Fingerprint) + 1;
        return new OverviewReadLease(() =>
        {
            lock (gate)
            {
                int remaining = readingOverviews[peer.Fingerprint] - 1;
                if (remaining == 0) readingOverviews.Remove(peer.Fingerprint);
                else readingOverviews[peer.Fingerprint] = remaining;
                ArmHealth();
            }
        });
    }

    private sealed class OverviewReadLease(Action release) : IDisposable
    {
        public void Dispose() => release();
    }
}
