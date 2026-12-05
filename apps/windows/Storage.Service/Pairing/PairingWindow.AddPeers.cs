using System.Net;

namespace Storage.Service.Pairing;

internal sealed partial class PairingWindowController
{
    private void ShowAddPeers(bool canHostLegacy, bool canJoinLegacy)
    {
        if (attempt is not null || !running()) return;
        pairingUncertain = false;
        Page("Add Device", "Open Add Device in Storage Service on both devices on the same local network. Either device can send a request.");
        int page = generation;
        var operation = attempt = new CancellationTokenSource();
        var token = operation.Token;
        view.Label("This Device's Pairing Details", PairingArea.PairingDetails, PairingTextStyle.Heading);
        var addressLabel = view.Label("Opening LAN listeners…", PairingArea.PairingDetails);
        view.Label($"TCP port: {PairingDiscovery.TcpPort}", PairingArea.PairingDetails);
        var list = view.List("Other Devices", 150, PairingArea.OtherDevices);
        var status = view.Label("Looking for nearby devices…", PairingArea.OtherDevices);
        PeerCandidate[] candidates = [];
        TaskCompletionSource<PeerCandidate>? selection = null;
        CancellationToken selectionToken = default;
        bool choosingCompatibility = false;
        bool confirming = false;
        bool rejected = false;

        bool CurrentAttempt() => Current(page) && ReferenceEquals(attempt, operation) && !token.IsCancellationRequested;
        PeerCandidate? Selected()
        {
            int index = list.SelectedIndex;
            return index >= 0 && index < candidates.Length ? candidates[index] : null;
        }
        bool CanRequest() => CurrentAttempt() && !confirming && selection is not null && !selectionToken.IsCancellationRequested && Selected() is not null;
        IPairingControl? request = null;
        void UpdateRequest() => request!.Enabled = CanRequest();
        request = Button("Request pairing", () =>
        {
            if (!CanRequest() || !selection!.TrySetResult(Selected()!)) return;
            selection = null;
            status.Text = "Waiting for a pairing response…";
            UpdateRequest();
        }, primary: true);

        list.SelectionChanged += UpdateRequest;
        request.Enabled = false;
        Button("Cancel", () =>
        {
            if (ReferenceEquals(attempt, operation)) CancelPairing();
            else if (attempt is null) ShowDevices();
        }).Focus();
        IPairingControl? compatibility = null;
        if (canHostLegacy)
        {
            compatibility = Button("Compatibility options", () =>
            {
                if (attempt is null) ShowPairingChoices(canJoinLegacy);
                else if (CurrentAttempt())
                {
                    choosingCompatibility = true;
                    compatibility!.Enabled = request.Enabled = list.Enabled = false;
                    status.Text = "Closing nearby pairing…";
                    operation.Cancel();
                }
            });
            view.Label("Use compatibility options for Android QR or older devices.", PairingArea.Commands);
        }
        _ = RunAsync();

        async Task RunAsync()
        {
            string? errorNotice = null;
            bool canceled = false, uncertain = false;
            try
            {
                await Task.Run(() => pairing.AddPeersAsync(Update, SelectAsync, ConfirmAsync, token)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { canceled = true; }
            catch (OperationCanceledException) { errorNotice = "The pairing exchange stopped before it was confirmed."; }
            catch (PairingUncertainException) { uncertain = true; }
            catch (PairingEndpointException error) { errorNotice = error.Message; }
            catch (TimeoutException) { errorNotice = "Pairing timed out. Check both devices before trying again."; }
            catch { errorNotice = "Couldn't complete nearby pairing. Check the local network and Windows Firewall."; }

            post(() =>
            {
                if (!ReferenceEquals(attempt, operation)) { operation.Dispose(); return; }
                attempt = null;
                operation.Dispose();
                pairingUncertain = uncertain;
                if (!open || !running()) return;
                if (Current(page) && choosingCompatibility && canceled)
                    ShowPairingChoices(canJoinLegacy);
                else if (Current(page) && errorNotice is not null)
                {
                    status.Text = rejected ? "You didn't approve this pairing." : errorNotice;
                    addressLabel.Text = "LAN listeners are closed.";
                    request.Enabled = list.Enabled = false;
                    list.Clear();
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
                addressLabel.Text = local.Length == 0 ? "No LAN listener addresses available."
                    : $"LAN addresses: {string.Join(", ", local.Select(ip => ip.ToString()))}";
                var selected = Selected();
                if (!candidates.SequenceEqual(snapshot))
                {
                    candidates = snapshot;
                    list.Clear();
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
