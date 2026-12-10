using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Clover.Service.Pairing;

internal sealed partial class PairedLanService : IPairedLanDevices
{
    private readonly PairedLanStore store;
    private readonly PairingState pairing;
    private readonly Func<X509Certificate2> openIdentity;

    internal PairedLanService(string directory, PairingState pairing, Func<X509Certificate2> openIdentity)
    {
        store = new(directory);
        this.pairing = pairing;
        this.openIdentity = openIdentity;
    }
    private readonly object foregroundGate = new();
    private ForegroundChecks? foreground;
    private PublishedDevices devices = new([], null);
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(3);
    internal sealed record VerifiedPath(PairingEndpoint Endpoint, IPAddress Address, long At);
    internal sealed class ForegroundChecks(IntroducedPairingHandlers? handlers, BackgroundPairingApproval? background = null)
    {
        // A worker can finish after retirement, but only this session owns its evidence.
        internal CancellationTokenSource Life { get; } = new();
        internal IntroducedPairingHandlers? Handlers { get; } = handlers;
        internal BackgroundPairingApproval? BackgroundApproval { get; } = background;
        internal ConcurrentDictionary<string, VerifiedPath> Verified { get; } = new(StringComparer.Ordinal);
    }
    private sealed record PublishedDevices(PairedLanDevice[] Rows, ForegroundChecks? Foreground);
    private sealed record Listener(PairingDiscovery.PairingTcpListener Socket, CancellationTokenSource Life, Task Run);

    public event Action? Changed;
    public IReadOnlyList<PairedLanDevice> Devices
    {
        get
        {
            var snapshot = Volatile.Read(ref devices);
            // Retagging the surface invalidates even a row snapshot captured by a racing reconciliation.
            return ReferenceEquals(snapshot.Foreground, Volatile.Read(ref foreground)) ? snapshot.Rows :
                snapshot.Rows.Select(row => row.Verified ? row with { Verified = false } : row).ToArray();
        }
    }

    public void SetDevicesAvailable(bool available, IntroducedPairingHandlers? handlers = null)
    {
        ForegroundChecks? retired;
        lock (foregroundGate)
        {
            retired = foreground;
            if (available ? retired is not null && ReferenceEquals(retired.Handlers, handlers) : retired is null) return;
            Volatile.Write(ref foreground, available ? new(handlers) : null);
        }
        if (retired is null) return;
        using (retired.Life) retired.Life.Cancel();
        Changed?.Invoke();
    }

    // The tray owns both loops. Devices still owns its own explicit pairing work.
    internal async Task RunServiceAsync(Action ready, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var life = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var listener = ReconcileAsync(ready, life.Token);
        var sync = SyncAsync(life.Token);
        try
        {
            await Task.WhenAny(listener, sync).ConfigureAwait(false);
            life.Cancel();
            await Task.WhenAll(listener, sync).ConfigureAwait(false);
        }
        finally
        {
            SetDevicesAvailable(false);
            SetBackgroundApproval(null);
            Publish([]);
        }
    }

