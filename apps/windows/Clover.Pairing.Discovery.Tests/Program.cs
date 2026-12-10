using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using Clover.Service.Pairing;

(string Name, Func<Task> Run)[] tests =
[
    ("private IPv4 scope and broadcast boundaries", TestScope),
    ("bounded versioned discovery packets", TestPackets),
    ("peer discovery binds the candidate fingerprint and rejects legacy or stale replies", TestPeerPackets),
    ("LAN rejects Tailscale-only discovery packets", TestTailnetWire),
    ("Tailscale inventory accepts only unambiguous Windows node addresses", TailscaleTests.Status),
    ("Tailscale search only probes eligible nodes and retires route-loss bindings", TailscaleTests.SearchScope),
    ("real UDP solicitation and source-address response", TestUdp),
    ("real peer UDP discovery returns the selected address and fingerprint", () => TestUdpCore(new string('A', 64))),
    ("real LAN solicitation attributes a responder failure to its live scope check", TestResponderFaultStage),
    ("an occupied UDP discovery socket is attributed to the responder bind", TestResponderBindFaultStage),
    ("UDP scan ignores foreign rounds and malformed packets and deduplicates replies", TestIgnoredReplies),
    ("recovery UDP accepts only v4, exact-source, live, known-leaf replies", TestRecoveryUdp),
    ("manual UDP accepts only the exact target and matching nonce, including an ephemeral reply port", TestManualUdp),
    ("manual UDP entry rejects noncanonical literals and invalid ports", TestManualProbeInput),
    ("mDNS only publishes a live scoped UDP reply and merges by the observed fingerprint", TestMdnsHints),
    ("manual resolution filters candidates and opens an owned TCP client", TestTcp),
    ("TCP admission requires the exact local destination subnet", TestTcpAdmission),
    ("manual IPv4 literal skips DNS", TestTcpLiteral),
    ("final scoped connect rejection never dials and reports unavailable", TestFinalConnectRejection),
    ("manual clover endpoint uses the embedded TCP port", TestCustomPort),
    ("manual address validation and deadline", TestManualRejections),
    ("Tailscale adapter is identified, isolated and revalidated", TestTailscale),
    ("selected listener ignores wrong destination and stale adapter", TestSelectedListener),
    ("manual listener binds exactly the selected IPv4 and port", TestManualListener),
    ("Tailscale rejects invalid endpoints before DNS, adapter selection or LAN fallback", TestNoLanFallback),
    ("selected IPv4 ingress requires strong receive on other adapters", TestIngress),
];
foreach (var (name, run) in tests)
{
    await run().WaitAsync(TimeSpan.FromSeconds(8));
    Console.WriteLine($"PASS {name}");
}
if (OperatingSystem.IsWindows())
{
    await TailscaleTests.ScopedUdp().WaitAsync(TimeSpan.FromSeconds(8));
    Console.WriteLine("PASS Windows scoped wildcard UDP reply keeps the selected address and port");
}
if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("CLOVER_TEST_TAILSCALE_SELF") == "1")
{
    await TailscaleTests.InstalledLocalStatus().WaitAsync(TimeSpan.FromSeconds(8));
    Console.WriteLine("PASS trusted installed Tailscale CLI and local adapter (self only, no peer probes)");
}
if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("CLOVER_TEST_NATIVE_MDNS") == "1")
{
    await TestNativeMdns().WaitAsync(TimeSpan.FromSeconds(18));
    Console.WriteLine("PASS Windows DNS-SD scoped registration, browse, resolve and cancellation");
}

static IPAddress Ip(string text) => IPAddress.Parse(text);

static async Task TestFinalConnectRejection()
{
    int index = NetworkInterface.GetAllNetworkInterfaces().First(n => n.NetworkInterfaceType == NetworkInterfaceType.Loopback)
        .GetIPProperties().GetIPv4Properties().Index;
    var scope = new PairingLanScope(Ip("127.0.73.1"), 24, index);
    using var listener = new TcpListener(Ip("127.0.73.2"), 0);
    listener.Start();
    int checks = 0;
    await Throws<NoScopedPairingRouteException>(() => PairingDiscovery.ConnectAsync("127.0.73.2", () => [scope],
        ((IPEndPoint)listener.LocalEndpoint).Port, TimeSpan.FromSeconds(2), CancellationToken.None,
        PairingMode.Lan, bound => { Check(bound == scope, "Wrong bound source"); checks++; return false; }));
    Check(checks == 1 && !listener.Pending(), "A rejected final path must not reach TCP");
}

