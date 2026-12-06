using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ZXing.Common;

namespace Clover.Service.Pairing;

internal sealed class PeerQrTransportException(Exception inner) : IOException("The pairing QR endpoint did not respond before authentication.", inner);

internal static class PeerQrSession
{
    internal static async Task ShowAsync(X509Certificate2 identity, string name, IReadOnlySet<string> known,
        Func<PairingMode, IReadOnlyList<PairingEndpoint>> inventory, Func<PairingEndpoint, bool> liveIngress,
        Func<PairingEndpoint, IPAddress, bool> tailRoute, Action<BitMatrix?> display,
        Func<PairingChallenge, CancellationToken, Task<bool>> confirm, Func<PairingPeer, CancellationToken, Guid> save,
        ScopedPeerRouteExchange routes, CancellationToken ct, int port = PairingDiscovery.TcpPort)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var offering = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var listeners = new List<(PairingEndpoint Endpoint, TcpListener Listener)>();
        // The listener set is fixed by Bind before the watcher or receivers start.
        var advertisedScopes = listeners.Select(bound => bound.Endpoint);
        var workers = new List<Task>();
        var winner = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        PeerQrInvitation? offer = null;
        try
        {
            Bind(PairingMode.Tailscale, 1);
            Bind(PairingMode.Lan, 8);
            if (listeners.Count == 0) throw new PairingEndpointException("No eligible LAN or Tailscale pairing listener could be opened.");
            offer = PeerQrInvitation.Issue(identity.GetCertHashString(HashAlgorithmName.SHA256), listeners
                .OrderBy(entry => entry.Endpoint.Mode).ThenBy(entry => entry.Endpoint.Scope.Address.ToString(), StringComparer.Ordinal)
                .Select(entry => new PeerQrEndpoint(entry.Endpoint.Mode, entry.Endpoint.Scope.Address, port)).ToArray(), DateTimeOffset.UtcNow);
            deadline.CancelAfter(TimeSpan.FromSeconds(120));
            display(offer.Render());
            foreach (var (endpoint, listener) in listeners) workers.Add(ReceiveAsync(endpoint, listener, offer));
            workers.Add(WatchScopeAsync());
            Task exchange;
            try { exchange = await winner.Task.WaitAsync(deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (winner.Task.IsCompletedSuccessfully) { exchange = winner.Task.Result; }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { throw new TimeoutException("The pairing QR code expired."); }
            await exchange.ConfigureAwait(false);
        }
        finally
        {
            await offering.CancelAsync().ConfigureAwait(false);
            foreach (var bound in listeners) bound.Listener.Dispose();
            display(null);
            await Task.WhenAll(workers).ConfigureAwait(false);
            offer?.Dispose();
        }

        void Bind(PairingMode mode, int limit)
        {
            foreach (var endpoint in inventory(mode).OrderBy(e => e.Scope.Address.ToString(), StringComparer.Ordinal).Take(16))
            {
                if (listeners.Count == 8 || limit == 0) break;
                if (!new PeerQrEndpoint(mode, endpoint.Scope.Address, port).Eligible || !liveIngress(endpoint)) continue;
                try { listeners.Add((endpoint, PairingDiscovery.ListenManual(endpoint, port))); limit--; }
                catch (SocketException) { }
            }
        }

        async Task WatchScopeAsync()
        {
            try
            {
                while (!offering.IsCancellationRequested)
                {
                    RequireAdvertisedScopes(advertisedScopes, liveIngress);
                    await Task.Delay(500, offering.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (offering.IsCancellationRequested) { }
            catch (Exception error) { winner.TrySetException(error); }
        }

        async Task ReceiveAsync(PairingEndpoint endpoint, TcpListener listener, PeerQrInvitation invitation)
        {
            try
            {
                while (!offering.IsCancellationRequested)
                {
                    using var socket = await listener.AcceptTcpClientAsync(offering.Token).ConfigureAwait(false);
                    if (socket.Client.RemoteEndPoint is not IPEndPoint remote || !Valid()) continue;
                    using var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    handshake.CancelAfter(TimeSpan.FromSeconds(4));
                    using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    using var cancelBeforeClaim = offering.Token.Register(() => handshake.Cancel());
                    var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    bool claimed = false;
                    try
                    {
                        PairingDiscovery.SetOutgoingInterface(socket.Client, endpoint.Scope.InterfaceIndex);
                        await ExchangeAsync(socket, endpoint, identity, name, invitation, true, (challenge, token) =>
                            {
                                session.CancelAfter(Timeout.InfiniteTimeSpan);
                                return confirm(challenge, token);
                            }, save, routes, session.Token, handshake.Token, RequireScope, pin => !known.Contains(pin), () =>
                            {
                                offering.Token.ThrowIfCancellationRequested();
                                ClaimOffer(winner, result.Task, advertisedScopes, liveIngress, offering.Token);
                                claimed = true;
                                session.CancelAfter(TimeSpan.FromSeconds(8));
                                cancelBeforeClaim.Dispose();
                                offering.Cancel();
                                foreach (var bound in listeners) bound.Listener.Dispose();
                                display(null);
                            }).ConfigureAwait(false);
                        result.SetResult();
                    }
                    catch (Exception error) when (claimed) { result.SetException(error); }
                    catch (Exception error) when (AutomaticRouteSetup.IsRouteFailure(error)) { }
                    if (claimed) return;

                    bool Valid() => socket.Client.LocalEndPoint is IPEndPoint local && liveIngress(endpoint) &&
                        PairingNetwork.AllowsPeer(endpoint, local.Address, remote.Address, inventory(endpoint.Mode)) &&
                        (endpoint.Mode != PairingMode.Tailscale || tailRoute(endpoint, remote.Address));
                    void RequireScope() => Require(Valid());
                }
            }
            catch (Exception error) when (offering.IsCancellationRequested && error is OperationCanceledException or SocketException or ObjectDisposedException) { }
            catch (Exception error) { winner.TrySetException(error); }
        }
    }

    internal static void ClaimOffer(TaskCompletionSource<Task> winner, Task exchange,
        IEnumerable<PairingEndpoint> advertisedScopes, Func<PairingEndpoint, bool> liveIngress,
        CancellationToken offering = default)
    {
        // A different advertised listener may have lost scope since the last watcher poll.
        try { RequireAdvertisedScopes(advertisedScopes, liveIngress); }
        catch (Exception error)
        {
            winner.TrySetException(error);
            throw;
        }
        offering.ThrowIfCancellationRequested();
        // Retirement and successful claims compete on the same source. Do not acknowledge
        // the proof if the watcher retired the offer while the claim was being checked.
        if (!winner.TrySetResult(exchange))
            throw new AuthenticationException("The pairing QR offer is no longer available.");
    }

    private static void RequireAdvertisedScopes(IEnumerable<PairingEndpoint> advertisedScopes,
        Func<PairingEndpoint, bool> liveIngress)
    {
        if (!advertisedScopes.All(liveIngress))
            throw new PairingEndpointException("A QR pairing interface changed. Show a new code.");
    }

    internal static async Task ScanAsync(X509Certificate2 identity, string name, PeerQrInvitation invitation,
        Func<PeerQrEndpoint, PairingEndpoint?> select, Func<PairingEndpoint, PeerQrEndpoint, bool> liveEgress,
        Func<PairingChallenge, CancellationToken, Task<bool>> confirm, Func<PairingPeer, CancellationToken, Guid> save,
        ScopedPeerRouteExchange routes, CancellationToken ct,
        Func<PairingEndpoint, PeerQrEndpoint, CancellationToken, Task<TcpClient>>? connect = null)
    {
        connect ??= ConnectAsync;
        var candidates = invitation.Endpoints.Select(remote => (Remote: remote, Local: select(remote)))
            .Where(pair => pair.Local is not null).OrderBy(pair => pair.Remote.Mode)
            .ThenByDescending(pair => pair.Local!.Scope.PrefixLength).ToArray();
        bool hasTail = candidates.Any(pair => pair.Remote.Mode == PairingMode.Tailscale);
        using var lan = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lan.CancelAfter(TimeSpan.FromSeconds(hasTail ? 1 : 5));
        int lanCount = candidates.Count(pair => pair.Remote.Mode == PairingMode.Lan);
        foreach (var (remote, local) in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (!invitation.Live(DateTimeOffset.UtcNow)) throw new AuthenticationException("The pairing QR code expired.");
            if (!liveEgress(local!, remote) || remote.Mode == PairingMode.Lan && lan.IsCancellationRequested) continue;
            using var prePin = CancellationTokenSource.CreateLinkedTokenSource(remote.Mode == PairingMode.Lan ? lan.Token : ct);
            prePin.CancelAfter(remote.Mode == PairingMode.Lan && hasTail
                ? TimeSpan.FromSeconds(1d / lanCount) : TimeSpan.FromSeconds(4));
            TcpClient socket;
            try { socket = await connect(local!, remote, prePin.Token).ConfigureAwait(false); }
            catch (Exception error) when (!ct.IsCancellationRequested && error is SocketException or TimeoutException or OperationCanceledException)
            { continue; }
            using (socket)
            {
                if (!liveEgress(local!, remote)) continue;
                using var exchange = CancellationTokenSource.CreateLinkedTokenSource(ct);
                exchange.CancelAfter(TimeSpan.FromSeconds(8));
                try
                {
                    await ExchangeAsync(socket, local!, identity, name, invitation, false, (challenge, token) =>
                    {
                        exchange.CancelAfter(Timeout.InfiniteTimeSpan);
                        return confirm(challenge, token);
                    }, save, routes, exchange.Token, prePin.Token,
                        () => Require(liveEgress(local!, remote))).ConfigureAwait(false);
                    return;
                }
                catch (PeerQrTransportException) when (!ct.IsCancellationRequested) { }
            }
        }
        ct.ThrowIfCancellationRequested();
        throw new PairingEndpointException("Neither an eligible local-network nor Tailscale endpoint answered. Check both devices’ connections.");
    }

    private static async Task<TcpClient> ConnectAsync(PairingEndpoint local, PeerQrEndpoint remote, CancellationToken ct)
    {
        var socket = new TcpClient(AddressFamily.InterNetwork);
        try
        {
            if (remote.Mode == PairingMode.Lan) socket.Client.Ttl = 1;
            PairingDiscovery.SetOutgoingInterface(socket.Client, local.Scope.InterfaceIndex);
            socket.Client.Bind(new IPEndPoint(local.Scope.Address, 0));
            await socket.ConnectAsync(remote.Address, remote.Port, ct).ConfigureAwait(false);
            return socket;
        }
        catch { socket.Dispose(); throw; }
    }

    private static Task ExchangeAsync(TcpClient socket, PairingEndpoint endpoint, X509Certificate2 identity, string name,
        PeerQrInvitation invitation, bool receiver, Func<PairingChallenge, CancellationToken, Task<bool>> confirm,
        Func<PairingPeer, CancellationToken, Guid> save, ScopedPeerRouteExchange routes, CancellationToken ct,
        CancellationToken prePin, Action requireScope, Func<string, bool>? admit = null, Action? claimed = null)
    {
        Guid generation = default;
        return PairingProtocol.ExchangePeerQrAsync(socket, identity, name, receiver, invitation,
            (challenge, token) => { requireScope(); return confirm(challenge, token); },
            peer => { requireScope(); generation = save(peer, ct); }, ct,
            (stream, host, peer, token) => routes(socket, endpoint, stream, host, peer, generation, requireScope, token),
            admit, claimed, requireScope: requireScope, prePin: prePin);
    }

    private static void Require(bool live)
    {
        if (!live) throw new PairingEndpointException("The QR pairing interface or route changed.");
    }
}