    private async Task ReconcileAsync(Action ready, CancellationToken ct)
    {
        var listeners = new Dictionary<PairingEndpoint, Listener>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                PairingEndpoint[] bindings = [];
                try
                {
                    bindings = Bindings();
                    var (graph, names) = UseGraphWithPeers(ct, (_, graph, peers) =>
                        (graph, peers.ToDictionary(p => p.Fingerprint, p => p.Name, StringComparer.Ordinal)), bindings);
                    Publish(graph, bindings, names);
                    if (graph.Roots.Length == 0) bindings = [];
                }
                catch (Exception failure) when (Expected(failure)) { bindings = []; Publish([]); }
                foreach (var (endpoint, listener) in listeners.ToArray())
                    if (listener.Run.IsCompleted || !bindings.Contains(endpoint))
                    {
                        listeners.Remove(endpoint);
                        await DrainAsync(listener).ConfigureAwait(false);
                    }
                foreach (var binding in bindings)
                {
                    if (ct.IsCancellationRequested || listeners.ContainsKey(binding)) continue;
                    try
                    {
                        var socket = PairingDiscovery.ListenManual(binding, PairedLanTls.Port);
                        var life = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        listeners.Add(binding, new(socket, life, ListenAsync(socket, binding, life.Token)));
                    }
                    catch (Exception failure) when (Expected(failure)) { /* Reconcile without an unscoped fallback. */ }
                }
                ready();
                await Task.Delay(Interval, ct).ConfigureAwait(false);
            }
        }
        finally { await Task.WhenAll(listeners.Values.Select(DrainAsync)).ConfigureAwait(false); }
    }

    private static async Task DrainAsync(Listener listener)
    {
        using (listener.Life)
        {
            listener.Life.Cancel();
            listener.Socket.Stop();
            await listener.Run.ConfigureAwait(false);
        }
    }

    private async Task ListenAsync(PairingDiscovery.PairingTcpListener listener, PairingEndpoint binding, CancellationToken ct)
    {
        var workers = new HashSet<Task>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                workers.RemoveWhere(worker => worker.IsCompletedSuccessfully);
                if (workers.Count >= 8)
                {
                    var completed = await Task.WhenAny(workers).ConfigureAwait(false);
                    await completed.ConfigureAwait(false);
                    workers.Remove(completed);
                }
                var socket = await PairingDiscovery.AcceptSelectedAsync(listener, binding, () =>
                {
                    var scopes = Bindings();
                    if (!scopes.Contains(binding)) throw LostPath();
                    return scopes;
                }, ct).ConfigureAwait(false);
                // A pending approval must not hold the ordinary bundle exchange open.
                workers.Add(ServeConnectionAsync(socket, binding, ct));
            }
        }
        catch (Exception failure) when (Expected(failure)) { /* Reconciliation rechecks the exact binding. */ }
        finally
        {
            listener.Stop();
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
    }

    private async Task ServeConnectionAsync(TcpClient socket, PairingEndpoint binding, CancellationToken ct)
    {
        using (socket)
        {
            try
            {
                var address = (socket.Client.RemoteEndPoint as IPEndPoint)?.Address ?? throw LostPath();
                PairingDiscovery.SetOutgoingInterface(socket.Client, binding.Scope.InterfaceIndex);
                socket.Client.Ttl = 1;
                using var identity = openIdentity();
                var local = PairedLanCodec.Pin(identity);
                await PairedLanTls.ServeAsync(socket, identity, pin =>
                    UseGraph(ct, (_, graph) => graph.Local == local && graph.Members.Contains(pin)),
                    (peer, records, token) => UseGraph(token, (_, graph) =>
                    {
                        RequirePath();
                        if (graph.Local != local) throw new AuthenticationException();
                        return store.Merge(graph, peer, records, token).Bundle();
                    }), RequirePath, ct, (tls, peer) => ReceiveIntroducedAsync(tls, identity, peer, RequirePath, ct)).ConfigureAwait(false);
                void RequirePath() => RequireSocket(socket, binding, address, incoming: true, ct);
            }
            catch (Exception failure) when (Expected(failure)) { /* No failed peer owns the listener. */ }
        }
    }

    private async Task SyncAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await RunForegroundAsync(SyncRoundAsync, ct, allowBackground: true).ConfigureAwait(false);
            await Task.Delay(Interval, ct).ConfigureAwait(false);
        }
    }

    internal async Task RunForegroundAsync(Func<ForegroundChecks, CancellationToken, Task> run, CancellationToken ct,
        bool allowBackground = false)
    {
        ForegroundChecks active;
        CancellationTokenSource round;
        lock (foregroundGate)
        {
            if ((foreground ?? (allowBackground ? background : null)) is not { } current) return;
            active = current;
            round = CancellationTokenSource.CreateLinkedTokenSource(ct, active.Life.Token);
        }
        using (round) await run(active, round.Token).ConfigureAwait(false);
    }

    private async Task SyncRoundAsync(ForegroundChecks foreground, CancellationToken ct)
    {
        try
        {
            var scopes = Bindings();
            var graph = Graph(ct, scopes);
            if (scopes.Length != 0 && graph.Members.Count != 0)
            {
                var direct = graph.Roots.ToDictionary(pin => pin, ReadDirectHints, StringComparer.Ordinal);
                var missing = direct.Keys.Where(pin => !foreground.Verified.ContainsKey(pin)).ToHashSet(StringComparer.Ordinal);
                IReadOnlyList<NearbyDevice> hints = missing.Count == 0 ? [] : await ScanRecoveryAsync(scopes,
                    () => IsCurrent(foreground) ? Bindings() : [], WindowsPairingIngress.UsesOnLinkIPv4Route,
                    (scope, address, pin) => missing.Contains(pin) && Resolve(address, Bindings())?.Scope == scope,
                    s => s.Broadcast, PairingDiscovery.RecoveryUdpPort, ct).ConfigureAwait(false);
                await Parallel.ForEachAsync(graph.Roots.Concat(graph.Members.Except(graph.Roots)).ToArray(),
                    new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 4 }, async (pin, token) =>
                    {
                        var discovered = hints.Where(h => h.Fingerprint == pin).Select(h => h.Address);
                        var candidates = discovered.Concat(Candidates(graph, pin, direct.GetValueOrDefault(pin, []))).Distinct();
                        await VerifyAsync(foreground, pin, candidates, token).ConfigureAwait(false);
                    }).ConfigureAwait(false);
            }
        }
        catch (Exception failure) when (Expected(failure)) { /* Other paired features remain independent. */ }
    }

    internal static Task<IReadOnlyList<NearbyDevice>> ScanRecoveryAsync(PairingEndpoint[] scopes,
        Func<PairingEndpoint[]> current, Func<PairingLanScope, IPAddress, bool> exactRoute,
        Func<PairingLanScope, IPAddress, string, bool> accept, Func<PairingLanScope, IPAddress?> destination,
        int port, CancellationToken ct) => PairingDiscovery.FindAsync(scopes.Select(e => e.Scope).ToArray(), destination,
            port, TimeSpan.FromMilliseconds(900), ct, peerMode: true, acceptRecovery: accept,
            sendRecovery: (scope, target) => current().Any(e => e.Scope == scope) && exactRoute(scope, target),
            acceptPairedLanHint: true);

    private async Task VerifyAsync(ForegroundChecks foreground, string pin, IEnumerable<IPAddress> addresses, CancellationToken service)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(service);
        budget.CancelAfter(TimeSpan.FromSeconds(8));
        var ct = budget.Token;
        foreach (var address in addresses.Take(6))
        {
            if (!IsCurrent(foreground) || ct.IsCancellationRequested) break;
            try
            {
                var binding = Resolve(address, Bindings());
                if (binding is null) continue;
                using var identity = openIdentity();
                var local = PairedLanCodec.Pin(identity);
                if (!UseGraph(ct, (_, graph) => graph.Local == local && graph.Members.Contains(pin))) continue;
                using var socket = await PairingDiscovery.ConnectAsync(address.ToString(), () => new[] { binding.Scope },
                    static (_, _) => throw LostPath(), PairedLanTls.Port, TimeSpan.FromSeconds(2), ct, PairingMode.Lan,
                    _ => IsCurrent(foreground) &&
                        UseGraph(ct, (_, graph) => graph.Local == local && graph.Members.Contains(pin)) &&
                        Resolve(address, Bindings()) == binding &&
                        IsCurrent(foreground)).ConfigureAwait(false);
                await PairedLanTls.FetchAsync(socket, identity, pin, PrepareSend,
                    (sender, records, token) => UseGraph(token, (_, graph) =>
                    {
                        RequirePath();
                        if (graph.Local != local) throw new AuthenticationException();
                        var merged = store.Merge(graph, sender, records, token);
                        if (!merged.Members.Contains(sender)) throw new AuthenticationException();
                        foreground.Verified[sender] = new(binding, address, Environment.TickCount64);
                        return true;
                    }), RequirePath, ct).ConfigureAwait(false);
                return;

                byte[] PrepareSend(CancellationToken token) => UseGraph(token, (_, graph) =>
                {
                    RequirePath();
                    if (graph.Local != local || !graph.Members.Contains(pin)) throw new AuthenticationException();
                    return graph.Bundle();
                });
                void RequirePath()
                {
                    if (!IsCurrent(foreground)) throw LostPath();
                    RequireSocket(socket, binding, address, incoming: false, ct);
                }
            }
            catch (Exception failure) when (Expected(failure)) { /* Try the next authorized LAN hint. */ }
        }
        foreground.Verified.TryRemove(pin, out _);
    }

    private static IEnumerable<IPAddress> Candidates(PairedLanStore.View graph, string pin, IEnumerable<IPAddress> extra) =>
        (graph.Statements.GetValueOrDefault(pin)?.Addresses ?? []).Concat(extra).Distinct();

    private IPAddress[] ReadDirectHints(string pin)
    {
        try
        {
            return pairing.ListPeerRoutes(pin).Where(r => r.Mode == PairingMode.Lan)
                .Select(r => IPAddress.TryParse(r.Host, out var address) && address.ToString() == r.Host &&
                    PairingLanStatementSecurity.ValidAddress(address) ? address : null).OfType<IPAddress>().ToArray();
        }
        catch (Exception failure) when (Expected(failure)) { return []; }
    }

    private PairedLanStore.View Graph(CancellationToken ct, PairingEndpoint[] bindings) =>
        UseGraph(ct, (_, graph) => graph, bindings);

    private T UseGraph<T>(CancellationToken ct, Func<X509Certificate2, PairedLanStore.View, T> use, PairingEndpoint[]? bindings = null) =>
        UseGraphWithPeers(ct, (identity, graph, _) => use(identity, graph), bindings);

    private T UseGraphWithPeers<T>(CancellationToken ct,
        Func<X509Certificate2, PairedLanStore.View, IReadOnlyList<PairingPeer>, T> use, PairingEndpoint[]? bindings)
    {
        var addresses = (bindings ?? Bindings()).Select(e => e.Scope.Address);
        return pairing.WithPairedLanRoots((identity, peers) =>
            use(identity, store.Refresh(identity, Environment.MachineName, addresses, peers.Select(p => p.Fingerprint), ct), peers));
    }

    private static PairingEndpoint[] Endpoints() => PairingNetwork.Current(PairingMode.Lan).Where(e =>
        PairingLanStatementSecurity.ValidAddress(e.Scope.Address) && WindowsPairingIngress.IsPhysicalLan(e.Scope.InterfaceIndex)).ToArray();

    private static PairingEndpoint[] Bindings() => Endpoints()
        .Where(e => WindowsPairingIngress.IsIsolated(e.Scope.InterfaceIndex))
        .OrderBy(e => Convert.ToHexString(e.Scope.Address.GetAddressBytes()), StringComparer.Ordinal).Take(4).ToArray();

    private static PairingEndpoint? Resolve(IPAddress address, PairingEndpoint[] bindings)
    {
        if (!PairingLanStatementSecurity.ValidAddress(address)) return null;
        var endpoints = Endpoints();
        if (endpoints.Any(e => e.Scope.Address.Equals(address))) return null;
        var matching = endpoints.Where(e => e.Scope.ContainsHost(address)).Take(2).ToArray();
        if (matching is not [var match] || !bindings.Contains(match) ||
            !WindowsPairingIngress.UsesBestIPv4Interface(match.Scope.InterfaceIndex, address) ||
            !WindowsPairingIngress.UsesOnLinkIPv4Route(match.Scope, address)) return null;
        return match;
    }

    private static void RequireSocket(TcpClient socket, PairingEndpoint endpoint, IPAddress address, bool incoming, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Resolve(address, Bindings()) != endpoint ||
            socket.Client is not { LocalEndPoint: IPEndPoint local, RemoteEndPoint: IPEndPoint peer } ||
            !local.Address.Equals(endpoint.Scope.Address) || !peer.Address.Equals(address) ||
            (incoming ? local.Port : peer.Port) != PairedLanTls.Port) throw LostPath();
    }

    private void Publish(PairedLanStore.View graph, PairingEndpoint[] bindings, IReadOnlyDictionary<string, string> names)
    {
        var active = Volatile.Read(ref foreground);
        var verified = active?.Verified;
        if (verified is not null)
            foreach (var pin in verified.Keys.Where(pin => !graph.Members.Contains(pin))) verified.TryRemove(pin, out _);
        Publish(graph.Members.Except(graph.Roots).Select(pin => graph.Statements[pin]).Select(s =>
        {
            bool recent = verified is not null && verified.TryGetValue(s.Pin, out var check) && Environment.TickCount64 - check.At < VerifiedLifetimeMs &&
                s.Addresses.Contains(check.Address) && Resolve(check.Address, bindings) == check.Endpoint;
            return new PairedLanDevice(s.Pin, s.Name, recent, names.GetValueOrDefault(graph.FirstHops[s.Pin]));
        }).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ThenBy(d => d.Pin, StringComparer.Ordinal).ToArray(), active);
    }

    internal void Publish(PairedLanDevice[] rows, ForegroundChecks? active = null)
    {
        var prior = Volatile.Read(ref devices);
        if (ReferenceEquals(prior.Foreground, active) && prior.Rows.SequenceEqual(rows)) return;
        Volatile.Write(ref devices, new(rows, active));
        Changed?.Invoke();
    }

    private bool IsCurrent(ForegroundChecks active) => ReferenceEquals(active,
        active.BackgroundApproval is not null ? Volatile.Read(ref background) : Volatile.Read(ref foreground));
    private static IOException LostPath() => new("A unique physical on-link LAN path is not available.");
    private static bool Expected(Exception failure) => failure is IOException or InvalidDataException or SocketException or
        NetworkInformationException or AuthenticationException or CryptographicException or UnauthorizedAccessException or
        PairingEndpointException or TimeoutException or OperationCanceledException or ObjectDisposedException;
}