static async Task TestRecoveryUdp()
{
    int index = NetworkInterface.GetAllNetworkInterfaces().First(n => n.NetworkInterfaceType == NetworkInterfaceType.Loopback)
        .GetIPProperties().GetIPv4Properties().Index;
    var source = new PairingLanScope(Ip("127.0.73.1"), 24, index);
    var target = Ip("127.0.73.2");
    using var replySocket = new UdpClient(new IPEndPoint(target, 0));
    using var wrongSource = new UdpClient(new IPEndPoint(Ip("127.0.73.3"), 0));
    int port = ((IPEndPoint)replySocket.Client.LocalEndPoint!).Port;
    using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(3));
    string enrolled = new('B', 64);
    string unknown = new('C', 64);
    int routeChecks = 0;
    var blocked = await PairingDiscovery.FindAsync([source], _ => target, port, TimeSpan.FromMilliseconds(100), ct.Token,
        peerMode: true, acceptRecovery: (_, _, _) => throw new Exception("A denied path cannot yield a hint."),
        sendRecovery: (binding, address) =>
        {
            Check(binding == source && address.Equals(target), "Recovery checked a different UDP path.");
            routeChecks++;
            return false;
        });
    Check(routeChecks == 1 && blocked.Count == 0 && replySocket.Available == 0, "Recovery sent UDP without route proof.");
    var search = PairingDiscovery.FindAsync([source], _ => target, port, TimeSpan.FromMilliseconds(900), ct.Token,
        peerMode: true, acceptRecovery: (binding, address, pin) => binding == source && address.Equals(target) && pin == enrolled);
    var query = await replySocket.ReceiveAsync(ct.Token);
    Check(PairingLanProtocol.TryReadCapabilityQuery(query.Buffer, out Guid nonce), "Recovery sent a legacy probe.");
    foreach (byte[] frame in new[]
    {
        PairingLanProtocol.PeerReply(nonce, "Clover", enrolled),
        PairingLanProtocol.CapabilityReply(Guid.NewGuid(), "Clover", enrolled, true),
        PairingLanProtocol.CapabilityReply(nonce, "Not Clover", enrolled, true),
        PairingLanProtocol.CapabilityReply(nonce, "Clover paired LAN", enrolled, true),
        PairingLanProtocol.CapabilityReply(nonce, "Clover", unknown, true),
        PairingLanProtocol.CapabilityReply(nonce, "Clover", enrolled, false),
    }) await replySocket.SendAsync(frame, query.RemoteEndPoint, ct.Token);
    var valid = PairingLanProtocol.CapabilityReply(nonce, "Clover", enrolled, true);
    await wrongSource.SendAsync(valid, query.RemoteEndPoint, ct.Token);
    await replySocket.SendAsync(valid, query.RemoteEndPoint, ct.Token);
    await replySocket.SendAsync(valid, query.RemoteEndPoint, ct.Token);
    var result = await search;
    Check(result is [var found] && found.Name == "Clover" && found.Address.Equals(target) && found.Fingerprint == enrolled &&
        found.DiscoveryScope == source && found.AcceptsIncomingPairing == true,
        "Recovery admitted an invalid reply or discarded the valid candidate.");
}

static Task TestTailnetWire()
{
    var nonce = Guid.NewGuid();
    var query = PairingLanProtocol.PeerQuery(nonce, tailnet: true);
    var reply = PairingLanProtocol.PeerReply(nonce, "Clover", new string('A', 64), tailnet: true);
    Check(!PairingLanProtocol.TryReadPeerQuery(query, out _) && !PairingLanProtocol.TryReadPeerReply(reply, nonce, out _, out _),
        "LAN accepted a Tailscale-only discovery packet");
    Check(PairingLanProtocol.TryReadPeerQuery(query, out var read, tailnet: true) && read == nonce &&
        PairingLanProtocol.TryReadPeerReply(reply, nonce, out _, out _, tailnet: true) &&
        !PairingLanProtocol.TryReadPeerReply(reply, Guid.NewGuid(), out _, out _, tailnet: true), "Tailscale packet nonce correlation failed");
    return Task.CompletedTask;
}

static async Task TestMdnsHints()
{
    var binding = new PairingEndpoint(PairingMode.Lan, "fixture", "LAN", new(Ip("192.168.68.50"), 24, 3));
    var target = Ip("192.168.68.51");
    string pin = new('A', 64);
    bool live = true;
    int probes = 0;
    IReadOnlyList<PairingEndpoint> Current(PairingEndpoint _) => live ? [binding] : [];
    Task<IReadOnlyList<MdnsHint>> Browse(int index, CancellationToken _) => Task.FromResult<IReadOnlyList<MdnsHint>>([
        new(index + 1, target, 48554), new(index, target, 48553), new(index, Ip("8.8.8.8"), 48554),
        new(index, binding.Scope.Address, 48554), new(index, target, 48554), new(index, target, 48554)]);
    Task<NearbyDevice?> Probe(PairingLanScope scope, IPAddress address, int port, TimeSpan _, CancellationToken ct)
    {
        Check(scope == binding.Scope && address.Equals(target) && port == 48554 && !ct.IsCancellationRequested, "probe scope widened");
        Interlocked.Increment(ref probes);
        return Task.FromResult<NearbyDevice?>(new("UDP device name", address, pin, false));
    }
    var mdns = await PairingLanMdns.FindAsync([binding], Current, Browse, Probe, CancellationToken.None);
    Check(probes == 1 && mdns.Single().Name == "UDP device name" && mdns.Single().DiscoveryBinding == binding &&
        mdns.Single().Methods == PeerDiscoveryMethod.Mdns && mdns.Single().AcceptsIncomingPairing == false,
        "mDNS must not become identity or skip the exact UDP capability reading");
    var udp = new PeerCandidate("Broadcast device", pin, Ip("192.168.68.52"), Methods: PeerDiscoveryMethod.Broadcast);
    var merged = PairingLanMdns.Merge([udp], mdns).Single();
    Check(merged == udp with { Methods = PeerDiscoveryMethod.Broadcast | PeerDiscoveryMethod.Mdns }, "merge by fingerprint and prefer the broadcast path");
    Check(PairingLanMdns.Merge([udp with { Address = target, DiscoveryBinding = binding }], mdns)
        .Single().AcceptsIncomingPairing == false, "unknown broadcast must not erase the v4 answer for the same binding");
    async Task<NearbyDevice?> Retire(PairingLanScope scope, IPAddress address, int port, TimeSpan window, CancellationToken ct)
    {
        var reply = await Probe(scope, address, port, window, ct);
        live = false;
        return reply;
    }
    Check((await PairingLanMdns.FindAsync([binding], Current, Browse, Retire, CancellationToken.None)).Count == 0,
        "scope lost before publication must invalidate the mDNS result");
    live = true;
    Check((await PairingLanMdns.FindAsync([binding], Current, (_, _) => throw new IOException("fixture failure"), Probe,
        CancellationToken.None)).Count == 0, "optional provider failure must not escape to the session");
    Check((await PairingLanMdns.FindAsync([binding], Current, Browse,
        (_, _, _, _, _) => Task.FromResult<NearbyDevice?>(null), CancellationToken.None)).Count == 0,
        "DNS-SD without an exact UDP reply must not create a candidate");
    using var cancel = new CancellationTokenSource();
    await Throws<OperationCanceledException>(() => PairingLanMdns.FindAsync([binding], Current, (index, ct) =>
    {
        cancel.Cancel();
        return Browse(index, ct);
    }, Probe, cancel.Token));
}

