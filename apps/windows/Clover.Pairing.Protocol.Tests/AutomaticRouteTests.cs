using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Clover.Service.Pairing;

internal static class AutomaticRouteTests
{
    internal static async Task RunAsync(X509Certificate2 hostIdentity, X509Certificate2 joinIdentity,
        Func<CancellationToken, Task<(TcpClient Host, TcpClient Join)>> connect)
    {
        await ReciprocalAsync();
        await ReciprocalAsync(joinCanListen: false);
        await IndependentChecksAsync(connect);
        await RefreshPublicationAsync();
        await RefreshScopeLossAsync();
        await InitiatorScopeLossAsync();
        await RefreshOutcomesAsync();
        await RefreshSuppressedIpAsync(suppressBeforeOffer: false);
        await RefreshSuppressedIpAsync(suppressBeforeOffer: true);
        await WireRejectionsAsync();
        await RejectWrongReservedPortAsync();
        Console.WriteLine("PASS v2 pairing: reciprocal and one-way authenticated route saves, gated replay, pin isolation, port closure and malformed Ready rejection");

        async Task RefreshPublicationAsync()
        {
            string root = Path.Combine(Path.GetTempPath(), "clover-refresh-" + Guid.NewGuid().ToString("N"));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct = deadline.Token;
            var network = PairingState.HostedNetworkId(hostIdentity);
            var target = new TrustRecord("Host", Pin(hostIdentity), network, true);
            var state = new PairingState(root, _ => new X509Certificate2(joinIdentity));
            var generation = state.Save(target, joinIdentity);
            var store = new TrustedRoutes(root, state, (_, _, _, _, _) => Task.CompletedTask);
            var old = new ConnectionRoute(PairingMode.Lan, "192.168.99.3", AutomaticRouteSetup.Port);
            var updated = old with { Host = "192.168.99.2" };
            try
            {
                await store.CheckAndSaveAsync(old, joinIdentity, target, generation, ct);
                foreach (bool finish in new[] { false, true })
                {
                    var (host, join) = await connect(ct);
                    using (host)
                    using (join)
                    {
                        var work = AutomaticRouteSetup.RunAsync(join.GetStream(), false, joinIdentity, target,
                            generation, store, () => [], _ => [], _ => { }, ct, publishAfterDone: true);
                        var stream = host.GetStream();
                        await stream.WriteAsync(Convert.FromHexString("520101C0A86302BDAB"), ct);
                        var response = new byte[3];
                        await stream.ReadExactlyAsync(response, ct);
                        Need(response.SequenceEqual(Convert.FromHexString("520044")), "Expected empty Ready and Done from refresh client.");
                        Need(store.List(target).SequenceEqual([old]), "Refresh published before the peer's Done.");
                        if (finish) await stream.WriteAsync(new byte[] { 0x44 }, ct);
                        else host.Client.Shutdown(SocketShutdown.Send);
                        try { await work; }
                        catch (EndOfStreamException) when (!finish) { }
                    }
                    Need(store.List(target).SequenceEqual([finish ? updated : old]), "Refresh must update only after complete exchange.");
                    Need(state.WithPeer(target, (_, _, active) => active) == generation, "Refresh changed the enrollment generation.");
                }
            }
            finally { Directory.Delete(root, recursive: true); }
            Console.WriteLine("PASS trusted refresh preserves saved routes on interrupted exchange and publishes only after Done");
        }

        async Task RefreshScopeLossAsync()
        {
            string root = Path.Combine(Path.GetTempPath(), "clover-refresh-scope-" + Guid.NewGuid().ToString("N"));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct = deadline.Token;
            var network = PairingState.HostedNetworkId(hostIdentity);
            var target = new TrustRecord("Join", Pin(joinIdentity), network, false);
            var state = new PairingState(root, _ => new X509Certificate2(hostIdentity));
            var generation = state.Save(target, hostIdentity);
            var store = new TrustedRoutes(root, state, (_, _, _, _, _) => Task.CompletedTask);
            var address = IPAddress.Parse("127.0.0.3");
            var endpoint = Endpoint(address);
            int scopeLost = 0;
            bool invalidateBeforeReady = false;
            using var reserve = new TcpListener(address, 0);
            reserve.Start();
            int port = ((IPEndPoint)reserve.LocalEndpoint).Port;
            reserve.Stop();
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var listening = TrustedListener.RunAsync(state, [endpoint], port,
                _ => Volatile.Read(ref scopeLost) == 0 ? [endpoint] : throw new PairingEndpointException("Fixture lost ingress isolation."),
                () => ready.SetResult(), ct, target: target,
                refresh: (_, stream, requireScope, token) =>
                {
                    // The production listener invokes this only after writing the authenticated echo.
                    if (Volatile.Read(ref invalidateBeforeReady)) Volatile.Write(ref scopeLost, 1);
                    return AutomaticRouteSetup.RunAsync(stream, true, hostIdentity, target, generation, store,
                        () => [], _ => [], _ => { }, token, publishAfterDone: true, requireScope: requireScope);
                });
            try
            {
                if (await Task.WhenAny(ready.Task, listening).WaitAsync(ct) == listening) await listening;
                using var client = new TcpClient(AddressFamily.InterNetwork);
                await client.ConnectAsync(address, port, ct);
                await TrustedConnectionProtocol.CheckAsync(client, joinIdentity, network, Pin(hostIdentity), ct,
                    refresh: async (stream, token) =>
                    {
                        var response = new byte[2];
                        await stream.ReadExactlyAsync(response, token);
                        Need(response.SequenceEqual(Convert.FromHexString("5200")), "Expected the listener's empty Ready after the authenticated echo.");
                        await stream.WriteAsync(Convert.FromHexString("520101C0A86302BDAB"), token);
                        var done = new byte[1];
                        await stream.ReadExactlyAsync(done, token);
                        Need(done[0] == 0x44, "Expected the listener's Done before changing its adapter scope.");
                        Volatile.Write(ref scopeLost, 1);
                        await stream.WriteAsync(done, token);
                        Need(await stream.ReadAsync(done, token) == 0, "The refresh session did not close after Done.");
                    });
                Need(store.List(target).Count == 0, "Refresh saved a route after the authenticated listener lost its scope.");
                Need(!Directory.EnumerateFiles(root, "*.tmp").Any(), "Scope loss left a staged route write behind.");

                Volatile.Write(ref invalidateBeforeReady, true);
                Volatile.Write(ref scopeLost, 0);
                using var second = new TcpClient(AddressFamily.InterNetwork);
                await second.ConnectAsync(address, port, ct);
                await TrustedConnectionProtocol.CheckAsync(second, joinIdentity, network, Pin(hostIdentity), ct,
                    refresh: async (stream, token) => Need(await stream.ReadAsync(new byte[1], token) == 0,
                        "Refresh wrote Ready after the authenticated listener lost its ingress isolation."));
                Need(store.List(target).Count == 0, "A listener without current scope must never publish a route.");
            }
            finally
            {
                await deadline.CancelAsync();
                try { await listening; }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                Directory.Delete(root, recursive: true);
            }
            Console.WriteLine("PASS trusted refresh rechecks listener ingress after echo before Ready and again after local Done before publication");
        }

        async Task InitiatorScopeLossAsync()
        {
            string root = Path.Combine(Path.GetTempPath(), "clover-refresh-initiator-" + Guid.NewGuid().ToString("N"));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct = deadline.Token;
            var network = PairingState.HostedNetworkId(hostIdentity);
            var target = new TrustRecord("Host", Pin(hostIdentity), network, true);
            var state = new PairingState(root, _ => new X509Certificate2(joinIdentity));
            var generation = state.Save(target, joinIdentity);
            var store = new TrustedRoutes(root, state, (_, _, _, _, _) => Task.CompletedTask);
            var endpoint = Endpoint(IPAddress.Loopback);
            var address = IPAddress.Parse("127.0.0.3");
            using var listener = new TcpListener(address, 0);
            listener.Start();
            var control = new ConnectionRoute(PairingMode.Lan, address.ToString(), ((IPEndPoint)listener.LocalEndpoint).Port);
            int scopeLost = 0;
            try
            {
                var replying = ReplyAsync();
                var work = TrustedRouteTransport.CheckAsync(control, endpoint, joinIdentity, target,
                    _ => Volatile.Read(ref scopeLost) == 0 ? [endpoint] : [], ct,
                    (_, stream, requireScope, token) => AutomaticRouteSetup.RunAsync(stream, false, joinIdentity, target,
                        generation, store, () => [], _ => [], _ => { }, token, publishAfterDone: true, requireScope: requireScope));
                try
                {
                    await work;
                    throw new InvalidOperationException("Initiator ignored the removal of its selected adapter during refresh.");
                }
                catch (ConnectionUnavailableException) { }
                await replying;
                Need(store.List(target).Count == 0, "An initiator without current scope must not save a verified route.");
            }
            finally { Directory.Delete(root, recursive: true); }
            Console.WriteLine("PASS refresh initiator rechecks the selected outgoing adapter before publication");

            async Task ReplyAsync()
            {
                using var peer = await listener.AcceptTcpClientAsync(ct);
                await TrustedConnectionProtocol.ReplyAsync(peer, hostIdentity, network, fingerprint => fingerprint == Pin(joinIdentity), ct,
                    async (stream, token) =>
                    {
                        await stream.WriteAsync(Convert.FromHexString("520101C0A86302BDAB"), token);
                        var response = new byte[3];
                        await stream.ReadExactlyAsync(response, token);
                        Need(response.SequenceEqual(Convert.FromHexString("520044")), "Expected the initiator's Ready and Done.");
                        Volatile.Write(ref scopeLost, 1);
                        await stream.WriteAsync(new byte[] { 0x44 }, token);
                    });
            }
        }

        async Task RefreshOutcomesAsync()
        {
            string root = Path.Combine(Path.GetTempPath(), "clover-refresh-outcomes-" + Guid.NewGuid().ToString("N"));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct = deadline.Token;
            var target = new TrustRecord("Host", Pin(hostIdentity), PairingState.HostedNetworkId(hostIdentity), true);
            var state = new PairingState(root, _ => new X509Certificate2(joinIdentity));
            var generation = state.Save(target, joinIdentity);
            var oldLan = new ConnectionRoute(PairingMode.Lan, "192.168.99.3", AutomaticRouteSetup.Port);
            var newLan = oldLan with { Host = "192.168.99.2" };

            try
            {
                foreach (var (lan, ready) in new[]
                {
                    (RouteVerification.Verified, "520201C0A86302BDAB0264400102BDAB"),
                    (RouteVerification.Unavailable, "520201C0A86302BDAB0264400102BDAB"),
                    (RouteVerification.NotOffered, "5200"),
                })
                {
                    var store = new TrustedRoutes(root, state, (route, _, _, _, _) =>
                        (route == newLan ? lan : route == oldLan ? RouteVerification.Verified : RouteVerification.NotOffered) switch
                        {
                            RouteVerification.Verified => Task.CompletedTask,
                            RouteVerification.Unavailable => Task.FromException(new ConnectionUnavailableException("Fixture missing path")),
                            RouteVerification.AuthenticationRejected => Task.FromException(new InvalidDataException("Fixture wrong network")),
                            _ => throw new InvalidOperationException("An unoffered transport started a check.")
                        });
                    await store.CheckAndSaveAsync(oldLan, joinIdentity, target, generation, ct);

                    var (host, join) = await connect(ct);
                    using (host)
                    using (join)
                    {
                        PairingRouteOutcome? outcome = null;
                        var work = AutomaticRouteSetup.RunAsync(join.GetStream(), false, joinIdentity, target, generation,
                            store, () => [], _ => [], result => outcome = result, ct, publishAfterDone: true);
                        var stream = host.GetStream();
                        await stream.WriteAsync(Convert.FromHexString(ready), ct);
                        var response = new byte[3];
                        await stream.ReadExactlyAsync(response, ct);
                        Need(response.SequenceEqual(Convert.FromHexString("520044")), "Expected refresh Ready and Done.");
                        await stream.WriteAsync(new byte[] { 0x44 }, ct);
                        await work;
                        Need(outcome is { Completed: true } && outcome.Lan == lan,
                            $"Refresh lost the LAN verification outcome: expected {lan}, got {outcome}.");
                    }
                    var saved = new TrustedRoutes(root, state, (_, _, _, _, _) => throw new InvalidOperationException()).List(target);
                    Need(saved.SequenceEqual([lan == RouteVerification.Verified ? newLan : oldLan]), "Only a verified route may replace a saved LAN route.");
                }
            }
            finally { Directory.Delete(root, recursive: true); }
            Console.WriteLine("PASS trusted refresh preserves distinct mixed verification outcomes and only replaces verified routes");
        }

        async Task RefreshSuppressedIpAsync(bool suppressBeforeOffer)
        {
            string root = Path.Combine(Path.GetTempPath(), "clover-refresh-suppressed-" + Guid.NewGuid().ToString("N"));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct = deadline.Token;
            var target = new TrustRecord("Host", Pin(hostIdentity), PairingState.HostedNetworkId(hostIdentity), true);
            var state = new PairingState(root, _ => new X509Certificate2(joinIdentity));
            var generation = state.Save(target, joinIdentity);
            var offered = new ConnectionRoute(PairingMode.Lan, "192.168.99.2", AutomaticRouteSetup.Port);
            var kept = offered with { Host = "192.168.99.3" };
            var store = new TrustedRoutes(root, state, (_, _, _, _, _) => Task.CompletedTask);
            int probes = 0;
            var refresh = new TrustedRoutes(root, state, (route, _, _, _, _) =>
            {
                Need(route == offered, "Refresh probed a different route than the offered endpoint.");
                Interlocked.Increment(ref probes);
                return Task.CompletedTask;
            });
            try
            {
                await store.CheckAndSaveAsync(kept, joinIdentity, target, generation, ct);
                var overview = PairingState.OverviewRoute(offered.Host);
                store.PublishOverview(overview, joinIdentity, target, generation, ct, () => { });
                if (suppressBeforeOffer) Suppress();

                var (host, join) = await connect(ct);
                using (host)
                using (join)
                {
                    PairingRouteOutcome? outcome = null;
                    var work = AutomaticRouteSetup.RunAsync(join.GetStream(), false, joinIdentity, target,
                        generation, refresh, () => [], _ => [], result => outcome = result, ct, publishAfterDone: true);
                    var stream = host.GetStream();
                    await stream.WriteAsync(Convert.FromHexString("520101C0A86302BDAB"), ct);
                    var response = new byte[3];
                    var read = stream.ReadExactlyAsync(response, ct).AsTask();
                    if (await Task.WhenAny(read, work) == work) await work;
                    await read;
                    Need(response.SequenceEqual(Convert.FromHexString("520044")), "A suppressed LAN offer must not prevent refresh Done.");
                    Need(Volatile.Read(ref probes) == (suppressBeforeOffer ? 0 : 1), "Refresh did not respect suppression at probe admission.");
                    if (!suppressBeforeOffer) Suppress();
                    await stream.WriteAsync(new byte[] { 0x44 }, ct);
                    await work;
                    Need(outcome is { Completed: true, Attempted: 1, Saved: 0, Lan: RouteVerification.Unavailable },
                        $"Refresh must finish without reporting a suppressed LAN route as saved or verified: {outcome}.");
                }
                var reopened = new PairingState(root, _ => new X509Certificate2(joinIdentity));
                Need(new TrustedRoutes(root, reopened, (_, _, _, _, _) => throw new InvalidOperationException())
                    .List(target).SequenceEqual([kept]), "A suppressed LAN offer must not replace the prior trusted-check route.");
            }
            finally { Directory.Delete(root, recursive: true); }
            Console.WriteLine($"PASS trusted refresh completes Done with no saved LAN route when suppressed {(suppressBeforeOffer ? "before the offer" : "after verification")}");

            void Suppress() => state.WithPeer(target, (active, peer, id) =>
            {
                state.ChangeOverviewIp(active, peer.Fingerprint, peer.NetworkId, id, store.List(peer), offered.Host, null, ct, () => { });
                return true;
            });
        }

        async Task ReciprocalAsync(bool joinCanListen = true)
        {
            string root = Path.Combine(Path.GetTempPath(), "clover-auto-routes-" + Guid.NewGuid().ToString("N"));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = deadline.Token;
            var network = PairingState.HostedNetworkId(hostIdentity);
            var hostTrust = new TrustRecord("Host", Pin(hostIdentity), network, true);
            var joinTrust = new TrustRecord("Join", Pin(joinIdentity), network, false);
            // Real isolated loopback TCP listeners. Only fixture addressing is substituted:
            // translate the two legal Ready addresses to the actual loopback endpoints.
            var hostAddress = IPAddress.Parse("127.0.0.2");
            var joinAddress = IPAddress.Parse("127.0.0.3");
            var hostRoute = new ConnectionRoute(PairingMode.Lan, "192.168.99.2", AutomaticRouteSetup.Port);
            var joinRoute = new ConnectionRoute(PairingMode.Lan, "192.168.99.3", AutomaticRouteSetup.Port);
            var hostPath = Path.Combine(root, "host");
            var joinPath = Path.Combine(root, "join");
            PairingState HostState() => new(hostPath, _ => new X509Certificate2(hostIdentity));
            PairingState JoinState() => new(joinPath, _ => new X509Certificate2(joinIdentity));
            var hostState = HostState();
            var joinState = JoinState();
            var unrelated = joinTrust with { Name = "Other enrolled device", Fingerprint = new string('A', 64) };
            hostState.Save(unrelated, hostIdentity);
            int checks = 0;
            var hostStore = new TrustedRoutes(hostPath, hostState, Check);
            var joinStore = new TrustedRoutes(joinPath, joinState, Check);
            Guid? hostGeneration = null, joinGeneration = null;
            try
            {
                using var blocker = new TcpListener(joinAddress, AutomaticRouteSetup.Port) { ExclusiveAddressUse = true };
                if (!joinCanListen) blocker.Start();
                var (host, join) = await connect(ct);
                using (host)
                using (join)
                {
                    var hosting = PairingProtocol.HostAsync(host, hostIdentity, "Host", network,
                        Approve, peer => hostGeneration = hostState.Save(Record(peer), hostIdentity), ct,
                        (stream, role, peer, token) => Setup(stream, role, Record(peer), hostGeneration,
                            hostIdentity, hostAddress, hostRoute, hostStore, token));
                    var joining = PairingProtocol.JoinAsync(join, joinIdentity, "Join",
                        Approve, peer => joinGeneration = joinState.Save(Record(peer), joinIdentity), ct,
                        setupRoutes: (stream, role, peer, token) => Setup(stream, role, Record(peer), joinGeneration,
                            joinIdentity, joinAddress, joinRoute, joinStore, token));
                    await Task.WhenAll(hosting, joining).WaitAsync(ct);
                }
                Need(checks == (joinCanListen ? 2 : 1), "Both Ready frames must settle before checks, and an occupied endpoint must be omitted.");
                var reopened = new TrustedRoutes(hostPath, HostState(), Check);
                Need(reopened.List(joinTrust).SequenceEqual(joinCanListen ? [joinRoute] : []),
                    "The host can persist only the joiner's independently verified route.");
                Need(new TrustedRoutes(joinPath, JoinState(), Check).List(hostTrust).SequenceEqual([hostRoute]),
                    "The joiner must persist its direction even when it could not listen.");
                Need(hostStore.List(unrelated).Count == 0, "A route must not attach to another enrolled peer.");
                await PortClosed(hostAddress, ct);
                if (joinCanListen)
                {
                    await PortClosed(joinAddress, ct);
                    // The hosted peer's route is useful again only when the receiving
                    // joiner explicitly opens the temporary trusted check listener.
                    try { await reopened.TestAsync(joinTrust, ct); throw new InvalidOperationException("Replay connected without an offer."); }
                    catch (ConnectionUnavailableException) { }
                    using var offer = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var endpoint = Endpoint(joinAddress);
                    var listening = TrustedListener.RunAsync(JoinState(), [endpoint], AutomaticRouteSetup.Port,
                        _ => [endpoint], () => ready.SetResult(), offer.Token, target: hostTrust);
                    try
                    {
                        if (await Task.WhenAny(ready.Task, listening).WaitAsync(ct) == listening) await listening;
                        Need(await reopened.TestAsync(joinTrust, ct) == joinRoute, "The selected peer's explicit listener must allow replay.");
                    }
                    finally
                    {
                        await offer.CancelAsync();
                        try { await listening; }
                        catch (OperationCanceledException) when (offer.IsCancellationRequested) { }
                    }
                    await PortClosed(joinAddress, ct);
                }
            }
            finally { Directory.Delete(root, recursive: true); }

            Task Setup(Stream stream, bool hostRole, TrustRecord peer, Guid? generation, X509Certificate2 identity,
                IPAddress address, ConnectionRoute advertisedRoute, TrustedRoutes store, CancellationToken token)
            {
                Need(hostState.List().Contains(joinTrust) && joinState.List().Contains(hostTrust),
                    "No listener or publication before both trust saves and JoinSaved.");
                var endpoint = Endpoint(address);
                return TrustedListener.RunAutomaticAsync([endpoint], identity, network,
                    pin => pin == peer.Fingerprint && store.IsCurrent(identity, peer, generation), _ => [endpoint],
                    (bound, lifetime) => AutomaticRouteSetup.ExchangeAsync(stream, hostRole,
                        bound.Count == 0 ? [] : [advertisedRoute],
                        (route, verify) => store.CheckAndSaveAsync(route, identity, peer, generation, verify), lifetime), token);
            }

            async Task Check(ConnectionRoute route, PairingEndpoint? _, X509Certificate2 identity, TrustRecord peer, CancellationToken token)
            {
                Interlocked.Increment(ref checks);
                var address = route == hostRoute ? hostAddress : route == joinRoute ? joinAddress :
                    throw new InvalidOperationException("Unexpected route wire bytes.");
                var destination = route with { Host = address.ToString() };
                // Pin a different enrolled leaf first. Even an enrolled identity cannot substitute for this setup's peer.
                try
                {
                    await TrustedRouteTransport.CheckAsync(destination, null, identity, peer with { Fingerprint = unrelated.Fingerprint },
                        _ => [Endpoint(IPAddress.Loopback)], token);
                    throw new InvalidOperationException("The temporary check accepted a wrong server pin.");
                }
                catch (AuthenticationException) { }
                await TrustedRouteTransport.CheckAsync(destination, null, identity, peer, _ => [Endpoint(IPAddress.Loopback)], token);
            }
        }
    }

