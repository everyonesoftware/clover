using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Storage.Service.Pairing;

internal static class AutomaticRouteTests
{
    internal static async Task RunAsync(X509Certificate2 hostIdentity, X509Certificate2 joinIdentity,
        Func<CancellationToken, Task<(TcpClient Host, TcpClient Join)>> connect)
    {
        await ReciprocalAsync();
        await ReciprocalAsync(joinCanListen: false);
        await WireRejectionsAsync();
        Console.WriteLine("PASS v2 pairing: reciprocal and one-way authenticated route saves, gated replay, pin isolation, port closure and malformed Ready rejection");

        async Task ReciprocalAsync(bool joinCanListen = true)
        {
            string root = Path.Combine(Path.GetTempPath(), "storage-auto-routes-" + Guid.NewGuid().ToString("N"));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = deadline.Token;
            var network = PairingState.HostedNetworkId(hostIdentity);
            var hostTrust = new TrustRecord("Host", Pin(hostIdentity), network, true);
            var joinTrust = new TrustRecord("Join", Pin(joinIdentity), network, false);
            // Real isolated loopback TCP listeners. Only fixture addressing is substituted:
            // translate the two legal Ready addresses to the actual loopback endpoints.
            var hostAddress = IPAddress.Parse("127.0.0.2");
            var joinAddress = IPAddress.Parse("127.0.0.3");
            var hostRoute = new ConnectionRoute(PairingMode.Lan, "192.168.99.2", AutomaticRouteSetup.Port);
            var joinRoute = new ConnectionRoute(PairingMode.Lan, "192.168.99.3", AutomaticRouteSetup.Port);
            var hostPath = Path.Combine(root, "host");
            var joinPath = Path.Combine(root, "join");
            PairingState HostState() => new(hostPath, _ => new X509Certificate2(hostIdentity));
            PairingState JoinState() => new(joinPath, _ => new X509Certificate2(joinIdentity));
            var hostState = HostState();
            var joinState = JoinState();
            var unrelated = joinTrust with { Name = "Other enrolled device", Fingerprint = new string('A', 64) };
            hostState.Save(unrelated, hostIdentity);
            int checks = 0;
            var hostStore = new TrustedRoutes(hostPath, hostState, Check);
            var joinStore = new TrustedRoutes(joinPath, joinState, Check);
            Guid? hostGeneration = null, joinGeneration = null;
            try
            {
                using var blocker = new TcpListener(joinAddress, AutomaticRouteSetup.Port) { ExclusiveAddressUse = true };
                if (!joinCanListen) blocker.Start();
                var (host, join) = await connect(ct);
                using (host)
                using (join)
                {
                    var hosting = PairingProtocol.HostAsync(host, hostIdentity, "Host", network,
                        Approve, peer => hostGeneration = hostState.Save(Record(peer), hostIdentity), ct,
                        (stream, role, peer, token) => Setup(stream, role, Record(peer), hostGeneration,
                            hostIdentity, hostAddress, hostRoute, hostStore, token));
                    var joining = PairingProtocol.JoinAsync(join, joinIdentity, "Join",
                        Approve, peer => joinGeneration = joinState.Save(Record(peer), joinIdentity), ct,
                        setupRoutes: (stream, role, peer, token) => Setup(stream, role, Record(peer), joinGeneration,
                            joinIdentity, joinAddress, joinRoute, joinStore, token));
                    await Task.WhenAll(hosting, joining).WaitAsync(ct);
                }
                Need(checks == (joinCanListen ? 2 : 1), "Both Ready frames must settle before checks, and an occupied endpoint must be omitted.");
                var reopened = new TrustedRoutes(hostPath, HostState(), Check);
                Need(reopened.List(joinTrust).SequenceEqual(joinCanListen ? [joinRoute] : []),
                    "The host can persist only the joiner's independently verified route.");
                Need(new TrustedRoutes(joinPath, JoinState(), Check).List(hostTrust).SequenceEqual([hostRoute]),
                    "The joiner must persist its direction even when it could not listen.");
                Need(hostStore.List(unrelated).Count == 0, "A route must not attach to another enrolled peer.");
                await PortClosed(hostAddress, ct);
                if (joinCanListen)
                {
                    await PortClosed(joinAddress, ct);
                    // The hosted peer's route is useful again only when the receiving
                    // joiner explicitly opens the temporary trusted check listener.
                    try { await reopened.TestAsync(joinTrust, ct); throw new InvalidOperationException("Replay connected without an offer."); }
                    catch (ConnectionUnavailableException) { }
                    using var offer = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var endpoint = Endpoint(joinAddress);
                    var listening = TrustedListener.RunAsync(JoinState(), [endpoint], AutomaticRouteSetup.Port,
                        _ => [endpoint], () => ready.SetResult(), offer.Token, target: hostTrust);
                    try
                    {
                        if (await Task.WhenAny(ready.Task, listening).WaitAsync(ct) == listening) await listening;
                        Need(await reopened.TestAsync(joinTrust, ct) == joinRoute, "The selected peer's explicit listener must allow replay.");
                    }
                    finally
                    {
                        await offer.CancelAsync();
                        try { await listening; }
                        catch (OperationCanceledException) when (offer.IsCancellationRequested) { }
                    }
                    await PortClosed(joinAddress, ct);
                }
            }
            finally { Directory.Delete(root, recursive: true); }

            Task Setup(Stream stream, bool hostRole, TrustRecord peer, Guid? generation, X509Certificate2 identity,
                IPAddress address, ConnectionRoute advertisedRoute, TrustedRoutes store, CancellationToken token)
            {
                Need(hostState.List().Contains(joinTrust) && joinState.List().Contains(hostTrust),
                    "No listener or publication before both trust saves and JoinSaved.");
                var endpoint = Endpoint(address);
                return TrustedListener.RunAutomaticAsync([endpoint], identity, network,
                    pin => pin == peer.Fingerprint && store.IsCurrent(identity, peer, generation), _ => [endpoint],
                    (bound, lifetime) => AutomaticRouteSetup.ExchangeAsync(stream, hostRole,
                        bound.Count == 0 ? [] : [advertisedRoute],
                        (route, verify) => store.CheckAndSaveAsync(route, identity, peer, generation, verify), lifetime), token);
            }

            async Task Check(ConnectionRoute route, PairingEndpoint? _, X509Certificate2 identity, TrustRecord peer, CancellationToken token)
            {
                Interlocked.Increment(ref checks);
                var address = route == hostRoute ? hostAddress : route == joinRoute ? joinAddress :
                    throw new InvalidOperationException("Unexpected route wire bytes.");
                var destination = route with { Host = address.ToString() };
                // Pin a different enrolled leaf first. Even an enrolled identity cannot substitute for this setup's peer.
                try
                {
                    await TrustedRouteTransport.CheckAsync(destination, null, identity, peer with { Fingerprint = unrelated.Fingerprint },
                        _ => [Endpoint(IPAddress.Loopback)], token);
                    throw new InvalidOperationException("The temporary check accepted a wrong server pin.");
                }
                catch (AuthenticationException) { }
                await TrustedRouteTransport.CheckAsync(destination, null, identity, peer, _ => [Endpoint(IPAddress.Loopback)], token);
            }
        }
    }

