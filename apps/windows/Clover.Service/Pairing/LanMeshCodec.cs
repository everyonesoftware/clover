using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Clover.Service.Pairing;

internal sealed record LanMeshMember(string Pin, string Name, IPAddress Address);

internal sealed class LanMeshRoster(byte[] packet, string network, uint revision, string adminPin, LanMeshMember[] members)
{
    internal ReadOnlyMemory<byte> Packet => packet;
    internal string Network { get; } = network;
    internal uint Revision { get; } = revision;
    internal string AdminPin { get; } = adminPin;
    internal IReadOnlyList<LanMeshMember> Members { get; } = Array.AsReadOnly(members);
    internal LanMeshMember? Find(string pin) => Members.FirstOrDefault(m => m.Pin == pin);
    internal LanMeshMember Admin => Find(AdminPin)!;
}

internal static class LanMeshCodec
{
    internal const int Limit = 8192;
    internal const string InvitationPrefix = "clover-mesh-v1:";
    internal static readonly int InvitationLimit = InvitationPrefix.Length + ((Limit + 2) / 3) * 4;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal static string Pin(X509Certificate cert) => cert.GetCertHashString(HashAlgorithmName.SHA256);

    internal static LanMeshRoster Create(X509Certificate2 identity, string name, IPAddress address)
    {
        byte[] network;
        do { network = RandomNumberGenerator.GetBytes(16); } while (!NonZero(network));
        return Sign(identity, Convert.ToHexString(network), 1, new LanMeshMember[] { new(Pin(identity), name, address) });
    }

    internal static bool ValidAddress(IPAddress address) => address.GetAddressBytes() is
        [> 0 and < 224, _, _, _] and not ([127, _, _, _] or [169, 254, _, _] or [100, >= 64 and <= 127, _, _]);

