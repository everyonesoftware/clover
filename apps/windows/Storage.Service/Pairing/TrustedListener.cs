using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;

namespace Storage.Service.Pairing;

internal static class TrustedListener
{
    internal static async Task RunAsync(PairingState state, IReadOnlyList<PairingEndpoint> endpoints, int port,
        Func<PairingEndpoint, IReadOnlyList<PairingEndpoint>> current, Action ready, CancellationToken ct,
        Func<TcpListener, PairingEndpoint, Func<IReadOnlyList<PairingEndpoint>>, CancellationToken, Task<TcpClient>>? accept = null)
    {
        ct.ThrowIfCancellationRequested();
        if (endpoints.Count is < 1 or > 2 || endpoints.Any(e => !Enum.IsDefined(e.Mode)) ||
            endpoints.Select(e => e.Mode).Distinct().Count() != endpoints.Count ||
            endpoints.Select(e => e.Scope.Address).Distinct().Count() != endpoints.Count || port is < 1 or > 65535)
            throw new PairingEndpointException("Choose one address per selected transport and a valid TCP port.");
        using var identity = state.OpenIdentity(out var enrolled, requireEnrollment: true);
        if (enrolled.Any(peer => peer.IsCoordinator))
            throw new IOException("Open the trusted listener on your Storage network’s coordinator.");
        var network = PairingState.HostedNetworkId(identity);
        string fingerprint = identity.GetCertHashString(HashAlgorithmName.SHA256);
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
            var loops = bound.Select(item => ServeAsync(item.Listener, item.Endpoint, lifetime.Token)).ToArray();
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

        async Task ServeAsync(TcpListener listener, PairingEndpoint endpoint, CancellationToken token)
        {
            while (true)
            {
                using var peer = await accept(listener, endpoint, () => current(endpoint), token).ConfigureAwait(false);
                using var session = CancellationTokenSource.CreateLinkedTokenSource(token);
                session.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    PairingDiscovery.SetOutgoingInterface(peer.Client, endpoint.Scope.InterfaceIndex);
                    await TrustedConnectionProtocol.ReplyAsync(peer, identity, network, IsEnrolled, session.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && session.IsCancellationRequested) { }
                catch (Exception error) when (error is AuthenticationException or InvalidDataException or IOException or SocketException)
                {
                    token.ThrowIfCancellationRequested();
                    // A rejected or disconnected peer does not close either listener or change trust.
                }

                bool IsEnrolled(string peerFingerprint)
                {
                    if (session.IsCancellationRequested || !IsCurrent(endpoint)) return false;
                    using var active = state.OpenIdentity(out var peers, requireEnrollment: true);
                    return active.GetCertHashString(HashAlgorithmName.SHA256) == fingerprint &&
                        peers.Any(p => !p.IsCoordinator && p.Fingerprint == peerFingerprint && p.NetworkId == network);
                }
            }
        }
    }
}