using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Clover.Service.Pairing;

internal static class PeerSessionTransportTests
{
    internal static async Task LiveLanResponderAsync(X509Certificate2 identity)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var host = Lan(1);
        var sender = Lan(2);
        bool current = true;
        var diagnostics = new AddDeviceDiagnostics();
        var run = PeerPairingSession.RunAsync(identity, "Fixture", new HashSet<string>(), [host],
            endpoint => Volatile.Read(ref current) ? [endpoint] : [], (_, _) => { },
            ct => Signal<PeerCandidate>().Task.WaitAsync(ct), (_, _) => throw new Exception("Unexpected confirmation"),
            (_, _) => throw new Exception("Unexpected save"), stop.Token, port: Reserve(host),
            scan: (_, _) => Task.FromResult<IReadOnlyList<NearbyDevice>>([]), diagnostics: diagnostics);
        try
        {
            var reply = await Probe();
            Need(reply is { AcceptsIncomingPairing: true } && reply.Address.Equals(host.Scope.Address) &&
                reply.Fingerprint == identity.GetCertHashString(HashAlgorithmName.SHA256) && !run.IsCompleted,
                "A real scoped query must get a reply from the running Add Device session, without stopping it");
            Volatile.Write(ref current, false);
            Need(await Probe() is null && !run.IsCompleted,
                "The responder must not advertise a retired LAN scope or stop the session");
        }
        finally
        {
            await stop.CancelAsync();
            try { await run; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        Need(diagnostics.Report().Contains("First session failure: None recorded"), "No responder failure may be recorded");
        Console.WriteLine("PASS real Add Device responder advertises a live exclusive TCP listener and rejects retired LAN scope");

        Task<NearbyDevice?> Probe() => PairingDiscovery.ProbePeerAsync(sender.Scope, host.Scope.Address,
            PairingDiscovery.UdpPort, TimeSpan.FromMilliseconds(650), stop.Token);
    }

    internal static async Task DiscoveryDiagnosticsAsync(X509Certificate2 identity)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var diagnostics = new AddDeviceDiagnostics();
        var observedReply = Signal<bool>();
        var lateWorker = Signal<bool>();
        var binding = Lan(1);
        var error = new SocketException((int)SocketError.AccessDenied);
        var run = PeerPairingSession.RunAsync(identity, "Private local fixture", new HashSet<string>(), [binding],
            endpoint => [endpoint], (_, peers) => { if (peers.Count != 0) observedReply.TrySetResult(true); },
            async ct =>
            {
                try { await Task.Delay(Timeout.Infinite, ct); }
                finally { lateWorker.TrySetResult(true); }
                throw new Exception("Unexpected selection");
            }, (_, _) => throw new Exception("Unexpected confirmation"),
            (_, _) => throw new Exception("Unexpected save"), stop.Token, port: Reserve(binding),
            advertise: async (_, _, _, ready, ct) =>
            {
                ready();
                await observedReply.Task.WaitAsync(ct);
                throw error;
            }, scan: (_, _) => Task.FromResult<IReadOnlyList<NearbyDevice>>(
                [new("Private peer fixture", Lan(2).Scope.Address, new string('A', 64))]), diagnostics: diagnostics);
        try { await run; throw new Exception("Missing discovery worker failure"); }
        catch (SocketException caught) when (ReferenceEquals(caught, error)) { }
        string report = diagnostics.Report();
        Need(lateWorker.Task.IsCompletedSuccessfully && report.Contains("LAN UDP responder: SocketException (10013") &&
            report.Contains("LAN: 1 eligible binding(s), 1 listening") && report.Contains("UDP discovery socket: Open") &&
            report.Contains("Methods with replies seen: Broadcast") && !report.Contains(error.Message) &&
            report.Contains("Managed stack (no file paths):") && report.Contains(nameof(DiscoveryDiagnosticsAsync)) &&
            !report.Contains("PeerSessionTransportTests.cs") &&
            !report.Contains("127.0.0.") && !report.Contains("Private") && !report.Contains(new string('A', 64)),
            "The named LAN worker and safe pre-teardown state must survive a discovery fault before pairing selection");
        Console.WriteLine("PASS discovery worker diagnostics retained pre-teardown state without peer identifiers");

        using var canceled = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var quiet = new AddDeviceDiagnostics();
        var readyToCancel = Signal<bool>();
        var cancelRun = PeerPairingSession.RunAsync(identity, "Local", new HashSet<string>(), [binding], endpoint => [endpoint],
            (_, _) => { }, ct => Signal<PeerCandidate>().Task.WaitAsync(ct), (_, _) => Task.FromResult(false), (_, _) => default,
            canceled.Token, port: Reserve(binding), advertise: async (_, _, _, ready, ct) =>
            {
                ready();
                readyToCancel.SetResult(true);
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { throw new ObjectDisposedException("synthetic shutdown"); }
            }, scan: (_, _) => Task.FromResult<IReadOnlyList<NearbyDevice>>([]), diagnostics: quiet);
        await readyToCancel.Task.WaitAsync(canceled.Token);
        canceled.Cancel();
        try { await cancelRun; throw new Exception("Missing cancellation"); }
        catch (OperationCanceledException) when (canceled.IsCancellationRequested) { }
        Need(quiet.Report().Contains("First session failure: None recorded") && !quiet.Report().Contains("Managed stack"),
            "Ordinary cancellation must not record a shutdown fault or stack");
        Console.WriteLine("PASS cancellation does not copy shutdown noise as a worker failure");

        using var ingressStop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ingress = new AddDeviceDiagnostics();
        int port = Reserve(binding);
        bool listenerReady = false;
        var scopeFailure = new System.Net.NetworkInformation.NetworkInformationException(31);
        var listener = PeerPairingSession.RunAsync(identity, "Local", new HashSet<string>(), [binding],
            endpoint => Volatile.Read(ref listenerReady) ? throw scopeFailure : [endpoint],
            (_, _) => { }, ct => Signal<PeerCandidate>().Task.WaitAsync(ct), (_, _) => throw new Exception("Unexpected confirmation"),
            (_, _) => throw new Exception("Unexpected save"), ingressStop.Token, port: port,
            advertise: (_, _, _, ready, ct) => { ready(); return Task.Delay(Timeout.Infinite, ct); },
            scan: (_, _) => Task.FromResult<IReadOnlyList<NearbyDevice>>([]), diagnostics: ingress);
        Volatile.Write(ref listenerReady, true);
        using var incoming = await Connect(Lan(2), binding, port, ingressStop.Token);
        try { await listener; throw new Exception("Missing listener scope failure"); }
        catch (NetworkInformationException caught) when (ReferenceEquals(caught, scopeFailure)) { }
        Need(ingress.Report().Contains("LAN TCP listener: NetworkInformationException (31, Win32)"),
            "A failed scope check after real inbound TCP accept must identify the listener and native code before any selection");
        Console.WriteLine("PASS injected live-scope failure on real loopback TCP accept names the LAN listener");
    }