static async Task TestNativeMdns()
{
    var scope = PairingLanScope.Current().First();
    using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    string label = $"clover-{Guid.NewGuid():N}";
    string name = $"{label}.{WindowsLanMdns.ServiceType}";
    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var registration = WindowsLanMdns.AdvertiseAsync(scope, label, () => true, ready.SetResult, lifetime.Token);
    try
    {
        await await Task.WhenAny(ready.Task, registration).WaitAsync(lifetime.Token);
        using var browseTime = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var browse = WindowsLanMdns.BrowseAsync(scope.InterfaceIndex, browseTime.Token);
        var resolved = await WindowsLanMdns.ResolveAsync(scope.InterfaceIndex, name, lifetime.Token);
        var names = await browse;
        Check(names.Contains(name, StringComparer.OrdinalIgnoreCase), "scoped PTR browse did not see the test registration");
        Check(resolved == new MdnsHint(scope.InterfaceIndex, scope.Address, PairingDiscovery.UdpPort), "scoped DNS-SD must resolve the registered UDP address");
        Check((await WindowsLanMdns.FindAsync(scope.InterfaceIndex, () => true, lifetime.Token)).Contains(resolved),
            "the production DNS-SD pipeline must carry the live registration through browse and resolve");
        Check((await WindowsLanMdns.FindAsync(0, () => throw new Exception("unscoped request"), lifetime.Token)).Count == 0,
            "index zero must not start any DNS-SD request");
        int polls = 0;
        Check((await WindowsLanMdns.FindAsync(scope.InterfaceIndex, () => Interlocked.Increment(ref polls) == 1,
            lifetime.Token)).Count == 0 && polls >= 2, "scope loss must cancel a pending native browse and drop cached answers");
    }
    finally
    {
        await lifetime.CancelAsync();
        await registration.WaitAsync(TimeSpan.FromSeconds(2));
    }
}
static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static async Task Throws<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}");
}

static Task TestScope()
{
    Check(PairingLanScope.TryCreate(Ip("192.168.12.7"), 24, 3, out var scope), "expected private scope");
    Check(scope.Broadcast!.Equals(Ip("192.168.12.255")), "incorrect directed broadcast");
    Check(scope.ContainsHost(Ip("192.168.12.1")), "same subnet peer rejected");
    foreach (var host in new[] { "192.168.12.0", "192.168.12.255", "192.168.13.1", "::ffff:192.168.12.1", "8.8.8.8" })
        Check(!scope.ContainsHost(Ip(host)), $"ineligible peer accepted: {host}");
    Check(PairingLanScope.TryCreate(Ip("169.254.8.7"), 16, 3, out _), "link-local scope rejected");
    Check(PairingLanScope.TryCreate(Ip("10.7.9.0"), 31, 3, out var pointToPoint)
        && pointToPoint.Broadcast == null && pointToPoint.ContainsHost(Ip("10.7.9.1")), "incorrect /31 behavior");
    Check(!PairingLanScope.TryCreate(Ip("192.168.12.7"), 8, 3, out _), "subnet extends beyond local scope");
    foreach (var host in new[] { "127.0.0.1", "8.8.8.8", "100.64.0.1", "224.0.0.1", "0.0.0.0", "::1" })
        Check(!PairingLanScope.TryCreate(Ip(host), 24, 3, out _), $"ineligible interface accepted: {host}");
    return Task.CompletedTask;
}

