using System.Collections.Concurrent;
using Clover.Service.Pairing;

internal static class PairedLanWindowTests
{
    internal static void Run()
    {
        var source = new Learned();
        var manager = new PairingManager { Devices = [new("Direct PC", false)] };
        var view = new TestPairingView();
        using var queue = new BlockingCollection<Action>();
        using var window = new PairingWindowController(manager, view, queue.Add, () => true, learned: source);
        window.Open();
        Dispatch();
        source.Set(new PairedLanDevice("100", "Learned PC", false, "TOWER"));
        Dispatch();
        Check(source.Available && view.DeviceRows.SequenceEqual(["This Device", "Direct PC", "Learned PC"]),
            "The Devices list must keep the separate direct pair and show the automatically learned peer");
        view.Select(TestPairingView.PeersName, 2);
        Check(view.HasText("Direct LAN not verified") && !view.HasText("Hardware details") &&
            !view.Actions().Any(a => a is "More device actions" or "Delete device" or "Add IP address" or "Retry routes" or "Refresh routes"),
            "An unchecked learned peer must have no pair-only hardware, route or deletion commands");
        Check(!view.IsEnabled("Pair"), "An unchecked learned device cannot initiate pairing");
        source.Set(new PairedLanDevice("100", "Learned PC", true, "TOWER"));
        Dispatch();
        Check(view.Peers.SelectedIndex == 2 && view.HasText("Direct LAN verified recently"), "Verification must retain the selected peer");
        Check(view.IsEnabled("Pair") && view.HasText("Introduced by TOWER") && !view.HasText("Not directly paired"),
            "A verified learned selection must offer Pair and show the locally named introducer");
        window.SetMinimized(true);
        Check(!source.Available, "Minimizing must stop outbound paired LAN sync");
        window.SetMinimized(false);
        Check(source.Available && view.Peers.SelectedIndex == 2, "Restoring must resume paired LAN sync and retain selection");
        source.Set();
        Dispatch();
        Check(view.Peers.SelectedIndex == 0 && view.DeviceRows.SequenceEqual(["This Device", "Direct PC"]),
            "A learned peer with no remaining path must disappear without affecting direct peers");
        window.SuspendDevices();
        Check(!source.Available, "Settings must release the Devices polling surface");
        window.SetMinimized(true);
        window.ResumeDevices();
        Dispatch();
        Check(!source.Available, "Opening Devices while minimized must not start paired LAN sync");
        window.SetMinimized(false);
        Check(source.Available, "Restoring after Settings must start paired LAN sync");
        window.Close();
        Check(!source.Available, "Closing must stop outbound paired LAN sync");
        PairingPrompts();
        Console.WriteLine("PASS learned details distinguish LAN and provenance, pair the selected leaf with the existing dialog, and become ordinary paired details");

        void Dispatch()
        {
            if (!queue.TryTake(out var callback, TimeSpan.FromSeconds(5))) throw new Exception("Missing Devices update");
            callback();
        }

        void PairingPrompts()
        {
            var selected = new PairedLanDevice(new('A', 64), "LAPTOP", true, "TOWER");
            source.Set(selected, new(new('B', 64), "DESKTOP", true, "TOWER"));
            window.Open();
            Dispatch();
            view.Select(TestPairingView.PeersName, 3);
            var stale = view.Capture("Pair");
            view.Select(TestPairingView.PeersName, 2);
            stale();
            Check(view.IsEnabled("Pair"), "A stale selection cannot claim the current pair action");
            source.Request = async (pin, confirm, token) =>
            {
                if (pin != selected.Pin) throw new Exception("Wrong selected leaf");
                if (!await confirm(new("LAPTOP", "314159"), token)) throw new OperationCanceledException();
                manager.Devices = [.. manager.Devices, new(selected.Name, selected.Pin, Guid.Empty, false)];
                return new(selected.Name, selected.Pin);
            };
            view.Click("Pair");
            Dispatch();
            Check(view.PeerPrompt is { PeerName: "LAPTOP", Code: "314159" } && !view.IsEnabled("Pair") && !view.IsEnabled("Add Device"),
                "Selected-leaf pairing must show the existing code dialog and prevent stacked workflows");
            view.ResolvePeer(true);
            Dispatch();
            Dispatch();
            Check(view.HasText("Hardware details") && !view.HasText("Introduced by") && !view.Actions().Contains("Pair") &&
                view.DeviceRows.Count(row => row == "LAPTOP") == 1, "After successful pairing, the selected detail must be ordinary paired UI");
            Dispatch(); // Direct peer route readback.

            var live = source.Handlers ?? throw new Exception("Devices must register incoming approval");
            var decision = live.Confirm(new("DESKTOP", "271828"), CancellationToken.None);
            Dispatch();
            Check(view.PeerPrompt is { PeerName: "DESKTOP", Code: "271828" }, "Inbound introduced request must prompt directly on Devices");
            view.ResolvePeer(false);
            Check(!decision.GetAwaiter().GetResult(), "Declining the dialog must not approve the incoming request");
            live.Settled(null, new OperationCanceledException());
            Dispatch();
            Dispatch();
            live = source.Handlers ?? throw new Exception("Devices must accept a new prompt after settling");
            window.SuspendDevices();
            decision = live.Confirm(new("DESKTOP", "271828"), CancellationToken.None);
            Dispatch();
            Check(!decision.GetAwaiter().GetResult() && view.PeerPrompt is null, "A retired Devices callback cannot prompt over Settings");
            window.Close();
        }
    }

    private static void Check(bool ok, string reason) { if (!ok) throw new Exception(reason); }

    private sealed class Learned : IPairedLanDevices
    {
        public event Action? Changed;
        public IReadOnlyList<PairedLanDevice> Devices { get; private set; } = [];
        internal bool Available { get; private set; }
        internal IntroducedPairingHandlers? Handlers { get; private set; }
        internal Func<string, Func<PairingChallenge, CancellationToken, Task<bool>>, CancellationToken, Task<PairingPeer>>? Request { get; set; }
        public void SetDevicesAvailable(bool available, IntroducedPairingHandlers? handlers = null)
        {
            Available = available;
            Handlers = available ? handlers : null;
        }
        public Task<PairingPeer> PairIntroducedAsync(string pin, Func<PairingChallenge, CancellationToken, Task<bool>> confirm,
            CancellationToken ct) => (Request ?? throw new Exception("Unexpected introduced request"))(pin, confirm, ct);
        internal void Set(params PairedLanDevice[] peers) { Devices = peers; Changed?.Invoke(); }
    }
}