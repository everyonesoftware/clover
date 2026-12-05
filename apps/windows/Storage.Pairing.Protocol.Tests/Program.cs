using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Storage.Service.Pairing;

using var hostIdentity = CreateIdentity();
using var joinIdentity = CreateIdentity();
var network = Guid.NewGuid();
await ReciprocalTrust();
Console.WriteLine("PASS reciprocal trust after matching codes and both approvals");
await EqualPeers(hostIdentity, joinIdentity, true);
await EqualPeers(joinIdentity, hostIdentity, true);
await EqualPeers(hostIdentity, joinIdentity, false);
await SelectedIdentityMismatch();
Console.WriteLine("PASS peer enrollment has reciprocal pins regardless of who initiates, and rejects a different TLS identity before prompting");
await PeerCrossRuntimeTests.RunIfConfiguredAsync(hostIdentity);
await AddDeviceSession(false);
await AddDeviceSession(true);
Console.WriteLine("PASS Add Device LAN sessions use real coordinator-free TLS with one click or simultaneous clicks");
await ProtocolFailures.RunAsync(hostIdentity, joinIdentity, network, Connect);
await QrPairingTests.RunAsync(hostIdentity, joinIdentity, network, Connect);
await AutomaticRouteTests.RunAsync(hostIdentity, joinIdentity, Connect);
await TrustedConnectionTests.RunAsync(hostIdentity, joinIdentity, CreateIdentity, Connect);
await TrustedRouteTests.RunAsync(hostIdentity, joinIdentity);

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

async Task AddDeviceSession(bool bothClick)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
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
    var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var promptA = new TaskCompletionSource<PairingChallenge>(TaskCreationOptions.RunContinuationsAsynchronously);
    var promptB = new TaskCompletionSource<PairingChallenge>(TaskCreationOptions.RunContinuationsAsynchronously);
    var approve = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    PairingPeer? savedA = null, savedB = null;
    Task Run(PairingEndpoint local, PairingEndpoint remote, X509Certificate2 localIdentity, X509Certificate2 remoteIdentity,
        TaskCompletionSource<PeerCandidate> found, TaskCompletionSource<PairingChallenge> prompt, bool click, Action<PairingPeer> save)
        => PeerPairingSession.RunAsync(localIdentity, local.Name, new HashSet<string>(), [local], _ => [local],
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
            (peer, _) => save(peer), deadline.Token, port,
            advertise: (_, _, _, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct),
            scan: (_, _) => Task.FromResult<IReadOnlyList<NearbyDevice>>([new(remote.Name, remote.Scope.Address, Fingerprint(remoteIdentity))]));

    var runA = Run(a, b, hostIdentity, joinIdentity, foundA, promptA, true, peer => savedA = peer);
    var runB = Run(b, a, joinIdentity, hostIdentity, foundB, promptB, bothClick, peer => savedB = peer);
    await Task.WhenAll(foundA.Task, foundB.Task).WaitAsync(deadline.Token);
    start.SetResult();
    var running = Task.WhenAll(runA, runB);
    var prompts = Task.WhenAll(promptA.Task, promptB.Task);
    if (await Task.WhenAny(running, prompts).WaitAsync(deadline.Token) == running) await running;
    var codes = await prompts.WaitAsync(deadline.Token);
    Check(codes[0].PeerName == "B" && codes[1].PeerName == "A" && codes[0].Code == codes[1].Code,
        "Both Add Device sessions must present one matching challenge");
    Check(savedA is null && savedB is null, "No session state may commit before approvals");
    approve.SetResult(true);
    await running.WaitAsync(deadline.Token);
    Check(savedA == new PairingPeer("B", Fingerprint(joinIdentity)) && savedB == new PairingPeer("A", Fingerprint(hostIdentity)),
        "Add Device must save reciprocal, role-free trust");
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
    var request = new CertificateRequest("CN=Storage device", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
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
