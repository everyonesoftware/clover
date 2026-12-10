using System.Buffers.Binary;
using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Clover.Service.Pairing;

internal sealed record PairingChallenge(string PeerName, string Code);
internal sealed record PairingPeer(string Name, string Fingerprint);
internal sealed record PairedDevice(string Name, string Fingerprint, Guid NetworkId, bool IsCoordinator);
internal sealed class PairingUncertainException(string message, Exception cause) : IOException(message, cause);
internal delegate Task PairingRouteExchange(Stream stream, bool host, PairedDevice peer, CancellationToken ct);
internal delegate Task PeerRouteExchange(Stream stream, bool receiver, PairingPeer peer, CancellationToken ct);

// The remote certificate is a candidate, not a trusted peer, until the user compares
// the code with the other service and both users approve this exchange.
internal static class PairingProtocol
{
    private static readonly SslApplicationProtocol Protocol = new("storage-pairing/1");
    private static readonly SslApplicationProtocol QrProtocol = new("storage-pairing-qr/1");
    private static readonly SslApplicationProtocol ProtocolV2 = new("storage-pairing/2");
    private static readonly SslApplicationProtocol QrProtocolV2 = new("storage-pairing-qr/2");
    private static readonly SslApplicationProtocol PeerProtocol = new("storage-peer-pairing/1");
    private static readonly SslApplicationProtocol PeerProtocolV2 = new("storage-peer-pairing/2");
    private static readonly SslApplicationProtocol PeerQrProtocol = new("storage-peer-qr/1");
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private const int DigestBytes = 32;
    private const int NetworkBytes = 16;
    private const int MaxNameBytes = 128;
    private const SslProtocols Versions = SslProtocols.Tls12 | SslProtocols.Tls13;

    private enum Frame : byte
    {
        HostHello = 1, JoinHello, HostCommit, JoinCommit, HostReveal, JoinReveal,
        JoinApproved, HostSaved, JoinSaved, Rejected, QrProof, QrAccepted,
    }

    private sealed class PeerDeclinedException() : OperationCanceledException("Pairing was declined on the other device.");

    internal static Task ReceivePeerAsync(TcpClient connection, X509Certificate2 identity, string localName,
        Func<PairingChallenge, CancellationToken, Task<bool>> confirm, Action<PairingPeer> save, CancellationToken ct,
        Func<string, bool>? admit = null, PeerRouteExchange? setupRoutes = null, Action? acknowledged = null) =>
        ExchangePeersAsync(connection, identity, localName, receiver: true, null, confirm, save, ct, setupRoutes, acknowledged, admit);

    internal static Task RequestPeerAsync(TcpClient connection, X509Certificate2 identity, string localName,
        string expectedFingerprint, Func<PairingChallenge, CancellationToken, Task<bool>> confirm, Action<PairingPeer> save,
        CancellationToken ct, PeerRouteExchange? setupRoutes = null, Action? acknowledged = null)
    {
        if (expectedFingerprint is not { Length: 64 } ||
            expectedFingerprint.Any(c => c is not (>= '0' and <= '9' or >= 'A' and <= 'F')))
            throw new ArgumentException("Expected a canonical SHA-256 certificate fingerprint.", nameof(expectedFingerprint));
        return ExchangePeersAsync(connection, identity, localName, receiver: false, expectedFingerprint, confirm, save, ct, setupRoutes, acknowledged);
    }

    internal static Task ExchangePeerQrAsync(TcpClient connection, X509Certificate2 identity, string localName,
        bool receiver, PeerQrInvitation invitation, Func<PairingChallenge, CancellationToken, Task<bool>> confirm,
        Action<PairingPeer> save, CancellationToken ct, PeerRouteExchange? routes = null, Func<string, bool>? admit = null,
        Action? claimed = null, Action? acknowledged = null, Action? requireScope = null,
        CancellationToken prePin = default) =>
        ExchangePeersAsync(connection, identity, localName, receiver, receiver ? null : invitation.Fingerprint,
            confirm, save, ct, routes, acknowledged, admit, invitation, claimed, requireScope, prePin);

