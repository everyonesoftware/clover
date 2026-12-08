using System.Collections.Concurrent;
using System.Net;
using Clover.Service.Pairing;

internal static class PeerEnrollmentWindowTests
{
    internal static void Run()
    {
        foreach (bool joined in new[] { true, false })
        {
            using var test = new Session(joined ? [new("Old coordinator", true)] : []);
            test.Start();
            Require(test.View.Actions().SequenceEqual(["Back to devices", "Show QR code", "Scan QR image", "Find device"]),
                "Initial Add Device actions must contain only Back, QR and exact-target discovery.");
            Require(test.View.InputText("UDP discovery port") == PairingDiscovery.UdpPort.ToString(),
                "Manual discovery must show the editable UDP default.");
            Require(test.Manager.UpdatePeers is not null && test.View.HasText("Local Network") &&
                test.View.HasText("Tailscale") && test.View.HasText("QR Code") && test.View.HasText("Manual") &&
                test.View.Focused("Back to devices") && !test.View.HasText("TCP port:") &&
                !test.Manager.QrReady.Task.IsCompleted,
                "Add Device opens expanded transport cards with Back focused, without showing an unobserved listener.");
        }

        using (var tail = new Session([]))
        {
            tail.Start();
            var manager = tail.Manager;
            var selected = manager.SelectPeer!(manager.PeerToken);
            tail.Dispatch();
            manager.UpdateTail!(new("No supported adapter"));
            tail.Dispatch();
            Require(tail.View.HasText("Tailscale search is unavailable") && tail.View.Details(PairingArea.Tailscale).Contains("No supported adapter"),
                "Tailscale startup failure must be disclosed, not shown as an empty search.");
            var binding = new PairingEndpoint(PairingMode.Tailscale, "tail-fixture", "Fixture", new(IPAddress.Parse("100.77.1.1"), 32, 9));
            var peer = new PeerCandidate("Tail device", new('D', 64), IPAddress.Parse("100.77.1.2"),
                DiscoveryBinding: binding, Methods: PeerDiscoveryMethod.Tailscale);
            manager.UpdateTail(new(null, binding, [peer], 1));
            tail.Dispatch();
            Require(!selected.IsCompleted && tail.View.Details(PairingArea.Tailscale).Contains("TCP 48553 · Listening"),
                "A live Tailscale reply still needs explicit selection.");
            var departed = tail.View.Capture("Request pairing with Tail device");
            manager.UpdateTail(new("Path lost"));
            tail.Dispatch();
            departed();
            Require(!selected.IsCompleted, "A retired Tailscale row may not start an exchange.");
            manager.UpdateTail(new(null, binding, [peer], 1));
            tail.Dispatch();
            tail.View.Click("Request pairing with Tail device");
            Require(selected.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult() == peer && peer.Mode == PairingMode.Tailscale,
                "The selected peer retains its exact binding, transport, address and pin.");
            tail.View.Click("Back to devices");
            Require(manager.PeerToken.IsCancellationRequested, "Back cancels Tailscale discovery.");
            manager.PeerCompletion.SetCanceled(manager.PeerToken);
            tail.Dispatch();
        }

        using (var passive = new Session([]))
        {
            passive.Start();
            var manager = passive.Manager;
            var view = passive.View;
            var selection = manager.SelectPeer!(manager.PeerToken);
            passive.Dispatch();
            var peer = new PeerCandidate("Passive fixture", new('B', 64), IPAddress.Parse("192.168.1.51"));
            var local = IPAddress.Parse("192.168.1.50");
            manager.UpdatePeers!([local], [peer]);
            passive.Dispatch();
            var oldRequest = view.Capture("Request pairing with Passive fixture");
            manager.UpdatePeers([local], [peer with { AcceptsIncomingPairing = false }]);
            passive.Dispatch();
            Require(view.HasText("Start pairing on this device") && view.HasText("Passive fixture") &&
                !view.Actions().Contains("Request pairing with Passive fixture"), "A non-listening device must remain visible without a request action.");
            oldRequest();
            Require(!selection.IsCompleted, "A stale request must not select a known non-listening peer.");
            manager.UpdatePeers([local], [peer with { AcceptsIncomingPairing = true }]);
            passive.Dispatch();
            view.Click("Request pairing with Passive fixture");
            Require(selection.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult().AcceptsIncomingPairing == true,
                "An explicitly listening candidate must remain selectable.");
            view.Click("Back to devices");
            manager.PeerCompletion.SetCanceled(manager.PeerToken);
            passive.Dispatch();
        }

        using (var manual = new Session([]))
        {
            var view = manual.View;
            var manager = manual.Manager;
            var request = new TaskCompletionSource<(IPAddress Address, int Port, CancellationToken Token)>();
            var reply = new TaskCompletionSource<PeerCandidate?>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.ProbePeer = (address, port, token) => { request.SetResult((address, port, token)); return reply.Task; };
            manual.Start();
            manual.Dispatch();
            var selected = manager.SelectPeer!(manager.PeerToken);
            manual.Dispatch();
            view.EnterText("Device IPv4 address", "device.local");
            view.Click("Find device");
            Require(view.HasText("dotted-decimal") && !request.Task.IsCompleted, "Reject a hostname before probing.");
            view.EnterText("Device IPv4 address", "192.168.1.51");
            view.EnterText("UDP discovery port", "49554");
            view.Click("Find device");
            var target = request.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            Require(target.Address.Equals(IPAddress.Parse("192.168.1.51")) && target.Port == 49554 &&
                view.Disabled("Find device") && !selected.IsCompleted, "Find only probes the entered literal and UDP port.");
            var binding = new PairingEndpoint(PairingMode.Lan, "fixture", "LAN", new(IPAddress.Parse("192.168.1.50"), 24, 3));
            var candidate = new PeerCandidate("Manual device", new('A', 64), target.Address, binding, Methods: PeerDiscoveryMethod.Manual);
            reply.SetResult(candidate);
            manual.Dispatch();
            Require(!selected.IsCompleted && view.HasText("A device replied"), "A reply must wait for explicit selection.");
            manager.UpdatePeers!([binding.Scope.Address], [candidate with { Name = "Broadcast device", ManualBinding = null, Methods = PeerDiscoveryMethod.Broadcast }]);
            manual.Dispatch();
            Require(!view.Actions().Contains("Request pairing with Broadcast device"), "Show a single row per candidate identity.");
            view.Click("Request pairing with Manual device");
            Require(selected.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult() ==
                candidate with { Methods = PeerDiscoveryMethod.Manual | PeerDiscoveryMethod.Broadcast },
                "Select the exact manual reply and preserve its binding and fingerprint.");
            view.Click("Back to devices");
            Require(target.Token.IsCancellationRequested, "Back retires the discovery session.");
            manager.PeerCompletion.SetCanceled(manager.PeerToken);
            manual.Dispatch();
        }

        using (var canceled = new Session([]))
        {
            var reply = new TaskCompletionSource<PeerCandidate?>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken probeToken = default;
            canceled.Manager.ProbePeer = (_, _, token) => { probeToken = token; return reply.Task; };
            canceled.Start();
            canceled.Dispatch();
            canceled.View.EnterText("Device IPv4 address", "192.168.1.51");
            canceled.View.Click("Find device");
            canceled.View.Click("Back to devices");
            Require(probeToken.IsCancellationRequested, "Back cancels an in-flight manual probe.");
            var endpoint = new PairingEndpoint(PairingMode.Lan, "fixture", "LAN", new(IPAddress.Parse("192.168.1.50"), 24, 3));
            reply.SetResult(new PeerCandidate("Late device", new('F', 64), IPAddress.Parse("192.168.1.51"), endpoint));
            canceled.Dispatch();
            canceled.Manager.PeerCompletion.SetCanceled(canceled.Manager.PeerToken);
            for (int i = 0; i < 3 && !canceled.View.Actions().Contains("Add Device"); i++) canceled.Dispatch();
            Require(!canceled.View.HasText("Late device") && canceled.View.Actions().Contains("Add Device"),
                "A retired manual probe cannot resurrect a candidate or reopen Add Device.");
        }

        using (var test = new Session([]))
        {
            test.Manager.ProbePeer = (_, _, _) => Task.FromResult<PeerCandidate?>(null);
            test.Start();
            test.Dispatch(); // Manual probe ready.
            var manager = test.Manager;
            var view = test.View;
            var local = IPAddress.Parse("192.168.1.50");
            var first = new PeerCandidate("First device", new('A', 64), IPAddress.Parse("192.168.1.51"), Methods: PeerDiscoveryMethod.Mdns);
            var second = new PeerCandidate("Second device", new('B', 64), IPAddress.Parse("192.168.1.52"), Methods: PeerDiscoveryMethod.Broadcast);
            var selected = manager.SelectPeer!(manager.PeerToken);
            test.Dispatch();
            manager.UpdatePeers!([local], [first, second]);
            test.Dispatch();
            var details = view.Details(PairingArea.LocalNetwork);
            Require(!view.HasText("192.168.1.50") && details.Contains("192.168.1.50") &&
                details.Contains($"TCP {PairingDiscovery.TcpPort} · Listening") && details.Contains($"UDP broadcast ({PairingDiscovery.UdpPort})") &&
                details.Contains("mDNS + exact-address UDP reply") &&
                view.HasText("A Clover device replied"), "Present observed listener details in the info popup, not in the card.");
            var departed = view.Capture("Request pairing with First device");
            manager.UpdatePeers([local], [second]);
            test.Dispatch();
            Require(!view.Details(PairingArea.LocalNetwork).Contains("mDNS"), "Do not label a method without a current observed reply.");
            departed();
            Require(!view.HasText("First device") && !selected.IsCompleted, "A departed row must not select its replacement.");
            view.Click("Request pairing with Second device");
            Require(selected.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult() == second, "Select the exact live candidate.");
            Require(view.Disabled("Request pairing with Second device"), "One selection per callback.");
            var fresh = first with { Name = "Fresh LAN device" };
            manager.UpdatePeers([local], [fresh]);
            test.Dispatch();
            var rearmed = manager.SelectPeer(manager.PeerToken);
            test.Dispatch();
            Require(!rearmed.IsCompleted && !view.Disabled("Find device") && !view.HasText("Waiting for a pairing response") &&
                view.HasText("A Clover device replied"), "Rearmed selection must clear the finished request and restore search without retrying.");
            view.Click("Request pairing with Fresh LAN device");
            Require(rearmed.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult() == fresh,
                "A fresh LAN device must require its own explicit click after the first request settles.");
            manager.PeerCompletion.SetResult();
            test.Dispatch();
            test.Dispatch();
            Require(view.HasText("No device selected.") && !view.HasText("Device paired."),
                "A successful exchange returns to Devices without a routine success banner.");
        }

        using (var test = new Session([]))
        {
            test.Start();
            var manager = test.Manager;
            var local = IPAddress.Parse("192.168.1.50");
            manager.UpdatePeers!([local], []);
            test.Dispatch();
            Require(test.View.Searching && test.View.HasText("Looking for new devices") && test.View.Focused("Back to devices"),
                "A live listener must not present an empty-result status before the display deadline.");
            test.Clock.ElapseSearch();
            test.Dispatch();
            Require(test.View.HasText("Still searching") && test.View.Focused("Back to devices") &&
                test.View.Searching && !manager.PeerToken.IsCancellationRequested,
                "The 30-second status change must be in place and must not cancel a live search.");
            manager.UpdatePeers([local], [new("Late peer", new('A', 64), IPAddress.Parse("192.168.1.51"))]);
            test.Dispatch();
            Require(test.View.HasText("A Clover device replied") && !test.View.Searching,
                "A reply after the display deadline must still be shown.");
        }

        using (var test = new Session([]))
        {
            test.Start();
            test.Manager.PeerCompletion.SetException(new IOException("Fixture listener failed to open"));
            test.Dispatch();
            Require(test.View.HasText("discovery couldn’t start") && !test.View.Searching &&
                test.View.Details(PairingArea.LocalNetwork).Contains("Pairing listener: Not open") &&
                !test.View.Details(PairingArea.LocalNetwork).Contains($"TCP {PairingDiscovery.TcpPort}") &&
                !test.View.Disabled("Show QR code"), "A startup failure must not claim an open listener or disable QR fallback.");
        }

        using (var test = new Session([]))
        {
            test.Start();
            test.Manager.UpdatePeers!([IPAddress.Parse("192.168.1.50")], []);
            test.Dispatch();
            test.Manager.PeerCompletion.SetException(new InvalidOperationException("private peer 192.168.1.51 / PIN 675832"));
            test.Dispatch();
            var report = test.View.CopyDiagnostics(PairingArea.LocalNetwork);
            Require(report is not null, "Local Network search details must offer Copy diagnostics after a discovery failure.");
            Require(report!.Contains("InvalidOperationException") && report.Contains("Windows build:") &&
                report.Contains("Clover build:") && !report.Contains("192.168.") && !report.Contains("675832") &&
                !report.Contains("private peer") && !test.View.HasText("Firewall") &&
                test.View.HasText("Copy diagnostics in Local Network details"),
                "An unexpected discovery failure must be actionable without copying raw values or blaming the firewall.");
            Require(report == test.View.CopyDiagnostics(PairingArea.Tailscale), "Both search details copy the same report.");
            Require(test.View.Details(PairingArea.LocalNetwork).Contains("Pairing listener: Not open"),
                "Visible search details should still show the listener is closed after teardown.");
            test.View.Click("Back to devices");
            test.Dispatch();
            test.Manager.PeerCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            test.View.Click("Add Device");
            var fresh = test.View.CopyDiagnostics(PairingArea.LocalNetwork);
            Require(fresh is not null && fresh.Contains("First session failure: None recorded") && !fresh.Contains("InvalidOperationException"),
                "A fresh Add Device session must not copy a retired session's fault.");
        }

        foreach (string action in new[] { "Approve", "Dismiss", "Cancel exchange", "Close and reopen" })
        {
            using var test = new Session([]);
            test.Start();
            var manager = test.Manager;
            var view = test.View;
            using var exchange = new CancellationTokenSource();
            var decision = manager.ConfirmPeer!(new("Authenticated incoming device", "123456"), exchange.Token);
            test.Dispatch();
            Require(view.PeerPrompt is { PeerName: "Authenticated incoming device", Code: "123456" } && !decision.IsCompleted,
                "An inbound request must open a popup using the authenticated name and code and wait for an explicit decision.");
            if (action == "Cancel exchange")
            {
                exchange.Cancel();
                Require(!decision.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(), "Canceling the exchange rejects its prompt.");
                continue;
            }
            if (action == "Close and reopen")
            {
                var retired = view.PeerPrompt!;
                test.CloseAndReopen();
                manager.UpdatePeers!([IPAddress.Parse("192.168.1.50")], []);
                var late = manager.ConfirmPeer(new("Retired", "999999"), CancellationToken.None);
                retired.Decision.SetResult(true);
                test.Dispatch(); // late discovery update
                test.Dispatch(); // late confirmation
                Require(!decision.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult() &&
                    !late.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult() && view.PeerPrompt is null &&
                    !view.HasText("192.168.1.50") && !view.HasText("Add Device"),
                    "Retired updates and popup decisions must not affect the reopened view or start a new exchange.");
                manager.PeerCompletion.SetException(new PairingUncertainException("Fixture save may have occurred", new IOException()));
                test.Dispatch();
                test.Dispatch();
                Require(view.HasText("Check the paired-device lists on both devices") && !manager.QrReady.Task.IsCompleted,
                    "An uncertain completion must survive navigation without any automatic fallback.");
                continue;
            }
            bool approve = action == "Approve";
            view.ResolvePeer(approve);
            test.Dispatch();
            Require(decision.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult() == approve,
                "Only explicit popup approval may approve a peer.");
        }

        using (var test = new Session([new("New peer", new('A', 64), Guid.Empty, false)]))
        {
            test.Manager.Routes.Add(new(PairingMode.Lan, "192.168.1.25", 48555));
            test.Manager.Routes.Add(new(PairingMode.Tailscale, "100.70.1.25", 48555));
            test.View.Select(TestPairingView.PeersName, 0);
            Require(test.View.HasText("Reading routes"), "Coordinator-free detail must load saved routes.");
            test.Dispatch();
            Require(test.View.HasText("192.168.1.25:48555") && test.View.HasText("100.70.1.25:48555") &&
                !test.View.HasText("Open trusted listener") && !test.View.HasText("Add connection") &&
                !test.View.HasText("Test connections") && !test.View.HasText("Refresh routes") && !test.View.HasText("Remove route"),
                "Coordinator-free peers show saved endpoints but no legacy route tools.");
        }

        using (var test = new Session([]))
        {
            test.Start();
            var manager = test.Manager;
            var decision = manager.ConfirmPeer!(new("Authenticated device", "123456"), manager.PeerToken);
            test.Dispatch();
            test.View.ResolvePeer(false);
            test.Dispatch();
            Require(!decision.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(), "Cancel must not approve.");
            manager.PeerCompletion.SetException(new OperationCanceledException("Fixture peer approval declined"));
            test.Dispatch();
            Require(test.View.HasText("You didn't approve this pairing") && !manager.QrReady.Task.IsCompleted,
                "Explicit rejection must not look like network failure or start a fallback.");
        }

        using (var test = new Session([]))
        {
            test.Start();
            var manager = test.Manager;
            var selection = manager.SelectPeer!(manager.PeerToken);
            test.Dispatch();
            Require(test.View.CopyDiagnostics(PairingArea.LocalNetwork)?.Contains("First session failure: None recorded") == true,
                "An active search should not report a worker failure.");
            test.View.Click("Back to devices");
            test.Dispatch();
            Require(manager.PeerToken.IsCancellationRequested && !test.View.HasText("Add Device"),
                "Cancel retires discovery and blocks reopening until the manager settles.");
            try { selection.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); throw new Exception("Pending selection was not canceled."); }
            catch (OperationCanceledException) { }
            manager.PeerCompletion.SetCanceled(manager.PeerToken);
            test.Dispatch();
            test.Dispatch();
            Require(test.View.HasText("Add Device") && !test.View.HasText("Device paired.") &&
                !manager.QrReady.Task.IsCompleted, "Ordinary cancellation returns to the Devices list without fallback.");
        }
        using (var test = new Session([]))
        {
            test.Start();
            var manager = test.Manager;
            Require(test.View.HasText("Scan QR image"), "Image scanner must be reachable from unified Add Device.");
            test.View.Click("Show QR code");
            Require(manager.PeerToken.IsCancellationRequested && !manager.QrReady.Task.IsCompleted,
                "QR must wait for nearby listeners to close before restarting exact binds.");
            manager.PeerCompletion.SetCanceled(manager.PeerToken);
            test.Dispatch();
            manager.QrReady.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            test.Dispatch();
            Require(test.View.HasText("Ready to scan") && test.View.Qr is not null, "QR must display the active role-free invitation.");
            test.View.Click("Cancel");
            Require(manager.PeerQrToken.IsCancellationRequested, "Cancel must retire the QR offer.");
        }
        Console.WriteLine("Symmetric Add Device, live selection, QR mode transition, inbound prompt, stale callbacks, uncertain outcome and new-peer route guidance passed.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private sealed class Session : IDisposable
    {
        private readonly BlockingCollection<Action> queue = new();
        private readonly PairingWindowController controller;
        internal TestPairingView View { get; } = new();
        internal PairingManager Manager { get; }
        internal SearchClock Clock { get; } = new();
        internal Session(IReadOnlyList<PairedDevice> peers)
        {
            Manager = new() { Devices = peers };
            controller = new(Manager, View, queue.Add, () => true, timeProvider: Clock);
            controller.Open();
            Dispatch();
        }
        internal void Start()
        {
            Require(View.HasText("Add Device"), "The Devices plus must be available even on a formerly joined Windows PC.");
            View.Click("Add Device");
            Manager.PeerReady.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }
        internal void CloseAndReopen()
        {
            controller.Close();
            controller.Open();
            Dispatch();
        }
        internal void Dispatch()
        {
            if (!queue.TryTake(out var next, TimeSpan.FromSeconds(5))) throw new Exception("Missing peer enrollment UI callback.");
            next();
        }
        public void Dispose() => controller.Dispose();
    }

    private sealed class SearchClock : TimeProvider
    {
        private Action? fire;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Require(dueTime == TimeSpan.FromSeconds(30) && period == Timeout.InfiniteTimeSpan, "Expected a one-shot 30-second display timer.");
            fire = () => callback(state);
            return new OneShot();
        }
        internal void ElapseSearch() => (fire ?? throw new Exception("Search did not schedule a display deadline."))();

        private sealed class OneShot : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
