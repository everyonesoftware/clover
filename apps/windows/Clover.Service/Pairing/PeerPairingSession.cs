using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Clover.Service.Pairing;

internal delegate Task ScopedPeerRouteExchange(TcpClient socket, PairingEndpoint endpoint, Stream stream, bool receiver,
    PairingPeer peer, Guid generation, Action requireScope, CancellationToken ct);

// Owns all sockets and workers for one open Add Device screen.
internal static class PeerPairingSession
{
    internal static async Task RunAsync(X509Certificate2 identity, string name, IReadOnlySet<string> known,
        IReadOnlyList<PairingEndpoint> endpoints, Func<PairingEndpoint, IReadOnlyList<PairingEndpoint>> current,
        Action<IReadOnlyList<IPAddress>, IReadOnlyList<PeerCandidate>> update, Func<CancellationToken, Task<PeerCandidate>> select,
        Func<PairingChallenge, CancellationToken, Task<bool>> confirm, Func<PairingPeer, CancellationToken, Guid> save,
        CancellationToken ct, int port = PairingDiscovery.TcpPort,
        Func<string, IReadOnlyList<PairingLanScope>, string, CancellationToken, Task>? advertise = null,
        Func<IReadOnlyList<PairingLanScope>, CancellationToken, Task<IReadOnlyList<NearbyDevice>>>? scan = null,
        ScopedPeerRouteExchange? setupRoutes = null)
    {
        var listeners = new List<(PairingEndpoint Endpoint, TcpListener Listener)>();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var token = lifetime.Token;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int acknowledged = 0;
        ExceptionDispatchInfo? uncertainty = null;
        bool canceled = false;
        var gate = new object();
        string localPin = identity.GetCertHashString(HashAlgorithmName.SHA256);
        PeerCandidate? requested = null;
        bool receiving = false;
        var workers = new List<Task>();
        try
        {
            foreach (var endpoint in endpoints.Take(16))
            {
                try
                {
                    if (current(endpoint).Any(e => PairingNetwork.SameEndpoint(endpoint, e)))
                        listeners.Add((endpoint, PairingDiscovery.ListenManual(endpoint, port)));
                }
                catch (Exception error) when (error is SocketException or PairingEndpointException) { }
            }
            if (listeners.Count == 0)
                throw new IOException("No LAN pairing address could be opened. Check the local network and whether the pairing port is in use.");
            var scopes = listeners.Select(bound => bound.Endpoint.Scope).ToArray();
            var addresses = scopes.Select(scope => scope.Address).ToArray();
            update(addresses, []);
            workers.Add(GuardAsync(() => (advertise ?? AdvertiseAsync)(name, scopes, localPin, token)));
            workers.Add(GuardAsync(ScanAsync));
            foreach (var (endpoint, listener) in listeners)
                workers.Add(GuardAsync(() => ReceiveAsync(endpoint, listener)));
            workers.Add(GuardAsync(RequestAsync));
            await completion.Task.WaitAsync(ct).ConfigureAwait(false);

            async Task ScanAsync()
            {
                while (true)
                {
                    var found = await (scan ?? PairingDiscovery.FindPeersAsync)(scopes, token).ConfigureAwait(false);
                    var peers = found.Where(device => device.Fingerprint is { } pin && pin != localPin && !known.Contains(pin))
                        .GroupBy(device => device.Fingerprint!, StringComparer.Ordinal)
                        .Select(group => new PeerCandidate(group.First().Name, group.Key, group.First().Address)).ToArray();
                    update(addresses, peers);
                    await Task.Delay(TimeSpan.FromMilliseconds(500), token).ConfigureAwait(false);
                }
            }

            async Task ReceiveAsync(PairingEndpoint endpoint, TcpListener listener)
            {
                while (true)
                {
                    using var socket = await PairingDiscovery.AcceptSelectedAsync(listener, endpoint, () => current(endpoint), token).ConfigureAwait(false);
                    using var exchange = CancellationTokenSource.CreateLinkedTokenSource(token);
                    exchange.CancelAfter(TimeSpan.FromSeconds(5));
                    var callbacks = PrepareExchange(endpoint, socket, exchange.Token);
                    bool admitted = false, shown = false;
                    try
                    {
                        PairingDiscovery.SetOutgoingInterface(socket.Client, endpoint.Scope.InterfaceIndex);
                        await PairingProtocol.ReceivePeerAsync(socket, identity, name, (challenge, approval) =>
                        {
                            CheckScope(endpoint, socket);
                            shown = true;
                            exchange.CancelAfter(Timeout.InfiniteTimeSpan);
                            return confirm(challenge, approval);
                        }, callbacks.Save, exchange.Token, fingerprint =>
                        {
                            lock (gate)
                            {
                                if (receiving || known.Contains(fingerprint) || (requested is { } candidate &&
                                    (candidate.Fingerprint != fingerprint || string.CompareOrdinal(localPin, fingerprint) < 0))) return false;
                                admitted = receiving = true;
                            }
                            return true;
                        }, callbacks.Routes, Acknowledge).ConfigureAwait(false);
                        completion.TrySetResult();
                        return;
                    }
                    catch (Exception error) when (!token.IsCancellationRequested && !shown &&
                        error is IOException or InvalidDataException or AuthenticationException or OperationCanceledException or SocketException or PairingEndpointException)
                    {
                        if (admitted)
                        {
                            lock (gate) receiving = false;
                        }
                    }
                }
            }

            async Task RequestAsync()
            {
                var candidate = await select(token).ConfigureAwait(false);
                lock (gate)
                {
                    if (receiving) return;
                    requested = candidate;
                }
                try
                {
                    // Use the existing scoped connector, but only from adapters actually listening in this session.
                    using var socket = await PairingDiscovery.ConnectAsync(candidate.Address.ToString(), () => listeners
                        .Where(bound => current(bound.Endpoint).Any(e => PairingNetwork.SameEndpoint(bound.Endpoint, e)))
                        .Select(bound => bound.Endpoint.Scope).ToArray(), port, TimeSpan.FromSeconds(4),
                        token, PairingMode.Lan).ConfigureAwait(false);
                    var endpoint = listeners.Single(bound => bound.Endpoint.Scope.Address.Equals(((IPEndPoint)socket.Client.LocalEndPoint!).Address)).Endpoint;
                    using var exchange = CancellationTokenSource.CreateLinkedTokenSource(token);
                    exchange.CancelAfter(TimeSpan.FromSeconds(5));
                    var callbacks = PrepareExchange(endpoint, socket, exchange.Token);
                    await PairingProtocol.RequestPeerAsync(socket, identity, name, candidate.Fingerprint, (challenge, approval) =>
                    {
                        CheckScope(endpoint, socket);
                        exchange.CancelAfter(Timeout.InfiniteTimeSpan);
                        return confirm(challenge, approval);
                    }, callbacks.Save, exchange.Token, callbacks.Routes, Acknowledge).ConfigureAwait(false);
                    completion.TrySetResult();
                }
                catch (Exception error) when (!token.IsCancellationRequested && error is not PairingUncertainException)
                {
                    // With simultaneous clicks the lower fingerprint remains initiator. Give its
                    // incoming TLS request time to reach admission before reporting our rejection.
                    if (string.CompareOrdinal(localPin, candidate.Fingerprint) > 0 &&
                        error is (IOException or AuthenticationException or SocketException))
                    {
                        await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
                        lock (gate) { if (receiving) return; }
                    }
                    throw;
                }
            }

            void CheckScope(PairingEndpoint endpoint, TcpClient socket)
            {
                if (socket.Client.LocalEndPoint is not IPEndPoint local || socket.Client.RemoteEndPoint is not IPEndPoint remote ||
                    !PairingNetwork.AllowsPeer(endpoint, local.Address, remote.Address, current(endpoint)))
                    throw new IOException("The LAN pairing interface changed.");
            }

            (Action<PairingPeer> Save, PeerRouteExchange? Routes) PrepareExchange(PairingEndpoint endpoint, TcpClient socket, CancellationToken ct)
            {
                Guid generation = default;
                void RequireScope() => CheckScope(endpoint, socket);
                return (peer =>
                {
                    RequireScope();
                    generation = save(peer, ct);
                }, setupRoutes is null ? null : (stream, receiver, peer, routeToken) =>
                    setupRoutes(socket, endpoint, stream, receiver, peer, generation, RequireScope, routeToken));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            canceled = true;
        }
        catch (Exception) when (Volatile.Read(ref acknowledged) != 0) { /* Optional work cannot change trust. */ }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            foreach (var bound in listeners) bound.Listener.Dispose();
            await Task.WhenAll(workers).ConfigureAwait(false);
        }

        // An external cancellation may reach the wait before the exchange can report
        // possible partial trust. Only reconsider cancellation, not a settled winner.
        if (canceled)
        {
            if (completion.Task.IsCompletedSuccessfully || Volatile.Read(ref acknowledged) != 0) return;
            uncertainty?.Throw();
            ct.ThrowIfCancellationRequested();
        }

        void Acknowledge() => Volatile.Write(ref acknowledged, 1);

        async Task GuardAsync(Func<Task> run)
        {
            try { await run().ConfigureAwait(false); }
            catch (PairingUncertainException error)
            {
                Interlocked.CompareExchange(ref uncertainty, ExceptionDispatchInfo.Capture(error), null);
                if (!token.IsCancellationRequested) completion.TrySetException(error);
            }
            catch (Exception) when (token.IsCancellationRequested) { }
            catch (Exception error) { completion.TrySetException(error); }
        }
    }

    private static Task AdvertiseAsync(string name, IReadOnlyList<PairingLanScope> scopes, string fingerprint, CancellationToken ct) =>
        PairingDiscovery.AdvertiseAsync(name, ct, peerScopes: scopes, fingerprint: fingerprint);
}
