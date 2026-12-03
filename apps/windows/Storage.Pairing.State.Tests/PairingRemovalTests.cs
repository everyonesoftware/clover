using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Storage.Service.Pairing;

internal static class PairingRemovalTests
{
    internal static async Task RunAsync(string root, X509Certificate2 identity)
    {
        string host = Path.Combine(root, "host");
        PairingState Hosted() => new(host, _ => new X509Certificate2(identity));
        var network = PairingState.HostedNetworkId(identity);
        var first = new TrustRecord("First device", new string('A', 64), network, false);
        var second = new TrustRecord("Second device", new string('B', 64), network, false);
        Hosted().Save(first, identity);
        Hosted().Save(second, identity);
        Hosted().Remove(first with { Name = "Old display name" }, CancellationToken.None);
        Require(Hosted().List().SequenceEqual([second]), "Removing a selected device must persist and leave other peers untouched.");
        Reject<IOException>(() => Hosted().Remove(first, CancellationToken.None));
        Require(Hosted().List().SequenceEqual([second]), "A stale selection for an already removed peer must not clear another peer.");
        Hosted().Remove(second, CancellationToken.None);
        Require(Hosted().List().Count == 0, "Removing the last hosted device must persist an empty list.");
        Console.WriteLine("PASS exact hosted device removal persists and leaves unrelated devices trusted");

        await HostedRouteRevocationAsync();
        await LegacyHostedRoutesAsync();

        string joined = Path.Combine(root, "joined");
        Action opening = () => { };
        PairingState Joined() => new(joined, allowCreate =>
        {
            Require(!allowCreate, "Removal must preserve the binding to the existing local identity.");
            opening();
            return new X509Certificate2(identity);
        });
        TrustedRoutes Routes() => new(joined, Joined(), (_, _, _, _, _) => Task.CompletedTask);
        var coordinator = first with { NetworkId = Guid.NewGuid(), IsCoordinator = true };
        Joined().Save(coordinator, identity);
        var route = await Routes().AddAsync(PairingMode.Lan, "192.168.1.2", 48553, null, CancellationToken.None);
        string trustPath = Path.Combine(joined, "peers.json");
        string legacyPath = Path.Combine(joined, "connection-routes.json");
        byte[] trustBefore = File.ReadAllBytes(trustPath);
        byte[] routeBefore = File.ReadAllBytes(legacyPath);
        var coordinatorRoutes = Routes().ListForPeer(coordinator);
        Require(coordinatorRoutes.CanAdd && coordinatorRoutes.Routes.SequenceEqual([route]),
            "Legacy coordinator routes remain usable without a persisted generation.");

        Reject<IOException>(() => Joined().Remove(coordinator with { NetworkId = network }, CancellationToken.None));
        Reject<IOException>(() => Joined().Remove(coordinator with { IsCoordinator = false }, CancellationToken.None));
        using (var cancelled = new CancellationTokenSource())
        {
            opening = cancelled.Cancel; // cancel after admission, while re-opening the identity for the commit
            Reject<OperationCanceledException>(() => Joined().Remove(coordinator, cancelled.Token));
            opening = () => { };
        }
        opening = () => throw new IOException("Unreadable protected fixture identity.");
        Reject<IOException>(() => Joined().Remove(coordinator, CancellationToken.None));
        opening = () => { };
        Require(File.ReadAllBytes(trustPath).SequenceEqual(trustBefore) && File.ReadAllBytes(legacyPath).SequenceEqual(routeBefore),
            "Stale, cancelled or identity-failed removal must leave both files unchanged.");
        Console.WriteLine("PASS stale network/role, pre-publication cancellation and identity failure preserve trust and routes");

        // Put a directory in the way after the old trust snapshot was opened, so the
        // replacement itself fails without needing a persistence mock.
        string backup = trustPath + ".backup";
        opening = () =>
        {
            File.Move(trustPath, backup);
            Directory.CreateDirectory(trustPath);
        };
        try { RejectPublication(() => Joined().Remove(coordinator, CancellationToken.None)); }
        finally
        {
            opening = () => { };
            if (Directory.Exists(trustPath)) Directory.Delete(trustPath);
            if (File.Exists(backup)) File.Move(backup, trustPath);
        }
        Require(Joined().List().SequenceEqual([coordinator]) && Routes().List().Routes.SequenceEqual([route]),
            "A failed trust replacement must not purge or invalidate routes before a commit.");
        Require(!Directory.EnumerateFiles(joined, "*.tmp").Any(), "Failed publication must clean up its temporary file.");
        Console.WriteLine("PASS failed trust publication preserves the previous route and cleans up the staged write");

        // Make physical cleanup fail on every platform at the real delete boundary.
        File.Delete(legacyPath);
        Directory.CreateDirectory(legacyPath);
        string stranded = Path.Combine(legacyPath, "route-backup");
        File.WriteAllBytes(stranded, routeBefore);
        Joined().Remove(coordinator, CancellationToken.None);
        Require(File.Exists(stranded), "Fixture must leave old route bytes after failed physical cleanup.");
        Require(Joined().List().Count == 0, "Coordinator removal must persist even if old route bytes cannot be deleted.");
        Reject<IOException>(() => Routes().List());
        Reject<IOException>(() => { using var enrollment = Joined().OpenIdentity(out _, requireEnrollment: true); });
        using (var bound = Joined().OpenIdentity(out var known))
            Require(known.Count == 0 && bound.RawData.SequenceEqual(identity.RawData), "An empty state must retain the local identity.");
        Directory.Delete(legacyPath, recursive: true);
        File.WriteAllBytes(legacyPath, routeBefore);
        Joined().Save(coordinator, identity);
        Require(Joined().List().SequenceEqual([coordinator]) && Routes().List().Routes.Count == 0,
            "Re-pairing the exact same fingerprint, network and role must not resurrect old routes.");
        Require(await Routes().AddAsync(route.Mode, route.Host, route.Port, null, CancellationToken.None) == route &&
            Routes().List().Routes.SequenceEqual([route]), "Re-pairing must allow newly verified routes to persist.");
        string currentRoute = Directory.EnumerateFiles(joined).Single(p => p != legacyPath && p != trustPath);
        Joined().Remove(coordinator, CancellationToken.None);
        Require(!File.Exists(currentRoute), "Physical cleanup must remove the invalidated route file when possible.");
        Joined().Save(coordinator, identity);
        Require(Routes().List().Routes.Count == 0, "A second removal must also retire routes saved after the first one.");
        Console.WriteLine("PASS coordinator revocation survives failed physical cleanup, restart and repeated re-pairing");

        async Task HostedRouteRevocationAsync()
        {
            var state = Hosted();
            var oldGeneration = state.Save(first, identity);
            var otherGeneration = state.Save(second, identity);
            Require(oldGeneration is not null && otherGeneration is not null && oldGeneration != otherGeneration,
                "Each hosted enrollment needs its own generation.");
            var old = new ConnectionRoute(PairingMode.Lan, "192.168.1.4", 48555);
            var replacement = old with { Host = "192.168.1.5" };
            var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            TrustedRoutes Reopen(PairingState active) => new(host, active, (route, _, _, _, token) =>
            {
                if (route != replacement) return Task.CompletedTask;
                attempted.TrySetResult();
                return resume.Task.WaitAsync(token);
            });
            var store = Reopen(state);
            await store.CheckAndSaveAsync(old, identity, first, oldGeneration, CancellationToken.None);
            await store.CheckAndSaveAsync(old, identity, second, otherGeneration, CancellationToken.None);
            string stalePath = PairingState.HostedRoutePath(host, oldGeneration!.Value);
            byte[] stale = File.ReadAllBytes(stalePath);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var late = store.CheckAndSaveAsync(replacement, identity, first, oldGeneration, timeout.Token);
            await attempted.Task.WaitAsync(timeout.Token);
            state.Remove(first, timeout.Token);
            Require(!File.Exists(stalePath), "Hosted removal should clean up its own route file.");
            File.WriteAllBytes(stalePath, stale);
            Require(state.Save(first, identity) != oldGeneration, "Reenrolling the same leaf must change the hosted generation.");
            resume.SetResult();
            try { await late; throw new InvalidOperationException("Retired hosted route publication succeeded."); }
            catch (IOException) { }
            var reopened = Reopen(Hosted());
            Require(reopened.List(first).Count == 0 && reopened.List(second).SequenceEqual([old]) &&
                File.ReadAllBytes(stalePath).SequenceEqual(stale), "A stale write or old route bytes must not affect the new pairing or another peer.");
            Console.WriteLine("PASS pending hosted route publication and stranded route bytes cannot cross unpair/re-enroll generation");
        }

        async Task LegacyHostedRoutesAsync()
        {
            string directory = Path.Combine(root, "legacy-host");
            string path = Path.Combine(directory, "peers.json");
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(new
            {
                LocalFingerprint = identity.GetCertHashString(HashAlgorithmName.SHA256),
                Peers = new[] { first }
            }));
            var state = new PairingState(directory, _ => new X509Certificate2(identity));
            var generation = state.Save(second, identity);
            byte[] trust = File.ReadAllBytes(path);
            var route = new ConnectionRoute(PairingMode.Lan, "storage-peer.example.test", 50453);
            var adapter = new PairingEndpoint(PairingMode.Lan, "ethernet", "Ethernet", new(IPAddress.Parse("192.168.2.100"), 24, 2));
            var checks = new List<(ConnectionRoute, PairingEndpoint?, TrustRecord)>();
            var store = new TrustedRoutes(directory, state, (requested, selected, _, peer, _) =>
            {
                checks.Add((requested, selected, peer));
                return Task.CompletedTask;
            });

            Require(store.ListForPeer(first) is { CanAdd: false, Routes.Count: 0 } && store.ListForPeer(second).CanAdd,
                "Only the legacy hosted peer should be ineligible to save routes.");
            try
            {
                await store.CheckAndSaveAsync(route, identity, first, null, CancellationToken.None, adapter);
                throw new InvalidOperationException("A legacy hosted peer must not save a route.");
            }
            catch (PairingEndpointException) { }
            Require(checks.Count == 0 && Directory.GetFiles(directory).SequenceEqual([path]),
                "A legacy hosted peer must be rejected before checking or writing a route.");

            await store.CheckAndSaveAsync(route, identity, second, generation, CancellationToken.None, adapter);
            Require(checks.SequenceEqual([(route, adapter, second)]) && store.ListForPeer(second).Routes.SequenceEqual([route]) &&
                store.ListForPeer(first).Routes.Count == 0 && File.ReadAllBytes(path).SequenceEqual(trust),
                "Manual verification must use the selected adapter and publish only for the intended peer without updating trust.");
            Console.WriteLine("PASS only the current hosted enrollment can verify and persist its selected-adapter route");
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Reject<T>(Action operation) where T : Exception
    {
        try { operation(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void RejectPublication(Action operation)
    {
        try { operation(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return; }
        throw new InvalidOperationException("Expected trust publication to fail.");
    }
}