static async Task TestTcpAdmission()
{
    var target = Ip("127.0.0.1");
    var other = Ip("127.0.1.1");
    PairingLanScope[] scopes = [new(target, 24, 1), new(other, 24, 2)];
    using var listener = new TcpListener(IPAddress.Any, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
    using var crossSubnet = new TcpClient(new IPEndPoint(Ip("127.0.1.2"), 0));
    await crossSubnet.ConnectAsync(target, port, deadline.Token);
    using var sameSubnet = new TcpClient(new IPEndPoint(Ip("127.0.0.2"), 0));
    await sameSubnet.ConnectAsync(target, port, deadline.Token);
    using var accepted = await PairingDiscovery.AcceptLocalAsync(listener, [target, other], () => scopes, deadline.Token);
    Check(Equals(accepted.Client.RemoteEndPoint, sameSubnet.Client.LocalEndPoint),
        "TCP listener admitted a peer from a different local destination subnet");
}

static Task TestPeerPackets()
{
    Guid nonce = Guid.NewGuid();
    string pin = new('A', 64);
    byte[] query = PairingLanProtocol.PeerQuery(nonce);
    byte[] reply = PairingLanProtocol.PeerReply(nonce, "Peer", pin);
    Check(query.Length == reply.Length && PairingLanProtocol.TryReadPeerQuery(query, out var seen) && seen == nonce,
        "Peer query must round-trip without enlarging a reply");
    Check(PairingLanProtocol.TryReadPeerReply(reply, nonce, out var name, out var fingerprint) && name == "Peer" && fingerprint == pin,
        "Peer response must retain its TLS candidate pin");
    Check(!PairingLanProtocol.TryReadPeerReply(reply, Guid.NewGuid(), out _, out _) &&
          !PairingLanProtocol.TryReadPeerReply(PairingLanProtocol.Reply(nonce, "Legacy"), nonce, out _, out _) &&
          !PairingLanProtocol.TryReadQuery(query, out _), "Stale and cross-protocol packets must be ignored");
    return Task.CompletedTask;
}

static Task TestPackets()
{
    var nonce = Guid.NewGuid();
    var query = PairingLanProtocol.Query(nonce);
    Check(PairingLanProtocol.TryReadQuery(query, out var actual) && nonce == actual, "query did not round-trip");
    var name = PairingLanProtocol.DisplayName(" \0 Desk\n\u202e PC  ");
    Check(name == "Desk PC", "unsafe name was not normalized");
    Check(PairingLanProtocol.DisplayName("\t\0") == "Clover device", "missing fallback label");
    var longName = PairingLanProtocol.DisplayName(string.Concat(Enumerable.Repeat("🗄", 40)));
    Check(Encoding.UTF8.GetByteCount(longName) == 64, "name limit split a scalar or used the wrong units");
    var reply = PairingLanProtocol.Reply(nonce, name);
    Check(reply.Length == query.Length, "response is larger than solicitation");
    Check(PairingLanProtocol.TryReadReply(reply, nonce, out var read) && name == read, "reply did not round-trip");
    Check(!PairingLanProtocol.TryReadReply(reply, Guid.NewGuid(), out _), "wrong round accepted");
    Check(!PairingLanProtocol.TryReadQuery(reply, out _), "reply accepted as a query");
    Check(!PairingLanProtocol.TryReadReply(reply[..^1], nonce, out _), "short packet accepted");
    Check(!PairingLanProtocol.TryReadReply([.. reply, 0], nonce, out _), "long packet accepted");
    foreach (var (offset, value) in new (int, byte)[] { (0, 0), (4, 2), (22, 65), (23, 0xff), (23, 1), (86, 1) })
    {
        var malformed = reply.ToArray();
        malformed[offset] = value;
        Check(!PairingLanProtocol.TryReadReply(malformed, nonce, out _), $"accepted malformed byte at {offset}");
    }
    return Task.CompletedTask;
}

static PairingLanScope LoopbackScope(string address) => new(Ip(address), 8,
    NetworkInterface.GetAllNetworkInterfaces().Single(n => n.NetworkInterfaceType == NetworkInterfaceType.Loopback)
        .GetIPProperties().GetIPv4Properties().Index);

static Task TestUdp() => TestUdpCore(null);

static async Task TestUdpCore(string? fingerprint)
{
    var finder = LoopbackScope("127.0.0.1");
    var responder = LoopbackScope("127.0.0.2");
    using var inbound = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    inbound.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
    inbound.Bind(new IPEndPoint(IPAddress.Any, 0));
    int port = ((IPEndPoint)inbound.LocalEndPoint!).Port;
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
    var advertising = PairingDiscovery.AdvertiseAsync("  Nearby\n PC ", [responder], inbound, stop.Token, fingerprint);
    try
    {
        // Linux additionally exercises real directed broadcast. Use unicast to the
        // same responder on Windows, where loopback is not a broadcast test LAN.
        var target = OperatingSystem.IsLinux() ? finder.Broadcast! : responder.Address;
        var devices = await PairingDiscovery.FindAsync([finder], _ => target, port, TimeSpan.FromMilliseconds(550), stop.Token,
            peerMode: fingerprint is not null);
        Check(devices.Count == 1 && devices[0] == (fingerprint is null ? new NearbyDevice("Nearby PC", responder.Address)
            : new NearbyDevice("Nearby PC", responder.Address, fingerprint, true, finder)),
            "discovery did not return the UDP sender address and display name");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Throws<OperationCanceledException>(() => PairingDiscovery.FindAsync([finder], _ => target, port,
            TimeSpan.FromSeconds(1), cancelled.Token));
    }
    finally
    {
        await stop.CancelAsync();
        await Throws<OperationCanceledException>(() => advertising);
    }
}

static async Task TestResponderBindFaultStage()
{
    using var occupied = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    if (OperatingSystem.IsWindows()) occupied.ExclusiveAddressUse = true;
    occupied.Bind(new IPEndPoint(IPAddress.Any, PairingDiscovery.UdpPort));
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
    (string Stage, Exception Error)? first = null;
    bool ready = false;
    try
    {
        await PairingDiscovery.AdvertiseAsync("Fixture", stop.Token, peerScopes: [], ready: () => ready = true,
            reportFault: (stage, error) => { first ??= (stage, error); throw new IOException("fixture reporter failed"); });
        throw new Exception("Expected the occupied UDP port to reject the responder bind");
    }
    catch (SocketException error)
    {
        Check(!ready && first is { Stage: "LAN UDP responder / bind discovery socket" } && ReferenceEquals(first.Value.Error, error),
            "The original bind failure must be attributed before the responder signals readiness");
    }
}

static async Task TestResponderFaultStage()
{
    var senderScope = LoopbackScope("127.0.0.1");
    var responder = LoopbackScope("127.0.0.2");
    using var inbound = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    inbound.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
    inbound.Bind(new IPEndPoint(IPAddress.Any, 0));
    using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    sender.Bind(new IPEndPoint(senderScope.Address, 0));
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
    var fault = new InvalidOperationException("fixture scope failure");
    (string Stage, Exception Error)? first = null;
    var advertising = PairingDiscovery.AdvertiseAsync("Fixture", [responder], inbound, stop.Token,
        fingerprint: new string('A', 64), lanLive: (_, _) => throw fault,
        reportFault: (stage, error) => { first ??= (stage, error); throw new IOException("fixture reporter failed"); });
    var query = PairingLanProtocol.CapabilityQuery(Guid.NewGuid());
    await sender.SendToAsync(query, SocketFlags.None, new IPEndPoint(responder.Address, ((IPEndPoint)inbound.LocalEndPoint!).Port), stop.Token);
    try { await advertising; throw new Exception("Expected responder fault"); }
    catch (InvalidOperationException error) when (ReferenceEquals(error, fault)) { }
    Check(first is { Stage: "LAN UDP responder / LAN unicast scope check" } && ReferenceEquals(first.Value.Error, fault),
        "A valid incoming LAN packet must attribute the first responder failure to the live scope check without wrapping the exception");
}

static async Task TestIgnoredReplies()
{
    var finder = LoopbackScope("127.0.0.1");
    var responder = LoopbackScope("127.0.0.2");
    using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    socket.Bind(new IPEndPoint(responder.Address, 0));
    int port = ((IPEndPoint)socket.LocalEndPoint!).Port;
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
    var finding = PairingDiscovery.FindAsync([finder], _ => responder.Address, port, TimeSpan.FromSeconds(1), stop.Token);
    var request = new byte[PairingLanProtocol.PacketSize];
    var sender = await socket.ReceiveFromAsync(request, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), stop.Token);
    Check(PairingLanProtocol.TryReadQuery(request.AsSpan(0, sender.ReceivedBytes), out var nonce), "missing round nonce");
    var valid = PairingLanProtocol.Reply(nonce, "Real PC");
    byte[][] packets = [PairingLanProtocol.Reply(Guid.Empty, "Wrong round"), [.. valid, 0], valid, valid];
    foreach (var packet in packets)
        await socket.SendToAsync(packet, SocketFlags.None, sender.RemoteEndPoint, stop.Token);
    var devices = await finding;
    Check(devices.Count == 1 && devices[0] == new NearbyDevice("Real PC", responder.Address),
        "a malformed or foreign reply hid the valid hint, or a duplicate escaped");
}

