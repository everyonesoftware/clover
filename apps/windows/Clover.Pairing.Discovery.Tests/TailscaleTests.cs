using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Clover.Service.Pairing;

internal static class TailscaleTests
{
    private const string Self = "100.82.3.4";
    private const string Peer = "100.90.3.4";
    private const string Fixture = """
        {"BackendState":"Running","TUN":true,"TailscaleIPs":["100.82.3.4","fd7a:115c:a1e0::1"],
         "Self":{"OS":"windows","TailscaleIPs":["100.82.3.4"]},"Peer":{
           "node1":{"OS":"windows","InNetworkMap":true,"TailscaleIPs":["100.90.3.4"],"AllowedIPs":["10.0.0.0/8"],"DNSName":"ignored.example"},
           "node2":{"OS":"android","InNetworkMap":true,"TailscaleIPs":["100.90.3.5"]},
           "node3":{"OS":"windows","InNetworkMap":true,"Expired":true,"TailscaleIPs":["100.90.3.6"]},
           "node4":{"OS":"windows","InNetworkMap":false,"TailscaleIPs":["100.90.3.7"]},
           "node5":{"OS":"windows","InNetworkMap":true,"TailscaleIPs":["fd7a:115c:a1e0::2"]}}}
        """;

    internal static Task Status()
    {
        Need(Parse(Fixture).SetEquals([IPAddress.Parse(Peer)]), "expected only current Windows node IP");
        Reject(Fixture.Replace("Running", "Stopped"));
        Reject(Fixture.Replace("true,\"TailscaleIPs\"", "false,\"TailscaleIPs\""));
        Reject(Fixture.Replace(Peer, Self));
        Reject(Fixture.Replace(Peer, "100.90.3.5"));
        Reject(Fixture.Replace(Peer, "100.090.3.4"));
        Reject(Fixture.Replace("\"OS\":\"windows\"", "\"OS\":\"windows\",\"OS\":\"windows\""));
        Reject(Fixture.Replace($"\"{Peer}\"", $"\"{Peer}\",\"100.80.80.80\""));
        Reject(Fixture.Replace("\"Self\":{\"OS\":\"windows\",\"TailscaleIPs\":[\"100.82.3.4\"]}", "\"Self\":{}"));
        return Task.CompletedTask;

        static HashSet<IPAddress> Parse(string json) => PairingTailscaleStatus.Parse(Encoding.UTF8.GetBytes(json), IPAddress.Parse(Self));
        static void Reject(string json)
        {
            try { Parse(json); }
            catch (Exception error) when (error is InvalidDataException or JsonException) { return; }
            throw new Exception("Ambiguous or invalid status was accepted");
        }
    }

