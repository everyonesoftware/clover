using System.Collections.Concurrent;
using Clover.Service.Pairing;

internal static class DeviceOverviewWindowTests
{
    internal static void Run()
    {
        MonitorSelectedPeer();
        var a = new PairedDevice("A", false);
        var b = new PairedDevice("B", false);
        var manager = new PairingManager { Devices = [a, b] };
        var tail = new ConnectionRoute(PairingMode.Lan, "192.168.75.20", 48556);
        manager.Routes.Add(tail);
        manager.Routes.Add(tail with { Port = 48555 });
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
        Need(view.IsEnabled("Ping A"), "A directly paired peer needs a Ping action beside route retry.");
        Need(view.IsEnabled("Add IP address"), "Add IP address must be usable before any peer reply.");
        Need(!view.HasText("Routes from ") && !view.HasText("Saved routes don’t indicate"),
            "The route card must not repeat obsolete directional or reachability disclaimers.");
        Need(NoSharingControls(), "The paired overview must not show a local hardware sharing control.");
        var first = surface.Take();
        view.Click("Ping A");
        Need(view.PingPanel is { Running: false, Samples.Count: 0, Route: null } && !surface.HasPing,
            "Disclosure must not start network traffic or predict the route.");
        view.ActivatePing!();
        var ping = surface.TakePing();
        Need(ping.Peer == a && view.PingPanel is { Running: true }, "Ping must start only for the selected peer.");
        var pinned = new ConnectionRoute(PairingMode.Lan, "192.168.75.24", 48555);
        ping.RouteSelected!(pinned);
        Until(() => view.PingPanel is { RouteLabel: "LAN · 192.168.75.24:48556", Samples.Count: 0 });
        ping.Sample(TimeSpan.FromMilliseconds(12));
        ping.Sample(null);
        Until(() => view.PingPanel is { Samples.Count: 2 });
        Need(view.PingPanel!.Latest == "No reply" && view.PingPanel.Best == view.PingPanel.Average &&
            view.PingPanel.Best.StartsWith("12") && view.PingPanel.Unanswered.Contains("50") &&
            view.PingPanel.ChartSummary.EndsWith("No reply"), "Timeout must be a chart gap, not a latency value.");
        view.ActivatePing!();
        Need(ping.Token.IsCancellationRequested && view.PingPanel.Stopping, "Stop must cancel and wait for worker retirement.");
        ping.Result.SetResult(PeerPingResult.Complete);
        Until(() => view.PingPanel is { Status: "Stopped" });
        view.ActivatePing!();
        var dismissed = surface.TakePing();
        Need(view.PingPanel is { Samples.Count: 0, Route: null }, "A new run must clear existing results and the old route.");
        view.Click("Ping A");
        Need(dismissed.Token.IsCancellationRequested && view.PingPanel is null, "Dismiss must cancel and collapse the panel.");
        dismissed.Sample(TimeSpan.FromMilliseconds(99));
        dismissed.RouteSelected!(pinned);
        dismissed.Result.SetResult(PeerPingResult.Complete);
        view.Click("Ping A");
        Until(() => view.PingPanel is { Running: false, Stopping: false });
        Need(view.PingPanel is { Samples.Count: 0, Route: null }, "Reopening must not render a late result or path from the closed panel.");
        view.ActivatePing!();
        var incomplete = surface.TakePing();
        incomplete.RouteSelected!(pinned);
        incomplete.Sample(TimeSpan.FromMilliseconds(12));
        incomplete.Result.SetResult(PeerPingResult.CompletionTimedOut);
        Until(() => view.PingPanel is { Status: "The peer replied, but the ping did not complete before the timeout." });
        Need(view.PingPanel is { Samples.Count: 1, Latest: "12.0 ms", Unanswered: "0%", RouteLabel: "LAN · 192.168.75.24:48556" },
            "An incomplete authenticated exchange must leave only the prior completed measurement and no loss.");
        view.ActivatePing!();
        var switched = surface.TakePing();
        view.Select(TestPairingView.PeersName, 2);
        Need(switched.Token.IsCancellationRequested && view.PingPanel is null, "Changing selection must cancel and hide the previous ping.");
        switched.Result.SetResult(PeerPingResult.Complete);
        var second = surface.Take();
        Need(first.Peer == a && first.Token.IsCancellationRequested && second.Peer == b, "Selection must retire the previous request.");
        first.Reply.SetResult(new(DeviceOverviewStatus.Snapshot, new("STALE A", null, null, null, 0, 0, 0, 0, null)));
        surface.Observation = RouteEvidence.LegacySharingOff;
        second.Reply.SetResult(new(DeviceOverviewStatus.SharingOff, RouteUsed: tail));
        Until(() => view.HasText("Hardware sharing is off on this device."));
        Until(() => view.RouteRows.Any(row => row.Status == "Legacy reply · Hardware sharing off"));
        Need(view.RouteRows.Count(row => row.Address == tail.Host) == 1,
            "The Network card must show one IP row even when two distinct routes use that address.");
        Need(!view.HasText("STALE A"), "Retired snapshot must not render.");
        view.Click("Retry routes");
        Need(surface.LastRetry == b && !surface.HasRequest, "Retry must schedule owner health, not poll hardware.");
        surface.ReportRecovery(b, tail);
        Until(() => surface.HasRequest);
        var retry = surface.Take();
        retry.Reply.SetException(new InvalidDataException());
        Until(() => view.HasText("Couldn’t read hardware details"));
        view.Click("Retry routes");
        surface.ReportRecovery(b, tail);
        Until(() => surface.HasRequest);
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
        Until(() => view.RouteRows.Any(row => row.Address == tail.Host && row.Status == "Connection lost."));
        Need(!view.HasText("STALE B") && !view.HasText("FRESH B"), "Only the current snapshot and actual route should render.");
        view.Click("Retry routes");
        surface.ReportRecovery(b, tail);
        Until(() => surface.HasRequest);
        var minimized = surface.Take();
        view.Click("Ping B");
        view.ActivatePing!();
        var minimizedPing = surface.TakePing();
        window.SetMinimized(true);
        Need(surface.Disposed && minimized.Token.IsCancellationRequested,
            "Minimizing must cancel the pending read and retire the foreground surface.");
        Need(minimizedPing.Token.IsCancellationRequested && view.PingPanel is null, "Minimizing must retire the active ping.");
        minimizedPing.Result.SetResult(PeerPingResult.Complete);
        Need(NoSharingControls() && !view.IsEnabled("Retry routes") && surfaces.Count == 2,
            "Minimizing must not create a replacement or allow a request.");
        Need(view.HasText("Retry routes"), "Minimize must preserve the selected peer and its route controls.");
        window.SetMinimized(false);
        var resumed = restored.Take();
        Need(restored.Peers.SequenceEqual([a, b]) && NoSharingControls() && !view.HasText("FRESH B"),
            "Restoring must serve all peers again without republishing a cached snapshot.");
        minimized.Reply.SetResult(new(DeviceOverviewStatus.Snapshot, new("STALE MINIMIZED", null, null, null, 0, 0, 0, 0, null)));
        resumed.Reply.SetResult(new(DeviceOverviewStatus.SharingOff));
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

    private static void MonitorSelectedPeer()
    {
        var peer = new PairedDevice("Phone", false);
        var manager = new PairingManager { Devices = [peer] };
        var route = new ConnectionRoute(PairingMode.Lan, "192.168.75.20", 48556);
        manager.Routes.Add(route);
        using var queue = new BlockingCollection<Action>();
        var clock = new OverviewClock();
        var surface = new Surface();
        var view = new TestPairingView();
        using var window = new PairingWindowController(manager, view, queue.Add, () => true,
            timeProvider: clock, overviewFactory: () => surface);
        window.Open();
        Until(() => view.DeviceRows.Count == 2);
        Need(clock.Active is null, "This Device must not schedule remote checks.");
        view.Select(TestPairingView.PeersName, 1);
        var first = surface.Take();
        var replacement = route with { Host = "192.168.75.21" };
        surface.ReportRecovery(peer, replacement);
        surface.ReportRecovery(peer, replacement);
        DrainEvents();
        Need(!surface.HasRequest, "A verified replacement must not overlap the older overview read.");
        first.Reply.SetException(new ConnectionUnavailableException("Fixture lost the older path."));
        Until(() => surface.HasRequest || view.HasText("Hardware details unavailable."));
        Need(surface.HasRequest, "A replacement verified during the old read was lost after that read failed.");
        var followup = surface.Take();
        Need(followup.Preferred == replacement, "The queued read did not use the verified replacement path.");
        followup.Reply.SetResult(Snapshot("Phone before Wi-Fi loss"));
        Until(() => view.HasText("Phone before Wi-Fi loss"));
        Need(!surface.HasRequest, "A duplicate replacement must be consumed only once.");

        surface.ChangeObservation(peer, RouteEvidence.Rejected);
        Until(() => view.RouteRows.Any(row => row.Status == "Couldn’t verify at last check"));
        Need(view.HasText("Phone before Wi-Fi loss") && !surface.HasRequest,
            "Health protocol rejection must be shown separately from the authenticated hardware, without fetching fallback hardware.");

        Need(clock.Active is null && surface.Visible == peer, "Healthy selection must not start a UI poller.");
        surface.Checking = route;
        surface.ChangeObservation(peer, RouteEvidence.Verified);
        Until(() => view.RouteRows.Any(row => row.Status == "Checking connection…"));
        Need(view.HasText("Phone before Wi-Fi loss") && !surface.HasRequest, "Routine probes must not re-read hardware.");

        surface.Checking = null;
        surface.RetryInMs = 5_000;
        surface.ChangeObservation(peer, RouteEvidence.Unavailable);
        Until(() => view.RouteRows.Any(row => row.Status == "Connection lost.\nTrying again in 5 seconds."));
        Need(!view.HasText("Phone before Wi-Fi loss"), "Unavailable hardware must not look current.");
        var timer = clock.Active!;
        surface.RetryInMs = 4_000;
        timer.Fire();
        Until(() => view.RouteRows.Any(row => row.Status.EndsWith("4 seconds.")));
        Need(!surface.HasRequest, "The countdown must not make a network request.");

        surface.ChangeObservation(peer, RouteEvidence.Verified);
        surface.ReportRecovery(peer, route);
        surface.ReportRecovery(peer, route);
        Until(() => surface.HasRequest);
        surface.Take().Reply.SetResult(Snapshot("Phone after verified recovery"));
        Until(() => view.HasText("Phone after verified recovery") && clock.Active is null);
        Need(!surface.HasRequest, "Duplicate recovery signals must not launch overlapping reads.");
        surface.ReportRecovery(peer, route);
        Until(() => surface.HasRequest);
        var retired = surface.Take();
        surface.ReportRecovery(peer, replacement);
        DrainEvents();
        view.Click("Close device details");
        Need(surface.Visible is null && clock.Active is null && view.HasText("This Device"), "Back must stop the visible subscription.");
        view.Select(TestPairingView.PeersName, 1);
        var reopened = surface.Take();
        retired.Reply.SetException(new InvalidDataException());
        reopened.Reply.SetException(new InvalidDataException());
        Until(() => view.HasText("Couldn’t read hardware details"));
        Need(!surface.HasRequest, "A queued recovery crossed selection retirement.");
        Console.WriteLine("PASS service health loss/countdown, recovery read, and visible peer lifetime");

        DeviceOverviewReply Snapshot(string model) => new(DeviceOverviewStatus.Snapshot,
            new(model, null, null, null, 0, 0, 0, 0, null), RouteUsed: route);

        void DrainEvents()
        {
            bool dispatched = false;
            queue.Add(() => dispatched = true);
            Until(() => dispatched);
        }

        void Until(Func<bool> condition)
        {
            for (int i = 0; i < 20 && !condition(); i++)
            {
                if (!queue.TryTake(out var action, TimeSpan.FromSeconds(5))) break;
                action();
            }
            Need(condition(), "Missing automatic overview state.");
        }
    }

    private sealed class OverviewClock : TimeProvider
    {
        internal OneShot? Active { get; private set; }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Need(Active is null && period == Timeout.InfiniteTimeSpan, "Expected a single one-shot overview check.");
            return Active = new(dueTime, () => callback(state), () => Active = null);
        }

        internal sealed class OneShot(TimeSpan delay, Action callback, Action retire) : ITimer
        {
            internal TimeSpan Delay { get; } = delay;
            internal bool Disposed { get; private set; }
            internal void Fire() => callback();
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() { if (!Disposed) { Disposed = true; retire(); } }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private static void Need(bool ok, string description) { if (!ok) throw new Exception(description); }
    private sealed record Request(PairedDevice Peer, CancellationToken Token, TaskCompletionSource<DeviceOverviewReply> Reply, ConnectionRoute? Preferred);
    private sealed record PingRequest(PairedDevice Peer, CancellationToken Token, Action<TimeSpan?> Sample,
        Action<ConnectionRoute>? RouteSelected, TaskCompletionSource<PeerPingResult> Result);
    private sealed class Surface : IDeviceOverviewSurface
    {
        private readonly BlockingCollection<Request> requests = new();
        private readonly BlockingCollection<PingRequest> pings = new();
        internal bool HasRequest => requests.Count > 0;
        internal bool HasPing => pings.Count > 0;

        internal bool Disposed { get; private set; }
        internal Action? RequireBackgroundHealth { get; init; }
        internal RouteEvidence Observation { get; set; }
        internal ConnectionRoute? Checking { get; set; }
        internal int? RetryInMs { get; set; }
        internal PairedDevice? Visible { get; private set; }
        internal PairedDevice? LastRetry { get; private set; }
        public void SetVisiblePeer(PairedDevice? peer) => Visible = peer;
        public void RetryRoutes(PairedDevice peer) => LastRetry = peer;
        internal IReadOnlyList<PairedDevice> Peers { get; private set; } = [];
        public event Action<PairedDevice>? RoutesChanged;
        public event Action<PairedDevice, ConnectionRoute>? RouteRecovered;
        internal void ReportRecovery(PairedDevice peer, ConnectionRoute route) => RouteRecovered?.Invoke(peer, route);
        internal void ChangeObservation(PairedDevice peer, RouteEvidence observation)
        {
            Observation = observation;
            RoutesChanged?.Invoke(peer);
        }
        public Task StartAsync(IReadOnlyList<PairedDevice> peers) { Peers = peers; return Task.CompletedTask; }
        public RouteHealth Health(PairedDevice peer)
        {
            RequireBackgroundHealth?.Invoke();
            return new(false, new Dictionary<(PairingMode, string), RouteEvidence> { [(PairingMode.Lan, "192.168.75.20")] = Observation }, Checking, RetryInMs);
        }
        public Task<DeviceOverviewReply> RequestAsync(PairedDevice peer, CancellationToken ct) => RecheckAsync(peer, null, ct);
        public Task<DeviceOverviewReply> RecheckAsync(PairedDevice peer, ConnectionRoute? preferred, CancellationToken ct)
        {
            var request = new Request(peer, ct, new(TaskCreationOptions.RunContinuationsAsynchronously), preferred);
            requests.Add(request);
            return request.Reply.Task;
        }
        internal Request Take() => requests.TryTake(out var request, TimeSpan.FromSeconds(5)) ? request : throw new Exception("Missing request.");
        public Task<PeerPingResult> PingAsync(PairedDevice peer, Action<TimeSpan?> sample, CancellationToken ct,
            Action<ConnectionRoute>? routeSelected = null)
        {
            var request = new PingRequest(peer, ct, sample, routeSelected, new(TaskCreationOptions.RunContinuationsAsynchronously));
            pings.Add(request);
            return request.Result.Task;
        }
        internal PingRequest TakePing() => pings.TryTake(out var request, TimeSpan.FromSeconds(5)) ? request : throw new Exception("Missing ping.");
        public void Dispose() { Disposed = true; requests.Dispose(); pings.Dispose(); }
    }
}
