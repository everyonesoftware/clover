using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace Clover.Service.Pairing;

internal static class TrustedRouteTransport
{
    private static readonly TimeSpan ConnectBudget = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan TlsBudget = TimeSpan.FromSeconds(5);

    internal static async Task CheckPeerAsync(ConnectionRoute route, PairingEndpoint endpoint, X509Certificate2 identity,
        PairingPeer peer, Func<PairingEndpoint, IReadOnlyList<PairingEndpoint>> current, CancellationToken ct)
    {
        if (route.Mode != endpoint.Mode || !AutomaticRouteSetup.ValidRoutes(new[] { route }))
            throw new PairingEndpointException("Invalid advertised peer endpoint.");
        using var socket = await PairingDiscovery.ConnectAsync(route.Host, () => Current() ? new[] { endpoint.Scope } : Array.Empty<PairingLanScope>(),
            route.Port, ConnectBudget, ct, route.Mode).ConfigureAwait(false);
        if (!Current() || socket.Client.LocalEndPoint is not IPEndPoint local ||
            !endpoint.Scope.Address.Equals(local.Address) || socket.Client.RemoteEndPoint is not IPEndPoint remote ||
            remote.Address.ToString() != route.Host || remote.Port != route.Port)
            throw new ConnectionUnavailableException("The peer check lost its scoped connection.");
        await TrustedConnectionProtocol.CheckPeerAsync(socket, identity, peer.Fingerprint, ct, TlsBudget).ConfigureAwait(false);
        if (!Current()) throw new ConnectionUnavailableException("The selected interface changed during peer verification.");

        bool Current() => current(endpoint).Any(active => PairingNetwork.SameEndpoint(active, endpoint));
    }

    internal static async Task CheckAsync(ConnectionRoute route, PairingEndpoint? selected, X509Certificate2 identity,
        TrustRecord peer, Func<PairingMode, IReadOnlyList<PairingEndpoint>> inventory, CancellationToken ct,
        Func<TcpClient, Stream, Action, CancellationToken, Task>? refresh = null)
    {
        ct.ThrowIfCancellationRequested();
        // Callers supply a current enrollment snapshot, never a wire-provided identity.
        if (!Enum.IsDefined(route.Mode) || (selected is not null && selected.Mode != route.Mode))
            throw new PairingEndpointException("Choose a route to the paired device on the selected transport.");
        // Check LAN availability before DNS. The shared connector validates Tailscale input
        // before checking the adapter, and never resolves names in that mode.
        if (route.Mode == PairingMode.Lan) _ = CurrentScopes();
        TcpClient socket;
        try
        {
            socket = await PairingDiscovery.ConnectAsync(route.Host, CurrentScopes, route.Port, ConnectBudget, ct, route.Mode)
                .ConfigureAwait(false);
        }
        catch (NoScopedPairingRouteException error) when (selected is null)
        {
            // The saved destination is not reachable on this network (e.g. after changing Wi-Fi).
            // Never connect through another interface; automatic checks can try a separately saved route.
            ct.ThrowIfCancellationRequested();
            throw new ConnectionUnavailableException("The saved endpoint has no route on the current network.", error);
        }
        catch (Exception error) when (error is SocketException or TimeoutException)
        {
            ct.ThrowIfCancellationRequested();
            throw new ConnectionUnavailableException("Couldn't reach the coordinator on this route. Check the listener, network and port.", error);
        }
        using (socket)
        {
            if (socket.Client.LocalEndPoint is not IPEndPoint local || !CurrentScopes().Any(scope => scope.Address.Equals(local.Address)))
                throw new ConnectionUnavailableException("The adapter changed during the connection check. Try again on the intended transport.");
            // No catch-and-fallback for TLS identity, ALPN or application reply errors.
            await TrustedConnectionProtocol.CheckAsync(socket, identity, peer.NetworkId, peer.Fingerprint, ct, TlsBudget,
                    refresh is null ? null : (stream, token) => refresh(socket, stream, RequireRefreshScope, token))
                .ConfigureAwait(false);

            void RequireRefreshScope()
            {
                ct.ThrowIfCancellationRequested();
                // Outgoing refresh does not accept traffic on a listener; revalidate the
                // source interface and the connected destination against its current scope.
                try
                {
                    if (socket.Client.RemoteEndPoint is IPEndPoint remote && CurrentScopes().Any(scope =>
                        scope.Address.Equals(local.Address) && !scope.Address.Equals(remote.Address) &&
                        (route.Mode == PairingMode.Lan ? scope.ContainsHost(remote.Address) : PairingNetwork.IsTailscaleDevice(remote.Address)))) return;
                }
                catch (NetworkInformationException error)
                { throw new ConnectionUnavailableException("The selected adapter could not be checked. Saved routes were kept.", error); }
                throw new ConnectionUnavailableException("The selected adapter changed during route refresh. Saved routes were kept.");
            }
        }

        IReadOnlyList<PairingLanScope> CurrentScopes()
        {
            var current = inventory(route.Mode);
            if (selected is not null)
            {
                if (!current.Any(endpoint => PairingNetwork.SameEndpoint(endpoint, selected)))
                    throw new ConnectionUnavailableException("The selected adapter or address is no longer available.");
                return new[] { selected.Scope };
            }
            if (current.Count == 0 || (route.Mode == PairingMode.Tailscale && current.Count != 1))
                throw new ConnectionUnavailableException(route.Mode == PairingMode.Lan ? "No LAN adapter is available."
                    : "No unique Tailscale address is available.");
            return current.Select(endpoint => endpoint.Scope).ToArray();
        }
    }
}