    internal static async Task SimultaneousAsync(X509Certificate2 a, X509Certificate2 b)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = stop.Token;
        var (low, high) = string.CompareOrdinal(Pin(a), Pin(b)) < 0 ? (a, b) : (b, a);
        var lowLan = Lan(1);
        var highLan = Lan(2);
        var lowTail = Tail(1);
        var highTail = Tail(2);
        int port = Reserve(lowLan);
        var selectLow = Signal<PeerCandidate>();
        var selectHigh = Signal<PeerCandidate>();
        var lowConnecting = Signal<bool>();
        var lowTailAccepted = Signal<bool>();
        var lowTailReady = Signal<bool>();
        var highTailReady = Signal<PeerCandidate>();
        var lowPrompt = Signal<PairingChallenge>();
        var highPrompt = Signal<PairingChallenge>();
        var approve = Signal<bool>();
        var lowRoutes = Signal<(PairingEndpoint, bool)>();
        var highRoutes = Signal<(PairingEndpoint, bool)>();
        var lowSave = Signal<PairingPeer>();
        var highSave = Signal<PairingPeer>();
        int holdLowLan = 0;
        var lowRun = Run(low, lowLan, Search(lowTail, highTail, high), port, ct, async token => await selectLow.Task.WaitAsync(token),
            endpoint =>
            {
                if (endpoint == lowTail) lowTailAccepted.TrySetResult(true);
                if (endpoint == lowLan && Interlocked.Exchange(ref holdLowLan, 0) == 1)
                {
                    lowConnecting.SetResult(true);
                    // Both selections are recorded before either incoming request can be admitted.
                    lowTailAccepted.Task.Wait(ct);
                }
                return [endpoint];
            }, (challenge, token) => { lowPrompt.SetResult(challenge); return approve.Task.WaitAsync(token); },
            peer => lowSave.SetResult(peer), s => { if (s.Binding == lowTail) lowTailReady.TrySetResult(true); },
            (_, endpoint, _, receiver, _, _, _, _) => { lowRoutes.SetResult((endpoint, receiver)); return Task.CompletedTask; });
        var highRun = Run(high, highLan, Search(highTail, lowTail, low), port, ct, async token => await selectHigh.Task.WaitAsync(token),
            endpoint => [endpoint], (challenge, token) => { highPrompt.SetResult(challenge); return approve.Task.WaitAsync(token); },
            peer => highSave.SetResult(peer), s => { if (s.Peers is [var p]) highTailReady.TrySetResult(p); },
            (_, endpoint, _, receiver, _, _, _, _) => { highRoutes.SetResult((endpoint, receiver)); return Task.CompletedTask; });
        try
        {
            await lowTailReady.Task.WaitAsync(ct);
            var tailCandidate = await highTailReady.Task.WaitAsync(ct);
            Volatile.Write(ref holdLowLan, 1);
            selectLow.SetResult(new("Lower selected LAN", Pin(high), highLan.Scope.Address));
            await lowConnecting.Task.WaitAsync(ct);
            selectHigh.SetResult(tailCandidate);
            var prompts = Task.WhenAll(lowPrompt.Task, highPrompt.Task);
            var first = await Task.WhenAny(prompts, lowRun, highRun).WaitAsync(ct);
            if (first != prompts)
                throw new Exception("Opposite-transport simultaneous selections rejected before matching approvals", first.Exception);
            var codes = await prompts;
            Need(codes[0].Code == codes[1].Code && !lowSave.Task.IsCompleted && !highSave.Task.IsCompleted,
                "Both devices must show the same code before either saves trust");
            approve.SetResult(true);
            await Task.WhenAll(lowRun, highRun).WaitAsync(ct);
            Need(await lowRoutes.Task.WaitAsync(ct) == (lowLan, false) && await highRoutes.Task.WaitAsync(ct) == (highLan, true),
                "Only the lower fingerprint's original LAN socket may win; the Tailscale request must not be retried");
            Need((await lowSave.Task.WaitAsync(ct)).Fingerprint == Pin(high) && (await highSave.Task.WaitAsync(ct)).Fingerprint == Pin(low),
                "Each device must save exactly the other identity");
        }
        finally
        {
            await stop.CancelAsync();
            await Settle(lowRun, highRun);
        }
        Console.WriteLine("PASS simultaneous LAN/Tailscale selections use the lower fingerprint's original scoped socket");
    }

    internal static async Task RetireInboundAsync(X509Certificate2 receiver, X509Certificate2 sender)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = stop.Token;
        var lan = Lan(1);
        var tail = Tail(1);
        var tailRemote = Tail(2);
        int port = Reserve(lan);
        bool live = true;
        var ready = Signal<bool>();
        var retired = Signal<bool>();
        var shown = Signal<PairingChallenge>();
        var saved = Signal<PairingPeer>();
        var run = Run(receiver, lan, Search(tail, tailRemote, sender, () => Volatile.Read(ref live)), port, ct,
            async token => { await Task.Delay(Timeout.InfiniteTimeSpan, token); throw new InvalidOperationException(); },
            endpoint => endpoint == lan || Volatile.Read(ref live) ? [endpoint] : [],
            (challenge, _) => { shown.SetResult(challenge); return Task.FromResult(true); }, peer => saved.SetResult(peer),
            s => { if (s.Binding == tail) ready.TrySetResult(true); if (s.Error is not null) retired.TrySetResult(true); });
        try
        {
            await ready.Task.WaitAsync(ct);
            using (var stalled = await Connect(tailRemote, tail, port, ct))
            using (var tls = new SslStream(stalled.GetStream()))
            {
                // The receiver sends HostHello only after claiming admission. Do not send JoinHello.
                await ReadHostHello(tls, sender, receiver, ct);
                Volatile.Write(ref live, false);
                await retired.Task.WaitAsync(ct); // Includes settling the canceled receive worker.
                Need(!shown.Task.IsCompleted && !saved.Task.IsCompleted && !run.IsCompleted,
                    "Retiring the unprompted tunnel exchange must leave the Add Device session open");
            }
            using var next = await Connect(Lan(2), lan, port, ct);
            var requested = Signal<PairingChallenge>();
            try
            {
                await PairingProtocol.RequestPeerAsync(next, sender, "LAN sender", Pin(receiver),
                    (challenge, _) => { requested.SetResult(challenge); return Task.FromResult(true); }, _ => { }, ct);
            }
            catch (IOException error) { throw new Exception("The retired inbound Tailscale exchange still blocked healthy LAN admission", error); }
            await run.WaitAsync(ct);
            Need((await shown.Task.WaitAsync(ct)).Code == (await requested.Task.WaitAsync(ct)).Code &&
                (await saved.Task.WaitAsync(ct)).Fingerprint == Pin(sender), "The same open session must finish LAN pairing normally");
        }
        finally
        {
            await stop.CancelAsync();
            await Settle(run);
        }
        Console.WriteLine("PASS a pre-prompt inbound Tailscale retirement releases admission and leaves LAN available");
    }

    internal static async Task FailedCollisionWinnerAsync(X509Certificate2 a, X509Certificate2 b, X509Certificate2 fresh, bool retire)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(9));
        var ct = stop.Token;
        var (low, high) = string.CompareOrdinal(Pin(a), Pin(b)) < 0 ? (a, b) : (b, a);
        var lan = Lan(1);
        var oldLan = Lan(2);
        var freshLan = Lan(3);
        var tail = Tail(1);
        var remote = Tail(2);
        int port = Reserve(lan);
        using var losingTarget = PairingDiscovery.ListenManual(oldLan, port);
        using var freshTarget = PairingDiscovery.ListenManual(freshLan, port);
        using var fallbackTarget = PairingDiscovery.ListenManual(remote, port);
        bool live = true;
        var ready = Signal<bool>();
        var retired = Signal<bool>();
        var yielded = Signal<bool>();
        var rearmed = Signal<bool>();
        var next = Signal<PeerCandidate>();
        var shown = Signal<PairingChallenge>();
        var saved = Signal<PairingPeer>();
        var compared = Signal<PairingChallenge>();
        int selections = 0;
        PeerPairingSession.OutgoingYielded = () => yielded.SetResult(true);
        var run = Run(high, lan, Search(tail, remote, low, () => Volatile.Read(ref live)), port, ct, token =>
        {
            if (Interlocked.Increment(ref selections) == 1) return Task.FromResult(new PeerCandidate("Old LAN", Pin(low), oldLan.Scope.Address));
            rearmed.SetResult(true);
            return next.Task.WaitAsync(token);
        }, endpoint => endpoint == lan || Volatile.Read(ref live) ? [endpoint] : [],
            (challenge, _) => { shown.SetResult(challenge); return Task.FromResult(true); }, peer => saved.SetResult(peer),
            s => { if (s.Binding == tail) ready.TrySetResult(true); if (s.Error is not null) retired.TrySetResult(true); });
        try
        {
            await ready.Task.WaitAsync(ct);
            using var loser = await losingTarget.AcceptTcpClientAsync(ct);
            using (var winner = await Connect(remote, tail, port, ct))
            using (var tls = new SslStream(winner.GetStream()))
            {
                await ReadHostHello(tls, low, high, ct);
                loser.Dispose(); // The competing inbound owns admission before the original outgoing socket fails.
                await yielded.Task.WaitAsync(ct);
                await RequireDenied(freshLan, lan, fresh, "Yield must not release the still-live inbound owner");
                Need(!rearmed.Task.IsCompleted && !shown.Task.IsCompleted && !saved.Task.IsCompleted,
                    "The outgoing worker must yield without releasing the live inbound owner or starting another request");
                if (retire)
                {
                    Volatile.Write(ref live, false);
                    await retired.Task.WaitAsync(ct);
                }
            } // Otherwise fail before approval by closing without JoinHello.

            Task<bool> Compare(PairingChallenge challenge, CancellationToken _)
            {
                compared.SetResult(challenge);
                return Task.FromResult(true);
            }

            async Task RequireDenied(PairingEndpoint source, PairingEndpoint target, X509Certificate2 sender, string message)
            {
                using var socket = await Connect(source, target, port, ct);
                using var tls = new SslStream(socket.GetStream());
                try { await ReadHostHello(tls, sender, high, ct); }
                catch (EndOfStreamException) { return; }
                throw new Exception(message);
            }

            if (retire)
            {
                using var socket = await Connect(freshLan, lan, port, ct);
                try { await PairingProtocol.RequestPeerAsync(socket, fresh, "Fresh LAN", Pin(high), Compare, _ => { }, ct); }
                catch (Exception error) when (error is IOException or System.Security.Authentication.AuthenticationException)
                { throw new Exception("The yielded request still blocks unrelated LAN admission after its winner retired", error); }
            }
            else
            {
                try { await rearmed.Task.WaitAsync(ct); }
                catch (OperationCanceledException error)
                { throw new Exception("The failed inbound winner never rearmed explicit selection", error); }
                Need(!losingTarget.Pending() && !freshTarget.Pending() && !fallbackTarget.Pending() && !shown.Task.IsCompleted,
                    "Rearming discovery must not retry, fall back, or prompt");
                next.SetResult(new("Fresh LAN", Pin(fresh), freshLan.Scope.Address));
                using var socket = await freshTarget.AcceptTcpClientAsync(ct);
                await RequireDenied(remote, tail, low, "The old peer must not displace a fresh explicit selection on the other transport");
                await PairingProtocol.ReceivePeerAsync(socket, fresh, "Fresh LAN", Compare, _ => { }, ct);
            }
            await run.WaitAsync(ct);
            Need((await shown.Task.WaitAsync(ct)).Code == (await compared.Task.WaitAsync(ct)).Code &&
                (await saved.Task.WaitAsync(ct)).Fingerprint == Pin(fresh) && !losingTarget.Pending() && !fallbackTarget.Pending(),
                "Only the unrelated LAN peer can reach matching approval and save, with no retry of the losing request");
        }
        finally
        {
            await stop.CancelAsync();
            await Settle(run);
            PeerPairingSession.OutgoingYielded = null;
        }
        Console.WriteLine($"PASS a {(retire ? "retired" : "failed")} collision winner leaves fresh LAN pairing available without retry");
    }

    internal static async Task TerminalAdmissionAsync(X509Certificate2 local, X509Certificate2 selected, X509Certificate2 unrelated, bool approve)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = stop.Token;
        var lan = Lan(1);
        var target = Lan(2);
        int port = Reserve(lan);
        using var selectedTarget = PairingDiscovery.ListenManual(target, port);
        var committing = Signal<bool>();
        var allowCommit = Signal<bool>();
        var finalized = Signal<bool>();
        var stopping = Signal<bool>();
        var release = Signal<bool>();
        var saved = Signal<PairingPeer>();
        int prompts = 0, selections = 0;
        PeerPairingSession.OutgoingFinalized = () =>
        {
            finalized.SetResult(true);
            if (!approve) release.Task.Wait(ct); // Before GuardAsync observes the failure.
        };
        PeerPairingSession.SessionStopping = () =>
        {
            stopping.SetResult(true);
            if (approve) release.Task.Wait(ct); // After success, before listener cancellation.
        };
        var run = PeerPairingSession.RunAsync(local, "Local", new HashSet<string>(), [lan], endpoint => [endpoint], (_, _) => { },
            _ =>
            {
                Need(Interlocked.Increment(ref selections) == 1, "Terminal enrollment must not rearm selection");
                return Task.FromResult(new PeerCandidate("Selected LAN", Pin(selected), target.Scope.Address));
            }, (_, _) =>
            {
                Need(Interlocked.Increment(ref prompts) == 1, "Only the selected peer may prompt");
                return Task.FromResult(approve);
            }, (peer, _) =>
            {
                committing.SetResult(true);
                allowCommit.Task.Wait(ct);
                saved.SetResult(peer);
                return Guid.NewGuid();
            }, ct, port, advertise: (_, _, _, _, token) => Task.Delay(Timeout.InfiniteTimeSpan, token),
            scan: (_, _) => Task.FromResult<IReadOnlyList<NearbyDevice>>([]));
        Task remote = Task.CompletedTask;
        try
        {
            using var socket = await selectedTarget.AcceptTcpClientAsync(ct);
            remote = PairingProtocol.ReceivePeerAsync(socket, selected, "Selected", (_, _) => Task.FromResult(true), _ => { }, ct);
            if (approve)
            {
                await committing.Task.WaitAsync(ct);
                await RequireDenied("An unrelated peer received HostHello while the selected save was pending");
                allowCommit.SetResult(true);
                await remote.WaitAsync(ct);
                await stopping.Task.WaitAsync(ct);
            }
            await finalized.Task.WaitAsync(ct);
            Need(!run.IsCompleted && !ct.IsCancellationRequested && stopping.Task.IsCompleted == approve,
                "The terminal boundary must still have a live listener");
            await RequireDenied($"An unrelated peer received HostHello after outgoing {(approve ? "success" : "decline")}");
            release.SetResult(true);
            if (approve)
            {
                await run.WaitAsync(ct);
                Need((await saved.Task.WaitAsync(ct)).Fingerprint == Pin(selected), "Only the selected peer may be saved");
            }
            else
            {
                try { await run.WaitAsync(ct); throw new Exception("The local decline did not settle the session"); }
                catch (OperationCanceledException error) when (!ct.IsCancellationRequested &&
                    error.Message == "Pairing was declined on this device.") { }
                Need(!saved.Task.IsCompleted, "A declined enrollment must not save");
            }
        }
        finally
        {
            allowCommit.TrySetResult(true);
            release.TrySetResult(true);
            await stop.CancelAsync();
            await Settle(run, remote);
            PeerPairingSession.OutgoingFinalized = null;
            PeerPairingSession.SessionStopping = null;
        }
        Console.WriteLine($"PASS unrelated authenticated LAN enrollment is denied at outgoing {(approve ? "pending save and terminal success" : "terminal decline")}");

        async Task RequireDenied(string message)
        {
            using var attempt = await Connect(Lan(3), lan, port, ct);
            using var tls = new SslStream(attempt.GetStream());
            await AuthenticateFixtureAsync(tls, unrelated, local, ct);
            Need(tls.IsMutuallyAuthenticated, "The unrelated peer must reach mutual TLS before admission is tested");
            Need(await tls.ReadAsync(new byte[1], ct) == 0, message);
        }
    }

    private static async Task ReadHostHello(SslStream tls, X509Certificate2 sender, X509Certificate2 receiver, CancellationToken ct)
    {
        await AuthenticateFixtureAsync(tls, sender, receiver, ct);
        await ReadHostHelloFrame(tls, ct);
    }

    private static Task AuthenticateFixtureAsync(SslStream tls, X509Certificate2 sender, X509Certificate2 receiver, CancellationToken ct) =>
        tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "fixture", ClientCertificates = [sender],
            LocalCertificateSelectionCallback = (_, _, _, _, _) => sender,
            RemoteCertificateValidationCallback = (_, cert, _, _) => cert?.GetCertHashString(HashAlgorithmName.SHA256) == Pin(receiver),
            ApplicationProtocols = [new("storage-peer-pairing/1")],
        }, ct);

    private static async Task ReadHostHelloFrame(SslStream tls, CancellationToken ct)
    {
        var header = new byte[2];
        await tls.ReadExactlyAsync(header, ct);
        Need(header[0] == 1 && header[1] != 0, "Expected HostHello after inbound admission");
        await tls.ReadExactlyAsync(new byte[header[1]], ct);
    }

    private static Task<TcpClient> Connect(PairingEndpoint source, PairingEndpoint target, int port, CancellationToken ct) =>
        PairingDiscovery.ConnectAsync(target.Scope.Address.ToString(), () => [source.Scope], port, TimeSpan.FromSeconds(2), ct, source.Mode);

    private static Task Run(X509Certificate2 identity, PairingEndpoint lan, PairingTailscaleSearch search, int port, CancellationToken ct,
        Func<CancellationToken, Task<PeerCandidate>> select, Func<PairingEndpoint, IReadOnlyList<PairingEndpoint>> current,
        Func<PairingChallenge, CancellationToken, Task<bool>> confirm, Action<PairingPeer> save, Action<TailscaleSearchUpdate> update,
        ScopedPeerRouteExchange? routes = null) =>
        PeerPairingSession.RunAsync(identity, lan.Name, new HashSet<string>(), [lan], current, (_, _) => { }, select, confirm,
            (peer, _) => { save(peer); return Guid.NewGuid(); }, ct, port,
            advertise: (_, _, _, ready, token) => { ready(); return Task.Delay(Timeout.InfiniteTimeSpan, token); },
            scan: (_, _) => Task.FromResult<IReadOnlyList<NearbyDevice>>([]), setupRoutes: routes, tailSearch: search, tailUpdate: update);

    private static PairingTailscaleSearch Search(PairingEndpoint local, PairingEndpoint remote, X509Certificate2 peer, Func<bool>? live = null)
    {
        string ownIp = local.Scope.Address.ToString(), peerIp = remote.Scope.Address.ToString();
        var json = Encoding.UTF8.GetBytes($$$$"""
            {"BackendState":"Running","TUN":true,"TailscaleIPs":["{{{{ownIp}}}}"],
             "Self":{"OS":"windows","TailscaleIPs":["{{{{ownIp}}}}"]},
             "Peer":{"test":{"OS":"windows","InNetworkMap":true,"TailscaleIPs":["{{{{peerIp}}}}"]}}}
            """);
        return new(() => [local], endpoint => endpoint == local && live?.Invoke() != false ? [local] : [],
            (_, _) => Task.FromResult(json), (scope, address) => scope == local.Scope && address.Equals(remote.Scope.Address),
            (_, address, _, _, _, _) => Task.FromResult<NearbyDevice?>(new(remote.Name, address, Pin(peer))));
    }

    private static PairingEndpoint Lan(int host) => new(PairingMode.Lan, $"lan-{host}", $"PC {host}", new(IPAddress.Parse($"127.0.76.{host}"), 24, LoopIndex));
    private static PairingEndpoint Tail(int host) => new(PairingMode.Tailscale, $"tail-{host}", $"PC {host}", new(IPAddress.Parse($"127.0.77.{host}"), 32, LoopIndex));
    private static int LoopIndex => NetworkInterface.GetAllNetworkInterfaces().Single(n => n.NetworkInterfaceType == NetworkInterfaceType.Loopback)
        .GetIPProperties().GetIPv4Properties().Index;
    private static string Pin(X509Certificate2 cert) => cert.GetCertHashString(HashAlgorithmName.SHA256);
    private static int Reserve(PairingEndpoint endpoint)
    {
        using var listener = PairingDiscovery.ListenManual(endpoint, 0);
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
    private static TaskCompletionSource<T> Signal<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static void Need(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static async Task Settle(params Task[] tasks)
    {
        try { await Task.WhenAll(tasks); }
        catch (Exception) { /* The assertion or awaited worker already reports the result. */ }
    }
}