    private static async Task WireRejectionsAsync()
    {
        byte[][] invalid =
        [
            [0x53, 0], // marker
            [0x52, 3], // count
            [0x52, 1, 3, 192, 168, 99, 2, 0xbd, 0xab], // mode
            [0x52, 1, 1, 8, 8, 8, 8, 0xbd, 0xab], // public
            [0x52, 1, 2, 100, 100, 100, 100, 0xbd, 0xab], // reserved tailnet address
            [0x52, 1, 1, 192, 168, 99, 2, 0xbd, 0xaa], // wrong port
            [0x52, 1, 1, 192, 168], // truncated
            [0x52, 2, 1, 192, 168, 99, 2, 0xbd, 0xab, 1, 192, 168, 99, 3, 0xbd, 0xab], // duplicate
            [0x52, 2, 2, 100, 98, 1, 1, 0xbd, 0xab, 1, 192, 168, 99, 3, 0xbd, 0xab], // descending order
        ];
        foreach (var bytes in invalid)
        {
            using var stream = new MemoryStream(bytes, writable: false);
            try
            {
                await AutomaticRouteSetup.ExchangeAsync(stream, false, [], (_, _) =>
                    throw new InvalidOperationException("A malformed Ready started a route check."), CancellationToken.None);
                throw new InvalidOperationException("Malformed Ready did not fail route setup.");
            }
            catch (Exception error) when (error is InvalidDataException or EndOfStreamException) { }
        }
    }

    private static PairingEndpoint Endpoint(IPAddress address) =>
        new(PairingMode.Lan, "loopback", "Fixture", new(address, 8, NetworkInterface.LoopbackInterfaceIndex));
    private static string Pin(X509Certificate2 identity) => identity.GetCertHashString(HashAlgorithmName.SHA256);
    private static TrustRecord Record(PairedDevice p) => new(p.Name, p.Fingerprint, p.NetworkId, p.IsCoordinator);
    private static Task<bool> Approve(PairingChallenge _, CancellationToken ct) => Task.FromResult(true);
    private static void Need(bool valid, string why) { if (!valid) throw new InvalidOperationException(why); }

    private static async Task PortClosed(IPAddress address, CancellationToken ct)
    {
        using var client = new TcpClient(AddressFamily.InterNetwork);
        try { await client.ConnectAsync(address, AutomaticRouteSetup.Port, ct); }
        catch (SocketException error) when (error.SocketErrorCode == SocketError.ConnectionRefused) { return; }
        throw new InvalidOperationException("Automatic route listener remained reachable after Done.");
    }
}
