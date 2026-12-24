using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Clover.Service.Pairing;

internal static class PeerEnrollmentTests
{
    internal static void Run(string root, X509Certificate2 identity)
    {
        var peer = new PairingPeer("Laptop", new string('A', 64));
        PairingState Reopen() => new(root, _ => new X509Certificate2(identity));
        Require(Reopen().ListPeerEnrollments().Count == 0, "First run should not have peer enrollments.");
        Reopen().SavePeerEnrollment(peer, identity, default);
        Require(Reopen().ListPeerEnrollments().SequenceEqual([peer]), "Role-free peer enrollment must survive reopening.");
        var generation = Reopen().WithPeerEnrollment(peer.Fingerprint, (_, active) => active)!.Value;
        var bootstrap = new ConnectionRoute(PairingMode.Lan, "192.168.20.40", 48555);
        Reopen().PublishPeerRoutes(peer, identity, generation, [bootstrap], default, () => { });
        string preferences = Path.Combine(root, $"overview-ip-preferences-{generation:N}.json");
        File.WriteAllBytes(preferences, JsonSerializer.SerializeToUtf8Bytes(new
        {
            LocalFingerprint = identity.GetCertHashString(HashAlgorithmName.SHA256), PeerFingerprint = peer.Fingerprint,
            Network = Guid.Empty, Generation = generation, Manual = Array.Empty<string>(), Suppressed = new[] { bootstrap.Host },
        }));
        Require(Reopen().ListPeerRoutes(peer.Fingerprint).Count == 0, "An enrollment-scoped removal must suppress the saved bootstrap address after reopening.");
        Require(Reopen().List().Count == 0 && !File.Exists(Path.Combine(root, "peers.json")), "Peer enrollment must not initialize legacy trust.");
        using (var reopened = Reopen().OpenIdentity(out var legacy))
            Require(legacy.Count == 0 && reopened.RawData.SequenceEqual(identity.RawData), "Role-free enrollment must not appear as legacy trust.");

        var renamed = peer with { Name = "Desk PC" };
        Reopen().SavePeerEnrollment(renamed, identity, default);
        Require(Reopen().ListPeerEnrollments().SequenceEqual([renamed]), "A repeat approval must not create another row for the same fingerprint.");
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Replacement identity", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var now = DateTimeOffset.UtcNow;
        using var replacement = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
        Reject(() => Reopen().SavePeerEnrollment(peer, replacement, default));
        foreach (var wrong in new X509Certificate2?[] { replacement, null })
        {
            var invalid = new PairingState(root, allowCreate =>
            {
                Require(!allowCreate, "Persisted peer enrollments must prevent fallback identity creation.");
                return wrong is null ? throw new FileNotFoundException("Missing persisted identity.") : new X509Certificate2(wrong);
            });
            Reject(() => invalid.ListPeerEnrollments());
            Reject(() => { using var unavailable = invalid.OpenIdentity(out _); });
            Reject(() => invalid.SavePeerEnrollment(peer, identity, default));
            Reject(() => invalid.RemovePeerEnrollment(peer.Fingerprint, default));
        }
        Require(Reopen().ListPeerEnrollments().SequenceEqual([renamed]), "Wrong or missing identities must not change peer enrollments.");

        Reopen().RemovePeerEnrollment(peer.Fingerprint, default);
        Require(Reopen().ListPeerEnrollments().Count == 0, "Local removal must survive reopening.");
        var missingIdentity = new PairingState(root, allowCreate =>
        {
            Require(!allowCreate, "An empty peer trust snapshot must remain identity-bound.");
            throw new FileNotFoundException("Missing persisted identity.");
        });
        Reject(() => { using var unavailable = missingIdentity.OpenIdentity(out _); });
        Console.WriteLine("Role-free trust: persisted reload, idempotent retry, identity binding and durable removal passed.");
    }

