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
    ("real UDP solicitation and source-address response", TestUdp),
    ("real peer UDP discovery returns the selected address and fingerprint", () => TestUdpCore(new string('A', 64))),
    ("UDP scan ignores foreign rounds and malformed packets and deduplicates replies", TestIgnoredReplies),
    ("manual resolution filters candidates and opens an owned TCP client", TestTcp),
    ("TCP admission requires the exact local destination subnet", TestTcpAdmission),
    ("manual IPv4 literal skips DNS", TestTcpLiteral),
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

static IPAddress Ip(string text) => IPAddress.Parse(text);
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
        Check(devices.Count == 1 && devices[0] == new NearbyDevice("Nearby PC", responder.Address, fingerprint),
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
