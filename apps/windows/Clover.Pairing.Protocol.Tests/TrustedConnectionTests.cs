using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Clover.Service.Pairing;

internal static class TrustedConnectionTests
{
    private const int SecECertUnknown = unchecked((int)0x80090327);
    private static readonly Guid Network = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
    private static readonly byte[] Request = Convert.FromHexString("0100112233445566778899AABBCCDDEEFF");

    internal static async Task RunAsync(X509Certificate2 host, X509Certificate2 join,
        Func<X509Certificate2> create, Func<CancellationToken, Task<(TcpClient, TcpClient)>> connect)
    {
        using var stranger = create();
        await ListenerAsync(host, join, stranger);
        await DualListenersAsync(host, join, stranger);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        var pair = await connect(ct);
        using (pair.Item1)
        using (pair.Item2)
        {
            var listening = Host(pair.Item1);
            await Join(pair.Item2);
            await listening;
        }
        Console.WriteLine("PASS enrolled leaves complete an authenticated trusted connection");

        await RefreshAsync();
        await DroppedBeforeCertificateAsync();

        await RejectExchange(host, stranger, Network, Fp(host));
        await RejectExchange(host, join, Network, Fp(stranger), wrongCoordinatorPin: true);
        await RejectExchange(host, join, Guid.Parse("ffeeddcc-bbaa-9988-7766-554433221100"), Fp(host));
        Console.WriteLine("PASS stranger, wrong coordinator pin and wrong network are rejected");

        await WireReply(Request, succeeds: true);
        await WireReply(Request[..10], succeeds: false);
        await WireReply([.. Request, 0], succeeds: false);
        await WireReply([2, .. Request[1..]], succeeds: false);
        Console.WriteLine("PASS independent TLS fixture verifies ALPN, UUID byte order and exact reply length");

        Task Host(TcpClient socket) => TrustedConnectionProtocol.ReplyAsync(socket, host, Network, fp => fp == Fp(join), ct);
        Task Join(TcpClient socket) => TrustedConnectionProtocol.CheckAsync(socket, join, Network, Fp(host), ct);

        async Task DroppedBeforeCertificateAsync()
        {
            var (incoming, outgoing) = await connect(ct);
            using (incoming)
            using (outgoing)
            {
                var checking = Join(outgoing);
                var stream = incoming.GetStream();
                var header = new byte[5];
                await stream.ReadExactlyAsync(header, ct);
                incoming.Client.Shutdown(SocketShutdown.Send);
                await Expect<ConnectionUnavailableException>(checking);
            }
            Console.WriteLine("PASS TCP EOF before the peer certificate is route unavailability");
        }

        async Task RefreshAsync()
        {
            var (incoming, outgoing) = await connect(ct);
            using (incoming)
            using (outgoing)
            {
                int verified = 0;
                ConnectionRoute offer = new(PairingMode.Lan, "192.168.1.8", AutomaticRouteSetup.Port);
                var listening = TrustedConnectionProtocol.ReplyAsync(incoming, host, Network, fp => fp == Fp(join), ct,
                    (stream, token) => AutomaticRouteSetup.ExchangeAsync(stream, true, [offer], (_, _) => Task.CompletedTask, token));
                var refreshing = TrustedConnectionProtocol.CheckAsync(outgoing, join, Network, Fp(host), ct, refresh:
                    (stream, token) => AutomaticRouteSetup.ExchangeAsync(stream, false, [], (route, _) =>
                    {
                        if (route != offer) throw new Exception("Refresh changed the offered route.");
                        verified++;
                        return Task.CompletedTask;
                    }, token));
                await Task.WhenAll(listening, refreshing);
                if (verified != 1) throw new Exception("Trusted refresh did not verify the advertised route.");
            }
            Console.WriteLine("PASS trusted refresh exchanges routes on an authenticated connection without enrollment");
        }

        async Task RejectExchange(X509Certificate2 server, X509Certificate2 client, Guid clientNetwork, string pin,
            bool wrongCoordinatorPin = false)
        {
            var (incoming, outgoing) = await connect(ct);
            using (incoming)
            using (outgoing)
            {
                var listening = TrustedConnectionProtocol.ReplyAsync(incoming, server, Network, fp => fp == Fp(join), ct);
                var checking = TrustedConnectionProtocol.CheckAsync(outgoing, client, clientNetwork, pin, ct);
                if (wrongCoordinatorPin) await Expect<AuthenticationException>(checking);
                else await Reject(checking);
                try { await Reject(listening); }
                catch (IOException error) when (error.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset })
                { /* The joiner can close after rejecting the pin before the host begins reading. */ }
                catch (IOException error) when (wrongCoordinatorPin && OperatingSystem.IsWindows() &&
                    error.InnerException is Win32Exception { NativeErrorCode: SecECertUnknown })
                { /* Schannel can surface the joiner's certificate alert on the host's first TLS read. */ }
            }
        }

