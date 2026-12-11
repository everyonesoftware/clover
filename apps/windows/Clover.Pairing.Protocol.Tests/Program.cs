using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Clover.Service.Pairing;

if (args is ["--paired-lan"])
{
    await PairedLanTests.RunAsync(CreateIdentity);
    return;
}
if (args is ["--lan-mesh"])
{
    await MeshHarness.RunAsync();
    return;
}
if (args is ["--mesh-probe", .. var probe])
{
    await MeshProbe.RunAsync(probe);
    return;
}

using var hostIdentity = CreateIdentity();
using var joinIdentity = CreateIdentity();
if (args is ["--simultaneous-transports"])
{
    await PeerSessionTransportTests.SimultaneousAsync(hostIdentity, joinIdentity);
    return;
}
if (args is ["--retire-inbound-tunnel"])
{
    await PeerSessionTransportTests.RetireInboundAsync(hostIdentity, joinIdentity);
    return;
}
if (args is ["--failed-collision-winner", var disposition])
{
    using var freshIdentity = CreateIdentity();
    await PeerSessionTransportTests.FailedCollisionWinnerAsync(hostIdentity, joinIdentity, freshIdentity, retire: disposition == "retire");
    return;
}
if (args is ["--terminal-admission", "save" or "decline"])
{
    using var freshIdentity = CreateIdentity();
    await PeerSessionTransportTests.TerminalAdmissionAsync(hostIdentity, joinIdentity, freshIdentity, approve: args[1] == "save");
    return;
}
if (args is ["--route-recovery"])
{
    await RouteRecoveryTests.RunAsync(hostIdentity, joinIdentity, CreateIdentity);
    return;
}
if (args is ["--background-recovery"])
{
    await RouteRecoveryTests.RunBackgroundAsync(hostIdentity, joinIdentity);
    return;
}
if (args is ["--overview-surface"])
{
    await WindowsDeviceOverviewTests.RunAsync(hostIdentity, joinIdentity, CreateIdentity, Environment.GetEnvironmentVariable("CLOVER_TEST_OVERVIEW_CASE"));
    return;
}
await DeviceOverviewTests.RunAsync(hostIdentity, joinIdentity, CreateIdentity);
await WindowsDeviceOverviewTests.RunAsync(hostIdentity, joinIdentity, CreateIdentity, Environment.GetEnvironmentVariable("CLOVER_TEST_OVERVIEW_CASE"));
await RouteRecoveryTests.RunAsync(hostIdentity, joinIdentity, CreateIdentity);
if (args is ["--device-overview"]) return;
await PairedLanTests.RunAsync(CreateIdentity);
var network = Guid.NewGuid();
await ReciprocalTrust();
Console.WriteLine("PASS reciprocal trust after matching codes and both approvals");
await EqualPeers(hostIdentity, joinIdentity, true);
await EqualPeers(joinIdentity, hostIdentity, true);
await EqualPeers(hostIdentity, joinIdentity, false);
await PostPairingExchange(true, true);
await PostPairingExchange(true, false);
await PostPairingExchange(false, true);
await PostPairingExchange(true, true, malformedHint: true);
await PeerCheckWire();
await ScopedPeerCheck();
await PeerRoutePublicationTests.RunAsync(hostIdentity, joinIdentity, CreateIdentity, Connect);
await SelectedIdentityMismatch();
Console.WriteLine("PASS peer enrollment has reciprocal pins regardless of who initiates, and rejects a different TLS identity before prompting");
await PeerCrossRuntimeTests.RunIfConfiguredAsync(hostIdentity);
await AddDeviceSession(false);
await AddDeviceSession(true);
await AddDeviceSession(false, cancelRoutes: true);
Console.WriteLine("PASS Add Device sessions reach role-free Done for one or simultaneous clicks; post-save cancellation preserves trust");
await AddDeviceSession(false, manual: true);
Console.WriteLine("PASS exact-target custom UDP discovery feeds explicitly selected pinned TLS enrollment on a separate TCP port");
await AddDeviceSession(false, manual: true, loseManualBinding: true);
Console.WriteLine("PASS a retired manual discovery binding does not connect, prompt or save trust");
await LanCapabilitySession();
await RetiredTailSelection();
Console.WriteLine("PASS a retired Tailscale candidate cannot fall back to LAN or open approval");
await PeerSessionTransportTests.SimultaneousAsync(hostIdentity, joinIdentity);
await PeerSessionTransportTests.RetireInboundAsync(hostIdentity, joinIdentity);
await PeerSessionTransportTests.DiscoveryDiagnosticsAsync(hostIdentity);
await PeerSessionTransportTests.LiveLanResponderAsync(hostIdentity);
await ProtocolFailures.RunAsync(hostIdentity, joinIdentity, network, Connect);
using (var freshIdentity = CreateIdentity())
{
    await PeerSessionTransportTests.FailedCollisionWinnerAsync(hostIdentity, joinIdentity, freshIdentity, retire: true);
    await PeerSessionTransportTests.FailedCollisionWinnerAsync(hostIdentity, joinIdentity, freshIdentity, retire: false);
    await PeerSessionTransportTests.TerminalAdmissionAsync(hostIdentity, joinIdentity, freshIdentity, approve: true);
    await PeerSessionTransportTests.TerminalAdmissionAsync(hostIdentity, joinIdentity, freshIdentity, approve: false);
}
await QrPairingTests.RunAsync(hostIdentity, joinIdentity, network, Connect);
await PeerQrTests.RunAsync(hostIdentity, joinIdentity, Connect);
await AutomaticRouteTests.RunAsync(hostIdentity, joinIdentity, Connect);
await TrustedConnectionTests.RunAsync(hostIdentity, joinIdentity, CreateIdentity, Connect);
await TrustedRouteTests.RunAsync(hostIdentity, joinIdentity);