    internal static LanMeshRoster Sign(X509Certificate2 identity, string network, uint revision, IEnumerable<LanMeshMember> entries)
    {
        var members = entries.OrderBy(m => m.Pin, StringComparer.Ordinal).ToArray();
        var der = identity.RawData;
        if (members.Length is < 1 or > 16 || der.Length is < 1 or > 4096) throw Invalid();
        using var stream = new MemoryStream();
        stream.Write("CLM1"u8);
        if (network.Length != 32) throw Invalid();
        stream.Write(Convert.FromHexString(network));
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(number, revision);
        stream.Write(number);
        BinaryPrimitives.WriteUInt16BigEndian(number, (ushort)der.Length);
        stream.Write(number[..2]);
        stream.Write(der);
        stream.WriteByte((byte)members.Length);
        foreach (var member in members)
        {
            if (member.Pin.Length != 64 || !ValidName(member.Name) || !ValidAddress(member.Address)) throw Invalid();
            var name = Utf8.GetBytes(member.Name);
            stream.Write(Convert.FromHexString(member.Pin));
            stream.WriteByte((byte)name.Length);
            stream.Write(name);
            stream.Write(member.Address.GetAddressBytes());
        }
        using var key = identity.GetRSAPrivateKey();
        if (key is null || key.KeySize < 2048) throw Invalid();
        byte[] signature = key.SignData(stream.ToArray(), HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        if (stream.Length + 2 + signature.Length > Limit) throw Invalid();
        BinaryPrimitives.WriteUInt16BigEndian(number, (ushort)signature.Length);
        stream.Write(number[..2]);
        stream.Write(signature);
        return Decode(stream.ToArray());
    }

    internal static LanMeshRoster Decode(ReadOnlySpan<byte> packet)
    {
        if (packet.Length > Limit) throw Invalid();
        var reader = new Reader(packet);
        if (!reader.Take(4).SequenceEqual("CLM1"u8)) throw Invalid();
        var network = reader.Take(16);
        uint revision = BinaryPrimitives.ReadUInt32BigEndian(reader.Take(4));
        int derLength = reader.U16();
        if (!NonZero(network) || revision == 0 || derLength is < 1 or > 4096) throw Invalid();
        var der = reader.Take(derLength);
        var members = new LanMeshMember[reader.Byte()];
        if (members.Length is < 1 or > 16) throw Invalid();
        string? previous = null;
        for (int i = 0; i < members.Length; i++)
        {
            var digest = reader.Take(32);
            var pin = Convert.ToHexString(digest);
            if (!NonZero(digest) || string.CompareOrdinal(previous, pin) >= 0) throw Invalid();
            previous = pin;
            int nameLength = reader.Byte();
            if (nameLength is < 1 or > 128) throw Invalid();
            string name;
            try { name = Utf8.GetString(reader.Take(nameLength)); }
            catch (DecoderFallbackException) { throw Invalid(); }
            var address = new IPAddress(reader.Take(4));
            if (!ValidName(name) || !ValidAddress(address)) throw Invalid();
            members[i] = new(pin, name, address);
        }
        int bodyLength = reader.Offset;
        var signature = reader.Take(reader.U16());
        if (reader.Offset != packet.Length) throw Invalid();
        try
        {
            var certificate = new AsnReader(der.ToArray(), AsnEncodingRules.DER);
            RequireDer(certificate.ReadSequence(), depth: 0);
            certificate.ThrowIfNotEmpty();
            using var cert = X509CertificateLoader.LoadCertificate(der);
            using var rsa = cert.GetRSAPublicKey();
            var admin = Pin(cert);
            if (!der.SequenceEqual(cert.RawData) || rsa is null || rsa.KeySize < 2048 || !members.Any(m => m.Pin == admin) ||
                !rsa.VerifyData(packet[..bodyLength], signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss)) throw Invalid();
            return new(packet.ToArray(), Convert.ToHexString(network), revision, admin, members);
        }
        catch (Exception error) when (error is AsnContentException or CryptographicException) { throw Invalid(); }
    }

    // The certificate provider may accept BER. Require DER framing, sizes and
    // SET ordering independently before hashing or verifying the exact leaf bytes.
    private static void RequireDer(AsnReader reader, int depth)
    {
        if (depth > 16) throw Invalid();
        while (reader.HasData)
        {
            var tag = reader.PeekTag();
            if (tag.IsConstructed)
            {
                if (tag.HasSameClassAndValue(Asn1Tag.SetOf)) RequireDer(reader.ReadSetOf(), depth + 1);
                else if (tag.TagClass != TagClass.Universal || tag.HasSameClassAndValue(Asn1Tag.Sequence))
                    RequireDer(reader.ReadSequence(tag), depth + 1);
                else throw Invalid();
            }
            else if (tag.TagClass == TagClass.Universal)
            {
                switch ((UniversalTagNumber)tag.TagValue)
                {
                    case UniversalTagNumber.Integer: _ = reader.ReadIntegerBytes(); break;
                    case UniversalTagNumber.ObjectIdentifier: _ = reader.ReadObjectIdentifier(); break;
                    case UniversalTagNumber.Boolean: _ = reader.ReadBoolean(); break;
                    case UniversalTagNumber.BitString: _ = reader.ReadBitString(out _); break;
                    case UniversalTagNumber.Null: reader.ReadNull(); break;
                    default: _ = reader.ReadEncodedValue(); break;
                }
            }
            else _ = reader.ReadEncodedValue();
        }
    }

    internal static string Export(LanMeshRoster roster) => InvitationPrefix + Convert.ToBase64String(roster.Packet.Span);

    internal static LanMeshRoster Import(string text)
    {
        if (text.Length > InvitationLimit || !text.StartsWith(InvitationPrefix, StringComparison.Ordinal)) throw Invalid();
        var encoded = text.AsSpan(InvitationPrefix.Length);
        Span<byte> packet = stackalloc byte[Limit];
        if (!Convert.TryFromBase64Chars(encoded, packet, out int length) ||
            !encoded.SequenceEqual(Convert.ToBase64String(packet[..length]))) throw Invalid();
        return Decode(packet[..length]);
    }

    private static bool ValidName(string name) => !string.IsNullOrWhiteSpace(name) && name == name.Trim() &&
        Utf8.GetByteCount(name) <= 128 && !name.EnumerateRunes().Any(r => Rune.GetUnicodeCategory(r) is
            UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);

    private static bool NonZero(ReadOnlySpan<byte> bytes) => bytes.IndexOfAnyExcept((byte)0) >= 0;
    private static InvalidDataException Invalid() => new("The LAN mesh roster or invitation is invalid.");

    private ref struct Reader
    {
        private readonly ReadOnlySpan<byte> bytes;
        internal Reader(ReadOnlySpan<byte> bytes) => this.bytes = bytes;
        internal int Offset { get; private set; }
        internal ReadOnlySpan<byte> Take(int count)
        {
            if (count > bytes.Length - Offset) throw Invalid();
            var result = bytes.Slice(Offset, count);
            Offset += count;
            return result;
        }
        internal byte Byte() => Take(1)[0];
        internal ushort U16() => BinaryPrimitives.ReadUInt16BigEndian(Take(2));
    }
}
