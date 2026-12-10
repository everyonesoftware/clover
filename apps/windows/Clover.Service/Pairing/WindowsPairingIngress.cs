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

    [StructLayout(LayoutKind.Sequential, Size = 56)]
    private struct ForwardRow
    {
        internal uint Destination, Mask, Policy, NextHop, Interface;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetBestRoute(uint destination, uint source, out ForwardRow route);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void RouteCallback(nint context, nint row, int notificationType);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint NotifyRouteChange2(ushort family, RouteCallback callback, nint context, byte initial, out nint handle);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint CancelMibChangeNotify2(nint handle);

    internal static RouteWatch? WatchRoutes(Action<int> changed) => OperatingSystem.IsWindows() ? new(changed) : null;

    internal sealed class RouteWatch : IDisposable
    {
        private readonly RouteCallback callback;
        private nint handle;

        internal RouteWatch(Action<int> changed)
        {
            callback = (_, row, _) =>
            {
                if (row == 0) return;
                // MIB_IPFORWARD_ROW2 begins with NET_LUID (8 bytes), then NET_IFINDEX.
                try { changed(Marshal.ReadInt32(row, sizeof(ulong))); }
                catch (Exception) { /* Never let managed exceptions cross the callback ABI. */ }
            };
            if (NotifyRouteChange2(2, callback, 0, 0, out handle) != 0) handle = 0;
        }

        internal bool Registered => handle != 0;

        public void Dispose()
        {
            nint active = Interlocked.Exchange(ref handle, 0);
            if (active != 0 && CancelMibChangeNotify2(active) != 0)
                GCHandle.Alloc(callback); // Retain the callback thunk if the OS unexpectedly kept the registration.
            GC.KeepAlive(callback);
        }
    }

    internal static bool UsesExactIPv4Route(PairingLanScope scope, IPAddress peer)
    {
        if (!OperatingSystem.IsWindows() || scope.InterfaceIndex <= 0 ||
            peer.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
            scope.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return false;
        uint target = BinaryPrimitives.ReadUInt32LittleEndian(peer.GetAddressBytes());
        uint source = BinaryPrimitives.ReadUInt32LittleEndian(scope.Address.GetAddressBytes());
        return GetBestRoute(target, source, out var route) == 0 && route.Destination == target &&
            route.Mask == uint.MaxValue && route.NextHop == 0 && route.Interface == scope.InterfaceIndex &&
            UsesBestIPv4Interface(scope.InterfaceIndex, peer);
    }

    [StructLayout(LayoutKind.Explicit, Size = 28)] // SOCKADDR_INET
    private struct IPv4Address
    {
        [FieldOffset(0)] internal ushort Family;
        [FieldOffset(4)] internal uint Address;
    }

    [StructLayout(LayoutKind.Explicit, Size = 104)] // MIB_IPFORWARD_ROW2
    private struct IPv4Route
    {
        [FieldOffset(8)] internal uint Interface;
        [FieldOffset(12)] internal IPv4Address Prefix;
        [FieldOffset(40)] internal byte PrefixLength;
        [FieldOffset(44)] internal IPv4Address NextHop;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetBestRoute2(nint luid, uint index, in IPv4Address source,
        in IPv4Address destination, uint options, out IPv4Route route, out IPv4Address bestSource);

    internal static bool UsesOnLinkIPv4Route(PairingLanScope scope, IPAddress peer)
    {
        bool tunnel = PairingNetwork.IsCanonicalTailscaleDevice(scope.Address);
        if (!OperatingSystem.IsWindows() || scope.InterfaceIndex <= 0 ||
            peer.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
            scope.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
            (tunnel ? !PairingNetwork.IsCanonicalTailscaleDevice(peer) :
                !scope.ContainsHost(peer) && !peer.Equals(scope.Broadcast))) return false;
        var source = Address(scope.Address);
        var target = Address(peer);
        if (GetBestRoute2(0, (uint)scope.InterfaceIndex, in source, in target, 0, out var route, out var chosen) != 0 ||
            route.Interface != scope.InterfaceIndex || chosen.Family != 2 || chosen.Address != source.Address ||
            route.Prefix.Family != 2 || route.NextHop.Family is not (0 or 2) || route.NextHop.Address != 0 ||
            route.PrefixLength is 0 or > 32 || (tunnel && route.PrefixLength != 32)) return false;
        uint mask = uint.MaxValue << (32 - route.PrefixLength);
        return (BinaryPrimitives.ReverseEndianness(target.Address) & mask) == BinaryPrimitives.ReverseEndianness(route.Prefix.Address);

        static IPv4Address Address(IPAddress ip) => new()
            { Family = 2, Address = BinaryPrimitives.ReadUInt32LittleEndian(ip.GetAddressBytes()) };
    }

    internal static bool HasTailRoute(PairingEndpoint endpoint, IPAddress peer) =>
        endpoint.Mode == PairingMode.Tailscale &&
        PairingNetwork.IsTailscaleDevice(peer) && !peer.Equals(endpoint.Scope.Address) &&
        UsesBestIPv4Interface(endpoint.Scope.InterfaceIndex, peer);

    internal static bool UsesBestIPv4Interface(int expected, IPAddress peer) => OperatingSystem.IsWindows() &&
        peer.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
        GetBestInterface(BinaryPrimitives.ReadUInt32LittleEndian(peer.GetAddressBytes()), out uint index) == 0 &&
        index == expected;

    // MIB_IF_ROW2: do not treat a virtual Ethernet or TAP VPN as a LAN just
    // because it owns a private subnet and advertises an on-link route.
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct HardwareRow
    {
        internal ulong Luid;
        internal uint Index;
        internal Guid Guid;
        private fixed ushort alias[257], description[257];
        internal uint PhysicalAddressLength;
        private fixed byte physicalAddress[32], permanentAddress[32];
        internal uint Mtu, Type, TunnelType, MediaType, PhysicalMedium, AccessType, DirectionType;
        internal byte Flags; // InterfaceAndOperStatusFlags bit field
        internal uint OperStatus, AdminStatus, MediaConnectState;
        internal Guid NetworkGuid;
        internal uint ConnectionType;
        private fixed ulong speedsAndCounters[20];
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetIfEntry2Ex(int level, ref HardwareRow row);

    internal static bool IsPhysicalLan(int index)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063) || index <= 0) return false;
        const int MibIfEntryNormalWithoutStatistics = 2;
        var row = new HardwareRow { Index = (uint)index };
        return GetIfEntry2Ex(MibIfEntryNormalWithoutStatistics, ref row) == 0 && row.Index == (uint)index &&
            row.Luid != 0 && row.Type is 6 or 71 && row.TunnelType == 0 && (row.Flags & 1) != 0 && row.OperStatus == 1;
    }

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