async Task RetiredTailSelection()
{
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var tail = new PairingEndpoint(PairingMode.Tailscale, "fixture", "Fixture", new(IPAddress.Parse("100.82.3.4"), 32, 1));
    var lan = new PairingEndpoint(PairingMode.Lan, "fixture-lan", "LAN", new(IPAddress.Loopback, 8, 0));
    var candidate = new PeerCandidate("Offered PC", Fingerprint(joinIdentity), IPAddress.Parse("100.90.3.4"), DiscoveryBinding: tail,
        Methods: PeerDiscoveryMethod.Tailscale);
    int port;
    using (var reserve = PairingDiscovery.ListenManual(lan, 0)) port = ((IPEndPoint)reserve.LocalEndpoint).Port;
    var search = new PairingTailscaleSearch(() => [], _ => [], (_, _) => throw new Exception("Missing adapter must not run CLI"),
        (_, _) => throw new Exception("A retired binding must not inspect or probe a route"));
    try
    {
        await PeerPairingSession.RunAsync(hostIdentity, "Fixture", new HashSet<string>(), [lan], _ => [lan], (_, _) => { },
            _ => Task.FromResult(candidate), (_, _) => throw new Exception("Retired binding must not prompt"),
            (_, _) => throw new Exception("Retired binding must not save"), stop.Token, port: port,
            advertise: (_, _, _, _, ct) => Task.Delay(Timeout.Infinite, ct), scan: (_, _) => Task.FromResult<IReadOnlyList<NearbyDevice>>([]),
            tailSearch: search);
        throw new Exception("Retired binding did not reject selection");
    }
    catch (PairingEndpointException error) when (error.Message.Contains("Tailscale path", StringComparison.Ordinal)) { }
}

