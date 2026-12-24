namespace Clover.Service.Pairing;

internal sealed partial class PairingWindowController
{
    private const int LocalDeviceIndex = 0;
    private const int FirstPeerIndex = 1;
    private DevicesPage? devicesPage;
    private (DevicesPage Page, CancellationTokenSource Operation)? backgroundIntroduced;

    private sealed class DevicesPage(int generation, IPairingText status, IPairingList list)
    {
        internal int Generation { get; } = generation;
        internal IPairingText Status { get; } = status;
        internal IPairingList List { get; } = list;
        internal IReadOnlyList<PairedDevice> Peers { get; set; } = Array.Empty<PairedDevice>();
        internal PairedDevice? Selected { get; set; }
        internal PairedLanDevice[] Learned { get; set; } = [];
        internal PairedLanDevice? SelectedLearned { get; set; }
        internal Action? RetireLearned { get; set; }
        internal IntroducedPairingHandlers? IntroducedHandlers { get; set; }
        internal IPairingControl? Add { get; set; }
        internal bool UpdatingRows { get; set; }
        internal bool Confirming { get; set; }
        internal int DetailVersion { get; set; }
        internal CancellationTokenSource? OverviewRead { get; set; }
        internal ITimer? OverviewCheck { get; set; }
        internal Action? PauseOverview { get; set; }
        internal Action? ResumeOverview { get; set; }
        internal Action? RefreshOverviewRoutes { get; set; }
        internal Action<ConnectionRoute>? RecoverOverview { get; set; }
        internal Action? RefreshOverviewForNetworkChange { get; set; }
        internal Action? RetirePing { get; set; }
        internal Action? RetireIpEditor { get; set; }
        internal Action? ReloadLegacyRoutes { get; set; }

        internal void RetireRead()
        {
            CancelOverviewRead();
            RetirePing?.Invoke();
            RetirePing = null;
            RetireIpEditor?.Invoke();
            RetireIpEditor = null;
            ReloadLegacyRoutes = null;
            PauseOverview = ResumeOverview = RefreshOverviewRoutes = RefreshOverviewForNetworkChange = null;
            RecoverOverview = null;
        }

        internal void CancelOverviewRead()
        {
            CancelOverviewCheck();
            var pending = OverviewRead;
            OverviewRead = null;
            pending?.Cancel();
        }

        internal void CancelOverviewCheck()
        {
            var scheduled = OverviewCheck;
            OverviewCheck = null;
            scheduled?.Dispose();
        }
    }

