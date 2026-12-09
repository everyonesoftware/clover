using System.Buffers.Binary;
using System.Text;

namespace Clover.Service.Pairing;
// SharingOff (00) is retained for reading replies from older peers.
internal enum DeviceOverviewStatus : byte { SharingOff, Snapshot, InventoryUnavailable }
internal sealed record DeviceHardware(string? Model, string? Os, string? Architecture, string? Processor,
    ushort LogicalProcessors, long StorageTotal, long StorageFree, long Ram, IReadOnlyList<string>? Sensors);
internal sealed record DeviceOverviewReply(DeviceOverviewStatus Status, DeviceHardware? Hardware = null);
internal static class DeviceOverviewWire
{
    internal const int Port = 48556;
    private const int MaxPayload = 8192, MaxString = 256, MaxSensors = 32;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static byte[] Request(Guid network)
    {
        var request = new byte[17];
        request[0] = 1;
        network.TryWriteBytes(request.AsSpan(1), bigEndian: true, out _);
        return request;
    }

    internal static async Task<DeviceOverviewReply> ReadAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[3];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        var status = (DeviceOverviewStatus)header[0];
        int len = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(1));
        if (!Enum.IsDefined(status) || len > MaxPayload || (status != DeviceOverviewStatus.Snapshot && len != 0)) throw Invalid();
        var payload = new byte[len];
        await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        if (await stream.ReadAsync(header.AsMemory(0, 1), ct).ConfigureAwait(false) != 0) throw Invalid();
        return new(status, status == DeviceOverviewStatus.Snapshot ? Decode(payload) : null);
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

    internal static byte[] Encode(DeviceOverviewReply reply)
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
        return bytes;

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