async Task ReciprocalTrust()
{
    using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var (host, join) = await Connect(ct.Token);
    using (host)
    using (join)
    {
        PairedDevice? hostSave = null;
        PairedDevice? joinSave = null;
        var hostPrompt = new TaskCompletionSource<PairingChallenge>(TaskCreationOptions.RunContinuationsAsynchronously);
        var joinPrompt = new TaskCompletionSource<PairingChallenge>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hostDecision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var joinDecision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hosting = PairingProtocol.HostAsync(host, hostIdentity, "Host machine", network,
            (challenge, token) => { hostPrompt.SetResult(challenge); return hostDecision.Task.WaitAsync(token); },
            peer => hostSave = peer, ct.Token);
        var joining = PairingProtocol.JoinAsync(join, joinIdentity, "Join machine",
            (challenge, token) => { joinPrompt.SetResult(challenge); return joinDecision.Task.WaitAsync(token); },
            peer => joinSave = peer, ct.Token);
        var running = Task.WhenAll(hosting, joining);
        var prompts = Task.WhenAll(hostPrompt.Task, joinPrompt.Task);
        Check(await Task.WhenAny(running, prompts).WaitAsync(ct.Token) == prompts,
            "Both prompts must appear before either approval");
        var shown = await prompts;
        Check(shown[0].PeerName == "Join machine" && shown[1].PeerName == "Host machine", "Peer names must match");
        Check(shown[0].Code == shown[1].Code && shown[0].Code.Length == 6 && shown[0].Code.All(char.IsAsciiDigit),
            "Both displays must show the same six digits");
        Check(hostSave is null && joinSave is null, "No trust before user decisions");
        joinDecision.SetResult(true);
        hostDecision.SetResult(true);
        await running.WaitAsync(ct.Token);
        Check(hostSave == new PairedDevice("Join machine", Fingerprint(joinIdentity), network, false), "Host stored wrong peer");
        Check(joinSave == new PairedDevice("Host machine", Fingerprint(hostIdentity), network, true), "Joiner stored wrong coordinator");
    }
}

async Task EqualPeers(X509Certificate2 receiverIdentity, X509Certificate2 initiatorIdentity, bool approve)
{
    using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var (receiver, initiator) = await Connect(ct.Token);
    using (receiver)
    using (initiator)
    {
        var receiverPrompt = new TaskCompletionSource<PairingChallenge>(TaskCreationOptions.RunContinuationsAsynchronously);
        var initiatorPrompt = new TaskCompletionSource<PairingChallenge>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiverDecision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstApproval = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        PairingPeer? received = null, requested = null;
        var receive = PairingProtocol.ReceivePeerAsync(receiver, receiverIdentity, "Receiver",
            (challenge, token) => { receiverPrompt.SetResult(challenge); return receiverDecision.Task.WaitAsync(token); },
            peer => { Check(receiverDecision.Task.IsCompletedSuccessfully && receiverDecision.Task.Result, "Receiver saved without approving"); received = peer; }, ct.Token);
        var request = PairingProtocol.RequestPeerAsync(initiator, initiatorIdentity, "Initiator", Fingerprint(receiverIdentity),
            (challenge, token) => { initiatorPrompt.SetResult(challenge); return firstApproval.Task.WaitAsync(token); },
            peer => requested = peer, ct.Token);
        var completion = Task.WhenAll(receive, request);
        var prompts = Task.WhenAll(receiverPrompt.Task, initiatorPrompt.Task);
        if (await Task.WhenAny(completion, prompts).WaitAsync(ct.Token) == completion) await completion;
        var shown = await prompts.WaitAsync(ct.Token);
        Check(shown[0].PeerName == "Initiator" && shown[1].PeerName == "Receiver" && shown[0].Code == shown[1].Code &&
            shown[0].Code.Length == 6 && shown[0].Code.All(char.IsAsciiDigit), "Both peers must display the same six digits and the other device name");
        firstApproval.SetResult(true);
        Check(received is null && requested is null, "One approval must not enroll either peer");
        receiverDecision.SetResult(approve);
        if (!approve)
        {
            await ExpectDecline(receive);
            await ExpectDecline(request);
            Check(received is null && requested is null, "A declined attempt must not save trust on either peer");
            return;
        }
        await completion.WaitAsync(ct.Token);
        Check(received == new PairingPeer("Initiator", Fingerprint(initiatorIdentity)) &&
              requested == new PairingPeer("Receiver", Fingerprint(receiverIdentity)), "Neither enrollment should assign a network owner or persistent role");
    }
}