    internal static async Task TestSeparatedTrustAsync(string root, X509Certificate2 identity)
    {
        var peer = new PairingPeer("Laptop", new string('A', 64));
        var legacy = new TrustRecord("Legacy", new string('B', 64), PairingState.HostedNetworkId(identity), false);
        PairingState Reopen() => new(root, _ => new X509Certificate2(identity));
        Reopen().Save(legacy, identity);
        string legacyPath = Path.Combine(root, "peers.json");
        byte[] legacyBefore = File.ReadAllBytes(legacyPath);
        Reject(() => Reopen().SavePeerEnrollment(peer with { Fingerprint = legacy.Fingerprint }, identity, default));
        Reopen().SavePeerEnrollment(peer, identity, default);
        Reject(() => Reopen().Save(legacy with { Fingerprint = peer.Fingerprint }, identity));
        Require(File.ReadAllBytes(legacyPath).SequenceEqual(legacyBefore), "Peer enrollment must preserve legacy trust byte-for-byte.");

        var race = new PairingPeer("Concurrent", new string('C', 64));
        using var start = new ManualResetEventSlim();
        var newSave = Task.Run(() => TrySave(() => Reopen().SavePeerEnrollment(race, identity, default)));
        var legacySave = Task.Run(() => TrySave(() => Reopen().Save(legacy with { Fingerprint = race.Fingerprint }, identity)));
        start.Set();
        var results = await Task.WhenAll(newSave, legacySave);
        Require(results.Count(saved => saved) == 1, "Concurrent enrollment in separate stores must accept only one copy of the same pin.");
        Require(Reopen().List().Any(p => p.Fingerprint == race.Fingerprint) !=
            Reopen().ListPeerEnrollments().Any(p => p.Fingerprint == race.Fingerprint), "The raced pin must exist in exactly one store after reopening.");
        string backup = Path.Combine(root, "backup");
        new PairingState(backup, _ => new X509Certificate2(identity)).Save(legacy with { Fingerprint = peer.Fingerprint }, identity);
        File.Copy(Path.Combine(backup, "peers.json"), legacyPath, overwrite: true);
        Reject(() => Reopen().ListPeerEnrollments());
        Reject(() => { using var unavailable = Reopen().OpenIdentity(out _); });
        Reject(() => Reopen().SavePeerEnrollment(new("Another peer", new string('D', 64)), identity, default));
        Require(Reopen().List().Single().Fingerprint == peer.Fingerprint, "A restored legacy store must remain readable via the legacy API.");
        Console.WriteLine("Role-free trust: cross-format duplicate rejection, serialized enrollment and legacy byte preservation passed.");

        bool TrySave(Action operation)
        {
            start.Wait();
            try { operation(); return true; }
            catch (IOException) { return false; }
        }
    }

