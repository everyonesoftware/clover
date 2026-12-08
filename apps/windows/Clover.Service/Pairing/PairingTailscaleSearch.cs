using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace Clover.Service.Pairing;

// One search owns one adapter and a temporary TCP listener. All peer hints are
// limited to actual node IPs from status and validated independently by IP Helper.
internal sealed class PairingTailscaleSearch(Func<IReadOnlyList<PairingEndpoint>> inventory,
    Func<PairingEndpoint, IReadOnlyList<PairingEndpoint>> current, Func<bool, CancellationToken, Task<byte[]>> status,
    Func<PairingLanScope, IPAddress, bool> exactRoute,
    Func<PairingLanScope, IPAddress, int, TimeSpan, CancellationToken, Func<bool>, Task<NearbyDevice?>>? probePeer = null)
{
    private sealed record Active(PairingEndpoint Binding, HashSet<IPAddress> Addresses);
    private Active? active;

    internal bool Allows(PairingEndpoint binding, IPAddress peer) =>
        Volatile.Read(ref active) is { } state && PairingNetwork.SameEndpoint(binding, state.Binding) &&
        state.Addresses.Contains(peer) && IsCurrent(binding) && exactRoute(binding.Scope, peer) &&
        ReferenceEquals(state, Volatile.Read(ref active));

    internal PairingEndpoint? QueryBinding(IPAddress local, int index, IPAddress peer) =>
        Volatile.Read(ref active) is { } state && state.Binding.Scope.Address.Equals(local) &&
        state.Binding.Scope.InterfaceIndex == index && Allows(state.Binding, peer) ? state.Binding : null;

    private bool IsCurrent(PairingEndpoint binding)
    {
        try { return current(binding) is [var endpoint] && PairingNetwork.SameEndpoint(endpoint, binding); }
        catch (Exception error) when (error is NetworkInformationException or SocketException or PairingEndpointException) { return false; }
    }

    internal async Task RunAsync(Task udpReady, Func<PairingEndpoint, TcpListener, CancellationToken, Task> receive,
        Action<TailscaleSearchUpdate> update, CancellationToken token, int port, Func<PairingLanScope, IPAddress, int,
            TimeSpan, CancellationToken, Func<bool>, Task<NearbyDevice?>>? probe = null,
        Func<PairingEndpoint, int, TcpListener>? listen = null, Action<string, Exception>? reportFault = null)
    {
        probe ??= probePeer ?? PairingDiscovery.ProbeTailPeerAsync;
        listen ??= PairingDiscovery.ListenManual;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
        startup.CancelAfter(TimeSpan.FromSeconds(5));
        TcpListener? listener = null;
        Task? accepting = null;
        string? failure = null;
        try
        {
            if (inventory() is not [var binding] || binding.Mode != PairingMode.Tailscale || binding.Scope.PrefixLength != 32 ||
                !PairingNetwork.IsTailscaleDevice(binding.Scope.Address) || !IsCurrent(binding))
                throw new IOException("No unique, isolated Tailscale IPv4 adapter is available.");
            var addresses = await ReadScopeAsync(binding, startup.Token).ConfigureAwait(false);
            await udpReady.WaitAsync(startup.Token).ConfigureAwait(false);
            if (!IsCurrent(binding)) throw new IOException("The Tailscale pairing interface changed.");
            listener = listen(binding, port);
            Volatile.Write(ref active, new(binding, addresses));
            accepting = receive(binding, listener, lifetime.Token);
            update(new(null, binding, [], addresses.Count));
            using var scanLifetime = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            var scan = ScanAsync(binding, addresses, scanLifetime.Token);
            var watch = WatchAsync(binding, scanLifetime.Token);
            Task? finished = null;
            try
            {
                // A retired listener, a lost scope or any status failure retires this transport only.
                finished = await Task.WhenAny(scan, watch, accepting).ConfigureAwait(false);
                await finished.ConfigureAwait(false);
            }
            catch (Exception error) when (!token.IsCancellationRequested && error is not OperationCanceledException && !IsUnavailable(error))
            {
                reportFault?.Invoke(finished == scan ? "Tailscale scan" : finished == watch ? "Tailscale scope watch" : "Tailscale search", error);
                throw;
            }
            finally
            {
                Volatile.Write(ref active, null);
                await scanLifetime.CancelAsync().ConfigureAwait(false);
                await Task.WhenAll(Task.WhenAny(scan), Task.WhenAny(watch)).ConfigureAwait(false);
                // Observe a losing worker's exception without replacing the primary outcome.
                _ = scan.Exception;
                _ = watch.Exception;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { failure = "Tailscale discovery startup timed out."; }
        catch (Exception error) when (IsUnavailable(error))
        {
            failure = error is IOException or InvalidDataException ? error.Message : "Clover couldn’t open or maintain scoped Tailscale discovery.";
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is not OperationCanceledException)
        {
            reportFault?.Invoke("Tailscale search setup", error);
            throw;
        }
        finally
        {
            Volatile.Write(ref active, null);
            await lifetime.CancelAsync().ConfigureAwait(false);
            listener?.Dispose();
            if (accepting is not null)
            {
                try { await accepting.ConfigureAwait(false); }
                catch (Exception error) when (lifetime.IsCancellationRequested && error is OperationCanceledException or ObjectDisposedException or SocketException) { }
            }
            if (!token.IsCancellationRequested) update(new(failure ?? "Tailscale discovery stopped."));
        }

        static bool IsUnavailable(Exception error) => error is JsonException or InvalidDataException or SocketException or
            IOException or NetworkInformationException or PairingEndpointException or UnauthorizedAccessException;

        async Task<HashSet<IPAddress>> ReadScopeAsync(PairingEndpoint binding, CancellationToken ct)
        {
            var bytes = await status(false, ct).ConfigureAwait(false);
            var candidates = PairingTailscaleStatus.Parse(bytes, binding.Scope.Address);
            if (!IsCurrent(binding)) throw new IOException("The Tailscale pairing interface changed.");
            return candidates.Where(address => exactRoute(binding.Scope, address)).ToHashSet();
        }

        async Task WatchAsync(PairingEndpoint binding, CancellationToken ct)
        {
            while (true)
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
                if (!IsCurrent(binding)) throw new IOException("The Tailscale pairing interface changed.");
            }
        }

        async Task ScanAsync(PairingEndpoint binding, HashSet<IPAddress> addresses, CancellationToken ct)
        {
            var scope = Volatile.Read(ref active)!;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var result = new List<PeerCandidate>();
                foreach (var batch in addresses.OrderBy(address => address.ToString(), StringComparer.Ordinal).Chunk(16))
                {
                    var replies = await Task.WhenAll(batch.Select(async address =>
                    {
                        if (!Allows(binding, address)) return null;
                        try { return await probe(binding.Scope, address, PairingDiscovery.UdpPort, TimeSpan.FromMilliseconds(800), ct,
                            () => Allows(binding, address)).ConfigureAwait(false); }
                        catch (SocketException error) when (!ct.IsCancellationRequested && error.SocketErrorCode is
                            SocketError.NetworkDown or SocketError.NetworkUnreachable or SocketError.HostUnreachable or
                            SocketError.HostDown or SocketError.ConnectionReset) { return null; }
                    })).ConfigureAwait(false);
                    foreach (var reply in replies)
                        if (reply?.Fingerprint is { } pin && Allows(binding, reply.Address))
                            result.Add(new(reply.Name, pin, reply.Address, DiscoveryBinding: binding, Methods: PeerDiscoveryMethod.Tailscale));
                }
                ct.ThrowIfCancellationRequested();
                update(new(null, binding, result.Where(peer => Allows(binding, peer.Address)).DistinctBy(peer => peer.Fingerprint).ToArray(), addresses.Count));
                await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
                var refreshed = await ReadScopeAsync(binding, ct).ConfigureAwait(false);
                bool changed = !addresses.SetEquals(refreshed);
                addresses = refreshed;
                if (changed)
                {
                    var next = new Active(binding, addresses);
                    if (!ReferenceEquals(Interlocked.CompareExchange(ref active, next, scope), scope)) return;
                    scope = next;
                    update(new(null, binding, [], addresses.Count));
                }
            }
        }
    }
}
