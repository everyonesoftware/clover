using System.Net;

namespace Clover.Service.Pairing;

internal sealed partial class PairingWindowController
{
    private enum AddMethod { Nearby, ShowCode, ScanImage }

    private void ShowAddPeers(bool canHostLegacy, bool canJoinLegacy, AddMethod method = AddMethod.Nearby)
    {
        if (attempt is not null || !running()) return;
        pairingUncertain = false;
        Page("Add Device", method switch
        {
            AddMethod.ShowCode => "Open Add Device on the other device and scan this code within two minutes. Confirm the same number on both devices.",
            AddMethod.ScanImage => "Open Add Device on the other device and choose Show QR code. Select an image of that code.",
            _ => "Open Add Device in Clover Service on both devices. Use nearby pairing on the same local network, or a QR code over LAN or Tailscale."
        });
        int page = generation;
        var operation = attempt = new CancellationTokenSource();
        var token = operation.Token;
        var nearby = method == AddMethod.Nearby;
        if (nearby) view.Label("This Device's Pairing Details", PairingArea.PairingDetails, PairingTextStyle.Heading);
        var addressLabel = nearby ? view.Label("Opening LAN listeners…", PairingArea.PairingDetails) : null;
        if (nearby) view.Label($"TCP port: {PairingDiscovery.TcpPort}", PairingArea.PairingDetails);
        var list = nearby ? view.List("Other Devices", 150, PairingArea.OtherDevices) : null;
        var status = view.Label(method switch
        {
            AddMethod.ShowCode => "Opening QR listeners…",
            AddMethod.ScanImage => "Choose a QR image…",
            _ => "Looking for nearby devices…"
        }, nearby ? PairingArea.OtherDevices : PairingArea.Body);
        PeerCandidate[] candidates = [];
        TaskCompletionSource<PeerCandidate>? selection = null;
        CancellationToken selectionToken = default;
        bool choosingCompatibility = false;
        AddMethod? nextMethod = null;
        bool confirming = false;
        bool rejected = false;

        bool CurrentAttempt() => Current(page) && ReferenceEquals(attempt, operation) && !token.IsCancellationRequested;
        PeerCandidate? Selected()
        {
            int index = list?.SelectedIndex ?? -1;
            return index >= 0 && index < candidates.Length ? candidates[index] : null;
        }
        bool CanRequest() => CurrentAttempt() && !confirming && selection is not null && !selectionToken.IsCancellationRequested && Selected() is not null;
        IPairingControl? request = null;
        IPairingControl? showQr = null, scanQr = null;
        void UpdateRequest()
        {
            if (request is not null) request.Enabled = CanRequest();
            if (showQr is not null) showQr.Enabled = !confirming && nextMethod is null;
            if (scanQr is not null) scanQr.Enabled = !confirming && nextMethod is null;
        }

        if (nearby)
        {
            request = Button("Request pairing", () =>
            {
                if (!CanRequest() || !selection!.TrySetResult(Selected()!)) return;
                selection = null;
                status.Text = "Waiting for a pairing response…";
                UpdateRequest();
            }, primary: true);
            list!.SelectionChanged += UpdateRequest;
            request.Enabled = false;
            showQr = Button("Show QR code", () => ChangeMethod(AddMethod.ShowCode));
            scanQr = Button("Scan QR image", () => ChangeMethod(AddMethod.ScanImage));
        }
        else Button("Back to nearby devices", () => ChangeMethod(AddMethod.Nearby));
        Button("Cancel", () =>
        {
            if (ReferenceEquals(attempt, operation)) { nextMethod = null; CancelPairing(); }
            else if (attempt is null) ShowDevices();
        }).Focus();
        IPairingControl? compatibility = null;
        if (nearby && canHostLegacy)
        {
            compatibility = Button("Compatibility options", () =>
            {
                if (attempt is null) ShowPairingChoices(canJoinLegacy);
                else if (CurrentAttempt())
                {
                    choosingCompatibility = true;
                    compatibility!.Enabled = request!.Enabled = list!.Enabled = false;
                    status.Text = "Closing nearby pairing…";
                    operation.Cancel();
                }
            });
            view.Label("Use compatibility options for older Clover versions.", PairingArea.Commands);
        }
        _ = RunAsync();

        void ChangeMethod(AddMethod next)
        {
            if (!Current(page) || confirming) return;
            if (attempt is null) ShowAddPeers(canHostLegacy, canJoinLegacy, next);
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
                else await Task.Run(() => pairing.AddPeersAsync(Update, SelectAsync, ConfirmAsync, token)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { canceled = true; }
            catch (OperationCanceledException) { errorNotice = "The pairing exchange stopped before it was confirmed."; }
            catch (PairingUncertainException) { uncertain = true; }
            catch (PairingEndpointException error) { errorNotice = error.Message; }
            catch (InvalidDataException) when (!nearby) { errorNotice = "The image did not contain a valid, current Clover pairing QR code."; }
            catch (System.Security.Authentication.AuthenticationException) when (!nearby)
            { errorNotice = "The QR invitation could not be authenticated. Show a new code and try again."; }
            catch (TimeoutException) { errorNotice = "Pairing timed out. Check both devices before trying again."; }
            catch { errorNotice = "Couldn't complete pairing. Check both devices’ connections and Windows Firewall."; }

            post(() =>
            {
                if (!ReferenceEquals(attempt, operation)) { operation.Dispose(); return; }
                attempt = null;
                operation.Dispose();
                pairingUncertain = uncertain;
                if (!open || !running()) return;
                if (Current(page)) view.ShowQr(null);
                if (Current(page) && nextMethod is { } next && canceled)
                    ShowAddPeers(canHostLegacy, canJoinLegacy, next);
                else if (Current(page) && choosingCompatibility && canceled)
                    ShowPairingChoices(canJoinLegacy);
                else if (Current(page) && errorNotice is not null)
                {
                    status.Text = rejected ? "You didn't approve this pairing." : errorNotice;
                    if (addressLabel is not null) addressLabel.Text = "LAN listeners are closed.";
                    if (request is not null) request.Enabled = false;
                    if (list is not null) { list.Enabled = false; list.Clear(); }
                    if (compatibility is not null) compatibility.Enabled = true;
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
                addressLabel!.Text = local.Length == 0 ? "No LAN listener addresses available."
                    : $"LAN addresses: {string.Join(", ", local.Select(ip => ip.ToString()))}";
                var selected = Selected();
                if (!candidates.SequenceEqual(snapshot))
                {
                    candidates = snapshot;
                    list!.Clear();
                    foreach (var candidate in candidates) list.Add($"{candidate.Name} · LAN · {candidate.Address}");
                    if (selected is not null) list.SelectedIndex = Array.IndexOf(candidates, selected);
                }
                if (selection is not null) ShowDiscoveryStatus();
                UpdateRequest();
            });
        }

        void ShowDiscoveryStatus() => status.Text = candidates.Length == 0
            ? "Looking for nearby devices…" : "Select a nearby device to send a pairing request.";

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
                ShowDiscoveryStatus();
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
                if (current) UpdateRequest();
            });
        }
    }
}
