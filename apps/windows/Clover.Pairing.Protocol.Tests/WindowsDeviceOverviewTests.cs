using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Clover.Service.Pairing;

internal static class WindowsDeviceOverviewTests
{
    internal static async Task RunAsync(X509Certificate2 host, X509Certificate2 client, Func<X509Certificate2> create, string? only = null)
    {
        if (only is null or "tray hardware")
        {
            await TrayHardwareAsync(host, client, oldPreference: null);
            await TrayHardwareAsync(host, client, oldPreference: "0");
        }
        if (only is null or "saved route fallback") await SavedRouteFallbackAsync(host, client, create);
        foreach (string behavior in new[] { "role-free with routes", "legacy coordinator", "no reverse route" })
        {
            if (only is not null && only != behavior) continue;
            await Exercise(behavior);
        }

        async Task Exercise(string behavior)
        {
            using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var legacy = behavior == "legacy coordinator";
            var mode = legacy ? PairingMode.Lan : PairingMode.Tailscale;
            var serverAddress = IPAddress.Parse("127.0.77.1");
            var clientAddress = IPAddress.Parse("127.0.77.2");
            var loop = NetworkInterface.GetAllNetworkInterfaces().First(n => n.NetworkInterfaceType == NetworkInterfaceType.Loopback);
            int index = loop.GetIPProperties().GetIPv4Properties().Index;
            var receiving = new PairingEndpoint(mode, "fixture", "fixture", new(serverAddress, 24, index));
            var sending = receiving with { Scope = new(clientAddress, 24, index) };
            var root = Path.Combine(Path.GetTempPath(), "clover-overview-" + Guid.NewGuid().ToString("N"));
            try
            {
                var hostDir = Path.Combine(root, "host");
                var clientDir = Path.Combine(root, "client");
                var serverState = new PairingState(hostDir, createNew => Open(host, createNew));
                var clientState = new PairingState(clientDir, createNew => Open(client, createNew));

                var scope = legacy ? PairingState.HostedNetworkId(host) : Guid.Empty;
                var peer = new PairedDevice("Client", DeviceOverviewTls.Pin(client), scope, false);
                var server = new PairedDevice("Server", DeviceOverviewTls.Pin(host), scope, legacy);
                var clientTrust = new TrustRecord(server.Name, server.Fingerprint, scope, true);
                var serverTrust = new TrustRecord(peer.Name, peer.Fingerprint, scope, false);
                var clientRoutes = new TrustedRoutes(clientDir, clientState, (_, _, _, _, _) => throw new InvalidOperationException());
                var serverRoutes = new TrustedRoutes(hostDir, serverState, (_, _, _, _, _) => throw new InvalidOperationException());
                var forward = new ConnectionRoute(mode, serverAddress.ToString(), 48555);
                var reverse = new ConnectionRoute(mode, clientAddress.ToString(), 48555);
                Enroll();
                var originals = Directory.GetFiles(clientDir).ToDictionary(path => path, File.ReadAllBytes);
                bool reachable = true;
                bool bound = true;
                bool isolated = true;
                Action? duringRead = null;
                int? ingressChecksSinceRead = null;
                int collections = 0;
                var hardware = new DeviceHardware("overview fixture", null, null, null, 0, 0, 0, 0, null);
                using var receiver = new WindowsDeviceOverview(serverState, _ => behavior == "no reverse route"
                    ? throw new InvalidOperationException("Ingress must not consult reverse routes.") : Routes(serverState, serverRoutes, peer),
                    () => { Interlocked.Increment(ref collections); duringRead?.Invoke(); return hardware; }, Network(receiving));
                using var sender = new WindowsDeviceOverview(clientState, _ => Routes(clientState, clientRoutes, server),
                    () => throw new InvalidOperationException("A requester never collects inventory."), Network(sending));
                using var another = create();
                var secondPeer = new PairedDevice("Another client", DeviceOverviewTls.Pin(another), scope, false);
                if (legacy) serverState.Save(new(secondPeer.Name, secondPeer.Fingerprint, scope, false), host);
                else serverState.SavePeerEnrollment(new(secondPeer.Name, secondPeer.Fingerprint), host, ct.Token);
                await receiver.StartAsync([peer, secondPeer]);
                using var outsider = create();
                await Reject(() => Fetch(outsider, scope, clientAddress), "unknown pin");
                await Reject(() => Fetch(client, legacy ? Guid.Empty : Guid.NewGuid(), clientAddress), "wrong network scope");
                await Reject(() => Fetch(client, scope, IPAddress.Parse("127.0.1.2")), "off-link source");
                Need(collections == 0, "Rejected request collected hardware.");
                var reply = await sender.RequestAsync(server, ct.Token);
                Need(reply.Hardware == hardware && collections == 1, $"{behavior}: paired peer did not receive a snapshot by default.");
                Need((await Fetch(another, scope, clientAddress)).Hardware == hardware && collections == 2,
                    $"{behavior}: a second directly paired peer did not receive a snapshot by default.");

                Need(originals.All(item => File.ReadAllBytes(item.Key).SequenceEqual(item.Value)) &&
                    Directory.GetFiles(clientDir).Length == originals.Count, "Overview rewrote enrollment or route state.");
                if (legacy)
                {
                    bound = false;
                    await receiver.StartAsync([peer, secondPeer]);
                    using var retired = new TcpClient();
                    try
                    {
                        await retired.ConnectAsync(serverAddress, DeviceOverviewWire.Port, ct.Token);
                        throw new Exception("Reconciliation left the retired overview listener bound.");
                    }
                    catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionRefused) { }
                    bound = true;
                    await receiver.StartAsync([peer, secondPeer]);
                }
                if (legacy)
                {
                    Need(clientState.WithPeer(clientTrust, (_, _, generation) => generation) is null,
                        "A first coordinator must not need a generation or migration to fetch hardware.");
                    var originalRoute = PairingState.RoutePath(clientDir, null);
                    bool reEnrolled = false;
                    duringRead = () =>
                    {
                        clientState.Remove(clientTrust, ct.Token);
                        var replacement = clientState.Save(clientTrust, client);
                        File.WriteAllBytes(originalRoute, originals[originalRoute]);
                        Need(replacement.HasValue && clientRoutes.ListForPeer(clientTrust).Routes.Count == 0,
                            "Same-leaf coordinator re-enrollment revived the generation-less route.");
                        clientRoutes.PublishVerified([forward], client, clientTrust, replacement, ct.Token);
                        reEnrolled = true;
                    };
                    await Reject(() => sender.RequestAsync(server, ct.Token), "same saved legacy route under a new enrollment");
                    Need(reEnrolled, "The generation switch did not happen inside the in-flight legacy request.");
                    duringRead = null;
                    Need((await sender.RequestAsync(server, ct.Token)).Hardware == hardware,
                        "A fresh request under the new enrollment should work over the freshly verified route.");
                }

                // The collection callback is inside the real responder, after its initial TLS and scope checks.
                await RejectDuringRead(() => reachable = false, "network lost during collection");
                reachable = true;
                await RejectDuringRead(() => isolated = false, "ingress isolation lost during collection");
                isolated = true;
                await RejectDuringRead(() => ingressChecksSinceRead = 0, "ingress lost at publication");
                Need(ingressChecksSinceRead == 2, "Did not reach the final ingress recheck after reauthorization.");
                ingressChecksSinceRead = null;
                await RejectDuringRead(() =>
                {
                    if (legacy)
                    {
                        serverState.Remove(serverTrust, ct.Token);
                        serverState.Save(serverTrust, host);
                    }
                    else
                    {
                        serverState.RemovePeerEnrollment(peer.Fingerprint, ct.Token);
                        serverState.SavePeerEnrollment(new(peer.Name, peer.Fingerprint), host, ct.Token);
                    }
                }, "same certificate re-enrolled during collection");
                int before = collections;
                await Reject(() => Fetch(client, scope, clientAddress), "stale admission cannot serve new enrollment");
                Need(collections == before, "Re-enrolled peer inherited a stale foreground admission.");
                duringRead = receiver.Dispose;
                await Reject(() => Fetch(another, scope, clientAddress), "Devices closed during collection");
                Need(collections == before + 1, "Did not retire the foreground surface inside the responder collection.");
                using var probe = new TcpClient(new IPEndPoint(clientAddress, 0));
                try
                {
                    await probe.ConnectAsync(serverAddress, DeviceOverviewWire.Port, ct.Token);
                    throw new Exception("The TCP listener remained open after leaving Devices.");
                }
                catch (SocketException error) when (error.SocketErrorCode == SocketError.ConnectionRefused) { }
                Console.WriteLine($"PASS production overview listener and requester: {behavior}");

                async Task RejectDuringRead(Action retire, string description)
                {
                    int beforeRead = collections;
                    duringRead = retire;
                    await Reject(() => Fetch(client, scope, clientAddress), description);
                    Need(collections == beforeRead + 1, "Never reached responder collection: " + description);
                }

                WindowsDeviceOverview.Network Network(PairingEndpoint ep) => new(
                    requested => requested == mode && bound ? [ep] : [], i => i == index && isolated &&
                        (!ingressChecksSinceRead.HasValue || ++ingressChecksSinceRead == 1),
                    // A broader route through the same interface can remain after the exact tail route disappears.
                    (i, _) => i == index && (!legacy || reachable), (s, _) => s.InterfaceIndex == index && reachable);

                async Task<DeviceOverviewReply> Fetch(X509Certificate2 identity, Guid id, IPAddress source)
                {
                    using var socket = new TcpClient(new IPEndPoint(source, 0));
                    await socket.ConnectAsync(serverAddress, DeviceOverviewWire.Port, ct.Token);
                    return await DeviceOverviewTls.FetchAsync(socket, identity, server.Fingerprint, id, () => { }, ct.Token);
                }

                void Enroll()
                {
                    if (legacy)
                    {
                        serverRoutes.PublishVerified([reverse], host, serverTrust, serverState.Save(serverTrust, host), ct.Token);
                        clientRoutes.PublishVerified([forward], client, clientTrust, clientState.Save(clientTrust, client), ct.Token);
                    }
                    else
                    {
                        var toServer = new PairingPeer(server.Name, server.Fingerprint);
                        var toClient = new PairingPeer(peer.Name, peer.Fingerprint);
                        var generation = serverState.SavePeerEnrollment(toClient, host, ct.Token);
                        if (behavior != "no reverse route") serverState.PublishPeerRoutes(toClient, host, generation, [reverse], ct.Token, () => { });
                        clientState.PublishPeerRoutes(toServer, client, clientState.SavePeerEnrollment(toServer, client, ct.Token), [forward], ct.Token, () => { });
                    }
                }
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        }
    }

