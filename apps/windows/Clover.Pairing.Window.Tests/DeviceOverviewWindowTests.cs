using System.Collections.Concurrent;
using Clover.Service.Pairing;

internal static class DeviceOverviewWindowTests
{
    internal static void Run()
    {
        var a = new PairedDevice("A", false);
        var b = new PairedDevice("B", false);
        var manager = new PairingManager { Devices = [a, b] };
        using var queue = new BlockingCollection<Action>();
        var surface = new Surface();
        var restored = new Surface();
        var afterSettings = new Surface();
        var surfaces = new Queue<Surface>([surface, restored, afterSettings]);
        var view = new TestPairingView();
        using var window = new PairingWindowController(manager, view, queue.Add, () => true, overviewFactory: surfaces.Dequeue);
        window.Open();
        Until(() => view.DeviceRows.Count == 3);
        view.Select(TestPairingView.PeersName, 1);
        Need(view.HasText("Reading hardware"), "Selecting a peer must immediately show hardware loading.");
        Until(() => view.HasText("Share this PC’s hardware"));
        view.Click("Share this PC’s hardware");
        Need(surface.IsSharing(a) && !surface.IsSharing(b), "Sharing must apply only to the selected peer.");
        var first = surface.Take();
        view.Select(TestPairingView.PeersName, 2);
        var second = surface.Take();
        Need(first.Peer == a && first.Token.IsCancellationRequested && second.Peer == b, "Selection must retire the previous request.");
        first.Reply.SetResult(new(DeviceOverviewStatus.Snapshot, new("STALE A", null, null, null, 0, 0, 0, 0, null)));
        second.Reply.SetResult(new(DeviceOverviewStatus.SharingOff));
        Until(() => view.HasText("Hardware sharing is off on this device."));
        Need(!view.HasText("STALE A"), "Retired snapshot must not render.");
        view.Click("Retry hardware overview");
        var retry = surface.Take();
        retry.Reply.SetException(new InvalidDataException());
        Until(() => view.HasText("Couldn’t read hardware details"));
        view.Click("Retry hardware overview");
        var back = surface.Take();
        view.Click("Close device details");
        Need(back.Token.IsCancellationRequested && view.HasText("This Device"), "Back must retire the selected request.");
        back.Reply.SetResult(new(DeviceOverviewStatus.Snapshot, new("STALE B", null, null, null, 0, 0, 0, 0, null)));
        view.Select(TestPairingView.PeersName, 2);
        var latest = surface.Take();
        latest.Reply.SetResult(new(DeviceOverviewStatus.Snapshot, new("FRESH B", null, null, null, 0, 0, 0, 0, null)));
        Until(() => view.HasText("FRESH B"));
        Need(!view.HasText("STALE B") && view.HasText("Snapshot read just now"), "Only the current snapshot should render.");
        view.Click("Retry hardware overview");
        var minimized = surface.Take();
        window.SetMinimized(true);
        Need(surface.Disposed && !surface.IsSharing(a) && minimized.Token.IsCancellationRequested,
            "Minimizing must cancel the pending read and retire the foreground grants.");
        Need(!view.IsEnabled("Share this PC’s hardware") && !view.IsEnabled("Retry hardware overview") && surfaces.Count == 2,
            "Minimizing must not create a replacement or allow a grant.");
        Need(view.HasText("Routes from "), "Minimize must preserve the selected peer and its route controls.");
        window.SetMinimized(false);
        Until(() => view.IsEnabled("Share this PC’s hardware"));
        Need(!restored.IsSharing(a) && !restored.IsSharing(b) && !view.HasText("FRESH B"),
            "Restoring must not regrant or republish a cached snapshot.");
        minimized.Reply.SetResult(new(DeviceOverviewStatus.Snapshot, new("STALE MINIMIZED", null, null, null, 0, 0, 0, 0, null)));
        view.Click("Retry hardware overview");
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
        Need(surfaces.Count == 1, "Returning to Devices while minimized must not start a sharing surface.");
        window.SetMinimized(false);
        view.Click("Add Device");
        window.SetMinimized(true);
        window.SetMinimized(false);
        Need(afterSettings.Disposed && surfaces.Count == 0 && view.HasText("Back to devices"),
            "Restoring in Add Device must retain the workflow, without creating an overview.");
        window.Close();
        Console.WriteLine("PASS hardware overview selection, sharing isolation, off, invalid reply, Retry, Back, minimize/restore, Settings and Add Device lifetime");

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
        private readonly HashSet<PairedDevice> grants = [];
        internal bool Disposed { get; private set; }
        public Task StartAsync(IReadOnlyList<PairedDevice> peers) => Task.CompletedTask;
        public Task<DeviceOverviewReply> RequestAsync(PairedDevice peer, CancellationToken ct)
        {
            var request = new Request(peer, ct, new(TaskCreationOptions.RunContinuationsAsynchronously));
            requests.Add(request);
            return request.Reply.Task;
        }
        internal Request Take() => requests.TryTake(out var request, TimeSpan.FromSeconds(5)) ? request : throw new Exception("Missing request.");
        public bool CanShare(PairedDevice peer) => true;
        public bool IsSharing(PairedDevice peer) => grants.Contains(peer);
        public void SetSharing(PairedDevice peer, bool enabled) { if (enabled) grants.Add(peer); else grants.Remove(peer); }
        public void Dispose() { Disposed = true; grants.Clear(); requests.Dispose(); }
    }
}