async Task PostPairingExchange(bool receiverSupports, bool initiatorSupports, bool malformedHint = false)
{
    using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var (receiver, initiator) = await Connect(ct.Token);
    using (receiver)
    using (initiator)
    {
        int saved = 0, done = 0;
        Task<bool> Confirm(PairingChallenge _, CancellationToken token) => Task.FromResult(true);
        void Save(PairingPeer _) => Interlocked.Increment(ref saved);
        async Task Exchange(Stream stream, bool host, PairingPeer peer, CancellationToken token)
        {
            Check(Volatile.Read(ref saved) == 2, "Routes must run after both trust saves");
            Check(((System.Net.Security.SslStream)stream).NegotiatedApplicationProtocol == new System.Net.Security.SslApplicationProtocol("storage-peer-pairing/2"), "Routes need the dedicated peer v2 ALPN");
            if (host)
            {
                Check(await AutomaticRouteSetup.ExchangePeerHintsAsync(stream, IPAddress.Parse("100.71.2.3"), token) == null,
                    "An all-zero peer hint must represent unavailable Tailscale");
            }
            else
            {
                await stream.WriteAsync(new byte[] { malformedHint ? (byte)0x44 : (byte)0x48, 0, 0, 0, 0 }, token);
                var hint = new byte[5];
                await stream.ReadExactlyAsync(hint, token);
                Check(hint.SequenceEqual(new byte[] { 0x48, 100, 71, 2, 3 }), "The hint must be five exact bytes before Ready");
                if (malformedHint) return;
            }
            await AutomaticRouteSetup.ExchangeAsync(stream, host, [], (_, _) => Task.CompletedTask, token);
            Interlocked.Increment(ref done);
        }
        await Task.WhenAll(
            PairingProtocol.ReceivePeerAsync(receiver, hostIdentity, "Receiver", Confirm, Save, ct.Token,
                setupRoutes: receiverSupports ? Exchange : null),
            PairingProtocol.RequestPeerAsync(initiator, joinIdentity, "Initiator", Fingerprint(hostIdentity), Confirm, Save, ct.Token,
                setupRoutes: initiatorSupports ? Exchange : null));
        Check(saved == 2 && done == (receiverSupports && initiatorSupports && !malformedHint ? 2 : 0),
            "Compatible peers must exchange Ready and Done; mixed peers must pair on the original TLS connection without extension frames");
    }
}

async Task PeerCheckWire()
{
    using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var (host, join) = await Connect(ct.Token);
    byte[] check = [1, ..new byte[16]];
    var protocol = new System.Net.Security.SslApplicationProtocol("storage-peer-connection/1");
    using (host)
    using (join)
    using (var tls = new System.Net.Security.SslStream(join.GetStream()))
    {
        var reply = TrustedConnectionProtocol.ReplyPeerAsync(host, hostIdentity, pin => pin == Fingerprint(joinIdentity), ct.Token);
        if (reply.IsCompleted) await reply;
        await tls.AuthenticateAsClientAsync(new System.Net.Security.SslClientAuthenticationOptions
        {
            TargetHost = "fixture", ClientCertificates = [joinIdentity],
            LocalCertificateSelectionCallback = (_, _, _, _, _) => joinIdentity,
            RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null && cert.GetCertHashString(HashAlgorithmName.SHA256) == Fingerprint(hostIdentity),
            ApplicationProtocols = [protocol],
        }, ct.Token);
        Check(tls.IsMutuallyAuthenticated && tls.NegotiatedApplicationProtocol == protocol, "Peer checks must use dedicated pinned mutual TLS");
        await tls.WriteAsync(check, ct.Token);
        var echo = new byte[17];
        await tls.ReadExactlyAsync(echo, ct.Token);
        await reply.WaitAsync(ct.Token);
        Check(echo.SequenceEqual(check) && await tls.ReadAsync(new byte[1], ct.Token) == 0,
            "The role-free responder must send the exact reserved frame then EOF");
    }
    var (receiver, requester) = await Connect(ct.Token);
    using (receiver)
    using (requester)
    {
        await Task.WhenAll(
            TrustedConnectionProtocol.ReplyPeerAsync(receiver, hostIdentity, pin => pin == Fingerprint(joinIdentity), ct.Token),
            TrustedConnectionProtocol.CheckPeerAsync(requester, joinIdentity, Fingerprint(hostIdentity), ct.Token));
    }
    Console.WriteLine("PASS role-free checks use dedicated ALPN and exact reserved echo followed by EOF");
}