    internal static async Task ScopedUdp()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var loop = NetworkInterface.GetAllNetworkInterfaces().Single(nic => nic.NetworkInterfaceType == NetworkInterfaceType.Loopback);
        int index = loop.GetIPProperties().GetIPv4Properties().Index;
        var source = new PairingLanScope(IPAddress.Loopback, 32, index);
        var binding = new PairingEndpoint(PairingMode.Tailscale, "udp-fixture", "Fixture", new(IPAddress.Parse("127.0.0.2"), 32, index));
        var wrongDestination = IPAddress.Parse("127.0.0.3");
        using var wildcard = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ExclusiveAddressUse = true };
        wildcard.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
        wildcard.Bind(new IPEndPoint(IPAddress.Any, 0));
        var port = ((IPEndPoint)wildcard.LocalEndPoint!).Port;
        string pin = new('E', 64);
        bool live = true;
        var advertise = PairingDiscovery.AdvertiseAsync("Other Clover", [], wildcard, stop.Token, pin, (local, inbound, remote) =>
            Volatile.Read(ref live) && local.Equals(binding.Scope.Address) && inbound == index && remote.Equals(source.Address) ? binding : null);
        try
        {
            using var unrelated = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            unrelated.Bind(new IPEndPoint(binding.Scope.Address, 0));
            var fake = Task.Run(async () =>
            {
                // The real wildcard responder proves receipt from the same port. Separately, a socket on
                // a different port cannot impersonate that listener even with an exact nonce.
                var data = new byte[PairingLanProtocol.PeerPacketSize];
                var received = await unrelated.ReceiveFromAsync(data, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), stop.Token);
                Need(PairingLanProtocol.TryReadPeerQuery(data, out var nonce, true), "expected Tailscale solicitation");
                using var otherPort = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                otherPort.Bind(new IPEndPoint(binding.Scope.Address, 0));
                await otherPort.SendToAsync(PairingLanProtocol.PeerReply(nonce, "Wrong port", pin, true), SocketFlags.None, received.RemoteEndPoint, stop.Token);
                await unrelated.SendToAsync(PairingLanProtocol.PeerReply(Guid.NewGuid(), "Wrong nonce", pin, true), SocketFlags.None, received.RemoteEndPoint, stop.Token);
            }, stop.Token);
            var reply = await PairingDiscovery.ProbeTailPeerAsync(source, binding.Scope.Address, port, TimeSpan.FromSeconds(1), stop.Token, () => true);
            Need(reply == new NearbyDevice("Other Clover", binding.Scope.Address, pin), "managed WSASendMsg must reply on the wildcard port from the exact selected address");
            Need(await PairingDiscovery.ProbeTailPeerAsync(source, binding.Scope.Address, ((IPEndPoint)unrelated.LocalEndPoint!).Port,
                TimeSpan.FromMilliseconds(200), stop.Token, () => true) is null, "wrong port or nonce accepted");
            await fake;
            Need(await PairingDiscovery.ProbeTailPeerAsync(source, wrongDestination, port, TimeSpan.FromMilliseconds(200), stop.Token,
                () => true) is null, "wrong destination answered");
            Volatile.Write(ref live, false);
            Need(await PairingDiscovery.ProbeTailPeerAsync(source, binding.Scope.Address, port, TimeSpan.FromMilliseconds(200), stop.Token,
                () => true) is null, "a retired binding answered");
            Need(!WindowsPairingIngress.UsesExactIPv4Route(source, binding.Scope.Address), "the broad loopback route must not be treated as a peer /32");
        }
        finally
        {
            await stop.CancelAsync();
            try { await advertise; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }

    [SupportedOSPlatform("windows")]
    internal static async Task InstalledLocalStatus()
    {
        Need(PairingNetwork.Current(PairingMode.Tailscale) is [_], "installed Tailscale adapter not unique");
        var adapter = PairingNetwork.Current(PairingMode.Tailscale).Single();
        var bytes = await PairingTailscaleCli.ReadAsync(true, CancellationToken.None);
        Need(PairingTailscaleStatus.Parse(bytes, adapter.Scope.Address, selfOnly: true).Count == 0, "self check must not expose peers");
    }

    internal static async Task SearchScope()
    {
        var binding = new PairingEndpoint(PairingMode.Tailscale, "fixture", "Fixture", new(IPAddress.Parse(Self), 32, 3));
        var peer = IPAddress.Parse(Peer);
        bool current = true, route = true;
        var seen = new TaskCompletionSource<PeerCandidate>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var search = new PairingTailscaleSearch(() => [binding], _ => Volatile.Read(ref current) ? [binding] : [],
            (_, _) => Task.FromResult(Encoding.UTF8.GetBytes(Fixture)), (scope, address) => scope == binding.Scope && address.Equals(peer) && Volatile.Read(ref route));
        var run = search.RunAsync(Task.CompletedTask, (endpoint, listener, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct), snapshot =>
        {
            if (snapshot.Peers is [var candidate]) seen.TrySetResult(candidate);
            if (snapshot.Error is not null) finished.TrySetResult();
        }, stop.Token, 0, (scope, address, port, timeout, ct, live) =>
        {
            Need(scope == binding.Scope && address.Equals(peer) && port == PairingDiscovery.UdpPort && live(), "unlisted target or unscoped egress");
            return Task.FromResult<NearbyDevice?>(new("Fixture PC", address, new('A', 64)));
        }, (_, port) => PairingDiscovery.ListenManual(new(PairingMode.Lan, "fixture", "Loopback", new(IPAddress.Loopback, 8, 0)), port));
        var selected = await seen.Task.WaitAsync(stop.Token);
        Need(selected.DiscoveryBinding == binding && selected.Mode == PairingMode.Tailscale && search.Allows(binding, peer), "validated candidate lost its binding");
        Need(search.QueryBinding(binding.Scope.Address, binding.Scope.InterfaceIndex, peer) == binding &&
            search.QueryBinding(binding.Scope.Address, 1, peer) is null && search.QueryBinding(binding.Scope.Address, 3, IPAddress.Parse("100.90.3.5")) is null,
            "wrong ingress interface or address accepted");
        Volatile.Write(ref route, false);
        Need(!search.Allows(binding, selected.Address), "a removed route still allows selection");
        Volatile.Write(ref current, false);
        await finished.Task.WaitAsync(stop.Token);
        await run.WaitAsync(stop.Token);
        Need(!search.Allows(binding, selected.Address), "retired listener still allows selection");
    }

    private static void Need(bool value, string detail)
    {
        if (!value) throw new Exception(detail);
    }
}
