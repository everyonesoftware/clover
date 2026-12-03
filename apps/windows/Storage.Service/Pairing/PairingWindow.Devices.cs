using static Storage.Service.TrayWin32;

namespace Storage.Service.Pairing;

internal sealed partial class PairingWindow
{
    private const int DetailLeft = 197, DetailWidth = 296;
    private nint deviceList;
    private DevicesPage? devicesPage;
    private Action? dismissDeviceAction;

    private sealed class DevicesPage(int generation, nint status)
    {
        internal int Generation { get; } = generation;
        internal nint Status { get; } = status;
        internal List<PairedDevice> Peers { get; } = [];
        internal List<nint> Detail { get; } = [];
        internal bool CanHost { get; set; }
        internal PairedDevice? Selected { get; set; }
        internal bool Confirming { get; set; }
        internal int DetailVersion { get; set; }
        internal nint More { get; set; }
        internal nint RouteList { get; set; }
    }

    private void ShowDevices(string? notice = null, PairedDevice? select = null)
    {
        ResetPage();
        connectionPeer = null;
        if (pairingUncertain) notice = UncertainNotice;
        Add("Static", "Paired devices", 24, 26, 114, 28, 0x80);
        // Keep actual list strings for MSAA/UIA. Only the row paint is custom.
        deviceList = Add("ListBox", "", 24, 62, 146, 247, 0x00210151, DeviceList);
        ResizeDeviceRows(); // LBS_OWNERDRAWFIXED | LBS_HASSTRINGS, in addition to the standard styles.
        EnableWindow(deviceList, false);
        nint status = Label(notice ?? "Loading paired devices…", 318, 49);
        var page = devicesPage = new DevicesPage(generation, status);
        nint join = Button("Join a network", 24, 370, 122, ShowJoin);
        ShowWindow(join, 0);
        EnableWindow(join, false);
        nint refresh = Button("Refresh", 412, 370, 81, () => ShowDevices(notice, page.Selected));
        RenderDevice(page, null);
        if (attempt is not null)
        {
            // Existing protocol work may be completing even after Close or Cancel.
            SetWindowText(status, "Finishing the previous operation…");
        }
        Focus(refresh);
        _ = LoadDevicesAsync(page, join, refresh, notice, select);
    }

    private async Task LoadDevicesAsync(DevicesPage page, nint join, nint refresh, string? notice, PairedDevice? select)
    {
        try
        {
            var devices = await Task.Run(pairing.List).ConfigureAwait(false);
            post(() =>
            {
                if (!Current(page.Generation)) return;
                foreach (var device in devices)
                    if (SendText(deviceList, 0x0180, 0, device.Name) >= 0) page.Peers.Add(device);
                InvalidateRect(deviceList, 0, true);
                if (attempt is not null) return;
                page.CanHost = !devices.Any(d => d.IsCoordinator);
                bool hasPeers = page.Peers.Count > 0;
                EnableWindow(deviceList, hasPeers);
                bool canJoin = devices.Count == 0;
                ShowWindow(join, canJoin ? 5 : 0);
                EnableWindow(join, canJoin);
                nint pair = page.CanHost ? IconButton("Pair a device", DeviceGlyph.Pair, 138, ShowPairingChoices) : 0;
                SetWindowText(page.Status, notice ?? (canJoin ? "No paired devices yet." : ""));
                int index = select is null ? -1 : page.Peers.FindIndex(peer => SameDevice(peer, select));
                if (index >= 0)
                {
                    SendMessage(deviceList, 0x0186, (nuint)index, 0);
                    RenderDevice(page, page.Peers[index]);
                }
                if (GetFocus() == refresh) Focus(hasPeers ? deviceList : pair != 0 ? pair : refresh);
            });
        }
        catch
        {
            post(() =>
            {
                if (Current(page.Generation) && attempt is null)
                    SetWindowText(page.Status, pairingUncertain ? $"Couldn't read paired devices.\r\n{UncertainNotice}"
                        : "Couldn't read the paired devices. Refresh to try again.");
            });
        }
    }

    private static bool SameDevice(PairedDevice first, PairedDevice second) =>
        first.Fingerprint == second.Fingerprint && first.NetworkId == second.NetworkId && first.IsCoordinator == second.IsCoordinator;

