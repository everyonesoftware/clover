using System.Collections.Concurrent;
using System.Net;
using Storage.Service.Pairing;

// Execute the real controller and posted callbacks through a portable semantic view.
PeerEnrollmentWindowTests.Run();

foreach (var (outcome, notice) in new (PairingRouteOutcome, string?)[]
{
    (new(1, 2, true, RouteVerification.Verified, RouteVerification.AuthenticationRejected), "LAN: verified and saved. Tailscale: authentication rejected."),
    (new(0, 1, true, RouteVerification.Unavailable), "LAN: unavailable. Tailscale: not offered."),
    (new(2, 2, true, RouteVerification.Verified, RouteVerification.Verified), null),
})
{
    var peer = new PairedDevice("Studio PC", true);
    var manager = new PairingManager { Devices = [peer], RefreshOutcome = outcome };
    var lan = new PairingEndpoint(PairingMode.Lan, "fixture", "LAN", new(IPAddress.Parse("192.168.1.100"), 24, 1));
    using var queue = new BlockingCollection<Action>();
    var view = new TestPairingView();
    using var window = new PairingWindowController(manager, view, queue.Add, () => true, _ => [lan]);
    void Dispatch()
    {
        if (!queue.TryTake(out var next, TimeSpan.FromSeconds(5))) throw new Exception("Missing refresh UI callback");
        next();
    }
    window.Open();
    Dispatch();
    view.Select(TestPairingView.PeersName, 0);
    Dispatch();
    view.Click("Refresh routes");
    view.Click("Manual LAN");
    Dispatch();
    view.EnterText("Host name, IPv4 or Storage endpoint", "192.168.1.50");
    view.Click("Refresh routes");
    Dispatch();
    Dispatch();
    if (notice is not null ? !view.HasText(notice) || !view.HasText("Existing routes for other modes were kept.")
        : view.HasText("verified and saved") || view.HasText("Refresh complete"))
        throw new Exception($"Explicit refresh must show mixed outcomes without a routine success banner (expected {notice}).");
}
Console.WriteLine("Refresh shows mixed per-transport outcomes and no routine success banner.");

{
    var manager = new PairingManager();
    using var queue = new BlockingCollection<Action>();
    var view = new TestPairingView();
    using var window = new PairingWindowController(manager, view, queue.Add, () => true);
    window.Open();
    if (!queue.TryTake(out var loaded, TimeSpan.FromSeconds(5))) throw new Exception("Missing device inventory");
    loaded();
    if (view.HasText("Join a network") || view.HasText("Refresh") || !view.HasText("Add Device"))
        throw new Exception("The paired-device list must use the plus as its only pairing entry point, without Refresh.");
    view.Click("Add Device");
    if (!view.HasText("same local network")) throw new Exception("The plus must open pairing.");
}

