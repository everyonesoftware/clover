using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace Storage.Service.Pairing;

internal static class TrustedRouteTransport
{
    private static readonly TimeSpan ConnectBudget = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan TlsBudget = TimeSpan.FromSeconds(5);

    internal static async Task CheckAsync(ConnectionRoute route, PairingEndpoint? selected, X509Certificate2 identity,
        TrustRecord peer, Func<PairingMode, IReadOnlyList<PairingEndpoint>> inventory, CancellationToken ct)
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
                throw new PairingEndpointException("The adapter changed during the connection check. Try again on the intended transport.");
            // No catch-and-fallback for TLS identity, ALPN or application reply errors.
            await TrustedConnectionProtocol.CheckAsync(socket, identity, peer.NetworkId, peer.Fingerprint, ct, TlsBudget)
                .ConfigureAwait(false);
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