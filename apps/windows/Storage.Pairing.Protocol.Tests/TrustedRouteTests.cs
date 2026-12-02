using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Storage.Service.Pairing;

internal static class TrustedRouteTests
{
    internal static async Task RunAsync(X509Certificate2 host, X509Certificate2 join)
    {
        string root = Path.Combine(Path.GetTempPath(), "storage-routes-tests-" + Guid.NewGuid().ToString("N"));
        var state = new PairingState(root, _ => new X509Certificate2(join));
        var coordinator = new TrustRecord("Studio PC", host.GetCertHashString(HashAlgorithmName.SHA256), Guid.NewGuid(), true);
        var lan = new ConnectionRoute(PairingMode.Lan, "192.168.1.2", 48553);
        var tail = new ConnectionRoute(PairingMode.Tailscale, "100.98.1.1", 49123);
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
            await Reject<PairingEndpointException>(() => Reopen().AddAsync(PairingMode.Tailscale,
                "host.tailnet.ts.net", 49123, null, ct));
            Assert(checkedRoutes.Count == 0 && Reopen().List().Routes.Count == 0,
                "Tailscale hostname must not reach verification or storage.");
            Console.WriteLine("PASS new Windows Tailscale hostname routes are rejected before verification or storage");
            Assert(await Reopen().AddAsync(tail.Mode, "storage://" + tail.Host + ":49123", 48553, null, ct) == tail,
                "Add must parse and verify a saved endpoint.");
            Assert(await Reopen().AddAsync(lan.Mode, lan.Host, lan.Port, null, ct) == lan, "LAN route was not saved.");
            Assert(checkedRoutes.SequenceEqual([tail, lan]) && Reopen().List().Routes.ToHashSet().SetEquals([lan, tail]),
                "Both verified routes must reopen on the same coordinator.");
            Console.WriteLine("PASS older enrollment can verify and persist LAN and Tailscale routes without rewriting trust");

            checkedRoutes.Clear();
            Assert(await Reopen().TestAsync(ct) == lan && checkedRoutes.SequenceEqual([lan]), "LAN must win even when added last.");
            checkedRoutes.Clear();
            outcome = route => { if (route == lan) throw new ConnectionUnavailableException("LAN unreachable."); };
            Assert(await Reopen().TestAsync(ct) == tail && checkedRoutes.SequenceEqual([lan, tail]), "Unavailable LAN must fall back to Tailscale.");
            Console.WriteLine("PASS automatic route check prefers LAN and falls back on transport unavailability");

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

            // Simulate a route persisted by an earlier build; read and removal remain possible.
            var routePath = Path.Combine(root, "connection-routes.json");
            var legacy = tail with { Host = "host.tailnet.ts.net" };
            string saved = File.ReadAllText(routePath);
            File.WriteAllText(routePath, saved.Replace(tail.Host, legacy.Host, StringComparison.Ordinal));
            Assert(Reopen().List().Routes.Contains(legacy), "Legacy hostname route must remain visible for removal or replacement.");
            checkedRoutes.Clear();
            var production = new TrustedRoutes(root, state, (route, selected, identity, peer, token) =>
            {
                checkedRoutes.Add(route);
                if (route == lan) throw new ConnectionUnavailableException("LAN unreachable.");
                return TrustedRouteTransport.CheckAsync(route, selected, identity, peer,
                    _ => throw new InvalidOperationException("Invalid saved Tailscale route reached adapter selection."), token);
            });
            await Reject<PairingEndpointException>(() => production.TestAsync(ct));
            Assert(checkedRoutes.SequenceEqual([lan, legacy]), "An invalid saved Tailscale route must stop the check.");
            production.Remove(legacy, ct);
            Assert(production.List().Routes.SequenceEqual([lan]), "The rejected legacy route must be removable.");
            File.WriteAllText(routePath, saved);
            Console.WriteLine("PASS legacy Tailscale hostname route fails closed before adapter selection and remains removable");

            Reopen().Remove(lan, ct);
            Assert(Reopen().List().Routes.SequenceEqual([tail]), "Remove only the chosen route.");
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