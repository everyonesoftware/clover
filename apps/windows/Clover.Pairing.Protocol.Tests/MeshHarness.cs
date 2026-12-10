using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Clover.Service.Pairing;

internal static partial class MeshHarness
{
    internal static async Task RunAsync()
    {
        Vectors();
        var root = Path.Combine(Environment.GetEnvironmentVariable("TMPDIR") ?? Path.GetTempPath(), "clover-mesh-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var a = new Device(root, "A", "192.168.3.11");
            using var b = new Device(root, "B", "192.168.3.12");
            using var c = new Device(root, "Pixel 🌱", "192.168.3.13");
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            var ct = budget.Token;
            if (OperatingSystem.IsWindows()) Check(new[] { a, b, c }.All(d => File.Exists(Path.Combine(d.Path, "identity.dpapi"))));
            b.Mesh.Create(b.Binding, b.Name, ct);
            var bStart = b.Read();
            Check(b.Read().Revision == 1 && b.Read().Find(b.Pin)?.Address.Equals(b.Address) == true);
            await PairAsync(a, b, ct);
            b.SaveRoute(a, PairingMode.Tailscale, "100.99.12.8", ct);
            Check(b.Mesh.Candidates(ct).Count == 0);
            b.SaveRoute(a, PairingMode.Lan, "192.168.3.25", ct);
            b.Pairing.WithPeerEnrollment(a.Pin, (cert, id) =>
            {
                b.Pairing.PublishPeerOverview(a.Pin, cert, id!.Value,
                    new(PairingMode.Lan, a.Address.ToString(), DeviceOverviewWire.Port) { OverviewOnly = true }, ct, () => { });
                return true;
            });
            Check(b.Pairing.ListPeerRoutes(a.Pin).Count == 2);
            Check(b.Read().Revision == 1); // Pairing and saved evidence alone do not admit.
            var approval = b.Mesh.Candidates(ct).Single();
            Check(approval.Address.Equals(a.Address));
            b.PathLive = false;
            Reject<IOException>(() => b.Mesh.Admit(approval, ct));
            b.PathLive = true;
            Check(b.Read().Revision == 1);
            b.Mesh.Admit(approval, ct);
            await BootstrapWireAsync(a, b, ct);
            var offerA = LanMeshCodec.Import(b.Mesh.Export(a.Pin));
            Check(offerA.Revision == 2 && offerA.Find(a.Pin) is not null);
            Reject<IOException>(() => b.Mesh.Admit(approval, ct));

            using var bTcp = Listen();
            await RejectAsync(() => c.Mesh.JoinAsync(LanMeshCodec.Export(offerA), ct));
            Check(c.Store.Read(c.Identity) is null);
            await JoinDiagnosticAsync(() => c.Mesh.JoinAsync("fixture-private-input", ct), "Invalid invitation");
            await JoinDiagnosticAsync(() => c.Mesh.JoinAsync(LanMeshCodec.Export(offerA), ct), "This device is not admitted");
            await JoinDiagnosticAsync(() => a.Mesh.JoinCoreAsync(LanMeshCodec.Export(offerA),
                (_, _, _) => throw new System.Security.Authentication.AuthenticationException("fixture-private-input"), ct), "TLS authentication failed");
            a.PathLive = false;
            await JoinDiagnosticAsync(() => a.Mesh.JoinAsync(LanMeshCodec.Export(offerA), ct), "Scoped LAN route unavailable");
            a.PathLive = true;
            await JoinDiagnosticAsync(() => a.Mesh.JoinCoreAsync(LanMeshCodec.Export(offerA),
                (_, _, _) => throw new SocketException((int)SocketError.ConnectionRefused), ct), "Could not connect");
            await JoinDiagnosticAsync(() => a.Mesh.JoinCoreAsync(LanMeshCodec.Export(offerA), (_, _, _) => Task.FromResult((bStart,
                (Action)(() => { }))), ct), "Roster rejected");
            await JoinLoopbackAsync(a, b, bTcp, offerA, ct);
            await PairAsync(c, b, ct);
            b.SaveRoute(c, PairingMode.Lan, c.Address.ToString(), ct);
            b.Mesh.Admit(b.Mesh.Candidates(ct).Single(), ct);
            var offerC = LanMeshCodec.Import(b.Mesh.Export(c.Pin));
            Check(offerC.Revision == 3 && offerC.Find(a.Pin) is not null);
            var unpaired = new WindowsLanMesh(c.Path, new PairingState(Path.Combine(c.Path, "no-trust"), c.Open), c.Open);
            await JoinDiagnosticAsync(() => unpaired.JoinAsync(LanMeshCodec.Export(offerC), ct), "Administrator pairing missing");
            await JoinLoopbackAsync(c, b, bTcp, offerC, ct);
            var fromAdmin = await CheckAsync(a, b, bTcp, a.Read(), ct);
            a.Store.Accept(a.Identity, b.Pin, fromAdmin, false, () => { }, ct);
            var restartedA = new LanMeshStore(a.Path);
            Check(restartedA.Read(a.Identity)?.Roster.Find(c.Pin)?.Name == c.Name);
            Reject<AuthenticationException>(() => restartedA.Read(c.Identity));
            Reject<AuthenticationException>(() => a.Store.Accept(a.Identity, b.Pin, offerA, false, () => { }, ct));
            Check(a.Pairing.ListPeerEnrollments().All(p => p.Fingerprint != c.Pin) && c.Pairing.ListPeerEnrollments().All(p => p.Fingerprint != a.Pin));
            bTcp.Stop();
            using var aTcp = Listen();
            using var cTcp = Listen();
            await RetryPreviouslyVerifiedAsync(a, b, c, cTcp, ct);
            foreach (var (client, server, listener) in new[] { (a, c, cTcp), (c, a, aTcp) })
            {
                var packet = await CheckAsync(client, server, listener, client.Read(), ct);
                Check(client.Store.Accept(client.Identity, server.Pin, packet, false, () => { }, ct).Revision == 3);
            }
            using var unrelated = NewIdentity();
            var denied = LanMeshCodec.Sign(b.Identity, offerC.Network, 4, offerC.Members.Append(new(LanMeshCodec.Pin(unrelated), "Denied", a.Address)));
            var wrong = ServeOneAsync(c, cTcp, ct);
            using (var socket = new TcpClient())
            {
                await socket.ConnectAsync(IPAddress.Loopback, Port(cTcp), ct);
                await RejectAsync(async () => { _ = await LanMeshProtocol.FetchAsync(socket, unrelated, denied, c.Pin, () => { }, ct); });
            }
            await RejectAsync(() => wrong);
            Check(c.Read().Revision == 3);
            Console.WriteLine($"PASS three disposable {(OperatingSystem.IsWindows() ? "DPAPI/Schannel" : "portable TLS")} principals, A↔C after B stopped");
            await StaleCheckAfterRejoinAsync(a, b, offerA, offerC, ct);
            await RemovalAndResetAsync(a, b, c, offerC, ct);
            await ReopenDuringResetAsync(b, ct);
            await PairedJoinLifecycleAsync(root, ct);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task BootstrapWireAsync(Device client, Device admin, CancellationToken ct)
    {
        using var listener = Listen();
        var fixture = new WindowsLanMesh(admin.Path, admin.Pairing, admin.Open,
            new(() => [admin.Binding], _ => true, (_, _) => true, (_, _) => true, Loopback:
                new(() => throw new NotSupportedException(), (_, _) => throw new NotSupportedException(), _ => client.Address)));
        var server = AcceptAsync();
        try
        {
            using var socket = new TcpClient(AddressFamily.InterNetwork);
            await socket.ConnectAsync(IPAddress.Loopback, Port(listener), ct);
            using var tls = new SslStream(socket.GetStream());
            var joinAlpn = new SslApplicationProtocol("clover-lan-mesh-join/1");
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "clover-lan-mesh", ClientCertificates = [client.Identity],
                LocalCertificateSelectionCallback = (_, _, _, _, _) => client.Identity,
                RemoteCertificateValidationCallback = (_, leaf, _, _) => leaf is not null && LanMeshCodec.Pin(leaf) == admin.Pin,
                ApplicationProtocols = [joinAlpn], AllowTlsResume = false, AllowRenegotiation = false,
            }, ct);
            Check(tls.NegotiatedApplicationProtocol == joinAlpn && tls.IsMutuallyAuthenticated,
                "Paired join must use its own mutually authenticated ALPN on the regular listener.");
            await tls.WriteAsync(new byte[4], ct);
            var frame = new byte[4 + admin.Read().Packet.Length];
            await tls.ReadExactlyAsync(frame, ct);
            Check(System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(frame) == frame.Length - 4 &&
                frame.AsSpan(4).SequenceEqual(admin.Read().Packet.Span));
        }
        finally { await server; }

        async Task AcceptAsync()
        {
            using var accepted = await listener.AcceptTcpClientAsync(ct);
            await fixture.ServeSocketAsync(accepted, admin.Binding, client.Address, adminOnly: true, ct);
        }
    }

