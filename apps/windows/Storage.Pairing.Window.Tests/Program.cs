using System.Collections.Concurrent;
using System.Net;
using System.Runtime.Versioning;
using Storage.Service;
using Storage.Service.Pairing;

// The Win32 calls are in-memory stand-ins; execute the real window handlers and posted callbacks.
[assembly: SupportedOSPlatform("windows")]

const string Warning = "Pairing could not be confirmed. Check the paired-device lists on both devices before trying again.";
{
    var manager = new PairingManager { Devices = [new("Studio PC", false), new("Travel PC", false)] };
    using var queue = new BlockingCollection<Action>();
    using var window = new PairingWindow(manager, queue.Add, () => true);
    window.Show(new TrayWin32.Point(), 0);
    if (!queue.TryTake(out var loaded, TimeSpan.FromSeconds(5))) throw new Exception("Missing device inventory");
    loaded();
    if (!TrayWin32.HasText("No device selected.") || TrayWin32.HasText("Trusted listener") ||
        !TrayWin32.HasText("Pair a device"))
        throw new Exception("Devices should start with an empty detail panel and only the host pairing action.");
    if (!TrayWin32.HasStyle("Pair a device", 0xf, 0xb) || !TrayWin32.ListHasStyle(201, 0x50))
        throw new Exception("Icon-only actions and device rows need owner drawing on standard accessible native controls.");
    var row = TrayWin32.DrawRow(201, 1);
    if (row.Text != "Travel PC" || row.Strokes == 0 || !row.Focused)
        throw new Exception("The selected device row must render its name, icon and visible keyboard focus.");
    TrayWin32.Select(201, 1);
    if (!TrayWin32.HasText($"Routes from {Environment.MachineName} to Travel PC") ||
        TrayWin32.HasText("Routes from " + Environment.MachineName + " to Studio PC"))
        throw new Exception("Only the selected device should own the route panel.");
    if (!TrayWin32.HasStyle("Close device details", 0xf, 0xb) || !TrayWin32.HasStyle("More device actions", 0xf, 0xb))
        throw new Exception("Detail actions must keep accessible names while painting only borderless glyphs.");
    TrayWin32.Click("Close device details");
    if (!TrayWin32.HasText("No device selected.") || !TrayWin32.ListFocused(201))
        throw new Exception("Closing details should clear selection and return focus to the list.");
}
foreach (string outcome in new[] { "Enter", "Escape", "Close", "Dispose", "Delete" })
{
    var other = new PairedDevice("Same name", false);
    var selected = new PairedDevice("Same name", false);
    var manager = new PairingManager { Devices = [other, selected] };
    using var queue = new BlockingCollection<Action>();
    using var window = new PairingWindow(manager, queue.Add, () => true);
    void Dispatch()
    {
        if (!queue.TryTake(out var next, TimeSpan.FromSeconds(5))) throw new Exception("Missing delete callback");
        next();
    }
    window.Show(new TrayWin32.Point(), 0);
    Dispatch();
    TrayWin32.Select(201, 1);
    Dispatch(); // Read the selected device's routes before opening confirmation.
    if (!TrayWin32.HasText("More device actions") || TrayWin32.HasText("Delete device"))
        throw new Exception("Delete must be behind the selected device's ellipsis.");
    TrayWin32.Click("More device actions");
    TrayWin32.Click("Delete device");
    if (!TrayWin32.HasText("Remove Same name?") || !TrayWin32.ButtonFocused("Cancel"))
        throw new Exception("Delete confirmation must name its target and focus Cancel.");
    nint confirm = TrayWin32.ButtonHandle("Delete device");
    switch (outcome)
    {
        case "Enter": if (!TrayWin32.Press(window, 0x0d)) throw new Exception("Enter must activate Cancel"); break;
        case "Escape": if (!TrayWin32.Press(window, 0x1b)) throw new Exception("Escape must cancel confirmation"); break;
        case "Close":
            TrayWin32.Close();
            window.Show(new TrayWin32.Point(), 0);
            Dispatch();
            break;
        case "Dispose":
            window.Dispose();
            window.Show(new TrayWin32.Point(), 0);
            if (TrayWin32.Window != 0 || manager.RemovedDevices.Count != 0)
                throw new Exception("Disposal must discard confirmation and prevent reopening a retired window.");
            continue;
        case "Delete":
            TrayWin32.Invoke(confirm);
            Dispatch(); // Worker result.
            Dispatch(); // Read back the list.
            if (!manager.RemovedDevices.SequenceEqual([selected]) || !manager.Devices.SequenceEqual([other]) ||
                !TrayWin32.HasText("No device selected.") || !TrayWin32.ListFocused(201) || TrayWin32.HasText("was removed from this PC"))
                throw new Exception("Delete must remove only the selected identity, clear its details and restore list focus without a success banner.");
            continue;
    }
    TrayWin32.Invoke(confirm); // A retired confirmation cannot target either device.
    if (manager.RemovedDevices.Count != 0 || !manager.Devices.SequenceEqual([other, selected]) ||
        (outcome == "Close" ? !TrayWin32.HasText("No device selected.") : !TrayWin32.ButtonFocused("More device actions")))
        throw new Exception($"{outcome} must discard confirmation and restore focus without removing any pairing.");
}
Console.WriteLine("Selected device deletion, default Cancel, Escape and close lifecycle passed.");
foreach (bool wrongIdentity in new[] { false, true })
{
    var peer = new PairedDevice("Studio PC", true);
    var manager = new PairingManager { Devices = [peer], RouteOwner = wrongIdentity ? new("Studio PC", true) : peer };
    manager.Routes.Add(new(PairingMode.Lan, "192.168.1.50", 50453));
    using var queue = new BlockingCollection<Action>();
    using var window = new PairingWindow(manager, queue.Add, () => true);
    void Dispatch()
    {
        if (!queue.TryTake(out var next, TimeSpan.FromSeconds(5))) throw new Exception("Missing route read callback");
        next();
    }
    window.Show(new TrayWin32.Point(), 0);
    Dispatch();
    TrayWin32.Select(201, 0);
    if (!wrongIdentity) TrayWin32.Click("Close device details");
    Dispatch();
    if (wrongIdentity ? !TrayWin32.Disabled("Add connection") || !TrayWin32.HasText("Couldn't read routes")
        : !TrayWin32.HasText("No device selected.") || TrayWin32.HasText("Test connections"))
        throw new Exception("Route loading must reject the wrong identity and retire results when details close.");
}
Console.WriteLine("Route identity and stale detail readback guards passed.");
{
    var legacy = new PairedDevice("Same name", false);
    var current = new PairedDevice("Same name", false);
    var manager = new PairingManager { Devices = [legacy, current], LegacyHostedPeer = legacy };
    manager.Routes.Add(new(PairingMode.Lan, "192.168.1.41", 48555));
    using var queue = new BlockingCollection<Action>();
    using var window = new PairingWindow(manager, queue.Add, () => true);
    void Dispatch()
    {
        if (!queue.TryTake(out var next, TimeSpan.FromSeconds(5))) throw new Exception("Missing legacy route callback");
        next();
    }
    window.Show(new TrayWin32.Point(), 0);
    Dispatch();
    TrayWin32.Select(201, 0);
    Dispatch();
    if (!TrayWin32.Disabled("Add connection") || !TrayWin32.Disabled("Test connections") ||
        !TrayWin32.HasText("pair again") || TrayWin32.Disabled("Open trusted listener"))
        throw new Exception("An older hosted peer must explain why adding is unavailable but still allow listening.");
    TrayWin32.Select(201, 1);
    Dispatch();
    if (TrayWin32.Disabled("Add connection") || TrayWin32.Disabled("Test connections") || TrayWin32.HasText("pair again"))
        throw new Exception("The current same-name peer must retain its saved-route controls.");
}
Console.WriteLine("Legacy hosted add guidance and current peer route controls passed.");
{
    var peer = new PairedDevice("QR phone", false);
    var manager = new PairingManager { Devices = [peer], RouteOwner = peer };
    manager.Routes.Add(new(PairingMode.Lan, "192.168.1.41", 48555));
    using var queue = new BlockingCollection<Action>();
    using var window = new PairingWindow(manager, queue.Add, () => true);
    void Dispatch()
    {
        if (!queue.TryTake(out var next, TimeSpan.FromSeconds(5))) throw new Exception("Missing per-peer route callback");
        next();
    }
    window.Show(new TrayWin32.Point(), 0);
    Dispatch();
    TrayWin32.Select(201, 0);
    if (!TrayWin32.HasText("Test connections")) throw new Exception("A hosted QR peer's verified routes must be shown in its details.");
    Dispatch();
    if (TrayWin32.Disabled("Test connections")) throw new Exception("Saved hosted route is not testable.");
}
foreach (bool host in new[] { true, false })
{
    var manager = new PairingManager { Devices = [new("Studio PC", !host)] };
    var lan = new PairingEndpoint(PairingMode.Lan, "fixture", "LAN", new(IPAddress.Parse("192.168.1.100"), 24, 1));
    var ethernet = new PairingEndpoint(PairingMode.Lan, "ethernet", "Ethernet", new(IPAddress.Parse("192.168.2.100"), 24, 2));
    var tail = new PairingEndpoint(PairingMode.Tailscale, "tail", "Tailscale", new(IPAddress.Parse("100.123.7.2"), 32, 9));
    using var queue = new BlockingCollection<Action>();
    using var window = new PairingWindow(manager, queue.Add, () => true, mode => mode == PairingMode.Lan ? [lan, ethernet] : [tail]);
    void Dispatch()
    {
        if (!queue.TryTake(out var next, TimeSpan.FromSeconds(5))) throw new Exception("Missing trusted UI callback");
        next();
    }
    window.Show(new TrayWin32.Point(), 0);
    Dispatch();
    TrayWin32.Select(201, 0);
    Dispatch(); // Read the selected device's routes before starting an action.
    if (host)
    {
        TrayWin32.Click("Open trusted listener");
        TrayWin32.Click("Manual LAN");
        Dispatch();
        TrayWin32.EnterText(204, "50453");
        TrayWin32.Click("Open listener");
        Dispatch();
        if (manager.ListenerBatch is not { } opened || !opened.Endpoints.SequenceEqual([lan]) || opened.Port != 50453 ||
            !TrayWin32.HasText("TCP port: 50453") ||
            !TrayWin32.HasText("Listener is open") || manager.Requested is not null)
            throw new Exception("Host must open the scoped trusted listener, not enrollment");
        TrayWin32.Click("Close listener");
        Dispatch();
        Dispatch();
        if (!manager.ConnectionToken.IsCancellationRequested) throw new Exception("Closing listener must cancel hosting");
    }
    else
    {
        if (!TrayWin32.HasText("Studio PC") || !TrayWin32.Disabled("Test connections") || TrayWin32.HasText("Pair a device"))
            throw new Exception("No routes on joined coordinator yet");
        TrayWin32.Click("Add connection");
        if (!TrayWin32.HasText("Manual LAN") || !TrayWin32.HasText("Tailscale"))
            throw new Exception("Adding a route must require an explicit transport choice.");
        TrayWin32.Click("Tailscale");
        Dispatch();
        TrayWin32.EnterText(203, "storage-peer.example.test");
        TrayWin32.Click("Verify and save");
        if (manager.RouteRequest is not null || !TrayWin32.HasText("Tailscale connections do not resolve hostnames."))
            throw new Exception("A name entered in Tailscale mode must be rejected without starting a check.");
        TrayWin32.Click("Back");
        TrayWin32.Click("Manual LAN");
        Dispatch();
        TrayWin32.Select(202, 1);
        TrayWin32.EnterText(203, "storage://storage-peer.example.test:50453");
        TrayWin32.Click("Verify and save");
        Dispatch();
        Dispatch();
        Dispatch();
        if (manager.RouteRequest != (manager.Devices.Single(), ethernet) ||
            manager.Routes.Single() != new ConnectionRoute(PairingMode.Lan, "storage-peer.example.test", 50453) || manager.Requested is not null)
            throw new Exception("Adding a route must verify the hostname on the selected adapter for the selected identity, not enroll again.");
        TrayWin32.Click("Test connections");
        Dispatch();
        Dispatch();
        Dispatch();
        if (!TrayWin32.HasText("Verified storage-peer.example.test:50453")) throw new Exception("Successful route was not reported");
        TrayWin32.Click("Remove route");
        Dispatch();
        Dispatch();
        Dispatch();
        if (manager.Routes.Count != 0 || !TrayWin32.Disabled("Test connections")) throw new Exception("Remove must refresh saved routes");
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
    using var window = new PairingWindow(manager, queue.Add, () => true,
        mode => mode == PairingMode.Lan ? [lan, otherLan] : outcome != "missing adapter" ? [tail] : []);
    void Dispatch()
    {
        if (!queue.TryTake(out var next, TimeSpan.FromSeconds(5))) throw new Exception("Missing dual listener UI callback");
        next();
    }
    window.Show(new TrayWin32.Point(), 0);
    Dispatch();
    TrayWin32.Select(201, 0);
    Dispatch(); // Read the selected device's routes before opening the listener picker.
    TrayWin32.Click("Open trusted listener");
    TrayWin32.Click("LAN and Tailscale");
    Dispatch();
    if (outcome == "missing adapter")
    {
        if (!TrayWin32.Disabled("Open listener") || !TrayWin32.HasText("No unique Tailscale") || manager.ListenerBatch is not null)
            throw new Exception("Dual mode must not silently open only LAN.");
        continue;
    }
    TrayWin32.Select(205, 1);
    TrayWin32.EnterText(204, "70000");
    TrayWin32.Click("Open listener");
    if (manager.ListenerBatch is not null || !TrayWin32.HasText("Enter a TCP port"))
        throw new Exception("Invalid dual listener port must not start either listener.");
    TrayWin32.EnterText(204, "50455");
    TrayWin32.Click("Open listener");
    if (manager.ListenerBatch is not { } opened || !opened.Endpoints.SequenceEqual([otherLan, tail]) || opened.Port != 50455 ||
        !TrayWin32.HasText("192.168.2.100") || !TrayWin32.HasText("100.123.7.2") || !TrayWin32.HasText("TCP port: 50455") ||
        TrayWin32.HasText("Listeners are open") || manager.Requested is not null)
        throw new Exception("Only the selected adapter per transport and the shared port should open; wait for Ready.");
    if (outcome == "bind failure") manager.ListenerReady.SetException(new System.Net.Sockets.SocketException());
    else
    {
        manager.ListenerReady.SetResult();
        Dispatch();
        if (!TrayWin32.HasText("Listeners are open")) throw new Exception("Dual listener did not show Ready.");
        if (outcome == "cancel") TrayWin32.Click("Close listeners");
        else manager.ListenerCompletion.SetException(new TimeoutException());
    }
    Dispatch();
    Dispatch();
    if (outcome == "cancel" && (!manager.ConnectionToken.IsCancellationRequested || !TrayWin32.HasText("Trusted listeners closed")) ||
        outcome == "expire" && !TrayWin32.HasText("Trusted listeners expired") ||
        outcome == "bind failure" && (!TrayWin32.HasText("Neither is open") || TrayWin32.HasText("Listeners are open")))
        throw new Exception($"The window must report the outcome for both listeners: {outcome}.");
}
Console.WriteLine("PASS native window handlers select one endpoint of each mode, require both, and report bind failure, closure and expiration");
foreach (bool host in new[] { false, true })
{
    var manager = new PairingManager();
    var tailscale = new PairingEndpoint(PairingMode.Tailscale, "fixture", "Tailscale", new(IPAddress.Parse("100.123.7.2"), 32, 9));
    using var queue = new BlockingCollection<Action>();
    using var window = new PairingWindow(manager, queue.Add, () => true, mode => mode == PairingMode.Tailscale ? [tailscale] : []);
    void Dispatch()
    {
        if (!queue.TryTake(out var loaded, TimeSpan.FromSeconds(5))) throw new Exception("Missing window callback");
        loaded();
    }
    window.Show(new TrayWin32.Point(), 0);
    Dispatch();
    if (host) TrayWin32.Click("Pair a device");
    TrayWin32.Click(host ? "Add device" : "Join a network");
    if (!TrayWin32.HasText("Tailscale") || TrayWin32.HasText("Looking for nearby devices"))
        throw new Exception("Mode choice must offer explicit Tailscale without triggering discovery");
    TrayWin32.Click("Tailscale");
    Dispatch();
    if (TrayWin32.HasText("Scan again") || !TrayWin32.HasText("Tailscale IPv4") || TrayWin32.HasText("MagicDNS"))
        throw new Exception("Tailscale should have only manual entry and no nearby scan");
    string start = host ? "Start offer" : "Connect";
    TrayWin32.EnterText(204, "123456");
    TrayWin32.Click(start);
    if (manager.Requested is not null || !TrayWin32.HasText("Enter a TCP port"))
        throw new Exception("Invalid separate port must not reach the pairing manager");
    TrayWin32.EnterText(204, "50000");
    string? input = host ? null : "storage://100.98.1.1:51000";
    if (input is not null)
    {
        TrayWin32.EnterText(203, "host.tail.example");
        TrayWin32.Click(start);
        if (manager.Requested is not null || !TrayWin32.HasText("Tailscale device IPv4"))
            throw new Exception("Tailscale hostname must be rejected before reaching the pairing manager");
        TrayWin32.EnterText(203, input);
        TrayWin32.Click(start);
        if (manager.Requested is not null || !TrayWin32.HasText("ports must match"))
            throw new Exception("Conflicting ports must not reach the pairing manager");
        TrayWin32.EnterText(204, "");
    }
    TrayWin32.Click(start);
    if (manager.Requested != (tailscale, host ? 50000 : 51000, input))
        throw new Exception("Tailscale screen did not pass the adapter and selected TCP port to the pairing manager");
    if (host && (!TrayWin32.HasText("100.123.7.2") || !TrayWin32.HasText("TCP port: 50000")))
        throw new Exception("Tailscale offer must show the actual address and port for manual entry");
    window.Close();
    manager.Completion.SetCanceled(manager.Token);
    Dispatch();
}
var failures = new List<string>();
foreach (string path in new[] { "Cancel", "close before completion", "Escape and reopen before completion" })
{
    var manager = new PairingManager();
    using var queue = new BlockingCollection<Action>();
    using var window = new PairingWindow(manager, queue.Add, () => true);
    void Show() => window.Show(new TrayWin32.Point(), 0);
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
    TrayWin32.Click("Pair a device");
    TrayWin32.Click("Add device");
    TrayWin32.Click("Nearby LAN");
    Dispatch(); // Local addresses.
    switch (path)
    {
        case "Cancel": TrayWin32.Click("Cancel"); break;
        case "close before completion": TrayWin32.Close(); break;
        default:
            var escape = new TrayWin32.Message { Hwnd = TrayWin32.Window, Id = 0x0100, WParam = 0x1b };
            Check(window.HandleMessage(ref escape), "Escape should close Devices");
            Show();
            break;
    }
    Check(manager.Token.IsCancellationRequested, "the window should request cancellation");
    if (TrayWin32.Window != 0)
    {
        Dispatch(); // Device list while the old pairing attempt is still pending.
        Check(!TrayWin32.HasText("Pair a device") && TrayWin32.Disabled("Join a network"),
            "new pairing must be blocked until the previous attempt completes");
    }

    manager.Completion.SetException(new PairingUncertainException("Test fixture: remote save may have happened", new IOException()));
    Dispatch(); // Pairing completion, deliberately after cancellation/navigation.
    if (TrayWin32.Window == 0) Show();
    Dispatch(); // Post-completion device list.
    Check(TrayWin32.HasText(Warning), "both-device warning lost on completion");

    manager.FailRead = true;
    TrayWin32.Click("Refresh");
    Dispatch();
    Check(TrayWin32.HasText(Warning) && TrayWin32.HasText("Couldn't read"), "a failed refresh must not erase the warning or hide the read error");

    manager.FailRead = false;
    TrayWin32.Close();
    Show();
    Dispatch();
    Check(TrayWin32.HasText(Warning), "both-device warning lost on reopen");
}

// A confirmed pre-save cancellation is not an uncertain enrollment.
{
    var manager = new PairingManager();
    using var queue = new BlockingCollection<Action>();
    using var window = new PairingWindow(manager, queue.Add, () => true);
    void Dispatch()
    {
        if (!queue.TryTake(out var next, TimeSpan.FromSeconds(5))) throw new Exception("Missing window callback");
        next();
    }
    window.Show(new TrayWin32.Point(), 0);
    Dispatch();
    TrayWin32.Click("Pair a device");
    TrayWin32.Click("Add device");
    TrayWin32.Click("Nearby LAN");
    Dispatch();
    TrayWin32.Click("Cancel");
    Dispatch();
    manager.Completion.SetCanceled(manager.Token);
    Dispatch();
    Dispatch();
    if (TrayWin32.HasText(Warning) || !TrayWin32.HasText("Pairing stopped."))
        failures.Add("pre-save cancellation should show the ordinary cancellation status, not the both-device warning");
}

if (failures.Count > 0) throw new Exception(string.Join(Environment.NewLine, failures));
Console.WriteLine("Pairing window explicit Tailscale host/join, no discovery, endpoint and port validation passed.");
Console.WriteLine("Pairing window warning lifecycle passed.");
