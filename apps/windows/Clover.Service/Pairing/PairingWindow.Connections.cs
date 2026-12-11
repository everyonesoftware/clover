using System.Security.Authentication;

namespace Clover.Service.Pairing;

internal sealed partial class PairingWindowController
{
    private PairedDevice? connectionPeer;
    private static string ModeLabel(PairingMode _) => "LAN";

    private void ShowConnectionModes(bool host, bool refresh = false) => ShowTrustedEndpoint(host, refresh);

    private void ShowTrustedEndpoint(bool host, bool refresh)
    {
        if (attempt is not null || !running() || connectionPeer is not { } target) return;
        const PairingMode mode = PairingMode.Lan;
        Page(refresh ? "Refresh LAN routes" : host ? "Listen over LAN" : "Add LAN connection",
            "Choose your local adapter. Both devices must be on the same subnet. Open a trusted listener on the other device before verifying a route.");
        var list = view.List("This PC’s adapter and IPv4 address", 88);
        var endpoints = new List<PairingEndpoint>();
        var address = host ? null : view.Edit("Host name, IPv4 or Clover endpoint", 270);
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
                if (host) StartTrustedListener(endpoint, selectedPort);
                else if (refresh) StartConnectionOperation("Refreshing routes with the paired device…", async (ct, _) =>
                {
                    var outcome = await pairing.RefreshRoutesAsync(target, endpoint, input!, selectedPort, ct).ConfigureAwait(false);
                    return outcome.Lan == RouteVerification.Verified ? "" : $"LAN: {RefreshStatus(outcome.Lan)}. Existing routes were kept.";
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
        Button("Back", () => ShowConnectionDevice()).Focus();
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
            status.Text = displayed.Count == 0 ? "No eligible LAN adapter. Connect to the local network, then reopen this screen."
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

    private void StartTrustedListener(PairingEndpoint endpoint, int port)
    {
        if (connectionPeer is not { } peer) return;
        StartConnectionOperation("Only previously paired devices can check this endpoint.", async (ct, ready) =>
        {
            await pairing.HostConnectionsAsync(peer, new[] { endpoint }, port, ready, ct).ConfigureAwait(false);
            return "Trusted listener closed.";
        }, endpoint, port);
    }

    private void ShowConnectionDevice(string? notice = null) => ShowDevices(notice, connectionPeer);

    private void StartConnectionOperation(string progress, Func<CancellationToken, Action, Task<string>> run,
        PairingEndpoint? host = null, int port = 0)
    {
        if (attempt is not null || !running()) return;
        Page(host is null ? "Checking routes" : "Trusted listener", progress);
        var peer = connectionPeer;
        IPairingText? status = null;
        if (host is not null)
        {
            view.Label($"LAN address: {host.Scope.Address}");
            view.Label($"TCP port: {port}");
            status = view.Label("Opening listener…");
        }
        var operation = new CancellationTokenSource();
        attempt = operation;
        IPairingControl? close = null;
        close = Button(host is null ? "Cancel" : "Close listener", () =>
        {
            operation.Cancel();
            close!.Enabled = false;
            if (status is not null) status.Text = "Closing listener…";
        });
        close.Focus();
        _ = CompleteConnectionOperationAsync(generation, operation, status, run, host is not null, peer);
    }

    private async Task CompleteConnectionOperationAsync(int page, CancellationTokenSource operation, IPairingText? status,
        Func<CancellationToken, Action, Task<string>> run, bool host, PairedDevice? peer)
    {
        string notice;
        try
        {
            notice = await run(operation.Token, () => post(() =>
            {
                if (status is not null && Current(page) && ReferenceEquals(attempt, operation) && !operation.IsCancellationRequested)
                    status.Text = "Listener is open for up to three minutes. Keep this window open while the paired device checks.";
            })).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            notice = error switch
            {
                OperationCanceledException => host ? "Trusted listener closed."
                    : "Connection operation canceled. Saved routes are shown below.",
                TimeoutException when host => "Trusted listener expired.",
                PairingEndpointException endpoint => endpoint.Message,
                ConnectionUnavailableException unavailable => unavailable.Message,
                AuthenticationException or InvalidDataException => "The trusted check failed. No fallback was attempted after the trust failure.",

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