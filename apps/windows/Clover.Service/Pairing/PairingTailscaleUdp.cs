using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Clover.Service.Pairing;

internal static class PairingTailscaleUdp
{
    // Winsock IN_PKTINFO: source IPv4 address in network order, interface index in host order.
    // Do not change IP_UNICAST_IF on the shared listener or fall back to sendto if this fails.
    internal static unsafe void Reply(Socket socket, PairingLanScope scope, IPEndPoint peer, byte[] packet)
    {
        if (!OperatingSystem.IsWindows() || scope.InterfaceIndex <= 0 ||
            scope.Address.AddressFamily != AddressFamily.InterNetwork || peer.AddressFamily != AddressFamily.InterNetwork)
            throw new SocketException((int)SocketError.InvalidArgument);
        Span<byte> address = stackalloc byte[16];
        address.Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(address, 2); // AF_INET
        BinaryPrimitives.WriteUInt16BigEndian(address[2..], (ushort)peer.Port);
        peer.Address.TryWriteBytes(address[4..], out _);
        int header = IntPtr.Size + 8; // WSACMSGHDR
        Span<byte> control = stackalloc byte[header + 8];
        control.Clear();
        if (IntPtr.Size == 8) BinaryPrimitives.WriteUInt64LittleEndian(control, (uint)control.Length);
        else BinaryPrimitives.WriteUInt32LittleEndian(control, (uint)control.Length);
        BinaryPrimitives.WriteInt32LittleEndian(control[IntPtr.Size..], 0); // IPPROTO_IP
        BinaryPrimitives.WriteInt32LittleEndian(control[(IntPtr.Size + 4)..], 19); // IP_PKTINFO
        scope.Address.TryWriteBytes(control[header..], out _);
        BinaryPrimitives.WriteInt32LittleEndian(control[(header + 4)..], scope.InterfaceIndex);
        fixed (byte* destination = address, ancillary = control, payload = packet)
        {
            var buffer = new Buffer((uint)packet.Length, payload);
            var message = new Message(destination, address.Length, &buffer, 1, new((uint)control.Length, ancillary), 0);
            if (WSASendMsg(socket.SafeHandle, &message, 0, out uint sent, 0, 0) != 0)
                throw new SocketException(WSAGetLastError());
            if (sent != packet.Length) throw new SocketException((int)SocketError.MessageSize);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly unsafe struct Buffer(uint size, byte* data)
    {
        private readonly uint length = size;
        private readonly byte* pointer = data;
    }
    [StructLayout(LayoutKind.Sequential)]
    private readonly unsafe struct Message(byte* name, int length, Buffer* buffers, uint count, Buffer control, uint flags)
    {
        private readonly byte* destination = name;
        private readonly int destinationLength = length;
        private readonly Buffer* data = buffers;
        private readonly uint bufferCount = count;
        private readonly Buffer ancillary = control;
        private readonly uint messageFlags = flags;
    }
    [DllImport("ws2_32.dll", ExactSpelling = true)]
    private static extern unsafe int WSASendMsg(SafeSocketHandle socket, Message* message, uint flags, out uint sent,
        nint overlapped, nint completion);
    [DllImport("ws2_32.dll", ExactSpelling = true)]
    private static extern int WSAGetLastError();
}
