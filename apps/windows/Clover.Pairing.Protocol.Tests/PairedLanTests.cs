using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Clover.Service.Pairing;

internal static class PairedLanTests
{
    internal static async Task RunAsync(Func<X509Certificate2> createIdentity)
    {
        foreach (var test in new Func<Task>[] { RecoverySendRequiresExactRoute, RecoveryAcceptsAndroidMarker })
            await test();
        var dir = Directory.CreateTempSubdirectory("clover-paired-lan-").FullName;
        string aPath = Path.Combine(dir, "a"), bPath = Path.Combine(dir, "b"), cPath = Path.Combine(dir, "c"), dPath = Path.Combine(dir, "d");
        using var a = Identity(aPath);
        using var b = Identity(bPath);
        using var c = Identity(cPath);
        using var d = Identity(dPath);
        var ap = PairedLanCodec.Pin(a);
        var bp = PairedLanCodec.Pin(b);
        var cp = PairedLanCodec.Pin(c);
        var dp = PairedLanCodec.Pin(d);
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = time.Token;
        try
        {
            var ag = new PairedLanStore(aPath);
            var bg = new PairedLanStore(bPath);
            var cg = new PairedLanStore(cPath);
            var dg = new PairedLanStore(dPath);
            var aPairing = State(aPath, a);
            var bPairing = State(bPath, b);
            var cPairing = State(cPath, c);
            var dPairing = State(dPath, d);
            await ForegroundChecksRetire(new PairedLanService(aPath, aPairing, () => throw new Exception("No TLS needed for the lifetime test")), ct);
            var addresses = new[] { IPAddress.Parse("192.168.10.20") };
            PairedLanStore.View A() => View(ag, aPairing, "A");
            PairedLanStore.View B() => View(bg, bPairing, "B");
            PairedLanStore.View C() => View(cg, cPairing, "C");
            PairedLanStore.View D() => View(dg, dPairing, "D");
            await Pair(a, b, "A", "B", aPairing, bPairing);
            await Pair(b, c, "B", "C", bPairing, cPairing);
            var forged = PairedLanCodec.Sign(d, 1, "Unrelated", addresses, [bp]);
            ag.Merge(A(), bp, [B().Statements[bp], forged], ct);
            Check(!A().Statements.ContainsKey(dp) && !A().Members.Contains(cp), "a single signed claim and unrelated input do not establish membership");
            await Exchange(b, c, cp, B, C, bg, cg);
            await Exchange(a, b, bp, A, B, ag, bg);
            await Exchange(c, b, bp, C, B, cg, bg);
            Check(A().Members.Contains(cp) && C().Members.Contains(ap), "two reciprocal remote edges are learned through ordinary direct pairing roots");
            await Exchange(a, c, cp, A, C, ag, cg);
            await Exchange(c, a, ap, C, A, cg, ag);
            await Exchange(a, d, cp, A, C, ag, cg, success: false);
            await Exchange(d, a, ap, D, A, dg, ag, success: false);
            await OldAlpnCannotConnect();
            await IntroducedAlpnWithoutApproval();
            Check(A().FirstHops[cp] == bp && C().FirstHops[ap] == bp, "The signed graph must identify its first direct hop");
            var equalPaths = new PairedLanStore(Path.Combine(dir, "equal-paths"));
            var equal = equalPaths.Refresh(a, "A", addresses, [dp, bp], ct);
            equal = equalPaths.Merge(equal, bp, [
                PairedLanCodec.Sign(b, 1, "Forwarded B", addresses, [cp]),
                PairedLanCodec.Sign(d, 1, "Forwarded D", addresses, [cp]),
                PairedLanCodec.Sign(c, 1, "C", addresses, [dp, bp])], ct);
            Check(equal.FirstHops[cp] == new[] { dp, bp }.Min(StringComparer.Ordinal), "Equal-length signed paths must pick the smallest first-hop pin");
            await IntroducedPairingTests.RunAsync(dir, a, b, c, d, C(), ct);
            var stale = B().Statements[bp];
            var cpOld = C().Statements[cp];
            bPairing.RemovePeerEnrollment(cp, ct);
            ag.Merge(A(), bp, [B().Statements[bp]], ct);
            Check(!A().Members.Contains(cp), "a newer removal invalidates the only path");
            ag = new(aPath);
            ag.Merge(A(), bp, [stale, cpOld], ct);
            Check(!A().Members.Contains(cp) && A().Statements[bp].Sequence > stale.Sequence, "restart and replay cannot undo removal");
            await Pair(a, d, "A", "D", aPairing, dPairing);
            await Pair(c, d, "C", "D", cPairing, dPairing);
            await Exchange(c, d, dp, C, D, cg, dg);
            await Exchange(a, d, dp, A, D, ag, dg);
            await Exchange(a, b, bp, A, B, ag, bg);
            Check(A().Members.Contains(cp), "removing one path does not remove a remaining independent path");
            Check(A().FirstHops[cp] == dp, "A withdrawn first hop no longer provides provenance");
            var signedLocal = A().Statements[ap];
            Check(A().Statements[ap].Packet.SequenceEqual(signedLocal.Packet), "unchanged local statements are reused byte for byte");
            aPairing.RemovePeerEnrollment(bp, ct);
            aPairing.RemovePeerEnrollment(dp, ct);
            Check(!A().Members.Contains(bp) && !A().Members.Contains(cp), "forwarded state cannot replace removed local roots");
            var vectors = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "paired-device-vectors.tsv"))
                .Select(line => line.Split('\t')).ToDictionary(parts => parts[0], parts => Convert.FromBase64String(parts[1]));
            var valid = new HashSet<string>(["initial", "sameBody", "conflict", "removed", "reverse"]);
            foreach (var (name, bytes) in vectors)
            {
                if (valid.Contains(name)) _ = PairedLanCodec.Decode(bytes);
                else Reject(() => PairedLanCodec.Decode(bytes), $"invalid shared vector {name}");
            }
            var initial = PairedLanCodec.Decode(vectors["initial"]);
            var same = PairedLanCodec.Decode(vectors["sameBody"]);
            var conflict = PairedLanCodec.Decode(vectors["conflict"]);
            aPairing.SavePeerEnrollment(new("Vector", initial.Pin), a, ct);
            ag.Merge(A(), initial.Pin, [initial], ct);
            ag.Merge(A(), initial.Pin, [same], ct);
            Reject(() => ag.Merge(A(), initial.Pin, [conflict], ct), "same-sequence conflicting body");
            Check(A().Statements[initial.Pin].Packet.SequenceEqual(initial.Packet), "conflicting merge leaves accepted bytes intact");
            File.Delete(Path.Combine(aPath, "paired-lan-statements.v1"));
            ag = new(aPath);
            Reject(() => A(), "missing previously initialized local sequence");
            Console.WriteLine("PASS ordinary mutual code enrollment, CLP1 vectors, signed graph, alternate paths, replay, wrong pin, old ALPN rejection, and two-way native TLS with intermediary offline");

