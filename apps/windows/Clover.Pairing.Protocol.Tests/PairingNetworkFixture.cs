using System.Net;

namespace Clover.Service.Pairing;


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
    internal static Action? TestPingConnected { get; set; }
    internal static long? TestRecoveryClock { get; set; }
    internal Task TestBackgroundWork { get { lock (gate) return backgroundRound; } }
    internal Task RunTestHealthRound()
    {
        RunHealth();
        lock (gate) return Task.WhenAll(runningHealth.Values.ToArray());
    }
    internal int TestRecoveryPort
    {
        get { lock (gate) return ((IPEndPoint?)recoveryResponder?.LocalEndPoint)?.Port ?? 0; }
    }
    internal void NotifyTestAddressChange()
    {
        // Exercise the production OS-event callback as if the fixture inventory changed.
        lock (gate) networkDebounce ??= new(_ => RebindAfterNetworkChange());
        OnNetworkAddressChanged(null, EventArgs.Empty);
    }
    internal Task RunTestBackgroundRound()
    {
        MaintainBackgroundRecovery();
        lock (gate) return backgroundRound;
    }

    internal Task? TestRecoveryWork(PairedDevice peer)
    {
        lock (gate) return jobs.GetValueOrDefault(peer.Fingerprint)?.Task;
    }

    static partial void BeforeTestAdmission() => TestAdmission?.Invoke();
    static partial void AfterTestPingConnect() => TestPingConnected?.Invoke();

    static partial void ReadTestDiscoveryHints(IReadOnlySet<string> known, ref IReadOnlyList<NearbyDevice>? hints) =>
        hints = TestDiscoveryHints?.Where(hint => hint.Fingerprint is { } pin && known.Contains(pin)).Take(32).ToArray();
    static partial void ReadTestRecoveryClock(ref long now) => now = TestRecoveryClock ?? now;
    static partial void ReadTestRecoveryPort(ref int port)
    {
        // The normal harness tests the fixed port. Keep an installed tray untouched if it owns that port.
        if (Environment.GetEnvironmentVariable("CLOVER_TEST_ISOLATED_RECOVERY_UDP") == "1") port = 0;
    }

    static partial void TranslateTestDestination(ConnectionRoute route, ref ConnectionRoute destination)
    {
        if (route is { Mode: PairingMode.Lan, OverviewOnly: false } && route.Host is "192.168.77.1" or "192.168.77.2")
            destination = route with { Host = "127.0.77." + route.Host.Split('.')[^1] };
        if (route is { Mode: PairingMode.Lan, OverviewOnly: true } && route.Host is "192.168.74.41" or "192.168.74.42" or "192.168.74.43")
            destination = route with { Host = "127.0.76." + route.Host.Split('.')[^1] };
        if (route is { Mode: PairingMode.Lan, Host: "192.168.75.20", OverviewOnly: true })
            destination = route with { Host = "127.0.77.1" };
    }
}