    internal static void TestRejectedUpdates(string root, X509Certificate2 identity)
    {
        var peer = new PairingPeer("Laptop", new string('A', 64));
        var local = identity.GetCertHashString(HashAlgorithmName.SHA256);
        PairingState Reopen() => new(root, _ => new X509Certificate2(identity));
        Reopen().SavePeerEnrollment(peer, identity, default);
        string path = Path.Combine(root, "peer-enrollments.json");
        byte[] before = File.ReadAllBytes(path);
        Reject(() => Reopen().SavePeerEnrollment(peer with { Fingerprint = local }, identity, default));
        Reject(() => Reopen().SavePeerEnrollment(peer with { Fingerprint = new string('a', 64) }, identity, default));
        Reject(() => Reopen().SavePeerEnrollment(peer with { Name = new string('é', 65) }, identity, default));
        Reject(() => Reopen().SavePeerEnrollment(peer with { Name = "PC\u202e2" }, identity, default));
        Reject(() => Reopen().RemovePeerEnrollment(new string('B', 64), default));

        using var cancellation = new CancellationTokenSource();
        var cancelBeforePublish = new PairingState(root, _ =>
        {
            cancellation.Cancel();
            return new X509Certificate2(identity);
        });
        RequireCanceled(() => cancelBeforePublish.SavePeerEnrollment(peer with { Name = "No write" }, identity, cancellation.Token));
        RequireCanceled(() => Reopen().RemovePeerEnrollment(peer.Fingerprint, cancellation.Token));
        Require(File.ReadAllBytes(path).SequenceEqual(before), "Invalid and canceled updates must not change enrollment bytes.");

        if (OperatingSystem.IsWindows())
        {
            using (var blockReplace = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                RejectBlockedWrite(() => Reopen().SavePeerEnrollment(peer with { Name = "No write" }, identity, default));
                RejectBlockedWrite(() => Reopen().RemovePeerEnrollment(peer.Fingerprint, default));
            }
            Require(File.ReadAllBytes(path).SequenceEqual(before) && !Directory.EnumerateFiles(root, "*.tmp").Any(),
                "Failed replacement must leave enrollment intact and clean up staged writes.");
        }

        foreach (string corrupt in new[]
        {
            "not JSON",
            JsonSerializer.Serialize(new { LocalFingerprint = local, Peers = new[] { peer, peer } }),
            JsonSerializer.Serialize(new { LocalFingerprint = local, Peers = new[] { peer with { Fingerprint = local } } }),
            JsonSerializer.Serialize(new { LocalFingerprint = local, Peers = new[] { new { peer.Name, peer.Fingerprint, NetworkId = Guid.Empty } } }),
        })
        {
            File.WriteAllText(path, corrupt);
            Reject(() => Reopen().ListPeerEnrollments());
            Reject(() => { using var unavailable = Reopen().OpenIdentity(out _); });
            Reject(() => Reopen().SavePeerEnrollment(peer, identity, default));
            Reject(() => Reopen().RemovePeerEnrollment(peer.Fingerprint, default));
            Require(File.ReadAllText(path) == corrupt, "Corrupted state must not be overwritten or reset.");
        }
        Console.WriteLine("Role-free trust: self rejection, invalid records, cancellation, atomic replacement and corruption checks passed.");

        static void RejectBlockedWrite(Action operation)
        {
            try { operation(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return; }
            throw new InvalidOperationException("Blocked peer enrollment publication unexpectedly succeeded.");
        }

        static void RequireCanceled(Action operation)
        {
            try { operation(); }
            catch (OperationCanceledException) { return; }
            throw new InvalidOperationException("Canceled peer enrollment update was accepted.");
        }
    }

    [SupportedOSPlatform("windows")]
    internal static async Task TestRouteBoundaryAsync(string root)
    {
        using var identity = PairingIdentity.Open(root, allowCreate: true);
        var state = new PairingState(root, allowed => PairingIdentity.Open(root, allowed));
        var peer = new PairingPeer("Same display name", new string('D', 64));
        var legacy = new TrustRecord(peer.Name, new string('E', 64), PairingState.HostedNetworkId(identity), false);
        var generation = state.Save(legacy, identity) ?? throw new InvalidOperationException("Missing hosted route generation.");
        var originalPeerGeneration = state.SavePeerEnrollment(peer, identity, default);
        var route = new ConnectionRoute(PairingMode.Lan, "192.168.1.10", 48555);
        var routes = new TrustedRoutes(root, state, (_, _, _, _, _) => Task.CompletedTask);
        routes.PublishVerified([route], identity, legacy, generation, default);
        string legacyPath = Path.Combine(root, "peers.json");
        string routePath = PairingState.HostedRoutePath(root, generation);
        byte[] legacyBefore = File.ReadAllBytes(legacyPath), routeBefore = File.ReadAllBytes(routePath);
        var manager = new PairingManager(root);
        var oldDevice = new PairedDevice(legacy.Name, legacy.Fingerprint, legacy.NetworkId, legacy.IsCoordinator);
        var newDevice = new PairedDevice(peer.Name, peer.Fingerprint, Guid.Empty, false);
        Require(manager.List(out bool unavailable).ToHashSet().SetEquals([oldDevice, newDevice]) && !unavailable,
            "Manager must expose both identities with their distinct enrollment types.");
        Require(manager.ListRoutes(oldDevice).Routes.SequenceEqual([route]) && manager.ListRoutes(oldDevice).CanAdd,
            "The legacy device must retain its existing routes.");
        var noRoutes = manager.ListRoutes(newDevice);
        Require(noRoutes.Routes.Count == 0 && !noRoutes.CanAdd, "A role-free peer must offer no legacy routes.");

        Reject(() => state.PublishPeerRoutes(peer, identity, originalPeerGeneration, [route], default,
            () => throw new IOException("Lost scope before publication")));
        Require(manager.ListRoutes(newDevice).Routes.Count == 0, "A scope failure must leave role-free routes empty.");
        state.PublishPeerRoutes(peer, identity, originalPeerGeneration, [route], default, () => { });
        string peerRoutePath = Directory.EnumerateFiles(root, "role-free-routes-*.json").Single();
        var legacyRoutes = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(peerRoutePath))!;
        var retired = new ConnectionRoute(PairingMode.Retired, "old.example.test", 48555);
        legacyRoutes["Routes"]!.AsArray().Add(System.Text.Json.JsonSerializer.SerializeToNode(retired));
        File.WriteAllText(peerRoutePath, legacyRoutes.ToJsonString());
        byte[] mixedBytes = File.ReadAllBytes(peerRoutePath);
        Require(new PairingManager(root).ListRoutes(newDevice) is { CanAdd: false } roleFree &&
            roleFree.Routes.SequenceEqual([route]) && File.ReadAllBytes(peerRoutePath).SequenceEqual(mixedBytes),
            "Reopening must show LAN while leaving the retired record and trust intact.");
        byte[] oldPeerRoutes = File.ReadAllBytes(peerRoutePath);
        await RouteUnavailable(() => manager.AddRouteAsync(newDevice, null!, route.Host, route.Port, default));
        await RouteUnavailable(() => manager.TestRoutesAsync(newDevice, default));
        await RouteUnavailable(() => manager.RemoveRouteAsync(newDevice, route, default));
        await RouteUnavailable(() => manager.HostConnectionsAsync(newDevice, [], route.Port,
            () => throw new InvalidOperationException("New peer opened a legacy listener."), default));
        await RouteUnavailable(() => manager.RefreshRoutesAsync(newDevice, null!, route.Host, route.Port, default));
        await manager.RemoveDeviceAsync(newDevice, default);
        Require(state.ListPeerEnrollments().Count == 0, "Manager removal must revoke the role-free enrollment.");
        Require(manager.List(out unavailable).SequenceEqual([oldDevice]) && !unavailable,
            "The legacy device with the same name must remain listed.");
        Require(File.ReadAllBytes(legacyPath).SequenceEqual(legacyBefore) && File.ReadAllBytes(routePath).SequenceEqual(routeBefore),
            "Role-free route operations and removal must not modify legacy trust or route bytes.");
        var newPeerGeneration = state.SavePeerEnrollment(peer, identity, default);
        Require(originalPeerGeneration != newPeerGeneration, "Re-enrolling the same pin must allocate a fresh generation.");
        File.WriteAllBytes(peerRoutePath, oldPeerRoutes);
        Reject(() => state.PublishPeerRoutes(peer, identity, originalPeerGeneration, [route], default, () => { }));
        Require(manager.ListRoutes(newDevice).Routes.Count == 0, "Neither stale publication nor restored route bytes may cross enrollment generations.");
        File.WriteAllText(Path.Combine(root, "peer-enrollments.json"), "{");
        Require(manager.List(out unavailable).SequenceEqual([oldDevice]) && unavailable,
            "An unreadable peer store must be reported without hiding valid legacy devices.");
        Require(manager.ListRoutes(oldDevice).Routes.SequenceEqual([route]), "A corrupt peer store must not interrupt legacy route reads.");
        Console.WriteLine("Role-free manager: route listing, five route operation guards and exact removal passed.");

        static async Task RouteUnavailable(Func<Task> operation)
        {
            try { await operation(); }
            catch (PairingEndpointException) { return; }
            throw new InvalidOperationException("A role-free peer entered a legacy route operation.");
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Reject(Action operation)
    {
        try { operation(); }
        catch (IOException) { return; }
        throw new InvalidOperationException("Invalid peer enrollment state was accepted.");
    }
}