            PairedLanStore.View View(PairedLanStore graph, PairingState state, string name) =>
                state.WithPairedLanRoots((identity, peers) => graph.Refresh(identity, name, addresses, peers.Select(peer => peer.Fingerprint), ct));

            async Task Pair(X509Certificate2 left, X509Certificate2 right, string leftName, string rightName, PairingState leftPairing, PairingState rightPairing)
            {
                using var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                using var outgoing = new TcpClient();
                var connect = outgoing.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
                using var incoming = await listener.AcceptTcpClientAsync(ct);
                await connect;
                var leftCode = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                var rightCode = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                var approved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var receive = PairingProtocol.ReceivePeerAsync(incoming, right, rightName, (challenge, token) =>
                {
                    rightCode.SetResult(challenge.Code);
                    return approved.Task.WaitAsync(token);
                }, peer => rightPairing.SavePeerEnrollment(peer, right, ct), ct);
                var request = PairingProtocol.RequestPeerAsync(outgoing, left, leftName, PairedLanCodec.Pin(right), (challenge, token) =>
                {
                    leftCode.SetResult(challenge.Code);
                    return approved.Task.WaitAsync(token);
                }, peer => leftPairing.SavePeerEnrollment(peer, left, ct), ct);
                var codes = await Task.WhenAll(leftCode.Task, rightCode.Task).WaitAsync(ct);
                Check(codes[0] == codes[1] && codes[0].Length == 6, "Both ordinary enrollment prompts must agree");
                approved.SetResult(true);
                await Task.WhenAll(receive, request);
            }

