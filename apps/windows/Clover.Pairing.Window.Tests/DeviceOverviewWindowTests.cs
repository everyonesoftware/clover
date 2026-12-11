using System.Collections.Concurrent;
using Clover.Service.Pairing;

internal static class DeviceOverviewWindowTests
{
    internal static void Run()
    {
        var a = new PairedDevice("A", false);
        var b = new PairedDevice("B", false);
        var manager = new PairingManager { Devices = [a, b] };
        var tail = new ConnectionRoute(PairingMode.Lan, "192.168.75.20", 48556);
        manager.Routes.Add(tail);
        using var queue = new BlockingCollection<Action>();
        int uiThread = Environment.CurrentManagedThreadId;
        var surface = new Surface { RequireBackgroundHealth = () =>
            Need(Environment.CurrentManagedThreadId != uiThread, "Reading route health that may wait on network reconciliation blocked the UI dispatcher.") };
        var restored = new Surface();
        var afterSettings = new Surface();
        var surfaces = new Queue<Surface>([surface, restored, afterSettings]);
        var view = new TestPairingView();
        using var window = new PairingWindowController(manager, view, queue.Add, () => true, overviewFactory: surfaces.Dequeue);
        window.Open();
        Until(() => view.DeviceRows.Count == 3);
        Need(surface.Peers.SequenceEqual([a, b]) && view.HasText("This Device"),
            "The foreground surface must start for all peers while This Device is selected.");
        view.Select(TestPairingView.PeersName, 1);
        Need(view.HasText("Reading hardware"), "Selecting a peer must immediately show hardware loading.");
        Need(NoSharingControls(), "The paired overview must not show a local hardware sharing control.");
        var first = surface.Take();
        view.Select(TestPairingView.PeersName, 2);
        var second = surface.Take();
        Need(first.Peer == a && first.Token.IsCancellationRequested && second.Peer == b, "Selection must retire the previous request.");
        first.Reply.SetResult(new(DeviceOverviewStatus.Snapshot, new("STALE A", null, null, null, 0, 0, 0, 0, null)));
        surface.Observation = RouteEvidence.LegacySharingOff;
        second.Reply.SetResult(new(DeviceOverviewStatus.SharingOff, RouteUsed: tail));
        Until(() => view.HasText("Hardware sharing is off on this device."));
        Until(() => view.RouteRows.Any(row => row.Status == "Legacy reply · Hardware sharing off"));
        Need(!view.HasText("STALE A"), "Retired snapshot must not render.");
        view.Click("Retry routes");
        var retry = surface.Take();
        retry.Reply.SetException(new InvalidDataException());
        Until(() => view.HasText("Couldn’t read hardware details"));
        view.Click("Retry routes");
        var back = surface.Take();
        view.Click("Close device details");
        Need(back.Token.IsCancellationRequested && view.HasText("This Device"), "Back must retire the selected request.");
        back.Reply.SetResult(new(DeviceOverviewStatus.Snapshot, new("STALE B", null, null, null, 0, 0, 0, 0, null)));
        view.Select(TestPairingView.PeersName, 2);
        var latest = surface.Take();
        surface.Observation = RouteEvidence.Verified;
        latest.Reply.SetResult(new(DeviceOverviewStatus.Snapshot, new("FRESH B", null, null, null, 0, 0, 0, 0, null),
            RouteUsed: tail));
        Until(() => view.HasText("FRESH B"));
        surface.ChangeObservation(b, RouteEvidence.Unavailable);
        Until(() => view.RouteRows.Any(row => row.Address == tail.Host && row.Status == "Unavailable at last check"));
        Need(!view.HasText("STALE B") && view.HasText("Snapshot read just now over LAN"), "Only the current snapshot and actual route should render.");
        view.Click("Retry routes");
        var minimized = surface.Take();
        window.SetMinimized(true);
        Need(surface.Disposed && minimized.Token.IsCancellationRequested,
            "Minimizing must cancel the pending read and retire the foreground surface.");
        Need(NoSharingControls() && !view.IsEnabled("Retry routes") && surfaces.Count == 2,
            "Minimizing must not create a replacement or allow a request.");
        Need(view.HasText("Routes from "), "Minimize must preserve the selected peer and its route controls.");
        window.SetMinimized(false);
        Until(() => view.IsEnabled("Retry routes"));
        Need(restored.Peers.SequenceEqual([a, b]) && NoSharingControls() && !view.HasText("FRESH B"),
            "Restoring must serve all peers again without republishing a cached snapshot.");
        minimized.Reply.SetResult(new(DeviceOverviewStatus.Snapshot, new("STALE MINIMIZED", null, null, null, 0, 0, 0, 0, null)));
        view.Click("Retry routes");
        restored.Take().Reply.SetResult(new(DeviceOverviewStatus.SharingOff));
        Until(() => view.HasText("Hardware sharing is off on this device."));
        Need(!view.HasText("STALE MINIMIZED"), "Pre-minimize readback must not replace restored details.");
        window.SuspendDevices();
        window.SetMinimized(true);
        window.SetMinimized(false);
        Need(restored.Disposed && surfaces.Count == 1, "Restoring in Settings must not start the Devices overview.");
        window.SetMinimized(true);
        window.ResumeDevices();
        Until(() => view.DeviceRows.Count == 3);
        Need(surfaces.Count == 1, "Returning to Devices while minimized must not start an overview surface.");
        window.SetMinimized(false);
        view.Click("Add Device");
        window.SetMinimized(true);
        window.SetMinimized(false);
        Need(afterSettings.Disposed && surfaces.Count == 0 && view.HasText("Back to devices"),
            "Restoring in Add Device must retain the workflow, without creating an overview.");
        window.Close();
        Console.WriteLine("PASS hardware overview selection, no sharing controls, legacy off, invalid reply, Retry, Back, minimize/restore, Settings and Add Device lifetime");

        bool NoSharingControls() => !view.HasText("Share this PC’s hardware") && !view.HasText("Stop sharing this PC’s hardware");

        void Until(Func<bool> condition)
        {
            for (int i = 0; i < 10 && !condition(); i++)
            {
                if (!queue.TryTake(out var action, TimeSpan.FromSeconds(5))) break;
                action();
            }
            Need(condition(), "Missing overview state.");
        }
    }