    private static async Task ExchangePeersAsync(TcpClient connection, X509Certificate2 identity, string localName,
        bool receiver, string? expectedFingerprint, Func<PairingChallenge, CancellationToken, Task<bool>> confirm,
        Action<PairingPeer> save, CancellationToken ct, PeerRouteExchange? setupRoutes, Action? acknowledged, Func<string, bool>? admit = null,
        PeerQrInvitation? qr = null, Action? claimed = null, Action? requireScope = null,
        CancellationToken prePin = default)
    {
        ct.ThrowIfCancellationRequested();
        var name = EncodeName(localName);
        byte[] localHello = [(byte)name.Length, ..name];
        if (!identity.HasPrivateKey) throw new AuthenticationException("Pairing requires a local device private key.");
        using var tls = new SslStream(connection.GetStream(), leaveInnerStreamOpen: true);
        int sawLeaf = 0;
        requireScope?.Invoke();
        try
        {
            await AuthenticateAsync(tls, identity, receiver, qr is null ? PeerProtocol : PeerQrProtocol,
                qr is not null ? PeerQrProtocol : setupRoutes is null ? PeerProtocol : PeerProtocolV2,
                prePin.CanBeCanceled ? prePin : ct, expectedFingerprint, () => Volatile.Write(ref sawLeaf, 1)).ConfigureAwait(false);
        }
        catch (Exception error) when (qr is not null && !receiver && Volatile.Read(ref sawLeaf) == 0 && !ct.IsCancellationRequested &&
            (error is IOException { InnerException: null or SocketException } or SocketException ||
                error is OperationCanceledException && prePin.IsCancellationRequested))
        { throw new PeerQrTransportException(error); }
        requireScope?.Invoke();
        using var remote = tls.RemoteCertificate ?? throw new AuthenticationException("Missing peer certificate.");
        var localDigest = identity.GetCertHash(HashAlgorithmName.SHA256);
        var peerDigest = remote.GetCertHash(HashAlgorithmName.SHA256);
        if (CryptographicOperations.FixedTimeEquals(localDigest, peerDigest))
            throw new AuthenticationException("Cannot pair a device with itself.");
        string fingerprint = Convert.ToHexString(peerDigest);
        if (qr is null)
        {
            if (admit is not null && !admit(fingerprint)) throw new AuthenticationException("Pairing request was not admitted.");
        }
        else if (receiver)
        {
            byte[] proof = await ReadAsync(tls, Frame.QrProof, 32, 32, prePin.CanBeCanceled ? prePin : ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                requireScope?.Invoke();
                if (!qr.TryClaim(proof, DateTimeOffset.UtcNow, () => admit?.Invoke(fingerprint) != false))
                    throw new AuthenticationException("Invalid or unavailable pairing QR invitation.");
            }
            finally { CryptographicOperations.ZeroMemory(proof); }
            claimed?.Invoke();
            await WriteAsync(tls, Frame.QrAccepted, [], ct).ConfigureAwait(false);
        }
        else
        {
            byte[] proof = qr.CopyProof(DateTimeOffset.UtcNow);
            try { await WriteAsync(tls, Frame.QrProof, proof, ct).ConfigureAwait(false); }
            finally { CryptographicOperations.ZeroMemory(proof); }
            await ReadAsync(tls, Frame.QrAccepted, 0, 0, ct).ConfigureAwait(false);
        }

        var peer = await ExchangePeerFramesAsync(tls, localHello, receiver, localDigest, peerDigest, fingerprint,
            qr is not null, confirm, save, ct, ct).ConfigureAwait(false);
        acknowledged?.Invoke();
        if (setupRoutes is not null && (qr is not null || tls.NegotiatedApplicationProtocol == PeerProtocolV2))
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(AutomaticRouteSetup.Budget);
            try { await setupRoutes(tls, receiver, peer, deadline.Token).ConfigureAwait(false); }
            catch (Exception error) when (AutomaticRouteSetup.IsRouteFailure(error)) { }
        }
    }

    // Only the paired LAN transport calls this after mutual TLS and graph admission.
    internal static Task<PairingPeer> ExchangeIntroducedPeerAsync(SslStream tls, X509Certificate2 identity,
        string localName, string fingerprint, bool receiver, Func<PairingChallenge, CancellationToken, Task<bool>> confirm,
        Action<PairingPeer> save, CancellationToken preApproval, CancellationToken ct, Action? afterSave = null)
    {
        var name = EncodeName(localName);
        return ExchangePeerFramesAsync(tls, [(byte)name.Length, ..name], receiver,
            identity.GetCertHash(HashAlgorithmName.SHA256), Convert.FromHexString(fingerprint), fingerprint,
            false, confirm, save, preApproval, ct, afterSave);
    }

    private static async Task<PairingPeer> ExchangePeerFramesAsync(SslStream tls, byte[] localHello, bool receiver,
        byte[] localDigest, byte[] peerDigest, string fingerprint, bool qr,
        Func<PairingChallenge, CancellationToken, Task<bool>> confirm, Action<PairingPeer> save,
        CancellationToken preApproval, CancellationToken ct, Action? afterSave = null)
    {
        byte[] remoteHello;
        if (receiver)
        {
            await WriteAsync(tls, Frame.HostHello, localHello, preApproval).ConfigureAwait(false);
            remoteHello = await ReadAsync(tls, Frame.JoinHello, 2, MaxNameBytes + 1, preApproval).ConfigureAwait(false);
        }
        else
        {
            remoteHello = await ReadAsync(tls, Frame.HostHello, 2, MaxNameBytes + 1, preApproval).ConfigureAwait(false);
            await WriteAsync(tls, Frame.JoinHello, localHello, preApproval).ConfigureAwait(false);
        }
        string peerName = DecodeName(remoteHello);
        var transcript = SHA256.HashData([..(qr ? "storage-peer-qr/1 transcript\0"u8 : "storage-peer-pairing/1 transcript\0"u8),
            ..(receiver ? localDigest : peerDigest), ..(receiver ? peerDigest : localDigest),
            ..(receiver ? localHello : remoteHello), ..(receiver ? remoteHello : localHello)]);
        string code = await CompareCodeAsync(tls, receiver, transcript, preApproval).ConfigureAwait(false);
        preApproval.ThrowIfCancellationRequested();
        var peer = new PairingPeer(peerName, fingerprint);
        await ApproveAsync(tls, receiver, new(peerName, code), confirm,
            () => save(peer), ct, peerEnrollment: true, afterSave).ConfigureAwait(false);
        return peer;
    }

    internal static Task HostAsync(TcpClient connection, X509Certificate2 identity, string localName,
        Guid networkId, Func<PairingChallenge, CancellationToken, Task<bool>> confirm,
        Action<PairedDevice> save, CancellationToken ct, PairingRouteExchange? setupRoutes = null)
    {
        if (networkId == Guid.Empty) throw new ArgumentException("Missing pairing network identity.", nameof(networkId));
        return ExchangeAsync(connection, identity, localName, networkId, host: true, confirm, save, ct, null, setupRoutes);
    }

    internal static async Task HostQrAsync(TcpClient connection, X509Certificate2 identity, string localName,
        PairingQrOffer offer, Func<PairingChallenge, CancellationToken, Task<bool>> confirm,
        Action<PairedDevice> save, CancellationToken ct, PairingRouteExchange? setupRoutes = null)
    {
        offer.Claim(identity);
        await ExchangeAsync(connection, identity, localName, offer.NetworkId, host: true, confirm, save, ct, null, setupRoutes, offer)
            .ConfigureAwait(false);
    }

    internal static Task JoinAsync(TcpClient connection, X509Certificate2 identity, string localName,
        Func<PairingChallenge, CancellationToken, Task<bool>> confirm,
        Action<PairedDevice> save, CancellationToken ct, PairedDevice? expectedCoordinator = null,
        PairingRouteExchange? setupRoutes = null) =>
        ExchangeAsync(connection, identity, localName, Guid.Empty, host: false, confirm, save, ct, expectedCoordinator, setupRoutes);

    private static async Task ExchangeAsync(TcpClient connection, X509Certificate2 identity, string localName,
        Guid networkId, bool host, Func<PairingChallenge, CancellationToken, Task<bool>> confirm,
        Action<PairedDevice> save, CancellationToken ct, PairedDevice? expectedCoordinator, PairingRouteExchange? setupRoutes,
        PairingQrOffer? offer = null)
    {
        ct.ThrowIfCancellationRequested();
        var name = EncodeName(localName);
        if (!identity.HasPrivateKey) throw new AuthenticationException("Pairing requires a local device private key.");
        var localDigest = identity.GetCertHash(HashAlgorithmName.SHA256);
        using var tls = new SslStream(connection.GetStream(), leaveInnerStreamOpen: true);
        var v1 = offer is null ? Protocol : QrProtocol;
        var v2 = offer is null ? ProtocolV2 : QrProtocolV2;
        await AuthenticateAsync(tls, identity, host, v1, v2, ct).ConfigureAwait(false);
        using var remoteCertificate = tls.RemoteCertificate ?? throw new AuthenticationException("Missing peer certificate.");
        var peerDigest = remoteCertificate.GetCertHash(HashAlgorithmName.SHA256);
        if (CryptographicOperations.FixedTimeEquals(localDigest, peerDigest))
            throw new AuthenticationException("Cannot pair a device with itself.");

        byte[] hostHello, joinHello;
        string peerName;
        if (host)
        {
            hostHello = new byte[NetworkBytes + 1 + name.Length];
            networkId.TryWriteBytes(hostHello, bigEndian: true, out _);
            hostHello[NetworkBytes] = (byte)name.Length;
            name.CopyTo(hostHello.AsSpan(NetworkBytes + 1));
            await WriteAsync(tls, Frame.HostHello, hostHello, ct).ConfigureAwait(false);
            joinHello = await ReadAsync(tls, Frame.JoinHello, 2, MaxNameBytes + 1, ct).ConfigureAwait(false);
            peerName = DecodeName(joinHello);
            if (offer is not null)
            {
                var proof = await ReadAsync(tls, Frame.QrProof, PairingQrOffer.SecretBytes, PairingQrOffer.SecretBytes, ct)
                    .ConfigureAwait(false);
                try { offer.Verify(proof); }
                finally { CryptographicOperations.ZeroMemory(proof); }
            }
        }
        else
        {
            hostHello = await ReadAsync(tls, Frame.HostHello, NetworkBytes + 2, NetworkBytes + MaxNameBytes + 1, ct)
                .ConfigureAwait(false);
            networkId = new Guid(hostHello.AsSpan(0, NetworkBytes), bigEndian: true);
            if (networkId == Guid.Empty) throw new InvalidDataException("Missing pairing network identity.");
            peerName = DecodeName(hostHello.AsSpan(NetworkBytes));
            joinHello = [(byte)name.Length, ..name];
            await WriteAsync(tls, Frame.JoinHello, joinHello, ct).ConfigureAwait(false);
        }

        var hostDigest = host ? localDigest : peerDigest;
        var joinDigest = host ? peerDigest : localDigest;
        var transcript = SHA256.HashData([.."storage-pairing/1 transcript\0"u8, ..hostDigest, ..joinDigest,
            ..hostHello, ..joinHello]);
        string code = await CompareCodeAsync(tls, host, transcript, ct).ConfigureAwait(false);
        var peer = new PairedDevice(peerName, Convert.ToHexString(peerDigest), networkId, IsCoordinator: !host);
        if (expectedCoordinator is not null && (peer.Fingerprint != expectedCoordinator.Fingerprint || peer.NetworkId != expectedCoordinator.NetworkId))
            throw new IOException("This PC already belongs to a different Clover network.");
        await ApproveAsync(tls, host, new PairingChallenge(peerName, code), confirm, () => save(peer), ct).ConfigureAwait(false);
        if (tls.NegotiatedApplicationProtocol == v2)
        {
            // Failures in optional route setup cannot undo acknowledged trust saves.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(AutomaticRouteSetup.Budget);
            try
            {
                if (setupRoutes is null)
                    await AutomaticRouteSetup.ExchangeAsync(tls, host, [], (_, _) => Task.CompletedTask, deadline.Token).ConfigureAwait(false);
                else await setupRoutes(tls, host, peer, deadline.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (AutomaticRouteSetup.IsRouteFailure(error)) { }
        }
    }

    private static async Task<string> CompareCodeAsync(SslStream tls, bool host, byte[] transcript, CancellationToken ct)
    {
        var localNonce = RandomNumberGenerator.GetBytes(DigestBytes);
        var commitment = Commit(host, transcript, localNonce);
        byte[] peerCommitment, peerNonce;
        if (host)
        {
            await WriteAsync(tls, Frame.HostCommit, commitment, ct).ConfigureAwait(false);
            peerCommitment = await ReadDigestAsync(tls, Frame.JoinCommit, ct).ConfigureAwait(false);
            await WriteAsync(tls, Frame.HostReveal, localNonce, ct).ConfigureAwait(false);
            peerNonce = await ReadDigestAsync(tls, Frame.JoinReveal, ct).ConfigureAwait(false);
        }
        else
        {
            peerCommitment = await ReadDigestAsync(tls, Frame.HostCommit, ct).ConfigureAwait(false);
            await WriteAsync(tls, Frame.JoinCommit, commitment, ct).ConfigureAwait(false);
            peerNonce = await ReadDigestAsync(tls, Frame.HostReveal, ct).ConfigureAwait(false);
        }
        if (!CryptographicOperations.FixedTimeEquals(peerCommitment, Commit(!host, transcript, peerNonce)))
            throw new AuthenticationException("The pairing peer did not honor its commitment.");
        if (!host) await WriteAsync(tls, Frame.JoinReveal, localNonce, ct).ConfigureAwait(false);

        var codeHash = SHA256.HashData([.."storage-pairing/1 code\0"u8, ..transcript,
            ..(host ? localNonce : peerNonce), ..(host ? peerNonce : localNonce)]);
        return (BinaryPrimitives.ReadUInt64BigEndian(codeHash) % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
    }

    private static async Task AuthenticateAsync(SslStream tls, X509Certificate2 identity, bool host,
        SslApplicationProtocol v1, SslApplicationProtocol v2, CancellationToken ct, string? expectedFingerprint = null,
        Action? leafObserved = null)
    {
        // TLS proves possession. There is no CA or DNS identity in pairing; only the
        // handshake leaf and the user's out-of-band code comparison can enroll trust.
        bool Candidate(object _, X509Certificate? cert, X509Chain? _chain, SslPolicyErrors _errors)
        {
            leafObserved?.Invoke();
            return cert is not null && (expectedFingerprint is null || cert.GetCertHashString(HashAlgorithmName.SHA256) == expectedFingerprint);
        }
        List<SslApplicationProtocol> protocols = v1 == v2 ? [v1] : [v2, v1];
        var chain = new X509ChainPolicy { DisableCertificateDownloads = true, RevocationMode = X509RevocationMode.NoCheck };
        if (host)
        {
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificateContext = SslStreamCertificateContext.Create(identity, null, offline: true),
                ClientCertificateRequired = true,
                RemoteCertificateValidationCallback = Candidate,
                CertificateChainPolicy = chain,
                EnabledSslProtocols = Versions,
                ApplicationProtocols = protocols,
                AllowTlsResume = false,
                AllowRenegotiation = false,
            }, ct).ConfigureAwait(false);
        }
        else
        {
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "storage-pairing",
                ClientCertificates = [identity],
                LocalCertificateSelectionCallback = (_, _, _, _, _) => identity,
                RemoteCertificateValidationCallback = Candidate,
                CertificateChainPolicy = chain,
                EnabledSslProtocols = Versions,
                ApplicationProtocols = protocols,
                AllowTlsResume = false,
                AllowRenegotiation = false,
            }, ct).ConfigureAwait(false);
        }
        if (!tls.IsEncrypted || !tls.IsMutuallyAuthenticated ||
            (tls.NegotiatedApplicationProtocol != v1 && tls.NegotiatedApplicationProtocol != v2))
            throw new AuthenticationException("Pairing requires encrypted TLS with both device certificates and the matching protocol.");
        if (tls.LocalCertificate is not { } local || !local.GetRawCertData().AsSpan().SequenceEqual(identity.RawData))
            throw new AuthenticationException("TLS did not use the configured device identity.");
    }

    private static async Task ApproveAsync(SslStream tls, bool host, PairingChallenge challenge,
        Func<PairingChallenge, CancellationToken, Task<bool>> confirm, Action save, CancellationToken ct, bool peerEnrollment = false,
        Action? afterSave = null)
    {
        using var approval = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = approval.Token;
        var decision = confirm(challenge, token);
        var remote = ReadApprovalAsync(tls, host ? Frame.JoinApproved : Frame.HostSaved, token);
        try
        {
            // Detect a declined/disconnected peer even when this user hasn't answered yet.
            if (await Task.WhenAny(decision, remote).WaitAsync(token).ConfigureAwait(false) == remote)
            {
                await remote.ConfigureAwait(false);
                if (!host) throw new InvalidDataException("Host claimed trust before join approval.");
            }
            if (!await decision.WaitAsync(token).ConfigureAwait(false))
            {
                await WriteAsync(tls, Frame.Rejected, [], token).ConfigureAwait(false);
                throw new OperationCanceledException("Pairing was declined on this device.");
            }

            if (!host)
            {
                if (remote.IsCompleted)
                {
                    await remote.ConfigureAwait(false);
                    throw new InvalidDataException("Host claimed trust before join approval.");
                }
                // Once approval is sent, a lost reply cannot distinguish host save
                // from interruption before save. Don't automatically retry enrollment.
                try
                {
                    await WriteAsync(tls, Frame.JoinApproved, [], token).ConfigureAwait(false);
                    await remote.ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or (OperationCanceledException and not PeerDeclinedException))
                {
                    throw new PairingUncertainException("Pairing was interrupted after join approval; check whether the host saved trust.", ex);
                }
            }
            else
            {
                await remote.ConfigureAwait(false);
            }

            try
            {
                token.ThrowIfCancellationRequested();
                save();
            }
            catch (Exception ex) when (!host && (ex is IOException or UnauthorizedAccessException or OperationCanceledException ||
                (peerEnrollment && ex is (PairingEndpointException or CryptographicException))))
            {
                throw new PairingUncertainException("The host saved trust, but this PC could not save its paired device.", ex);
            }
            try
            {
                afterSave?.Invoke();
                await WriteAsync(tls, host ? Frame.HostSaved : Frame.JoinSaved, [], token).ConfigureAwait(false);
                if (host) await ReadApprovalAsync(tls, Frame.JoinSaved, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException)
            {
                throw new PairingUncertainException("Local trust was saved, but pairing was interrupted; check the other device.", ex);
            }
        }
        finally
        {
            approval.Cancel();
            _ = ObserveCompletionAsync(decision);
            _ = ObserveCompletionAsync(remote);
        }
    }

    private static async Task ObserveCompletionAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception) { /* A concurrent wait can fail after the operation has already ended. */ }
    }

    private static byte[] Commit(bool host, byte[] transcript, byte[] nonce) =>
        SHA256.HashData([.."storage-pairing/1 commitment\0"u8, host ? (byte)1 : (byte)2, ..transcript, ..nonce]);

    private static byte[] EncodeName(string value)
    {
        if (value.Length is 0 or > MaxNameBytes || !IsDisplayName(value) || Utf8.GetByteCount(value) > MaxNameBytes)
            throw new ArgumentException("Invalid pairing display name.", nameof(value));
        return Utf8.GetBytes(value);
    }

    private static bool IsDisplayName(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.AsSpan().Trim().Length != value.Length) return false;
        foreach (var rune in value.EnumerateRunes())
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) return false;
        return true;
    }

    private static string DecodeName(ReadOnlySpan<byte> payload)
    {
        if (payload[0] != payload.Length - 1) throw new InvalidDataException("Invalid pairing display name length.");
        try
        {
            var name = Utf8.GetString(payload[1..]);
            if (!IsDisplayName(name)) throw new InvalidDataException("Invalid pairing display name.");
            return name;
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("Invalid pairing display name encoding.", ex);
        }
    }

    private static async Task WriteAsync(SslStream stream, Frame type, byte[] payload, CancellationToken ct)
    {
        byte[] frame = [(byte)type, checked((byte)payload.Length), ..payload];
        try { await stream.WriteAsync(frame, ct).ConfigureAwait(false); }
        finally { if (type == Frame.QrProof) CryptographicOperations.ZeroMemory(frame); }
    }

    private static Task<byte[]> ReadDigestAsync(SslStream stream, Frame expected, CancellationToken ct) =>
        ReadAsync(stream, expected, DigestBytes, DigestBytes, ct);

    private static async Task ReadApprovalAsync(SslStream stream, Frame expected, CancellationToken ct) =>
        _ = await ReadAsync(stream, expected, 0, 0, ct).ConfigureAwait(false);

    private static async Task<byte[]> ReadAsync(SslStream stream, Frame expected, int minimum, int maximum, CancellationToken ct)
    {
        var header = new byte[2];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        var type = (Frame)header[0];
        var length = header[1];
        if (type == Frame.Rejected && length == 0 && expected is Frame.JoinApproved or Frame.HostSaved)
            throw new PeerDeclinedException();
        if (type != expected || length < minimum || length > maximum)
            throw new InvalidDataException("Unexpected pairing message type or size.");
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        return payload;
    }
}
