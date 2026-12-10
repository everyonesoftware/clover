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

internal sealed partial class WindowsDeviceOverview
{
    internal static IReadOnlyList<NearbyDevice>? TestDiscoveryHints { get; set; }
    internal static Action? TestAdmission { get; set; }

    internal Task? TestRecoveryWork(PairedDevice peer)
    {
        lock (gate) return jobs.GetValueOrDefault(peer.Fingerprint)?.Task;
    }

    static partial void BeforeTestAdmission() => TestAdmission?.Invoke();

    static partial void ReadTestDiscoveryHints(ref IReadOnlyList<NearbyDevice>? hints) => hints = TestDiscoveryHints;

    static partial void TranslateTestDestination(ConnectionRoute route, ref ConnectionRoute destination)
    {
        if (route is { Mode: PairingMode.Lan, OverviewOnly: true } && route.Host is "192.168.74.41" or "192.168.74.42" or "192.168.74.43")
            destination = route with { Host = "127.0.76." + route.Host.Split('.')[^1] };
        if (route is { Mode: PairingMode.Tailscale, Host: "100.101.40.20", OverviewOnly: true })
            destination = route with { Host = "127.0.77.1" };
    }
}
