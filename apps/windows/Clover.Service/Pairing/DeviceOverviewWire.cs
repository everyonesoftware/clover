using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace Clover.Service.Pairing;
// SharingOff (00) is retained for reading replies from older peers.
internal enum DeviceOverviewStatus : byte { SharingOff, Snapshot, InventoryUnavailable }
internal sealed record DeviceHardware(string? Model, string? Os, string? Architecture, string? Processor,
    ushort LogicalProcessors, long StorageTotal, long StorageFree, long Ram, IReadOnlyList<string>? Sensors);
internal sealed record DeviceRouteOffer(PairingMode Mode, IPAddress Address)
{
    internal bool Eligible => Mode == PairingMode.Lan && PairingLanScope.TryCreate(Address, 31, 1, out _);

    internal static IOrderedEnumerable<DeviceRouteOffer> Ordered(IEnumerable<DeviceRouteOffer> items) =>
        items.OrderBy(x => x.Mode == PairingMode.Lan ? 1 : 2)
            .ThenBy(x => BinaryPrimitives.ReadUInt32BigEndian(x.Address.GetAddressBytes()));
}
internal sealed record DeviceOverviewReply(DeviceOverviewStatus Status, DeviceHardware? Hardware = null,
    IReadOnlyList<DeviceRouteOffer>? Offers = null, ConnectionRoute? RouteUsed = null,
    IReadOnlyList<ConnectionRoute>? Unavailable = null);
internal static class DeviceOverviewWire
{
    internal const int Port = PairingDiscovery.OverviewPort;
    private const int MaxPayload = 8192, MaxString = 256, MaxSensors = 32;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static byte[] Request(Guid network, bool health = false)
    {
        var request = new byte[17];
        request[0] = health ? (byte)2 : (byte)1;
        network.TryWriteBytes(request.AsSpan(1), bigEndian: true, out _);
        return request;
    }

