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
        await TrayProbesSavedPeerAsync(host, client, index);
        await ReceiptDeferralAsync(host, client, index);
        await LanOnlyAsync(host, client, index);
        await RunBackgroundAsync(host, client);
        await OfferChainAsync(host, client, index);
    }

    private static async Task TrayProbesSavedPeerAsync(X509Certificate2 host, X509Certificate2 client, int index)
    {
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        var root = Path.Combine(Path.GetTempPath(), "clover-route-health-" + Guid.NewGuid().ToString("N"));
        try
        {
            var pin = DeviceOverviewTls.Pin(host);
            var peer = new PairedDevice("background health", pin, Guid.Empty, false);
            var scope = new PairingLanScope(IPAddress.Parse("127.0.76.2"), 24, index);
            var route = new ConnectionRoute(PairingMode.Lan, "192.168.74.42", DeviceOverviewWire.Port) { OverviewOnly = true };
            var state = new PairingState(root, _ => new(client));
            var enrollment = state.SavePeerEnrollment(new(peer.Name, pin), client, ct.Token);
            state.PublishPeerOverview(pin, client, enrollment, route, ct.Token, () => { });
            var bind = new IPEndPoint(IPAddress.Parse("127.0.76.42"), DeviceOverviewWire.Port);
            using var listener = new TcpListener(bind);
            listener.Start();
            using var surface = new WindowsDeviceOverview(state, _ => new([route], false), () => null,
                new(mode => [new(mode, "fixture", "fixture", scope)], _ => true, (_, _) => true, (_, _) => true));
            using var tray = new TrayDeviceOverview(surface, () => [peer]);
            var owner = tray.RunAsync(ct.Token);
            try
            {
                var receipt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var first = Serve(listener, async () => { receipt.TrySetResult(); await release.Task.WaitAsync(ct.Token); });
                await receipt.Task.WaitAsync(ct.Token);
                using (var view = tray.OpenView())
                {
                    view.SetVisiblePeer(peer);
                    for (int i = 0; i < 10; i++) view.RetryRoutes(peer);
                    Need(view.Health(peer).Checking == route && !listener.Pending(), "Explicit retry duplicated an unfinished probe.");
                }
                release.SetResult();
                await first;
                await Until(RouteEvidence.Verified);
                Console.WriteLine("PASS tray owner probes a saved peer without a Devices view or hardware read");

                listener.Stop();
                using var retryView = tray.OpenView();
                retryView.SetVisiblePeer(peer);
                retryView.RetryRoutes(peer);
                await Until(RouteEvidence.Unavailable);
                Need(retryView.Health(peer).RetryInMs is > 0, "Confirmed loss did not schedule a retry deadline.");
                using var returned = new TcpListener(bind);
                returned.Start();
                var recovery = new TaskCompletionSource<ConnectionRoute>(TaskCreationOptions.RunContinuationsAsynchronously);
                retryView.RouteRecovered += (_, recovered) => recovery.TrySetResult(recovered);
                var again = Serve(returned);
                retryView.RetryRoutes(peer);
                await again;
                Need(await recovery.Task.WaitAsync(ct.Token) == route, "Reconnection did not emit the authenticated saved route.");
                await Until(RouteEvidence.Verified);
                Console.WriteLine("PASS coalesced manual retry, confirmed loss, retry deadline, and tray recovery signal");
            }
            catch (OperationCanceledException) { throw new Exception("Tray did not verify its saved peer without a Devices view."); }
            finally
            {
                await ct.CancelAsync();
                try { await owner; } catch (OperationCanceledException) { }
            }
            async Task Until(RouteEvidence evidence)
            {
                while (surface.Health(peer).Observed.GetValueOrDefault((route.Mode, route.Host)) != evidence)
                    await Task.Delay(10, ct.Token);
            }

            async Task Serve(TcpListener server, Func<Task>? onReceipt = null)
            {
                using var socket = await server.AcceptTcpClientAsync(ct.Token);
                int writes = 0;
                await DeviceOverviewTls.ServeAsync(socket, host, key => key == DeviceOverviewTls.Pin(client) ? Guid.Empty : null,
                    () => throw new Exception("The background health check fetched hardware."), async write =>
                    {
                        await write();
                        if (++writes == 2 && onReceipt is not null) await onReceipt();
                    }, ct.Token);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    private static async Task ReceiptDeferralAsync(X509Certificate2 host, X509Certificate2 client, int index)
    {
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var root = Path.Combine(Path.GetTempPath(), "clover-route-receipt-" + Guid.NewGuid().ToString("N"));
        var local = IPAddress.Parse("127.0.76.2");
        var remote = IPAddress.Parse("127.0.76.42");
        int port = DeviceOverviewWire.Port;
        var scope = new PairingLanScope(local, 24, index);
        var pin = DeviceOverviewTls.Pin(host);
        var peer = new PairedDevice("receipt peer", pin, Guid.Empty, false);
        // The logical and actual addresses must match to prove the exact saved path.
        var route = new ConnectionRoute(PairingMode.Lan, remote.ToString(), port) { OverviewOnly = true };
        var state = new PairingState(root, _ => new(client));
        state.SavePeerEnrollment(new(peer.Name, pin), client, ct.Token);
        WindowsDeviceOverview.TestRecoveryClock = 10_000;
        bool exact = true;
        bool offerAlternate = false;
        int retireOnCheck = 0;
        try
        {
            using var surface = new WindowsDeviceOverview(state, _ => new([route], false), () => throw new Exception("Health read inventory."),
                new(mode => offerAlternate
                    ? [new(mode, "fixture", "fixture", scope), new(mode, "alternate", "alternate", new(IPAddress.Parse("127.0.76.3"), 16, index))]
                    : [new(mode, "fixture", "fixture", scope)], _ => true, (_, _) => true, (source, _) =>
                {
                    if (source != scope) return true;
                    // Keep the exact binding and best interface unchanged. Lose only the on-link route
                    // just as the final pre-connect check returns its positive result.
                    bool wasExact = Volatile.Read(ref exact);
                    if (retireOnCheck > 0 && --retireOnCheck == 0) Volatile.Write(ref exact, false);
                    return wasExact;
                }));
            using var listener = new TcpListener(remote, port);
            listener.Start();
            surface.EnableHealth();
            await surface.StartAsync([peer]);
            WindowsDeviceOverview.TestRecoveryClock = 11_000;
            await Task.WhenAll(Serve(), surface.RunTestHealthRound()).WaitAsync(ct.Token);
            Need(surface.Health(peer).Observed.GetValueOrDefault((route.Mode, route.Host)) == RouteEvidence.Verified,
                "Initial outbound health proof missing.");

            WindowsDeviceOverview.TestRecoveryClock = 69_000;
            await Incoming();
            WindowsDeviceOverview.TestRecoveryClock = 78_000;
            await surface.RunTestHealthRound().WaitAsync(ct.Token);
            Need(!listener.Pending(), "A fresh exact-path inbound receipt did not defer an idle probe.");

            WindowsDeviceOverview.TestRecoveryClock = 119_000;
            await Incoming();
            WindowsDeviceOverview.TestRecoveryClock = 122_000;
            await Task.WhenAll(Serve(), surface.RunTestHealthRound()).WaitAsync(ct.Token);
            Console.WriteLine("PASS receipts defer only routine idle health; a recent receipt cannot defer the outbound proof cap");

            surface.RetryRoutes(peer);
            await Task.WhenAll(Serve(() => Volatile.Write(ref exact, false)), surface.RunTestHealthRound()).WaitAsync(ct.Token);
            Need(surface.Health(peer).Observed.GetValueOrDefault((route.Mode, route.Host)) == RouteEvidence.Verified,
                "Retiring the exact path after the receipt published a new peer failure instead of discarding the exchange.");
            Console.WriteLine("PASS health discards an exchange when the exact path retires before EOF");

            listener.Stop();
            offerAlternate = true;
            for (int i = 0; i < 2; i++)
            {
                Volatile.Write(ref exact, true);
                retireOnCheck = 2;
                WindowsDeviceOverview.TestRecoveryClock += 70_000;
                await surface.RunTestHealthRound().WaitAsync(ct.Token);
                Need(!Volatile.Read(ref exact), "Fixture did not retire the exact attempted path at TCP connect.");
            }
            var health = surface.Health(peer);
            Need(health.Observed.GetValueOrDefault((route.Mode, route.Host)) == RouteEvidence.Verified && health.RetryInMs is null,
                "TCP failure on a retired exact path was counted as peer loss while another binding was eligible.");
            Console.WriteLine("PASS failed TCP connect on a retired exact path is not peer loss even with another eligible binding");

            async Task Incoming()
            {
                using var socket = new TcpClient(new IPEndPoint(remote, 0));
                await socket.ConnectAsync(local, port, ct.Token);
                await DeviceOverviewTls.ProbeAsync(socket, host, DeviceOverviewTls.Pin(client), Guid.Empty, () => { }, ct.Token);
            }

            async Task Serve(Action? afterReceipt = null)
            {
                using var socket = await listener.AcceptTcpClientAsync(ct.Token);
                await DeviceOverviewTls.ServeAsync(socket, host, key => key == DeviceOverviewTls.Pin(client) ? Guid.Empty : null,
                    () => throw new Exception("Health fetched remote inventory."), write => write(), ct.Token, healthReceipt: afterReceipt);
            }
        }
        finally
        {
            WindowsDeviceOverview.TestRecoveryClock = null;
            Directory.Delete(root, true);
        }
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
            await VerifySeparateUdp(sender, source.Address, DeviceOverviewTls.Pin(client), ct.Token);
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

    internal static async Task RunBackgroundAsync(X509Certificate2 host, X509Certificate2 client)
    {
        int index = NetworkInterface.GetAllNetworkInterfaces().First(n => n.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            .GetIPProperties().GetIPv4Properties().Index;
        await BackgroundReturnAsync(host, client, index);
        await BackgroundReturnAsync(host, client, index, localChange: true);
        await SameAddressAsync(host, client, index);
        await RotatingBackgroundAsync(host, client, index);
        await QueuedBackgroundPeerAsync(host, client, index);
    }

    private static async Task QueuedBackgroundPeerAsync(X509Certificate2 host, X509Certificate2 client, int index)
    {
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var release = new ManualResetEventSlim();
        var root = Path.Combine(Path.GetTempPath(), "clover-background-queued-" + Guid.NewGuid().ToString("N"));
        var state = new PairingState(root, _ => new(client));
        var pin = DeviceOverviewTls.Pin(host);
        var peer = new PairedDevice("reachable peer", pin, Guid.Empty, false);
        PairedDevice[] blockers = [new("slow peer 1", 1.ToString("X64"), Guid.Empty, false),
            new("slow peer 2", 2.ToString("X64"), Guid.Empty, false)];
        var scope = new PairingLanScope(IPAddress.Parse("127.0.76.2"), 24, index);
        var route = new ConnectionRoute(PairingMode.Lan, "192.168.74.42", DeviceOverviewWire.Port) { OverviewOnly = true };
        var occupied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int active = 0;
        try
        {
            foreach (var enrolled in blockers.Append(peer))
                state.SavePeerEnrollment(new(enrolled.Name, enrolled.Fingerprint), client, ct.Token);
            WindowsDeviceOverview.TestDiscoveryHints = [.. blockers.Select(p =>
                new NearbyDevice("Clover", IPAddress.Parse("192.168.74.41"), p.Fingerprint, true, scope)),
                new("Clover", IPAddress.Parse(route.Host), pin, true, scope)];
            using var sender = new WindowsDeviceOverview(state, p =>
                {
                    if (p != peer)
                    {
                        if (Interlocked.Increment(ref active) == blockers.Length) occupied.TrySetResult();
                        release.Wait(ct.Token); // Hold both slots at the probe boundary past a full job budget.
                    }
                    return new(state.ListPeerRoutes(p.Fingerprint), false);
                }, () => null,
                new(mode => mode == PairingMode.Lan ? [new(mode, "fixture", "fixture", scope)] : [],
                    _ => true, (_, _) => true, (_, _) => true),
                (p, cert, generation, verified, token, live) =>
                    state.PublishPeerOverview(p.Fingerprint, cert, generation!.Value, verified, token, live));
            sender.RoutesChanged += p =>
            {
                if (p == peer && sender.Health(p).Searching) queued.TrySetResult();
            };
            using var listener = new TcpListener(IPAddress.Parse("127.0.76.42"), DeviceOverviewWire.Port);
            listener.Start();
            await sender.StartAsync(blockers);
            await occupied.Task.WaitAsync(ct.Token);
            await sender.StartAsync([.. blockers, peer]);
            var round = sender.TestBackgroundWork;
            await queued.Task.WaitAsync(ct.Token);
            await Task.Delay(TimeSpan.FromSeconds(14.25), ct.Token);
            Need(!listener.Pending(), "A queued peer bypassed the two occupied recovery slots.");
            release.Set();
            var serve = Serve();
            await round.WaitAsync(ct.Token);
            Need(new PairingState(root, _ => new(client)).ListPeerRoutes(pin).SequenceEqual([route]),
                "Queued LAN peer lost its verification budget before either recovery slot was free.");
            await serve;
            Console.WriteLine("PASS queued background LAN peer retains a full verification budget after both slots stall");

            async Task Serve()
            {
                using var accepted = await listener.AcceptTcpClientAsync(ct.Token);
                await DeviceOverviewTls.ServeAsync(accepted, host,
                    key => key == DeviceOverviewTls.Pin(client) ? Guid.Empty : null, () => null, write => write(), ct.Token);
            }
        }
        finally
        {
            release.Set();
            await ct.CancelAsync();
            WindowsDeviceOverview.TestDiscoveryHints = null;
            Directory.Delete(root, true);
        }
    }

    private static async Task RotatingBackgroundAsync(X509Certificate2 host, X509Certificate2 client, int index)
    {
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var root = Path.Combine(Path.GetTempPath(), "clover-background-rotation-" + Guid.NewGuid().ToString("N"));
        var state = new PairingState(root, _ => new(client));
        var pin = DeviceOverviewTls.Pin(host);
        var peer = new PairedDevice("returning device", pin, Guid.Empty, false);
        PairedDevice[] enrolled = [.. Enumerable.Range(1, 32).Select(i => new PairedDevice($"fixture {i}", i.ToString("X64"), Guid.Empty, false)), peer];
        var scope = new PairingLanScope(IPAddress.Parse("127.0.76.2"), 24, index);
        var route = new ConnectionRoute(PairingMode.Lan, "192.168.74.42", DeviceOverviewWire.Port) { OverviewOnly = true };
        try
        {
            foreach (var p in enrolled) state.SavePeerEnrollment(new(p.Name, p.Fingerprint), client, ct.Token);
            WindowsDeviceOverview.TestRecoveryClock = 5_000;
            // Earlier non-target replies fill the protocol's response cap unless the scan admits its own batch.
            WindowsDeviceOverview.TestDiscoveryHints = [.. enrolled[..^1].Select((p, i) =>
                new NearbyDevice("Clover", IPAddress.Parse($"192.168.74.{100 + i}"), p.Fingerprint, true, scope)),
                new("Clover", IPAddress.Parse(route.Host), pin, true, scope)];
            using var sender = new WindowsDeviceOverview(state, p => new(state.ListPeerRoutes(p.Fingerprint), false), () => null,
                new(mode => mode == PairingMode.Lan ? [new(mode, "fixture", "fixture", scope)] : [],
                    _ => true, (_, _) => true, (_, _) => true),
                (p, cert, active, verified, token, live) => state.PublishPeerOverview(p.Fingerprint, cert, active!.Value, verified, token, live));
            using var listener = new TcpListener(IPAddress.Parse("127.0.76.42"), DeviceOverviewWire.Port);
            listener.Start();
            var server = Serve();
            await sender.StartAsync(enrolled);
            await sender.TestBackgroundWork.WaitAsync(ct.Token);
            for (int round = 0; round < 2; round++)
            {
                Need(state.ListPeerRoutes(pin).Count == 0 && !listener.Pending(), "A recovery round exceeded the bounded enrollment batch.");
                WindowsDeviceOverview.TestRecoveryClock += 2_000;
                await sender.RunTestBackgroundRound().WaitAsync(ct.Token);
            }
            Need(new PairingState(root, _ => new(client)).ListPeerRoutes(pin).SequenceEqual([route]),
                "Subsequent bounded background rounds starved a currently enrolled peer beyond the startup batch.");
            await server;
            Console.WriteLine("PASS bounded background batches rotate to enrolled LAN peers outside the startup batch");

            async Task Serve()
            {
                using var accepted = await listener.AcceptTcpClientAsync(ct.Token);
                await DeviceOverviewTls.ServeAsync(accepted, host,
                    key => key == DeviceOverviewTls.Pin(client) ? Guid.Empty : null, () => null, write => write(), ct.Token);
            }
        }
        finally
        {
            await ct.CancelAsync();
            WindowsDeviceOverview.TestRecoveryClock = null;
            WindowsDeviceOverview.TestDiscoveryHints = null;
            Directory.Delete(root, true);
        }
    }

    private static async Task SameAddressAsync(X509Certificate2 host, X509Certificate2 client, int index)
    {
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var root = Path.Combine(Path.GetTempPath(), "clover-background-same-ip-" + Guid.NewGuid().ToString("N"));
        var pin = DeviceOverviewTls.Pin(host);
        var peer = new PairedDevice("fixture", pin, Guid.Empty, false);
        var scope = new PairingLanScope(IPAddress.Parse("127.0.76.2"), 24, index);
        var route = new ConnectionRoute(PairingMode.Lan, "192.168.74.42", DeviceOverviewWire.Port) { OverviewOnly = true };
        var state = new PairingState(root, _ => new(client));
        var generation = state.SavePeerEnrollment(new(peer.Name, pin), client, ct.Token);
        var originalTrust = Directory.GetFiles(root).ToDictionary(path => path, File.ReadAllBytes);
        int proofs = 0;
        try
        {
            using var sender = new WindowsDeviceOverview(state, _ => new(state.ListPeerRoutes(pin), false), () => null,
                new(mode => mode == PairingMode.Lan ? [new(mode, "fixture", "fixture", scope)] : [],
                    _ => true, (_, _) => true, (_, _) => true),
                (_, cert, active, verified, token, live) =>
                {
                    Need(active == generation && verified == route, "Background LAN proof crossed the enrollment or target.");
                    state.PublishPeerOverview(pin, cert, generation, verified, token, live);
                    Interlocked.Increment(ref proofs);
                });
            WindowsDeviceOverview.TestRecoveryClock = 5_000;
            WindowsDeviceOverview.TestDiscoveryHints = [new("Clover", IPAddress.Parse(route.Host), pin, true, scope)];
            using (var listener = new TcpListener(IPAddress.Parse("127.0.76.42"), DeviceOverviewWire.Port))
            {
                listener.Start();
                var first = Serve(listener);
                await sender.StartAsync([peer]);
                await first;
                while (sender.Health(peer).Searching) await Task.Delay(10, ct.Token);
            }
            Need(proofs == 1, "The initial LAN route was not pinned and verified.");
            await sender.RunTestBackgroundRound().WaitAsync(ct.Token);
            Need(proofs == 1 && sender.Health(peer).Observed[(route.Mode, route.Host)] == RouteEvidence.Verified,
                "Fresh same-address evidence should suppress immediate rechecks.");

            WindowsDeviceOverview.TestRecoveryClock += 61_000;
            using var tray = new TrayDeviceOverview(sender, () => [peer]);
            using var view = tray.OpenView();
            view.SetVisiblePeer(peer);
            var recovered = new TaskCompletionSource<(PairedDevice, ConnectionRoute)>(TaskCreationOptions.RunContinuationsAsynchronously);
            view.RouteRecovered += (device, savedRoute) => recovered.TrySetResult((device, savedRoute));
            using var returned = new TcpListener(IPAddress.Parse("127.0.76.42"), DeviceOverviewWire.Port);
            returned.Start();
            var again = Serve(returned);
            await sender.RunTestBackgroundRound().WaitAsync(ct.Token);
            Need(proofs == 2, "A stale verified LAN address permanently suppressed a fresh pinned probe after the peer returned.");
            await again;
            Need(await recovered.Task.WaitAsync(ct.Token) == (peer, route), "The tray view missed the authenticated recovery signal.");
            var snapshot = Serve(returned, new("Returned phone", null, null, null, 0, 0, 0, 0, null));
            var reply = await view.RecheckAsync(peer, route, ct.Token);
            await snapshot;
            Need(reply.Status == DeviceOverviewStatus.Snapshot && reply.Hardware?.Model == "Returned phone" && reply.RouteUsed == route,
                "The saved-route recheck did not retrieve fresh authenticated details through the tray view.");
            returned.Stop();
            try
            {
                await view.RecheckAsync(peer, route, ct.Token);
                throw new Exception("A closed overview listener was still treated as reachable.");
            }
            catch (ConnectionUnavailableException) { }
            Need(view.Health(peer).Observed[(route.Mode, route.Host)] == RouteEvidence.Unavailable,
                "A failed foreground recheck did not replace the previous verified evidence.");
            Need(new PairingState(root, _ => new(client)).ListPeerRoutes(pin).SequenceEqual([route]) &&
                originalTrust.All(item => File.ReadAllBytes(item.Key).SequenceEqual(item.Value)),
                "Same-address recovery changed saved trust or duplicated the route.");
            Console.WriteLine("PASS stale same-address LAN evidence is reverified after return without mutating trust");
            Console.WriteLine("PASS tray recovery signal, fresh pinned hardware recheck and automatic route loss evidence (loopback TLS)");
        }
        finally
        {
            await ct.CancelAsync();
            WindowsDeviceOverview.TestRecoveryClock = null;
            WindowsDeviceOverview.TestDiscoveryHints = null;
            Directory.Delete(root, true);
        }

        async Task Serve(TcpListener listener, DeviceHardware? hardware = null)
        {
            using var accepted = await listener.AcceptTcpClientAsync(ct.Token);
            await DeviceOverviewTls.ServeAsync(accepted, host,
                key => key == DeviceOverviewTls.Pin(client) ? Guid.Empty : null, () => hardware, write => write(), ct.Token);
        }
    }

    private static async Task BackgroundReturnAsync(X509Certificate2 host, X509Certificate2 client, int index, bool localChange = false)
    {
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(9));
        var root = Path.Combine(Path.GetTempPath(), "clover-background-return-" + Guid.NewGuid().ToString("N"));
        var pin = DeviceOverviewTls.Pin(host);
        var peer = new PairedDevice("fixture", pin, Guid.Empty, false);
        var originalScope = new PairingLanScope(IPAddress.Parse("127.0.76.2"), 24, index);
        var changedScope = new PairingLanScope(IPAddress.Parse("127.0.76.3"), 24, index);
        bool changed = false;
        PairingLanScope CurrentScope() => Volatile.Read(ref changed) ? changedScope : originalScope;
        var route = new ConnectionRoute(PairingMode.Lan, "192.168.74.42", DeviceOverviewWire.Port) { OverviewOnly = true };
        var state = new PairingState(root, _ => new(client));
        var generation = state.SavePeerEnrollment(new(peer.Name, pin), client, ct.Token);
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sender = new WindowsDeviceOverview(state, _ => new(state.ListPeerRoutes(pin), false), () => null,
            new(mode => mode == PairingMode.Lan ? [new(mode, "fixture", "fixture", CurrentScope())] : [],
                _ => true, (_, _) => true, (_, _) => true),
            (_, cert, active, verified, token, live) =>
            {
                Need(active == generation && verified == route, "Background LAN proof crossed the enrollment or target.");
                state.PublishPeerOverview(pin, cert, generation, verified, token, live);
                saved.TrySetResult();
            });
        WindowsDeviceOverview.TestDiscoveryHints = [];
        using var tray = new TrayDeviceOverview(sender, () => [peer]);
        var startupMissed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool began = false;
        sender.RoutesChanged += p =>
        {
            if (p != peer) return;
            if (sender.Health(p).Searching) began = true;
            else if (began) startupMissed.TrySetResult();
        };
        var run = tray.RunAsync(ct.Token);
        try
        {
            await startupMissed.Task.WaitAsync(ct.Token);
            Need(state.ListPeerRoutes(pin).Count == 0, "Offline startup fabricated a route.");
            using var listener = new TcpListener(IPAddress.Parse("127.0.76.42"), DeviceOverviewWire.Port);
            listener.Start();
            Volatile.Write(ref changed, localChange);
            WindowsDeviceOverview.TestDiscoveryHints = [new("Clover", IPAddress.Parse(route.Host), pin, true, CurrentScope())];
            var serve = Serve();
            if (localChange)
            {
                // Notification bursts may continue while the new source is already usable.
                for (int i = 0; i < 18 && !saved.Task.IsCompleted; i++)
                {
                    sender.NotifyTestAddressChange();
                    await Task.Delay(100, ct.Token);
                }
                Need(saved.Task.IsCompleted, "A local address notification burst deferred the immediate recovery round.");
            }
            else
            {
                try { await saved.Task.WaitAsync(ct.Token); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                { throw new Exception("The tray did not recover a returning LAN peer during its quick retry window."); }
            }
            await serve;
            Need(new PairingState(root, _ => new(client)).ListPeerRoutes(pin).SequenceEqual([route]),
                "The background-verified LAN route did not survive reopen.");
            Console.WriteLine(localChange ? "PASS local address notification burst immediately restarts tray LAN recovery on the new source" :
                "PASS tray-only quick LAN recovery after an offline startup (no view or request)");

            async Task Serve()
            {
                using var accepted = await listener.AcceptTcpClientAsync(ct.Token);
                Need((accepted.Client.RemoteEndPoint as IPEndPoint)?.Address.Equals(CurrentScope().Address) == true,
                    "Recovery connected from the retired local source.");
                await DeviceOverviewTls.ServeAsync(accepted, host,
                    key => key == DeviceOverviewTls.Pin(client) ? Guid.Empty : null, () => null, write => write(), ct.Token);
            }
        }
        finally
        {
            await ct.CancelAsync();
            try { await run; } catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            WindowsDeviceOverview.TestDiscoveryHints = null;
            Directory.Delete(root, true);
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
        var otherLan = new DeviceRouteOffer(PairingMode.Lan, IPAddress.Parse("192.168.75.20"));
        var lanScope = new PairingLanScope(IPAddress.Parse("127.0.76.2"), 24, index);
        var otherScope = new PairingLanScope(IPAddress.Parse("127.0.77.2"), 24, index);
        using var first = new TcpListener(IPAddress.Parse("127.0.76.41"), DeviceOverviewWire.Port);
        using var second = new TcpListener(IPAddress.Parse("127.0.76.42"), DeviceOverviewWire.Port);
        using var third = new TcpListener(IPAddress.Parse("127.0.77.1"), DeviceOverviewWire.Port);
        using var fourth = new TcpListener(IPAddress.Parse("127.0.76.43"), DeviceOverviewWire.Port);
        try
        {
            var generation = state.SavePeerEnrollment(new(peer.Name, pin), client, ct.Token);
            WindowsDeviceOverview.TestDiscoveryHints = [new("Clover", lan1.Address, pin, true, lanScope)];
            using var sender = new WindowsDeviceOverview(state, _ => new(state.ListPeerRoutes(pin), false), () => null,
                new(mode => mode == PairingMode.Lan ? [new(mode, "fixture-a", "fixture", lanScope),
                    new(mode, "fixture-b", "fixture", otherScope)] : [],
                    _ => true, (_, _) => true, (_, _) => true),
                (_, cert, active, route, token, live) => state.PublishPeerOverview(pin, cert, active ?? generation, route, token, live));
            first.Start(); second.Start(); third.Start(); fourth.Start();
            var servers = new[] { Serve(first, [lan1, lan2, lan3, otherLan]), Serve(second, [lan1, otherLan]),
                Serve(third, [lan1, lan2]), Serve(fourth, []) };
            await sender.StartAsync([peer]);
            while (sender.Health(peer).Searching) await Task.Delay(10, ct.Token);
            var routes = state.ListPeerRoutes(pin);
            Need(routes.Select(r => r.Host).ToHashSet().SetEquals(new[] { lan1, lan2, lan3, otherLan }.Select(x => x.Address.ToString())),
                "Discovery did not continue through every LAN endpoint and the additional LAN offer.");
            await Task.WhenAll(servers);
            Console.WriteLine("PASS discovery → pinned LAN → independent LAN candidates with cyclic, deduped offers");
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
        bool isolated = Environment.GetEnvironmentVariable("CLOVER_TEST_ISOLATED_RECOVERY_UDP") == "1";
        int port = surface.TestRecoveryPort;
        Need(port > 0 && (isolated || port == PairingDiscovery.RecoveryUdpPort), "The scoped recovery responder did not bind its expected UDP port.");
        var dest = new IPEndPoint(target, port);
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
        Console.WriteLine($"PASS real scoped recovery UDP {(isolated ? "(isolated fixture port)" : "48557")}, exact source, v4 only, anonymized name");
    }

    private static void Need(bool ok, string detail) { if (!ok) throw new Exception(detail); }
}
