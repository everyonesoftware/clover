using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace Clover.Service.Pairing;

// Portable protocol entry points. The caller supplies an already scoped socket and
// revalidation callbacks; WindowsLanMesh is the only production caller.
internal static class LanMeshProtocol
{
    internal sealed class RosterRejection() : AuthenticationException("The mesh peer did not return an acceptable roster.");
    internal const int Port = 48558;
    private static readonly SslApplicationProtocol Alpn = new("clover-lan-mesh/1");
    private static readonly SslApplicationProtocol JoinAlpn = new("clover-lan-mesh-join/1");
    private const SslProtocols Versions = SslProtocols.Tls12 | SslProtocols.Tls13;

    internal static async Task<LanMeshRoster> FetchAsync(TcpClient socket, X509Certificate2 identity, LanMeshRoster send,
        string target, Action requirePath, CancellationToken ct)
    {
        RequireMembers(send, LanMeshCodec.Pin(identity), target);
        return await RequestAsync(socket, identity, target, Alpn, async (tls, token) =>
            await WriteAsync(tls, send, token).ConfigureAwait(false),
            roster => ValidateAgainst(send, roster, LanMeshCodec.Pin(identity), target, allowStale: false), requirePath, ct).ConfigureAwait(false);
    }

    internal static Task<LanMeshRoster> FetchJoinAsync(TcpClient socket, X509Certificate2 identity, string target,
        IPAddress localAddress, IPAddress remoteAddress, Action requirePath, CancellationToken ct) =>
        RequestAsync(socket, identity, target, JoinAlpn, (tls, token) => tls.WriteAsync(new byte[4].AsMemory(), token),
            roster =>
            {
                var local = LanMeshCodec.Pin(identity);
                RequireMembers(roster, local, target);
                if (roster.AdminPin != target || !roster.Admin.Address.Equals(remoteAddress) ||
                    !localAddress.Equals(roster.Find(local)?.Address)) throw Rejected();
            }, requirePath, ct);

