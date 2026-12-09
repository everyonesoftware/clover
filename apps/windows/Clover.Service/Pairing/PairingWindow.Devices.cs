namespace Clover.Service.Pairing;

internal sealed partial class PairingWindowController
{
    private const int LocalDeviceIndex = 0;
    private const int FirstPeerIndex = 1;
    private DevicesPage? devicesPage;

    private sealed class DevicesPage(int generation, IPairingText status, IPairingList list)
    {
        internal int Generation { get; } = generation;
        internal IPairingText Status { get; } = status;
        internal IPairingList List { get; } = list;
        internal IReadOnlyList<PairedDevice> Peers { get; set; } = Array.Empty<PairedDevice>();
        internal PairedDevice? Selected { get; set; }
        internal bool Confirming { get; set; }
        internal int DetailVersion { get; set; }
        internal CancellationTokenSource? OverviewRead { get; set; }
        internal Action? UpdateSharing { get; set; }
        internal Action? PauseOverview { get; set; }
        internal bool OverviewReady { get; set; }

        internal void RetireRead()
        {
            CancelOverviewRead();
            UpdateSharing = PauseOverview = null;
        }

        internal void CancelOverviewRead()
        {
            var pending = OverviewRead;
            OverviewRead = null;
            pending?.Cancel();
        }
    }

    private void ShowDevices(string? notice = null, PairedDevice? select = null)
    {
        ResetPage();
        view.ShowDevices();
        connectionPeer = null;
        if (pairingUncertain) notice = UncertainNotice;
        var list = view.Peers;
        list.Enabled = attempt is null;
        var status = view.Label(notice ?? "Loading paired devices…", PairingArea.DeviceStatus);
        var page = devicesPage = new DevicesPage(generation, status, list);


        list.SelectionChanged += () =>
        {
            if (!Current(page.Generation) || page.Confirming || attempt is not null) return;
            int index = list.SelectedIndex - FirstPeerIndex;
            var peer = index >= 0 && index < page.Peers.Count ? page.Peers[index] : null;
            if (!ReferenceEquals(page.Selected, peer)) RenderDevice(page, peer);
        };
        view.AddLocalDeviceRow();
        list.SelectedIndex = LocalDeviceIndex;
        RenderDevice(page, null);
        if (list.Enabled) list.Focus();
        if (attempt is not null) status.Text = "Finishing the previous operation…";
        _ = LoadDevicesAsync(page, notice, select);
    }

    private async Task LoadDevicesAsync(DevicesPage page, string? notice, PairedDevice? select)
    {
        try
        {
            var (devices, peerStoreUnavailable) = await Task.Run(() =>
            {
                var listed = pairing.List(out bool unavailable);
                return (listed, unavailable);
            }).ConfigureAwait(false);
            post(() =>
            {
                if (!Current(page.Generation)) return;
                page.Peers = devices;
                foreach (var device in devices) page.List.Add(device.Name);
                if (attempt is not null) return;
                EnsureOverview(page);
                view.PairAction(OnCurrentPage(() => ShowAddPeers()));
                const string peerStoreNotice = "Couldn't read devices paired through Add Device. Older pairings are still available.";
                page.Status.Text = peerStoreUnavailable ? (notice is null ? peerStoreNotice : $"{notice}\r\n{peerStoreNotice}")
                    : notice ?? "";
                if (select is not null)
                    for (int index = 0; index < devices.Count; index++)
                        if (SameDevice(devices[index], select)) { page.List.SelectedIndex = index + FirstPeerIndex; break; }
            });
        }
        catch
        {
            post(() =>
            {
                if (Current(page.Generation) && attempt is null)
                    page.Status.Text = pairingUncertain ? $"Couldn't read paired devices.\r\n{UncertainNotice}"
                        : "Couldn't read the paired devices. Reopen Devices to try again.";
            });
        }
    }

    private static bool SameDevice(PairedDevice first, PairedDevice second) =>
        first.Fingerprint == second.Fingerprint && first.NetworkId == second.NetworkId && first.IsCoordinator == second.IsCoordinator;

    private static bool IsCoordinatorFree(PairedDevice peer) => peer.NetworkId == Guid.Empty &&
        peer.Fingerprint.Length == 64 && peer.Fingerprint.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');

    private bool CurrentDetail(DevicesPage page, PairedDevice peer, int version) =>
        Current(page.Generation) && ReferenceEquals(devicesPage, page) && page.DetailVersion == version &&
        ReferenceEquals(page.Selected, peer) && attempt is null;

