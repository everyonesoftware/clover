using System.Net;

namespace Clover.Service.Pairing;

internal sealed partial class PairingWindowController
{
    private enum AddMethod { Nearby, ShowCode, ScanImage }

    private void ShowAddPeers(AddMethod method = AddMethod.Nearby)
    {
        if (attempt is not null || !running()) return;
        pairingUncertain = false;
        Page("Add Device", method switch
        {
            AddMethod.ShowCode => "Open Add Device on the other device and scan this code within two minutes. Confirm the same number on both devices.",
            AddMethod.ScanImage => "Open Add Device on the other device and choose Show QR code. Select an image of that code.",
            _ => ""
        });
        int page = generation;
        var operation = attempt = new CancellationTokenSource();
        var token = operation.Token;
        var nearby = method == AddMethod.Nearby;
        var diagnostics = nearby ? new AddDeviceDiagnostics() : null;
        IPAddress[] listenerAddresses = [];
        PeerCandidate[] candidates = [];
        TailscaleSearchUpdate? tailSearch = null;
        PairingArea? requestArea = null;
        bool searchElapsed = false, sessionEnded = false;
        string? discoveryFailure = null;
        TaskCompletionSource<PeerCandidate>? selection = null;
        CancellationToken selectionToken = default;
        AddMethod? nextMethod = null;
        bool confirming = false;
        bool rejected = false;

        bool CurrentAttempt() => Current(page) && ReferenceEquals(attempt, operation) && !token.IsCancellationRequested;
        bool CanRequest() => CurrentAttempt() && !confirming && selection is not null && !selectionToken.IsCancellationRequested;
        var status = nearby
            ? view.AddDeviceCard(PairingArea.LocalNetwork, "Local Network", "Starting local network search…", LanDetails, diagnostics!.Report)
            : view.Label(method == AddMethod.ShowCode ? "Opening QR listeners…" : "Choose a QR image…");
        IPairingControl? showQr = null, scanQr = null;
        IPairingControl? find = null;
        IPairingText? manualStatus = null;
        IPairingText? tailStatus = null;
        IPairingInput? manualAddress = null, manualPort = null;
        ManualPeerProbe? manualProbe = null;
        PeerCandidate? manualCandidate = null;
        bool probing = false;
        var back = view.AddDeviceBack(OnCurrentPage(() =>
        {
            if (ReferenceEquals(attempt, operation)) { nextMethod = null; CancelPairing(); }
            else if (attempt is null) ShowDevices();
        }));
        void UpdateRequest()
        {
            if (nearby)
            {
                view.SetAddDevicePeers(PairingArea.LocalNetwork,
                    candidates.Where(p => p.Fingerprint != manualCandidate?.Fingerprint).ToArray(), CanRequest(), Request);
                PeerCandidate[] manualPeers = manualCandidate is { } peer ? [WithNearbyMethods(peer)] : [];
                view.SetAddDevicePeers(PairingArea.Manual, manualPeers, CanRequest(), Request);
                view.SetAddDevicePeers(PairingArea.Tailscale, tailSearch?.Peers ?? [], CanRequest(), Request);
                view.SetAddDeviceSearching(CurrentAttempt() && !confirming && requestArea is null &&
                    listenerAddresses.Length != 0 && candidates.Length == 0 && manualCandidate is null);
                view.SetAddDeviceSearching(CurrentAttempt() && !confirming && requestArea is null &&
                    tailSearch is { Binding: not null, Targets: > 0, Peers.Count: 0 }, PairingArea.Tailscale);
                if (find is not null) find.Enabled = CurrentAttempt() && manualProbe is not null && !probing && !confirming && requestArea is null;
            }
            if (showQr is not null) showQr.Enabled = !confirming && nextMethod is null;
            if (scanQr is not null) scanQr.Enabled = !confirming && nextMethod is null;
        }

        if (nearby)
        {
            tailStatus = view.AddDeviceCard(PairingArea.Tailscale, "Tailscale", "Starting Tailscale search…", TailDetails, diagnostics!.Report);
            view.AddDeviceCard(PairingArea.QrCode, "QR Code", "Connect a device using a QR code.");
            showQr = Button("Show QR code", () => ChangeMethod(AddMethod.ShowCode), PairingArea.QrCode);
            scanQr = Button("Scan QR image", () => ChangeMethod(AddMethod.ScanImage), PairingArea.QrCode);
            manualStatus = view.AddDeviceCard(PairingArea.Manual, "Manual", "Find a device by its local IPv4 address. Keep Add Device open on the other device.");
            manualAddress = view.Edit("Device IPv4 address", 64, "192.168.1.20", PairingArea.Manual);
            manualPort = view.Edit("UDP discovery port", 16, area: PairingArea.Manual);
            manualPort.Text = PairingDiscovery.UdpPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
            find = Button("Find device", FindDevice, PairingArea.Manual);
            find.Enabled = false;
        }
        else
        {
            Button("Back to nearby devices", () => ChangeMethod(AddMethod.Nearby));
            Button("Cancel", () =>
            {
                if (ReferenceEquals(attempt, operation)) { nextMethod = null; CancelPairing(); }
                else if (attempt is null) ShowDevices();
            });
        }

        back.Focus();
        if (nearby) _ = MarkSearchElapsedAsync();
        _ = RunAsync();

        void Request(PeerCandidate candidate)
        {
            bool manual = candidate.ManualBinding is not null;
            bool tail = candidate.Mode == PairingMode.Tailscale;
            bool shown = tail ? tailSearch?.Peers?.Contains(candidate) == true :
                manual ? manualCandidate is { } peer && candidate == WithNearbyMethods(peer) :
                candidate.Fingerprint != manualCandidate?.Fingerprint && candidates.Contains(candidate);
            if (candidate.AcceptsIncomingPairing == false || !CanRequest() || !shown || !selection!.TrySetResult(candidate)) return;
            selection = null;
            requestArea = tail ? PairingArea.Tailscale : manual ? PairingArea.Manual : PairingArea.LocalNetwork;
            (tail ? tailStatus! : manual ? manualStatus! : status).Text = "Waiting for a pairing response…";
            UpdateRequest();
        }

        PeerCandidate WithNearbyMethods(PeerCandidate peer)
        {
            var observed = candidates.Where(candidate => candidate.Fingerprint == peer.Fingerprint).ToArray();
            return peer with
            {
                Methods = observed.Aggregate(peer.Methods, (methods, candidate) => methods | candidate.Methods),
                AcceptsIncomingPairing = observed.FirstOrDefault(candidate => candidate.Address.Equals(peer.Address) &&
                    candidate.DiscoveryBinding == peer.ManualBinding && candidate.AcceptsIncomingPairing is not null)
                    ?.AcceptsIncomingPairing ?? peer.AcceptsIncomingPairing
            };
        }

        void ShowManualReply() => manualStatus!.Text = manualCandidate is { } peer && WithNearbyMethods(peer).AcceptsIncomingPairing == false
            ? "The other device is not listening for pairing requests." : "A device replied. Select it to request pairing.";

        void FindDevice()
        {
            if (!CurrentAttempt() || probing || confirming || requestArea is not null || manualProbe is not { } probe) return;
            manualCandidate = null;
            try
            {
                var (address, port) = PairingDiscovery.ParsePeerProbe(manualAddress!.Text, manualPort!.Text);
                probing = true;
                manualStatus!.Text = "Looking for the device at that address…";
                UpdateRequest();
                _ = ProbeAsync(probe, address, port);
            }
            catch (PairingEndpointException error)
            {
                manualStatus!.Text = error.Message;
                UpdateRequest();
            }
        }

        async Task ProbeAsync(ManualPeerProbe probe, IPAddress address, int port)
        {
            PeerCandidate? found = null;
            string? errorNotice = null;
            try { found = await probe(address, port, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (PairingEndpointException error) { errorNotice = error.Message; }
            catch { errorNotice = "Couldn’t send the local discovery request. Try again or use a QR code."; }
            post(() =>
            {
                if (!CurrentAttempt()) return;
                probing = false;
                if (requestArea is not null) { manualStatus!.Text = "Manual discovery stopped for the active pairing request."; return; }
                manualCandidate = found;
                if (errorNotice is not null || found is null)
                    manualStatus!.Text = errorNotice ?? "No eligible device replied. Check the address and port, and keep Add Device open on the other device.";
                else ShowManualReply();
                ShowDiscoveryStatus();
                UpdateRequest();
            });
        }

        string LanDetails()
        {
            string listener = listenerAddresses.Length != 0
                ? $"Pairing listener: TCP {PairingDiscovery.TcpPort} · Listening\nLocal IPv4: {string.Join(", ", listenerAddresses.Select(ip => ip.ToString()))}"
                : sessionEnded || discoveryFailure is not null ? "Pairing listener: Not open" : "Pairing listener: Starting";
            var methods = PairingLanMdns.Describe(candidates.Aggregate(PeerDiscoveryMethod.None,
                (observed, candidate) => observed | candidate.Methods));
            return $"{listener}\nMethods with replies: {(methods.Length == 0 ? "None yet" : methods)}" +
                (discoveryFailure is null ? "" : $"\n{discoveryFailure}");
        }

        string TailDetails() => tailSearch?.Binding is { } binding
            ? $"Adapter: {binding.Name}\nTailscale IPv4: {binding.Scope.Address}\nPairing listener: TCP {PairingDiscovery.TcpPort} · Listening\nDiscovery: UDP {PairingDiscovery.UdpPort}\nEligible Windows addresses: {tailSearch.Targets}\nClover devices with replies: {tailSearch.Peers?.Count ?? 0}"
            : tailSearch?.Error ?? "Checking the installed Tailscale client and local adapter.";

        void UpdateTail(TailscaleSearchUpdate snapshot) => post(() =>
        {
            if (!CurrentAttempt()) return;
            tailSearch = snapshot;
            ShowTailStatus();
            UpdateRequest();
        });

        void ShowTailStatus()
        {
            if (requestArea is null && !confirming && tailSearch is { } snapshot)
                tailStatus!.Text = snapshot.Error is not null ? "Tailscale search is unavailable. See details or use a QR code."
                    : snapshot.Peers?.Count > 0 ? "A Clover device replied. Select it to request pairing."
                    : snapshot.Targets == 0 ? "No eligible Windows addresses to search yet."
                    : searchElapsed ? "No devices found yet. Still searching…" : "Looking for Clover devices over Tailscale…";
        }

        async Task MarkSearchElapsedAsync()
        {
            try { await Task.Delay(TimeSpan.FromSeconds(30), timeProvider ?? TimeProvider.System, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            post(() =>
            {
                if (!CurrentAttempt()) return;
                searchElapsed = true;
                ShowDiscoveryStatus();
                if (requestArea is null && !confirming && tailSearch is { Binding: not null, Targets: > 0, Peers.Count: 0 })
                    tailStatus!.Text = "No devices found yet. Still searching…";
            });
        }

        void ChangeMethod(AddMethod next)
        {
            if (!Current(page) || confirming) return;
            if (attempt is null) ShowAddPeers(next);
            else if (CurrentAttempt())
            {
                nextMethod = next;
                status.Text = "Closing the current pairing method…";
                view.ShowQr(null);
                operation.Cancel();
                UpdateRequest();
            }
        }

        async Task RunAsync()
        {
            string? errorNotice = null;
            bool canceled = false, uncertain = false;
            bool unexpected = false;
            try
            {
                if (method == AddMethod.ShowCode)
                    await pairing.ShowPeerQrAsync(modules => post(() =>
                    {
                        if (!CurrentAttempt()) return;
                        view.ShowQr(modules);
                        status.Text = modules is null ? "Connecting to the other device…" : "Ready to scan";
                    }), ConfirmAsync, token).ConfigureAwait(false);
                else if (method == AddMethod.ScanImage)
                {
                    var text = await view.PickQrImageAsync(token);
                    token.ThrowIfCancellationRequested();
                    if (text is null) { nextMethod = AddMethod.Nearby; canceled = true; }
                    else await pairing.ScanPeerQrAsync(text, ConfirmAsync, token).ConfigureAwait(false);
                }
                else await Task.Run(() => pairing.AddPeersAsync(Update, SelectAsync, ConfirmAsync, token, probe => post(() =>
                {
                    if (!CurrentAttempt()) return;
                    manualProbe = probe;
                    UpdateRequest();
                }), UpdateTail, diagnostics)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { canceled = true; }
            catch (OperationCanceledException) { errorNotice = "The pairing exchange stopped before it was confirmed."; }
            catch (PairingUncertainException) { uncertain = true; }
            catch (PairingEndpointException error)
            {
                diagnostics?.Stop("Add Device setup", error);
                errorNotice = error.Message;
            }
            catch (InvalidDataException) when (!nearby) { errorNotice = "The image did not contain a valid, current Clover pairing QR code."; }
            catch (System.Security.Authentication.AuthenticationException) when (!nearby)
            { errorNotice = "The QR invitation could not be authenticated. Show a new code and try again."; }
            catch (TimeoutException error)
            {
                diagnostics?.Stop("Add Device setup", error);
                errorNotice = "Pairing timed out. Check both devices before trying again.";
            }
            catch (Exception error)
            {
                if (nearby && token.IsCancellationRequested) canceled = true;
                else
                {
                    diagnostics?.Stop("Add Device setup", error);
                    unexpected = nearby;
                    errorNotice = "Couldn’t complete pairing. Check both devices’ connections before trying again.";
                }
            }

            post(() =>
            {
                if (!ReferenceEquals(attempt, operation)) { operation.Dispose(); return; }
                attempt = null;
                operation.Cancel(); // Retire the status delay as well as the underlying search.
                operation.Dispose();
                pairingUncertain = uncertain;
                if (!open || !running()) return;
                if (Current(page)) view.ShowQr(null);
                if (Current(page) && nextMethod is { } next && canceled)
                    ShowAddPeers(next);
                else if (Current(page) && errorNotice is not null)
                {
                    sessionEnded = true;
                    bool startupFailed = nearby && listenerAddresses.Length == 0;
                    bool tailRequested = requestArea == PairingArea.Tailscale;
                    const string CopyHint = "Use Copy diagnostics in Local Network details.";
                    if (unexpected && !rejected)
                        errorNotice = (requestArea is null ? "Device discovery stopped unexpectedly. " : "Pairing stopped unexpectedly. ") + CopyHint;
                    discoveryFailure = rejected || !startupFailed ? null : errorNotice;
                    listenerAddresses = [];
                    candidates = [];
                    tailSearch = new(tailRequested ? errorNotice : "Tailscale discovery stopped.");
                    if (tailStatus is not null) tailStatus.Text = tailRequested
                        ? rejected ? "You didn't approve this pairing." : errorNotice : "Tailscale discovery stopped.";
                    if (manualCandidate is not null && requestArea is not null)
                        manualStatus!.Text = rejected ? "You didn't approve this pairing." : errorNotice;
                    manualCandidate = null;
                    status.Text = tailRequested && !startupFailed ? "Local network discovery stopped." : rejected ? "You didn't approve this pairing." : startupFailed
                        ? "Local network discovery couldn’t start. Try pairing with a QR code instead." + (unexpected ? $" {CopyHint}" : "") : errorNotice;
                    UpdateRequest();
                }
                else ShowDevices(uncertain ? UncertainNotice : errorNotice);
            });
        }

        void Update(IReadOnlyList<IPAddress> addresses, IReadOnlyList<PeerCandidate> discovered)
        {
            var local = addresses.ToArray();
            var snapshot = discovered.ToArray();
            post(() =>
            {
                if (!CurrentAttempt()) return;
                listenerAddresses = local;
                candidates = snapshot;
                if (local.Length == 0)
                {
                    status.Text = "Local network discovery couldn’t start. Try pairing with a QR code instead.";
                    discoveryFailure = "No LAN pairing address could be opened. Check the local network and whether the pairing port is in use.";
                }
                ShowDiscoveryStatus();
                if (manualCandidate is { } peer)
                {
                    // Keep the latest capability on the still-live Manual binding even if an automatic method stops reporting it.
                    manualCandidate = peer with { AcceptsIncomingPairing = WithNearbyMethods(peer).AcceptsIncomingPairing };
                    if (requestArea is null && !confirming) ShowManualReply();
                }
                UpdateRequest();
            });
        }

        void ShowDiscoveryStatus()
        {
            if (requestArea is not null || confirming || listenerAddresses.Length == 0) return;
            var visible = candidates.Where(p => p.Fingerprint != manualCandidate?.Fingerprint).ToArray();
            status.Text = visible.Any(p => p.AcceptsIncomingPairing != false) ? "A Clover device replied. Select the device to request pairing."
                : visible.Length != 0 ? "The other devices are not listening for pairing requests."
                : searchElapsed ? "No devices found yet. Still searching…" : "Looking for new devices… Please wait.";
        }

        async Task<PeerCandidate> SelectAsync(CancellationToken ct)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token, ct);
            var waiting = wait.Token;
            var next = new TaskCompletionSource<PeerCandidate>(TaskCreationOptions.RunContinuationsAsynchronously);
            post(() =>
            {
                if (!CurrentAttempt() || waiting.IsCancellationRequested) { next.TrySetCanceled(); return; }
                selection?.TrySetCanceled();
                selection = next;
                selectionToken = waiting;
                if (requestArea == PairingArea.Manual && manualCandidate is not null)
                    ShowManualReply();
                requestArea = null;
                ShowDiscoveryStatus();
                ShowTailStatus();
                UpdateRequest();
            });
            return await next.Task.WaitAsync(waiting).ConfigureAwait(false);
        }

        async Task<bool> ConfirmAsync(PairingChallenge challenge, CancellationToken ct)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token, ct);
            var waiting = wait.Token;
            var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            post(() =>
            {
                if (!CurrentAttempt() || waiting.IsCancellationRequested || confirming) { decision.TrySetResult(false); return; }
                confirming = true;
                UpdateRequest();
                _ = PromptAsync(challenge, waiting, decision);
            });
            try { return await decision.Task.WaitAsync(waiting).ConfigureAwait(false) && !waiting.IsCancellationRequested; }
            catch (OperationCanceledException) { return false; }
        }

        async Task PromptAsync(PairingChallenge challenge, CancellationToken waiting, TaskCompletionSource<bool> decision)
        {
            bool? approved;
            try { approved = await view.ConfirmPeerAsync(challenge, waiting).ConfigureAwait(false); }
            catch { approved = null; }
            if (token.IsCancellationRequested) return; // The page is retiring; awaiting the decision already observes cancellation.
            post(() =>
            {
                confirming = false;
                bool current = CurrentAttempt();
                bool active = current && !waiting.IsCancellationRequested;
                rejected |= active && approved == false;
                decision.TrySetResult(active && approved == true);
                if (current)
                {
                    ShowDiscoveryStatus();
                    ShowTailStatus();
                    UpdateRequest();
                }
            });
        }
    }
}