    private static void Need(bool ok, string description) { if (!ok) throw new Exception(description); }
    private sealed record Request(PairedDevice Peer, CancellationToken Token, TaskCompletionSource<DeviceOverviewReply> Reply);
    private sealed class Surface : IDeviceOverviewSurface
    {
        private readonly BlockingCollection<Request> requests = new();

        internal bool Disposed { get; private set; }
        internal Action? RequireBackgroundHealth { get; init; }
        internal RouteEvidence Observation { get; set; }
        internal IReadOnlyList<PairedDevice> Peers { get; private set; } = [];
        public event Action<PairedDevice>? RoutesChanged;
        internal void ChangeObservation(PairedDevice peer, RouteEvidence observation)
        {
            Observation = observation;
            RoutesChanged?.Invoke(peer);
        }
        public Task StartAsync(IReadOnlyList<PairedDevice> peers) { Peers = peers; return Task.CompletedTask; }
        public RouteHealth Health(PairedDevice peer)
        {
            RequireBackgroundHealth?.Invoke();
            return new(false, new Dictionary<(PairingMode, string), RouteEvidence> { [(PairingMode.Lan, "192.168.75.20")] = Observation });
        }
        public Task<DeviceOverviewReply> RequestAsync(PairedDevice peer, CancellationToken ct)
        {
            var request = new Request(peer, ct, new(TaskCreationOptions.RunContinuationsAsynchronously));
            requests.Add(request);
            return request.Reply.Task;
        }
        internal Request Take() => requests.TryTake(out var request, TimeSpan.FromSeconds(5)) ? request : throw new Exception("Missing request.");
        public void Dispose() { Disposed = true; requests.Dispose(); }
    }
}