    private static async Task IndependentChecksAsync(Func<CancellationToken, Task<(TcpClient Host, TcpClient Join)>> connect)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = deadline.Token;
        var (host, join) = await connect(ct);
        using (host)
        using (join)
        {
            ConnectionRoute lan = new(PairingMode.Lan, "192.168.99.2", AutomaticRouteSetup.Port);

            bool lanChecked = false;
            var hosting = SimulateOlderPeerAsync();
            var joining = AutomaticRouteSetup.ExchangeAsync(join.GetStream(), false, [], (route, _) =>
            {
                Need(route == lan, "A retired Ready record triggered network action.");
                lanChecked = true;
                return Task.CompletedTask;
            }, ct);
            await Task.WhenAll(hosting, joining);
            Need(lanChecked, "The mixed-version Ready discarded the viable LAN record.");

            async Task SimulateOlderPeerAsync()
            {
                using var stream = host.GetStream();
                await stream.WriteAsync(new byte[] { 0x52, 2, 1, 192, 168, 99, 2, 0xbd, 0xab, 2, 100, 64, 16, 2, 0xbd, 0xab }, ct);
                byte[] reply = new byte[3];
                await stream.ReadExactlyAsync(reply, ct);
                Need(reply.SequenceEqual(new byte[] { 0x52, 0, 0x44 }), "Unexpected LAN-only Ready/Done reply.");
                await stream.WriteAsync(new byte[] { 0x44 }, ct);
            }
        }
        Console.WriteLine("PASS mixed-version Ready keeps LAN and ignores the retired record");
    }

    private static async Task WireRejectionsAsync()
    {
        byte[][] invalid =
        [
            [0x53, 0], // marker
            [0x52, 3], // count
            [0x52, 1, 3, 192, 168, 99, 2, 0xbd, 0xab], // mode
            [0x52, 1, 1, 8, 8, 8, 8, 0xbd, 0xab], // public

            [0x52, 1, 1, 192, 168, 99, 2, 0xbd, 0xaa], // wrong port
            [0x52, 1, 1, 192, 168], // truncated
            [0x52, 2, 1, 192, 168, 99, 2, 0xbd, 0xab, 1, 192, 168, 99, 3, 0xbd, 0xab], // duplicate
            [0x52, 2, 2, 100, 98, 1, 1, 0xbd, 0xab, 1, 192, 168, 99, 3, 0xbd, 0xab], // descending order
        ];
        foreach (var bytes in invalid)
        {
            using var stream = new MemoryStream(bytes, writable: false);
            try
            {
                await AutomaticRouteSetup.ExchangeAsync(stream, false, [], (_, _) =>
                    throw new InvalidOperationException("A malformed Ready started a route check."), CancellationToken.None);
                throw new InvalidOperationException("Malformed Ready did not fail route setup.");
            }
            catch (Exception error) when (error is InvalidDataException or EndOfStreamException) { }
        }
    }

    private static async Task RejectWrongReservedPortAsync()
    {
        byte[][] frames =
        [
            [0x52, 1, 2, 100, 64, 16, 2, 0xbd, 0xaa, 0x44],
            [0x52, 2, 1, 192, 168, 99, 2, 0xbd, 0xab, 2, 100, 64, 16, 2, 0xbd, 0xaa, 0x44],
        ];
        foreach (var frame in frames)
        {
            using var stream = new MemoryStream();
            stream.Write(frame);
            stream.Position = 0;
            try
            {
                await AutomaticRouteSetup.ExchangeAsync(stream, false, [], (_, _) =>
                    throw new InvalidOperationException("Malformed reserved Ready started a LAN route check."), CancellationToken.None);
                throw new InvalidOperationException("A reserved Ready port other than 48555 was accepted.");
            }
            catch (InvalidDataException)
            {
                Need(stream.ToArray().SequenceEqual(frame), "Malformed reserved Ready elicited a reply.");
            }
        }
        Console.WriteLine("PASS reserved-only and mixed Ready with a wrong port are rejected before reply or probe");
    }

    private static PairingEndpoint Endpoint(IPAddress address) =>
        new(PairingMode.Lan, "loopback", "Fixture", new(address, 8, NetworkInterface.LoopbackInterfaceIndex));
    private static string Pin(X509Certificate2 identity) => identity.GetCertHashString(HashAlgorithmName.SHA256);
    private static TrustRecord Record(PairedDevice p) => new(p.Name, p.Fingerprint, p.NetworkId, p.IsCoordinator);
    private static Task<bool> Approve(PairingChallenge _, CancellationToken ct) => Task.FromResult(true);
    private static void Need(bool valid, string why) { if (!valid) throw new InvalidOperationException(why); }

    private static async Task PortClosed(IPAddress address, CancellationToken ct)
    {
        using var client = new TcpClient(AddressFamily.InterNetwork);
        try { await client.ConnectAsync(address, AutomaticRouteSetup.Port, ct); }
        catch (SocketException error) when (error.SocketErrorCode == SocketError.ConnectionRefused) { return; }
        throw new InvalidOperationException("Automatic route listener remained reachable after Done.");
    }
}