DevicesXamlContract.Check();
const string Warning = "Pairing could not be confirmed. Check the paired-device lists on both devices before trying again.";
{
    var manager = new PairingManager { Devices = [new("Studio PC", false), new("Travel PC", false)] };
    using var queue = new BlockingCollection<Action>();
    var view = new TestPairingView();
    using var window = new PairingWindowController(manager, view, queue.Add, () => true);
    window.Open();
    if (!queue.TryTake(out var loaded, TimeSpan.FromSeconds(5))) throw new Exception("Missing device inventory");
    loaded();
    if (!view.HasText("No device selected.") || view.HasText("Trusted listener") ||
        !view.HasText("Add Device"))
        throw new Exception("Devices should start with an empty detail panel and only the host pairing action.");
    view.Select(TestPairingView.PeersName, 1);
    if (!view.HasText($"Routes from {Environment.MachineName} to Travel PC") ||
        view.HasText("Routes from " + Environment.MachineName + " to Studio PC"))
        throw new Exception("Only the selected device should own the route panel.");
    view.Click("Close device details");
    if (!view.HasText("No device selected.") || !view.Focused(TestPairingView.PeersName))
        throw new Exception("Closing details should clear selection and return focus to the list.");
}
foreach (string outcome in new[] { "Cancel", "Close", "Dispose", "Delete", "Stale menu" })
{
    var other = new PairedDevice("Same name", false);
    var selected = new PairedDevice("Same name", false);
    var manager = new PairingManager { Devices = [other, selected] };
    using var queue = new BlockingCollection<Action>();
    var view = new TestPairingView();
    using var window = new PairingWindowController(manager, view, queue.Add, () => true);
    void Dispatch()
    {
        if (!queue.TryTake(out var next, TimeSpan.FromSeconds(5))) throw new Exception("Missing delete callback");
        next();
    }
    window.Open();
    Dispatch();
    view.Select(TestPairingView.PeersName, 1);
    Dispatch();
    if (!view.HasText("More device actions") || view.HasText("Delete device"))
        throw new Exception("Delete must be behind the selected device's ellipsis.");
    view.Click("More device actions");
    if (outcome == "Stale menu")
    {
        var stale = view.Capture("Delete device");
        view.Select(TestPairingView.PeersName, 0);
        Dispatch();
        stale();
        if (view.Pending is not null || manager.RemovedDevices.Count != 0)
            throw new Exception("A stale menu cannot confirm deletion for either device.");
        continue;
    }
    view.Click("Delete device");
    var confirm = view.Pending;
    if (confirm?.PeerName != "Same name" || manager.RemovedDevices.Count != 0)
        throw new Exception("Delete confirmation must name its target and wait for a decision.");
    switch (outcome)
    {
        case "Cancel":
            view.Resolve(false);
            Dispatch();
            if (!view.Focused("More device actions")) throw new Exception("Cancel must restore focus to the launcher.");
            break;
        case "Close":
            window.Close();
            window.Open();
            Dispatch();
            confirm.Decision.SetResult(true);
            Dispatch();
            if (!view.HasText("No device selected.")) throw new Exception("Late approval changed the new window.");
            break;
        case "Dispose":
            window.Dispose();
            confirm.Decision.SetResult(true);
            Dispatch();
            window.Open();
            if (view.IsOpen) throw new Exception("Disposal must prevent reopening a retired window.");
            break;
        case "Delete":
            view.Resolve(true);
            Dispatch(); // Apply the explicit decision.
            Dispatch(); // Worker result.
            Dispatch(); // Read back the list.
            if (!manager.RemovedDevices.SequenceEqual([selected]) || !manager.Devices.SequenceEqual([other]) ||
                !view.HasText("No device selected.") || !view.Focused(TestPairingView.PeersName) || view.HasText("was removed from this PC"))
                throw new Exception("Delete must remove only the selected identity, clear details and restore list focus without a success banner.");
            continue;
    }
    if (manager.RemovedDevices.Count != 0 || !manager.Devices.SequenceEqual([other, selected]))
        throw new Exception($"{outcome} must discard confirmation without removing any pairing.");
}
Console.WriteLine("Selected device deletion, cancellation, stale menu and late decisions passed.");
foreach (bool wrongIdentity in new[] { false, true })
{
    var peer = new PairedDevice("Studio PC", true);
    var manager = new PairingManager { Devices = [peer], RouteOwner = wrongIdentity ? new("Studio PC", true) : peer };
    manager.Routes.Add(new(PairingMode.Lan, "192.168.1.50", 50453));
    using var queue = new BlockingCollection<Action>();
    var view = new TestPairingView();
    using var window = new PairingWindowController(manager, view, queue.Add, () => true);
    void Dispatch()
    {
        if (!queue.TryTake(out var next, TimeSpan.FromSeconds(5))) throw new Exception("Missing route read callback");
        next();
    }
    window.Open();
    Dispatch();
    view.Select(TestPairingView.PeersName, 0);
    if (!wrongIdentity) view.Click("Close device details");
    Dispatch();
    if (wrongIdentity ? !view.Disabled("Add connection") || !view.HasText("Couldn't read routes")
        : !view.HasText("No device selected.") || view.HasText("Test connections"))
        throw new Exception("Route loading must reject the wrong identity and retire results when details close.");
}
Console.WriteLine("Route identity and stale detail readback guards passed.");
{
    var legacy = new PairedDevice("Same name", false);
    var current = new PairedDevice("Same name", false);
    var manager = new PairingManager { Devices = [legacy, current], LegacyHostedPeer = legacy };
    manager.Routes.Add(new(PairingMode.Lan, "192.168.1.41", 48555));
    using var queue = new BlockingCollection<Action>();
    var view = new TestPairingView();
    using var window = new PairingWindowController(manager, view, queue.Add, () => true);
    void Dispatch()
    {
        if (!queue.TryTake(out var next, TimeSpan.FromSeconds(5))) throw new Exception("Missing legacy route callback");
        next();
    }
    window.Open();
    Dispatch();
    view.Select(TestPairingView.PeersName, 0);
    Dispatch();
    if (!view.Disabled("Add connection") || !view.Disabled("Test connections") ||
        !view.HasText("pair again") || view.Disabled("Open trusted listener"))
        throw new Exception("An older hosted peer must explain why adding is unavailable but still allow listening.");
    view.Select(TestPairingView.PeersName, 1);
    Dispatch();
    if (view.Disabled("Add connection") || view.Disabled("Test connections") || view.HasText("pair again"))
        throw new Exception("The current same-name peer must retain its saved-route controls.");
}
Console.WriteLine("Legacy hosted add guidance and current peer route controls passed.");
{
    var peer = new PairedDevice("QR phone", false);
    var manager = new PairingManager { Devices = [peer], RouteOwner = peer };
    manager.Routes.Add(new(PairingMode.Lan, "192.168.1.41", 48555));
    using var queue = new BlockingCollection<Action>();
    var view = new TestPairingView();
    using var window = new PairingWindowController(manager, view, queue.Add, () => true);
    void Dispatch()
    {
        if (!queue.TryTake(out var next, TimeSpan.FromSeconds(5))) throw new Exception("Missing per-peer route callback");
        next();
    }
    window.Open();
    Dispatch();
    view.Select(TestPairingView.PeersName, 0);
    if (!view.HasText("Test connections")) throw new Exception("A hosted QR peer's verified routes must be shown in its details.");
    Dispatch();
    if (view.Disabled("Test connections")) throw new Exception("Saved hosted route is not testable.");
}
foreach (bool host in new[] { true, false })
{
    var manager = new PairingManager { Devices = [new("Studio PC", !host)] };
    var lan = new PairingEndpoint(PairingMode.Lan, "fixture", "LAN", new(IPAddress.Parse("192.168.1.100"), 24, 1));
    var ethernet = new PairingEndpoint(PairingMode.Lan, "ethernet", "Ethernet", new(IPAddress.Parse("192.168.2.100"), 24, 2));
    var tail = new PairingEndpoint(PairingMode.Tailscale, "tail", "Tailscale", new(IPAddress.Parse("100.123.7.2"), 32, 9));
    using var queue = new BlockingCollection<Action>();
    var view = new TestPairingView();
    using var window = new PairingWindowController(manager, view, queue.Add, () => true, mode => mode == PairingMode.Lan ? [lan, ethernet] : [tail]);
    void Dispatch()
    {
        if (!queue.TryTake(out var next, TimeSpan.FromSeconds(5))) throw new Exception("Missing trusted UI callback");
        next();
    }
    window.Open();
    Dispatch();
    view.Select(TestPairingView.PeersName, 0);
    Dispatch(); // Read the selected device's routes before starting an action.
    if (host)
    {
        view.Click("Open trusted listener");
        view.Click("Manual LAN");
        Dispatch();
        view.EnterText("TCP port", "50453");
        view.Click("Open listener");
        Dispatch();
        if (manager.ListenerBatch is not { } opened || !opened.Endpoints.SequenceEqual([lan]) || opened.Port != 50453 ||
            !view.HasText("TCP port: 50453") ||
            !view.HasText("Listener is open") || manager.Requested is not null)
            throw new Exception("Host must open the scoped trusted listener, not enrollment");
        view.Click("Close listener");
        Dispatch();
        Dispatch();
        if (!manager.ConnectionToken.IsCancellationRequested) throw new Exception("Closing listener must cancel hosting");
    }
    else
    {
        if (!view.HasText("Studio PC") || !view.Disabled("Test connections") || !view.HasText("Add Device"))
            throw new Exception("No routes on joined coordinator yet");
        view.Click("Add connection");
        if (!view.HasText("Manual LAN") || !view.HasText("Tailscale"))
            throw new Exception("Adding a route must require an explicit transport choice.");
        view.Click("Tailscale");
        Dispatch();
        view.EnterText("Tailscale IPv4 or Storage endpoint", "storage-peer.example.test");
        view.Click("Verify and save");
        if (manager.RouteRequest is not null || !view.HasText("Tailscale connections do not resolve hostnames."))
            throw new Exception("A name entered in Tailscale mode must be rejected without starting a check.");
        view.Click("Back");
        view.Click("Manual LAN");
        Dispatch();
        view.Select(TestPairingView.Adapters, 1);
        view.EnterText("Host name, IPv4 or Storage endpoint", "storage://storage-peer.example.test:50453");
        view.Click("Verify and save");
        Dispatch();
        Dispatch();
        Dispatch();
        if (manager.RouteRequest != (manager.Devices.Single(), ethernet) ||
            manager.Routes.Single() != new ConnectionRoute(PairingMode.Lan, "storage-peer.example.test", 50453) || manager.Requested is not null)
            throw new Exception("Adding a route must verify the hostname on the selected adapter for the selected identity, not enroll again.");
        view.Click("Test connections");
        Dispatch();
        Dispatch();
        Dispatch();
        if (!view.HasText("Verified storage-peer.example.test:50453")) throw new Exception("Successful route was not reported");
        view.Click("Remove route");
        Dispatch();
        Dispatch();
        Dispatch();
        if (manager.Routes.Count != 0 || !view.Disabled("Test connections")) throw new Exception("Remove must refresh saved routes");
    }
}
Console.WriteLine("Trusted listener and saved-route window actions passed.");
foreach (string outcome in new[] { "cancel", "expire", "bind failure", "missing adapter" })
{
    var manager = new PairingManager { Devices = [new("Paired laptop", false)], HoldListenerReady = true };
    var lan = new PairingEndpoint(PairingMode.Lan, "wifi", "Wi-Fi", new(IPAddress.Parse("192.168.1.100"), 24, 1));
    var otherLan = lan with { AdapterId = "ethernet", Name = "Ethernet", Scope = new(IPAddress.Parse("192.168.2.100"), 24, 2) };
    var tail = new PairingEndpoint(PairingMode.Tailscale, "tail", "Tailscale", new(IPAddress.Parse("100.123.7.2"), 32, 9));
    using var queue = new BlockingCollection<Action>();
    var view = new TestPairingView();
    using var window = new PairingWindowController(manager, view, queue.Add, () => true,
        mode => mode == PairingMode.Lan ? [lan, otherLan] : outcome != "missing adapter" ? [tail] : []);
    void Dispatch()
    {
        if (!queue.TryTake(out var next, TimeSpan.FromSeconds(5))) throw new Exception("Missing dual listener UI callback");
        next();
    }
    window.Open();
    Dispatch();
    view.Select(TestPairingView.PeersName, 0);
    Dispatch(); // Read the selected device's routes before opening the listener picker.
    view.Click("Open trusted listener");
    view.Click("LAN and Tailscale");
    Dispatch();
    if (outcome == "missing adapter")
    {
        if (!view.Disabled("Open listener") || !view.HasText("No unique Tailscale") || manager.ListenerBatch is not null)
            throw new Exception("Dual mode must not silently open only LAN.");
        continue;
    }
    view.Select("LAN adapter and IPv4 address", 1);
    view.EnterText("TCP port", "70000");
    view.Click("Open listener");
    if (manager.ListenerBatch is not null || !view.HasText("Enter a TCP port"))
        throw new Exception("Invalid dual listener port must not start either listener.");
    view.EnterText("TCP port", "50455");
    view.Click("Open listener");
    if (manager.ListenerBatch is not { } opened || !opened.Endpoints.SequenceEqual([otherLan, tail]) || opened.Port != 50455 ||
        !view.HasText("192.168.2.100") || !view.HasText("100.123.7.2") || !view.HasText("TCP port: 50455") ||
        view.HasText("Listeners are open") || manager.Requested is not null)
        throw new Exception("Only the selected adapter per transport and the shared port should open; wait for Ready.");
    if (outcome == "bind failure") manager.ListenerReady.SetException(new System.Net.Sockets.SocketException());
    else
    {
        manager.ListenerReady.SetResult();
        Dispatch();
        if (!view.HasText("Listeners are open")) throw new Exception("Dual listener did not show Ready.");
        if (outcome == "cancel") view.Click("Close listeners");
        else manager.ListenerCompletion.SetException(new TimeoutException());
    }
    Dispatch();
    Dispatch();
    if (outcome == "cancel" && (!manager.ConnectionToken.IsCancellationRequested || !view.HasText("Trusted listeners closed")) ||
        outcome == "expire" && !view.HasText("Trusted listeners expired") ||
        outcome == "bind failure" && (!view.HasText("Neither is open") || view.HasText("Listeners are open")))
        throw new Exception($"The window must report the outcome for both listeners: {outcome}.");
}
Console.WriteLine("PASS controller handlers select one endpoint of each mode, require both, and report bind failure, closure and expiration");
foreach (bool host in new[] { false, true })
{
    var manager = new PairingManager();
    var tailscale = new PairingEndpoint(PairingMode.Tailscale, "fixture", "Tailscale", new(IPAddress.Parse("100.123.7.2"), 32, 9));
    using var queue = new BlockingCollection<Action>();
    var view = new TestPairingView();
    using var window = new PairingWindowController(manager, view, queue.Add, () => true, mode => mode == PairingMode.Tailscale ? [tailscale] : []);
    void Dispatch()
    {
        if (!queue.TryTake(out var loaded, TimeSpan.FromSeconds(5))) throw new Exception("Missing window callback");
        loaded();
    }
    window.Open();
    Dispatch();
    OpenCompatibility(view, manager, Dispatch);
    view.Click(host ? "Add device" : "Connect to a device");
    if (!view.HasText("Tailscale") || view.HasText("Looking for nearby devices"))
        throw new Exception("Mode choice must offer explicit Tailscale without triggering discovery");
    view.Click("Tailscale");
    Dispatch();
    if (view.HasText("Scan again") || !view.HasText("Tailscale IPv4") || view.HasText("MagicDNS"))
        throw new Exception("Tailscale should have only manual entry and no nearby scan");
    string start = host ? "Start offer" : "Connect";
    view.EnterText("TCP port", "123456");
    view.Click(start);
    if (manager.Requested is not null || !view.HasText("Enter a TCP port"))
        throw new Exception("Invalid separate port must not reach the pairing manager");
    view.EnterText("TCP port", "50000");
    string? input = host ? null : "storage://100.98.1.1:51000";
    if (input is not null)
    {
        view.EnterText("Tailscale IPv4 or Storage endpoint", "host.tail.example");
        view.Click(start);
        if (manager.Requested is not null || !view.HasText("Tailscale device IPv4"))
            throw new Exception("Tailscale hostname must be rejected before reaching the pairing manager");
        view.EnterText("Tailscale IPv4 or Storage endpoint", input);
        view.Click(start);
        if (manager.Requested is not null || !view.HasText("ports must match"))
            throw new Exception("Conflicting ports must not reach the pairing manager");
        view.EnterText("TCP port", "");
    }
    view.Click(start);
    if (manager.Requested != (tailscale, host ? 50000 : 51000, input))
        throw new Exception("Tailscale screen did not pass the adapter and selected TCP port to the pairing manager");
    if (host && (!view.HasText("100.123.7.2") || !view.HasText("TCP port: 50000")))
        throw new Exception("Tailscale offer must show the actual address and port for manual entry");
    window.Close();
    manager.Completion.SetCanceled(manager.Token);
    Dispatch();
}
foreach (bool close in new[] { false, true })
{
    var first = IPAddress.Parse("192.168.1.40");
    var second = IPAddress.Parse("192.168.2.40");
    var manager = new PairingManager();
    using var queue = new BlockingCollection<Action>();
    var view = new TestPairingView();
    using var window = new PairingWindowController(manager, view, queue.Add, () => true,
        localAddresses: () => [first, second]);
    void Dispatch()
    {
        if (!queue.TryTake(out var next, TimeSpan.FromSeconds(5))) throw new Exception("Missing QR callback");
        next();
    }
    window.Open();
    Dispatch();
    OpenCompatibility(view, manager, Dispatch);
    view.Click("Add Android phone");
    if (!view.Disabled("Show pairing QR")) throw new Exception("QR is unavailable until the address list loads.");
    Dispatch();
    view.Select("Local IPv4 addresses", 1);
    view.Click("Show pairing QR");
    if (!Equals(manager.QrAddress, second) || manager.Requested is not null)
        throw new Exception("QR enrollment must not start manual pairing or use the wrong address.");
    var modules = new ZXing.Common.BitMatrix(21);
    manager.DisplayQr!(modules);
    Dispatch();
    if (!ReferenceEquals(view.Qr, modules) || view.HasText("Preparing a one-time pairing code"))
        throw new Exception("The QR must replace its preparing notice.");
    if (close)
    {
        window.Close();
        window.Open();
        Dispatch();
        manager.DisplayQr(modules);
        Dispatch();
        if (view.Qr is not null || !manager.Token.IsCancellationRequested || view.HasText("Add Device"))
            throw new Exception("Reopen must not resurrect a retired QR or start a new attempt early.");
        manager.Completion.SetCanceled(manager.Token);
    }
    else
    {
        manager.DisplayQr(null);
        Dispatch();
        if (view.Qr is not null || !view.HasText("A device connected"))
            throw new Exception("The offer must disappear after a phone connects.");
        var decision = manager.ConfirmQr!(new("Test phone", "123456"), manager.Token);
        Dispatch();
        if (!view.HasText("123456") || !view.Focused("Cancel") || decision.IsCompleted)
            throw new Exception("The challenge must require a deliberate decision, with Cancel initially focused.");
        view.Click("Approve device");
        if (!decision.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult())
            throw new Exception("Explicit approval did not reach the QR host operation.");
        manager.Completion.SetResult();
    }
    Dispatch();
    Dispatch();
}
Console.WriteLine("Android QR adapter selection, offer lifecycle and explicit approval passed.");
var failures = new List<string>();
foreach (string path in new[] { "Cancel", "close before completion", "close and reopen before completion" })
{
    var manager = new PairingManager();
    using var queue = new BlockingCollection<Action>();
    var view = new TestPairingView();
    using var window = new PairingWindowController(manager, view, queue.Add, () => true);
    void Show() => window.Open();
    void Dispatch()
    {
        if (!queue.TryTake(out var next, TimeSpan.FromSeconds(5))) throw new Exception("Missing window callback");
        next();
    }
    void Check(bool condition, string message)
    {
        if (!condition) failures.Add($"{path}: {message}");
    }

    Show();
    Dispatch(); // Initial device list.
    OpenCompatibility(view, manager, Dispatch);
    view.Click("Add device");
    view.Click("Nearby LAN");
    Dispatch(); // Local addresses.
    switch (path)
    {
        case "Cancel": view.Click("Cancel"); break;
        case "close before completion": window.Close(); break;
        default:
            window.Close();
            Show();
            break;
    }
    Check(manager.Token.IsCancellationRequested, "the window should request cancellation");
    if (view.IsOpen)
    {
        Dispatch(); // Device list while the old pairing attempt is still pending.
        Check(!view.HasText("Add Device") && !view.HasText("Join a network"),
            "new pairing must be blocked until the previous attempt completes");
    }

    manager.Completion.SetException(new PairingUncertainException("Test fixture: remote save may have happened", new IOException()));
    Dispatch(); // Pairing completion, deliberately after cancellation/navigation.
    if (!view.IsOpen) Show();
    Dispatch(); // Post-completion device list.
    Check(view.HasText(Warning), "both-device warning lost on completion");

    manager.FailRead = true;
    window.Close();
    Show();
    Dispatch();
    Check(view.HasText(Warning) && view.HasText("Couldn't read"), "a failed refresh must not erase the warning or hide the read error");

    manager.FailRead = false;
    window.Close();
    Show();
    Dispatch();
    Check(view.HasText(Warning), "both-device warning lost on reopen");
}