    private void SelectDevice()
    {
        if (devicesPage is not { Confirming: false } page || attempt is not null) return;
        int index = (int)SendMessage(deviceList, 0x0188, 0, 0); // LB_GETCURSEL
        var peer = index >= 0 && index < page.Peers.Count ? page.Peers[index] : null;
        if (!ReferenceEquals(page.Selected, peer)) RenderDevice(page, peer);
    }

    private void RenderDevice(DevicesPage page, PairedDevice? peer)
    {
        ClearDeviceDetail(page);
        page.Selected = peer;
        if (peer is null)
        {
            page.Detail.Add(DetailLabel("No device selected.", 28, 32));
            return;
        }

        page.Detail.Add(Add("Static", peer.Name, DetailLeft, 24, 221, 32, 0x4080, font: 3)); // SS_ENDELLIPSIS | SS_NOPREFIX
        page.Detail.Add(DetailLabel($"Routes from {Environment.MachineName} to {peer.Name}", 63, 53));
        page.More = IconButton("More device actions", DeviceGlyph.More, 425, () => ToggleDeviceActions(page, peer));
        page.Detail.Add(page.More);
        page.Detail.Add(IconButton("Close device details", DeviceGlyph.Close, 461, () =>
        {
            SendMessage(deviceList, 0x0186, unchecked((nuint)(-1)), 0);
            Focus(deviceList);
            RenderDevice(page, null);
        }));
        ShowDeviceRoutes(page, peer);
    }

    private void ClearDeviceDetail(DevicesPage page)
    {
        foreach (nint child in page.Detail)
        {
            controls.RemoveAll(control => control.Handle == child);
            DestroyWindow(child);
        }
        page.Detail.Clear();
        page.DetailVersion++;
        page.Confirming = false;
        page.More = 0;
        page.RouteList = 0;
        dismissDeviceAction = null;
    }

    private void ToggleDeviceActions(DevicesPage page, PairedDevice peer)
    {
        if (!Current(page.Generation) || !ReferenceEquals(page.Selected, peer)) return;
        if (dismissDeviceAction is { } dismiss) { dismiss(); return; }
        nint entry = Button("Delete device", 351, 55, 142, () => ConfirmDeviceDeletion(page, peer), destructive: true);
        SetWindowPos(entry, 0, 0, 0, 0, 0, 0x0013); // HWND_TOP | SWP_NOACTIVATE | SWP_NOSIZE | SWP_NOMOVE
        page.Detail.Add(entry);
        dismissDeviceAction = () =>
        {
            dismissDeviceAction = null;
            page.Detail.Remove(entry);
            controls.RemoveAll(control => control.Handle == entry);
            DestroyWindow(entry);
            Focus(page.More);
        };
        Focus(entry);
    }

    private void ConfirmDeviceDeletion(DevicesPage page, PairedDevice peer)
    {
        if (!Current(page.Generation) || !ReferenceEquals(page.Selected, peer) || attempt is not null) return;
        ClearDeviceDetail(page);
        page.Confirming = true;
        int version = page.DetailVersion;
        var enabled = controls.Where(control => IsWindowEnabled(control.Handle)).Select(control => control.Handle).ToArray();
        foreach (nint control in enabled) EnableWindow(control, false);
        bool StillConfirming() => Current(page.Generation) && page.Confirming && page.DetailVersion == version &&
            ReferenceEquals(page.Selected, peer) && attempt is null;
        void Cancel()
        {
            if (!StillConfirming()) return;
            foreach (nint control in enabled) EnableWindow(control, true);
            RenderDevice(page, peer);
            Focus(page.More);
        }
        page.Detail.Add(DetailLabel($"Remove {peer.Name}?", 26, 63));
        page.Detail.Add(DetailLabel("This PC will forget the pairing and remove its saved routes to this device. No files will be deleted. To connect again, pair the devices again.", 96, 121));
        nint cancel = Button("Cancel", DetailLeft, 231, 93, Cancel);
        page.Detail.Add(cancel);
        page.Detail.Add(Button("Delete device", DetailLeft + 103, 231, 131, () =>
        {
            if (!StillConfirming()) return;
            var operation = attempt = new CancellationTokenSource();
            Page("Deleting device…", $"Removing the pairing with {peer.Name} from this PC.");
            _ = DeleteDeviceAsync(generation, peer, operation);
        }, destructive: true));
        dismissDeviceAction = Cancel;
        Focus(cancel);
    }

