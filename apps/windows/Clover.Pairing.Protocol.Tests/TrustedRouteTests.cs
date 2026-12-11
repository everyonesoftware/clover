using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Clover.Service.Pairing;

internal static class TrustedRouteTests
{
    internal static async Task RunAsync(X509Certificate2 host, X509Certificate2 join)
    {
        string root = Path.Combine(Path.GetTempPath(), "clover-routes-tests-" + Guid.NewGuid().ToString("N"));
        var state = new PairingState(root, _ => new X509Certificate2(join));
        var coordinator = new TrustRecord("Studio PC", host.GetCertHashString(HashAlgorithmName.SHA256), Guid.NewGuid(), true);
        var lan = new ConnectionRoute(PairingMode.Lan, "192.168.1.2", 48553);
        var retired = new ConnectionRoute(PairingMode.Retired, "old.example.test", 49123);
        var checkedRoutes = new List<ConnectionRoute>();
        Action<ConnectionRoute> outcome = _ => { };
        using var cancelled = new CancellationTokenSource();
        var ct = CancellationToken.None;

        TrustedRoutes Reopen() => new(root, state, (route, _, identity, peer, token) =>
        {
            token.ThrowIfCancellationRequested();
            Assert(peer == coordinator && identity.RawData.AsSpan().SequenceEqual(join.RawData), "Check must use the saved trust binding.");
            checkedRoutes.Add(route);
            outcome(route);
            return Task.CompletedTask;
        });

        try
        {
            await Reject<IOException>(() => Reopen().AddAsync(lan.Mode, lan.Host, lan.Port, null, ct));
            state.Save(coordinator, join);
            string trustPath = Path.Combine(root, "peers.json");
            byte[] original = File.ReadAllBytes(trustPath);
            Assert(Reopen().List().Routes.Count == 0, "Existing enrollment has no saved routes by default.");
            await Reject<ArgumentException>(() => Reopen().AddAsync(retired.Mode, retired.Host, retired.Port, null, ct));
            Assert(checkedRoutes.Count == 0 && Reopen().List().Routes.Count == 0,
                "A retired route must not reach verification or storage.");
            Assert(await Reopen().AddAsync(lan.Mode, lan.Host, lan.Port, null, ct) == lan, "LAN route was not saved.");
            var routePath = Path.Combine(root, "connection-routes.json");
            var saved = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(routePath))!;
            saved["Routes"]!.AsArray().Add(System.Text.Json.JsonSerializer.SerializeToNode(retired));
            File.WriteAllText(routePath, saved.ToJsonString());
            var legacyBytes = File.ReadAllBytes(routePath);
            Assert(Reopen().List().Routes.SequenceEqual([lan]), "Only LAN is listed from a mixed saved route file.");

            checkedRoutes.Clear();
            Assert(await Reopen().TestAsync(ct) == lan && checkedRoutes.SequenceEqual([lan]), "LAN must win even when added last.");
            checkedRoutes.Clear();
            outcome = route => { if (route == lan) throw new ConnectionUnavailableException("LAN unreachable."); };
            await Reject<ConnectionUnavailableException>(() => Reopen().TestAsync(ct));
            Assert(checkedRoutes.SequenceEqual([lan]) && File.ReadAllBytes(routePath).SequenceEqual(legacyBytes),
                "LAN failure cannot probe a retired route or rewrite saved paths.");

            checkedRoutes.Clear();
            outcome = _ => throw new AuthenticationException("Wrong certificate.");
            await Reject<AuthenticationException>(() => Reopen().TestAsync(ct));
            Assert(checkedRoutes.SequenceEqual([lan]), "Certificate failure must not fall back.");
            outcome = _ => throw new InvalidDataException("Wrong network or malformed reply.");
            checkedRoutes.Clear();
            await Reject<InvalidDataException>(() => Reopen().TestAsync(ct));
            Assert(checkedRoutes.SequenceEqual([lan]), "Wrong network must not fall back.");
            await Reject<InvalidDataException>(() => Reopen().AddAsync(lan.Mode, "192.168.1.80", lan.Port, null, ct));
            outcome = _ => cancelled.Cancel(); // cancellation after the check but before commit
            await Reject<OperationCanceledException>(() => Reopen().AddAsync(lan.Mode, "192.168.1.99", lan.Port, null, cancelled.Token));
            checkedRoutes.Clear();
            await Reject<OperationCanceledException>(() => Reopen().TestAsync(cancelled.Token));
            Assert(checkedRoutes.Count == 0 && Reopen().List().Routes.Contains(lan), "Cancelled or failed checks must not replace the old route.");
            Console.WriteLine("PASS trust failures and cancellation stop fallback and preserve existing routes");

            Reopen().Remove(lan, ct);
            Assert(Reopen().List().Routes.Count == 0 && File.ReadAllText(routePath).Contains(retired.Host, StringComparison.Ordinal),
                "Removing LAN must not remove the historical record.");
            Assert(File.ReadAllBytes(trustPath).SequenceEqual(original), "Route changes must not rewrite trust.");
            state.Save(coordinator with { NetworkId = Guid.NewGuid() }, join);
            try { Reopen().List(); }
            catch (IOException)
            {
                Console.WriteLine("PASS route removal is durable, with saved routes bound to the enrolled network");
                return;
            }
            throw new InvalidOperationException("Routes must not be used after the enrolled network changes.");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    private static void Assert(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static async Task Reject<T>(Func<Task> run) where T : Exception
    {
        try { await run(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}