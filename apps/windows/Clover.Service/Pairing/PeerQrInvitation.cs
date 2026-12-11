using System.Globalization;
using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using ZXing;
using ZXing.Common;
using ZXing.QrCode;
using ZXing.QrCode.Internal;

namespace Clover.Service.Pairing;

internal readonly record struct PeerQrEndpoint(PairingMode Mode, IPAddress Address, int Port)
{
    internal bool Eligible => Port is >= 1 and <= 65535 && Mode == PairingMode.Lan && PeerQrInvitation.EligibleLan(Address);
}

// A disposable, in-memory credential; never expose an invitation through ToString().
internal sealed class PeerQrInvitation : IDisposable
{
    private const string Prefix = "clover-peer-qr-v1";
    private readonly byte[] secret;
    private int claimed;
    internal string Fingerprint { get; }
    internal long Expiry { get; }
    internal IReadOnlyList<PeerQrEndpoint> Endpoints { get; }

    private PeerQrInvitation(string fingerprint, long expiry, byte[] secret, IReadOnlyList<PeerQrEndpoint> endpoints) =>
        (Fingerprint, Expiry, this.secret, Endpoints) = (fingerprint, expiry, secret, endpoints);

    internal static bool EligibleLan(IPAddress address) => PairingLanScope.TryCreate(address, 31, 1, out _);

    internal static PeerQrInvitation Issue(string pin, IReadOnlyList<PeerQrEndpoint> endpoints, DateTimeOffset now) =>
        new(pin, now.ToUnixTimeSeconds() + 120, RandomNumberGenerator.GetBytes(32), endpoints);

    internal static PeerQrInvitation Parse(string text, DateTimeOffset now)
    {
        static InvalidDataException Invalid() => new("Invalid or expired pairing QR code.");
        if (text.Length > 400 || text.Any(c => c > 127)) throw Invalid();
        var fields = text.Split(':');
        var time = now.ToUnixTimeSeconds();
        if (fields is not [Prefix, var pin, var expires, var proof, var addresses] || !Hex(pin) || !Hex(proof) ||
            !Decimal(expires, out long expiry) || expiry <= time || expiry - time > 150) throw Invalid();
        var endpoints = new List<PeerQrEndpoint>();
        var records = addresses.Split(',');
        if (records.Length > 8) throw Invalid();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string entry in records)
        {
            if (entry.Split('@') is not ["L" or "T", var ip, var digits] ||
                !IPAddress.TryParse(ip, out var address) || address.ToString() != ip ||
                !Decimal(digits, out long port) || port is < 1 or > 65535 || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || !seen.Add(entry)) throw Invalid();
            if (entry[0] != 'L') continue; // Reserved legacy record; never a connection candidate.
            var endpoint = new PeerQrEndpoint(PairingMode.Lan, address, (int)port);
            if (!endpoint.Eligible) throw Invalid();
            endpoints.Add(endpoint);
        }
        if (endpoints.Count == 0) throw Invalid();
        return new(pin, expiry, Convert.FromHexString(proof), endpoints);
    }

    internal BitMatrix Render()
    {
        string endpoints = string.Join(',', Endpoints.Where(e => e.Eligible).Select(e => string.Create(CultureInfo.InvariantCulture,
            $"L@{e.Address}@{e.Port}")));
        string payload = string.Create(CultureInfo.InvariantCulture, $"{Prefix}:{Fingerprint}:{Expiry}:{Convert.ToHexString(secret)}:{endpoints}");
        return new QRCodeWriter().encode(payload, BarcodeFormat.QR_CODE, 0, 0,
            new Dictionary<EncodeHintType, object> { [EncodeHintType.MARGIN] = 4, [EncodeHintType.ERROR_CORRECTION] = ErrorCorrectionLevel.M });
    }

    internal byte[] CopyProof(DateTimeOffset now) => Live(now) ? (byte[])secret.Clone() :
        throw new AuthenticationException("The pairing QR code expired.");

    internal bool TryClaim(ReadOnlySpan<byte> proof, DateTimeOffset now, Func<bool> admit) =>
        CryptographicOperations.FixedTimeEquals(secret, proof) && Live(now) && admit() &&
        Interlocked.CompareExchange(ref claimed, 1, 0) == 0;

    internal bool Live(DateTimeOffset now) => now.ToUnixTimeSeconds() < Expiry;

    private static bool Hex(string value) => value is { Length: 64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');

    private static bool Decimal(string value, out long number) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number > 0 &&
        number.ToString(CultureInfo.InvariantCulture) == value;

    public void Dispose()
    {
        Interlocked.Exchange(ref claimed, 1);
        CryptographicOperations.ZeroMemory(secret);
    }
}