    private static async Task ReopenDuringResetAsync(Device admin, CancellationToken ct)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int held = 0;
        var mesh = new WindowsLanMesh(admin.Path, admin.Pairing, allowCreate =>
        {
            if (Interlocked.Exchange(ref held, 1) == 0)
            {
                entered.SetResult();
                release.Task.WaitAsync(ct).GetAwaiter().GetResult();
            }
            return admin.Open(allowCreate);
        }, new(() => [admin.Binding], _ => false, (_, _) => true, (_, _) => true));
        // Seed the real store; block only the first identity open, at reset before deletion.
        admin.Store.Create(admin.Identity, LanMeshCodec.Create(admin.Identity, admin.Name, admin.Address),
            new(admin.Binding.AdapterId, admin.Binding.Scope.PrefixLength), () => { }, ct);
        var resetting = mesh.ResetLocalAsync(true, ct, 0);
        Task? pendingReset;
        try
        {
            await entered.Task.WaitAsync(ct);
            Check(admin.Store.Read(admin.Identity) is not null, "Reset fixture must still have the old roster on disk.");
            await using var reopened = mesh.OpenForeground(out pendingReset);
            Check(reopened is null && pendingReset is { IsCompleted: false },
                "Reopened Devices started a foreground while the old mesh was still pending deletion.");
        }
        finally
        {
            release.TrySetResult();
            await resetting;
        }
        await pendingReset!.WaitAsync(ct);
        await using var resumed = mesh.OpenForeground(out var stillPending);
        Check(resumed is not null && stillPending is null && resumed.Read() is { Roster: null, Listening: false },
            "Reopened Devices did not see the cleared mesh.");
        Console.WriteLine("PASS reopened Devices cannot start mesh foreground before local reset settles");
    }

    private static async Task JoinDiagnosticAsync(Func<Task> join, string prefix)
    {
        try { await join(); }
        catch (Exception error) when (WindowsLanMesh.Expected(error))
        {
            Check(error.Message.StartsWith(prefix, StringComparison.Ordinal) &&
                !error.Message.Contains("fixture-private-input", StringComparison.Ordinal) &&
                !error.Message.Contains("firewall", StringComparison.OrdinalIgnoreCase), $"Missing safe join diagnostic: {prefix}.");
            return;
        }
        throw new Exception($"Expected join diagnostic: {prefix}.");
    }

    private static async Task StaleCheckAfterRejoinAsync(Device a, Device b, LanMeshRoster old, LanMeshRoster current, CancellationToken ct)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mesh = new WindowsLanMesh(a.Path, a.Pairing, a.Open, new(() => [a.Binding], _ => false, (_, _) => true,
            (_, _) => true, async (_, _, _, _) =>
            {
                entered.SetResult();
                await release.Task.WaitAsync(ct);
                return LanMeshCodec.Sign(b.Identity, current.Network, 4, current.Members);
            }));
        // Bypass foreground retirement here to exercise the store's independent epoch fence.
        await using var foreground = new WindowsLanMesh.Foreground(mesh, watchNetwork: false, runPoll: false);
        var checking = foreground.CheckAsync(b.Pin, ct);
        try
        {
            await entered.Task.WaitAsync(ct);
            // Same network ID and exact snapshot bytes: neither ID nor revision is an incarnation fence.
            await mesh.ResetLocalAsync(false, ct, foreground.Read().Epoch);
            await mesh.JoinCoreAsync(LanMeshCodec.Export(old), (_, _, _) => Task.FromResult((current, (Action)(() => { }))), ct);
        }
        finally { release.TrySetResult(); }
        await RejectAsync(() => checking);
        Check(a.Read().Revision == 3, "Retired foreground overwrote the same-ID rejoin.");
        Console.WriteLine("PASS in-flight foreground rejected after same-ID rejoin");
    }

    private static async Task RemovalAndResetAsync(Device a, Device b, Device c, LanMeshRoster offer, CancellationToken ct)
    {
        Reject<IOException>(() => a.Mesh.Remove(c.Pin, ct, 2));
        Reject<IOException>(() => b.Mesh.Remove(b.Pin, ct, 1));
        b.Mesh.Remove(c.Pin, ct, 1);
        Check(b.Read().Revision == 4 && b.Read().Find(c.Pin) is null, "Admin did not publish a signed removal revision.");
        using var listener = Listen();
        var received = await CheckAsync(a, b, listener, a.Read(), ct);
        a.Store.Accept(a.Identity, b.Pin, received, false, () => { }, ct);
        var restarted = new LanMeshStore(a.Path).Read(a.Identity)?.Roster;
        Check(restarted?.Revision == 4 && restarted.Find(c.Pin) is null);
        await RejectAsync(async () => { _ = await CheckAsync(c, b, listener, offer, ct); });
        using var remaining = Listen();
        await RejectAsync(async () => { _ = await CheckAsync(c, a, remaining, offer, ct); });

        c.SaveRoute(b, PairingMode.Lan, b.Address.ToString(), ct);
        var peers = c.Pairing.ListPeerEnrollments().Select(p => p.Fingerprint).ToArray();
        var routes = c.Pairing.ListPeerRoutes(b.Pin).ToArray();
        await RejectAsync<IOException>(() => c.Mesh.ResetLocalAsync(true, ct, 1));
        Check(c.Read().Revision == 3, "A member cannot use the administrator reset.");
        await c.Mesh.ResetLocalAsync(false, ct, 1);
        Check(new LanMeshStore(c.Path).Read(c.Identity) is null, "Local leave did not remove durable mesh state.");
        await RejectAsync(() => JoinLoopbackAsync(c, b, listener, offer, ct));
        Check(new LanMeshStore(c.Path).Read(c.Identity) is null && c.Pairing.ListPeerEnrollments().Select(p => p.Fingerprint).SequenceEqual(peers));
        using var identity = c.Open(false);
        Check(c.Pairing.ListPeerRoutes(b.Pin).SequenceEqual(routes) && LanMeshCodec.Pin(identity) == c.Pin);

        await RejectAsync<IOException>(() => b.Mesh.ResetLocalAsync(false, ct, 1));
        Check(b.Read().Revision == 4, "The administrator cannot use member leave.");
        await b.Mesh.ResetLocalAsync(true, ct, 1);
        Check(new LanMeshStore(b.Path).Read(b.Identity) is null && b.Pairing.ListPeerEnrollments().Count == 2 &&
            b.Pairing.ListPeerRoutes(a.Pin).Count == 2 && b.Pairing.ListPeerRoutes(c.Pin).Count == 1);
        Console.WriteLine("PASS signed removal propagation and restart, removed-pin TLS denial, stale invite denial, mesh-only leave/reset");
    }

    private static async Task RetryPreviouslyVerifiedAsync(Device a, Device b, Device c, TcpListener cTcp, CancellationToken ct)
    {
        var attempts = new List<string>();
        bool cOnline = true;
        var mesh = new WindowsLanMesh(a.Path, a.Pairing, a.Open, new(() => a.PathLive ? [a.Binding] : [],
            _ => false, (_, _) => true, (_, _) => true, async (identity, roster, target, token) =>
            {
                Check(LanMeshCodec.Pin(identity) == a.Pin);
                attempts.Add(target.Pin);
                if (target.Pin != c.Pin || !cOnline) throw new IOException("Fixture peer is offline.");
                return await CheckAsync(a, c, cTcp, roster, token);
            }));
        await using (var foreground = new WindowsLanMesh.Foreground(mesh, watchNetwork: false, runPoll: false))
        {
            await foreground.PollOnceAsync();
            await foreground.PollOnceAsync();
            Check(attempts.SequenceEqual(new[] { b.Pin, b.Pin }) && foreground.Read().Verified.Count == 0);

            await foreground.CheckAsync(c.Pin, ct);
            Check(foreground.Read().Verified.SetEquals([c.Pin]));
            cOnline = false;
            await foreground.PollOnceAsync();
            await foreground.PollOnceAsync();
            Check(attempts.Skip(3).Contains(c.Pin) && foreground.Read().Verified.Count == 0);

            cOnline = true;
            await foreground.PollOnceAsync();
            await foreground.PollOnceAsync();
            Check(foreground.Read().Verified.SetEquals([c.Pin]), "Foreground poll did not reverify C after a failed check.");

            a.PathLive = false;
            Check(foreground.Read().Verified.Count == 0);
            a.PathLive = true;
            await foreground.PollOnceAsync();
            await foreground.PollOnceAsync();
            Check(foreground.Read().Verified.SetEquals([c.Pin]), "Foreground poll did not reverify C after scope loss.");
        }

        attempts.Clear();
        await using var reopened = new WindowsLanMesh.Foreground(mesh, watchNetwork: false, runPoll: false);
        await reopened.PollOnceAsync();
        await reopened.PollOnceAsync();
        Check(attempts.SequenceEqual(new[] { b.Pin, b.Pin }) && reopened.Read().Verified.Count == 0);
        Console.WriteLine("PASS foreground mesh retries after check failure and scope loss; first check remains manual");
    }

    private static void Vectors()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "lan-mesh-vectors.tsv");
        var accepted = new Dictionary<string, LanMeshRoster>();
        int rejected = 0;
        foreach (var row in File.ReadLines(file))
        {
            var fields = row.Split('\t');
            Check(fields.Length == 2);
            var bytes = Convert.FromBase64String(fields[1]);
            if (fields[0] is "v2" or "v3" or "differentNetwork" or "conflictingRevision") accepted.Add(fields[0], LanMeshCodec.Decode(bytes));
            else { Reject<InvalidDataException>(() => LanMeshCodec.Decode(bytes)); rejected++; }
        }
        var v2 = accepted["v2"];
        var v3 = accepted["v3"];
        Check(v2.Revision == 2 && v3.Revision == 3 && v2.Members.Count == 2 && v3.Members.Count == 3 && v3.Members.Any(m => m.Name == "Pixel 🌱"));
        var peer = v2.Members.Single(m => m.Pin != v2.AdminPin).Pin;
        LanMeshProtocol.ValidateAgainst(v3, v2, v2.AdminPin, peer, allowStale: true);
        foreach (var invalid in new[] { accepted["differentNetwork"], accepted["conflictingRevision"] })
            Reject<AuthenticationException>(() => LanMeshProtocol.ValidateAgainst(v3, invalid, v2.AdminPin, peer, allowStale: true));
        var invitation = LanMeshCodec.Export(v3);
        Check(LanMeshCodec.Import(invitation).Packet.Span.SequenceEqual(v3.Packet.Span));
        Reject<InvalidDataException>(() => LanMeshCodec.Import(invitation + "\n"));
        Reject<InvalidDataException>(() => LanMeshCodec.Import(invitation.Insert(LanMeshCodec.InvitationPrefix.Length + 2, " ")));
        Check(accepted.Count == 4 && rejected > 0);
        Console.WriteLine($"PASS shared signed mesh vectors ({accepted.Count} codec-valid, {rejected} rejected)");
    }

    private static async Task PairAsync(Device a, Device b, CancellationToken ct)
    {
        using var listener = Listen();
        using var initiator = new TcpClient();
        await initiator.ConnectAsync(IPAddress.Loopback, Port(listener), ct);
        using var receiver = await listener.AcceptTcpClientAsync(ct);
        var aCode = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bCode = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var approval = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ask = PairingProtocol.RequestPeerAsync(initiator, a.Identity, a.Name, b.Pin, (challenge, token) =>
        {
            aCode.TrySetResult(challenge.Code);
            return approval.Task.WaitAsync(token);
        }, peer => a.Pairing.SavePeerEnrollment(peer, a.Identity, ct), ct);
        var answer = PairingProtocol.ReceivePeerAsync(receiver, b.Identity, b.Name, (challenge, token) =>
        {
            bCode.TrySetResult(challenge.Code);
            return approval.Task.WaitAsync(token);
        }, peer => b.Pairing.SavePeerEnrollment(peer, b.Identity, ct), ct);
        Check(await aCode.Task.WaitAsync(ct) == await bCode.Task.WaitAsync(ct));
        approval.SetResult(true);
        await Task.WhenAll(ask, answer).WaitAsync(ct);
    }
    private static async Task JoinLoopbackAsync(Device client, Device admin, TcpListener listener, LanMeshRoster offer, CancellationToken ct)
    {
        await client.Mesh.JoinCoreAsync(LanMeshCodec.Export(offer), async (identity, outgoing, token) =>
        {
            Check(LanMeshCodec.Pin(identity) == client.Pin);
            return (await CheckAsync(client, admin, listener, outgoing, token), () => token.ThrowIfCancellationRequested());
        }, ct);
    }
    internal static TcpListener Listen()
    {
        var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return socket;
    }
    internal static int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;
    internal static X509Certificate2 NewIdentity()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Disposable Clover mesh fixture", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), (string?)null, ImportFlags | X509KeyStorageFlags.Exportable);
    }
    internal static X509KeyStorageFlags ImportFlags => OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet;
    private static async Task ServeOneAsync(Device device, TcpListener listener, CancellationToken ct)
    {
        using var accepted = await listener.AcceptTcpClientAsync(ct);
        using var identity = device.Open(false);
        await LanMeshProtocol.ServeAsync(accepted, identity, pin => device.Read().Find(pin) is not null,
            (pin, packet, write, token) => device.Store.Reply(identity, pin, packet, write, () => { }, token), () => { }, ct);
    }
    private static async Task<LanMeshRoster> CheckAsync(Device client, Device server, TcpListener listener, LanMeshRoster packet, CancellationToken ct)
    {
        var receiving = ServeOneAsync(server, listener, ct);
        using var socket = new TcpClient(AddressFamily.InterNetwork);
        await socket.ConnectAsync(IPAddress.Loopback, Port(listener), ct);
        LanMeshRoster reply;
        try { reply = await LanMeshProtocol.FetchAsync(socket, client.Identity, packet, server.Pin, () => { }, ct); }
        finally { await receiving; }
        return reply;
    }
    private sealed class Device : IDisposable
    {
        internal string Path { get; }
        internal string Name { get; }
        internal IPAddress Address { get; }
        internal string Pin => LanMeshCodec.Pin(Identity);
        internal X509Certificate2 Identity { get; }
        internal LanMeshStore Store { get; }
        internal PairingState Pairing { get; }
        internal PairingEndpoint Binding { get; }
        internal WindowsLanMesh Mesh { get; }
        internal bool PathLive { get; set; } = true;
        internal Device(string root, string name, string address)
        {
            Path = System.IO.Path.Combine(root, address);
            Name = name;
            Address = IPAddress.Parse(address);
            Identity = OperatingSystem.IsWindows() ? PairingIdentity.Open(Path, true) : NewIdentity();
            Store = new(Path);
            Pairing = new(Path, Open);
            Binding = new(PairingMode.Lan, "fixture-lan", "fixture-lan", new(Address, 24, 1));
            Mesh = new(Path, Pairing, Open, new(() => PathLive ? [Binding] : [], _ => true, (_, _) => true, (_, _) => true));
        }
        internal X509Certificate2 Open(bool create) => OperatingSystem.IsWindows() ? PairingIdentity.Open(Path, create) :
            X509CertificateLoader.LoadPkcs12(Identity.Export(X509ContentType.Pfx), (string?)null, ImportFlags);
        internal LanMeshRoster Read() => Store.Read(Identity)?.Roster ?? throw new Exception("Fixture has no durable mesh.");
        internal void SaveRoute(Device peer, PairingMode mode, string host, CancellationToken ct)
        {
            var paired = Pairing.ListPeerEnrollments().Single(p => p.Fingerprint == peer.Pin);
            Pairing.WithPeerEnrollment(peer.Pin, (cert, id) =>
            {
                // Inject a saved route observation; physical interface isolation is not a loopback claim.
                Pairing.PublishPeerRoutes(paired, cert, id!.Value, [new(mode, host, AutomaticRouteSetup.Port)], ct, () => { });
                return true;
            });
        }
        public void Dispose() => Identity.Dispose();
    }
    private static async Task RejectAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception error) when (error is AuthenticationException or IOException or SocketException) { return; }
        throw new Exception("Expected mesh rejection.");
    }
    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}.");
    }
    private static async Task RejectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}.");
    }
    private static void Check(bool condition, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string expectation = "")
    {
        if (!condition) throw new Exception(expectation);
    }
}
