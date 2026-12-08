using System.Security.Authentication;

namespace Clover.Service.Pairing;

internal sealed partial class PairingWindowController
{
    private PairedDevice? connectionPeer;

    private static string ModeLabel(PairingMode mode) => mode == PairingMode.Lan ? "LAN" : "Tailscale";

    private void ShowConnectionModes(bool host, bool refresh = false)
    {
        if (attempt is not null || !running() || connectionPeer is null) return;
        Page(host ? "Trusted listener" : refresh ? "Refresh routes" : "Add connection", host
            ? "Open a temporary listener for already paired devices. No new device can enroll here."
            : refresh ? "Open a trusted listener on the other device on a port other than 48555 (default 48553). Choose how to reach it."
            : "Open a temporary trusted listener on the other device first. Choose the same connection type here.");
        Button("Manual LAN", () => ShowTrustedEndpoint(host, PairingMode.Lan, refresh));
        Button("Tailscale", () => ShowTrustedEndpoint(host, PairingMode.Tailscale, refresh));
        if (host) Button("LAN and Tailscale", ShowDualListener);
        Button("Back", () => ShowConnectionDevice());
    }

    private void ShowTrustedEndpoint(bool host, PairingMode mode, bool refresh)
    {
        if (attempt is not null || !running() || connectionPeer is not { } target) return;
        bool tail = mode == PairingMode.Tailscale;
        Page((refresh ? "Refresh routes over " : host ? "Listen over " : "Add connection over ") + ModeLabel(mode), tail
            ? "Connect both devices to Tailscale. Use the host’s Tailscale IPv4 address; Windows does not look up names in this mode."
            : "Choose your local adapter. Both devices must be on the same subnet.");
        var list = view.List("This PC’s adapter and IPv4 address", 88);
        var endpoints = new List<PairingEndpoint>();
        var address = host ? null : view.Edit(tail ? "Tailscale IPv4 or Clover endpoint" : "Host name, IPv4 or Clover endpoint", 270);
        var port = view.Edit("TCP port", 32, PairingDiscovery.TcpPort.ToString());
        var status = view.Label("Checking available adapters…");
        var start = Button(refresh ? "Refresh routes" : host ? "Open listener" : "Verify and save", () =>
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
                if (host) StartTrustedListeners(new[] { endpoint }, selectedPort);
                else if (refresh) StartConnectionOperation("Refreshing routes with the paired device…", async (ct, _) =>
                {
                    var outcome = await pairing.RefreshRoutesAsync(target, endpoint, input!, selectedPort, ct).ConfigureAwait(false);
                    if (outcome.Lan == RouteVerification.Verified && outcome.Tailscale == RouteVerification.Verified) return "";
                    return $"LAN: {RefreshStatus(outcome.Lan)}. Tailscale: {RefreshStatus(outcome.Tailscale)}. Existing routes for other modes were kept.";
                });
                else StartConnectionOperation("Verifying the endpoint with the paired device…", async (ct, _) =>
                {
                    await pairing.AddRouteAsync(target, endpoint, input!, selectedPort, ct).ConfigureAwait(false);
                    return "";
                });
            }
            catch (ArgumentException error) { status.Text = error.Message; }
        });
        start.Enabled = false;
        Button("Back", () => ShowConnectionModes(host, refresh)).Focus();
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

    private void ShowDualListener()
    {
        if (attempt is not null || !running()) return;
        Page("Listen over LAN and Tailscale", "Choose one IPv4 address per transport. Both listeners use the same TCP port.");
        var lan = view.List("LAN adapter and IPv4 address", 82);
        var tail = view.List("Tailscale adapter and IPv4 address", 58);
        var port = view.Edit("TCP port", 32, PairingDiscovery.TcpPort.ToString());
        var status = view.Label("Checking available adapters…");
        var lanEndpoints = new List<PairingEndpoint>();
        var tailEndpoints = new List<PairingEndpoint>();
        var start = Button("Open listener", () =>
        {
            int lanIndex = lan.SelectedIndex;
            int tailIndex = tail.SelectedIndex;
            if (lanIndex < 0 || lanIndex >= lanEndpoints.Count || tailIndex != 0 || tailEndpoints.Count != 1) return;
            try
            {
                string text = port.Text.Trim();
                int selectedPort = text.Length == 0 ? PairingDiscovery.TcpPort : PairingDiscovery.ParsePort(text);
                StartTrustedListeners(new[] { lanEndpoints[lanIndex], tailEndpoints[tailIndex] }, selectedPort);
            }
            catch (ArgumentException error) { status.Text = error.Message; }
        });
        start.Enabled = false;
        Button("Back", () => ShowConnectionModes(host: true)).Focus();
        _ = LoadAsync(generation);

        async Task LoadAsync(int page)
        {
            IReadOnlyList<PairingEndpoint> local = Array.Empty<PairingEndpoint>(), vpn = Array.Empty<PairingEndpoint>();
            string? error = null;
            try
            {
                var inventory = endpointInventory ?? PairingNetwork.Current;
                (local, vpn) = await Task.Run(() => (inventory(PairingMode.Lan), inventory(PairingMode.Tailscale))).ConfigureAwait(false);
            }
            catch { error = "Couldn't read available adapters. Reopen this screen to try again."; }
            post(() =>
            {
                if (!Current(page)) return;
                PopulateAdapterList(lan, lanEndpoints, local);
                PopulateAdapterList(tail, tailEndpoints, vpn.Count == 1 ? vpn : Array.Empty<PairingEndpoint>());
                start.Enabled = lanEndpoints.Count > 0 && tailEndpoints.Count == 1;
                status.Text = error ?? (lanEndpoints.Count == 0 ? "No eligible LAN adapter. Connect to the local network and reopen this screen."
                    : tailEndpoints.Count != 1 ? "No unique Tailscale IPv4 address. Connect Tailscale and reopen this screen."
                    : "Use the shown addresses and port when adding these routes on a paired device.");
            });
        }
    }

    private void StartTrustedListeners(IReadOnlyList<PairingEndpoint> endpoints, int port)
    {
        if (connectionPeer is not { } peer) return;
        StartConnectionOperation(endpoints.Count == 2 ? "Only previously paired devices can check these endpoints."
            : "Only previously paired devices can check this endpoint.", async (ct, ready) =>
        {
            await pairing.HostConnectionsAsync(peer, endpoints, port, ready, ct).ConfigureAwait(false);
            return endpoints.Count == 2 ? "Trusted listeners closed." : "Trusted listener closed.";
        }, endpoints, port);
    }

    private void ShowConnectionDevice(string? notice = null) => ShowDevices(notice, connectionPeer);

    private void StartConnectionOperation(string progress, Func<CancellationToken, Action, Task<string>> run,
        IReadOnlyList<PairingEndpoint>? host = null, int port = 0)
    {
        if (attempt is not null || !running()) return;
        Page(host is null ? "Checking routes" : "Trusted listener", progress);
        var peer = connectionPeer;
        IPairingText? status = null;
        bool dual = host?.Count == 2;
        if (host is not null)
        {
            for (int i = 0; i < host.Count; i++)
                view.Label($"{ModeLabel(host[i].Mode)} address: {host[i].Scope.Address}");
            view.Label($"TCP port: {port}");
            status = view.Label(dual ? "Opening both listeners…" : "Opening listener…");
        }
        var operation = new CancellationTokenSource();
        attempt = operation;
        IPairingControl? close = null;
        close = Button(host is null ? "Cancel" : dual ? "Close listeners" : "Close listener", () =>
        {
            operation.Cancel();
            close!.Enabled = false;
            if (status is not null) status.Text = dual ? "Closing both listeners…" : "Closing listener…";
        });
        close.Focus();
        _ = CompleteConnectionOperationAsync(generation, operation, status, run, host is not null, dual, peer);
    }

    private async Task CompleteConnectionOperationAsync(int page, CancellationTokenSource operation, IPairingText? status,
        Func<CancellationToken, Action, Task<string>> run, bool host, bool dual, PairedDevice? peer)
    {
        string notice;
        try
        {
            notice = await run(operation.Token, () => post(() =>
            {
                if (status is not null && Current(page) && ReferenceEquals(attempt, operation) && !operation.IsCancellationRequested)
                    status.Text = (dual ? "Listeners are open" : "Listener is open") +
                        " for up to three minutes. Keep this window open while the paired device checks.";
            })).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            notice = error switch
            {
                OperationCanceledException => dual ? "Trusted listeners closed." : host ? "Trusted listener closed."
                    : "Connection operation canceled. Saved routes are shown below.",
                TimeoutException when host => dual ? "Trusted listeners expired." : "Trusted listener expired.",
                PairingEndpointException endpoint => endpoint.Message,
                ConnectionUnavailableException unavailable => unavailable.Message,
                AuthenticationException or InvalidDataException => "The trusted check failed. No fallback was attempted after the trust failure.",
                _ when dual => "Couldn't open or keep both trusted listeners. Neither is open. Check both adapters, the port and Windows Firewall.",
                _ => host ? "Couldn't open or keep the trusted listener. Check the adapter, port and Windows Firewall."
                    : "Couldn't complete the trusted check or update saved routes. Device trust was not changed."
            };
        }
        post(() =>
        {
            if (!ReferenceEquals(attempt, operation)) { operation.Dispose(); return; }
            attempt = null;
            operation.Dispose();
            if (!open || !running()) return;
            ShowDevices(notice, Current(page) ? peer : null);
        });
    }
}