            async Task OldAlpnCannotConnect()
            {
                using var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                using var outgoing = new TcpClient();
                var connect = outgoing.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
                using var incoming = await listener.AcceptTcpClientAsync(ct);
                await connect;
                bool applied = false;
                var serve = PairedLanTls.ServeAsync(incoming, b, pin => pin == ap,
                    (_, _, _) => { applied = true; return B().Bundle(); }, () => { }, ct);
                using var old = new SslStream(outgoing.GetStream());
                try
                {
                    await old.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    {
                        TargetHost = "clover-lan-mesh", ClientCertificates = [a],
                        LocalCertificateSelectionCallback = (_, _, _, _, _) => a,
                        RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null && PairedLanCodec.Pin(cert) == bp,
                        ApplicationProtocols = [new("clover-lan-mesh/1"), new("clover-lan-mesh-join/1")],
                    }, ct);
                }
                catch (Exception error) when (error is AuthenticationException or IOException) { }
                try { await serve; throw new Exception("The retired mesh ALPN unexpectedly succeeded"); }
                catch (Exception error) when (error is AuthenticationException or IOException) { }
                Check(!applied, "The retired protocol must not reach merge");
            }

            async Task IntroducedAlpnWithoutApproval()
            {
                using var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                using var outgoing = new TcpClient();
                var connect = outgoing.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
                using var incoming = await listener.AcceptTcpClientAsync(ct);
                await connect;
                var serve = PairedLanTls.ServeAsync(incoming, c, pin => pin == ap,
                    (_, _, _) => throw new Exception("Introduced ALPN entered bundle exchange"), () => { }, ct);
                using var tls = new SslStream(outgoing.GetStream());
                SslApplicationProtocol introduced = new("clover-introduced-pair/1");
                try
                {
                    await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    {
                        TargetHost = "clover-paired-lan", ClientCertificates = [a],
                        LocalCertificateSelectionCallback = (_, _, _, _, _) => a,
                        RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null && PairedLanCodec.Pin(cert) == cp,
                        ApplicationProtocols = [introduced],
                    }, ct);
                    Check(tls.NegotiatedApplicationProtocol == introduced, "The shared listener must negotiate the introduced ALPN");
                    try { await serve; throw new Exception("Missing approval callback was accepted"); }
                    catch (AuthenticationException) { }
                }
                finally
                {
                    incoming.Dispose();
                    try { await serve; }
                    catch (Exception error) when (error is AuthenticationException or IOException) { }
                }
            }

            async Task Exchange(X509Certificate2 clientIdentity, X509Certificate2 serverIdentity, string target,
                Func<PairedLanStore.View> client, Func<PairedLanStore.View> server, PairedLanStore clientStore,
                PairedLanStore serverStore, bool success = true)
            {
                using var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                using var outgoing = new TcpClient();
                var connect = outgoing.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
                using var incoming = await listener.AcceptTcpClientAsync(ct);
                await connect;
                var serve = PairedLanTls.ServeAsync(incoming, serverIdentity, pin => server().Members.Contains(pin),
                    (pin, records, token) => serverStore.Merge(server(), pin, records, token).Bundle(), () => { }, ct);
                var fetch = PairedLanTls.FetchAsync(outgoing, clientIdentity, target, _ => client().Bundle(),
                    (pin, records, token) => clientStore.Merge(client(), pin, records, token), () => { }, ct);
                try { await Task.WhenAll(serve, fetch); Check(success, "wrong TLS leaf was accepted"); }
                catch (Exception error) when (!success && error is AuthenticationException or IOException or OperationCanceledException) { }
            }
        }
        finally { Directory.Delete(dir, recursive: true); }

        X509Certificate2 Identity(string path) => OperatingSystem.IsWindows() ? PairingIdentity.Open(path, true) : createIdentity();
        PairingState State(string path, X509Certificate2 cert) => new(path,
            create => OperatingSystem.IsWindows() ? PairingIdentity.Open(path, create) : new X509Certificate2(cert));
    }

    private static async Task ForegroundChecksRetire(PairedLanService service, CancellationToken ct)
    {
        var (binding, address) = RecoveryFixture();
        string pin = new('B', 64);
        var evidence = new PairedLanService.VerifiedPath(binding, address, Environment.TickCount64);
        PairedLanDevice learned = new(pin, "Learned PC", true);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        await service.RunForegroundAsync((_, _) => throw new Exception("Outbound sync ran without a Devices surface"), ct);
        service.SetDevicesAvailable(true);
        var old = service.RunForegroundAsync(async (checks, token) =>
        {
            checks.Verified[pin] = evidence;
            service.Publish([learned], checks);
            started.SetResult(token);
            await release.Task.WaitAsync(ct);
            checks.Verified[pin] = evidence; // Simulate a completion racing with window retirement.
            service.Publish([learned with { Name = "Updated PC" }], checks);
        }, ct);
        try
        {
            var retired = await started.Task.WaitAsync(ct);
            Check(service.Devices is [{ Verified: true }], "Active Devices must expose its current evidence");
            service.SetDevicesAvailable(false);
            Check(retired.IsCancellationRequested && !ct.IsCancellationRequested,
                "Closing Devices must cancel active outbound I/O without canceling the tray service");
            Check(service.Devices is [{ Verified: false }], "Retirement must drop displayed evidence but retain the learned row");
            await service.RunForegroundAsync((_, _) => throw new Exception("Sync ran while hidden"), ct);
            service.SetDevicesAvailable(true);
            await service.RunForegroundAsync(async (checks, token) =>
            {
                Check(!token.IsCancellationRequested && checks.Verified.IsEmpty, "Reopened Devices inherited old evidence");
                release.TrySetResult();
                await old.WaitAsync(ct);
                Check(checks.Verified.IsEmpty, "A completion from the old Devices surface restored its evidence");
                Check(service.Devices is [{ Name: "Updated PC", Verified: false }], "A retired publication rendered old verification after reopen");
            }, ct);
            Console.WriteLine("PASS paired LAN foreground cancels without the tray and drops old and late verification evidence");
        }
        finally { release.TrySetResult(); await old; service.SetDevicesAvailable(false); }
    }

    private static async Task RecoverySendRequiresExactRoute()
    {
        var (binding, target) = RecoveryFixture();
        using var socket = new UdpClient(new IPEndPoint(target, 0));
        int port = ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        int checks = 0;
        var result = await PairedLanService.ScanRecoveryAsync([binding], () => [binding], (scope, address) =>
        {
            Check(scope == binding.Scope && address.Equals(target), "Recovery must check the exact send scope and target");
            checks++;
            return false; // The bound interface still exists; its exact on-link route has gone away.
        }, (_, _, _) => false, _ => target, port, timeout.Token);
        Check(checks == 1 && result.Count == 0 && socket.Available == 0, "Paired LAN broadcast sent without a live exact route");
        Console.WriteLine("PASS paired LAN recovery skips UDP after losing the on-link route on an unchanged binding");
    }

    private static async Task RecoveryAcceptsAndroidMarker()
    {
        var (binding, target) = RecoveryFixture();
        using var socket = new UdpClient(new IPEndPoint(target, 0));
        int port = ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        string pin = new('B', 64);
        var scan = PairedLanService.ScanRecoveryAsync([binding], () => [binding], (_, _) => true,
            (scope, address, leaf) => scope == binding.Scope && address.Equals(target) && leaf == pin,
            _ => target, port, timeout.Token);
        var query = await socket.ReceiveAsync(timeout.Token);
        Check(PairingLanProtocol.TryReadCapabilityQuery(query.Buffer, out var nonce), "Expected a scoped v4 solicitation");
        await socket.SendAsync(PairingLanProtocol.CapabilityReply(nonce, "Clover paired LAN", pin, true), query.RemoteEndPoint, timeout.Token);
        Check(await scan is [{ Name: "Clover paired LAN", Fingerprint: var leaf }] && leaf == pin,
            "The paired LAN scanner must accept Android's paired-only capability");
        Console.WriteLine("PASS paired LAN scanner accepts a nonce-correlated Android paired-only hint");
    }

    private static (PairingEndpoint, IPAddress) RecoveryFixture()
    {
        int index = NetworkInterface.GetAllNetworkInterfaces().First(n => n.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            .GetIPProperties().GetIPv4Properties().Index;
        return (new(PairingMode.Lan, "fixture", "fixture", new(IPAddress.Parse("127.0.79.1"), 24, index)), IPAddress.Parse("127.0.79.2"));
    }

    private static void Check(bool passed, string reason) { if (!passed) throw new Exception(reason); }

    private static void Reject(Action act, string reason)
    {
        try { act(); }
        catch (InvalidDataException) { return; }
        throw new Exception($"Accepted {reason}");
    }
}
