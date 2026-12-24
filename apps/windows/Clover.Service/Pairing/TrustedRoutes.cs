using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Clover.Service.Pairing;

internal sealed record ConnectionRoute(PairingMode Mode, string Host, int Port)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool OverviewOnly { get; init; }
}
internal sealed record CoordinatorRoutes(TrustRecord Coordinator, IReadOnlyList<ConnectionRoute> Routes);
internal sealed record PeerRoutes(IReadOnlyList<ConnectionRoute> Routes, bool CanAdd, IReadOnlyList<string>? ManualIps = null);

internal sealed class OverviewIpException(string message) : IOException(message);

// Overview verification proves its own ALPN and port, not a temporary check.
internal static class RecoveredRoutes
{
    internal static bool Valid(ConnectionRoute route) => route.OverviewOnly && route.Port == PairingDiscovery.OverviewPort &&
        System.Net.IPAddress.TryParse(route.Host, out var ip) && route.Host == ip.ToString() &&
        route.Mode == PairingMode.Lan && PairingLanScope.TryCreate(ip, 31, 1, out _);

    internal static bool ValidSet(IReadOnlyCollection<ConnectionRoute>? routes, Func<ConnectionRoute, bool> check) =>
        routes is { Count: <= 8 } && routes.All(r => r is not null &&
            (r.Mode == PairingMode.Retired || (r.OverviewOnly ? Valid(r) : check(r)))) &&
        routes.Distinct().Count() == routes.Count && routes.GroupBy(r => r.Mode).All(group =>
            group.Count() <= 4 && group.Count(r => !r.OverviewOnly) <= 1);

    internal static ConnectionRoute[] Prefer(ConnectionRoute verified, IReadOnlyCollection<ConnectionRoute> saved)
    {
        var previous = saved.Where(r => r.Mode == verified.Mode && r != verified).ToArray();
        var check = verified.OverviewOnly ? previous.Where(r => !r.OverviewOnly).ToArray() : [];
        return [verified, .. check, .. previous.Where(r => r.OverviewOnly).Take(3 - check.Length),
            .. saved.Where(r => r.Mode != verified.Mode)];
    }
}