    private void ShowDevices(string? notice = null, PairedDevice? select = null, string? selectLearned = null)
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
            if (!Current(page.Generation) || page.Confirming || page.UpdatingRows || attempt is not null) return;
            int index = list.SelectedIndex - FirstPeerIndex;
            var peer = index >= 0 && index < page.Peers.Count ? page.Peers[index] : null;
            int learnedIndex = index - page.Peers.Count;
            if (learnedIndex >= 0 && learnedIndex < page.Learned.Length)
                RenderLearned(page, page.Learned[learnedIndex]);
            else if (page.SelectedLearned is not null || !ReferenceEquals(page.Selected, peer)) RenderDevice(page, peer);
        };
        view.AddLocalDeviceRow();
        list.SelectedIndex = LocalDeviceIndex;
        RenderDevice(page, null);
        if (list.Enabled) list.Focus();
        if (attempt is not null) status.Text = "Finishing the previous operation…";
        _ = LoadDevicesAsync(page, notice, select, selectLearned);
    }

    private async Task LoadDevicesAsync(DevicesPage page, string? notice, PairedDevice? select, string? selectLearned)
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
                if (!peerStoreUnavailable) StartLearned(page, selectLearned);
                EnsureOverview(page);
                page.Add = view.PairAction(OnCurrentPage(() => ShowAddPeers()));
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

    private void StartLearned(DevicesPage page, string? selectLearned)
    {
        if (learnedDevices is not { } surface) return;
        void Changed() => post(Refresh);
        void Refresh()
        {
            if (!Current(page.Generation) || attempt is not null) return;
            var rows = surface.Devices.Where(row => !page.Peers.Any(peer => peer.Fingerprint == row.Pin)).ToArray();
            if (page.Learned.SequenceEqual(rows)) return;
            page.Learned = rows;
            int start = FirstPeerIndex + page.Peers.Count;
            int index = page.SelectedLearned is { } selected ? Array.FindIndex(rows, row => row.Pin == selected.Pin) : -1;
            page.UpdatingRows = true;
            try
            {
                page.List.ReplaceLearned(start, rows);
                if (page.SelectedLearned is not null) page.List.SelectedIndex = index < 0 ? LocalDeviceIndex : start + index;
            }
            finally { page.UpdatingRows = false; }
            if (page.SelectedLearned is not null)
            {
                if (index < 0) RenderDevice(page, null);
                else if (page.SelectedLearned != rows[index])
                {
                    page.SelectedLearned = rows[index];
                    ShowLearnedSummary(page, rows[index]);
                }
            }
        }

        surface.Changed += Changed;
        CancellationTokenSource? incoming = null;
        page.IntroducedHandlers = new((challenge, ct) => ConfirmIntroducedAsync(page, challenge, ct, () =>
        {
            if (attempt is not null) return false;
            incoming = BeginIntroduced(page, "Pairing with this device…");
            return true;
        }), (peer, failure) => post(() =>
        {
            if (incoming is not { } operation) return;
            incoming = null;
            CompleteIntroduced(page, operation, peer, failure, null);
        }));
        page.RetireLearned = () =>
        {
            surface.Changed -= Changed;
            surface.SetDevicesAvailable(false);
        };
        surface.SetDevicesAvailable(!minimized, page.IntroducedHandlers);
        Refresh();
        if (selectLearned is not null && Array.FindIndex(page.Learned, row => row.Pin == selectLearned) is var index && index >= 0)
            page.List.SelectedIndex = FirstPeerIndex + page.Peers.Count + index;
    }

    private void RenderLearned(DevicesPage page, PairedLanDevice peer)
    {
        page.RetireRead();
        overview?.SetVisiblePeer(null);
        int version = ++page.DetailVersion;
        page.Selected = null;
        page.SelectedLearned = peer;
        view.ClearDetails();
        ShowLearnedSummary(page, peer);
        view.CloseDetails(() =>
        {
            if (!Current(page.Generation) || page.DetailVersion != version || attempt is not null) return;
            page.List.SelectedIndex = LocalDeviceIndex;
            page.List.Focus();
        });
    }

    private void ShowLearnedSummary(DevicesPage page, PairedLanDevice peer) => view.ShowLearnedDevice(peer,
        peer.Verified && !minimized && attempt is null ? () =>
        {
            if (!CanIntroduce(page) || attempt is not null || page.SelectedLearned != peer || learnedDevices is not { } surface) return;
            var operation = BeginIntroduced(page, $"Requesting pairing with {peer.Name}…");
            _ = RequestIntroducedAsync(surface, page, peer.Pin, operation);
        } : null);

    private bool CanIntroduce(DevicesPage page) => Current(page.Generation) && !minimized && !page.Confirming;

    private CancellationTokenSource BeginIntroduced(DevicesPage page, string notice)
    {
        var operation = attempt = new CancellationTokenSource();
        page.Status.Text = notice;
        page.List.Enabled = false;
        if (page.Add is { } add) add.Enabled = false;
        if (page.SelectedLearned is { } learned) ShowLearnedSummary(page, learned);
        return operation;
    }

    private async Task<bool> ConfirmIntroducedAsync(DevicesPage page, PairingChallenge challenge, CancellationToken ct, Func<bool> ownPrompt)
    {
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        post(() =>
        {
            if (ct.IsCancellationRequested || !CanIntroduce(page) || !ownPrompt()) { decision.TrySetResult(false); return; }
            _ = Prompt();
        });
        return await decision.Task.WaitAsync(ct).ConfigureAwait(false);

        async Task Prompt()
        {
            try { decision.TrySetResult(await view.ConfirmPeerAsync(challenge, ct)); }
            catch { decision.TrySetResult(false); }
        }
    }

    internal async Task<bool> ConfirmBackgroundIntroducedAsync(IntroducedCodePresentation presentation, CancellationToken ct)
    {
        if (devicesPage is not { } page || !CanIntroduce(page) || attempt is not null || ct.IsCancellationRequested) return false;
        var operation = BeginIntroduced(page, "Pairing with this device…");
        backgroundIntroduced = (page, operation);
        using var prompt = CancellationTokenSource.CreateLinkedTokenSource(ct, operation.Token);
        return await presentation.PresentAsync(view.ConfirmPeerAsync, prompt.Token) && !prompt.IsCancellationRequested && CanIntroduce(page);
    }

    internal void CompleteBackgroundIntroduced(PairingPeer? peer, Exception? failure)
    {
        if (backgroundIntroduced is not { } active) return;
        backgroundIntroduced = null;
        CompleteIntroduced(active.Page, active.Operation, peer, failure, null);
    }

    private async Task RequestIntroducedAsync(IPairedLanDevices surface, DevicesPage page, string pin, CancellationTokenSource operation)
    {
        PairingPeer? paired = null;
        Exception? failure = null;
        try
        {
            paired = await Task.Run(() => surface.PairIntroducedAsync(pin, (challenge, ct) =>
                ConfirmIntroducedAsync(page, challenge, ct, () => ReferenceEquals(attempt, operation)), operation.Token)).ConfigureAwait(false);
        }
        catch (Exception error) { failure = error; }
        post(() => CompleteIntroduced(page, operation, paired, failure, pin));
    }

    private void CompleteIntroduced(DevicesPage page, CancellationTokenSource operation, PairingPeer? paired, Exception? failure, string? pin)
    {
        operation.Dispose();
        if (!ReferenceEquals(attempt, operation)) return;
        attempt = null;
        pairingUncertain |= failure is PairingUncertainException;
        if (!open || !running() || devicesPage is null) return;
        bool current = Current(page.Generation);
        var notice = failure is not null and not OperationCanceledException && current
            ? "Couldn’t pair. Check that both devices are available over the direct LAN connection before trying again." : null;
        ShowDevices(notice, current && paired is not null ? new(paired.Name, paired.Fingerprint, Guid.Empty, false) : null,
            current && paired is null ? pin : null);
    }

    private static bool IsCoordinatorFree(PairedDevice peer) => peer.NetworkId == Guid.Empty &&
        peer.Fingerprint.Length == 64 && peer.Fingerprint.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');

    private bool CurrentDetail(DevicesPage page, PairedDevice peer, int version) =>
        Current(page.Generation) && ReferenceEquals(devicesPage, page) && page.DetailVersion == version &&
        ReferenceEquals(page.Selected, peer) && attempt is null;

    private void RenderDevice(DevicesPage page, PairedDevice? peer)
    {
        page.RetireRead();
        overview?.SetVisiblePeer(peer);
        page.DetailVersion++;
        page.Selected = peer;
        page.SelectedLearned = null;
        view.ClearDetails();
        if (peer is null)
        {
            view.ShowLocalDevice();
            return;
        }

        int version = page.DetailVersion;
        view.ShowPairedDevice(peer.Name, overview is null ? "Hardware details unavailable." : "Reading hardware details…");
        if (overviewFactory is not null) ShowOverview(page, peer, version);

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
        if (IsCoordinatorFree(peer) && overviewFactory is null)
            _ = ShowVerifiedPeerRoutesAsync(page, peer, version);
        else if (!IsCoordinatorFree(peer)) ShowDeviceRoutes(page, peer, version);
    }

    private void EnsureOverview(DevicesPage page)
    {
        if (minimized || devicesSuspended || !Current(page.Generation) || attempt is not null ||
            page.Peers.Count == 0 || overview is not null || overviewFactory is null) return;
        var surface = overview = overviewFactory();
        surface.SetVisiblePeer(page.Selected);
        surface.RoutesChanged += peer => post(() =>
        {
            if (Current(page.Generation) && ReferenceEquals(overview, surface) && page.Selected is { } selected && SameDevice(peer, selected))
                page.RefreshOverviewRoutes?.Invoke();
        });
        surface.RouteRecovered += (peer, route) => post(() =>
        {
            if (Current(page.Generation) && ReferenceEquals(overview, surface) && page.Selected is { } selected && SameDevice(peer, selected))
                page.RecoverOverview?.Invoke(route);
        });
        surface.NetworkChanged += () => post(() =>
        {
            if (Current(page.Generation) && ReferenceEquals(overview, surface)) page.RefreshOverviewForNetworkChange?.Invoke();
        });
        _ = StartOverviewAsync(surface, page.Peers);
        page.ResumeOverview?.Invoke();
        page.RefreshOverviewRoutes?.Invoke();
    }

    private static async Task StartOverviewAsync(IDeviceOverviewSurface surface, IReadOnlyList<PairedDevice> peers)
    {
        try { await surface.StartAsync(peers).ConfigureAwait(false); }
        catch { /* The requester does not depend on a local listener. */ }
    }

    private void ShowOverview(DevicesPage page, PairedDevice peer, int version)
    {
        bool CurrentOverview() => CurrentDetail(page, peer, version) && !minimized;
        bool readingRoutes = false, routesDirty = false, reached = false;
        ConnectionRoute? lastReachableRoute = null;
        ConnectionRoute? pendingRecovery = null;
        CancellationTokenSource? editor = null;
        Action? addIp = null;
        var add = view.RouteAdd(() => addIp?.Invoke());
        var ping = SetupPing(page, peer, CurrentOverview);
        var retry = view.RouteRetry(OnCurrentPage(() =>
        {
            if (CurrentOverview() && !page.Confirming) overview?.RetryRoutes(peer);
        }));
        addIp = () => OpenIpEditor(null, remove: false);
        page.RefreshOverviewRoutes = RefreshRoutes;
        page.ResumeOverview = () => { UpdateRetry(); Request(); };
        page.RetireIpEditor = () => editor?.Cancel();
        page.RefreshOverviewForNetworkChange = () =>
        {
            page.CancelOverviewRead();
            pendingRecovery = null;
            if (!CurrentOverview()) return;
            reached = false;
            lastReachableRoute = null;
            view.SetPairedHardware("Network changed. Checking connection…", null);
            UpdateRetry();
            RefreshRoutes();
        };
        page.RecoverOverview = route =>
        {
            if (!CurrentOverview()) return;
            if (page.OverviewRead is not null)
            {
                pendingRecovery = route;
                return;
            }
            if (!reached || route == lastReachableRoute) Request(recheck: true, recovered: route);
        };
        page.PauseOverview = () =>
        {
            page.RetirePing?.Invoke();
            page.RetireIpEditor?.Invoke();
            pendingRecovery = null;
            reached = false;
            lastReachableRoute = null;
            view.SetPairedHardware("Hardware details paused.", null);
            UpdateRetry();
            RefreshRoutes();
        };
        UpdateRetry();
        Request();
        RefreshRoutes();

        void UpdateRetry()
        {
            add.Enabled = overview is not null;
            retry.Enabled = overview is not null && page.OverviewRead is null;
            ping.Enabled = overview is not null;
        }

        void OpenIpEditor(string? previous, bool remove)
        {
            if (!CurrentOverview() || page.Confirming || editor is not null || overview is not { } surface) return;
            var operation = editor = new CancellationTokenSource();
            _ = EditAsync();

            async Task EditAsync()
            {
                bool changed = false;
                try
                {
                    changed = await view.EditPeerIpAsync(previous, remove,
                        (address, ct) => surface.ChangeIpAsync(peer, previous, remove ? null : address ?? "", ct), operation.Token).ConfigureAwait(false);
                }
                finally
                {
                    post(() =>
                    {
                        editor = null;
                        operation.Dispose();
                        if (!CurrentOverview() || !ReferenceEquals(overview, surface)) return;
                        if (changed)
                        {
                            page.CancelOverviewRead();
                            page.RetirePing?.Invoke();
                            lastReachableRoute = pendingRecovery = null;
                            reached = false;
                            add.Focus();
                            view.SetPairedHardware("Reading hardware details…", null);
                            Request(recheck: true);
                            page.ReloadLegacyRoutes?.Invoke();
                        }
                        RefreshRoutes();
                    });
                }
            }
        }

        void ScheduleCountdown(int remainingMs)
        {
            // This only redraws the offline retry deadline. The tray schedules all network work.
            var delay = TimeSpan.FromMilliseconds(Math.Max(50, (remainingMs - 1) % 1_000 + 1));
            ITimer? check = null;
            check = (timeProvider ?? TimeProvider.System).CreateTimer(_ => post(() =>
            {
                if (!ReferenceEquals(page.OverviewCheck, check)) return;
                page.CancelOverviewCheck();
                if (!CurrentOverview() || overview is null) return;
                RefreshRoutes();
            }), null, delay, Timeout.InfiniteTimeSpan);
            page.OverviewCheck = check;
        }

        void Request(bool recheck = false, ConnectionRoute? recovered = null)
        {
            if (!CurrentOverview() || page.Confirming || page.OverviewRead is not null || overview is not { } surface) return;
            page.CancelOverviewCheck();
            var request = page.OverviewRead = new CancellationTokenSource();
            retry.Enabled = false;
            if (!recheck) view.SetPairedHardware("Reading hardware details…", null);
            _ = ReadAsync(surface, request, recheck, recovered ?? lastReachableRoute);
        }

        async Task ReadAsync(IDeviceOverviewSurface surface, CancellationTokenSource request, bool recheck, ConnectionRoute? preferred)
        {
            DeviceOverviewReply? reply = null;
            bool unreachable = false;
            try
            {
                reply = await (recheck ? surface.RecheckAsync(peer, preferred, request.Token)
                    : surface.RequestAsync(peer, request.Token)).ConfigureAwait(false);
            }
            catch (ConnectionUnavailableException) { unreachable = true; }
            catch { /* Unreachable, unauthenticated, or invalid peers are never presented as declining. */ }
            post(() =>
            {
                request.Dispose();
                if (!CurrentOverview() || !ReferenceEquals(overview, surface) || !ReferenceEquals(page.OverviewRead, request)) return;
                page.OverviewRead = null;
                var replacement = pendingRecovery;
                pendingRecovery = null;
                reached = reply?.Status is DeviceOverviewStatus.Snapshot or DeviceOverviewStatus.InventoryUnavailable;
                lastReachableRoute = reached ? reply?.RouteUsed : null;
                var used = reply?.Status == DeviceOverviewStatus.Snapshot ? reply.RouteUsed : null;
                string notice = reply?.Status switch
                {
                    DeviceOverviewStatus.Snapshot when reply.Hardware is not null => used is null
                        ? "Snapshot read just now" : $"Snapshot read just now over {RouteMode(used.Mode)}",
                    DeviceOverviewStatus.SharingOff => "Hardware sharing is off on this device.",
                    DeviceOverviewStatus.InventoryUnavailable => "This device isn’t sharing a hardware snapshot right now.",
                    _ when unreachable => "Hardware details unavailable.",
                    _ => "Couldn’t read hardware details. Your pairing is unchanged. Check that the other device is available and retry routes."
                };
                view.SetPairedHardware(notice, reply?.Status == DeviceOverviewStatus.Snapshot ? reply.Hardware : null);
                retry.Enabled = true;
                RefreshRoutes();
                if (reply is null && replacement is not null) Request(recheck: true, recovered: replacement);
            });
        }

        void RefreshRoutes()
        {
            if (!CurrentDetail(page, peer, version)) return;
            if (readingRoutes) { routesDirty = true; return; }
            readingRoutes = true;
            _ = ReadRoutes();
        }

        async Task ReadRoutes()
        {
            var surface = overview;
            PeerRoutes? saved = null;
            RouteHealth health = RouteHealth.Empty;
            try { saved = await Task.Run(() => pairing.ListRoutes(peer)).ConfigureAwait(false); }
            catch { }
            // Health shares the reconciliation lock with interface inventory and
            // socket retirement. Never hold the WinUI dispatcher waiting for it.
            if (surface is not null) health = await Task.Run(() => surface.Health(peer)).ConfigureAwait(false);
            post(() =>
            {
                if (!CurrentDetail(page, peer, version)) return;
                readingRoutes = false;
                if (!ReferenceEquals(overview, surface)) { routesDirty = false; RefreshRoutes(); return; }
                if (editor is not null) { routesDirty = false; return; }
                page.CancelOverviewCheck();
                if (CurrentOverview() && reached && lastReachableRoute is { } used &&
                    health.Observed.GetValueOrDefault((used.Mode, used.Host)) == RouteEvidence.Unavailable)
                {
                    reached = false;
                    lastReachableRoute = null;
                    view.SetPairedHardware("Hardware details unavailable.", null);
                    if (health.Preferred is { } alternative &&
                        health.Observed.GetValueOrDefault((alternative.Mode, alternative.Host)) == RouteEvidence.Verified)
                        Request(recheck: true, recovered: alternative);
                }
                var rows = new List<RouteRow>();
                bool countdown = false;
                if (saved is not null)
                {
                    var routes = saved.Routes.Where(r => r.Mode == PairingMode.Lan).DistinctBy(r => r.Host).ToArray();
                    if (routes.Length == 0) rows.Add(new("LAN", null, "No saved IP addresses.", RouteEvidence.NeverVerified));
                    foreach (var route in routes)
                    {
                        var evidence = health.Observed.GetValueOrDefault((PairingMode.Lan, route.Host));
                        bool lost = evidence == RouteEvidence.Unavailable;
                        bool checking = health.Checking?.Host == route.Host;
                        int seconds = health.RetryInMs is > 0 and var ms ? (int)Math.Ceiling(ms / 1000d) : 0;
                        var status = checking ? "Checking connection…" : evidence switch
                        {
                            RouteEvidence.Verified => "Verified",
                            RouteEvidence.Unavailable when seconds == 1 && !countdown => "Connection lost.\nTrying again in 1 second.",
                            RouteEvidence.Unavailable when seconds > 1 && !countdown => $"Connection lost.\nTrying again in {seconds} seconds.",
                            RouteEvidence.Unavailable => "Connection lost.",
                            RouteEvidence.Rejected => "Couldn’t verify at last check",
                            RouteEvidence.LegacySharingOff => "Legacy reply · Hardware sharing off",
                            _ => "Saved · Not checked this session",
                        };
                        if (!checking && lost && seconds > 0) countdown = true;
                        bool ip = System.Net.IPAddress.TryParse(route.Host, out var parsed) && route.Host == parsed.ToString() &&
                            PairingLanScope.TryCreate(parsed, 31, 1, out _);
                        rows.Add(new("LAN", route.Host, status, evidence,
                            saved.ManualIps?.Contains(route.Host) == true ? "Manual" : "Automatic",
                            ip ? () => OpenIpEditor(route.Host, remove: false) : null,
                            ip ? () => OpenIpEditor(route.Host, remove: true) : null));
                    }
                }
                string? note = saved is null ? "Couldn’t read routes for this device." : health.Searching
                    ? "Looking for verified routes…" : null;
                view.SetConnectionRoutes(rows, note);
                if (CurrentOverview() && countdown && health.RetryInMs is > 0 and var remaining) ScheduleCountdown(remaining);
                if (routesDirty) { routesDirty = false; RefreshRoutes(); }
            });
        }
    }

    private static string RouteMode(PairingMode mode) => "LAN";

    private IPairingControl SetupPing(DevicesPage page, PairedDevice peer, Func<bool> current)
    {
        const string ready = "Ready · up to 10 pings";
        bool open = false, discarded = false;
        var samples = new List<TimeSpan?>();
        ConnectionRoute? route = null;
        CancellationTokenSource? run = null;
        void Render(string status, bool running = false, bool stopping = false) =>
            view.SetPeerPing(new(samples.ToArray(), status, running, stopping, route));

        var action = view.RoutePing(peer.Name, Toggle, StartStop);
        page.RetirePing = () => Dismiss(restoreFocus: false);
        return action;

        void Toggle()
        {
            if (!current() || page.Confirming || overview is null) return;
            if (open) { Dismiss(restoreFocus: true); return; }
            open = true;
            Render(run is null ? ready : "Stopping…", stopping: run is not null);
        }

        void Dismiss(bool restoreFocus)
        {
            if (!open) return;
            open = false;
            discarded = true;
            samples.Clear();
            route = null;
            run?.Cancel();
            view.SetPeerPing(null, restoreFocus);
        }

        void StartStop()
        {
            if (!open || !current() || page.Confirming || overview is not { } surface) return;
            if (run is { } pending)
            {
                pending.Cancel();
                Render("Stopping…", stopping: true);
                return;
            }
            samples.Clear();
            route = null;
            run = new CancellationTokenSource();
            discarded = false;
            Render("Pinging…", running: true);
            _ = ReadAsync(surface, run);
        }

        async Task ReadAsync(IDeviceOverviewSurface surface, CancellationTokenSource pending)
        {
            var token = pending.Token;
            PeerPingResult result;
            try
            {
                result = await surface.PingAsync(peer, sample => Progress(() => samples.Add(sample)), token,
                    pinned => Progress(() => route = pinned)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { result = PeerPingResult.ScopeChanged; }
            catch (Exception) { result = PeerPingResult.Rejected; }
            post(() =>
            {
                pending.Dispose();
                if (!ReferenceEquals(run, pending)) return;
                run = null;
                if (!open || !current()) return;
                if (token.IsCancellationRequested || !ReferenceEquals(overview, surface))
                    Render(discarded ? ready : "Stopped");
                else Render(result switch
                {
                    PeerPingResult.Complete => $"Complete · {samples.Count} pings",
                    PeerPingResult.NoRoute => "No verified saved LAN route.",
                    PeerPingResult.ScopeChanged => "The saved LAN route is no longer available.",
                    PeerPingResult.CompletionTimedOut => "The peer replied, but the ping did not complete before the timeout.",
                    PeerPingResult.Busy => "Another ping is still finishing. Try again.",
                    _ => "Couldn’t verify the peer or its reply.",
                });
            });

            void Progress(Action update) => post(() =>
            {
                if (!ReferenceEquals(run, pending) || !open || !current() || token.IsCancellationRequested ||
                    !ReferenceEquals(overview, surface)) return;
                update();
                Render("Pinging…", running: true);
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
        int routeLoad = 0;
        page.ReloadLegacyRoutes = () => _ = LoadAsync();
        _ = LoadAsync();

        async Task LoadAsync()
        {
            int load = ++routeLoad;
            PeerRoutes? saved = null;
            try { saved = await Task.Run(() => pairing.ListRoutes(peer)).ConfigureAwait(false); }
            catch { /* The peer or local state may have changed; do not present stale routes. */ }
            post(() =>
            {
                if (load != routeLoad || !CurrentDetail(page, peer, version)) return;
                var selected = list.SelectedIndex >= 0 && list.SelectedIndex < displayed.Count ? displayed[list.SelectedIndex] : null;
                list.Clear();
                displayed.Clear();
                if (saved is null)
                {
                    canAdd = false;
                    list.Visible = list.Enabled = add.Enabled = refresh.Enabled = test.Enabled = remove.Enabled = remove.Visible = false;
                    status.Text = "Couldn't read routes for this device. Refresh to try again.";
                    return;
                }
                foreach (var route in saved.Routes.Where(route => !route.OverviewOnly).OrderBy(route => route.Mode))
                {
                    list.Add($"{ModeLabel(route.Mode)} · {route.Host}:{route.Port}");
                    displayed.Add(route);
                }
                canAdd = saved.CanAdd;
                add.Enabled = refresh.Enabled = canAdd;
                test.Enabled = remove.Enabled = list.Enabled = list.Visible = remove.Visible = displayed.Count > 0;
                if (displayed.Count > 0) list.SelectedIndex = Math.Max(0, displayed.IndexOf(selected!));
                status.Text = !canAdd ? "Delete this pairing and pair again with current versions to add routes."
                    : displayed.Count == 0 ? "No routes from this PC." : "";
            });
        }
    }
}