    internal static async Task<DeviceOverviewReply> ReadAsync(Stream stream, CancellationToken ct, bool version2 = false)
    {
        var header = new byte[3];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        var status = (DeviceOverviewStatus)header[0];
        int len = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(1));
        if (!Enum.IsDefined(status) || len > MaxPayload || (status != DeviceOverviewStatus.Snapshot && len != 0)) throw Invalid();
        var payload = new byte[len];
        await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        DeviceRouteOffer[]? offers = null;
        if (version2)
        {
            await stream.ReadExactlyAsync(header.AsMemory(0, 1), ct).ConfigureAwait(false);
            int count = header[0];
            if (count > 8) throw Invalid();
            offers = new DeviceRouteOffer[count];
            var bytes = new byte[5];
            for (int i = 0; i < count; i++)
            {
                await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
                var mode = bytes[0] switch { 1 => PairingMode.Lan, 2 => PairingMode.Retired, _ => throw Invalid() };
                var option = new DeviceRouteOffer(mode, new IPAddress(bytes.AsSpan(1)));
                if (mode == PairingMode.Lan && !option.Eligible) throw Invalid();
                offers[i] = option;
            }
            if (offers.Distinct().Count() != count || !offers.SequenceEqual(DeviceRouteOffer.Ordered(offers))) throw Invalid();
            offers = offers.Where(offer => offer.Mode == PairingMode.Lan).ToArray();
        }
        if (await stream.ReadAsync(header.AsMemory(0, 1), ct).ConfigureAwait(false) != 0) throw Invalid();
        return new(status, status == DeviceOverviewStatus.Snapshot ? Decode(payload) : null, offers);
    }

    private static DeviceHardware Decode(byte[] payload)
    {
        int position = 0;
        string? model = Text(), os = Text(), arch = Text(), cpu = Text();
        ushort cores = BinaryPrimitives.ReadUInt16BigEndian(Take(2));
        long total = Number(), free = Number(), ram = Number();
        CheckSizes(total, free, ram);
        int count = Take(1)[0];
        string[]? sensors = null;
        if (count != 255)
        {
            if (count > MaxSensors) throw Invalid();
            sensors = new string[count];
            for (int i = 0; i < count; i++) sensors[i] = Text() ?? throw Invalid();
        }
        if (position != payload.Length) throw Invalid();
        return new(model, os, arch, cpu, cores, total, free, ram, sensors);

        ReadOnlySpan<byte> Take(int n)
        {
            if (n > payload.Length - position) throw Invalid();
            var result = payload.AsSpan(position, n);
            position += n;
            return result;
        }
        long Number() => BinaryPrimitives.ReadInt64BigEndian(Take(8));
        string? Text()
        {
            int size = BinaryPrimitives.ReadUInt16BigEndian(Take(2));
            if (size == 0) return null;
            if (size > MaxString) throw Invalid();
            string value;
            try { value = Utf8.GetString(Take(size)); }
            catch (DecoderFallbackException error) { throw new InvalidDataException("Invalid overview text encoding.", error); }
            return HasControls(value) ? throw Invalid() : value;
        }
    }

    internal static byte[] Encode(DeviceOverviewReply reply, bool version2 = false)
    {
        if (!Enum.IsDefined(reply.Status) || (reply.Status == DeviceOverviewStatus.Snapshot) != (reply.Hardware is not null)) throw Invalid();
        using var frame = new MemoryStream();
        frame.WriteByte((byte)reply.Status);
        Short(0);
        if (reply.Hardware is { } d)
        {
            CheckSizes(d.StorageTotal, d.StorageFree, d.Ram);
            Text(d.Model); Text(d.Os); Text(d.Architecture); Text(d.Processor);
            Short(d.LogicalProcessors);
            Number(d.StorageTotal); Number(d.StorageFree); Number(d.Ram);
            if (d.Sensors is null) frame.WriteByte(255);
            else
            {
                if (d.Sensors.Count > MaxSensors) throw Invalid();
                frame.WriteByte((byte)d.Sensors.Count);
                foreach (var sensor in d.Sensors)
                {
                    if (string.IsNullOrEmpty(sensor)) throw Invalid();
                    Text(sensor);
                }
            }
        }
        var bytes = frame.ToArray();
        if (bytes.Length - 3 > MaxPayload) throw Invalid();
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(1), (ushort)(bytes.Length - 3));
        return version2 ? AddOffers(bytes, reply.Offers ?? []) : bytes;

        void Short(ushort n) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, n); frame.Write(b); }
        void Number(long n) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteInt64BigEndian(b, n); frame.Write(b); }
        void Text(string? value)
        {
            if (string.IsNullOrEmpty(value)) { Short(0); return; }
            if (SafeLocalText(value) is null) throw Invalid();
            var bytes = Utf8.GetBytes(value);
            Short((ushort)bytes.Length);
            frame.Write(bytes);
        }
    }

    internal static byte[] AddOffers(byte[] frame, IReadOnlyList<DeviceRouteOffer> offers)
    {
        if (offers.Count > 8 || offers.Any(o => !o.Eligible) || offers.Distinct().Count() != offers.Count) throw Invalid();
        var bytes = new byte[frame.Length + 1 + 5 * offers.Count];
        frame.CopyTo(bytes, 0);
        int offset = frame.Length;
        bytes[offset++] = (byte)offers.Count;
        foreach (var option in DeviceRouteOffer.Ordered(offers))
        {
            bytes[offset++] = option.Mode == PairingMode.Lan ? (byte)1 : (byte)2;
            option.Address.GetAddressBytes().CopyTo(bytes, offset);
            offset += 4;
        }
        return bytes;
    }

    internal static string? SafeLocalText(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxString || HasControls(value)) return null;
        try { return Utf8.GetByteCount(value) <= MaxString ? value : null; }
        catch (EncoderFallbackException) { return null; }
    }

    private static bool HasControls(string s) => s.Any(c => c is <= '\u001f' or >= '\u007f' and <= '\u009f' or
        >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069');
    private static void CheckSizes(long total, long free, long ram)
    {
        if (total < 0 || free < 0 || free > total || ram < 0) throw Invalid();
    }
    private static InvalidDataException Invalid() => new("Invalid device overview frame.");
}
