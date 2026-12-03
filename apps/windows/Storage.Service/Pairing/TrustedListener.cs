using System.Net.Sockets;
using System.Net.NetworkInformation;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Storage.Service.Pairing;

internal static class TrustedListener
{
    internal static async Task RunAsync(PairingState state, IReadOnlyList<PairingEndpoint> endpoints, int port,
        Func<PairingEndpoint, IReadOnlyList<PairingEndpoint>> current, Action ready, CancellationToken ct,
        Func<TcpListener, PairingEndpoint, Func<IReadOnlyList<PairingEndpoint>>, CancellationToken, Task<TcpClient>>? accept = null,
        TrustRecord? target = null)
    {
        ct.ThrowIfCancellationRequested();
        if (endpoints.Count is < 1 or > 2 || endpoints.Any(e => !Enum.IsDefined(e.Mode)) ||
            endpoints.Select(e => e.Mode).Distinct().Count() != endpoints.Count ||
            endpoints.Select(e => e.Scope.Address).Distinct().Count() != endpoints.Count || port is < 1 or > 65535)
            throw new PairingEndpointException("Choose one address per selected transport and a valid TCP port.");
        using var identity = state.OpenIdentity(out var enrolled, requireEnrollment: true);
        if (target is null && enrolled.Any(peer => peer.IsCoordinator))
            throw new IOException("Open the trusted listener on your Storage network’s coordinator.");
        var network = target?.NetworkId ?? PairingState.HostedNetworkId(identity);
        string fingerprint = identity.GetCertHashString(HashAlgorithmName.SHA256);
        var generation = target is null ? null : state.WithPeer(target, (_, _, gen) => gen);
        accept ??= PairingDiscovery.AcceptSelectedAsync;
        var bound = new List<(PairingEndpoint Endpoint, TcpListener Listener)>();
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
                accept, lifetime.Token)).ToArray();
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

    internal static async Task RunAutomaticAsync(IReadOnlyList<PairingEndpoint> candidates, X509Certificate2 identity,
        Guid network, Func<string, bool> isEnrolled, Func<PairingEndpoint, IReadOnlyList<PairingEndpoint>> current,
        Func<IReadOnlyList<ConnectionRoute>, CancellationToken, Task> exchange, CancellationToken ct)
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
                    if (bound.Any(item => item.Endpoint.Mode == endpoint.Mode || item.Endpoint.Scope.Address.Equals(endpoint.Scope.Address)) ||
                        !current(endpoint).Any(e => PairingNetwork.SameEndpoint(e, endpoint))) continue;
                    bound.Add((endpoint, PairingDiscovery.ListenManual(endpoint, AutomaticRouteSetup.Port)));
                }
                catch (Exception error) when (error is SocketException or PairingEndpointException or NetworkInformationException) { }
            }
            loops.AddRange(bound.Select(item => ServeAsync(item.Listener, item.Endpoint, identity, network, current, isEnrolled,
                PairingDiscovery.AcceptSelectedAsync, lifetime.Token, automatic: true)));
            var routes = bound.Select(item => new ConnectionRoute(item.Endpoint.Mode, item.Endpoint.Scope.Address.ToString(),
                AutomaticRouteSetup.Port)).ToArray();
            exchanging = exchange(routes, lifetime.Token);
            // A listening socket failure ends the optional phase; a refused TLS peer doesn't.
            await (await Task.WhenAny(loops.Append(exchanging)).ConfigureAwait(false)).ConfigureAwait(false);
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            foreach (var item in bound) item.Listener.Dispose();
            try { await Task.WhenAll(exchanging is null ? loops : loops.Append(exchanging)).ConfigureAwait(false); }
            catch { /* Observe cancellation and faults without replacing the original outcome. */ }
        }
    }

    private static async Task ServeAsync(TcpListener listener, PairingEndpoint endpoint, X509Certificate2 identity, Guid network,
        Func<PairingEndpoint, IReadOnlyList<PairingEndpoint>> current, Func<string, bool> isEnrolled,
        Func<TcpListener, PairingEndpoint, Func<IReadOnlyList<PairingEndpoint>>, CancellationToken, Task<TcpClient>> accept,
        CancellationToken token, bool automatic = false)
    {
        while (true)
        {
            // On an adapter that loses isolation during setup, never hand a socket to TLS.
            using var peer = await accept(listener, endpoint, Current, token).ConfigureAwait(false);
            using var session = CancellationTokenSource.CreateLinkedTokenSource(token);
            session.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                PairingDiscovery.SetOutgoingInterface(peer.Client, endpoint.Scope.InterfaceIndex);
                if (automatic && endpoint.Mode == PairingMode.Lan) peer.Client.Ttl = 1;
                await TrustedConnectionProtocol.ReplyAsync(peer, identity, network, IsEnrolled, session.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && session.IsCancellationRequested) { }
            catch (Exception error) when (error is AuthenticationException or InvalidDataException or IOException or SocketException)
            {
                token.ThrowIfCancellationRequested();
                // A rejected or disconnected peer does not close either listener or change trust.
            }

            IReadOnlyList<PairingEndpoint> Current() => current(endpoint);

            bool IsEnrolled(string fingerprint) => !session.IsCancellationRequested &&
                Current().Any(e => PairingNetwork.SameEndpoint(e, endpoint)) && isEnrolled(fingerprint);
        }
    }
}