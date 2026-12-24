using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Clover.Service.Pairing;

internal sealed record TrustRecord(string Name, string Fingerprint, Guid NetworkId, bool IsCoordinator);

internal sealed class PairingState(string directory, Func<bool, X509Certificate2> openIdentity)
{
    private sealed record SavedTrust(string LocalFingerprint, List<TrustRecord> Peers,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? RouteGeneration = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, Guid>? HostedRouteGenerations = null);
    private sealed record SavedPeerEnrollments(string LocalFingerprint, List<PairingPeer> Peers,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, Guid>? RouteGenerations = null);
    private sealed record SavedPeerRoutes(string LocalFingerprint, string PeerFingerprint, Guid Generation, ConnectionRoute[] Routes);
    private const int MaxRecords = 64;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonSerializerOptions PeerJson = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };
    // One per-user Service process owns the files. Serialize mutations even when
    // it opens more than one state object for the same profile.
    private static readonly object gate = new();
    private readonly string path = Path.Combine(directory, "peers.json");
    private readonly string peerPath = Path.Combine(directory, "peer-enrollments.json");

    internal static Guid HostedNetworkId(X509Certificate2 identity) =>
        new(identity.GetCertHash(HashAlgorithmName.SHA256).AsSpan(0, 16));

    internal IReadOnlyList<PairingPeer> ListPeerEnrollments()
    {
        lock (gate)
        {
            var saved = LoadPeerEnrollments();
            if (saved is null) return [];
            using var identity = openIdentity(false);
            ValidateLocalFingerprint(saved.LocalFingerprint, identity);
            if (saved.Peers.Count != 0 && Load() is { } legacy)
            {
                ValidateBinding(legacy, identity);
                ValidateSeparateTrust(legacy.Peers, saved.Peers);
            }
            return saved.Peers;
        }
    }

    // Hold the enrollment gate through graph authorization and publication. A
    // local unpair cannot interleave with a statement merge or counter advance.
    internal T WithPairedLanRoots<T>(Func<X509Certificate2, IReadOnlyList<PairingPeer>, T> use)
    {
        lock (gate)
        {
            var saved = LoadPeerEnrollments();
            using var identity = openIdentity(false);
            if (saved is null) return use(identity, []);
            ValidateLocalFingerprint(saved.LocalFingerprint, identity);
            if (saved.Peers.Count != 0 && Load() is { } legacy)
            {
                ValidateBinding(legacy, identity);
                ValidateSeparateTrust(legacy.Peers, saved.Peers);
            }
            return use(identity, saved.Peers);
        }
    }

    internal Guid SavePeerEnrollment(PairingPeer peer, X509Certificate2 identity, CancellationToken ct, Action? beforePublish = null)
    {
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            var saved = LoadPeerEnrollments();
            var legacy = Load();
            using var persisted = openIdentity(false);
            if (saved is not null) ValidateLocalFingerprint(saved.LocalFingerprint, persisted);
            if (legacy is not null) ValidateBinding(legacy, persisted);
            string fingerprint = identity.GetCertHashString(HashAlgorithmName.SHA256);
            if (!persisted.HasPrivateKey || fingerprint != persisted.GetCertHashString(HashAlgorithmName.SHA256))
                throw new IOException("The local Clover device identity changed during pairing.");
            var peers = saved?.Peers ?? [];
            peers.RemoveAll(p => p.Fingerprint == peer.Fingerprint);
            peers.Add(peer);
            var generations = saved?.RouteGenerations ?? new Dictionary<string, Guid>(StringComparer.Ordinal);
            if (!generations.TryGetValue(peer.Fingerprint, out var generation))
                generations.Add(peer.Fingerprint, generation = Guid.NewGuid());
            var updated = new SavedPeerEnrollments(fingerprint, peers, generations);
            ValidatePeerEnrollments(updated);
            if (legacy is not null) ValidateSeparateTrust(legacy.Peers, peers);
            WritePeerEnrollments(updated, ct, beforePublish);
            return generation;
        }
    }

    internal IReadOnlyList<ConnectionRoute> ListPeerRoutes(string fingerprint) =>
        ListPeerRouteDetails(fingerprint).Routes;

    internal PeerRoutes ListPeerRouteDetails(string fingerprint) => WithPeerEnrollment(fingerprint, (identity, generation) =>
        ReadIpPreferences(identity, fingerprint, Guid.Empty, generation).Apply(ReadPeerRoutes(fingerprint), canAdd: false));

    // The legacy and role-free stores share this local-only overlay. Read and write it
    // under the same enrollment gate as trust and automatic route publication.
    internal sealed record IpPreferences(string LocalFingerprint, string PeerFingerprint, Guid Network, Guid? Generation,
        string[] Manual, string[] Suppressed)
    {
        internal PeerRoutes Apply(IEnumerable<ConnectionRoute> automatic, bool canAdd) => new(
            (ConnectionRoute[])[.. Manual.Select(OverviewRoute), .. automatic.Where(r => r.Mode == PairingMode.Lan &&
                !Suppressed.Contains(r.Host) && !(r.OverviewOnly && Manual.Contains(r.Host)))], canAdd, Manual);

        internal void RequireAutomatic(string host)
        {
            if (Suppressed.Contains(host)) throw new OverviewIpException("This IP address was removed on this PC.");
        }
    }

    internal static ConnectionRoute OverviewRoute(string host) =>
        new(PairingMode.Lan, host, PairingDiscovery.OverviewPort) { OverviewOnly = true };

    private const int MaxManualIps = 8, MaxSuppressedIps = 256;

    private string IpPreferencePath(string pin, Guid network, Guid? generation) => Path.Combine(directory, generation is { } id
        ? $"overview-ip-preferences-{id:N}.json" : $"overview-ip-preferences-{network:N}-{pin}.json");

    internal IpPreferences ReadIpPreferences(X509Certificate2 identity, string pin, Guid network, Guid? generation)
    {
        string local = identity.GetCertHashString(HashAlgorithmName.SHA256);
        try
        {
            var saved = JsonSerializer.Deserialize<IpPreferences>(
                PairingFiles.Read(IpPreferencePath(pin, network, generation), 8 * 1024), PeerJson);
            if (saved is null || saved.LocalFingerprint != local || saved.PeerFingerprint != pin || saved.Network != network ||
                saved.Generation != generation || !Valid(saved.Manual, MaxManualIps) || !Valid(saved.Suppressed, MaxSuppressedIps) ||
                saved.Manual.Intersect(saved.Suppressed).Any()) throw new IOException("Saved IP preferences do not match this enrollment.");
            return saved;
        }
        catch (FileNotFoundException) { return new(local, pin, network, generation, [], []); }
        catch (DirectoryNotFoundException) { return new(local, pin, network, generation, [], []); }
        catch (JsonException error) { throw new IOException("Could not read saved IP preferences.", error); }

        static bool Valid(string[]? values, int limit) => values is not null && values.Length <= limit &&
            values.Distinct().Count() == values.Length && values.All(value => value is not null && RecoveredRoutes.Valid(OverviewRoute(value)));
    }

    // The caller holds the enrollment gate and supplies the current aggregate, not a UI snapshot.
    internal void ChangeOverviewIp(X509Certificate2 identity, string pin, Guid network, Guid? generation,
        IReadOnlyList<ConnectionRoute> routes, string? previous, ConnectionRoute? verified, CancellationToken ct, Action requireScope)
    {
        ct.ThrowIfCancellationRequested();
        var preferences = ReadIpPreferences(identity, pin, network, generation);
        if (previous is not null && (!RecoveredRoutes.Valid(OverviewRoute(previous)) || !routes.Any(r => r.Host == previous)))
            throw new OverviewIpException("This IP address is no longer saved.");
        if (verified is not null && (!RecoveredRoutes.Valid(verified) || (verified.Host != previous && routes.Any(r => r.Host == verified.Host))))
            throw new OverviewIpException("This IP address is already saved.");
        var manual = preferences.Manual.Where(ip => ip != previous && ip != verified?.Host).ToList();
        var suppressed = preferences.Suppressed.Where(ip => ip != verified?.Host).ToHashSet(StringComparer.Ordinal);
        if (previous is not null && previous != verified?.Host) suppressed.Add(previous);
        if (verified is not null) manual.Insert(0, verified.Host);
        if (manual.Count > MaxManualIps) throw new OverviewIpException("Too many manual IP addresses. Remove one first.");
        if (suppressed.Count > MaxSuppressedIps) throw new OverviewIpException("Clover cannot remember another removed IP address.");
        var updated = preferences with { Manual = manual.ToArray(), Suppressed = suppressed.Order(StringComparer.Ordinal).ToArray() };
        PairingFiles.Write(IpPreferencePath(pin, network, generation), JsonSerializer.SerializeToUtf8Bytes(updated, PeerJson),
            replace: true, ct, beforePublish: requireScope);
    }

    private IReadOnlyList<ConnectionRoute> ReadPeerRoutes(string fingerprint) =>
        WithPeerEnrollment<IReadOnlyList<ConnectionRoute>>(fingerprint, (identity, generation) =>
        {
            if (generation is not { } id) return [];
            try
            {
                var saved = JsonSerializer.Deserialize<SavedPeerRoutes>(PairingFiles.Read(PeerRoutePath(id), 8 * 1024), PeerJson);
                if (saved is null || saved.LocalFingerprint != identity.GetCertHashString(HashAlgorithmName.SHA256) || saved.PeerFingerprint != fingerprint ||
                    saved.Generation != id || !RecoveredRoutes.ValidSet(saved.Routes, route => AutomaticRouteSetup.ValidRoutes(new[] { route })))
                    throw new IOException("Saved routes do not match this peer enrollment.");
                return saved.Routes;
            }
            catch (FileNotFoundException) { return []; }
            catch (DirectoryNotFoundException) { return []; }
            catch (JsonException error) { throw new IOException("Could not read saved peer routes.", error); }
        });

    internal bool IsCurrentPeerEnrollment(PairingPeer peer, X509Certificate2 identity, Guid generation) =>
        WithPeerEnrollment(peer.Fingerprint, (persisted, active) =>
            active == generation && persisted.GetCertHashString(HashAlgorithmName.SHA256) == identity.GetCertHashString(HashAlgorithmName.SHA256));

    internal void PublishPeerRoutes(PairingPeer peer, X509Certificate2 identity, Guid generation,
        IReadOnlyCollection<ConnectionRoute> routes, CancellationToken ct, Action requireScope) =>
        WithPeerEnrollment(peer.Fingerprint, (persisted, active) =>
        {
            string local = persisted.GetCertHashString(HashAlgorithmName.SHA256);
            if (active != generation || local != identity.GetCertHashString(HashAlgorithmName.SHA256))
                throw new IOException("The peer enrollment changed during route verification.");
            ct.ThrowIfCancellationRequested();
            if (!AutomaticRouteSetup.ValidRoutes(routes)) throw new InvalidDataException("Invalid verified peer routes.");
            var preferences = ReadIpPreferences(persisted, peer.Fingerprint, Guid.Empty, generation);
            routes = routes.Where(route => !preferences.Suppressed.Contains(route.Host)).ToArray();
            if (routes.Count == 0) requireScope();
            else PairingFiles.Write(PeerRoutePath(generation), JsonSerializer.SerializeToUtf8Bytes(
                new SavedPeerRoutes(local, peer.Fingerprint, generation,
                    [.. routes, .. ReadPeerRoutes(peer.Fingerprint).Where(r => r.Mode == PairingMode.Retired)]), PeerJson),
                replace: true, ct, beforePublish: requireScope);
            return true;
        });

    private string PeerRoutePath(Guid generation) => Path.Combine(directory, $"role-free-routes-{generation:N}.json");

    internal void PublishPeerOverview(string fingerprint, X509Certificate2 identity, Guid generation,
        ConnectionRoute route, CancellationToken ct, Action requireScope) => WithPeerEnrollment(fingerprint, (persisted, active) =>
    {
        string local = persisted.GetCertHashString(HashAlgorithmName.SHA256);
        if (active != generation || local != identity.GetCertHashString(HashAlgorithmName.SHA256)) throw MissingPeer();
        if (!RecoveredRoutes.Valid(route)) throw new InvalidDataException("Invalid verified overview route.");
        ct.ThrowIfCancellationRequested();
        ReadIpPreferences(persisted, fingerprint, Guid.Empty, generation).RequireAutomatic(route.Host);
        var saved = ReadPeerRoutes(fingerprint);
        var updated = RecoveredRoutes.Prefer(route, saved);
        if (!saved.SequenceEqual(updated)) PairingFiles.Write(PeerRoutePath(generation), JsonSerializer.SerializeToUtf8Bytes(
            new SavedPeerRoutes(local, fingerprint, generation, updated), PeerJson), replace: true, ct, beforePublish: requireScope);
        else requireScope();
        return true;
    });

    internal T WithPeerEnrollment<T>(string fingerprint, Func<X509Certificate2, Guid?, T> use)
    {
        lock (gate)
        {
            var saved = LoadPeerEnrollments() ?? throw MissingPeer();
            if (!saved.Peers.Any(peer => peer.Fingerprint == fingerprint)) throw MissingPeer();
            using var identity = openIdentity(false);
            ValidateLocalFingerprint(saved.LocalFingerprint, identity);
            if (Load() is { } legacy)
            {
                ValidateBinding(legacy, identity);
                ValidateSeparateTrust(legacy.Peers, saved.Peers);
            }
            return use(identity, saved.RouteGenerations?.TryGetValue(fingerprint, out var id) == true ? id : null);
        }
    }

    internal void RemovePeerEnrollment(string fingerprint, CancellationToken ct)
    {
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            var saved = LoadPeerEnrollments() ?? throw MissingPeer();
            using var identity = openIdentity(false);
            ValidateLocalFingerprint(saved.LocalFingerprint, identity);
            if (saved.Peers.RemoveAll(p => p.Fingerprint == fingerprint) == 0) throw MissingPeer();
            Guid retired = Guid.Empty;
            saved.RouteGenerations?.Remove(fingerprint, out retired);
            // Keep even an empty snapshot bound to the persisted identity.
            WritePeerEnrollments(saved, ct);
            if (retired != Guid.Empty) PairingFiles.TryDelete(PeerRoutePath(retired));
            PairingFiles.TryDelete(IpPreferencePath(fingerprint, Guid.Empty, retired == Guid.Empty ? null : retired));
        }
    }

    internal IReadOnlyList<TrustRecord> List()
    {
        lock (gate)
        {
            var saved = Load();
            if (saved is null) return [];
            using var identity = openIdentity(false);
            ValidateBinding(saved, identity);
            return saved.Peers;
        }
    }

    internal X509Certificate2 OpenIdentity(out IReadOnlyList<TrustRecord> peers, bool requireEnrollment = false) =>
        OpenIdentity(out peers, out _, requireEnrollment);

    internal X509Certificate2 OpenIdentity(out IReadOnlyList<TrustRecord> peers, out Guid? routeGeneration, bool requireEnrollment)
    {
        lock (gate)
        {
            var saved = Load();
            if (requireEnrollment && (saved is null || saved.Peers.Count == 0))
                throw new IOException("Pair this device before checking trusted connections.");
            var enrolled = requireEnrollment ? null : LoadPeerEnrollments();
            var identity = openIdentity(saved is null && enrolled is null);
            try
            {
                if (saved is not null) ValidateBinding(saved, identity);
                if (enrolled is not null) ValidateLocalFingerprint(enrolled.LocalFingerprint, identity);
                if (saved is not null && enrolled is not null) ValidateSeparateTrust(saved.Peers, enrolled.Peers);
                peers = saved?.Peers ?? [];
                routeGeneration = saved?.RouteGeneration;
                return identity;
            }
            catch { identity.Dispose(); throw; }
        }
    }

    internal Guid? Save(TrustRecord record, X509Certificate2 sessionIdentity)
    {
        lock (gate)
        {
            var saved = Load();
            // Reopen without creating: the identity used in TLS must still be the
            // persisted identity when we commit, even on the first enrollment.
            using var identity = openIdentity(false);
            if (saved is not null) ValidateBinding(saved, identity);
            string fingerprint = identity.GetCertHashString(HashAlgorithmName.SHA256);
            if (fingerprint != sessionIdentity.GetCertHashString(HashAlgorithmName.SHA256))
                throw new IOException("The local Clover device identity changed during pairing.");
            var enrolled = LoadPeerEnrollments();
            if (enrolled is not null) ValidateLocalFingerprint(enrolled.LocalFingerprint, identity);
            var peers = saved?.Peers ?? [];
            peers.RemoveAll(p => string.Equals(p.Fingerprint, record.Fingerprint, StringComparison.Ordinal));
            peers.Add(record);
            Validate(peers);
            if (enrolled is not null) ValidateSeparateTrust(peers, enrolled.Peers);
            var hosted = saved?.HostedRouteGenerations;
            if (!record.IsCoordinator)
            {
                hosted ??= new(StringComparer.Ordinal);
                hosted.TryAdd(record.Fingerprint, Guid.NewGuid());
            }
            var updated = new SavedTrust(fingerprint, peers, saved?.RouteGeneration, hosted);
            ValidateBinding(updated, identity);
            PairingFiles.Write(path, JsonSerializer.SerializeToUtf8Bytes(updated), replace: true);
            return Generation(updated, record);
        }
    }

    internal void Remove(TrustRecord target, CancellationToken ct)
    {
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            var saved = Load() ?? throw MissingPeer();
            using var identity = openIdentity(false);
            ValidateBinding(saved, identity);
            int index = saved.Peers.FindIndex(peer => peer.Fingerprint == target.Fingerprint &&
                peer.NetworkId == target.NetworkId && peer.IsCoordinator == target.IsCoordinator);
            if (index < 0) throw MissingPeer();

            var removed = saved.Peers[index];
            saved.Peers.RemoveAt(index);
            // This one replacement revokes trust and retires the route namespace.
            // A re-enrollment cannot reuse it, even if physical cleanup fails or never runs.
            var retired = Generation(saved, removed);
            saved.HostedRouteGenerations?.Remove(removed.Fingerprint);
            var updated = removed.IsCoordinator ? saved with { RouteGeneration = Guid.NewGuid() } : saved;
            PairingFiles.Write(path, JsonSerializer.SerializeToUtf8Bytes(updated), replace: true, ct);

            if (removed.IsCoordinator)
            {
                // Cleanup is best effort after publication. Success acknowledges logical revocation,
                // not physical erasure, and cancellation must not undo or misreport the commit.
                PairingFiles.TryDelete(RoutePath(directory, retired));
            }
            else if (retired is { } generation) PairingFiles.TryDelete(HostedRoutePath(directory, generation));
            PairingFiles.TryDelete(IpPreferencePath(removed.Fingerprint, removed.NetworkId, retired));
        }
    }

    internal static string RoutePath(string directory, Guid? generation) =>
        Path.Combine(directory, generation is { } id ? $"connection-routes-{id:N}.json" : "connection-routes.json");

    internal static string HostedRoutePath(string directory, Guid generation) =>
        Path.Combine(directory, $"peer-connection-routes-{generation:N}.json");

    // Serialize route publication with unpair, and use the same check without a
    // publication callback to revalidate TLS admission and the exact reply.
    internal T WithPeer<T>(TrustRecord target, Func<X509Certificate2, TrustRecord, Guid?, T> use)
    {
        lock (gate)
        {
            var saved = Load() ?? throw MissingPeer();
            using var identity = openIdentity(false);
            ValidateBinding(saved, identity);
            var peer = saved.Peers.SingleOrDefault(p => p.Fingerprint == target.Fingerprint &&
                p.NetworkId == target.NetworkId && p.IsCoordinator == target.IsCoordinator) ?? throw MissingPeer();
            return use(identity, peer, Generation(saved, peer));
        }
    }

    private static Guid? Generation(SavedTrust saved, TrustRecord peer) => peer.IsCoordinator ? saved.RouteGeneration :
        saved.HostedRouteGenerations?.TryGetValue(peer.Fingerprint, out var generation) == true ? generation : null;

    private static IOException MissingPeer() => new("The selected device is no longer paired. Refresh the device list.");

    private SavedPeerEnrollments? LoadPeerEnrollments()
    {
        try
        {
            var saved = JsonSerializer.Deserialize<SavedPeerEnrollments>(PairingFiles.Read(peerPath, 128 * 1024), PeerJson);
            if (saved is null) throw new IOException("Invalid peer enrollment list.");
            ValidatePeerEnrollments(saved);
            return saved;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (JsonException error) { throw new IOException("Could not read peer enrollments. Existing state was not changed.", error); }
    }

    private void WritePeerEnrollments(SavedPeerEnrollments saved, CancellationToken ct, Action? beforePublish = null) =>
        PairingFiles.Write(peerPath, JsonSerializer.SerializeToUtf8Bytes(saved, PeerJson), replace: true, ct, beforePublish);

    private static void ValidateSeparateTrust(List<TrustRecord> legacy, List<PairingPeer> enrolled)
    {
        if (legacy.Any(old => enrolled.Any(peer => old.Fingerprint == peer.Fingerprint)))
            throw new IOException("A device cannot be enrolled both as a Clover peer and through a Clover network.");
    }

    private static void ValidatePeerEnrollments(SavedPeerEnrollments saved)
    {
        if (!IsFingerprint(saved.LocalFingerprint) || saved.Peers is null || saved.Peers.Count > MaxRecords)
            throw new IOException("Invalid peer enrollment list.");
        var pins = new HashSet<string>(StringComparer.Ordinal) { saved.LocalFingerprint };
        foreach (var peer in saved.Peers)
            if (peer is null || !IsFingerprint(peer.Fingerprint) || !pins.Add(peer.Fingerprint) || !IsPeerName(peer.Name))
                throw new IOException("Invalid peer enrollment list.");
        if (saved.RouteGenerations is { } generations && (generations.Count > saved.Peers.Count ||
            generations.Any(entry => entry.Value == Guid.Empty || entry.Key == saved.LocalFingerprint || !pins.Contains(entry.Key)) ||
            generations.Values.Distinct().Count() != generations.Count))
            throw new IOException("Invalid peer route generations.");
    }

    private static bool IsFingerprint(string? value) => value is { Length: 64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');

    internal static bool IsPeerName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 128 || value.AsSpan().Trim().Length != value.Length) return false;
        foreach (var rune in value.EnumerateRunes())
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) return false;
        try { return StrictUtf8.GetByteCount(value) <= 128; }
        catch (EncoderFallbackException) { return false; }
    }

    private static void ValidateLocalFingerprint(string expected, X509Certificate2 identity)
    {
        if (!identity.HasPrivateKey || expected != identity.GetCertHashString(HashAlgorithmName.SHA256))
            throw new IOException("Paired devices do not match the local Clover device identity.");
    }

    private SavedTrust? Load()
    {
        try
        {
            var bytes = PairingFiles.Read(path, 128 * 1024);
            var saved = JsonSerializer.Deserialize<SavedTrust>(bytes);
            if (saved?.Peers is null || saved.RouteGeneration == Guid.Empty) throw new IOException("Invalid paired device list.");
            Validate(saved.Peers);
            if (saved.HostedRouteGenerations is { } hosted && (hosted.Count > MaxRecords ||
                hosted.Values.Any(id => id == Guid.Empty) || hosted.Values.Distinct().Count() != hosted.Count ||
                hosted.Keys.Any(pin => !saved.Peers.Any(p => !p.IsCoordinator && p.Fingerprint == pin))))
                throw new IOException("Invalid paired device route generations.");
            return saved;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (JsonException error) { throw new IOException("Could not read paired devices. Existing state was not changed.", error); }
    }

    private static void ValidateBinding(SavedTrust saved, X509Certificate2 identity)
    {
        if (!identity.HasPrivateKey || saved.LocalFingerprint != identity.GetCertHashString(HashAlgorithmName.SHA256))
            throw new IOException("Paired devices do not match the local Clover device identity.");
        if (saved.Peers.Count > 0 && !saved.Peers[0].IsCoordinator && saved.Peers[0].NetworkId != HostedNetworkId(identity))
            throw new IOException("Paired devices do not match the local Clover network identity.");
    }

    private static void Validate(List<TrustRecord> peers)
    {
        if (peers.Count > MaxRecords || peers.Any(p => p is null || p.Name is null || p.Name.Length is < 1 or > 128 ||
                p.Name.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029' || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) ||
                p.NetworkId == Guid.Empty || p.Fingerprint is not { Length: 64 } || p.Fingerprint.Any(c => c is not (>= '0' and <= '9' or >= 'A' and <= 'F'))) ||
            peers.Select(p => p.Fingerprint).Distinct(StringComparer.Ordinal).Count() != peers.Count ||
            peers.Select(p => p.NetworkId).Distinct().Count() > 1 || (peers.Count > 1 && peers.Any(p => p.IsCoordinator)))
            throw new IOException("Invalid paired device state or a different Clover network is already configured.");
    }
}

internal static class PairingFiles
{
    internal static byte[] Read(string path, int limit)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (file.Length <= 0 || file.Length > limit) throw new IOException("Invalid pairing state file size.");
        var bytes = new byte[checked((int)file.Length)];
        file.ReadExactly(bytes);
        if (file.ReadByte() != -1) throw new IOException("Pairing state changed during read.");
        return bytes;
    }

    internal static void Write(string path, ReadOnlySpan<byte> bytes, bool replace, CancellationToken ct = default,
        Action? beforePublish = null)
    {
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }
            beforePublish?.Invoke();
            ct.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: replace);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    internal static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