    private async Task DeleteDeviceAsync(int page, PairedDevice peer, CancellationTokenSource operation)
    {
        string? notice = null;
        bool removed = false;
        try
        {
            await Task.Run(() => pairing.RemoveDeviceAsync(peer, operation.Token)).ConfigureAwait(false);
            removed = true;
        }
        catch (OperationCanceledException) { notice = "Device removal was canceled. Check the current device list."; }
        catch { notice = "Couldn't remove the device. Check the current device list before trying again."; }
        post(() =>
        {
            operation.Dispose();
            if (!ReferenceEquals(attempt, operation)) return;
            attempt = null;
            if (hwnd != 0 && running()) ShowDevices(notice, Current(page) && !removed ? peer : null);
        });
    }

    private nint DetailLabel(string text, int y, int height) => Add("Static", text, DetailLeft, y, DetailWidth, height, 0x80);

    private void ShowDeviceRoutes(DevicesPage page, PairedDevice peer)
    {
        nint list = page.RouteList = Add("ListBox", "", DetailLeft, 200, DetailWidth, 62, 0x00210100, NearbyList);
        ShowWindow(list, 0);
        EnableWindow(list, false);
        page.Detail.Add(list);
        nint status = DetailLabel("Reading routes…", 156, 42);
        page.Detail.Add(status);
        var displayed = new List<ConnectionRoute>();
        bool canAdd = false;
        nint add = Button("Add connection", DetailLeft, 119, 133, () =>
        {
            if (!canAdd || !Current(page.Generation) || page.Confirming || !ReferenceEquals(page.Selected, peer)) return;
            connectionPeer = peer;
            ShowConnectionModes(host: false);
        });
        nint test = Button("Test connections", DetailLeft + 141, 119, 141, () =>
        {
            connectionPeer = peer;
            StartConnectionOperation("Checking saved connections…", async (ct, _) =>
            {
                var success = await pairing.TestRoutesAsync(peer, ct).ConfigureAwait(false);
                return $"Verified {success.Host}:{success.Port}.";
            });
        });
        nint remove = Button("Remove route", DetailLeft, 268, 115, () =>
        {
            int index = (int)SendMessage(list, 0x0188, 0, 0);
            if (index < 0 || index >= displayed.Count) return;
            var route = displayed[index];
            connectionPeer = peer;
            StartConnectionOperation("Removing the selected route…", async (ct, _) =>
            {
                await pairing.RemoveRouteAsync(peer, route, ct).ConfigureAwait(false);
                return "";
            });
        });
        nint listen = Button("Open trusted listener", DetailLeft + 124, 268, 158, () =>
        {
            connectionPeer = peer;
            ShowConnectionModes(host: true);
        });
        page.Detail.AddRange([add, test, remove, listen]);
        ShowWindow(remove, 0);
        foreach (nint button in new[] { add, test, remove }) EnableWindow(button, false);
        int version = page.DetailVersion;
        _ = LoadAsync();

        async Task LoadAsync()
        {
            PeerRoutes? saved = null;
            try { saved = await Task.Run(() => pairing.ListRoutes(peer)).ConfigureAwait(false); }
            catch { /* The peer or local state may have changed; do not present stale routes. */ }
            post(() =>
            {
                if (!Current(page.Generation) || page.DetailVersion != version) return;
                if (saved is null)
                {
                    SetWindowText(status, "Couldn't read routes for this device. Refresh to try again.");
                    return;
                }
                foreach (var route in saved.Routes.OrderBy(route => route.Mode))
                    if (SendText(list, 0x0180, 0, $"{route.Host}:{route.Port}") >= 0) displayed.Add(route);
                canAdd = saved.CanAdd;
                EnableWindow(add, canAdd);
                EnableWindow(test, displayed.Count > 0);
                EnableWindow(remove, displayed.Count > 0);
                if (displayed.Count > 0)
                {
                    EnableWindow(list, true);
                    SendMessage(list, 0x0186, 0, 0);
                    ShowWindow(list, 5);
                    ShowWindow(remove, 5);
                }
                SetWindowText(status, !canAdd ? "Delete this pairing and pair again with current versions to add routes."
                    : displayed.Count == 0 ? "No routes from this PC." : "");
            });
        }
    }
}