    private static async Task<LanMeshRoster> RequestAsync(TcpClient socket, X509Certificate2 identity, string target,
        SslApplicationProtocol alpn, Func<SslStream, CancellationToken, ValueTask> send, Action<LanMeshRoster> validate,
        Action requirePath, CancellationToken ct)
    {
        string local = LanMeshCodec.Pin(identity);
        using var deadline = Deadline(socket, ct, out var abort);
        using var registration = abort;
        var token = deadline.Token;
        requirePath();
        // The caller owns the socket and rechecks its live endpoints before publishing Join.
        using var tls = new SslStream(socket.GetStream(), leaveInnerStreamOpen: true);
        try
        {
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "clover-lan-mesh", ClientCertificates = [identity],
                LocalCertificateSelectionCallback = (_, _, _, _, _) => identity,
                RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null && LanMeshCodec.Pin(cert) == target,
                CertificateChainPolicy = ChainPolicy(), EnabledSslProtocols = Versions, ApplicationProtocols = [alpn],
                AllowTlsResume = false, AllowRenegotiation = false,
            }, token).ConfigureAwait(false);
            if (Verify(tls, local, alpn) != target) throw Rejected();
        }
        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            throw new AuthenticationException("LAN mesh TLS authentication did not complete.");
        }
        requirePath();
        LanMeshRoster received;
        try
        {
            await send(tls, token).ConfigureAwait(false);
            received = await ReadAsync(tls, token).ConfigureAwait(false);
            validate(received);
        }
        catch (Exception error) when (error is AuthenticationException or InvalidDataException or IOException or SocketException or
            ObjectDisposedException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            throw new RosterRejection();
        }
        token.ThrowIfCancellationRequested();
        requirePath();
        return received;
    }

    internal static async Task ServeAsync(TcpClient socket, X509Certificate2 identity, Func<string, bool> authorize,
        Func<string, LanMeshRoster, Func<LanMeshRoster, ValueTask>, CancellationToken, ValueTask> reply,
        Action requirePath, CancellationToken ct,
        Func<string, Func<LanMeshRoster, ValueTask>, CancellationToken, ValueTask>? join = null)
    {
        using var deadline = Deadline(socket, ct, out var abort);
        using var registration = abort;
        var token = deadline.Token;
        string local = LanMeshCodec.Pin(identity);
        requirePath();
        using var tls = new SslStream(socket.GetStream());
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificateContext = SslStreamCertificateContext.Create(identity, null, offline: true),
            ClientCertificateRequired = true,
            RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null && LanMeshCodec.Pin(cert) is var pin &&
                pin != local && authorize(pin),
            CertificateChainPolicy = ChainPolicy(), EnabledSslProtocols = Versions,
            ApplicationProtocols = join is null ? [Alpn] : [Alpn, JoinAlpn],
            AllowTlsResume = false, AllowRenegotiation = false,
        }, token).ConfigureAwait(false);
        bool bootstrap = join is not null && tls.NegotiatedApplicationProtocol == JoinAlpn;
        var peer = Verify(tls, local, bootstrap ? JoinAlpn : Alpn);
        if (!authorize(peer)) throw Rejected();
        if (bootstrap)
        {
            var request = new byte[4];
            await tls.ReadExactlyAsync(request, token).ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt32BigEndian(request) != 0) throw Rejected();
            await join!(peer, WriteReply, token).ConfigureAwait(false);
            return;
        }
        var received = await ReadAsync(tls, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        requirePath();
        await reply(peer, received, WriteReply, token).ConfigureAwait(false);

        ValueTask WriteReply(LanMeshRoster send)
        {
            token.ThrowIfCancellationRequested();
            requirePath();
            return WriteAsync(tls, send, token);
        }
    }

    internal static void ValidateAgainst(LanMeshRoster current, LanMeshRoster incoming, string local, string remote, bool allowStale)
    {
        RequireMembers(current, local, remote);
        RequireMembers(incoming, local, remote);
        if (current.AdminPin != incoming.AdminPin || current.Network != incoming.Network ||
            (incoming.Revision == current.Revision && !incoming.Packet.Span.SequenceEqual(current.Packet.Span)) ||
            (incoming.Revision < current.Revision && !allowStale)) throw Rejected();
    }

    internal static void RequireMembers(LanMeshRoster roster, string local, string remote)
    {
        if (local == remote || roster.Find(local) is null || roster.Find(remote) is null) throw Rejected();
    }

    private static string Verify(SslStream tls, string local, SslApplicationProtocol alpn)
    {
        if (!tls.IsEncrypted || !tls.IsMutuallyAuthenticated || tls.NegotiatedApplicationProtocol != alpn ||
            tls.SslProtocol is not (SslProtocols.Tls12 or SslProtocols.Tls13) ||
            tls.LocalCertificate is not { } chosen || LanMeshCodec.Pin(chosen) != local) throw Rejected();
        using var cert = tls.RemoteCertificate ?? throw Rejected();
        var pin = LanMeshCodec.Pin(cert);
        return pin != local ? pin : throw Rejected();
    }

    private static X509ChainPolicy ChainPolicy() => new() { DisableCertificateDownloads = true, RevocationMode = X509RevocationMode.NoCheck };
    private static AuthenticationException Rejected() => new("LAN mesh identity, network or roster did not match.");

    private static async Task<LanMeshRoster> ReadAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        var count = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (count is 0 or > LanMeshCodec.Limit) throw new InvalidDataException("Invalid mesh frame length.");
        var bytes = new byte[count];
        await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        return LanMeshCodec.Decode(bytes);
    }

    private static ValueTask WriteAsync(Stream stream, LanMeshRoster roster, CancellationToken ct)
    {
        var frame = new byte[4 + roster.Packet.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)roster.Packet.Length);
        roster.Packet.CopyTo(frame.AsMemory(4));
        return stream.WriteAsync(frame, ct);
    }

    private static CancellationTokenSource Deadline(TcpClient socket, CancellationToken ct, out CancellationTokenRegistration abort)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        abort = budget.Token.Register(socket.Dispose);
        return budget;
    }
}
