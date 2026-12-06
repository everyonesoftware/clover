using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Clover.Service.Pairing;
using ZXing;
using ZXing.Common;
using ZXing.QrCode;

internal static partial class PeerQrTests
{
    private static async Task WireAsync(X509Certificate2 host, X509Certificate2 join,
        Func<CancellationToken, Task<(TcpClient, TcpClient)>> connect, IReadOnlyList<PeerQrEndpoint> endpoints)
    {
        string pin = host.GetCertHashString(HashAlgorithmName.SHA256);
        var now = DateTimeOffset.UtcNow;
        using var offered = PeerQrInvitation.Issue(pin, endpoints, now);
        using var scanned = Scan(offered);
        Check(endpoints.SequenceEqual(scanned.Endpoints) && scanned.Expiry == now.ToUnixTimeSeconds() + 120, "QR matrix changed the wire payload");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        await Probe(offered, new byte[32]);
        await Probe(offered, scanned.CopyProof(now), legacy: true);
        using var stale = PeerQrInvitation.Issue(pin, endpoints, now.AddMinutes(-3));
        await Probe(stale, stale.CopyProof(now.AddMinutes(-3)));

        // Two accepted TCP sessions share one offer. Keep both live until both have tried the proof.
        var (serverA, a) = await connect(ct);
        var (serverB, b) = await connect(ct);
        using (serverA) using (serverB) using (a) using (b)
        using (var tlsA = new SslStream(a.GetStream())) using (var tlsB = new SslStream(b.GetStream()))
        {
            var exchanges = new[] { ReceiveAndClose(serverA, offered), ReceiveAndClose(serverB, offered) };
            await Task.WhenAll(Login(tlsA), Login(tlsB));
            byte[] proof = scanned.CopyProof(now);
            try
            {
                await Task.WhenAll(Send(tlsA, proof), Send(tlsB, proof));
                var replies = await Task.WhenAll(Accepted(tlsA), Accepted(tlsB));
                Check(replies.Count(value => value) == 1, "Proof must advance on exactly one listener");
            }
            finally { CryptographicOperations.ZeroMemory(proof); }
            a.Dispose(); b.Dispose();
            await Task.WhenAll(exchanges.Select(Rejected));
        }
        await FallbackAsync(host, join, stall: false, mismatch: false, ct);
        await FallbackAsync(host, join, stall: true, mismatch: false, ct);
        await FallbackAsync(host, join, stall: false, mismatch: true, ct);
        Console.WriteLine("PASS peer QR mTLS, invalid/no-downgrade proofs, one-use across connections, matching approvals and Done, real TCP refusal/TLS stall fallback, terminal pin mismatch");
        await PublishedSocketAsync(host, ct);

        async Task ReceiveAndClose(TcpClient socket, PeerQrInvitation invite)
        {
            using (socket) await PairingProtocol.ExchangePeerQrAsync(socket, host, "Receiver", true, invite,
                (_, _) => throw new Exception("Unexpected prompt"), _ => throw new Exception("Unexpected save"), ct);
        }
        async Task Probe(PeerQrInvitation invite, byte[] proof, bool legacy = false)
        {
            var (server, client) = await connect(ct);
            using (client) using (var tls = new SslStream(client.GetStream()))
            {
                var receive = ReceiveAndClose(server, invite);
                if (legacy) await Rejected(Login(tls, "storage-pairing-qr/2"));
                else
                {
                    await Login(tls);
                    await Send(tls, proof);
                    Check(!await Accepted(tls), "Incorrect proof advanced to peer hello");
                }
                client.Dispose();
                await Rejected(receive);
            }
            CryptographicOperations.ZeroMemory(proof);
        }
        async Task Login(SslStream tls, string alpn = "storage-peer-qr/1")
        {
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "storage-pairing", ClientCertificates = [join], LocalCertificateSelectionCallback = (_, _, _, _, _) => join,
                RemoteCertificateValidationCallback = (_, leaf, _, _) => leaf?.GetCertHashString(HashAlgorithmName.SHA256) == pin,
                ApplicationProtocols = [new(alpn)], AllowTlsResume = false, AllowRenegotiation = false,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            }, ct);
            if (!tls.IsMutuallyAuthenticated || tls.NegotiatedApplicationProtocol != new SslApplicationProtocol("storage-peer-qr/1"))
                throw new AuthenticationException("Unexpected TLS negotiation");
        }
        Task Send(SslStream tls, byte[] proof) => tls.WriteAsync((byte[])[11, 32, ..proof], ct).AsTask();
        async Task<bool> Accepted(SslStream tls)
        {
            var bytes = new byte[2];
            try { await tls.ReadExactlyAsync(bytes, ct); }
            catch (IOException) { return false; }
            Check(bytes.SequenceEqual(new byte[] { 12, 0 }), "Expected empty type-12 acknowledgment first");
            return true;
        }
    }

    private static async Task PublishedSocketAsync(X509Certificate2 host, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return;
        Check(WindowsPairingIngress.UsesBestIPv4Interface(System.Net.NetworkInformation.NetworkInterface.LoopbackInterfaceIndex,
            IPAddress.Loopback), "Windows IPv4 best-interface readback did not identify loopback");
        var candidates = new[] { PairingMode.Lan, PairingMode.Tailscale }.SelectMany(PairingNetwork.Current)
            .Where(endpoint => WindowsPairingIngress.IsIsolated(endpoint.Scope.InterfaceIndex)).ToArray();
        if (candidates.Length == 0) { Console.WriteLine("SKIP native QR exact-address bind: no eligible isolated adapters"); return; }
        using var reservation = new TcpListener(candidates[0].Scope.Address, 0);
        reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        var rendered = new TaskCompletionSource<BitMatrix>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var showing = PeerQrSession.ShowAsync(host, "Fixture", new HashSet<string>(),
            mode => candidates.Where(endpoint => endpoint.Mode == mode).ToArray(),
            endpoint => WindowsPairingIngress.IsIsolated(endpoint.Scope.InterfaceIndex), WindowsPairingIngress.HasTailRoute,
            matrix => { if (matrix is not null) rendered.SetResult(matrix); },
            (_, _) => throw new Exception("Unexpected prompt"), (_, _) => throw new Exception("Unexpected save"),
            (_, _, _, _, _, _, _, _) => throw new Exception("Unexpected routes"), cancel.Token, port);
        using var scanned = Decode(await rendered.Task.WaitAsync(ct));
        Check(scanned.Endpoints.All(e => e.Port == port) && scanned.Endpoints.Count == Math.Min(candidates.Length, 8),
            "Eligible native scoped sockets were not advertised");
        await cancel.CancelAsync();
        try { await showing; throw new Exception("QR offer completed rather than cancelling"); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        foreach (var endpoint in candidates.Where(c => scanned.Endpoints.Any(e => e.Address.Equals(c.Scope.Address))))
            using (PairingDiscovery.ListenManual(endpoint, port)) { }
        Console.WriteLine("PASS Windows IP Helper readback and real advertised exact-address QR socket bind/cancel/rebind");
    }

    private static async Task FallbackAsync(X509Certificate2 host, X509Certificate2 join, bool stall, bool mismatch, CancellationToken ct)
    {
        using var lan = new TcpListener(IPAddress.Loopback, 0);
        using var tail = new TcpListener(IPAddress.Loopback, 0);
        lan.Start(); tail.Start();
        using var offer = PeerQrInvitation.Issue(host.GetCertHashString(HashAlgorithmName.SHA256),
            [new(PairingMode.Lan, IPAddress.Parse("192.168.1.10"), ((IPEndPoint)lan.LocalEndpoint).Port),
             new(PairingMode.Tailscale, IPAddress.Parse("100.64.1.2"), ((IPEndPoint)tail.LocalEndpoint).Port)], DateTimeOffset.UtcNow);
        using var scan = Scan(offer);
        if (!stall && !mismatch) lan.Stop(); // real refusal, not a thrown fixture exception
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var codes = new System.Collections.Concurrent.ConcurrentQueue<string>();
        int saves = 0, connects = 0, dones = 0;
        Task<bool> Confirm(PairingChallenge challenge, CancellationToken token) { codes.Enqueue(challenge.Code); return Task.FromResult(true); }
        var server = Serve();
        var watch = Stopwatch.StartNew();
        var client = PeerQrSession.ScanAsync(join, "Initiator", scan,
            remote => new(remote.Mode, "fixture", "fixture", new(IPAddress.Loopback, 24, 1)), (_, _) => true,
            Confirm, (_, _) => { Interlocked.Increment(ref saves); return Guid.NewGuid(); },
            (_, endpoint, stream, receiver, peer, _, _, token) =>
            {
                Check(endpoint.Mode == PairingMode.Tailscale, "Did not retain actual enrollment transport");
                return RouteWire(stream, receiver, peer, token);
            }, ct, async (_, remote, token) =>
            {
                Interlocked.Increment(ref connects);
                if (stall && remote.Mode == PairingMode.Tailscale)
                    Check(watch.Elapsed < TimeSpan.FromSeconds(2.5), "Stalled LAN blocked Tailscale");
                var socket = new TcpClient();
                try { await socket.ConnectAsync(IPAddress.Loopback, remote.Port, token); return socket; }
                catch { socket.Dispose(); throw; }
            });
        try
        {
            if (mismatch)
            {
                await Rejected(client);
                Check(connects == 1 && saves == 0 && codes.IsEmpty && !tail.Pending(), "Wrong pin did not stop fallback");
            }
            else
            {
                await Task.WhenAll(client, server);
                Check(connects == 2 && saves == 2 && dones == 2 && codes.Count == 2 && codes.Distinct().Count() == 1,
                    "Fallback did not complete matched-code approval and route Done");
            }
        }
        finally
        {
            await stop.CancelAsync();
            if (mismatch)
            {
                try { await Rejected(server); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested && !ct.IsCancellationRequested) { }
            }
        }

        async Task Serve()
        {
            using var blocked = stall ? await lan.AcceptTcpClientAsync(stop.Token) : null;
            using var socket = await (mismatch ? lan : tail).AcceptTcpClientAsync(stop.Token);
            await PairingProtocol.ExchangePeerQrAsync(socket, mismatch ? join : host, "Receiver", true, offer, Confirm,
                _ => Interlocked.Increment(ref saves), stop.Token, RouteWire);
        }
        async Task RouteWire(Stream stream, bool receiver, PairingPeer _, CancellationToken token)
        {
            if (receiver)
            {
                await stream.WriteAsync(new byte[] { 0x4C, 192, 168, 3, 1 }, token);
                var hint = new byte[5];
                await stream.ReadExactlyAsync(hint, token);
                Check(hint.SequenceEqual(new byte[] { 0x4C, 0, 0, 0, 0 }), "Invalid initiator LAN hint");
            }
            else Check((await AutomaticRouteSetup.ExchangePeerLanHintsAsync(stream, null, token))?.ToString() == "192.168.3.1", "Invalid receiver LAN hint");
            Check(await AutomaticRouteSetup.ExchangePeerHintsAsync(stream, null, token) is null, "Unexpected Tailscale hint");
            await AutomaticRouteSetup.ExchangeAsync(stream, receiver, [], (_, _) => throw new Exception("Unexpected route"), token);
            Interlocked.Increment(ref dones);
        }
    }

    private static PeerQrInvitation Scan(PeerQrInvitation offer) => Decode(offer.Render());

    private static PeerQrInvitation Decode(BitMatrix modules)
    {
        var pixels = new byte[modules.Width * modules.Height];
        for (int y = 0; y < modules.Height; y++)
        for (int x = 0; x < modules.Width; x++)
            pixels[y * modules.Width + x] = modules[x, y] ? (byte)0 : (byte)255;
        var image = new BinaryBitmap(new HybridBinarizer(new RGBLuminanceSource(pixels, modules.Width, modules.Height,
            RGBLuminanceSource.BitmapFormat.Gray8)));
        return PeerQrInvitation.Parse(new QRCodeReader().decode(image,
            new Dictionary<DecodeHintType, object> { [DecodeHintType.PURE_BARCODE] = true }).Text, DateTimeOffset.UtcNow);
    }
    private static async Task Rejected(Task task)
    {
        try { await task; }
        catch (Exception error) when (error is AuthenticationException or IOException or SocketException) { return; }
        throw new Exception("Expected QR connection to be rejected");
    }
}
