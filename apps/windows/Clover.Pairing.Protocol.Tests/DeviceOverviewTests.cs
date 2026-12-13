using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Clover.Service.Pairing;

internal static class DeviceOverviewTests
{
    internal static async Task RunAsync(X509Certificate2 host, X509Certificate2 join, Func<X509Certificate2> create)
    {
        using var vectors = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "route-recovery-vectors.json")));
        await RequireHealthCompletion(host, join);
        await AcceptHealth(host, join);
        await AcceptV2Only(host, join, vectors.RootElement);
        foreach (var vector in vectors.RootElement.GetProperty("offerFrameVectors").EnumerateArray())
        {
            var bytes = Convert.FromHexString(vector.GetProperty("hex").GetString()!);
            bool accepted = false;
            try
            {
                var decoded = await DeviceOverviewWire.ReadAsync(new MemoryStream(bytes), default, version2: true);
                accepted = true;
                var lan = bytes.Skip(4).Chunk(5).Where(record => record[0] == 1).ToArray();
                byte[] expected = [.. bytes[..3], (byte)lan.Length, .. lan.SelectMany(record => record)];
                Need(DeviceOverviewWire.Encode(decoded, version2: true).SequenceEqual(expected), "V2 frame lost LAN data or retained a reserved record.");
            }
            catch (Exception e) when (e is InvalidDataException or EndOfStreamException) { }
            Need(accepted == vector.GetProperty("valid").GetBoolean(), "Shared v2 vector: " + vector.GetProperty("case").GetString());
        }
        var snapshot = new DeviceHardware("PC", "OS", "x", "CPU", 4, 16, 8, 32, ["Light"]);
        byte[] frame = Convert.FromHexString("0100320002504300024F53000178000343505500040000000000000010000000000000000800000000000000200100054C69676874");
        Need(DeviceOverviewWire.Encode(new(DeviceOverviewStatus.Snapshot, snapshot)).SequenceEqual(frame), "Exact snapshot bytes differ.");
        var network = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        Need(DeviceOverviewWire.Request(network).SequenceEqual(Convert.FromHexString(vectors.RootElement.GetProperty("legacyRequest").GetString()!)), "UUID must use RFC bytes.");
        Need(DeviceOverviewWire.Request(Guid.Empty).SequenceEqual((byte[])[1, ..new byte[16]]), "Role-free scope must be zero.");
        var read = await DeviceOverviewWire.ReadAsync(new MemoryStream(frame), default);
        Need(read.Hardware is { } d && d with { Sensors = snapshot.Sensors } == snapshot && d.Sensors!.SequenceEqual(snapshot.Sensors!), "Snapshot fields did not round trip.");
        foreach (byte[] malformed in new byte[][] { [3, 0, 0], [0, 0, 1, 0], [1, 0x20, 1], [..frame, 0], frame[..^1],
            Bad(5, 0x1f), Bad(5, 0xff), Bad(4, 0xff), Bad(36, 17), Bad(37, 0x80), Bad(45, 33), Bad(47, 0),
            ReplaceModel([0xc2, 0x85]), ReplaceModel([0xe2, 0x80, 0xae]), ReplaceModel([0xe2, 0x81, 0xa7]) })
        {
            try { await DeviceOverviewWire.ReadAsync(new MemoryStream(malformed), default); }
            catch (Exception error) when (error is InvalidDataException or EndOfStreamException) { continue; }
            throw new Exception("Accepted invalid overview frame: " + Convert.ToHexString(malformed));
        }
        using var stranger = create();
        foreach (var (client, expectedServer, requested, scope, behavior) in new[]
        {
            (join, host, Guid.Empty, Guid.Empty, "snapshot"), (join, host, network, network, "snapshot"),
            (join, host, network, network, "unavailable"),
            (join, host, network, Guid.Empty, "wrong scope"), (stranger, host, network, network, "unknown client"),
            (join, stranger, network, network, "wrong server"), (join, host, network, network, "revoked"),
            (join, host, network, network, "scope lost"), (join, host, network, network, "publication rejected"),
        })
        {
            using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int collected = 0, published = 0;
            bool live = true, scoped = true;
            var serving = Task.Run(async () =>
            {
                using var socket = await listener.AcceptTcpClientAsync(ct.Token);
                await DeviceOverviewTls.ServeAsync(socket, host, pin => live && scoped && pin == Pin(join) ? scope : null,
                    () =>
                    {
                        collected++;
                        if (behavior == "revoked") live = false;
                        if (behavior == "scope lost") scoped = false;
                        return behavior == "unavailable" ? null : snapshot;
                    }, write =>
                    {
                        if (behavior == "publication rejected") throw new IOException("Foreground surface retired");
                        published++;
                        return write();
                    }, ct.Token);
            });
            using var request = new TcpClient();
            await request.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct.Token);
            DeviceOverviewReply? reply = null;
            try { reply = await DeviceOverviewTls.FetchAsync(request, client, Pin(expectedServer), requested, () => { }, ct.Token); }
            catch (Exception error) when (error is IOException or InvalidDataException or AuthenticationException)
            {
                if (behavior == "wrong server") Need(error is AuthenticationException, "Wrong pinned leaf must not permit fallback.");
            }
            try { await serving; }
            catch (Exception error) when (error is IOException or InvalidDataException or AuthenticationException) { }
            var expected = behavior switch { "snapshot" => DeviceOverviewStatus.Snapshot,
                "unavailable" => DeviceOverviewStatus.InventoryUnavailable, _ => (DeviceOverviewStatus?)null };
            Need(reply?.Status == expected && published == (expected.HasValue ? 1 : 0), "Wrong authenticated TLS result: " + behavior);
            Need(collected == (behavior is "snapshot" or "unavailable" or "revoked" or "scope lost" or "publication rejected" ? 1 : 0), "Incorrect collection: " + behavior);
        }
        foreach (string behavior in new[] { "wrong ALPN", "trailing bytes", "legacy off" })
        {
            bool wrongAlpn = behavior == "wrong ALPN";
            using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var serving = Task.Run(async () =>
            {
                using var socket = await listener.AcceptTcpClientAsync(ct.Token);
                using var stream = new SslStream(socket.GetStream());
                try
                {
                    await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificateContext = SslStreamCertificateContext.Create(host, null, offline: true),
                        ClientCertificateRequired = true,
                        RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null && Pin(cert) == Pin(join),
                        ApplicationProtocols = [new(wrongAlpn ? "storage-peer-connection/1" : "clover-device-overview/1")],
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    }, ct.Token);
                    if (wrongAlpn) return;
                    var actual = new byte[17];
                    await stream.ReadExactlyAsync(actual, ct.Token);
                    Need(actual.SequenceEqual(Convert.FromHexString("0100112233445566778899AABBCCDDEEFF")), "Wrong request from client on the wire.");
                    await stream.WriteAsync(behavior == "legacy off" ? (byte[])[0, 0, 0] : [..frame, 0xaa], ct.Token);
                    await stream.ShutdownAsync().WaitAsync(ct.Token);
                }
                catch (AuthenticationException) when (wrongAlpn) { }
                catch (IOException) when (wrongAlpn) { }
            });
            using var request = new TcpClient();
            await request.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct.Token);
            try
            {
                var reply = await DeviceOverviewTls.FetchAsync(request, join, Pin(host), network, () => { }, ct.Token);
                Need(behavior == "legacy off" && reply.Status == DeviceOverviewStatus.SharingOff && reply.Hardware is null,
                    "Unexpected TLS reply: " + behavior);
            }
            catch (AuthenticationException) when (wrongAlpn) { }
            catch (InvalidDataException) when (behavior == "trailing bytes") { }
            await serving;
        }
        using (var ct = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        using (var request = new TcpClient())
        {
            listener.Start();
            var closing = Task.Run(async () => { using var accepted = await listener.AcceptTcpClientAsync(ct.Token); });
            await request.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct.Token);
            try
            {
                await DeviceOverviewTls.FetchAsync(request, join, Pin(host), network, () => { }, ct.Token);
                throw new Exception("Missing peer unexpectedly authenticated.");
            }
            catch (ConnectionUnavailableException) { /* Only this outcome is eligible for transport fallback. */ }
            await closing;
        }
        Console.WriteLine("PASS overview wire, malformed frames, TLS pins/ALPN, legacy/role-free scope, pre-auth EOF, legacy sharing-off read, revoked enrollment/scope/publication");
        byte[] Bad(int offset, byte value) { var copy = (byte[])frame.Clone(); copy[offset] = value; return copy; }
        byte[] ReplaceModel(byte[] bytes) => [1, 0, (byte)(frame[2] - 2 + bytes.Length), 0, (byte)bytes.Length, ..bytes, ..frame.AsSpan(7)];
    }

    private static async Task RequireHealthCompletion(X509Certificate2 host, X509Certificate2 join)
    {
        foreach (var (completion, revoke) in new (byte[], bool)[] { ([], false), ([5], false), ([4, 0], false), ([4], false), ([4], true) })
        {
            var clock = new HealthClock();
            using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var serving = Task.Run(async () =>
            {
                using var accepted = await listener.AcceptTcpClientAsync(ct.Token);
                using var tls = new SslStream(accepted.GetStream());
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificateContext = SslStreamCertificateContext.Create(host, null, offline: true),
                    ClientCertificateRequired = true,
                    RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null && Pin(cert) == Pin(join),
                    ApplicationProtocols = [new("clover-device-overview/2")],
                }, ct.Token);
                var request = new byte[17];
                await tls.ReadExactlyAsync(request, ct.Token);
                Need(request.SequenceEqual((byte[])[2, ..new byte[16]]), "Expected a role-free health request.");
                clock.Advance(TimeSpan.FromMilliseconds(17));
                await tls.WriteAsync(new byte[] { 2 }, ct.Token);
                await tls.ReadExactlyAsync(request.AsMemory(0, 1), ct.Token);
                Need(request[0] == 3, "Expected a health receipt.");
                clock.Advance(TimeSpan.FromSeconds(30));
                if (completion.Length > 0) await tls.WriteAsync(completion, ct.Token);
                await tls.ShutdownAsync().WaitAsync(ct.Token);
            });
            using var socket = new TcpClient();
            await socket.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct.Token);
            bool completed = true;
            TimeSpan? rtt = null;
            int checks = 0;
            try
            {
                rtt = await DeviceOverviewTls.ProbeAsync(socket, join, Pin(host), Guid.Empty, () =>
                {
                    // Delays in the initial check and receipt/final checks aren't part of RTT.
                    clock.Advance(TimeSpan.FromSeconds(10));
                    if (++checks == 4 && revoke) throw new AuthenticationException("Scope retired at EOF.");
                }, ct.Token, clock);
            }
            catch (Exception e) when (e is InvalidDataException or EndOfStreamException || revoke && e is AuthenticationException) { completed = false; }
            await serving;
            Need(completed == (!revoke && completion.SequenceEqual((byte[])[4])),
                $"Health accepted incorrect completion bytes [{Convert.ToHexString(completion)}] or retired scope, or rejected valid completion.");
            Need(completed ? rtt == TimeSpan.FromMilliseconds(17) && checks == 4 : rtt is null,
                "A ping must return only the measured request/reply interval after full health completion.");
        }
        Console.WriteLine("PASS authenticated ping timing excludes setup and completion; no RTT for bare EOF, wrong marker, trailing bytes or final scope rejection");
    }

    private sealed class HealthClock : TimeProvider
    {
        private long time;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref time);
        internal void Advance(TimeSpan elapsed) => Interlocked.Add(ref time, elapsed.Ticks);
    }

    private static async Task AcceptHealth(X509Certificate2 host, X509Certificate2 join)
    {
        foreach (var (receipt, revoke) in new (byte, bool)[] { (3, false), (4, false), (0, false), (3, true) })
        {
            using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int scopeChecks = 0, commits = 0;
            var serving = Task.Run(async () =>
            {
                using var accepted = await listener.AcceptTcpClientAsync(ct.Token);
                try
                {
                    await DeviceOverviewTls.ServeAsync(accepted, host, pin => pin == Pin(join) ? Guid.Empty : null,
                        () => throw new Exception("Health collected hardware."), write => write(), ct.Token,
                        () => throw new Exception("Health looked up route offers."), requireHealthScope: () =>
                        {
                            if (++scopeChecks == 2 && revoke) throw new AuthenticationException("Fixture scope revoked after receipt.");
                        }, healthReceipt: () => commits++);
                    return true;
                }
                catch (Exception e) when (e is IOException or AuthenticationException or InvalidDataException) { return false; }
            });
            using var socket = new TcpClient();
            await socket.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct.Token);
            using var tls = new SslStream(socket.GetStream());
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "clover-device-overview", ClientCertificates = [join],
                LocalCertificateSelectionCallback = (_, _, _, _, _) => join,
                RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null && Pin(cert) == Pin(host),
                ApplicationProtocols = [new("clover-device-overview/2")],
            }, ct.Token);
            await tls.WriteAsync((byte[])[2, ..new byte[16]], ct.Token);
            var frame = new byte[1];
            Need(await tls.ReadAsync(frame, ct.Token) == 1 && frame[0] == 2, "Paired v2 health did not return exactly its status byte.");
            await tls.WriteAsync(new[] { receipt }, ct.Token);
            bool valid = receipt == 3 && !revoke;
            if (valid) Need(await tls.ReadAsync(frame, ct.Token) == 1 && frame[0] == 4, "Health server must commit the receipt before sending 04.");
            Need(await tls.ReadAsync(frame, ct.Token) == 0, "Health server must send no further bytes and close without waiting for a client half-close.");
            Need(await serving == valid && commits == (valid ? 1 : 0), "Only an authorized 03 must commit an incoming health exchange.");
        }
        Console.WriteLine("PASS paired v2 health/receipt/04/EOF, including no completion on receipt-time scope revocation and no inventory or offers");
    }

    private static async Task AcceptV2Only(X509Certificate2 host, X509Certificate2 join, JsonElement vectors)
    {
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serving = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(ct.Token);
            await DeviceOverviewTls.ServeAsync(socket, host, pin => pin == Pin(join) ? Guid.Empty : null,
                () => null, write => write(), ct.Token);
        });
        try
        {
            using var socket = new TcpClient();
            await socket.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct.Token);
            using var stream = new SslStream(socket.GetStream());
            var protocol = new SslApplicationProtocol(vectors.GetProperty("alpn").GetString()!);
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "clover-device-overview", ClientCertificates = [join],
                LocalCertificateSelectionCallback = (_, _, _, _, _) => join,
                RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null && Pin(cert) == Pin(host),
                ApplicationProtocols = [protocol], EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            }, ct.Token);
            Need(stream.NegotiatedApplicationProtocol == protocol, "Did not negotiate overview v2.");
            await stream.WriteAsync(Convert.FromHexString(vectors.GetProperty("roleFreeRequest").GetString()!), ct.Token);
            using var bytes = new MemoryStream();
            await stream.CopyToAsync(bytes, ct.Token);
            var expected = Convert.FromHexString(vectors.GetProperty("offerFrameVectors")[0].GetProperty("hex").GetString()!);
            Need(bytes.ToArray().SequenceEqual(expected), "Wrong v2 response bytes for no live offerings.");
        }
        catch (AuthenticationException e) { throw new Exception("A paired v2-only peer could not negotiate overview v2.", e); }
        finally { try { await serving; } catch (AuthenticationException) { } catch (IOException) { } }
    }

    private static string Pin(X509Certificate cert) => cert.GetCertHashString(HashAlgorithmName.SHA256);
    private static void Need(bool condition, string message) { if (!condition) throw new Exception(message); }
}