    private static async Task TrayHardwareAsync(X509Certificate2 host, X509Certificate2 client, string? oldPreference)
    {
        var root = Path.Combine(Path.GetTempPath(), "clover-tray-hardware-" + Guid.NewGuid().ToString("N"));
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var address = IPAddress.Parse("127.0.78.1");
        var source = IPAddress.Parse("127.0.78.2");
        int index = NetworkInterface.GetAllNetworkInterfaces().First(n => n.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            .GetIPProperties().GetIPv4Properties().Index;
        var endpoint = new PairingEndpoint(PairingMode.Lan, "fixture", "fixture", new(address, 24, index));
        var peer = new PairedDevice("Paired fixture", DeviceOverviewTls.Pin(client), Guid.Empty, false);
        var hardware = new DeviceHardware("tray fixture", null, null, null, 0, 0, 0, 0, null);
        var preference = Path.Combine(root, "background-hardware-sharing.txt");
        try
        {
            var state = new PairingState(root, createNew => Open(host, createNew));
            state.SavePeerEnrollment(new(peer.Name, peer.Fingerprint), host, ct.Token);
            if (oldPreference is not null) File.WriteAllText(preference, oldPreference);
            Action? duringRead = null;
            using var surface = new WindowsDeviceOverview(state, _ => new([], false),
                () => { duringRead?.Invoke(); return hardware; },
                new(mode => mode == endpoint.Mode ? [endpoint] : [], _ => true, (_, _) => true, (_, _) => true));
            using var tray = new TrayDeviceOverview(surface, () => [peer]);
            var worker = tray.RunAsync(ct.Token);
            try
            {
                Need((await Fetch(waitForStartup: true)).Hardware == hardware,
                    "The tray must serve hardware before opening Devices, regardless of the old preference.");
                using var view = tray.OpenView();
                duringRead = view.Dispose;
                Need((await Fetch()).Hardware == hardware, "Closing the Devices view retired an in-flight tray snapshot.");
                Need((await Fetch()).Hardware == hardware, "The tray did not serve hardware after Devices closed.");
                Need(oldPreference is null ? !File.Exists(preference) : File.ReadAllText(preference) == oldPreference,
                    "The tray changed the retired hardware preference file.");
            }
            finally
            {
                ct.Cancel();
                try { await worker; }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            }
            Console.WriteLine($"PASS tray hardware before Devices, during view retirement and after close ({(oldPreference is null ? "fresh profile" : "retired disabled preference")})");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }

        async Task<DeviceOverviewReply> Fetch(bool waitForStartup = false)
        {
            while (true)
            {
                using var socket = new TcpClient(new IPEndPoint(source, 0));
                try { await socket.ConnectAsync(address, DeviceOverviewWire.Port, ct.Token); }
                catch (SocketException e) when (waitForStartup && e.SocketErrorCode == SocketError.ConnectionRefused)
                {
                    await Task.Delay(20, ct.Token);
                    continue;
                }
                return await DeviceOverviewTls.FetchAsync(socket, client, DeviceOverviewTls.Pin(host), Guid.Empty, () => { }, ct.Token);
            }
        }
    }

    private static async Task SavedRouteFallbackAsync(X509Certificate2 host, X509Certificate2 client, Func<X509Certificate2> create)
    {
        int index = NetworkInterface.GetAllNetworkInterfaces().First(n => n.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            .GetIPProperties().GetIPv4Properties().Index;
        var lan = Endpoint(PairingMode.Lan, "127.0.76.1", 24);
        var tail = Endpoint(PairingMode.Tailscale, "127.0.77.1", 32);
        var lanSource = Endpoint(PairingMode.Lan, "127.0.76.2", 24);
        var tailSource = Endpoint(PairingMode.Tailscale, "127.0.77.2", 32);
        var scope = PairingState.HostedNetworkId(host);
        var peer = new PairedDevice("Server", DeviceOverviewTls.Pin(host), scope, true);
        var requester = new PairedDevice("Client", DeviceOverviewTls.Pin(client), scope, false);
        var knownPeer = new TrustRecord(peer.Name, peer.Fingerprint, scope, true);
        ConnectionRoute[] routes = [Route(tail), Route(lan)];
        using var wrongLeaf = create();
        foreach (var (behavior, expected) in new (string, Type?)[]
        {
            ("pre-TLS LAN loss", null), ("revoked enrollment with LAN loss", typeof(IOException)),
            ("replaced enrollment with LAN loss", typeof(IOException)), ("general IO", typeof(IOException)),
            ("wrong leaf", typeof(AuthenticationException)), ("authenticated EOF", typeof(EndOfStreamException)),
            ("invalid reply", typeof(InvalidDataException)), ("post-auth LAN loss", typeof(IOException)),
        })
        {
            using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var root = Path.Combine(Path.GetTempPath(), "clover-overview-fallback-" + Guid.NewGuid().ToString("N"));
            try
            {
                var clientDir = Path.Combine(root, "client");
                var clientState = new PairingState(clientDir, createNew => Open(client, createNew));
                var savedRoutes = new TrustedRoutes(clientDir, clientState, (_, _, _, _, _) => throw new InvalidOperationException());
                var hostState = new PairingState(Path.Combine(root, "host"), createNew => Open(host, createNew));
                SaveRoutes();
                hostState.Save(new(requester.Name, requester.Fingerprint, scope, false), host);
                using var receiver = new WindowsDeviceOverview(hostState, _ => throw new InvalidOperationException(), () => null,
                    new(mode => mode == PairingMode.Tailscale ? [tail] : [], _ => true, (_, _) => true, (_, _) => true));
                await receiver.StartAsync([requester]);

                using var lanListener = new TcpListener(lan.Scope.Address, DeviceOverviewWire.Port);
                lanListener.Start();
                var probeError = new IOException("Fixture inventory read failed.");
                int lanReads = 0, tailReads = 0;
                bool beforeTls = behavior is "pre-TLS LAN loss" or "revoked enrollment with LAN loss" or
                    "replaced enrollment with LAN loss" or "general IO";
                var lanTask = ServeLan();
                using var sender = new WindowsDeviceOverview(clientState, _ => savedRoutes.ListForPeer(knownPeer),
                    () => throw new InvalidOperationException(), new(Current, _ => true, (_, _) => true, (_, _) => true));
                DeviceOverviewReply? reply = null;
                Exception? failure = null;
                try { reply = await sender.RequestAsync(peer, ct.Token); }
                catch (Exception error) when (error is IOException or AuthenticationException or InvalidDataException) { failure = error; }
                await lanTask;
                Need(lanReads >= (behavior == "post-auth LAN loss" ? 4 : 3), $"{behavior}: did not reach the intended scope check.");
                if (expected is null)
                {
                    Need(failure is null && reply?.Status == DeviceOverviewStatus.InventoryUnavailable && tailReads > 0,
                        $"{behavior}: did not fall back to the saved, pinned Tailscale route. {failure}");
                    Need(reply?.RouteUsed?.Mode == PairingMode.Tailscale && reply.Unavailable?.Single().Mode == PairingMode.Lan,
                        "Fallback must distinguish the Tailscale result from the unavailable saved LAN route.");
                }
                else
                {
                    Need(reply is null && failure?.GetType() == expected && tailReads == 0 &&
                        (behavior != "general IO" || ReferenceEquals(failure, probeError)),
                        $"{behavior}: must fail closed without trying Tailscale. {failure}");
                }
                Console.WriteLine($"PASS saved overview route fallback: {behavior}");

                IReadOnlyList<PairingEndpoint> Current(PairingMode mode)
                {
                    if (mode == PairingMode.Tailscale) { tailReads++; return [tailSource]; }
                    // A literal LAN route reads inventory twice before connect. The third read
                    // checks the connected socket before TLS, the fourth follows mutual TLS.
                    if (++lanReads == 3 && beforeTls)
                    {
                        if (behavior == "general IO") throw probeError;
                        if (behavior is "revoked enrollment with LAN loss" or "replaced enrollment with LAN loss")
                        {
                            clientState.Remove(knownPeer, ct.Token);
                            if (behavior == "replaced enrollment with LAN loss") SaveRoutes();
                        }
                        return [];
                    }
                    return lanReads == 4 && behavior == "post-auth LAN loss" ? [] : [lanSource];
                }

                async Task ServeLan()
                {
                    using var socket = await lanListener.AcceptTcpClientAsync(ct.Token);
                    if (beforeTls)
                    {
                        Need(await socket.GetStream().ReadAsync(new byte[1], ct.Token) == 0,
                            $"{behavior}: sent TLS bytes on a rejected LAN route.");
                        return;
                    }
                    using var tls = new SslStream(socket.GetStream());
                    try
                    {
                        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                        {
                            ServerCertificateContext = SslStreamCertificateContext.Create(behavior == "wrong leaf" ? wrongLeaf : host, null, offline: true),
                            ClientCertificateRequired = true,
                            RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null && DeviceOverviewTls.Pin(cert) == requester.Fingerprint,
                            ApplicationProtocols = [new("clover-device-overview/1")],
                            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        }, ct.Token);
                        if (behavior is "wrong leaf" or "post-auth LAN loss")
                        {
                            Need(await tls.ReadAsync(new byte[1], ct.Token) == 0, $"{behavior}: sent an overview request.");
                            return;
                        }
                        byte[] request = new byte[17];
                        await tls.ReadExactlyAsync(request, ct.Token);
                        Need(request.SequenceEqual(DeviceOverviewWire.Request(scope)), "Wrong overview request scope.");
                        if (behavior == "invalid reply") await tls.WriteAsync((byte[])[0xff, 0, 0], ct.Token);
                        await tls.ShutdownAsync().WaitAsync(ct.Token);
                    }
                    catch (Exception error) when ((behavior is "wrong leaf" or "post-auth LAN loss") &&
                        error is IOException or AuthenticationException) { }
                }

                void SaveRoutes() => savedRoutes.PublishVerified(routes, client, knownPeer,
                    clientState.Save(knownPeer, client), ct.Token);
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        }

        PairingEndpoint Endpoint(PairingMode mode, string address, int prefix) =>
            new(mode, "fixture", "fixture", new(IPAddress.Parse(address), prefix, index));
        static ConnectionRoute Route(PairingEndpoint endpoint) => new(endpoint.Mode, endpoint.Scope.Address.ToString(), 48555);
    }

    private static X509Certificate2 Open(X509Certificate2 identity, bool create)
    {
        Need(!create, "Overview must never create a local identity.");
        return new X509Certificate2(identity);
    }
    private static PeerRoutes Routes(PairingState state, TrustedRoutes routes, PairedDevice peer) => peer.NetworkId == Guid.Empty
        ? new(state.ListPeerRoutes(peer.Fingerprint), false) : routes.ListForPeer(new(peer.Name, peer.Fingerprint, peer.NetworkId, peer.IsCoordinator));
    private static async Task Reject(Func<Task<DeviceOverviewReply>> request, string description)
    {
        try { await request(); }
        catch (Exception error) when (error is IOException or AuthenticationException or SocketException) { return; }
        throw new Exception("Unexpectedly served overview: " + description);
    }
    private static void Need(bool ok, string message) { if (!ok) throw new Exception(message); }
}
