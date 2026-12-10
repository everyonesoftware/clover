using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Clover.Service.Pairing;

internal sealed record PairedLanStatement(string Pin, long Sequence, string Name, IPAddress[] Addresses,
    string[] Neighbors, byte[] Packet, int BodyLength)
{
    internal bool SameBody(PairedLanStatement other) =>
        Packet.AsSpan(0, BodyLength).SequenceEqual(other.Packet.AsSpan(0, other.BodyLength));
}

internal static class PairedLanCodec
{
    internal const int PacketLimit = 8192, RoomLimit = 16, BundleLimit = 1 + RoomLimit * (2 + PacketLimit);
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal static string Pin(X509Certificate identity) => identity.GetCertHashString(HashAlgorithmName.SHA256);
    internal static bool ValidPin(string pin) => pin.Length == 64 && pin.Any(c => c != '0') &&
        pin.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');
    internal static IPAddress[] OrderAddresses(IEnumerable<IPAddress> addresses) => addresses.Distinct()
        .OrderBy(a => Convert.ToHexString(a.GetAddressBytes()), StringComparer.Ordinal).ToArray();

    internal static PairedLanStatement Sign(X509Certificate2 identity, long sequence, string name,
        IEnumerable<IPAddress> addresses, IEnumerable<string> neighbors)
    {
        var der = identity.RawData;
        var addrs = OrderAddresses(addresses);
        var pins = neighbors.Order(StringComparer.Ordinal).ToArray();
        if (sequence <= 0 || der.Length is < 1 or > 4096 || !PairingState.IsPeerName(name) || addrs.Length > 4 ||
            pins.Length > RoomLimit || pins.Any(p => !ValidPin(p) || p == Pin(identity)) || pins.Distinct().Count() != pins.Length ||
            addrs.Any(a => !PairingLanStatementSecurity.ValidAddress(a))) throw Invalid();

        using var stream = new MemoryStream();
        stream.Write("CLP1"u8);
        Span<byte> number = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(number, sequence);
        stream.Write(number);
        WriteU16(stream, der.Length);
        stream.Write(der);
        var utf = Utf8.GetBytes(name);
        stream.WriteByte((byte)utf.Length);
        stream.Write(utf);
        stream.WriteByte((byte)addrs.Length);
        foreach (var address in addrs) stream.Write(address.GetAddressBytes());
        stream.WriteByte((byte)pins.Length);
        foreach (var pin in pins) stream.Write(Convert.FromHexString(pin));
        using var rsa = identity.GetRSAPrivateKey();
        if (rsa is null || rsa.KeySize < 2048) throw Invalid();
        var signature = rsa.SignData(stream.GetBuffer().AsSpan(0, (int)stream.Length), HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        WriteU16(stream, signature.Length);
        stream.Write(signature);
        return Decode(stream.GetBuffer().AsSpan(0, (int)stream.Length));
    }

    internal static PairedLanStatement Decode(ReadOnlySpan<byte> packet)
    {
        if (packet.Length > PacketLimit) throw Invalid();
        var reader = new Reader(packet);
        if (!reader.Take(4).SequenceEqual("CLP1"u8)) throw Invalid();
        long sequence = BinaryPrimitives.ReadInt64BigEndian(reader.Take(8));
        int derLength = reader.U16();
        if (sequence <= 0 || derLength is < 1 or > 4096) throw Invalid();
        var der = reader.Take(derLength);
        var author = Convert.ToHexString(SHA256.HashData(der));
        if (!ValidPin(author)) throw Invalid();
        int nameLength = reader.Byte();
        if (nameLength is < 1 or > 128) throw Invalid();
        string name;
        try { name = Utf8.GetString(reader.Take(nameLength)); }
        catch (DecoderFallbackException) { throw Invalid(); }
        if (!PairingState.IsPeerName(name)) throw Invalid();
        int addressCount = reader.Byte();
        if (addressCount > 4) throw Invalid();
        var addresses = new IPAddress[addressCount];
        uint previous = 0;
        for (int i = 0; i < addresses.Length; i++)
        {
            var bytes = reader.Take(4);
            uint key = BinaryPrimitives.ReadUInt32BigEndian(bytes);
            var address = new IPAddress(bytes);
            if (key <= previous || !PairingLanStatementSecurity.ValidAddress(address)) throw Invalid();
            previous = key;
            addresses[i] = address;
        }
        int neighborCount = reader.Byte();
        if (neighborCount > RoomLimit) throw Invalid();
        var neighbors = new string[neighborCount];
        for (int i = 0; i < neighbors.Length; i++)
        {
            var pin = Convert.ToHexString(reader.Take(32));
            if (!ValidPin(pin) || pin == author || (i > 0 && string.CompareOrdinal(neighbors[i - 1], pin) >= 0)) throw Invalid();
            neighbors[i] = pin;
        }
        int bodyLength = reader.Offset;
        var signature = reader.Take(reader.U16());
        if (signature.IsEmpty || reader.Offset != packet.Length) throw Invalid();
        try
        {
            PairingLanStatementSecurity.RequireLeafDer(der);
            using var cert = X509CertificateLoader.LoadCertificate(der);
            using var rsa = cert.GetRSAPublicKey();
            if (!der.SequenceEqual(cert.RawData) || rsa is null || rsa.KeySize < 2048 ||
                !rsa.VerifyData(packet[..bodyLength], signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss)) throw Invalid();
        }
        catch (Exception error) when (error is AsnContentException or CryptographicException) { throw Invalid(); }
        return new(author, sequence, name, addresses, neighbors, packet.ToArray(), bodyLength);
    }

    internal static byte[] EncodeBundle(IEnumerable<PairedLanStatement> statements)
    {
        var ordered = statements.OrderBy(s => s.Pin, StringComparer.Ordinal).ToArray();
        ValidateOrder(ordered);
        using var stream = new MemoryStream();
        stream.WriteByte((byte)ordered.Length);
        foreach (var statement in ordered)
        {
            WriteU16(stream, statement.Packet.Length);
            stream.Write(statement.Packet);
        }
        return stream.ToArray();
    }

    internal static PairedLanStatement[] DecodeBundle(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > BundleLimit) throw Invalid();
        var reader = new Reader(bytes);
        var statements = new PairedLanStatement[RequireCount(reader.Byte())];
        for (int i = 0; i < statements.Length; i++) statements[i] = Decode(reader.Take(RequireLength(reader.U16())));
        if (reader.Offset != bytes.Length) throw Invalid();
        ValidateOrder(statements);
        return statements;
    }

