using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Clover.Service.Pairing;

internal static class RouteRecoveryTests
{
    internal static async Task RunAsync(X509Certificate2 host, X509Certificate2 client, Func<X509Certificate2> create)
    {
        if (OperatingSystem.IsWindows())
        {
            using var watch = WindowsPairingIngress.WatchRoutes(_ => { });
            Need(watch?.Registered == true, "Windows IPv4 route-change registration failed.");
            Console.WriteLine("PASS native Windows IPv4 route-change registration and retirement (no network table changes)");
        }
        int index = NetworkInterface.GetAllNetworkInterfaces().First(n => n.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            .GetIPProperties().GetIPv4Properties().Index;
        if (OperatingSystem.IsWindows())
            Need(WindowsPairingIngress.UsesOnLinkIPv4Route(new(IPAddress.Loopback, 8, index), IPAddress.Parse("127.0.0.2")),
                "Native source-specific on-link route readback failed.");
        await LanOnlyAsync(host, client, index);
        await OfferChainAsync(host, client, index);
        using var alien = create();
        foreach (string behavior in new[] { "replace", "startup", "wrong leaf", "scope lost", "v1 candidate", "re-enroll", "foreground ended", "tray quit" })
        {
            using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var root = Path.Combine(Path.GetTempPath(), "clover-route-recovery-" + Guid.NewGuid().ToString("N"));
            try
            {
                var state = new PairingState(root, createNew => createNew ? throw new Exception("Recovery must never create identity.") : new(client));
                var saved = new TrustedRoutes(root, state, (_, _, _, _, _) => throw new Exception("Recovery must never use the temporary check."));
                var known = new TrustRecord("fixture host", DeviceOverviewTls.Pin(host), PairingState.HostedNetworkId(host), true);
                var peer = new PairedDevice(known.Name, known.Fingerprint, known.NetworkId, true);
                ConnectionRoute oldLan = new(PairingMode.Lan, "127.0.76.1", 48555),
                    tail = new(PairingMode.Tailscale, "127.0.77.1", 48555),
                    repaired = new(PairingMode.Lan, "192.168.74.41", 48556) { OverviewOnly = true };
                var generation = state.Save(known, client);
                saved.PublishVerified([oldLan, tail], client, known, generation, ct.Token);
                var originalTrust = Directory.GetFiles(root).Where(p => p != PairingState.RoutePath(root, generation))
                    .ToDictionary(path => path, File.ReadAllBytes);
                var originalRoutes = saved.ListForPeer(known).Routes;
                var lanSource = Endpoint(PairingMode.Lan, "127.0.76.2", 24);
                var tailSource = Endpoint(PairingMode.Tailscale, "127.0.77.2", 32);
                using var fallback = new TcpListener(IPAddress.Parse(tail.Host), DeviceOverviewWire.Port);
                using var replacement = new TcpListener(IPAddress.Parse("127.0.76.41"), DeviceOverviewWire.Port);
                fallback.Start();
                replacement.Start();
                bool tailPresent = true, lanOnLink = true;
                var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var verificationReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var allowVerificationReply = new ManualResetEventSlim();
                var inboundCollected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var allowInboundReply = new ManualResetEventSlim();
                using var sender = new WindowsDeviceOverview(state, _ => saved.ListForPeer(known), () =>
                    {
                        inboundCollected.TrySetResult();
                        allowInboundReply.Wait(ct.Token);
                        return new DeviceHardware("tray hardware fixture", null, null, null, 0, 0, 0, 0, null);
                    },
                    new(mode => mode == PairingMode.Lan ? [lanSource] : tailPresent ? [tailSource] : [],
                        _ => true, (_, _) => true, (scope, _) => scope != lanSource.Scope || Volatile.Read(ref lanOnLink)),
                    (p, cert, active, route, token, requireScope) =>
                    {
                        Need(p == peer && active == generation, "Probe crossed the enrollment generation.");
                        saved.PublishOverview(route, cert, known, active, token, requireScope);
                        published.TrySetResult();
                    });
                using var admit = new ManualResetEventSlim();
                var beforeAdmission = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void BlockAdmission()
                {
                    beforeAdmission.TrySetResult();
                    admit.Wait(ct.Token);
                }
                using var tray = behavior == "tray quit" ? new TrayDeviceOverview(sender, () => [peer], root) : null;
                using var view = tray?.OpenView();
                var controller = tray is null ? null : new Clover.Service.TrayController(async (ready, token) =>
                {
                    using var life = CancellationTokenSource.CreateLinkedTokenSource(token);
                    Task recovery = tray.RunAsync(life.Token);
                    ready();
                    await recovery.ConfigureAwait(false);
                });
                Task? quit = null;
                if (behavior == "startup") WindowsDeviceOverview.TestAdmission = BlockAdmission;
                var startup = view?.StartAsync([peer]) ?? sender.StartAsync([peer]);
                if (behavior == "startup") await beforeAdmission.Task.WaitAsync(ct.Token);
                else await startup;
                if (behavior == "replace") await VerifySeparateUdp(sender, lanSource.Scope.Address, DeviceOverviewTls.Pin(client), ct.Token);
                var fallbackTask = Serve(fallback, host, () => new DeviceHardware("fallback hardware", null, null, null, 0, 0, 0, 0, null),
                    [new(PairingMode.Lan, IPAddress.Parse(repaired.Host))]);
                var verifier = Serve(replacement, behavior == "wrong leaf" ? alien : host, () =>
                {
                    verificationReceived.TrySetResult();
                    allowVerificationReply.Wait(ct.Token);
                    return null;
                });
                try
                {
                    var snapshot = await sender.RequestAsync(peer, ct.Token).WaitAsync(TimeSpan.FromSeconds(5));
                    Need(snapshot.RouteUsed == tail && snapshot.Hardware?.Model == "fallback hardware" && snapshot.Unavailable?.Contains(oldLan) == true,
                        "Saved fallback did not provide hardware independently of repair.");
                    await fallbackTask;
                    if (behavior != "tray quit") admit.Set();
                    await startup;
                    if (behavior is not ("wrong leaf" or "v1 candidate")) await verificationReceived.Task.WaitAsync(ct.Token);
                    Need(!published.Task.IsCompleted && saved.ListForPeer(known).Routes.SequenceEqual(originalRoutes),
                        "Received an address hint, not an independent completed verification.");
                    if (behavior == "re-enroll")
                    {
                        state.Remove(known, ct.Token);
                        Need(state.Save(known, client) != generation, "Fixture must replace the enrolled generation.");
                    }
                    if (behavior == "scope lost") Volatile.Write(ref lanOnLink, false);
                    if (behavior == "foreground ended") sender.Dispose();
                    if (controller is not null)
                    {
                        var recoveryWork = sender.TestRecoveryWork(peer) ?? throw new Exception("Recovery probe was not in flight.");
                        var inbound = FetchInbound();
                        await inboundCollected.Task.WaitAsync(ct.Token);
                        WindowsDeviceOverview.TestAdmission = BlockAdmission;
                        Need(await controller.StartAsync(), "Tray controller did not start.");
                        await beforeAdmission.Task.WaitAsync(ct.Token);
                        quit = controller.QuitAsync();
                        Need(!quit.IsCompleted, "Quit must still be draining the blocked startup refresh.");
                        allowInboundReply.Set();
                        allowVerificationReply.Set();
                        var sentHardware = await inbound;
                        await verifier;
                        await recoveryWork.WaitAsync(ct.Token);
                        var savedAfterQuit = new TrustedRoutes(root, state, (_, _, _, _, _) => throw new Exception());
                        bool savedRoute = published.Task.IsCompleted || !savedAfterQuit.ListForPeer(known).Routes.SequenceEqual(originalRoutes);
                        Need(!sentHardware && !savedRoute,
                            $"Tray Quit allowed publication while refresh was held: overview={sentHardware}, route={savedRoute}.");
                        Need(!quit.IsCompleted && !admit.IsSet, "Publication must retire before startup refresh drains.");
                        await RequireListenerClosed();
                    }
                    allowVerificationReply.Set();
                    await verifier;
                    if (behavior is "replace" or "startup")
                    {
                        await published.Task.WaitAsync(ct.Token);
                        var reopened = new TrustedRoutes(root, state, (_, _, _, _, _) => throw new Exception());
                        Need(reopened.ListForPeer(known).Routes.OrderBy(r => r.Mode).SequenceEqual([repaired, oldLan, tail]),
                            "Reopened routes did not prefer repaired LAN or retain previous routes.");
                        Need(originalTrust.All(item => File.ReadAllBytes(item.Key).SequenceEqual(item.Value)), "Recovery changed trust files.");
                        tailPresent = false;
                        var direct = Serve(replacement, host, () => new DeviceHardware("replacement hardware", null, null, null, 0, 0, 0, 0, null));
                        Need((await sender.RequestAsync(peer, ct.Token)).RouteUsed == repaired,
                            "Repaired LAN did not work with the fallback scope gone.");
                        await direct;
                    }
                    else
                    {
                        while (sender.Health(peer).Searching) await Task.Delay(20, ct.Token);
                        Need(!published.Task.IsCompleted && !saved.ListForPeer(known).Routes.Contains(repaired),
                            "A rejected, stale or retired candidate was published.");
                    }
                    Console.WriteLine($"PASS overview recovery independent probe, guarded persistence and fallback: {behavior}");
                }
                finally
                {
                    admit.Set();
                    WindowsDeviceOverview.TestAdmission = null;
                    allowInboundReply.Set();
                    allowVerificationReply.Set();
                    if (controller is not null) await (quit ?? controller.QuitAsync()).WaitAsync(ct.Token);
                }

                if (controller is not null)
                {
                    Need(controller.Status == Clover.Service.TrayStatus.Stopped, "Tray Quit did not drain successfully.");
                    await RequireListenerClosed(); // Releasing the late startup cannot reopen its listener.
                    Console.WriteLine("PASS tray Quit withdrew overview and route publication before blocked startup drained");
                }

                async Task RequireListenerClosed()
                {
                    using var socket = new TcpClient();
                    try { await socket.ConnectAsync(lanSource.Scope.Address, DeviceOverviewWire.Port, ct.Token); }
                    catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionRefused) { return; }
                    throw new Exception("Quit left the overview TCP listener bound.");
                }

                async Task<bool> FetchInbound()
                {
                    using var socket = new TcpClient(new IPEndPoint(IPAddress.Parse("127.0.76.3"), 0));
                    await socket.ConnectAsync(lanSource.Scope.Address, DeviceOverviewWire.Port, ct.Token);
                    try
                    {
                        await DeviceOverviewTls.FetchAsync(socket, host, DeviceOverviewTls.Pin(client), known.NetworkId,
                            () => { }, ct.Token);
                        return true;
                    }
                    catch (Exception e) when (e is IOException or SocketException or AuthenticationException) { return false; }
                }

                async Task Serve(TcpListener listener, X509Certificate2 cert, Func<DeviceHardware?> collect,
                    DeviceRouteOffer[]? offers = null)
                {
                    using var socket = await listener.AcceptTcpClientAsync(ct.Token);
                    try
                    {
                        if (behavior == "v1 candidate" && listener == replacement)
                        {
                            using var tls = new SslStream(socket.GetStream());
                            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                            {
                                ServerCertificateContext = SslStreamCertificateContext.Create(host, null, offline: true),
                                ClientCertificateRequired = true,
                                RemoteCertificateValidationCallback = (_, leaf, _, _) => leaf is not null &&
                                    DeviceOverviewTls.Pin(leaf) == DeviceOverviewTls.Pin(client),
                                ApplicationProtocols = [new("clover-device-overview/1")],
                            }, ct.Token);
                            var request = new byte[17];
                            await tls.ReadExactlyAsync(request, ct.Token);
                            Need(request.SequenceEqual(DeviceOverviewWire.Request(known.NetworkId)), "Unexpected v1 fixture request.");
                            await tls.WriteAsync(DeviceOverviewWire.Encode(new(DeviceOverviewStatus.InventoryUnavailable)), ct.Token);
                            await tls.ShutdownAsync().WaitAsync(ct.Token);
                            return;
                        }
                        await DeviceOverviewTls.ServeAsync(socket, cert, pin => pin == DeviceOverviewTls.Pin(client) ? known.NetworkId : null,
                            collect, write => write(), ct.Token, () => offers ?? []);
                    }
                    catch (Exception e) when (behavior != "replace" && e is IOException or AuthenticationException or SocketException) { }
                }
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        }

        PairingEndpoint Endpoint(PairingMode mode, string address, int prefix) =>
            new(mode, "fixture", "fixture", new(IPAddress.Parse(address), prefix, index));
    }

