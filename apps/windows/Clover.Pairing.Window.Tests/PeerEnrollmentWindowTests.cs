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
            Require(test.Manager.UpdatePeers is not null && test.View.HasText("same local network") &&
                test.Manager.Requested is null && test.Manager.QrAddress is null,
                "The Devices plus must start symmetric LAN enrollment directly, including on legacy joined PCs.");
        }

        using (var test = new Session([]))
        {
            test.Start();
            var manager = test.Manager;
            var view = test.View;
            var local = IPAddress.Parse("192.168.1.50");
            var first = new PeerCandidate("First device", new('A', 64), IPAddress.Parse("192.168.1.51"));
            var second = new PeerCandidate("Second device", new('B', 64), IPAddress.Parse("192.168.1.52"));
            var selected = manager.SelectPeer!(manager.PeerToken);
            test.Dispatch();
            manager.UpdatePeers!([local], [first, second]);
            test.Dispatch();
            Require(view.HasText("This Device's Pairing Details") && view.HasText("Other Devices") &&
                view.HasText("192.168.1.50") && view.HasText($"TCP port: {PairingDiscovery.TcpPort}"),
                "Show both discovery headings, the live LAN listener and port.");
            view.Select("Other Devices", 0);
            manager.UpdatePeers([local], [second]);
            test.Dispatch();
            Require(view.Disabled("Request pairing") && !selected.IsCompleted, "A departed row must not select its replacement.");
            view.Select("Other Devices", 0);
            view.Click("Request pairing");
            Require(selected.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult() == second, "Select the exact live candidate.");
            Require(view.Disabled("Request pairing"), "One selection per callback.");
            manager.PeerCompletion.SetResult();
            test.Dispatch();
            test.Dispatch();
            Require(view.HasText("No device selected.") && !view.HasText("Device paired."),
                "A successful exchange returns to Devices without a routine success banner.");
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
                Require(view.HasText("Check the paired-device lists on both devices") && manager.Requested is null && manager.QrAddress is null,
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
            Require(test.View.HasText("You didn't approve this pairing") && !test.View.HasText("Compatibility pairing") &&
                manager.Requested is null && manager.QrAddress is null, "Explicit rejection must not look like network failure or select compatibility.");
        }

        using (var test = new Session([]))
        {
            test.Start();
            var manager = test.Manager;
            var selection = manager.SelectPeer!(manager.PeerToken);
            test.Dispatch();
            test.View.Click("Cancel");
            test.Dispatch();
            Require(manager.PeerToken.IsCancellationRequested && !test.View.HasText("Add Device"),
                "Cancel retires discovery and blocks reopening until the manager settles.");
            try { selection.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); throw new Exception("Pending selection was not canceled."); }
            catch (OperationCanceledException) { }
            manager.PeerCompletion.SetCanceled(manager.PeerToken);
            test.Dispatch();
            test.Dispatch();
            Require(test.View.HasText("Add Device") && !test.View.HasText("Device paired.") &&
                !test.View.HasText("Compatibility pairing"), "Ordinary cancellation returns to the Devices list without fallback.");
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
            Require(test.View.HasText("Ready to scan") && !test.View.HasText("Compatibility pairing"), "QR must stay within role-free Add Device.");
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
        internal Session(IReadOnlyList<PairedDevice> peers)
        {
            Manager = new() { Devices = peers };
            controller = new(Manager, View, queue.Add, () => true);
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
}