async Task ScopedPeerCheck()
{
    using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(12));
    var iface = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces().Single(n =>
        n.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback).GetIPProperties().GetIPv4Properties().Index;
    var local = IPAddress.Parse("127.0.0.31");
    var allowed = IPAddress.Parse("127.0.0.32");
    var otherSource = IPAddress.Parse("127.0.0.33");
    PairingEndpoint endpoint = new(PairingMode.Lan, "fixture", "Scoped fixture", new(local, 24, iface));
    bool isCurrent = true;
    string pin = Fingerprint(joinIdentity);
    await TrustedListener.RunPeerAutomaticAsync([endpoint], hostIdentity,
        candidate => Volatile.Read(ref isCurrent) && candidate == pin, _ => [endpoint],
        async (offered, token) =>
        {
            Check(offered.SequenceEqual([new(PairingMode.Lan, local.ToString(), AutomaticRouteSetup.Port)]),
                "Only the real bound endpoint may be offered by the listener helper");
            using (var rejected = await ConnectFrom(otherSource, token))
            {
                var data = new byte[1];
                Check(await rejected.GetStream().ReadAsync(data, token) == 0, "A different source must be dropped before TLS");
            }
            using (var accepted = await ConnectFrom(allowed, token))
                await TrustedConnectionProtocol.CheckPeerAsync(accepted, joinIdentity, Fingerprint(hostIdentity), token);
            Volatile.Write(ref isCurrent, false);
            using (var revoked = await ConnectFrom(allowed, token))
            {
                try
                {
                    await TrustedConnectionProtocol.CheckPeerAsync(revoked, joinIdentity, Fingerprint(hostIdentity), token);
                    throw new InvalidOperationException("A retired enrollment completed the scoped check");
                }
                catch (Exception error) when (error is IOException or AuthenticationException or InvalidDataException) { }
            }
        }, ct.Token, new Dictionary<PairingMode, IPAddress> { [PairingMode.Lan] = allowed });
    using var rebound = PairingDiscovery.ListenManual(endpoint, AutomaticRouteSetup.Port);
    Console.WriteLine("PASS temporary peer check scopes the exact source, rejects revoked trust, and releases TCP 48555");

    Task<TcpClient> ConnectFrom(IPAddress source, CancellationToken ct) => PairingDiscovery.ConnectAsync(local.ToString(),
        () => [new(source, 24, iface)], AutomaticRouteSetup.Port, TimeSpan.FromSeconds(2), ct, PairingMode.Lan);
}

static async Task ExpectDecline(Task attempt)
{
    try { await attempt; throw new Exception("A declined attempt must not succeed"); }
    catch (OperationCanceledException ex) when (ex.Message.Contains("declined", StringComparison.Ordinal)) { }
}

async Task SelectedIdentityMismatch()
{
    using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    using var other = CreateIdentity();
    var (receiver, initiator) = await Connect(ct.Token);
    using (receiver)
    using (initiator)
    {
        static Task<bool> UnexpectedPrompt(PairingChallenge _, CancellationToken ct) => throw new Exception("Wrong pin prompted for approval");
        static void UnexpectedSave(PairingPeer _) => throw new Exception("Wrong pin saved trust");
        var receive = PairingProtocol.ReceivePeerAsync(receiver, hostIdentity, "Receiver", UnexpectedPrompt, UnexpectedSave, ct.Token);
        try
        {
            await PairingProtocol.RequestPeerAsync(initiator, joinIdentity, "Initiator", Fingerprint(other),
                UnexpectedPrompt, UnexpectedSave, ct.Token);
            throw new Exception("A different peer certificate must fail authentication");
        }
        catch (AuthenticationException) { }
        finally { initiator.Dispose(); }
        try { await receive.WaitAsync(ct.Token); throw new Exception("The receiver must not complete after pin mismatch"); }
        catch (IOException) { }
    }
}

