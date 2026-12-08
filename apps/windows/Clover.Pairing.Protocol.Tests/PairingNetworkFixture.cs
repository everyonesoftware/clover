using System.Net;

namespace Clover.Service.Pairing;

internal static partial class PairingNetwork
{
    // Only the Protocol executable can substitute this dedicated loopback subnet for a tunnel.
    // The compiler erases the unimplemented partial call in every production assembly.
    static partial void AllowFixtureTailAddress(IPAddress address, ref bool eligible) =>
        eligible |= address.GetAddressBytes() is [127, 0, 77, 1 or 2];
}

internal static partial class PeerPairingSession
{
    internal static Action? OutgoingYielded { get; set; }
    internal static Action? OutgoingFinalized { get; set; }
    internal static Action? SessionStopping { get; set; }
    static partial void ObserveOutgoingYield() => OutgoingYielded?.Invoke();
    static partial void ObserveOutgoingFinalization() => OutgoingFinalized?.Invoke();
    static partial void ObserveSessionStopping() => SessionStopping?.Invoke();
}
