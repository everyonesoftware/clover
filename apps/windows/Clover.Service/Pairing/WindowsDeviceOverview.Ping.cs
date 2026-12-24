using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace Clover.Service.Pairing;

internal sealed partial class WindowsDeviceOverview
{
    private string? manualPingPeer;
    private int HealthSlotsUsed => runningHealth.Count + (manualPingPeer is null ? 0 : 1);
    private bool HealthBusy(string pin) => manualPingPeer == pin || runningHealth.ContainsKey(pin) || readingOverviews.ContainsKey(pin);

    public Task<PeerPingResult> PingAsync(PairedDevice peer, Action<TimeSpan?> sample, CancellationToken ct,
        Action<ConnectionRoute>? routeSelected = null) => Task.Run(() => PingSavedLanAsync(peer, sample, ct, routeSelected));

    private async Task<PeerPingResult> PingSavedLanAsync(PairedDevice peer, Action<TimeSpan?> sample, CancellationToken cancellation,
        Action<ConnectionRoute>? routeSelected)
    {
        var pin = peer.Fingerprint;
        using var request = LinkRequest(cancellation, out _);
        var ct = request.Token;
        Task? pending;
        lock (gate)
        {
            if (manualPingPeer is not null) return PeerPingResult.Busy;
            manualPingPeer = pin;
            pending = runningHealth.GetValueOrDefault(pin);
            if (pending is null && runningHealth.Count >= MaxHealthWorkers) pending = Task.WhenAny(runningHealth.Values);
            ArmHealth();
        }
        try
        {
            if (pending is not null) await pending.WaitAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var (certificate, enrollment, routes) = WithEnrollment(peer, (identity, active) =>
            {
                var saved = listRoutes(peer).Routes.Where(r => r.Mode == PairingMode.Lan).ToArray();
                return (new X509Certificate2(identity), active, saved);
            });
            using var identity = certificate;
            var candidates = Current(PairingMode.Lan);
            ConnectionRoute? preferred;
            lock (gate) preferred = healthChecks.GetValueOrDefault(pin)?.Preferred;
            HealthPath? selected = null;
            foreach (var route in routes.OrderByDescending(r => r == preferred).ThenByDescending(r => r.OverviewOnly))
            {
                if (!IPAddress.TryParse(route.Host, out var saved) || saved.AddressFamily != AddressFamily.InterNetwork ||
                    saved.ToString() != route.Host) continue;
                var target = route;
                if (fixtureNetwork is not null) TranslateTestDestination(route, ref target);
                var remote = IPAddress.Parse(target.Host);
                var endpoint = candidates.FirstOrDefault(e => InScope(e, remote, candidates, strict: true));
                if (endpoint is null) continue;
                selected = new(route, endpoint, remote);
                break;
            }
            if (selected is not { } path) return PeerPingResult.NoRoute;
            var destination = path.Route with { Host = path.Remote.ToString() };
            PairingEndpoint[] binding = [path.Endpoint];
            RequirePath();
            routeSelected?.Invoke(path.Route);

            for (int i = 0; i < PeerPingSampleCount; i++)
            {
                if (i != 0) await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                RequirePath();
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                budget.CancelAfter(TimeSpan.FromSeconds(2));
                TimeSpan? roundTrip;
                try
                {
                    using var socket = await ConnectAsync(destination, binding, budget.Token, strict: true,
                        allowConnect: () => { RequirePath(); return true; }).ConfigureAwait(false);
                    AfterTestPingConnect();
                    if (socket.Client.LocalEndPoint is not IPEndPoint local || !local.Address.Equals(path.Endpoint.Scope.Address) ||
                        socket.Client.RemoteEndPoint is not IPEndPoint remote || !remote.Address.Equals(path.Remote) ||
                        remote.Port != DeviceOverviewWire.Port) throw new RetiredHealthPathException();
                    RequirePath();
                    roundTrip = await DeviceOverviewTls.ProbeAsync(socket, identity, pin, peer.NetworkId, RequirePath, budget.Token)
                        .ConfigureAwait(false);
                }
                catch (HealthCompletionTimeoutException)
                {
                    RequirePath();
                    return PeerPingResult.CompletionTimedOut;
                }
                catch (Exception e) when (e is ConnectionUnavailableException || e is OperationCanceledException && budget.IsCancellationRequested && e is not RetiredHealthPathException)
                {
                    roundTrip = null;
                }
                catch (Exception e) when (Expected(e))
                {
                    RequirePath(); // Prefer a concurrent retirement over a peer rejection.
                    throw;
                }
                RequirePath(); // Even a timeout must not masquerade as loss after local scope retirement.
                sample(roundTrip);
            }
            return PeerPingResult.Complete;

            void RequirePath()
            {
                ct.ThrowIfCancellationRequested();
                WithEnrollment(peer, (_, active) =>
                {
                    if (active != enrollment) throw Rejected();
                    if (!listRoutes(peer).Routes.Contains(path.Route) || !InScope(path.Endpoint, path.Remote, Current(PairingMode.Lan), strict: true))
                        throw new RetiredHealthPathException();
                    lock (gate) if (IsRetired) throw new RetiredHealthPathException();
                    ct.ThrowIfCancellationRequested();
                    return true;
                });
            }
        }
        catch (Exception e) when (!cancellation.IsCancellationRequested && Expected(e))
        {
            return e is OperationCanceledException || ct.IsCancellationRequested ? PeerPingResult.ScopeChanged : PeerPingResult.Rejected;
        }
        finally
        {
            lock (gate)
            {
                manualPingPeer = null;
                ArmHealth();
            }
        }
    }

    private const int PeerPingSampleCount = 10;
    static partial void AfterTestPingConnect();
}