async Task LanCapabilitySession()
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(9));
    var token = deadline.Token;
    int index = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces().Single(n =>
        n.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback).GetIPProperties().GetIPv4Properties().Index;
    var local = new PairingEndpoint(PairingMode.Lan, "local", "Local", new(IPAddress.Parse("127.0.0.21"), 24, index));
    var remote = IPAddress.Parse("127.0.0.22");
    using var destination = new TcpListener(remote, 0);
    destination.Start();
    int port = ((IPEndPoint)destination.LocalEndpoint).Port;
    var scans = System.Threading.Channels.Channel.CreateUnbounded<IReadOnlyList<NearbyDevice>>();
    var updates = System.Threading.Channels.Channel.CreateUnbounded<IReadOnlyList<PeerCandidate>>();
    var selections = System.Threading.Channels.Channel.CreateUnbounded<PeerCandidate>();
    var rearmed = System.Threading.Channels.Channel.CreateUnbounded<bool>();
    var run = PeerPairingSession.RunAsync(hostIdentity, "Local", new HashSet<string>(), [local], _ => [local],
        (_, peers) => updates.Writer.TryWrite(peers), ct =>
        {
            rearmed.Writer.TryWrite(true);
            return selections.Reader.ReadAsync(ct).AsTask();
        }, (_, _) => throw new Exception("A capability check opened approval"),
        (_, _) => throw new Exception("A capability check saved trust"), token, port,
        advertise: (_, _, _, _, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct), scan: (_, ct) => scans.Reader.ReadAsync(ct).AsTask());
    try
    {
        await updates.Reader.ReadAsync(token); // initial empty snapshot
        await rearmed.Reader.ReadAsync(token);
        var legacy = new NearbyDevice("Remote", remote, Fingerprint(joinIdentity), DiscoveryScope: local.Scope);
        scans.Writer.TryWrite([legacy]);
        var oldSelection = (await updates.Reader.ReadAsync(token)).Single();
        scans.Writer.TryWrite([legacy with { AcceptsIncomingPairing = false }]);
        var passive = (await updates.Reader.ReadAsync(token)).Single();
        Check(passive.AcceptsIncomingPairing == false, "The real session must publish an explicitly non-listening candidate.");
        scans.Writer.TryWrite([legacy]);
        Check((await updates.Reader.ReadAsync(token)).Single().AcceptsIncomingPairing == false,
            "A subsequent legacy response must not downgrade v4 on a live binding.");
        foreach (var selection in new[] { passive, oldSelection })
        {
            selections.Writer.TryWrite(selection);
            using var check = CancellationTokenSource.CreateLinkedTokenSource(token);
            var accepted = destination.AcceptTcpClientAsync(check.Token).AsTask();
            var next = rearmed.Reader.ReadAsync(token).AsTask();
            var first = await Task.WhenAny(accepted, next, run).WaitAsync(token);
            Check(first == next && !accepted.IsCompleted, "Neither a passive row nor a stale legacy selection may start TCP.");
            check.Cancel();
            try { using var unexpected = await accepted; throw new Exception("TCP started for a passive device"); }
            catch (OperationCanceledException) when (check.IsCancellationRequested) { }
        }
        scans.Writer.TryWrite([]);
        Check((await updates.Reader.ReadAsync(token)).Count == 0, "An expired discovery proof must remove the row.");
        scans.Writer.TryWrite([legacy]);
        Check((await updates.Reader.ReadAsync(token)).Single().AcceptsIncomingPairing is null,
            "A new legacy observation must not inherit a retired capability.");
    }
    finally
    {
        await deadline.CancelAsync();
        try { await run; } catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
    Console.WriteLine("PASS LAN capability survives a v2 refresh, blocks stale selections, and resets after retirement");
}

