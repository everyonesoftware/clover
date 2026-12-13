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
        foreach (string behavior in new[] { "role-free with routes", "legacy coordinator", "no reverse route" })
        {
            if (only is not null && only != behavior) continue;
            await Exercise(behavior);
        }

        async Task Exercise(string behavior)
        {
            using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var legacy = behavior == "legacy coordinator";
            var mode = PairingMode.Lan;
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
                var forward = new ConnectionRoute(mode, legacy ? serverAddress.ToString() : "192.168.77.1", 48555);
                var reverse = new ConnectionRoute(mode, legacy ? clientAddress.ToString() : "192.168.77.2", 48555);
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
                if (behavior == "role-free with routes")
                {
                    var samples = new List<TimeSpan?>();
                    var selectedRoutes = new List<ConnectionRoute>();
                    var observedFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var run = sender.PingAsync(server, sample => { samples.Add(sample); observedFirst.TrySetResult(); }, ct.Token,
                        selectedRoutes.Add);
                    await observedFirst.Task.WaitAsync(ct.Token);
                    Need(await sender.PingAsync(server, _ => throw new Exception("A run is already active."), ct.Token) == PeerPingResult.Busy,
                        "The owner must not start a second manual run while the first is waiting for its next sample.");
                    Need(await run == PeerPingResult.Complete &&
                        samples.Count == 10 && samples.All(sample => sample.HasValue), "Expected ten authenticated saved-LAN ping samples.");
                    Need(selectedRoutes.SequenceEqual([forward]), "The run must announce the one pinned saved path, not the loopback fixture endpoint.");
                    samples.Clear();
                    Need(await sender.PingAsync(server, sample =>
                    {
                        samples.Add(sample);
                        reachable = false;
                    }, ct.Token) == PeerPingResult.ScopeChanged && samples.Count == 1 && samples[0].HasValue,
                        "A retired path must end the ping run without a fallback or a fabricated lost sample.");
                    Need(await sender.PingAsync(server, _ => throw new Exception("No scoped path."), ct.Token) ==
                        PeerPingResult.NoRoute, "Ping must explain that no saved LAN path is eligible.");
                    reachable = true;
                    Need(collections == 0, "Ping collected hardware.");
                    Console.WriteLine("PASS saved-LAN ping: ten samples, single owner run, exact path retirement, no unscoped route or inventory");
                }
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
                if (behavior == "role-free with routes")
                {
                    using var stalled = new TcpListener(serverAddress, DeviceOverviewWire.Port);
                    stalled.Start();
                    using var stopOnGap = CancellationTokenSource.CreateLinkedTokenSource(ct.Token);
                    var gap = new TaskCompletionSource<TimeSpan?>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var unanswered = sender.PingAsync(server, sample => { gap.TrySetResult(sample); stopOnGap.Cancel(); }, stopOnGap.Token);
                    using var held = await stalled.AcceptTcpClientAsync(ct.Token); // Never answer TLS.
                    Need(await gap.Task.WaitAsync(ct.Token) is null, "A bounded transport timeout must publish a gap, not milliseconds.");
                    try { await unanswered; throw new Exception("Cancellation after the gap must retire the run."); }
                    catch (OperationCanceledException) when (stopOnGap.IsCancellationRequested) { }
                    Console.WriteLine("PASS stalled scoped TCP/TLS produces one unanswered sample and cancellation stops the run");

                    foreach (bool sendCompletion in new[] { false, true })
                    {
                        var unexpectedSample = new TaskCompletionSource<TimeSpan?>(TaskCreationOptions.RunContinuationsAsynchronously);
                        using var stopAfterSample = CancellationTokenSource.CreateLinkedTokenSource(ct.Token);
                        var unfinished = sender.PingAsync(server, value =>
                        {
                            unexpectedSample.TrySetResult(value);
                            stopAfterSample.Cancel();
                        }, stopAfterSample.Token);
                        using var accepted = await stalled.AcceptTcpClientAsync(ct.Token);
                        using var tls = new SslStream(accepted.GetStream());
                        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                        {
                            ServerCertificateContext = SslStreamCertificateContext.Create(host, null, offline: true),
                            ClientCertificateRequired = true,
                            RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null && DeviceOverviewTls.Pin(cert) == peer.Fingerprint,
                            ApplicationProtocols = [new("clover-device-overview/2")],
                        }, ct.Token);
                        var request = new byte[17];
                        await tls.ReadExactlyAsync(request, ct.Token);
                        Need(request.SequenceEqual(DeviceOverviewWire.Request(scope, health: true)), "Expected only the scoped health request.");
                        await tls.WriteAsync(new byte[] { 2 }, ct.Token);
                        await tls.ReadExactlyAsync(request.AsMemory(0, 1), ct.Token);
                        Need(request[0] == 3, "Expected the client to acknowledge the authenticated 02.");
                        if (sendCompletion) await tls.WriteAsync(new byte[] { 4 }, ct.Token);
                        // Hold the TLS stream open past the deadline: no 04 in one case, and no EOF in either.
                        Need(await Task.WhenAny(unfinished, unexpectedSample.Task).WaitAsync(ct.Token) == unfinished &&
                            !unexpectedSample.Task.IsCompleted && await unfinished == PeerPingResult.CompletionTimedOut,
                            "An authenticated reply with a stalled completion must not count as an unanswered sample or publish RTT.");
                    }
                    Console.WriteLine("PASS authenticated Ping completion/EOF deadlines publish neither loss nor RTT");

                    foreach (bool reEnroll in new[] { false, true })
                    {
                        WindowsDeviceOverview.TestPingConnected = () =>
                        {
                            if (!reEnroll) { reachable = false; return; }
                            clientState.RemovePeerEnrollment(server.Fingerprint, ct.Token);
                            var replacement = new PairingPeer(server.Name, server.Fingerprint);
                            var generation = clientState.SavePeerEnrollment(replacement, client, ct.Token);
                            clientState.PublishPeerRoutes(replacement, client, generation, [forward], ct.Token, () => { });
                        };
                        try
                        {
                            var retiredPing = sender.PingAsync(server, _ => throw new Exception("A retired run published a sample."), ct.Token);
                            using var accepted = await stalled.AcceptTcpClientAsync(ct.Token);
                            var onWire = new byte[1];
                            Need(await accepted.GetStream().ReadAsync(onWire, ct.Token) == 0,
                                "After TCP connect, a retired binding or enrollment must close before sending even a TLS ClientHello.");
                            Need(await retiredPing == (reEnroll ? PeerPingResult.Rejected : PeerPingResult.ScopeChanged),
                                "Retirement must be reported, not counted as unanswered or retried.");
                        }
                        finally { WindowsDeviceOverview.TestPingConnected = null; reachable = true; }
                    }
                    Console.WriteLine("PASS Ping rechecks the exact route and original enrollment after TCP, before TLS bytes");
                }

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
                    (i, _) => i == index && reachable, (s, _) => s.InterfaceIndex == index && reachable);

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
