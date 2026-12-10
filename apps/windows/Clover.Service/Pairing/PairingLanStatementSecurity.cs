using System.Formats.Asn1;
using System.Net;

namespace Clover.Service.Pairing;

internal static class PairingLanStatementSecurity
{
    internal static bool ValidAddress(IPAddress address) => address.GetAddressBytes() is
        [> 0 and < 224, _, _, _] and not ([127, _, _, _] or [169, 254, _, _] or [100, >= 64 and <= 127, _, _]);

    internal static void RequireLeafDer(ReadOnlySpan<byte> der)
    {
        var certificate = new AsnReader(der.ToArray(), AsnEncodingRules.DER);
        RequireDer(certificate.ReadSequence(), depth: 0);
        certificate.ThrowIfNotEmpty();
    }

    // The certificate provider may accept BER. Require DER framing, sizes and
    // SET ordering independently before hashing or verifying the exact leaf bytes.
    private static void RequireDer(AsnReader reader, int depth)
    {
        if (depth > 16) throw new InvalidDataException("Invalid canonical leaf DER.");
        while (reader.HasData)
        {
            var tag = reader.PeekTag();
            if (tag.IsConstructed)
            {
                if (tag.HasSameClassAndValue(Asn1Tag.SetOf)) RequireDer(reader.ReadSetOf(), depth + 1);
                else if (tag.TagClass != TagClass.Universal || tag.HasSameClassAndValue(Asn1Tag.Sequence))
                    RequireDer(reader.ReadSequence(tag), depth + 1);
                else throw new InvalidDataException("Invalid canonical leaf DER.");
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

}
