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

    private static PairingEndpoint Lan(int host) => new(PairingMode.Lan, $"lan-{host}", $"PC {host}", new(IPAddress.Parse($"127.0.76.{host}"), 24, LoopIndex));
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