async Task AddDeviceSession(bool bothClick, bool cancelRoutes = false, bool manual = false, bool loseManualBinding = false)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
    using var cancel = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
    var iface = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces().Single(n =>
        n.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback).GetIPProperties().GetIPv4Properties().Index;
    PairingEndpoint a = new(PairingMode.Lan, "a", "A", new(IPAddress.Parse("127.0.0.21"), 24, iface));
    PairingEndpoint b = new(PairingMode.Lan, "b", "B", new(IPAddress.Parse("127.0.0.22"), 24, iface));
    int port;
    using (var listener = new TcpListener(a.Scope.Address, 0))
    {
        listener.Start();
        port = ((IPEndPoint)listener.LocalEndpoint).Port;
    }
    var foundA = new TaskCompletionSource<PeerCandidate>(TaskCreationOptions.RunContinuationsAsynchronously);
    var foundB = new TaskCompletionSource<PeerCandidate>(TaskCreationOptions.RunContinuationsAsynchronously);
    var ready = new TaskCompletionSource<ManualPeerProbe>(TaskCreationOptions.RunContinuationsAsynchronously);
    using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    int udpPort = 0;
    if (manual)
    {
        udp.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
        udp.Bind(new IPEndPoint(IPAddress.Any, 0));
        udpPort = ((IPEndPoint)udp.LocalEndPoint!).Port;
    }
    var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var promptA = new TaskCompletionSource<PairingChallenge>(TaskCreationOptions.RunContinuationsAsynchronously);
    var promptB = new TaskCompletionSource<PairingChallenge>(TaskCreationOptions.RunContinuationsAsynchronously);
    var approve = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    PairingPeer? savedA = null, savedB = null;
    int completedRoutes = 0;
    int routesStarted = 0;
    bool bindingLost = false;
    var routeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var root = Path.Combine(Path.GetTempPath(), "clover-peer-session-" + Guid.NewGuid().ToString("N"));
    Task Run(PairingEndpoint local, PairingEndpoint remote, X509Certificate2 localIdentity, X509Certificate2 remoteIdentity,
        TaskCompletionSource<PeerCandidate> found, TaskCompletionSource<PairingChallenge> prompt, bool click, Action<PairingPeer> save)
    {
        var state = new PairingState(Path.Combine(root, local.AdapterId), _ => new X509Certificate2(localIdentity));
        return PeerPairingSession.RunAsync(localIdentity, local.Name, new HashSet<string>(), [local], _ => bindingLost && local == a ? [] : [local],
            (addresses, candidates) =>
            {
                Check(addresses.SequenceEqual([local.Scope.Address]), "Only the bound pairing address should be shown");
                if (candidates.Count == 1) found.TrySetResult(candidates[0]);
            }, async ct =>
            {
                if (!click) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                await start.Task.WaitAsync(ct);
                return await found.Task.WaitAsync(ct);
            }, (challenge, ct) => { prompt.SetResult(challenge); return approve.Task.WaitAsync(ct); },
            (peer, ct) => { save(peer); return state.SavePeerEnrollment(peer, localIdentity, ct); }, cancel.Token, port,
            advertise: (name, scopes, pin, _, ct) => manual && local == b
                ? PairingDiscovery.AdvertiseAsync(name, scopes, udp, ct, pin) : Task.Delay(Timeout.InfiniteTimeSpan, ct),
            scan: (_, _) => Task.FromResult<IReadOnlyList<NearbyDevice>>(manual ? Array.Empty<NearbyDevice>() :
                [new(remote.Name, remote.Scope.Address, Fingerprint(remoteIdentity))]),
            setupRoutes: async (socket, endpoint, stream, receiver, peer, generation, requireScope, ct) =>
            {
                Check(endpoint == local && peer.Fingerprint == Fingerprint(remoteIdentity) &&
                    ((IPEndPoint)socket.Client.RemoteEndPoint!).Address.Equals(remote.Scope.Address), "Route callback must receive the admitted peer and exact control endpoints");
                if (cancelRoutes)
                {
                    if (Interlocked.Increment(ref routesStarted) == 2) routeGate.SetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                await AutomaticRouteSetup.RunPeerAsync(((IPEndPoint)socket.Client.RemoteEndPoint!).Address,
                    endpoint, stream, receiver, localIdentity, peer,
                    generation, state, _ => [], _ => [local], requireScope, ct, tailRoute: null,
                    report: outcome => { if (outcome.Completed) Interlocked.Increment(ref completedRoutes); });
            }, manualReady: local == a ? probe => ready.SetResult(probe) : null);
    }

    var runA = Run(a, b, hostIdentity, joinIdentity, foundA, promptA, true, peer => savedA = peer);
    var runB = Run(b, a, joinIdentity, hostIdentity, foundB, promptB, bothClick, peer => savedB = peer);
    if (manual)
    {
        var probe = await ready.Task.WaitAsync(deadline.Token);
        var candidate = await probe(b.Scope.Address, udpPort, deadline.Token);
        Check(candidate == new PeerCandidate(b.Name, Fingerprint(joinIdentity), b.Scope.Address, a, Methods: PeerDiscoveryMethod.Manual,
            AcceptsIncomingPairing: true),
            "The real unicast reply must carry the selected address, exact binding and peer fingerprint.");
        Check(!promptA.Task.IsCompleted && !promptB.Task.IsCompleted && savedA is null && savedB is null,
            "Discovery must not start TCP enrollment or save any trust without a selection.");
        bindingLost = loseManualBinding;
        foundA.SetResult(candidate!);
    }
    else await Task.WhenAll(foundA.Task, foundB.Task).WaitAsync(deadline.Token);
    start.SetResult();
    if (loseManualBinding)
    {
        try { await runA.WaitAsync(deadline.Token); throw new Exception("A retired manual binding was accepted."); }
        catch (PairingEndpointException) { }
        await cancel.CancelAsync();
        try { await runB; throw new Exception("The peer listener did not cancel."); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        Check(!promptA.Task.IsCompleted && !promptB.Task.IsCompleted && savedA is null && savedB is null && !Directory.Exists(root),
            "A retired binding must not continue with another scope or save trust.");
        return;
    }
    var running = Task.WhenAll(runA, runB);
    var prompts = Task.WhenAll(promptA.Task, promptB.Task);
    if (await Task.WhenAny(running, prompts).WaitAsync(deadline.Token) == running) await running;
    var codes = await prompts.WaitAsync(deadline.Token);
    Check(codes[0].PeerName == "B" && codes[1].PeerName == "A" && codes[0].Code == codes[1].Code,
        "Both Add Device sessions must present one matching challenge");
    Check(savedA is null && savedB is null, "No session state may commit before approvals");
    approve.SetResult(true);
    if (cancelRoutes)
    {
        await routeGate.Task.WaitAsync(deadline.Token);
        await cancel.CancelAsync();
    }
    await running.WaitAsync(deadline.Token);
    Check(new PairingState(Path.Combine(root, a.AdapterId), _ => new X509Certificate2(hostIdentity)).ListPeerEnrollments().SequenceEqual([savedA!]) &&
        new PairingState(Path.Combine(root, b.AdapterId), _ => new X509Certificate2(joinIdentity)).ListPeerEnrollments().SequenceEqual([savedB!]),
        "Both peer trust records must reopen after route completion or cancellation");
    Directory.Delete(root, recursive: true);
    Check(savedA == new PairingPeer("B", Fingerprint(joinIdentity)) && savedB == new PairingPeer("A", Fingerprint(hostIdentity)),
        "Add Device must save reciprocal, role-free trust");
    Check(completedRoutes == (cancelRoutes ? 0 : 2), "Both Add Device sessions must await Done unless the post-pairing phase is canceled");
    using var againA = PairingDiscovery.ListenManual(a, port);
    using var againB = PairingDiscovery.ListenManual(b, port);
}

static async Task<(TcpClient, TcpClient)> Connect(CancellationToken ct)
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var joining = new TcpClient(AddressFamily.InterNetwork);
    try
    {
        await joining.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, ct);
        return (await listener.AcceptTcpClientAsync(ct), joining);
    }
    catch
    {
        joining.Dispose();
        throw;
    }
}

static X509Certificate2 CreateIdentity()
{
    using var rsa = RSA.Create(2048);
    var request = new CertificateRequest("CN=Clover device", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    var pfx = certificate.Export(X509ContentType.Pkcs12);
    try { return X509CertificateLoader.LoadPkcs12(pfx, (string?)null, X509KeyStorageFlags.UserKeySet); }
    finally { CryptographicOperations.ZeroMemory(pfx); }
}

static string Fingerprint(X509Certificate2 cert) => cert.GetCertHashString(HashAlgorithmName.SHA256);

static void Check(bool success, string message)
{
    if (!success) throw new InvalidOperationException(message);
}
