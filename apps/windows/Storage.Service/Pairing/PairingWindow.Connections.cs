using System.Security.Authentication;
using static Storage.Service.TrayWin32;

namespace Storage.Service.Pairing;

internal sealed partial class PairingWindow
{
    private const int ConnectionLanList = 205, ConnectionTailscaleList = 206;
    private bool hostingConnections;

    private static string ModeLabel(PairingMode mode) => mode == PairingMode.Lan ? "LAN" : "Tailscale";

    private void ShowConnectionModes(bool host)
    {
        if (attempt is not null || !running()) return;
        Page(host ? "Trusted listener" : "Add connection", host
            ? "Open a temporary listener for already paired devices. No new device can enroll here."
            : "Choose the route the coordinator opened. The endpoint is saved only after a trusted check succeeds.");
        Button("Manual LAN", 24, 125, 124, () => ShowManual(host, PairingMode.Lan, trusted: true));
        Button("Tailscale", 160, 125, 124, () => ShowManual(host, PairingMode.Tailscale, trusted: true));
        if (host) Button("LAN and Tailscale", 296, 125, 162, ShowDualListener);
        Button("Back", 24, 370, 100, () => { if (host) ShowDevices(); else ShowSavedConnections(); });
        FocusFirstButton();
    }

    private void ShowDualListener()
    {
        if (attempt is not null || !running()) return;
        Page("Listen over LAN and Tailscale", "Choose one IPv4 address per transport. Both listeners use the same TCP port.");
        Label("LAN adapter and IPv4 address", 120, 23);
        nint lan = ListBox(144, 53, ConnectionLanList);
        Label("Tailscale adapter and IPv4 address", 201, 23);
        nint tail = ListBox(225, 47, ConnectionTailscaleList);
        Add("Static", "TCP port", 24, 281, 86, 24, 0x80);
        nint port = Edit("", 115, 277, 117, 204, 32);
        SendText(port, 0x1501, 1, PairingDiscovery.TcpPort.ToString());
        nint status = Label("Checking available adapters…", 314, 54);
        var lanEndpoints = new List<PairingEndpoint>();
        var tailEndpoints = new List<PairingEndpoint>();
        nint start = Button("Open listener", 24, 370, 132, () =>
        {
            int lanIndex = (int)SendMessage(lan, 0x0188, 0, 0);
            int tailIndex = (int)SendMessage(tail, 0x0188, 0, 0);
            if (lanIndex < 0 || lanIndex >= lanEndpoints.Count || tailIndex != 0 || tailEndpoints.Count != 1) return;
            try
            {
                string text = ReadEdit(port, 33);
                int selectedPort = text.Length == 0 ? PairingDiscovery.TcpPort : PairingDiscovery.ParsePort(text);
                StartTrustedListeners([lanEndpoints[lanIndex], tailEndpoints[tailIndex]], selectedPort);
            }
            catch (ArgumentException error) { SetWindowText(status, error.Message); }
        });
        EnableWindow(start, false);
        Focus(Button("Back", 168, 370, 100, () => ShowConnectionModes(host: true)));
        _ = LoadAsync(generation);

        async Task LoadAsync(int page)
        {
            IReadOnlyList<PairingEndpoint> local = [], vpn = [];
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
                PopulateAdapterList(tail, tailEndpoints, vpn.Count == 1 ? vpn : []);
                EnableWindow(start, lanEndpoints.Count > 0 && tailEndpoints.Count == 1);
                SetWindowText(status, error ?? (lanEndpoints.Count == 0 ? "No eligible LAN adapter. Connect to the local network and reopen this screen."
                    : tailEndpoints.Count != 1 ? "No unique Tailscale IPv4 address. Connect Tailscale and reopen this screen."
                    : "Use the shown addresses and port when adding these routes on a paired device."));
            });
        }
    }

    private void StartTrustedListeners(IReadOnlyList<PairingEndpoint> endpoints, int port) =>
        StartConnectionOperation(endpoints.Count == 2 ? "Only previously paired devices can check these endpoints."
            : "Only previously paired devices can check this endpoint.", async (ct, ready) =>
        {
            await pairing.HostConnectionsAsync(endpoints, port, ready, ct).ConfigureAwait(false);
            return endpoints.Count == 2 ? "Trusted listeners closed." : "Trusted listener closed.";
        }, endpoints, port);

    private void ShowSavedConnections(string? notice = null)
    {
        Page("Saved connections", "Check reachability to your paired coordinator. A successful check is not ongoing online status.");
        nint coordinator = Label("Reading saved connections…", 120, 29);
        nint list = ListBox(155, 107, NearbyList);
        nint status = Label(notice ?? "", 280, 82);
        var routes = new List<ConnectionRoute>();
        nint add = Button("Add connection", 24, 370, 132, () => ShowConnectionModes(host: false));
        nint test = Button("Test connections", 166, 370, 132, () => StartConnectionOperation("Checking saved connections…", async (ct, _) =>
        {
            var success = await pairing.TestRoutesAsync(ct).ConfigureAwait(false);
            return $"Check succeeded over {ModeLabel(success.Mode)} ({success.Host}:{success.Port}).";
        }));
        nint remove = Button("Remove route", 308, 370, 116, () =>
        {
            int selected = (int)SendMessage(list, 0x0188, 0, 0);
            if (selected < 0 || selected >= routes.Count) return;
            var route = routes[selected];
            StartConnectionOperation("Removing the selected route…", async (ct, _) =>
            {
                await pairing.RemoveRouteAsync(route, ct).ConfigureAwait(false);
                return $"Removed the {ModeLabel(route.Mode)} route. Device trust was not changed.";
            });
        });
        foreach (var button in new[] { add, test, remove }) EnableWindow(button, false);
        Focus(Button("Back", 434, 370, 60, () => ShowDevices()));
        _ = LoadConnectionsAsync(generation, coordinator, list, status, add, test, remove, routes, notice);
    }

    private async Task LoadConnectionsAsync(int page, nint coordinator, nint list, nint status, nint add, nint test, nint remove,
        List<ConnectionRoute> displayed, string? notice)
    {
        try
        {
            var saved = await Task.Run(pairing.ListRoutes).ConfigureAwait(false);
            post(() =>
            {
                if (!Current(page)) return;
                SetWindowText(coordinator, $"Coordinator: {saved.Coordinator.Name}");
                foreach (var route in saved.Routes.OrderBy(route => route.Mode))
                    if (SendText(list, 0x0180, 0, $"{ModeLabel(route.Mode)} · {route.Host}:{route.Port}") >= 0) displayed.Add(route);
                EnableWindow(add, true);
                EnableWindow(test, displayed.Count > 0);
                EnableWindow(remove, displayed.Count > 0);
                if (displayed.Count > 0) SendMessage(list, 0x0186, 0, 0);
                SetWindowText(status, notice ?? (displayed.Count == 0 ? "No routes saved. Add a connection to get started."
                    : "Testing prefers LAN. Tailscale is tried only after a transport failure. Adding the same type replaces it after verification."));
            });
        }
        catch
        {
            post(() =>
            {
                if (!Current(page)) return;
                SetWindowText(coordinator, "Saved connections unavailable");
                SetWindowText(status, "Couldn't read saved connections for your paired coordinator. No trust was changed.");
            });
        }
    }

    private void StartConnectionOperation(string progress, Func<CancellationToken, Action, Task<string>> run,
        IReadOnlyList<PairingEndpoint>? host = null, int port = 0)
    {
        if (attempt is not null || !running()) return;
        Page(host is null ? "Saved connections" : "Trusted listener", progress);
        nint status = 0;
        bool dual = host?.Count == 2;
        if (host is not null)
        {
            for (int i = 0; i < host.Count; i++)
                Label($"{ModeLabel(host[i].Mode)} address: {host[i].Scope.Address}", 125 + 33 * i, 29);
            Label($"TCP port: {port}", dual ? 191 : 165, 29);
            status = Label(dual ? "Opening both listeners…" : "Opening listener…", 230, 72);
        }
        var operation = new CancellationTokenSource();
        attempt = operation;
        nint close = 0;
        close = Button(host is null ? "Cancel" : dual ? "Close listeners" : "Close listener", 24, 370, 132, () =>
        {
            operation.Cancel();
            EnableWindow(close, false);
            if (status != 0) SetWindowText(status, dual ? "Closing both listeners…" : "Closing listener…");
        });
        Focus(close);
        _ = CompleteConnectionOperationAsync(generation, operation, status, run, host is not null, dual);
    }

    private async Task CompleteConnectionOperationAsync(int page, CancellationTokenSource operation, nint status,
        Func<CancellationToken, Action, Task<string>> run, bool host, bool dual)
    {
        string notice;
        try
        {
            notice = await run(operation.Token, () => post(() =>
            {
                if (status != 0 && Current(page) && ReferenceEquals(attempt, operation) && !operation.IsCancellationRequested)
                    SetWindowText(status, (dual ? "Listeners are open" : "Listener is open") +
                        " for up to three minutes. Keep this window open while the paired device checks.");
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
            if (hwnd == 0 || !running()) return;
            if (Current(page) && !host) ShowSavedConnections(notice);
            else ShowDevices(notice);
        });
    }
}