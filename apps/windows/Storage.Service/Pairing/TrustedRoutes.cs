using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Storage.Service.Pairing;

internal sealed record ConnectionRoute(PairingMode Mode, string Host, int Port);
internal sealed record CoordinatorRoutes(TrustRecord Coordinator, IReadOnlyList<ConnectionRoute> Routes);

// This file contains preferences, never authority. PairingManager serializes route mutations and enrollment.
internal sealed class TrustedRoutes(string directory, PairingState state,
    Func<ConnectionRoute, PairingEndpoint?, X509Certificate2, TrustRecord, CancellationToken, Task> check)
{
    private sealed record SavedRoutes(string LocalFingerprint, string CoordinatorFingerprint, Guid Network, ConnectionRoute[] Routes);
    private readonly string path = Path.Combine(directory, "connection-routes.json");

    internal CoordinatorRoutes List()
    {
        using var identity = OpenCoordinator(out var peer);
        return new(peer, Read(identity, peer));
    }

    internal async Task<ConnectionRoute> AddAsync(PairingMode mode, string address, int port, PairingEndpoint? endpoint,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(mode) || (endpoint is not null && endpoint.Mode != mode))
            throw new ArgumentException("Choose a LAN or Tailscale adapter for this route.");
        var parsed = PairingDiscovery.ParseManualAddress(address, port, mode);
        var route = new ConnectionRoute(mode, parsed.Host, parsed.Port);
        using var identity = OpenCoordinator(out var peer);
        var saved = Read(identity, peer);
        await check(route, endpoint, identity, peer, ct).ConfigureAwait(false);
        Write(identity, peer, [.. saved.Where(r => r.Mode != mode), route], ct);
        return route;
    }

    internal async Task<ConnectionRoute> TestAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var identity = OpenCoordinator(out var peer);
        var routes = Read(identity, peer);
        if (routes.Length == 0) throw new ConnectionUnavailableException("No connections are saved. Add a connection first.");
        foreach (var route in routes.OrderBy(r => r.Mode == PairingMode.Lan ? 0 : 1))
        {
            ct.ThrowIfCancellationRequested();
            try { await check(route, null, identity, peer, ct).ConfigureAwait(false); }
            catch (ConnectionUnavailableException) { continue; }
            ct.ThrowIfCancellationRequested();
            VerifyCurrent(identity, peer);
            return route;
        }
        ct.ThrowIfCancellationRequested();
        throw new ConnectionUnavailableException("No saved route could reach the coordinator. Check that its temporary listener is open.");
    }

    internal void Remove(ConnectionRoute route, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var identity = OpenCoordinator(out var peer);
        var saved = Read(identity, peer);
        if (saved.Contains(route)) Write(identity, peer, [.. saved.Where(r => r != route)], ct);
    }

    private X509Certificate2 OpenCoordinator(out TrustRecord coordinator)
    {
        var identity = state.OpenIdentity(out var known, requireEnrollment: true);
        if (known.SingleOrDefault(p => p.IsCoordinator) is { } peer)
        {
            coordinator = peer;
            return identity;
        }
        identity.Dispose();
        throw new IOException("Only a joined device can save connections to a coordinator.");
    }

    private void VerifyCurrent(X509Certificate2 active, TrustRecord peer)
    {
        using var identity = OpenCoordinator(out var current);
        if (Fingerprint(active) != Fingerprint(identity) || peer.Fingerprint != current.Fingerprint || peer.NetworkId != current.NetworkId)
            throw new IOException("The enrolled coordinator or local device identity changed during the check.");
    }

    private ConnectionRoute[] Read(X509Certificate2 identity, TrustRecord peer)
    {
        try
        {
            var saved = JsonSerializer.Deserialize<SavedRoutes>(PairingFiles.Read(path, 8 * 1024));
            if (saved is null || saved.LocalFingerprint != Fingerprint(identity) || saved.CoordinatorFingerprint != peer.Fingerprint ||
                saved.Network != peer.NetworkId || saved.Routes is not { Length: <= 2 } routes ||
                routes.Any(route => route is null || !Enum.IsDefined(route.Mode) || !ValidEndpoint(route)) ||
                routes.Select(route => route.Mode).Distinct().Count() != routes.Length)
                throw new IOException("Saved connections do not match the current pairing or have invalid endpoints.");
            return routes;
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        catch (JsonException error) { throw new IOException("Saved connections could not be read.", error); }
    }

    private static bool ValidEndpoint(ConnectionRoute route)
    {
        try
        {
            // Keep old hostname routes visible and removable; the transport rejects them before connecting.
            var parsed = PairingDiscovery.ParseManualAddress(route.Host, route.Port);
            return parsed.Host == route.Host && parsed.Port == route.Port;
        }
        catch (ArgumentException) { return false; }
    }

    private void Write(X509Certificate2 identity, TrustRecord peer, ConnectionRoute[] routes, CancellationToken ct)
    {
        VerifyCurrent(identity, peer);
        var updated = JsonSerializer.SerializeToUtf8Bytes(new SavedRoutes(Fingerprint(identity), peer.Fingerprint, peer.NetworkId, routes));
        ct.ThrowIfCancellationRequested();
        PairingFiles.Write(path, updated, replace: true);
    }

    private static string Fingerprint(X509Certificate2 identity) => identity.GetCertHashString(HashAlgorithmName.SHA256);
}
