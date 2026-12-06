using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Clover.Service.Pairing;

internal static class TrustedListener
{
    internal static async Task RunAsync(PairingState state, IReadOnlyList<PairingEndpoint> endpoints, int port,
        Func<PairingEndpoint, IReadOnlyList<PairingEndpoint>> current, Action ready, CancellationToken ct,
        Func<TcpListener, PairingEndpoint, Func<IReadOnlyList<PairingEndpoint>>, CancellationToken, Task<TcpClient>>? accept = null,
        TrustRecord? target = null, Func<TcpClient, Stream, Action, CancellationToken, Task>? refresh = null)
    {
        ct.ThrowIfCancellationRequested();
        if (refresh is not null && (target is null || port == AutomaticRouteSetup.Port))
            throw new PairingEndpointException("Route refresh requires a selected paired device and a separate listener port.");
        if (endpoints.Count is < 1 or > 2 || endpoints.Any(e => !Enum.IsDefined(e.Mode)) ||
            endpoints.Select(e => e.Mode).Distinct().Count() != endpoints.Count ||
            endpoints.Select(e => e.Scope.Address).Distinct().Count() != endpoints.Count || port is < 1 or > 65535)
            throw new PairingEndpointException("Choose one address per selected transport and a valid TCP port.");
        using var identity = state.OpenIdentity(out var enrolled, requireEnrollment: true);
        if (target is null && enrolled.Any(peer => peer.IsCoordinator))
            throw new IOException("Open the trusted listener on your Clover network’s coordinator.");
        var network = target?.NetworkId ?? PairingState.HostedNetworkId(identity);
        string fingerprint = identity.GetCertHashString(HashAlgorithmName.SHA256);
        var generation = target is null ? null : state.WithPeer(target, (_, _, gen) => gen);
        accept ??= PairingDiscovery.AcceptSelectedAsync;
        var bound = new List<(PairingEndpoint Endpoint, TcpListener Listener)>();
        int refreshing = 0;
        try
        {
            // Do not start an exchange or report Ready unless every selected address binds.
            foreach (var endpoint in endpoints)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsCurrent(endpoint))
                    throw new PairingEndpointException("A selected adapter or address is no longer available. No listener was opened.");
                bound.Add((endpoint, PairingDiscovery.ListenManual(endpoint, port)));
            }
            ct.ThrowIfCancellationRequested();
            ready();

            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var loops = bound.Select(item => ServeAsync(item.Listener, item.Endpoint, identity, network, current, IsEnrolled,
                accept, lifetime.Token, refresh: refresh is null ? null : RefreshOnceAsync)).ToArray();
            try
            {
                // An actual listener failure ends this offer, unlike a failed peer session.
                await (await Task.WhenAny(loops).ConfigureAwait(false)).ConfigureAwait(false);
            }
            finally
            {
                await lifetime.CancelAsync().ConfigureAwait(false);
                try { await Task.WhenAll(loops).ConfigureAwait(false); }
                catch { /* Observe every sibling; retain the first loop's outcome. */ }
            }
        }
        finally { foreach (var item in bound) item.Listener.Dispose(); }

        bool IsCurrent(PairingEndpoint endpoint) => current(endpoint).Any(e => PairingNetwork.SameEndpoint(e, endpoint));
        async Task RefreshOnceAsync(TcpClient peer, Stream stream, Action requireScope, CancellationToken token)
        {
            if (Interlocked.Exchange(ref refreshing, 1) != 0) throw new IOException("A route refresh is already active.");
            try { await refresh!(peer, stream, requireScope, token).ConfigureAwait(false); }
            finally { Interlocked.Exchange(ref refreshing, 0); }
        }

        bool IsEnrolled(string peerFingerprint)
        {
            if (target is not null)
                return peerFingerprint == target.Fingerprint && state.WithPeer(target, (active, _, gen) =>
                    gen == generation && active.GetCertHashString(HashAlgorithmName.SHA256) == fingerprint);
            using var active = state.OpenIdentity(out var peers, requireEnrollment: true);
            return active.GetCertHashString(HashAlgorithmName.SHA256) == fingerprint &&
                peers.Any(p => !p.IsCoordinator && p.Fingerprint == peerFingerprint && p.NetworkId == network);
        }
    }

    internal static Task RunAutomaticAsync(IReadOnlyList<PairingEndpoint> candidates, X509Certificate2 identity,
        Guid network, Func<string, bool> isEnrolled, Func<PairingEndpoint, IReadOnlyList<PairingEndpoint>> current,
        Func<IReadOnlyList<ConnectionRoute>, CancellationToken, Task> exchange, CancellationToken ct) =>
        RunAutomaticCoreAsync(candidates, identity, network, isEnrolled, current, exchange, ct, null);

    internal static Task RunPeerAutomaticAsync(IReadOnlyList<PairingEndpoint> candidates, X509Certificate2 identity,
        Func<string, bool> isEnrolled, Func<PairingEndpoint, IReadOnlyList<PairingEndpoint>> current,
        Func<IReadOnlyList<ConnectionRoute>, CancellationToken, Task> exchange, CancellationToken ct,
        IReadOnlyDictionary<PairingMode, IPAddress> peerSources) =>
        RunAutomaticCoreAsync(candidates, identity, null, isEnrolled, current, exchange, ct, peerSources);

    private static async Task RunAutomaticCoreAsync(IReadOnlyList<PairingEndpoint> candidates, X509Certificate2 identity,
        Guid? network, Func<string, bool> isEnrolled, Func<PairingEndpoint, IReadOnlyList<PairingEndpoint>> current,
        Func<IReadOnlyList<ConnectionRoute>, CancellationToken, Task> exchange, CancellationToken ct,
        IReadOnlyDictionary<PairingMode, IPAddress>? peerSources)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var bound = new List<(PairingEndpoint Endpoint, TcpListener Listener)>();
        var loops = new List<Task>();
        Task? exchanging = null;
        try
        {
            foreach (var endpoint in candidates)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if ((peerSources is not null && !peerSources.ContainsKey(endpoint.Mode)) ||
                        bound.Any(item => item.Endpoint.Mode == endpoint.Mode || item.Endpoint.Scope.Address.Equals(endpoint.Scope.Address)) ||
                        !current(endpoint).Any(e => PairingNetwork.SameEndpoint(e, endpoint))) continue;
                    bound.Add((endpoint, PairingDiscovery.ListenManual(endpoint, AutomaticRouteSetup.Port)));
                }
                catch (Exception error) when (error is SocketException or PairingEndpointException or NetworkInformationException) { }
            }
            loops.AddRange(bound.Select(item => ServeAsync(item.Listener, item.Endpoint, identity, network, current, isEnrolled,
                PairingDiscovery.AcceptSelectedAsync, lifetime.Token, automatic: true, exactSource: peerSources?[item.Endpoint.Mode])));
            var routes = bound.Select(item => new ConnectionRoute(item.Endpoint.Mode, item.Endpoint.Scope.Address.ToString(),
                AutomaticRouteSetup.Port)).ToArray();
            exchanging = exchange(routes, lifetime.Token);
            // Peer modes are independent: a failed check listener doesn't discard another
            // mode's verification. Legacy pairing retains its original listener outcome.
            if (network is null) await exchanging.ConfigureAwait(false);
            else await (await Task.WhenAny(loops.Append(exchanging)).ConfigureAwait(false)).ConfigureAwait(false);
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            foreach (var item in bound) item.Listener.Dispose();
            try { await Task.WhenAll(exchanging is null ? loops : loops.Append(exchanging)).ConfigureAwait(false); }
            catch { /* Observe cancellation and faults without replacing the original outcome. */ }
        }
    }

    private static async Task ServeAsync(TcpListener listener, PairingEndpoint endpoint, X509Certificate2 identity, Guid? network,
        Func<PairingEndpoint, IReadOnlyList<PairingEndpoint>> current, Func<string, bool> isEnrolled,
        Func<TcpListener, PairingEndpoint, Func<IReadOnlyList<PairingEndpoint>>, CancellationToken, Task<TcpClient>> accept,
        CancellationToken token, bool automatic = false, Func<TcpClient, Stream, Action, CancellationToken, Task>? refresh = null,
        IPAddress? exactSource = null)
    {
        while (true)
        {
            // On an adapter that loses isolation during setup, never hand a socket to TLS.
            using var peer = await accept(listener, endpoint, Current, token).ConfigureAwait(false);
            if (exactSource is not null && !exactSource.Equals((peer.Client.RemoteEndPoint as IPEndPoint)?.Address)) continue;
            using var session = CancellationTokenSource.CreateLinkedTokenSource(token);
            session.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                PairingDiscovery.SetOutgoingInterface(peer.Client, endpoint.Scope.InterfaceIndex);
                if (automatic && endpoint.Mode == PairingMode.Lan) peer.Client.Ttl = 1;
                if (network is null)
                {
                    await TrustedConnectionProtocol.ReplyPeerAsync(peer, identity, IsEnrolled, session.Token).ConfigureAwait(false);
                    continue;
                }
                await TrustedConnectionProtocol.ReplyAsync(peer, identity, network.Value, IsEnrolled, session.Token,
                    refresh is null ? null : async (stream, _) =>
                    {
                        if (session.IsCancellationRequested) session.Token.ThrowIfCancellationRequested();
                        session.CancelAfter(AutomaticRouteSetup.Budget);
                        await refresh(peer, stream, RequireRefreshScope, session.Token).ConfigureAwait(false);
                    }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && session.IsCancellationRequested) { }
            catch (Exception error) when (error is AuthenticationException or InvalidDataException or IOException or SocketException ||
                (network is null && AutomaticRouteSetup.IsRouteFailure(error)))
            {
                token.ThrowIfCancellationRequested();
                // A rejected or disconnected peer does not close either listener or change trust.
            }

            IReadOnlyList<PairingEndpoint> Current() => current(endpoint);

            void RequireRefreshScope()
            {
                session.Token.ThrowIfCancellationRequested();
                // Current also rechecks Windows ingress isolation; an already open TCP socket
                // does not prove that the selected interface is still isolated.
                try
                {
                    if (peer.Client.LocalEndPoint is IPEndPoint local && peer.Client.RemoteEndPoint is IPEndPoint remote &&
                        PairingNetwork.AllowsPeer(endpoint, local.Address, remote.Address, Current())) return;
                }
                catch (Exception error) when (error is PairingEndpointException or NetworkInformationException)
                { throw new ConnectionUnavailableException("The listener lost its selected network scope. Saved routes were kept.", error); }
                throw new ConnectionUnavailableException("The listener lost its selected network scope. Saved routes were kept.");
            }

            bool IsEnrolled(string fingerprint)
            {
                if (session.IsCancellationRequested) return false;
                var active = Current();
                bool scoped = exactSource is null ? active.Any(e => PairingNetwork.SameEndpoint(e, endpoint)) :
                    peer.Client.LocalEndPoint is IPEndPoint local && peer.Client.RemoteEndPoint is IPEndPoint remote &&
                    exactSource.Equals(remote.Address) && PairingNetwork.AllowsPeer(endpoint, local.Address, remote.Address, active);
                return scoped && isEnrolled(fingerprint);
            }
        }
    }
}