using System.Collections.Concurrent;
using System.Net;
using System.Runtime.Versioning;
using Storage.Service;
using Storage.Service.Pairing;

// The Win32 calls are in-memory stand-ins; execute the real window handlers and posted callbacks.
[assembly: SupportedOSPlatform("windows")]

const string Warning = "Pairing could not be confirmed. Check the paired-device lists on both devices before trying again.";
foreach (bool host in new[] { true, false })
{
    var manager = new PairingManager { Devices = [new("Studio PC", !host)] };
    var lan = new PairingEndpoint(PairingMode.Lan, "fixture", "LAN", new(IPAddress.Parse("192.168.1.100"), 24, 1));
    using var queue = new BlockingCollection<Action>();
    using var window = new PairingWindow(manager, queue.Add, () => true, mode => mode == PairingMode.Lan ? [lan] : []);
    void Dispatch()
    {
        if (!queue.TryTake(out var next, TimeSpan.FromSeconds(5))) throw new Exception("Missing trusted UI callback");
        next();
    }
    window.Show(new TrayWin32.Point(), 0);
    Dispatch();
    if (host)
    {
        TrayWin32.Click("Trusted listener");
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
        TrayWin32.Click("Saved connections");
        Dispatch();
        if (!TrayWin32.HasText("Studio PC") || !TrayWin32.Disabled("Test connections"))
            throw new Exception("No routes on joined coordinator yet");
        TrayWin32.Click("Add connection");
        TrayWin32.Click("Manual LAN");
        Dispatch();
        TrayWin32.EnterText(203, "storage://192.168.1.50:50453");
        TrayWin32.Click("Verify and save");
        Dispatch();
        Dispatch();
        if (manager.Routes.Single() != new ConnectionRoute(PairingMode.Lan, "192.168.1.50", 50453) || manager.Requested is not null)
            throw new Exception("Adding a route must verify the entered endpoint, not enroll again");
        TrayWin32.Click("Test connections");
        Dispatch();
        Dispatch();
        if (!TrayWin32.HasText("Check succeeded over LAN")) throw new Exception("Successful route was not reported");
        TrayWin32.Click("Remove route");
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
    TrayWin32.Click("Trusted listener");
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
        Check(new[] { "Add device", "Add Android phone", "Join a network" }.All(TrayWin32.Disabled),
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