static async Task TestManualUdp()
{
    var finder = LoopbackScope("127.0.0.1");
    var target = Ip("127.0.0.2");
    using var destination = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    using var reply = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    using var impostor = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    destination.Bind(new IPEndPoint(target, 0));
    reply.Bind(new IPEndPoint(target, 0));
    impostor.Bind(new IPEndPoint(Ip("127.0.0.3"), 0));
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
    using var receive = new CancellationTokenSource(TimeSpan.FromSeconds(1));
    int port = ((IPEndPoint)destination.LocalEndPoint!).Port;
    var finding = PairingDiscovery.ProbePeerAsync(finder, target, port, TimeSpan.FromSeconds(2), stop.Token);
    var request = new byte[PairingLanProtocol.PeerPacketSize];
    SocketReceiveFromResult query;
    try { query = await destination.ReceiveFromAsync(request, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), receive.Token); }
    catch (OperationCanceledException) { throw new Exception("The exact UDP destination received no peer query."); }
    Check(((IPEndPoint)query.RemoteEndPoint).Address.Equals(finder.Address), "query used the wrong source address");
    Check(PairingLanProtocol.TryReadPeerQuery(request.AsSpan(0, query.ReceivedBytes), out var nonce) && nonce != Guid.Empty,
        "the exact UDP destination did not receive a peer query with a fresh nonce");
    var wrongPin = new string('B', 64);
    var pin = new string('A', 64);
    var valid = PairingLanProtocol.PeerReply(nonce, "Exact device", pin);
    await impostor.SendToAsync(PairingLanProtocol.PeerReply(nonce, "Wrong address", wrongPin), SocketFlags.None, query.RemoteEndPoint, stop.Token);
    await reply.SendToAsync(PairingLanProtocol.PeerReply(Guid.Empty, "Wrong nonce", wrongPin), SocketFlags.None, query.RemoteEndPoint, stop.Token);
    await reply.SendToAsync(PairingLanProtocol.Reply(nonce, "Legacy"), SocketFlags.None, query.RemoteEndPoint, stop.Token);
    byte[] oversized = [.. valid, 0];
    await reply.SendToAsync(oversized, SocketFlags.None, query.RemoteEndPoint, stop.Token);
    await reply.SendToAsync(valid, SocketFlags.None, query.RemoteEndPoint, stop.Token);
    try { query = await destination.ReceiveFromAsync(request, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), receive.Token); }
    catch (OperationCanceledException) { throw new Exception("Manual discovery did not send a v4 query alongside v2."); }
    Check(query.ReceivedBytes == 119 && request[4] == 4 && request[5] == 1 && request.AsSpan(22).ToArray().All(b => b == 0),
        "Manual discovery must send an equal-sized v4 query alongside the v2 query");
    var capabilityNonce = new Guid(request.AsSpan(6, 16), bigEndian: true);
    Check(capabilityNonce != Guid.Empty && capabilityNonce != nonce, "v4 must have its own fresh nonce");
    var wrongVersion = PairingLanProtocol.PeerReply(nonce, "Wrong version", wrongPin);
    wrongVersion[4] = 4;
    wrongVersion[22] |= 0x80;
    await reply.SendToAsync(wrongVersion, SocketFlags.None, query.RemoteEndPoint, stop.Token);
    var capability = PairingLanProtocol.PeerReply(capabilityNonce, "Exact device", pin);
    capability[4] = 4; // A clear high bit explicitly says this device cannot receive pairing.
    await reply.SendToAsync(capability, SocketFlags.None, query.RemoteEndPoint, stop.Token);
    var found = await finding;
    Check(found?.Name == "Exact device" && found.Address.Equals(target) && found.Fingerprint == pin &&
        found.AcceptsIncomingPairing == false,
        "a v2 reply must not hide the exact valid v4 capability, or accept a wrong-version nonce");

    var legacyOnly = PairingDiscovery.ProbePeerAsync(finder, target, port, TimeSpan.FromMilliseconds(400), stop.Token);
    var legacyQuery = await destination.ReceiveFromAsync(request, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), stop.Token);
    Check(PairingLanProtocol.TryReadPeerQuery(request, out var legacyNonce), "An old device must still receive its original query");
    await reply.SendToAsync(PairingLanProtocol.PeerReply(legacyNonce, "Old device", pin), SocketFlags.None, legacyQuery.RemoteEndPoint, stop.Token);
    Check(await legacyOnly == new NearbyDevice("Old device", target, pin), "A v2-only device must remain selectable with unknown capability");

    Check(await PairingDiscovery.ProbePeerAsync(finder, target, port, TimeSpan.FromMilliseconds(120), stop.Token) is null,
        "an unanswered probe did not expire without a candidate");
    using var cancel = new CancellationTokenSource();
    var canceled = PairingDiscovery.ProbePeerAsync(finder, target, port, TimeSpan.FromSeconds(4), cancel.Token);
    await cancel.CancelAsync();
    await Throws<OperationCanceledException>(async () => await canceled);
}

