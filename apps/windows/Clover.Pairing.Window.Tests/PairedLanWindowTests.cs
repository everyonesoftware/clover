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
        source.Set(new PairedLanDevice("100", "Learned PC", false));
        Dispatch();
        Check(source.Available && view.DeviceRows.SequenceEqual(["This Device", "Direct PC", "Learned PC"]),
            "The Devices list must keep the separate direct pair and show the automatically learned peer");
        view.Select(TestPairingView.PeersName, 2);
        Check(view.HasText("Direct LAN not verified") && !view.HasText("Hardware details") &&
            !view.Actions().Any(a => a is "More device actions" or "Delete device" or "Retry routes" or "Refresh routes"),
            "An unchecked learned peer must have no pair-only hardware, route or deletion commands");
        source.Set(new PairedLanDevice("100", "Learned PC", true));
        Dispatch();
        Check(view.Peers.SelectedIndex == 2 && view.HasText("Direct LAN verified recently"), "Verification must retain the selected peer");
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
        Console.WriteLine("PASS learned rows share Devices without pair-only controls and distinguish verification");

        void Dispatch()
        {
            if (!queue.TryTake(out var callback, TimeSpan.FromSeconds(5))) throw new Exception("Missing Devices update");
            callback();
        }
    }

    private static void Check(bool ok, string reason) { if (!ok) throw new Exception(reason); }

    private sealed class Learned : IPairedLanDevices
    {
        public event Action? Changed;
        public IReadOnlyList<PairedLanDevice> Devices { get; private set; } = [];
        internal bool Available { get; private set; }
        public void SetDevicesAvailable(bool available) => Available = available;
        internal void Set(params PairedLanDevice[] peers) { Devices = peers; Changed?.Invoke(); }
    }
}