    private static async Task LanOnlyAsync(X509Certificate2 host, X509Certificate2 client, int index)
    {
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var root = Path.Combine(Path.GetTempPath(), "clover-route-lan-only-" + Guid.NewGuid().ToString("N"));
        try
        {
            var state = new PairingState(root, createNew => createNew ? throw new Exception() : new(client));
            var pin = DeviceOverviewTls.Pin(host);
            var generation = state.SavePeerEnrollment(new("role-free host", pin), client, ct.Token);
            var peer = new PairedDevice("role-free host", pin, Guid.Empty, false);
            var route = new ConnectionRoute(PairingMode.Lan, "192.168.74.41", 48556) { OverviewOnly = true };
            var source = new PairingLanScope(IPAddress.Parse("127.0.76.2"), 24, index);
            var endpoint = new PairingEndpoint(PairingMode.Lan, "fixture", "fixture", source);
            using var listener = new TcpListener(IPAddress.Parse("127.0.76.41"), DeviceOverviewWire.Port);
            listener.Start();
            WindowsDeviceOverview.TestDiscoveryHints = [new("Clover", IPAddress.Parse(route.Host), pin, true, source)];
            int publications = 0, reads = 0, routeReads = 0;
            var bothReadBeforeProof = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var sender = new WindowsDeviceOverview(state, _ =>
                {
                    var routes = state.ListPeerRoutes(pin);
                    if (Interlocked.Increment(ref routeReads) == 3) bothReadBeforeProof.TrySetResult();
                    return new(routes, false);
                }, () => null,
                new(mode => mode == PairingMode.Lan ? [endpoint] : [], _ => true, (_, _) => true, (_, _) => true),
                (_, cert, active, verified, token, requireScope) =>
                {
                    Need(active == generation && verified == route, "Wrong role-free recovered route.");
                    state.PublishPeerOverview(pin, cert, generation, verified, token, requireScope);
                    Interlocked.Increment(ref publications);
                });
            using var hold = new ManualResetEventSlim();
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var server = Task.Run(async () =>
            {
                for (int i = 0; i < 3; i++)
                {
                    using var socket = await listener.AcceptTcpClientAsync(ct.Token);
                    await DeviceOverviewTls.ServeAsync(socket, host, key => key == DeviceOverviewTls.Pin(client) ? Guid.Empty : null,
                        () =>
                        {
                            if (Interlocked.Increment(ref reads) == 1) { reached.TrySetResult(); hold.Wait(ct.Token); }
                            return null;
                        }, write => write(), ct.Token);
                }
            });
            await sender.StartAsync([peer]);
            await reached.Task.WaitAsync(ct.Token);
            var first = sender.RequestAsync(peer, ct.Token);
            var second = sender.RequestAsync(peer, ct.Token);
            await bothReadBeforeProof.Task.WaitAsync(ct.Token);
            Need(state.ListPeerRoutes(pin).Count == 0 && sender.Health(peer).Searching, "A LAN hint was treated as verified before EOF.");
            hold.Set();
            var replies = await Task.WhenAll(first, second);
            await server;
            Need(publications == 1 && reads == 3 && replies.All(r => r.RouteUsed == route) &&
                new PairingState(root, _ => new(client)).ListPeerRoutes(pin).SequenceEqual([route]),
                "LAN-only recovery did not coalesce and retain the current generation's route.");
            Console.WriteLine("PASS LAN-only coalesced recovery with no saved routes and persisted role-free generation (injected UDP hint, real Schannel)");
        }
        finally
        {
            WindowsDeviceOverview.TestDiscoveryHints = null;
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static async Task OfferChainAsync(X509Certificate2 host, X509Certificate2 client, int index)
    {
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var dir = Path.Combine(Path.GetTempPath(), "clover-route-chain-" + Guid.NewGuid().ToString("N"));
        var pin = DeviceOverviewTls.Pin(host);
        var peer = new PairedDevice("fixture", pin, Guid.Empty, false);
        var state = new PairingState(dir, _ => new(client));
        var lan1 = new DeviceRouteOffer(PairingMode.Lan, IPAddress.Parse("192.168.74.41"));
        var lan2 = new DeviceRouteOffer(PairingMode.Lan, IPAddress.Parse("192.168.74.42"));
        var lan3 = new DeviceRouteOffer(PairingMode.Lan, IPAddress.Parse("192.168.74.43"));
        var tail = new DeviceRouteOffer(PairingMode.Tailscale, IPAddress.Parse("100.101.40.20"));
        var lanScope = new PairingLanScope(IPAddress.Parse("127.0.76.2"), 24, index);
        var tailScope = new PairingLanScope(IPAddress.Parse("127.0.77.2"), 32, index);
        using var first = new TcpListener(IPAddress.Parse("127.0.76.41"), DeviceOverviewWire.Port);
        using var second = new TcpListener(IPAddress.Parse("127.0.76.42"), DeviceOverviewWire.Port);
        using var third = new TcpListener(IPAddress.Parse("127.0.77.1"), DeviceOverviewWire.Port);
        using var fourth = new TcpListener(IPAddress.Parse("127.0.76.43"), DeviceOverviewWire.Port);
        try
        {
            var generation = state.SavePeerEnrollment(new(peer.Name, pin), client, ct.Token);
            WindowsDeviceOverview.TestDiscoveryHints = [new("Clover", lan1.Address, pin, true, lanScope)];
            using var sender = new WindowsDeviceOverview(state, _ => new(state.ListPeerRoutes(pin), false), () => null,
                new(mode => [new(mode, "fixture", "fixture", mode == PairingMode.Lan ? lanScope : tailScope)],
                    _ => true, (_, _) => true, (_, _) => true),
                (_, cert, active, route, token, live) => state.PublishPeerOverview(pin, cert, active ?? generation, route, token, live));
            first.Start(); second.Start(); third.Start(); fourth.Start();
            var servers = new[] { Serve(first, [lan1, lan2, lan3, tail]), Serve(second, [lan1, tail]),
                Serve(third, [lan1, lan2]), Serve(fourth, []) };
            await sender.StartAsync([peer]);
            while (sender.Health(peer).Searching) await Task.Delay(10, ct.Token);
            var routes = state.ListPeerRoutes(pin);
            Need(routes.Select(r => r.Host).ToHashSet().SetEquals(new[] { lan1, lan2, lan3, tail }.Select(x => x.Address.ToString())),
                "Discovery did not continue through every LAN endpoint and the independent Tailscale offer.");
            await Task.WhenAll(servers);
            Console.WriteLine("PASS discovery → pinned LAN → independent LAN and Tailscale candidates with cyclic, deduped offers");
        }
        finally
        {
            WindowsDeviceOverview.TestDiscoveryHints = null;
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }

        async Task Serve(TcpListener listener, DeviceRouteOffer[] offers)
        {
            using var accepted = await listener.AcceptTcpClientAsync(ct.Token);
            await DeviceOverviewTls.ServeAsync(accepted, host,
                key => key == DeviceOverviewTls.Pin(client) ? Guid.Empty : null, () => null, write => write(), ct.Token, () => offers);
        }
    }

    private static async Task VerifySeparateUdp(WindowsDeviceOverview surface, IPAddress target, string pin, CancellationToken ct)
    {
        using var socket = new UdpClient(new IPEndPoint(IPAddress.Parse("127.0.76.6"), 0));
        var dest = new IPEndPoint(target, PairingDiscovery.RecoveryUdpPort);
        var nonce = Guid.NewGuid();
        await socket.SendAsync(PairingLanProtocol.PeerQuery(nonce), dest, ct);
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            deadline.CancelAfter(200);
            try { await socket.ReceiveAsync(deadline.Token); throw new Exception("Recovery UDP replied to enrollment-era v2."); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        await socket.SendAsync(PairingLanProtocol.CapabilityQuery(nonce), dest, ct);
        var reply = await socket.ReceiveAsync(ct);
        Need(reply.RemoteEndPoint.Address.Equals(target) &&
            PairingLanProtocol.TryReadCapabilityReply(reply.Buffer, nonce, out var name, out var leaf, out bool live) &&
            name == "Clover" && leaf == pin && live, "Recovery UDP did not report the exact live scoped service.");
        Need(surface.Health(new("fixture", pin, Guid.Empty, false)).Observed.Count == 0, "Recovery UDP advertised trust instead of a hint.");
        Console.WriteLine("PASS real scoped recovery UDP 48557, exact source, v4 only, anonymized name");
    }

    private static void Need(bool ok, string detail) { if (!ok) throw new Exception(detail); }
}