static async Task TestManualProbeInput()
{
    var parsed = PairingDiscovery.ParsePeerProbe("192.168.1.20", "48554");
    Check(parsed.Address.Equals(Ip("192.168.1.20")) && parsed.Port == PairingDiscovery.UdpPort,
        "expected the canonical literal and explicit default port");
    foreach (var address in new[] { "device.local", "192.168.1.020", "192.168.1.20 ", "::ffff:192.168.1.20", "192.168.1.20:48554", "192.168.1" })
        await Throws<PairingEndpointException>(() => Task.FromResult(PairingDiscovery.ParsePeerProbe(address, "48554")));
    foreach (var port in new[] { "", "0", "+48554", "04855", "65536", "48554 " })
        await Throws<PairingEndpointException>(() => Task.FromResult(PairingDiscovery.ParsePeerProbe("192.168.1.20", port)));
}

static async Task TestTcp()
{
    var source = LoopbackScope("127.0.0.2");
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
    int resolutions = 0;
    var accept = listener.AcceptTcpClientAsync(stop.Token);
    using var client = await PairingDiscovery.ConnectAsync(" pair-box.local ", () => [source], (name, _) =>
    {
        Check(name == "pair-box.local", "manual hostname changed before resolution");
        resolutions++;
        return Task.FromResult(new[] { Ip("::1"), Ip("8.8.8.8"), source.Address, Ip("127.0.0.3"), IPAddress.Loopback });
    }, port, TimeSpan.FromSeconds(2), stop.Token);
    using var peer = await accept;
    Check(resolutions == 1 && ((IPEndPoint)peer.Client.RemoteEndPoint!).Address.Equals(source.Address),
        "connector did not filter candidates and bind the source address");
    await client.GetStream().WriteAsync(new byte[] { 42 }, stop.Token);
    var data = new byte[1];
    await peer.GetStream().ReadExactlyAsync(data, stop.Token);
    Check(data[0] == 42, "returned client cannot carry data");
}

static async Task TestTcpLiteral()
{
    var source = LoopbackScope("127.0.0.2");
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
    using var client = await PairingDiscovery.ConnectAsync("127.0.0.1", () => [source],
        (_, _) => throw new Exception("A validated IPv4 literal should not be resolved"),
        port, TimeSpan.FromSeconds(2), stop.Token);
    using var remote = await listener.AcceptTcpClientAsync(stop.Token);
    Check(((IPEndPoint)remote.Client.RemoteEndPoint!).Address.Equals(source.Address), "literal used the wrong source");
}