    private void RenderDevice(DevicesPage page, PairedDevice? peer)
    {
        page.RetireRead();
        page.DetailVersion++;
        page.Selected = peer;
        view.ClearDetails();
        if (peer is null)
        {
            view.ShowLocalDevice();
            return;
        }

        int version = page.DetailVersion;
        view.ShowPairedDevice(peer.Name, overview is null ? "Hardware details unavailable." : "Reading hardware details…");
        if (overviewFactory is not null) ShowOverview(page, peer, version);
        view.Label($"Routes from {Environment.MachineName} to {peer.Name}", PairingArea.Detail);
        view.Label("Saved routes don’t indicate whether this device is online.", PairingArea.Detail);
        IPairingControl? more = null;
        more = view.DeviceActions(() =>
        {
            if (CurrentDetail(page, peer, version) && !page.Confirming)
                _ = ConfirmDeviceDeletionAsync(page, peer, version, more!);
        });
        view.CloseDetails(() =>
        {
            if (!CurrentDetail(page, peer, version) || page.Confirming) return;
            page.List.SelectedIndex = LocalDeviceIndex;
            page.List.Focus();
        });
        if (IsCoordinatorFree(peer))
            _ = ShowVerifiedPeerRoutesAsync(page, peer, version);
        else ShowDeviceRoutes(page, peer, version);
    }

    private void EnsureOverview(DevicesPage page)
    {
        if (minimized || devicesSuspended || !Current(page.Generation) || attempt is not null ||
            page.Peers.Count == 0 || overview is not null || overviewFactory is null) return;
        var surface = overview = overviewFactory();
        page.UpdateSharing?.Invoke();
        _ = StartOverviewAsync(page, surface);
    }

    private async Task StartOverviewAsync(DevicesPage page, IDeviceOverviewSurface surface)
    {
        try { await surface.StartAsync(page.Peers).ConfigureAwait(false); }
        catch { /* An absent scoped listener is unavailable, never proof of sharing being off remotely. */ }
        post(() =>
        {
            if (!Current(page.Generation) || !ReferenceEquals(overview, surface)) return;
            page.OverviewReady = true;
            page.UpdateSharing?.Invoke();
        });
    }

    private void ShowOverview(DevicesPage page, PairedDevice peer, int version)
    {
        bool CurrentOverview() => CurrentDetail(page, peer, version) && !minimized;
        var status = view.Label("Sharing defaults to off and ends when you leave Devices.", PairingArea.Overview);
        IPairingControl enable = null!, disable = null!, retry = null!;
        enable = Button("Share this PC’s hardware", () => SetSharing(true), PairingArea.Overview);
        disable = Button("Stop sharing this PC’s hardware", () => SetSharing(false), PairingArea.Overview);
        retry = Button("Retry hardware overview", Request, PairingArea.Overview);
        page.UpdateSharing = UpdateSharing;
        page.PauseOverview = () =>
        {
            view.SetPairedHardware("Hardware details paused. Use Retry for a new snapshot.", null);
            UpdateSharing();
        };
        UpdateSharing();
        Request();

        void UpdateSharing()
        {
            bool possible = overview?.CanShare(peer) == true, enabled = overview?.IsSharing(peer) == true;
            retry.Enabled = overview is not null && page.OverviewRead is null;
            enable.Enabled = possible;
            enable.Visible = !enabled;
            disable.Visible = enabled;
            status.Text = enabled
                ? "Sharing this PC’s hardware with this device while Devices is open."
                : possible ? "This PC’s hardware isn’t shared with this device. Sharing ends when you leave Devices."
                : minimized ? "Sharing is off while Clover is minimized."
                : !page.OverviewReady ? "Preparing this PC’s hardware sharing. Sharing is off."
                : "Sharing is off. No scoped listener is available; reopen Devices to try again.";
        }

        void SetSharing(bool enabled)
        {
            if (!CurrentOverview() || page.Confirming || overview is not { } surface) return;
            surface.SetSharing(peer, enabled);
            UpdateSharing();
            (surface.IsSharing(peer) ? disable : enable).Focus();
        }

        void Request()
        {
            if (!CurrentOverview() || page.Confirming || page.OverviewRead is not null || overview is not { } surface) return;
            var request = page.OverviewRead = new CancellationTokenSource();
            retry.Enabled = false;
            view.SetPairedHardware("Reading hardware details…", null);
            _ = ReadAsync(surface, request);
        }

        async Task ReadAsync(IDeviceOverviewSurface surface, CancellationTokenSource request)
        {
            DeviceOverviewReply? reply = null;
            try { reply = await surface.RequestAsync(peer, request.Token).ConfigureAwait(false); }
            catch { /* Unreachable, unauthenticated, or invalid peers are never presented as declining. */ }
            post(() =>
            {
                request.Dispose();
                if (!CurrentOverview() || !ReferenceEquals(overview, surface) || !ReferenceEquals(page.OverviewRead, request)) return;
                page.OverviewRead = null;
                string notice = reply?.Status switch
                {
                    DeviceOverviewStatus.Snapshot when reply.Hardware is not null => "Snapshot read just now",
                    DeviceOverviewStatus.SharingOff => "Hardware sharing is off on this device.",
                    DeviceOverviewStatus.InventoryUnavailable => "This device couldn’t read its hardware inventory. Try again.",
                    _ => "Couldn’t read hardware details over a saved route. Check Network below and keep Clover’s Devices screen open on the other device, then retry."
                };
                view.SetPairedHardware(notice, reply?.Status == DeviceOverviewStatus.Snapshot ? reply.Hardware : null);
                retry.Enabled = true;
            });
        }
    }

