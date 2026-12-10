using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using Clover.Service.Pairing;

internal static partial class MeshHarness
{
    private static async Task PairedJoinLifecycleAsync(string root, CancellationToken ct)
    {
        using var admin = new Device(root, "Admin", "192.168.42.1");
        using var member = new Device(root, "Member", "192.168.42.2");
        using var other = new Device(root, "Other", "192.168.42.3");
        int port;
        using (var reserved = Listen()) port = Port(reserved);
        int binds = 0, dialing = 0, adminLive = 1;
        PairingDiscovery.PairingTcpListener? socketNow = null;
        var adminMesh = new WindowsLanMesh(admin.Path, admin.Pairing, admin.Open, new(
            () => Volatile.Read(ref adminLive) != 0 ? [admin.Binding] : [], _ => true, (_, _) => true, (_, _) => true,
            Loopback: new(() =>
            {
                Interlocked.Increment(ref binds);
                var listener = new PairingDiscovery.PairingTcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
                listener.Start();
                Volatile.Write(ref socketNow, listener);
                return listener;
            }, (_, _) => throw new NotSupportedException(), s =>
                ((IPEndPoint)s.Client.RemoteEndPoint!).Address.Equals(IPAddress.Parse("127.0.0.2")) ? member.Address : other.Address)));
        WindowsLanMesh Client(Device device, string source) => new(device.Path, device.Pairing, device.Open, new(
            () => device.PathLive ? [device.Binding] : [], _ => true, (_, _) => true, (_, _) => true,
            Loopback: new(() => throw new NotSupportedException(), (_, token) => Dial(source, token), _ => throw new NotSupportedException())));
        var memberMesh = Client(member, "127.0.0.2");
        var otherMesh = Client(other, "127.0.0.3");
        var runner = new Clover.Service.TrayController(adminMesh.RunServiceAsync);

        try
        {
            await runner.StartAsync();
            await RefusedAsync("127.0.0.2");
            Check(admin.Store.Read(admin.Identity) is null && Volatile.Read(ref binds) == 0);
            adminMesh.Create(admin.Binding, admin.Name, ct);
            await UntilAsync(() => Volatile.Read(ref socketNow)?.IsListening == true);
            await PairAsync(member, admin, ct);
            await PairAsync(other, admin, ct);
            admin.SaveRoute(member, PairingMode.Lan, member.Address.ToString(), ct);
            admin.SaveRoute(other, PairingMode.Lan, other.Address.ToString(), ct);
            member.SaveRoute(admin, PairingMode.Tailscale, "100.99.12.8", ct);
            Check(memberMesh.JoinChoices(ct).Count == 0);
            member.SaveRoute(admin, PairingMode.Lan, admin.Address.ToString(), ct);
            other.SaveRoute(admin, PairingMode.Lan, admin.Address.ToString(), ct);
            var choose = memberMesh.JoinChoices(ct).Single();
            var chooseOther = otherMesh.JoinChoices(ct).Single();
            Check(choose.Pin == admin.Pin && chooseOther.Pin == admin.Pin);
            await RejectAsync<WindowsLanMesh.JoinFailure>(() => memberMesh.JoinAsync(choose, ct));
            Check(member.Store.Read(member.Identity) is null);
            Admit(member);
            var previous = Volatile.Read(ref dialing);
            member.PathLive = false;
            await JoinDiagnosticAsync(() => memberMesh.JoinAsync(choose, ct), "Scoped LAN route unavailable");
            Check(Volatile.Read(ref dialing) == previous && member.Store.Read(member.Identity) is null);
            member.PathLive = true;
            using (var wrongPin = await Dial("127.0.0.2", ct))
                await RejectAsync(async () => { _ = await LanMeshProtocol.FetchJoinAsync(wrongPin, member.Identity, other.Pin,
                    member.Address, admin.Address, () => { }, ct); });
            // No Devices scope has ever opened. Join publishes only after live, pinned membership validation.
            await memberMesh.JoinAsync(choose, ct);
            Check(member.Read().Packet.Span.SequenceEqual(admin.Read().Packet.Span));
            await RejectAsync<WindowsLanMesh.JoinFailure>(() => memberMesh.JoinAsync(choose, ct));

            // Opening and retiring window-owned foregrounds models both minimize and close at the owner boundary.
            for (int i = 0; i < 2; i++)
            {
                await using var view = adminMesh.OpenForeground(out _)!;
                Check(view.Read().Listening);
                await Task.Delay(1100, ct);
                Check(Volatile.Read(ref binds) == 1, "Devices must not attempt another administrator bind.");
            }
            Admit(other);
            await otherMesh.JoinAsync(chooseOther, ct);
            using (var memberListener = Listen())
            {
                var receiving = ServeMemberAsync();
                using var socket = new TcpClient(AddressFamily.InterNetwork);
                await socket.ConnectAsync(IPAddress.Loopback, Port(memberListener), ct);
                await RejectAsync(async () => _ = await LanMeshProtocol.FetchJoinAsync(socket, member.Identity, other.Pin,
                    member.Address, other.Address, () => { }, ct));
                await receiving;

                async Task ServeMemberAsync()
                {
                    using var accepted = await memberListener.AcceptTcpClientAsync(ct);
                    await RejectAsync<System.Security.Authentication.AuthenticationException>(() =>
                        otherMesh.ServeSocketAsync(accepted, other.Binding, member.Address, adminOnly: false, ct));
                }
            }
            using (var ordinary = await Dial("127.0.0.2", ct))
            {
                var roster = await LanMeshProtocol.FetchAsync(ordinary, member.Identity, member.Read(), admin.Pin, () => { }, ct);
                Check(roster.Revision == 3 && roster.Find(other.Pin) is not null);
            }
            Check(Volatile.Read(ref binds) == 1);
            await otherMesh.ResetLocalAsync(false, ct, 1);
            adminMesh.Remove(other.Pin, ct, 1);
            await RejectAsync<WindowsLanMesh.JoinFailure>(() => otherMesh.JoinAsync(chooseOther, ct));
            Check(other.Store.Read(other.Identity) is null);

            await memberMesh.ResetLocalAsync(false, ct, 1);
            admin.Pairing.RemovePeerEnrollment(member.Pin, ct);
            await RejectAsync<WindowsLanMesh.JoinFailure>(() => memberMesh.JoinAsync(choose, ct));
            await PairAsync(member, admin, ct);
            await RejectAsync<WindowsLanMesh.JoinFailure>(() => memberMesh.JoinAsync(choose, ct));
            Check(member.Store.Read(member.Identity) is null, "Replacing the administrator-side pairing must not silently restore admission.");
            adminMesh.Remove(member.Pin, ct, 1);
            admin.SaveRoute(member, PairingMode.Lan, member.Address.ToString(), ct);
            Admit(member);
            await CheckJoinWireDenialsAsync(member, admin, ct);
            member.Pairing.RemovePeerEnrollment(admin.Pin, ct);
            await PairAsync(member, admin, ct);
            member.SaveRoute(admin, PairingMode.Lan, admin.Address.ToString(), ct);
            previous = Volatile.Read(ref dialing);
            await JoinDiagnosticAsync(() => memberMesh.JoinAsync(choose, ct), "Administrator pairing missing or changed");
            Check(Volatile.Read(ref dialing) == previous);
            choose = memberMesh.JoinChoices(ct).Single();

            Volatile.Write(ref adminLive, 0);
            await UntilAsync(() => Volatile.Read(ref socketNow)?.IsListening == false);
            await RefusedAsync("127.0.0.2");
            Volatile.Write(ref adminLive, 1);
            await UntilAsync(() => Volatile.Read(ref socketNow)?.IsListening == true);
            await memberMesh.JoinAsync(choose, ct);
            using (var held = await Dial("127.0.0.2", ct))
            using (var tls = new SslStream(held.GetStream()))
            {
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "clover-lan-mesh", ClientCertificates = [member.Identity],
                    LocalCertificateSelectionCallback = (_, _, _, _, _) => member.Identity,
                    RemoteCertificateValidationCallback = (_, leaf, _, _) => leaf is not null && LanMeshCodec.Pin(leaf) == admin.Pin,
                    ApplicationProtocols = [new("clover-lan-mesh-join/1")], AllowTlsResume = false, AllowRenegotiation = false,
                }, ct);
                // Reset while an authenticated socket holds the worker. No roster may be sent afterwards.
                await adminMesh.ResetLocalAsync(true, ct, 1);
                try { Check(await tls.ReadAsync(new byte[1], ct) == 0); }
                catch (IOException) { /* Reset can close the connection without a TLS close-notify. */ }
            }
            await RefusedAsync("127.0.0.2");
            Check(admin.Store.Read(admin.Identity) is null);
            adminMesh.Create(admin.Binding, admin.Name, ct);
            await UntilAsync(() => Volatile.Read(ref socketNow)?.IsListening == true);
            await runner.StopAsync();
            await RefusedAsync("127.0.0.2");
            Check(admin.Store.Read(admin.Identity) is not null);
            await runner.StartAsync();
            await UntilAsync(() => Volatile.Read(ref socketNow)?.IsListening == true);
            await runner.QuitAsync();
            await RefusedAsync("127.0.0.2");
            Console.WriteLine("PASS paired join: tray-only startup, no duplicate bind across foreground retirement, scope loss/recovery, reset drains authenticated session, stop closes port");
            Console.WriteLine("PASS paired join: saved LAN choice, wrong pin, member cannot serve bootstrap, paired-only/removed/unpaired/re-paired denial, durable join, unchanged ordinary roster sync");
        }
        finally { await runner.QuitAsync(); }

        void Admit(Device peer) => adminMesh.Admit(adminMesh.Candidates(ct).Single(p => p.Pin == peer.Pin), ct);
        async Task UntilAsync(Func<bool> ready)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(TimeSpan.FromSeconds(5));
            while (!ready()) await Task.Delay(25, wait.Token);
        }
        async Task<TcpClient> Dial(string source, CancellationToken token)
        {
            Interlocked.Increment(ref dialing);
            var socket = new TcpClient(new IPEndPoint(IPAddress.Parse(source), 0));
            try { await socket.ConnectAsync(IPAddress.Loopback, port, token); return socket; }
            catch { socket.Dispose(); throw; }
        }
        async Task RefusedAsync(string source)
        {
            try { using var socket = await Dial(source, ct); }
            catch (SocketException error) when (error.SocketErrorCode == SocketError.ConnectionRefused) { return; }
            throw new Exception("Mesh socket unexpectedly accepted a connection.");
        }
    }

    private static async Task CheckJoinWireDenialsAsync(Device member, Device admin, CancellationToken ct)
    {
        // Real TLS against the durable administrator on an isolated loopback fixture.
        var fixture = new WindowsLanMesh(admin.Path, admin.Pairing, admin.Open, new(() => [admin.Binding], _ => true,
            (_, _) => true, (_, _) => true, Loopback: new(() => throw new NotSupportedException(),
                (_, _) => throw new NotSupportedException(), _ => member.Address)));
        foreach (var (alpn, frame) in new[] { ("clover-lan-mesh/1", new byte[4]), ("clover-lan-mesh-join/1", new byte[] { 0, 0, 0, 1 }) })
        {
            using var listener = Listen();
            var receiving = ReceiveAsync();
            using var socket = new TcpClient(AddressFamily.InterNetwork);
            await socket.ConnectAsync(IPAddress.Loopback, Port(listener), ct);
            using var tls = new SslStream(socket.GetStream());
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "clover-lan-mesh", ClientCertificates = [member.Identity],
                LocalCertificateSelectionCallback = (_, _, _, _, _) => member.Identity,
                RemoteCertificateValidationCallback = (_, leaf, _, _) => leaf is not null && LanMeshCodec.Pin(leaf) == admin.Pin,
                ApplicationProtocols = [new(alpn)], AllowTlsResume = false, AllowRenegotiation = false,
            }, ct);
            Check(tls.IsMutuallyAuthenticated);
            await tls.WriteAsync(frame, ct);
            try { Check(await tls.ReadAsync(new byte[1], ct) == 0, "Invalid join must return no application data."); }
            catch (IOException) { /* The TLS peer may close without close-notify. */ }
            await receiving;

            async Task ReceiveAsync()
            {
                using var accepted = await listener.AcceptTcpClientAsync(ct);
                Task Serve() => fixture.ServeSocketAsync(accepted, admin.Binding, member.Address, adminOnly: true, ct);
                if (alpn == "clover-lan-mesh/1") await RejectAsync<InvalidDataException>(Serve);
                else await RejectAsync<System.Security.Authentication.AuthenticationException>(Serve);
            }
        }

        foreach (var (localAddress, adminAddress) in new[] { (IPAddress.Parse("192.168.42.99"), admin.Address),
                     (member.Address, IPAddress.Parse("192.168.42.99")) })
        {
            using var listener = Listen();
            var receiving = ReceiveAsync();
            using var socket = new TcpClient(AddressFamily.InterNetwork);
            await socket.ConnectAsync(IPAddress.Loopback, Port(listener), ct);
            try
            {
                await RejectAsync<LanMeshProtocol.RosterRejection>(async () =>
                    _ = await LanMeshProtocol.FetchJoinAsync(socket, member.Identity, admin.Pin, localAddress, adminAddress, () => { }, ct));
            }
            finally { await receiving; }

            async Task ReceiveAsync()
            {
                using var accepted = await listener.AcceptTcpClientAsync(ct);
                await fixture.ServeSocketAsync(accepted, admin.Binding, member.Address, adminOnly: true, ct);
            }
        }
        using (var listener = Listen())
        {
            using var socket = new TcpClient(AddressFamily.InterNetwork);
            await socket.ConnectAsync(IPAddress.Loopback, Port(listener), ct);
            using var accepted = await listener.AcceptTcpClientAsync(ct);
            var reply = fixture.ServeSocketAsync(accepted, admin.Binding, member.Address, adminOnly: true, ct);
            var connection = socket.Client;
            var (local, remote) = (connection.LocalEndPoint, connection.RemoteEndPoint);
            void RequireLiveSocket() => Check(Equals(connection.LocalEndPoint, local) && Equals(connection.RemoteEndPoint, remote));
            _ = await LanMeshProtocol.FetchJoinAsync(socket, member.Identity, admin.Pin, member.Address, admin.Address,
                RequireLiveSocket, ct);
            await reply;
            // Production Join checks the same socket again immediately before persisting.
            RequireLiveSocket();
        }
        Console.WriteLine("PASS paired join rejects wrong signed endpoints and malformed requests, and retains the socket through publication checks");
    }
}
