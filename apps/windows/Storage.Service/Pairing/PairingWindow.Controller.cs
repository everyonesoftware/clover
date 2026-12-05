using System.Net;
using ZXing.Common;

namespace Storage.Service.Pairing;

// All UI state is owned by the UI thread. Background callbacks are posted and generation-checked.
internal sealed partial class PairingWindowController(PairingManager pairing, IPairingView view, Action<Action> post,
    Func<bool> running, Func<PairingMode, IReadOnlyList<PairingEndpoint>>? endpointInventory = null,
    Func<IReadOnlyList<IPAddress>>? localAddresses = null) : IDisposable
{
    private const string UncertainNotice = "Pairing could not be confirmed. Check the paired-device lists on both devices before trying again.";
    private bool open, disposed;
    private int generation;
    private CancellationTokenSource? discovery, attempt;
    private bool pairingUncertain;
    private IReadOnlyList<NearbyDevice> nearby = Array.Empty<NearbyDevice>();

    internal void Open()
    {
        if (open || disposed || !running()) return;
        open = true;
        ShowDevices();
    }

    private bool Current(int page) => open && page == generation && running();

    private void Page(string title, string help)
    {
        ResetPage();
        view.ShowWorkflow(title, help);
    }

    private void ResetPage()
    {
        generation++;
        discovery?.Cancel();
        discovery = null;
        nearby = Array.Empty<NearbyDevice>();
        devicesPage = null;
    }

    private IPairingControl Button(string text, Action action, PairingArea area = PairingArea.Commands, bool primary = false) =>
        view.Button(text, OnCurrentPage(action), area, primary);

    private Action OnCurrentPage(Action action)
    {
        int page = generation;
        return () => { if (Current(page)) action(); };
    }

    private void ShowPairingChoices(bool canConnect)
    {
        if (attempt is not null || !running()) return;
        Page("Compatibility pairing", "Use these options only with devices that don't support the new Add Device flow. Both devices must approve.");
        Button("Add device", ShowHost);
        if (canConnect) Button("Connect to a device", ShowJoin);
        Button("Add Android phone", ShowQrAddresses);
        Button("Back", () => ShowDevices());
    }

    private void ShowQrAddresses()
    {
        if (attempt is not null || !running()) return;
        Page("Add Android phone", "Select this PC’s IPv4 address on the same Wi-Fi or local network as your phone.");
        var list = view.List("Local IPv4 addresses", 150);
        var status = view.Label("Checking local network addresses…");
        var addresses = new List<IPAddress>();
        var show = Button("Show pairing QR", () =>
        {
            int index = list.SelectedIndex;
            if (index >= 0 && index < addresses.Count) StartPairing(null, addresses[index]);
        });
        show.Enabled = false;
        Button("Back", () => ShowDevices()).Focus();
        _ = LoadQrAddressesAsync(generation, list, status, show, addresses);
    }

    private async Task LoadQrAddressesAsync(int page, IPairingList list, IPairingText status, IPairingControl show, List<IPAddress> displayed)
    {
        IReadOnlyList<IPAddress> addresses;
        try { addresses = await Task.Run(localAddresses ?? PairingDiscovery.LocalAddresses).ConfigureAwait(false); }
        catch { addresses = Array.Empty<IPAddress>(); }
        post(() =>
        {
            if (!Current(page)) return;
            foreach (var address in addresses)
            {
                list.Add(address.ToString());
                displayed.Add(address);
            }
            if (displayed.Count != 0)
            {
                list.SelectedIndex = 0;
                show.Enabled = true;
            }
            status.Text = displayed.Count == 0 ? "No LAN IPv4 address is available. Check your network and try again."
                : "You can try a different address if the phone can't connect.";
        });
    }

    private void ShowJoin()
    {
        if (attempt is not null || !running()) return;
        Page("Connect to a device", "Use the same connection mode as the device hosting the offer.");
        Button("Nearby LAN", ShowNearby);
        Button("Manual LAN", () => ShowManual(false, PairingMode.Lan));
        Button("Tailscale", () => ShowManual(false, PairingMode.Tailscale));
        view.Label("Nearby LAN scans your local network. Manual LAN and Tailscale connect directly to an address you enter.");
        Button("Back", () => ShowPairingChoices(true));
    }

    private void ShowNearby()
    {
        Page("Nearby LAN", "On the other device, select Add device → Nearby LAN. Keep both devices on the same local network.");
        var list = view.List("Nearby devices", 112);
        var notice = view.Label("Looking for nearby devices…");
        Button("Manual LAN", () => ShowManual(false, PairingMode.Lan));

        var connect = Button("Connect", () =>
        {
            int selected = list.SelectedIndex;
            if (selected >= 0 && selected < nearby.Count) StartPairing(nearby[selected].Address.ToString());
            else
            {
                notice.Text = "Select a nearby device, or choose Manual LAN.";
                list.Focus();
            }
        });
        Button("Scan again", () => FindNearby(list, notice));
        Button("Back", ShowJoin);
        connect.Focus();
        FindNearby(list, notice);
    }

    private void ShowHost()
    {
        if (attempt is not null || !running()) return;
        Page("Add device", "Choose how the other device will reach this PC. This opens a temporary offer, not shared storage.");
        Button("Nearby LAN", () => StartPairing(null));
        Button("Manual LAN", () => ShowManual(true, PairingMode.Lan));
        Button("Tailscale", () => ShowManual(true, PairingMode.Tailscale));
        view.Label("Nearby LAN uses port 48553. Manual LAN lets you choose an address and port. Tailscale requires manual entry on both devices.");
        Button("Back", () => ShowDevices());
    }

    private void ShowManual(bool host, PairingMode mode, bool trusted = false, bool refresh = false)
    {
        if (attempt is not null || !running()) return;
        bool tail = mode == PairingMode.Tailscale;
        var target = trusted && !host ? connectionPeer : null;
        Page((refresh ? "Refresh routes over " : trusted ? host ? "Listen over " : "Add connection over " : host ? "Host over " : "Join over ") + ModeLabel(mode), tail
            ? "Connect both devices to Tailscale. Use the host’s Tailscale IPv4 address; Windows does not look up names in this mode."
            : "Choose your local adapter. Both devices must be on the same subnet.");
        var list = view.List("This PC’s adapter and IPv4 address", 88);
        var endpoints = new List<PairingEndpoint>();
        var address = host ? null : view.Edit(tail ? "Tailscale IPv4 or Storage endpoint" : "Host name, IPv4 or Storage endpoint", 270);
        var port = view.Edit("TCP port", 32, PairingDiscovery.TcpPort.ToString());
        var status = view.Label("Checking available adapters…");
        var start = Button(refresh ? "Refresh routes" : trusted ? host ? "Open listener" : "Verify and save" : host ? "Start offer" : "Connect", () =>
        {
            int index = list.SelectedIndex;
            if (index < 0 || index >= endpoints.Count) return;
            try
            {
                string portText = port.Text.Trim();
                int selectedPort = portText.Length == 0 ? PairingDiscovery.TcpPort : PairingDiscovery.ParsePort(portText);
                string? input = address?.Text.Trim();
                if (input is not null)
                {
                    int actualPort = PairingDiscovery.ParseManualAddress(input, selectedPort, mode).Port;
                    if (portText.Length != 0 && actualPort != selectedPort)
                        throw new ArgumentException("The TCP ports must match if you enter one in both fields.");
                    selectedPort = actualPort;
                }
                var endpoint = endpoints[index];
                if (!trusted) StartPairing(input, endpoint: endpoint, port: selectedPort);
                else if (host) StartTrustedListeners(new[] { endpoint }, selectedPort);
                else if (refresh && target is not null) StartConnectionOperation("Refreshing routes with the paired device…", async (ct, _) =>
                {
                    var outcome = await pairing.RefreshRoutesAsync(target, endpoint, input!, selectedPort, ct).ConfigureAwait(false);
                    if (outcome.Lan == RouteVerification.Verified && outcome.Tailscale == RouteVerification.Verified) return "";
                    return $"LAN: {RefreshStatus(outcome.Lan)}. Tailscale: {RefreshStatus(outcome.Tailscale)}. Existing routes for other modes were kept.";
                });
                else if (target is not null) StartConnectionOperation("Verifying the endpoint with the paired device…", async (ct, _) =>
                {
                    await pairing.AddRouteAsync(target, endpoint, input!, selectedPort, ct).ConfigureAwait(false);
                    return "";
                });
            }
            catch (ArgumentException error) { status.Text = error.Message; }
        });
        start.Enabled = false;
        Button("Back", () => { if (trusted) ShowConnectionModes(host, refresh); else if (host) ShowHost(); else ShowJoin(); }).Focus();
        _ = LoadEndpointsAsync(generation, mode, list, status, start, endpoints, host);
    }

    private static string RefreshStatus(RouteVerification status) => status switch
    {
        RouteVerification.Verified => "verified and saved",
        RouteVerification.AuthenticationRejected => "authentication rejected",
        RouteVerification.Unavailable => "unavailable",
        _ => "not offered"
    };

    private async Task LoadEndpointsAsync(int page, PairingMode mode, IPairingList list, IPairingText status, IPairingControl start,
        List<PairingEndpoint> displayed, bool host)
    {
        IReadOnlyList<PairingEndpoint> endpoints;
        try { endpoints = await Task.Run(() => (endpointInventory ?? PairingNetwork.Current)(mode)).ConfigureAwait(false); }
        catch { endpoints = Array.Empty<PairingEndpoint>(); }
        post(() =>
        {
            if (!Current(page)) return;
            PopulateAdapterList(list, displayed, endpoints);
            start.Enabled = displayed.Count > 0;
            status.Text = displayed.Count == 0 ? mode == PairingMode.Tailscale
                ? "No unique Tailscale IPv4 address. Connect Tailscale, then reopen this screen."
                : "No eligible LAN adapter. Connect to the local network, then reopen this screen."
                : host ? "Use the same TCP port on the other device. The default is 48553."
                : "Enter the port in either field, or leave it blank to use 48553.";
        });
    }

    private static void PopulateAdapterList(IPairingList list, List<PairingEndpoint> displayed, IReadOnlyList<PairingEndpoint> endpoints)
    {
        foreach (var endpoint in endpoints)
        {
            list.Add($"{endpoint.Name} · {endpoint.Scope.Address}");
            displayed.Add(endpoint);
        }
        if (displayed.Count > 0) list.SelectedIndex = 0;
    }

    private void FindNearby(IPairingList list, IPairingText notice)
    {
        if (discovery is not null) return;
        discovery = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        nearby = Array.Empty<NearbyDevice>();
        list.Clear();
        notice.Text = "Looking for nearby devices…";
        _ = FindNearbyAsync(generation, discovery, list, notice);
    }

    private async Task FindNearbyAsync(int page, CancellationTokenSource search, IPairingList list, IPairingText notice)
    {
        IReadOnlyList<NearbyDevice>? results = null;
        try { results = await Task.Run(() => PairingDiscovery.FindAsync(search.Token)).ConfigureAwait(false); }
        catch { /* Manual connection is still available if discovery fails. */ }
        post(() =>
        {
            bool ownsSearch = ReferenceEquals(discovery, search);
            search.Dispose();
            if (!ownsSearch) return;
            discovery = null;
            if (!Current(page)) return;
            const string manual = "Choose Manual LAN to enter a hostname or IP address. Check Wi-Fi and firewall settings if needed.";
            if (results is null || results.Count == 0)
            {
                notice.Text = (results is null ? "Discovery unavailable. " : "No nearby devices found. ") + manual;
                return;
            }
            var displayed = new List<NearbyDevice>();
            foreach (var device in results)
            {
                list.Add($"{device.Name} · {device.Address}");
                displayed.Add(device);
            }
            nearby = displayed;
            notice.Text = "Select a nearby device, or choose Manual LAN.";
        });
    }

    private void StartPairing(string? address, IPAddress? qrAddress = null, PairingEndpoint? endpoint = null,
        int port = PairingDiscovery.TcpPort)
    {
        if (attempt is not null || !running()) return;
        pairingUncertain = false;
        bool host = address is null;
        IPairingText? qrStatus = null;
        if (qrAddress is not null)
        {
            Page("Scan pairing QR", $"Open Storage Service on your phone and scan here. Both devices must be on the same local network ({qrAddress}).");
            qrStatus = view.Label("Preparing a one-time pairing code…");
        }
        else Page(host ? "Add device" : "Connecting…", host
            ? endpoint?.Mode == PairingMode.Tailscale ? "Choose Tailscale on the other device and enter the address below."
                : "In older versions of Storage Service for Windows, choose Devices → Join a network. In newer versions, choose Devices → + → Compatibility options → Connect to a device. For manual LAN, use the address and TCP port shown here."
            : "Keep both devices open. Compare the confirmation codes when they appear.");
        if (host && endpoint is not null)
        {
            view.Label($"Address: {endpoint.Scope.Address}");
            view.Label($"TCP port: {port}");
            view.Label(PairingNetwork.Advertises(endpoint.Mode, port) ? "Waiting for LAN connections…" : "Waiting for a manual connection…");
        }
        else if (host && qrAddress is null)
        {
            view.Label($"Host name: {Environment.MachineName}");
            var addresses = view.List("Local IPv4 addresses", 110);
            var notice = view.Label("Checking local network addresses…");
            _ = LoadAddressesAsync(generation, addresses, notice);
        }
        else if (!host) view.Label("Waiting for the other device…");
        Button("Cancel", CancelPairing).Focus();
        attempt = new CancellationTokenSource(); // The manager owns the protocol deadline.
        _ = PairAsync(generation, attempt, address, qrAddress, qrStatus, endpoint, port);
    }

    private async Task LoadAddressesAsync(int page, IPairingList list, IPairingText notice)
    {
        try
        {
            var addresses = await Task.Run(localAddresses ?? PairingDiscovery.LocalAddresses).ConfigureAwait(false);
            post(() =>
            {
                if (!Current(page)) return;
                foreach (var address in addresses) list.Add(address.ToString());
                notice.Text = addresses.Count == 0
                    ? "No LAN IPv4 address detected. Check your local network and try again."
                    : "Waiting for a connection. If this PC isn't reachable, check your local network and firewall.";
            });
        }
        catch
        {
            post(() => { if (Current(page)) notice.Text = "Couldn't read local addresses. Check your network settings."; });
        }
    }

    private void CancelPairing()
    {
        if (attempt is null) return;
        attempt.Cancel();
        ShowDevices();
    }

    private async Task PairAsync(int startPage, CancellationTokenSource operation, string? address, IPAddress? qrAddress, IPairingText? qrStatus,
        PairingEndpoint? endpoint, int port)
    {
        bool host = address is null;
        bool rejected = false;
        bool uncertain = false;
        string? outcome;
        try
        {
            void DisplayQr(BitMatrix? modules) => post(() =>
            {
                if (!Current(startPage) || !ReferenceEquals(attempt, operation) || operation.IsCancellationRequested) return;
                view.ShowQr(modules);
                if (qrStatus is not null)
                {
                    qrStatus.Visible = modules is null;
                    if (modules is null) qrStatus.Text = "A device connected. Waiting to verify the connection…";
                }
            });

            async Task<bool> Confirm(PairingChallenge challenge, CancellationToken ct)
            {
                using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct, operation.Token);
                var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                post(() =>
                {
                    if (!Current(startPage) || !ReferenceEquals(attempt, operation) || waiting.IsCancellationRequested)
                    {
                        decision.TrySetResult(false);
                        return;
                    }
                    ShowChallenge(challenge, host, waiting.Token, decision);
                });
                bool approved = await decision.Task.WaitAsync(waiting.Token).ConfigureAwait(false);
                rejected = !approved;
                return approved;
            }

            await (qrAddress is not null ? pairing.HostQrAsync(qrAddress, DisplayQr, Confirm, operation.Token)
                : host ? pairing.HostAsync(Confirm, operation.Token, endpoint, port)
                : pairing.JoinAsync(address!, Confirm, operation.Token, endpoint, port)).ConfigureAwait(false);
            outcome = rejected ? "Codes didn't match. No device was approved." : "Device paired.";
        }
        catch (Exception error)
        {
            uncertain = error is PairingUncertainException;
            outcome = error switch
            {
                PairingUncertainException => UncertainNotice,
                _ when rejected => "Codes didn't match. No device was approved.",
                TimeoutException => "Pairing timed out. Check both devices and try again.",
                PairingEndpointException endpointError => endpointError.Message,
                OperationCanceledException => null,
                _ when endpoint?.Mode == PairingMode.Tailscale => "Couldn't complete pairing. Check Tailscale connectivity, the port and Windows Firewall.",
                _ => "Couldn't complete pairing. Check the local network and firewall, then try again."
            };
        }
        post(() =>
        {
            operation.Dispose();
            if (!ReferenceEquals(attempt, operation)) return;
            attempt = null;
            // Cancellation only requests a stop; the exchange may already have saved trust.
            // Keep its result even if Close destroyed the window before this callback arrived.
            pairingUncertain = uncertain;
            if (open && running()) ShowDevices(outcome);
        });
    }

    private void ShowChallenge(PairingChallenge challenge, bool host, CancellationToken token, TaskCompletionSource<bool> decision)
    {
        Page("Do these codes match?", "Compare this code with the one on the other device. Only continue if they match.");
        view.Label(challenge.PeerName);
        view.Label(challenge.Code, style: PairingTextStyle.Code);
        var status = view.Label("Both devices must confirm before pairing can finish.");
        IPairingControl? approve = null, reject = null;
        void Decide(bool approved)
        {
            if (token.IsCancellationRequested || !decision.TrySetResult(approved)) return;
            approve!.Enabled = false;
            reject!.Enabled = false;
            status.Text = approved ? "Waiting for the other device to confirm…" : "Stopping pairing…";
        }
        approve = Button(host ? "Approve device" : "Codes match", () => Decide(true));
        reject = Button("Codes don't match", () => Decide(false));
        Button("Cancel", CancelPairing).Focus();
    }

    internal void Close()
    {
        if (!open) return;
        open = false;
        ResetPage();
        attempt?.Cancel();
        connectionPeer = null;
        view.Clear();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Close();
    }
}