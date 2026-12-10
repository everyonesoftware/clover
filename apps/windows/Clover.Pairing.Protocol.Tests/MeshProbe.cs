using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Clover.Service.Pairing;

internal static class MeshProbe
{
    // Loopback only, fixture identities only. This CLI does not use the installed state.
    internal static async Task RunAsync(string[] args)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = budget.Token;
        switch (args)
        {
            case ["identity", var pfx]:
                using (var generated = MeshHarness.NewIdentity())
                {
                    using var file = new FileStream(pfx, FileMode.CreateNew);
                    file.Write(generated.Export(X509ContentType.Pfx, Password));
                    Console.WriteLine(LanMeshCodec.Pin(generated));
                }
                break;
            case ["sign", var pfx, var network, var revision, var members]:
                using (var identity = Load(pfx))
                {
                    var entries = File.ReadLines(members).Select(line => line.Split('\t')).Select(fields => fields is [var pin, var name, var address]
                        ? new LanMeshMember(pin, name, IPAddress.Parse(address)) : throw new InvalidDataException("Use pin<TAB>name<TAB>address."));
                    var roster = LanMeshCodec.Sign(identity, network, uint.Parse(revision, CultureInfo.InvariantCulture), entries);
                    Console.WriteLine(Convert.ToBase64String(roster.Packet.Span));
                }
                break;
            case ["serve", var pfx, var packetFile]:
                using (var identity = Load(pfx))
                using (var listener = MeshHarness.Listen())
                {
                    var roster = ReadRoster(packetFile);
                    string local = LanMeshCodec.Pin(identity);
                    if (roster.Find(local) is null) throw new InvalidDataException("The probe leaf must belong to the roster.");
                    Console.WriteLine($"READY {MeshHarness.Port(listener)} {local}");
                    using var socket = await listener.AcceptTcpClientAsync(ct);
                    await LanMeshProtocol.ServeAsync(socket, identity, pin => roster.Find(pin) is not null,
                        (pin, packet, reply, _) =>
                        {
                            LanMeshProtocol.ValidateAgainst(roster, packet, local, pin, allowStale: true);
                            if (packet.Revision > roster.Revision) roster = packet;
                            return reply(roster);
                        }, () => { }, ct);
                    Console.WriteLine($"DONE {roster.Revision}");
                }
                break;
            case ["fetch", var pfx, var packetFile, var targetPin, var port]:
                using (var identity = Load(pfx))
                using (var socket = new TcpClient(AddressFamily.InterNetwork))
                {
                    var roster = ReadRoster(packetFile);
                    await socket.ConnectAsync(IPAddress.Loopback, int.Parse(port, CultureInfo.InvariantCulture), ct);
                    var received = await LanMeshProtocol.FetchAsync(socket, identity, roster, targetPin, () => { }, ct);
                    Console.WriteLine(Convert.ToBase64String(received.Packet.Span));
                }
                break;
            default:
                throw new ArgumentException("Expected --mesh-probe identity <pfx> | sign <pfx> <networkHex> <revision> <members.tsv> | serve <pfx> <packet-file> | fetch <pfx> <packet-file> <targetPin> <port>.");
        }
    }
    private static string? Password => Environment.GetEnvironmentVariable("CLOVER_MESH_PROBE_PASSWORD");
    private static X509Certificate2 Load(string path) => X509CertificateLoader.LoadPkcs12FromFile(path, Password, MeshHarness.ImportFlags);
    private static LanMeshRoster ReadRoster(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.AsSpan().StartsWith("CLM1"u8)) return LanMeshCodec.Decode(bytes);
        var text = new System.Text.UTF8Encoding(false, true).GetString(bytes).TrimEnd('\r', '\n');
        return text.StartsWith(LanMeshCodec.InvitationPrefix, StringComparison.Ordinal) ? LanMeshCodec.Import(text) :
            LanMeshCodec.Import(LanMeshCodec.InvitationPrefix + text);
    }
}