    private async Task ShowVerifiedPeerRoutesAsync(DevicesPage page, PairedDevice peer, int version)
    {
        var status = view.Label("Reading routes…", PairingArea.Detail);
        PeerRoutes? saved = null;
        try { saved = await Task.Run(() => pairing.ListRoutes(peer)).ConfigureAwait(false); }
        catch { /* Never display another selection's routes as this peer's. */ }
        post(() =>
        {
            if (!CurrentDetail(page, peer, version)) return;
            status.Text = saved is null ? "Couldn't read routes for this device." :
                saved.Routes.Count == 0 ? "No verified routes from this PC." : "Verified during pairing";
            if (saved is null) return;
            foreach (var route in saved.Routes.OrderBy(route => route.Mode))
                view.Label($"{ModeLabel(route.Mode)} · {route.Host}:{route.Port}", PairingArea.Detail);
        });
    }

    private async Task ConfirmDeviceDeletionAsync(DevicesPage page, PairedDevice peer, int version, IPairingControl more)
    {
        page.Confirming = true;
        bool approved;
        try { approved = await view.ConfirmDeletionAsync(peer.Name).ConfigureAwait(false); }
        catch { approved = false; }
        post(() =>
        {
            if (!CurrentDetail(page, peer, version) || !page.Confirming) return;
            page.Confirming = false;
            if (!approved) { more.Focus(); return; }
            var operation = attempt = new CancellationTokenSource();
            Page("Deleting device…", $"Removing the pairing with {peer.Name} from this PC.");
            _ = DeleteDeviceAsync(generation, peer, operation);
        });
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
            if (open && running()) ShowDevices(notice, Current(page) && !removed ? peer : null);
        });
    }

    private void ShowDeviceRoutes(DevicesPage page, PairedDevice peer, int version)
    {
        var status = view.Label("Reading routes…", PairingArea.Detail);
        var list = view.List("Saved routes", 100, PairingArea.Detail);
        list.Visible = list.Enabled = false;
        var displayed = new List<ConnectionRoute>();
        bool canAdd = false;
        bool CanAct() => CurrentDetail(page, peer, version) && !page.Confirming;
        var add = Button("Add connection", () =>
        {
            if (!CanAct() || !canAdd) return;
            connectionPeer = peer;
            ShowConnectionModes(host: false);
        }, PairingArea.DetailCommands);
        var test = Button("Test connections", () =>
        {
            if (!CanAct() || displayed.Count == 0) return;
            connectionPeer = peer;
            StartConnectionOperation("Checking saved connections…", async (ct, _) =>
            {
                var success = await pairing.TestRoutesAsync(peer, ct).ConfigureAwait(false);
                return $"Verified {success.Host}:{success.Port}.";
            });
        }, PairingArea.DetailCommands);
        var listen = Button("Open trusted listener", () =>
        {
            if (!CanAct()) return;
            connectionPeer = peer;
            ShowConnectionModes(host: true);
        }, PairingArea.DetailCommands);
        var refresh = Button("Refresh routes", () =>
        {
            if (!CanAct() || !canAdd) return;
            connectionPeer = peer;
            ShowConnectionModes(host: false, refresh: true);
        }, PairingArea.DetailCommands);
        var remove = Button("Remove route", () =>
        {
            if (!CanAct()) return;
            int index = list.SelectedIndex;
            if (index < 0 || index >= displayed.Count) return;
            var route = displayed[index];
            connectionPeer = peer;
            StartConnectionOperation("Removing the selected route…", async (ct, _) =>
            {
                await pairing.RemoveRouteAsync(peer, route, ct).ConfigureAwait(false);
                return "";
            });
        }, PairingArea.DetailCommands);
        remove.Visible = add.Enabled = refresh.Enabled = test.Enabled = remove.Enabled = false;
        _ = LoadAsync();

        async Task LoadAsync()
        {
            PeerRoutes? saved = null;
            try { saved = await Task.Run(() => pairing.ListRoutes(peer)).ConfigureAwait(false); }
            catch { /* The peer or local state may have changed; do not present stale routes. */ }
            post(() =>
            {
                if (!CurrentDetail(page, peer, version)) return;
                if (saved is null)
                {
                    status.Text = "Couldn't read routes for this device. Refresh to try again.";
                    return;
                }
                foreach (var route in saved.Routes.OrderBy(route => route.Mode))
                {
                    list.Add($"{ModeLabel(route.Mode)} · {route.Host}:{route.Port}");
                    displayed.Add(route);
                }
                canAdd = saved.CanAdd;
                add.Enabled = refresh.Enabled = canAdd;
                test.Enabled = remove.Enabled = list.Enabled = list.Visible = remove.Visible = displayed.Count > 0;
                if (displayed.Count > 0) list.SelectedIndex = 0;
                status.Text = !canAdd ? "Delete this pairing and pair again with current versions to add routes."
                    : displayed.Count == 0 ? "No routes from this PC." : "";
            });
        }
    }
}