        async Task WireReply(byte[] reply, bool succeeds)
        {
            var (incoming, outgoing) = await connect(ct);
            using (incoming)
            using (outgoing)
            {
                async Task Fixture()
                {
                    using var tls = new SslStream(incoming.GetStream());
                    var protocol = new SslApplicationProtocol("storage-connection/1");
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ApplicationProtocols = [protocol], EnabledSslProtocols = SslProtocols.Tls12,
                        ServerCertificate = host, ClientCertificateRequired = true,
                        RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null &&
                            cert.GetCertHashString(HashAlgorithmName.SHA256) == Fp(join)
                    }, ct);
                    var request = new byte[17];
                    await tls.ReadExactlyAsync(request, ct);
                    if (!tls.IsMutuallyAuthenticated || tls.NegotiatedApplicationProtocol != protocol || !request.SequenceEqual(Request))
                        throw new InvalidOperationException("Unexpected TLS identity, ALPN or trusted connection request bytes.");
                    await tls.WriteAsync(reply, ct);
                }

                var server = Fixture();
                var client = Join(outgoing);
                await server;
                if (succeeds) await client;
                else await Reject(client);
            }
        }
    }

    private static string Fp(X509Certificate2 cert) => cert.GetCertHashString(HashAlgorithmName.SHA256);

    private static async Task DualListenersAsync(X509Certificate2 host, X509Certificate2 join, X509Certificate2 stranger)
    {
        string root = Path.Combine(Path.GetTempPath(), "clover-retired-listener-" + Guid.NewGuid().ToString("N"));
        var hostState = new PairingState(root, _ => new X509Certificate2(host));
        int index = NetworkInterface.LoopbackInterfaceIndex;
        var lan = new PairingEndpoint(PairingMode.Lan, "fixture-lan", "LAN", new(IPAddress.Parse("127.0.0.2"), 8, index));
        await Expect<ArgumentException>(TrustedListener.RunAsync(hostState, [lan with { Mode = PairingMode.Retired }], 48553,
            _ => throw new InvalidOperationException("Unsupported mode consulted the adapter inventory."),
            () => throw new InvalidOperationException("Unsupported mode reported an open listener."), default));
        Console.WriteLine("PASS a retired mode cannot open a trusted listener");
    }

    private static async Task ListenerAsync(X509Certificate2 host, X509Certificate2 join, X509Certificate2 stranger)
    {
        string root = Path.Combine(Path.GetTempPath(), "clover-listener-" + Guid.NewGuid().ToString("N"));
        var state = new PairingState(root, allowCreate => !allowCreate ? new X509Certificate2(host) :
            throw new InvalidOperationException("Checking connections must never create an identity."));
        var address = IPAddress.Parse("127.0.0.2");
        var endpoint = new PairingEndpoint(PairingMode.Lan, "fixture", "Fixture",
            new(address, 8, NetworkInterface.LoopbackInterfaceIndex));
        using var reserve = new TcpListener(address, 0);
        reserve.Start();
        int port = ((IPEndPoint)reserve.LocalEndpoint).Port;
        reserve.Stop();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        var network = PairingState.HostedNetworkId(host);
        try
        {
            try
            {
                await TrustedListener.RunAsync(state, [endpoint], port, _ => [endpoint],
                    () => throw new InvalidOperationException("Unenrolled host listener became ready."), ct);
                throw new InvalidOperationException("Unenrolled host listener did not reject missing trust.");
            }
            catch (IOException) { }

            state.Save(new("Joined PC", Fp(join), network, false), host);
            string trust = Path.Combine(root, "peers.json");
            byte[] before = File.ReadAllBytes(trust);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var listening = TrustedListener.RunAsync(state, [endpoint], port, _ => [endpoint], () => ready.SetResult(), ct);
            try
            {
                await ready.Task.WaitAsync(ct);
                using (var wrong = await Connect())
                    await Reject(TrustedConnectionProtocol.CheckAsync(wrong, stranger, network, Fp(host), ct));
                using (var oldEnrollment = await Connect())
                    await Reject(PairingProtocol.JoinAsync(oldEnrollment, join, "Legacy enrollment", (_, _) =>
                        throw new InvalidOperationException("Trusted listener produced an enrollment challenge."),
                        _ => throw new InvalidOperationException("Trusted listener enrolled a peer."), ct));
                var route = new ConnectionRoute(PairingMode.Lan, address.ToString(), port);
                var source = endpoint with { Scope = new(IPAddress.Loopback, 8, endpoint.Scope.InterfaceIndex) };
                var coordinator = new TrustRecord("Coordinator", Fp(host), network, true);
                await Reject(TrustedRouteTransport.CheckAsync(route, source, join, coordinator with { Fingerprint = Fp(stranger) }, _ => [source], ct));
                var joinRoot = Path.Combine(root, "joiner");
                var joinState = new PairingState(joinRoot, _ => new X509Certificate2(join));
                joinState.Save(coordinator, join);
                TrustedRoutes Reopen() => new(joinRoot, joinState, (candidate, selected, identity, peer, token) =>
                    TrustedRouteTransport.CheckAsync(candidate, selected, identity, peer, _ => [source], token));
                if (await Reopen().AddAsync(route.Mode, route.Host, route.Port, source, ct) != route ||
                    await Reopen().TestAsync(ct) != route || !Reopen().List().Routes.SequenceEqual([route]))
                    throw new InvalidOperationException("A verified route did not persist and work on reopen.");
                await Expect<ConnectionUnavailableException>(TrustedRouteTransport.CheckAsync(route, null, join, coordinator, _ => [], ct));
                var differentSubnet = route with { Host = "192.0.2.1" };
                await Expect<PairingEndpointException>(TrustedRouteTransport.CheckAsync(differentSubnet, source, join,
                    coordinator, _ => [source], ct));
                await Expect<ConnectionUnavailableException>(TrustedRouteTransport.CheckAsync(differentSubnet, null, join,
                    coordinator, _ => [source], ct));
                if (!File.ReadAllBytes(trust).SequenceEqual(before)) throw new InvalidOperationException("Listener changed enrollment.");
            }
            finally
            {
                await deadline.CancelAsync();
                try { await listening; }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            }
            using (var retry = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                await Expect<ConnectionUnavailableException>(TrustedRouteTransport.CheckAsync(
                    new(PairingMode.Lan, address.ToString(), port), null, join, new("Coordinator", Fp(host), network, true),
                    _ => [endpoint with { Scope = new(IPAddress.Loopback, 8, endpoint.Scope.InterfaceIndex) }], retry.Token));
            Console.WriteLine("PASS temporary listener rejects stranger and enrollment ALPN; authenticated saved route reopens and succeeds; cancellation closes the port");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }

        async Task<TcpClient> Connect()
        {
            var client = new TcpClient(new IPEndPoint(IPAddress.Loopback, 0));
            try { await client.ConnectAsync(address, port, ct); return client; }
            catch { client.Dispose(); throw; }
        }
    }

    private static async Task Reject(Task task)
    {
        try { await task; }
        catch (Exception error) when (error is AuthenticationException or InvalidDataException or EndOfStreamException) { return; }
        throw new InvalidOperationException("Untrusted or malformed exchange was accepted.");
    }

    private static async Task Expect<T>(Task task) where T : Exception
    {
        try { await task; }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