    internal static async Task<PairedLanStatement[]> ReadBundleAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[2];
        await stream.ReadExactlyAsync(header.AsMemory(0, 1), ct).ConfigureAwait(false);
        var statements = new PairedLanStatement[RequireCount(header[0])];
        for (int i = 0; i < statements.Length; i++)
        {
            await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
            var packet = new byte[RequireLength(BinaryPrimitives.ReadUInt16BigEndian(header))];
            await stream.ReadExactlyAsync(packet, ct).ConfigureAwait(false);
            statements[i] = Decode(packet);
        }
        ValidateOrder(statements);
        return statements;
    }

    private static int RequireCount(int count) => count is >= 1 and <= RoomLimit ? count : throw Invalid();
    private static int RequireLength(int length) => length is >= 1 and <= PacketLimit ? length : throw Invalid();
    private static InvalidDataException Invalid() => new("Invalid paired LAN statement or bundle.");
    private static void ValidateOrder(PairedLanStatement[] statements)
    {
        RequireCount(statements.Length);
        for (int i = 1; i < statements.Length; i++)
            if (string.CompareOrdinal(statements[i - 1].Pin, statements[i].Pin) >= 0) throw Invalid();
    }
    private static void WriteU16(Stream stream, int value)
    {
        Span<byte> bytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, checked((ushort)value));
        stream.Write(bytes);
    }
    private ref struct Reader(ReadOnlySpan<byte> bytes)
    {
        private readonly ReadOnlySpan<byte> source = bytes;
        internal int Offset { get; private set; }
        internal ReadOnlySpan<byte> Take(int count)
        {
            if (count > source.Length - Offset) throw Invalid();
            var field = source.Slice(Offset, count);
            Offset += count;
            return field;
        }
        internal int Byte() => Take(1)[0];
        internal int U16() => BinaryPrimitives.ReadUInt16BigEndian(Take(2));
    }
}
