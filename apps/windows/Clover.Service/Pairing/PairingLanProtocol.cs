using System.Globalization;
using System.Text;

namespace Clover.Service.Pairing;

// A hint protocol, not authentication. Equal-sized requests and replies avoid
// byte amplification. Peer packets carry only a public certificate digest as a candidate hint.
internal static class PairingLanProtocol
{
    private const int NameOffset = 23;
    private const int MaxNameBytes = 64;
    private const byte CapabilityVersion = 4;
    private const byte AcceptsIncomingFlag = 0x80;
    internal const int PacketSize = NameOffset + MaxNameBytes;
    internal const int PeerPacketSize = PacketSize + 32;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static byte[] Query(Guid nonce) => Packet(1, nonce);

    internal static byte[] PeerQuery(Guid nonce, bool tailnet = false) => Packet(1, nonce, version: tailnet ? (byte)3 : (byte)2);
    internal static byte[] CapabilityQuery(Guid nonce) => Packet(1, nonce, CapabilityVersion);
    internal static byte[] PeerReply(Guid nonce, string name, string fingerprint, bool tailnet = false)
        => PeerReply(nonce, name, fingerprint, tailnet ? (byte)3 : (byte)2);

    internal static byte[] CapabilityReply(Guid nonce, string name, string fingerprint, bool acceptsIncomingPairing)
    {
        var packet = PeerReply(nonce, name, fingerprint, CapabilityVersion);
        if (acceptsIncomingPairing) packet[22] |= AcceptsIncomingFlag;
        return packet;
    }

    private static byte[] PeerReply(Guid nonce, string name, string fingerprint, byte version)
    {
        var packet = Packet(2, nonce, version);
        packet[22] = (byte)StrictUtf8.GetBytes(name.AsSpan(), packet.AsSpan(NameOffset, MaxNameBytes));
        if (Convert.FromHexString(fingerprint, packet.AsSpan(PacketSize), out _, out int written) !=
            System.Buffers.OperationStatus.Done || written != 32) throw new ArgumentException("Invalid peer digest.", nameof(fingerprint));
        return packet;
    }
    internal static bool TryReadPeerQuery(ReadOnlySpan<byte> packet, out Guid nonce, bool tailnet = false) =>
        TryReadQuery(packet, out nonce, version: tailnet ? (byte)3 : (byte)2);
    internal static bool TryReadCapabilityQuery(ReadOnlySpan<byte> packet, out Guid nonce) =>
        TryReadQuery(packet, out nonce, CapabilityVersion);
    internal static bool TryReadPeerReply(ReadOnlySpan<byte> packet, Guid nonce, out string name, out string fingerprint, bool tailnet = false)
        => TryReadPeerReply(packet, nonce, out name, out fingerprint, tailnet ? (byte)3 : (byte)2);

    internal static bool TryReadCapabilityReply(ReadOnlySpan<byte> packet, Guid nonce, out string name,
        out string fingerprint, out bool acceptsIncomingPairing)
    {
        acceptsIncomingPairing = false;
        if (!TryReadPeerReply(packet, nonce, out name, out fingerprint, CapabilityVersion)) return false;
        acceptsIncomingPairing = (packet[22] & AcceptsIncomingFlag) != 0;
        return true;
    }

    private static bool TryReadPeerReply(ReadOnlySpan<byte> packet, Guid nonce, out string name, out string fingerprint, byte version)
    {
        fingerprint = "";
        if (!TryReadReply(packet, nonce, out name, version) || !packet[PacketSize..].ContainsAnyExcept((byte)0)) return false;
        fingerprint = Convert.ToHexString(packet[PacketSize..]);
        return true;
    }

    internal static byte[] Reply(Guid nonce, string name)
    {
        var packet = Packet(2, nonce);
        packet[22] = (byte)StrictUtf8.GetBytes(name.AsSpan(), packet.AsSpan(NameOffset));
        return packet;
    }

    internal static bool TryReadQuery(ReadOnlySpan<byte> packet, out Guid nonce) => TryReadQuery(packet, out nonce, version: 1);

    private static bool TryReadQuery(ReadOnlySpan<byte> packet, out Guid nonce, byte version)
    {
        nonce = default;
        if (!HasHeader(packet, 1, version) || packet[22..].ContainsAnyExcept((byte)0)) return false;
        nonce = new Guid(packet.Slice(6, 16), bigEndian: true);
        return nonce != Guid.Empty;
    }

    internal static bool TryReadReply(ReadOnlySpan<byte> packet, Guid nonce, out string name) => TryReadReply(packet, nonce, out name, version: 1);

    private static bool TryReadReply(ReadOnlySpan<byte> packet, Guid nonce, out string name, byte version)
    {
        name = "";
        if (!HasHeader(packet, 2, version) || new Guid(packet.Slice(6, 16), bigEndian: true) != nonce) return false;
        int length = version == CapabilityVersion ? packet[22] & ~AcceptsIncomingFlag : packet[22];
        if (length is < 1 or > MaxNameBytes || packet[(NameOffset + length)..PacketSize].ContainsAnyExcept((byte)0)) return false;
        try
        {
            var decoded = StrictUtf8.GetString(packet.Slice(NameOffset, length));
            if (DisplayName(decoded) != decoded) return false;
            name = decoded;
            return true;
        }
        catch (DecoderFallbackException) { return false; }
    }

    internal static string DisplayName(string name)
    {
        var text = new StringBuilder();
        int bytes = 0;
        bool addSpace = false;
        foreach (var rune in name.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune) || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format)
            {
                addSpace = bytes != 0;
                continue;
            }
            int length = rune.Utf8SequenceLength + (addSpace ? 1 : 0);
            if (bytes + length > MaxNameBytes) break;
            if (addSpace) text.Append(' ');
            text.Append(rune.ToString());
            bytes += length;
            addSpace = false;
        }
        return bytes == 0 ? "Clover device" : text.ToString();
    }

    private static byte[] Packet(byte kind, Guid nonce, byte version = 1)
    {
        var bytes = new byte[version != 1 ? PeerPacketSize : PacketSize];
        "STPD"u8.CopyTo(bytes);
        bytes[4] = version;
        bytes[5] = kind;
        nonce.TryWriteBytes(bytes.AsSpan(6, 16), bigEndian: true, out _);
        return bytes;
    }

    private static bool HasHeader(ReadOnlySpan<byte> packet, byte kind, byte version) =>
        packet.Length == (version != 1 ? PeerPacketSize : PacketSize) && packet[..4].SequenceEqual("STPD"u8) &&
        packet[4] == version && packet[5] == kind;
}