// This file contains preferences, never authority. PairingManager serializes route mutations and enrollment.
internal sealed class TrustedRoutes(string directory, PairingState state,
    Func<ConnectionRoute, PairingEndpoint?, X509Certificate2, TrustRecord, CancellationToken, Task> check)
{
    internal const string OlderPairingNotice = "Delete this pairing and pair again with current versions to add routes.";
    private sealed record SavedRoutes(string LocalFingerprint, string CoordinatorFingerprint, Guid Network, ConnectionRoute[] Routes);
    internal CoordinatorRoutes List()
    {
        using var identity = OpenCoordinator(out var peer, out _);
        return new(peer, ListForPeer(peer).Routes);
    }

    internal IReadOnlyList<ConnectionRoute> List(TrustRecord peer) => ListForPeer(peer).Routes;

    internal PeerRoutes ListForPeer(TrustRecord peer) => state.WithPeer(peer, (identity, current, generation) =>
        state.ReadIpPreferences(identity, current.Fingerprint, current.NetworkId, generation)
            .Apply(Read(identity, current, generation), SupportsRoutes(current, generation)));

    private static bool SupportsRoutes(TrustRecord peer, Guid? generation) => peer.IsCoordinator || generation.HasValue;

    internal bool IsCurrent(X509Certificate2 identity, TrustRecord peer, Guid? generation) =>
        state.WithPeer(peer, (active, _, current) => current == generation && Fingerprint(active) == Fingerprint(identity));

    internal async Task CheckAndSaveAsync(ConnectionRoute route, X509Certificate2 identity, TrustRecord peer,
        Guid? generation, CancellationToken ct, PairingEndpoint? selected = null)
    {
        await VerifyAsync(route, identity, peer, generation, ct, selected).ConfigureAwait(false);
        PublishVerified(new[] { route }, identity, peer, generation, ct,
            () => state.ReadIpPreferences(identity, peer.Fingerprint, peer.NetworkId, generation).RequireAutomatic(route.Host));
    }

    internal async Task VerifyAsync(ConnectionRoute route, X509Certificate2 identity, TrustRecord peer,
        Guid? generation, CancellationToken ct, PairingEndpoint? selected = null)
    {
        ct.ThrowIfCancellationRequested();
        if (route.Mode != PairingMode.Lan) throw new PairingEndpointException("Only local network connections are supported.");
        if (!SupportsRoutes(peer, generation)) throw new PairingEndpointException(OlderPairingNotice);
        state.WithPeer(peer, (active, current, currentGeneration) =>
        {
            if (currentGeneration != generation || Fingerprint(active) != Fingerprint(identity)) throw ChangedPeer();
            state.ReadIpPreferences(active, current.Fingerprint, current.NetworkId, currentGeneration).RequireAutomatic(route.Host);
            return true;
        });
        await check(route, selected, identity, peer, ct).ConfigureAwait(false);
    }

    internal int PublishVerified(IReadOnlyCollection<ConnectionRoute> verified, X509Certificate2 identity, TrustRecord peer,
        Guid? generation, CancellationToken ct, Action? requireScope = null)
    {
        return state.WithPeer(peer, (active, current, activeGeneration) =>
        {
            if (generation != activeGeneration || Fingerprint(active) != Fingerprint(identity)) throw ChangedPeer();
            ct.ThrowIfCancellationRequested();
            if (verified.Any(route => route.Mode != PairingMode.Lan)) throw new InvalidDataException("Invalid verified LAN route.");
            var preferences = state.ReadIpPreferences(active, current.Fingerprint, current.NetworkId, activeGeneration);
            verified = verified.Where(route => !preferences.Suppressed.Contains(route.Host)).ToArray();
            if (verified.Count == 0)
            {
                requireScope?.Invoke();
                return 0;
            }
            var saved = Read(active, current, activeGeneration);
            Publish(active, current, activeGeneration, verified.Aggregate(saved, (kept, route) => RecoveredRoutes.Prefer(route, kept)), ct, requireScope);
            return verified.Count;
        });
    }

    internal void PublishOverview(ConnectionRoute verified, X509Certificate2 identity, TrustRecord peer,
        Guid? generation, CancellationToken ct, Action requireScope) => state.WithPeer(peer, (active, current, currentGeneration) =>
    {
        if (!SupportsRoutes(current, currentGeneration) || generation != currentGeneration || Fingerprint(active) != Fingerprint(identity))
            throw ChangedPeer();
        if (!RecoveredRoutes.Valid(verified)) throw new InvalidDataException("Invalid verified overview route.");
        ct.ThrowIfCancellationRequested();
        state.ReadIpPreferences(active, current.Fingerprint, current.NetworkId, currentGeneration).RequireAutomatic(verified.Host);
        var saved = Read(active, current, currentGeneration);
        var updated = RecoveredRoutes.Prefer(verified, saved);
        if (!saved.SequenceEqual(updated)) Publish(active, current, currentGeneration, updated, ct, requireScope);
        else requireScope();
        return true;
    });

    internal async Task<ConnectionRoute> AddAsync(PairingMode mode, string address, int port, PairingEndpoint? endpoint,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (mode != PairingMode.Lan || (endpoint is not null && endpoint.Mode != mode))
            throw new ArgumentException("Choose a LAN adapter for this route.");
        var parsed = PairingDiscovery.ParseManualAddress(address, port, mode);
        var route = new ConnectionRoute(mode, parsed.Host, parsed.Port);
        using var identity = OpenCoordinator(out var peer, out var generation);
        await CheckAndSaveAsync(route, identity, peer, generation, ct, endpoint).ConfigureAwait(false);
        return route;
    }

    internal async Task<ConnectionRoute> TestAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var identity = OpenCoordinator(out var peer, out var generation);
        return await TestAsync(identity, peer, generation, ct).ConfigureAwait(false);
    }

    internal async Task<ConnectionRoute> TestAsync(TrustRecord target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var snapshot = state.WithPeer(target, (identity, peer, generation) => (new X509Certificate2(identity), peer, generation));
        using var active = snapshot.Item1;
        return await TestAsync(active, snapshot.peer, snapshot.generation, ct).ConfigureAwait(false);
    }

    private async Task<ConnectionRoute> TestAsync(X509Certificate2 identity, TrustRecord peer, Guid? generation, CancellationToken ct)
    {
        var routes = state.WithPeer(peer, (active, current, currentGeneration) => currentGeneration != generation || Fingerprint(active) != Fingerprint(identity)
            ? throw ChangedPeer() : state.ReadIpPreferences(active, current.Fingerprint, current.NetworkId, currentGeneration)
                .Apply(Read(active, current, currentGeneration), false).Routes.Where(route => !route.OverviewOnly).ToArray());
        if (routes.Length == 0) throw new ConnectionUnavailableException("No connections are saved. Add a connection first.");
        foreach (var route in routes)
        {
            ct.ThrowIfCancellationRequested();
            if (!ListForPeer(peer).Routes.Contains(route)) continue;
            try { await check(route, null, identity, peer, ct).ConfigureAwait(false); }
            catch (ConnectionUnavailableException) { continue; }
            ct.ThrowIfCancellationRequested();
            if (!IsCurrent(identity, peer, generation)) throw ChangedPeer();
            if (!ListForPeer(peer).Routes.Contains(route)) continue;
            return route;
        }
        ct.ThrowIfCancellationRequested();
        throw new ConnectionUnavailableException("No saved route could reach the paired device. Check that its temporary listener is open.");
    }

    internal void Remove(ConnectionRoute route, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var identity = OpenCoordinator(out var peer, out var generation);
        var saved = Read(identity, peer, generation);
        if (route.Mode == PairingMode.Lan && saved.Contains(route)) Write(identity, peer, generation, [.. saved.Where(r => r != route)], ct);
    }

    internal void Remove(TrustRecord target, ConnectionRoute route, CancellationToken ct) => state.WithPeer(target, (identity, peer, generation) =>
    {
        ct.ThrowIfCancellationRequested();
        var saved = Read(identity, peer, generation);
        if (route.Mode == PairingMode.Lan && saved.Contains(route)) Publish(identity, peer, generation, [.. saved.Where(r => r != route)], ct);
        return true;
    });

    private X509Certificate2 OpenCoordinator(out TrustRecord coordinator, out Guid? generation)
    {
        var identity = state.OpenIdentity(out var known, out generation, requireEnrollment: true);
        if (known.SingleOrDefault(p => p.IsCoordinator) is { } peer)
        {
            coordinator = peer;
            return identity;
        }
        identity.Dispose();
        throw new IOException("Only a joined device can save connections to a coordinator.");
    }

    private static IOException ChangedPeer() => new("The enrolled peer or local device identity changed during the check.");

    private ConnectionRoute[] Read(X509Certificate2 identity, TrustRecord peer, Guid? generation)
    {
        if (!SupportsRoutes(peer, generation)) return [];
        try
        {
            string path = RoutePath(peer, generation);
            var saved = JsonSerializer.Deserialize<SavedRoutes>(PairingFiles.Read(path, 8 * 1024));
            if (saved is null || saved.LocalFingerprint != Fingerprint(identity) || saved.CoordinatorFingerprint != peer.Fingerprint ||
                saved.Network != peer.NetworkId || saved.Routes is not { } routes ||
                !RecoveredRoutes.ValidSet(routes, route => route.Mode == PairingMode.Lan && ValidEndpoint(route)))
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
            var parsed = PairingDiscovery.ParseManualAddress(route.Host, route.Port);
            return parsed.Host == route.Host && parsed.Port == route.Port;
        }
        catch (ArgumentException) { return false; }
    }

    private void Write(X509Certificate2 identity, TrustRecord peer, Guid? generation, ConnectionRoute[] routes, CancellationToken ct) =>
        state.WithPeer(peer, (active, current, activeGeneration) =>
        {
            if (generation != activeGeneration || Fingerprint(active) != Fingerprint(identity)) throw ChangedPeer();
            Publish(active, current, activeGeneration, routes, ct);
            return true;
        });

    private void Publish(X509Certificate2 identity, TrustRecord peer, Guid? generation, ConnectionRoute[] routes, CancellationToken ct,
        Action? requireScope = null)
    {
        var updated = JsonSerializer.SerializeToUtf8Bytes(new SavedRoutes(Fingerprint(identity), peer.Fingerprint, peer.NetworkId, routes));
        PairingFiles.Write(RoutePath(peer, generation), updated, replace: true, ct, beforePublish: requireScope);
    }

    private string RoutePath(TrustRecord peer, Guid? generation) => peer.IsCoordinator ? PairingState.RoutePath(directory, generation) :
        PairingState.HostedRoutePath(directory, generation ?? throw ChangedPeer());

    private static string Fingerprint(X509Certificate2 identity) => identity.GetCertHashString(HashAlgorithmName.SHA256);
}
