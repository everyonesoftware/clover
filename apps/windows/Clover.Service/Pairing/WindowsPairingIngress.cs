using System.Buffers.Binary;
using System.Net;
using System.Runtime.InteropServices;

namespace Clover.Service.Pairing;

internal static class WindowsPairingIngress
{
    // MIB_IPINTERFACE_ROW from netioapi.h. ADDRESS_FAMILY is USHORT,
    // NET_LUID is 8-byte aligned, and WeakHostReceive is a one-byte BOOLEAN.
    [StructLayout(LayoutKind.Explicit, Size = 168)]
    private struct InterfaceRow
    {
        [FieldOffset(0)] internal ushort Family;
        [FieldOffset(8)] internal ulong Luid;
        [FieldOffset(16)] internal uint Index;
        [FieldOffset(43)] internal byte WeakHostReceive;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InterfaceTable
    {
        internal int Count;
        internal InterfaceRow First;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetIpInterfaceTable(ushort family, out nint table);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern void FreeMibTable(nint table);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetBestInterface(uint destination, out uint index);

    internal static bool HasTailRoute(PairingEndpoint endpoint, IPAddress peer) =>
        endpoint.Mode == PairingMode.Tailscale &&
        PairingNetwork.IsTailscaleDevice(peer) && !peer.Equals(endpoint.Scope.Address) &&
        UsesBestIPv4Interface(endpoint.Scope.InterfaceIndex, peer);

    internal static bool UsesBestIPv4Interface(int expected, IPAddress peer) => OperatingSystem.IsWindows() &&
        peer.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
        GetBestInterface(BinaryPrimitives.ReadUInt32LittleEndian(peer.GetAddressBytes()), out uint index) == 0 &&
        index == expected;

    // IP_UNICAST_IF restricts egress only. With strong receive on all other
    // interfaces, a packet for this exact bound local IP cannot arrive on them.
    // Do not change machine settings or rely on TCP exposing the ingress index.
    internal static bool IsIsolated(int selected) => IsIsolated(selected, ReadIPv4Interfaces());

    internal static bool IsIsolated(int selected, IReadOnlyList<(uint Index, bool WeakReceive)> interfaces) =>
        selected > 0 && interfaces.Count(row => row.Index == selected) == 1 &&
        interfaces.All(row => row.Index == selected || !row.WeakReceive);

    internal static IReadOnlyList<(uint Index, bool WeakReceive)> ReadIPv4Interfaces()
    {
        const ushort IPv4 = 2;
        if (!OperatingSystem.IsWindows() || GetIpInterfaceTable(IPv4, out nint table) != 0 || table == 0) return [];
        try
        {
            int count = Marshal.ReadInt32(table);
            if (count is < 1 or > 4096) return [];
            var result = new (uint, bool)[count];
            int start = Marshal.OffsetOf<InterfaceTable>(nameof(InterfaceTable.First)).ToInt32();
            int size = Marshal.SizeOf<InterfaceRow>();
            for (int i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<InterfaceRow>(table + start + i * size);
                if (row.Family != IPv4 || row.Luid == 0 || row.Index == 0 || row.WeakHostReceive > 1) return [];
                result[i] = (row.Index, row.WeakHostReceive != 0);
            }
            return result;
        }
        finally { FreeMibTable(table); }
    }
}