static async Task TestManualRejections()
{
    foreach (var invalid in new[] { "https://pair-box", "http://pair-box", "clover://pair-box/", "clover://user@pair-box", "clover://pair-box?x", "clover://pair-box#x", "pair-box:", "pair-box:0", "pair-box:65536", "pair-box:+42", "pair-box: 42", "127.1", "010.0.0.2", "10.0.0.999", "::1", "foo/bar", "host name", "host..local" })
        await Throws<ArgumentException>(() => PairingDiscovery.ConnectAsync(invalid, CancellationToken.None));
    foreach (var nonlocal in new[] { "8.8.8.8", "127.0.0.1", "255.255.255.255", "0.0.0.0" })
    {
        Check(!PairingDiscovery.IsLocalPeer(Ip(nonlocal)), "nonlocal peer allowed");
        await Throws<ArgumentException>(() => PairingDiscovery.ConnectAsync(nonlocal, CancellationToken.None));
    }
    var source = LoopbackScope("127.0.0.2");
    await Throws<ArgumentException>(() => PairingDiscovery.ConnectAsync("public.example", () => [source],
        (_, _) => Task.FromResult(new[] { Ip("8.8.8.8") }), 1, TimeSpan.FromSeconds(1), CancellationToken.None));
    var stalled = new TaskCompletionSource<IPAddress[]>(TaskCreationOptions.RunContinuationsAsynchronously);
    await Throws<TimeoutException>(() => PairingDiscovery.ConnectAsync("blocked.example", () => [source],
        (_, _) => stalled.Task, 1, TimeSpan.FromMilliseconds(100), CancellationToken.None));
    using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
    await Throws<OperationCanceledException>(() => PairingDiscovery.ConnectAsync("blocked.example", () => [source],
        (_, _) => stalled.Task, 1, TimeSpan.FromSeconds(2), cancel.Token));
}

static async Task TestCustomPort()
{
    var source = LoopbackScope("127.0.0.2");
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
    foreach (var input in new[] { $"clover://pair-box.tail.example:{port}", $"storage://pair-box.tail.example:{port}", $"pair-box.tail.example:{port}" })
    {
        using var client = await PairingDiscovery.ConnectAsync(input, () => [source], (name, _) =>
        {
            Check(name == "pair-box.tail.example", "resolver received a scheme or port");
            return Task.FromResult(new[] { IPAddress.Loopback });
        }, 1, TimeSpan.FromSeconds(2), stop.Token);
        using var accepted = await listener.AcceptTcpClientAsync(stop.Token);
        Check(Equals(accepted.Client.RemoteEndPoint, client.Client.LocalEndPoint), "embedded port did not reach the listener");
    }
}

static Task TestTailscale()
{
    PairingAdapter Adapter(string id, string name, string description, string address, int index, int prefix = 32) =>
        new(id, name, description, index, [new(Ip(address), prefix, index)]);
    var tailscale = Adapter("tail", "Renamed", "Tailscale Tunnel", "100.86.2.3", 9);
    var ethernet = Adapter("eth", "Ethernet", "Physical Card", "192.168.20.2", 3, 24);
    var cgnat = Adapter("cgnat", "Not Tailscale", "Other VPN", "100.91.2.3", 4);
    var next = Adapter("other", "Tailscale", "Wintun", "100.99.2.3", 10);
    var adapters = new[] { ethernet, cgnat, tailscale };
    var tail = PairingNetwork.Select(PairingMode.Tailscale, adapters);
    Check(tail.Count == 1 && tail[0].AdapterId == "tail" && tail[0].Scope.Address.Equals(Ip("100.86.2.3")),
        "a renamed real Tailscale adapter did not resolve uniquely");
    Check(PairingNetwork.Select(PairingMode.Tailscale, [tailscale with { Description = "Tailscale Tunnel #2" }]).Count == 1,
        "the Windows duplicate-device suffix hid the real adapter");
    var lan = PairingNetwork.Select(PairingMode.Lan, adapters);
    Check(lan.Count == 1 && lan[0].AdapterId == "eth", "LAN selection leaked a tailnet or unrelated CGNAT adapter");
    Check(PairingNetwork.Select(PairingMode.Tailscale, [ethernet, cgnat]).Count == 0, "inferred Tailscale from CGNAT alone");
    Check(PairingNetwork.Select(PairingMode.Tailscale, [tailscale, next]).Count == 0, "ambiguous adapter selection succeeded");
    Check(PairingNetwork.Select(PairingMode.Tailscale, [tailscale with { Addresses = [.. tailscale.Addresses, .. next.Addresses] }]).Count == 0,
        "multiple IPv4 addresses on the Tailscale adapter were accepted");
    Check(PairingNetwork.Select(PairingMode.Tailscale, [tailscale, cgnat with { Addresses = tailscale.Addresses }]).Count == 0,
        "duplicate local address was accepted");
    Check(PairingNetwork.AllowsPeer(tail[0], tail[0].Scope.Address, Ip("100.98.1.1"), tail), "tailnet peer rejected");
    Check(!PairingNetwork.AllowsPeer(tail[0], lan[0].Scope.Address, Ip("100.98.1.1"), tail), "wrong destination accepted");
    Check(!PairingNetwork.AllowsPeer(tail[0], tail[0].Scope.Address, Ip("100.98.1.1"), [tail[0] with { AdapterId = "replaced" }]),
        "replaced adapter accepted");
    foreach (var rejected in new[] { "100.63.255.255", "100.128.0.0", "100.100.0.8", "100.100.100.100", "100.101.102.103",
        "100.115.92.10", "100.115.93.255", "100.86.2.3", "192.168.20.9", "8.8.8.8", "::ffff:100.98.1.1" })
    {
        Check(!PairingNetwork.AllowsPeer(tail[0], tail[0].Scope.Address, Ip(rejected), tail), $"accepted ineligible peer {rejected}");
        Check(!PairingNetwork.AllowsPeer(lan[0], lan[0].Scope.Address, Ip(rejected), lan) || rejected == "192.168.20.9",
            $"LAN accepted an out-of-scope peer {rejected}");
    }
    Check(PairingNetwork.Select(PairingMode.Tailscale, [Adapter("tail", "Tailscale", "Wintun", "100.101.102.103", 9)]).Count == 0,
        "reserved local Tailscale address accepted");
    Check(PairingNetwork.Advertises(PairingMode.Lan, 48553) && !PairingNetwork.Advertises(PairingMode.Lan, 48552) &&
        !PairingNetwork.Advertises(PairingMode.Tailscale, 48553), "UDP discovery leaked into a non-legacy offer");
    return Task.CompletedTask;
}