// A confirmed pre-save cancellation is not an uncertain enrollment.
{
    var manager = new PairingManager();
    using var queue = new BlockingCollection<Action>();
    var view = new TestPairingView();
    using var window = new PairingWindowController(manager, view, queue.Add, () => true);
    void Dispatch()
    {
        if (!queue.TryTake(out var next, TimeSpan.FromSeconds(5))) throw new Exception("Missing window callback");
        next();
    }
    window.Open();
    Dispatch();
    OpenCompatibility(view, manager, Dispatch);
    view.Click("Add device");
    view.Click("Nearby LAN");
    Dispatch();
    view.Click("Cancel");
    Dispatch();
    manager.Completion.SetCanceled(manager.Token);
    Dispatch();
    Dispatch();
    if (view.HasText(Warning) || view.HasText("Pairing stopped.") || view.HasText("Pairing cancelled.") || !view.HasText("Add Device"))
        failures.Add("pre-save cancellation should return silently to a usable device list");
}

if (failures.Count > 0) throw new Exception(string.Join(Environment.NewLine, failures));
Console.WriteLine("Pairing window explicit Tailscale host/join, no discovery, endpoint and port validation passed.");
Console.WriteLine("Pairing window warning lifecycle passed.");

static void OpenCompatibility(TestPairingView view, PairingManager manager, Action dispatch)
{
    view.Click("Add Device");
    manager.PeerReady.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
    view.Click("Compatibility options");
    if (!manager.PeerToken.IsCancellationRequested || view.HasText("Compatibility pairing") ||
        manager.Requested is not null || manager.QrAddress is not null)
        throw new Exception("Compatibility must wait for the symmetric session to stop and must not start an offer automatically.");
    manager.PeerCompletion.SetCanceled(manager.PeerToken);
    dispatch();
    if (!view.HasText("Compatibility pairing")) throw new Exception("Explicit compatibility choice did not open.");
}