static async Task TestSelectedListener()
{
    var selected = new PairingEndpoint(PairingMode.Lan, "lan-adapter", "LAN", LoopbackScope("127.0.0.1"));
    using var listener = new TcpListener(IPAddress.Any, 0); // Also expose a wrong destination for the admission check.
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
    var attempts = new[] { "127.0.0.3", "127.0.0.4", "127.0.0.5" }.Select(a => new TcpClient(new IPEndPoint(Ip(a), 0))).ToArray();
    try
    {
        await attempts[0].ConnectAsync(Ip("127.0.0.2"), port, stop.Token);
        await attempts[1].ConnectAsync(selected.Scope.Address, port, stop.Token);
        await attempts[2].ConnectAsync(selected.Scope.Address, port, stop.Token);
        int snapshots = 0;
        using var accepted = await PairingDiscovery.AcceptSelectedAsync(listener, selected,
            () => ++snapshots == 1 ? [selected with { AdapterId = "stale" }] : [selected], stop.Token);
        Check(snapshots == 2 && Equals(accepted.Client.RemoteEndPoint, attempts[2].Client.LocalEndPoint),
            "the offer was consumed by an ineligible connection");
    }
    finally { foreach (var tcp in attempts) tcp.Dispose(); }
}

static async Task TestNoLanFallback()
{
    var source = LoopbackScope("127.0.0.2");
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    foreach (var invalid in new[] { "pair-box", "clover://pair-box.tail.example.", "127.0.0.1", "100.100.100.100", "100.98.1.1:0", "100.98.1", "::1" })
    {
        await Throws<ArgumentException>(async () =>
        {
            using var unexpected = await PairingDiscovery.ConnectAsync(invalid,
                () => throw new InvalidOperationException("Invalid Tailscale input reached adapter selection."),
                (_, _) => throw new InvalidOperationException("Tailscale input reached the DNS resolver."),
                port, TimeSpan.FromSeconds(2), CancellationToken.None, PairingMode.Tailscale);
        });
        Check(!listener.Pending(), "Tailscale mode attempted the reachable LAN candidate");
    }

    await Throws<PairingEndpointException>(async () =>
    {
        using var unexpected = await PairingDiscovery.ConnectAsync($"clover://100.98.1.1:{port}", () => [source],
            (_, _) => throw new InvalidOperationException("Tailscale IPv4 literal reached the DNS resolver."),
            port, TimeSpan.FromSeconds(2), CancellationToken.None, PairingMode.Tailscale);
    });
    Check(!listener.Pending(), "A valid Tailscale IPv4 literal fell back to the LAN adapter");
}

static async Task TestManualListener()
{
    var selected = new PairingEndpoint(PairingMode.Lan, "adapter", "LAN", LoopbackScope("127.0.0.1"));
    // Hold the other address on the same ephemeral port. Binding a wildcard would fail.
    using var other = new TcpListener(Ip("127.0.0.2"), 0) { ExclusiveAddressUse = true };
    other.Start();
    int port = ((IPEndPoint)other.LocalEndpoint).Port;
    using var listener = PairingDiscovery.ListenManual(selected, port);
    Check(Equals(listener.LocalEndpoint, new IPEndPoint(selected.Scope.Address, port)), "manual offer bound an unexpected destination");
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
    using var client = new TcpClient(new IPEndPoint(Ip("127.0.0.3"), 0));
    await client.ConnectAsync(selected.Scope.Address, port, stop.Token);
    using var admitted = await PairingDiscovery.AcceptSelectedAsync(listener, selected, () => [selected], stop.Token);
    Check(Equals(admitted.Client.RemoteEndPoint, client.Client.LocalEndPoint) && !other.Pending(),
        "connection on selected port did not reach the selected listener");
}

static Task TestIngress()
{
    Check(WindowsPairingIngress.IsIsolated(9, [(9, false), (10, false)]), "strong-host policy rejected");
    Check(!WindowsPairingIngress.IsIsolated(9, [(9, false), (10, true)]), "weak receive on another interface did not fail closed");
    Check(!WindowsPairingIngress.IsIsolated(9, [(10, false)]), "missing selected interface did not fail closed");
    Check(!WindowsPairingIngress.IsIsolated(9, []), "unknown host receive settings did not fail closed");
    if (OperatingSystem.IsWindows())
    {
        var interfaces = WindowsPairingIngress.ReadIPv4Interfaces();
        Check(interfaces.Any(row => row.Index == LoopbackScope("127.0.0.1").InterfaceIndex),
            "the native IPv4 interface table did not deserialize the Windows loopback index");
    }
    return Task.CompletedTask;
}
