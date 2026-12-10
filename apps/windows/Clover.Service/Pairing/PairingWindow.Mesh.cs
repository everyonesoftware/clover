using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;


namespace Clover.Service.Pairing;

internal sealed partial class PairingWindow
{
    private sealed class MeshPage : IDisposable
    {
        private readonly WindowsLanMesh mesh;
        private readonly Window owner;
        private readonly Grid devices;
        private readonly ScrollViewer section;
        private readonly Button open, back, create, join, refresh, admit, check, remove, resetLocal;
        private readonly StackPanel enrollment, roster, admin;
        private readonly ComboBox binding, candidate, joinPeer;
        private readonly ListView members;
        private readonly TextBlock summary, notice;
        private readonly DispatcherQueueTimer timer;
        private readonly long visibilityToken;
        private readonly Action suspendDevices, resumeDevices;
        private Session? session;
        private Task stopped = Task.CompletedTask;
        private Task? waitingForReset;
        private IReadOnlyList<PairingEndpoint> bindings = [];
        private JoinPeerChoice[] joinChoices = [];
        private MemberChoice[] choices = [];
        private string? localPin;
        private bool active, disposed, working, refreshing, resetting;
        private long? meshEpoch;
        private ContentDialog? confirming;

        private sealed record Session(WindowsLanMesh.Foreground Surface, CancellationTokenSource Lifetime);
        private sealed record BindingChoice(PairingEndpoint Endpoint)
        {
            public override string ToString() => $"{Endpoint.Scope.Address} — {Endpoint.Name}";
        }
        private sealed record PeerChoice(WindowsLanMesh.Admission Admission)
        {
            public override string ToString() => $"{Admission.Name} — {Admission.Address} — {Admission.Pin[..12]}";
        }
        private sealed record JoinPeerChoice(WindowsLanMesh.JoinChoice Peer)
        {
            public override string ToString() => $"{Peer.Name} — {Peer.Pin[..12]}";
        }
        private sealed record MemberChoice(string Pin, string Label)
        {
            public override string ToString() => Label;
        }

        internal MeshPage(WindowsLanMesh mesh, Window owner, FrameworkElement root, Action suspendDevices, Action resumeDevices)
        {
            this.mesh = mesh;
            this.owner = owner;
            this.suspendDevices = suspendDevices;
            this.resumeDevices = resumeDevices;
            T Get<T>(string name) where T : class => (T)root.FindName(name);
            devices = Get<Grid>("DevicesSection");
            section = Get<ScrollViewer>("MeshSection");
            open = Get<Button>("MeshButton");
            back = Get<Button>("BackFromMesh");
            binding = Get<ComboBox>("MeshBinding");
            candidate = Get<ComboBox>("MeshCandidate");
            joinPeer = Get<ComboBox>("MeshJoinPeer");
            create = Get<Button>("MeshCreate");
            join = Get<Button>("MeshJoin");
            refresh = Get<Button>("MeshRefreshCandidates");
            admit = Get<Button>("MeshAdmit");

            check = Get<Button>("MeshCheck");
            remove = Get<Button>("MeshRemove");
            resetLocal = Get<Button>("MeshResetLocal");

            enrollment = Get<StackPanel>("MeshEnrollment");
            roster = Get<StackPanel>("MeshRoster");
            admin = Get<StackPanel>("MeshAdmin");
            members = Get<ListView>("MeshMembers");
            summary = Get<TextBlock>("MeshSummary");
            notice = Get<TextBlock>("MeshNotice");
            timer = root.DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromSeconds(1);
            timer.Tick += (_, _) => { UpdateForeground(); _ = RefreshAsync(); };
            visibilityToken = devices.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => UpdateForeground());
            owner.Activated += Activated;
            owner.AppWindow.Changed += WindowChanged;

            open.Click += (_, _) => Show();
            back.Click += (_, _) => Back();
            binding.SelectionChanged += (_, _) => UpdateButtons();
            candidate.SelectionChanged += (_, _) => UpdateButtons();
            members.SelectionChanged += (_, _) => UpdateButtons();
            joinPeer.SelectionChanged += (_, _) => UpdateButtons();
            create.Click += (_, _) =>
            {
                if (binding.SelectedItem is BindingChoice item)
                    _ = RunAsync("Creating network…", "Network created.", (s, ct) =>
                        Task.Run(() => mesh.Create(item.Endpoint, Environment.MachineName, ct), ct));
            };
            join.Click += (_, _) =>
            {
                if (joinPeer.SelectedItem is JoinPeerChoice item)
                    _ = RunAsync("Verifying admission with the selected administrator…", "Joined the network.", (s, ct) =>
                        Task.Run(() => s.Surface.JoinAsync(item.Peer, ct), ct), joining: true);
            };
            refresh.Click += (_, _) => _ = LoadCandidatesAsync();
            admit.Click += (_, _) =>
            {
                if (candidate.SelectedItem is PeerChoice item)
                    _ = RunAsync("Admitting selected device…", "Device admitted. On that device, select this administrator in LAN mesh and choose Join network.",
                        (s, ct) => Task.Run(() => mesh.Admit(item.Admission, ct), ct), () => candidate.ItemsSource = null);
            };
            check.Click += (_, _) =>
            {
                if (members.SelectedItem is MemberChoice item && item.Pin != localPin)
                    _ = RunAsync("Checking direct LAN connection…", "Direct LAN check verified from this device.",
                        (s, ct) => Task.Run(() => s.Surface.CheckAsync(item.Pin, ct), ct));
            };

            remove.Click += (_, _) => _ = ConfirmMutationAsync(local: false);
            resetLocal.Click += (_, _) => _ = ConfirmMutationAsync(local: true);
            UpdateButtons();
        }

        private void Activated(object sender, WindowActivatedEventArgs args)
        {
            active = args.WindowActivationState != WindowActivationState.Deactivated;
            UpdateForeground();
        }
        private void WindowChanged(AppWindow sender, AppWindowChangedEventArgs args) => UpdateForeground();
        private void UpdateForeground()
        {
            bool use = !disposed && !resetting && active && owner.AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized }
                && (devices.Visibility == Visibility.Visible || section.Visibility == Visibility.Visible);
            if (use && session is null && stopped.IsCompleted)
            {
                if (mesh.OpenForeground(out var pendingReset) is { } surface)
                {
                    session = new(surface, new());
                    if (section.Visibility == Visibility.Visible) _ = RefreshAsync();
                }
                else
                {
                    if (section.Visibility == Visibility.Visible) summary.Text = "Waiting for the local LAN mesh reset to finish…";
                    if (pendingReset is not null && !ReferenceEquals(waitingForReset, pendingReset))
                    {
                        waitingForReset = pendingReset;
                        _ = RestartAfterResetAsync(pendingReset);
                    }
                }
            }
            else if (use && session is null) _ = RestartAfterStopAsync(stopped);
            else if (!use && session is not null)
            {
                confirming?.Hide();
                Retire(session);
                working = refreshing = false;
                ClearRoster();
                if (section.Visibility == Visibility.Visible)
                {
                    summary.Text = "Direct checks from this window are paused. The administrator’s listener belongs to Clover, not this window.";
                    notice.Text = "";
                }
            }
            UpdateButtons();
        }

        private void Retire(Session retiring)
        {
            session = null;
            retiring.Lifetime.Cancel();
            stopped = StopAsync(retiring);
        }

        private void ClearRoster()
        {
            meshEpoch = null;
            localPin = null;
            choices = [];
            members.Items.Clear();
            candidate.ItemsSource = null;
        }

        private async Task RestartAfterStopAsync(Task retirement)
        {
            await retirement;
            if (!disposed && ReferenceEquals(retirement, stopped)) UpdateForeground();
        }
        private async Task RestartAfterResetAsync(Task pendingReset)
        {
            await pendingReset;
            if (!ReferenceEquals(waitingForReset, pendingReset)) return;
            waitingForReset = null;
            if (!disposed) UpdateForeground();
        }
        private static async Task StopAsync(Session retiring)
        {
            try { await retiring.Surface.DisposeAsync(); }
            finally { retiring.Lifetime.Dispose(); }
        }
        private void Show()
        {
            if (disposed || section.Visibility == Visibility.Visible) return;
            suspendDevices();
            summary.Text = "Reading LAN mesh…";
            notice.Text = "";
            section.Visibility = Visibility.Visible;
            devices.Visibility = Visibility.Collapsed;
            timer.Start();
            UpdateForeground();
            _ = RefreshAsync();
            back.Focus(FocusState.Programmatic);
        }
        internal bool Back()
        {
            if (disposed || section.Visibility != Visibility.Visible) return false;
            if (working) return true;
            timer.Stop();
            joinPeer.SelectedIndex = -1;
            candidate.ItemsSource = null;
            resumeDevices();
            section.Visibility = Visibility.Collapsed;
            UpdateForeground();
            open.Focus(FocusState.Programmatic);
            return true;
        }
        private bool Current(Session s) => !disposed && ReferenceEquals(session, s) && section.Visibility == Visibility.Visible;

        private async Task RefreshAsync()
        {
            if (session is not { } s || !Current(s) || refreshing || working) return;
            refreshing = true;
            try
            {
                var (snapshot, available, eligible) = await Task.Run(() =>
                {
                    var value = s.Surface.Read();
                    return (value, value.Roster is null ? mesh.Bindings() : Array.Empty<PairingEndpoint>(),
                        value.Roster is null ? mesh.JoinChoices(s.Lifetime.Token) : Array.Empty<WindowsLanMesh.JoinChoice>());
                }, s.Lifetime.Token);
                if (!Current(s) || working) return;
                Render(snapshot, available, eligible);
            }
            catch (Exception error) when (WindowsLanMesh.Expected(error))
            {
                if (Current(s))
                {
                    enrollment.Visibility = roster.Visibility = Visibility.Collapsed;
                    ClearRoster();
                    summary.Text = "The saved LAN mesh or local network could not be read.";
                }
            }
            finally { if (ReferenceEquals(session, s)) { refreshing = false; UpdateButtons(); } }
        }

        private void Render(WindowsLanMesh.Status snapshot, IReadOnlyList<PairingEndpoint> available, IReadOnlyList<WindowsLanMesh.JoinChoice> eligible)
        {
            if (snapshot.Roster is not { } network)
            {
                roster.Visibility = Visibility.Collapsed;
                ClearRoster();
                enrollment.Visibility = Visibility.Visible;
                summary.Text = "No network joined. " + (eligible.Count == 0
                    ? "Joining needs a directly paired administrator with a saved, verified LAN route. "
                    : "Select the paired administrator that admitted this device. ") + (available.Count == 0
                    ? "No eligible local LAN address is available for Create." : "Or select a local LAN address to create a network.");
                var peers = eligible.Select(p => new JoinPeerChoice(p)).ToArray();
                if (!joinChoices.SequenceEqual(peers))
                {
                    var selectedPeer = joinPeer.SelectedItem as JoinPeerChoice;
                    joinChoices = peers;
                    joinPeer.ItemsSource = peers;
                    joinPeer.SelectedItem = peers.FirstOrDefault(p => p == selectedPeer);
                }
                if (!bindings.SequenceEqual(available))
                {
                    var selected = (binding.SelectedItem as BindingChoice)?.Endpoint;
                    bindings = available;
                    var items = bindings.Select(e => new BindingChoice(e)).ToArray();
                    binding.ItemsSource = items;
                    binding.SelectedItem = items.FirstOrDefault(i => i.Endpoint == selected);
                }
                return;
            }
            enrollment.Visibility = Visibility.Collapsed;
            joinPeer.SelectedIndex = -1;
            roster.Visibility = Visibility.Visible;
            localPin = snapshot.LocalPin;
            bool isAdmin = localPin == network.AdminPin;
            meshEpoch = snapshot.Epoch;
            resetLocal.Content = isAdmin ? "Reset local mesh" : "Leave network";
            admin.Visibility = isAdmin ? Visibility.Visible : Visibility.Collapsed;
            string role = isAdmin ? "Administrator" : "Member";
            summary.Text = $"{role} · Roster revision {network.Revision} · " + (isAdmin
                ? snapshot.Listening ? "Clover is listening for admitted joins and direct LAN checks, even when this window closes."
                    : !snapshot.AdminBindingAvailable ? "The network’s selected LAN address is unavailable or cannot be isolated."
                    : "Clover is not listening on the selected LAN address. Check whether the LAN port is available."
                : snapshot.Listening ? "Listening for direct LAN checks while Devices is active." : "Not listening on a scoped LAN address.") +
                (snapshot.HasPriorAdmissions ? " If a device was admitted by an older Clover version and has not joined, remove it from this roster and admit it again." : "");
            var itemsNow = network.Members.Select(m => new MemberChoice(m.Pin, $"{m.Name} — {m.Address} — {m.Pin[..12]} · " +
                (m.Pin == localPin ? "This device" : snapshot.Verified.Contains(m.Pin) ? "Direct LAN check verified" : "No verified direct route")))
                .ToArray();
            if (choices.SequenceEqual(itemsNow)) return;
            var restore = (members.SelectedItem as MemberChoice)?.Pin;
            choices = itemsNow;
            // Keep the realized list and its focus; update only items whose displayed evidence changed.
            for (int i = 0; i < itemsNow.Length; i++)
            {
                if (i == members.Items.Count) members.Items.Add(itemsNow[i]);
                else if (!Equals(members.Items[i], itemsNow[i])) members.Items[i] = itemsNow[i];
            }
            while (members.Items.Count > itemsNow.Length) members.Items.RemoveAt(members.Items.Count - 1);
            if (restore is not null) members.SelectedItem = itemsNow.FirstOrDefault(m => m.Pin == restore);
        }

        private void UpdateButtons()
        {
            bool usable = !working && !resetting && session is not null && section.Visibility == Visibility.Visible;
            bool remote = members.SelectedItem is MemberChoice choice && choice.Pin != localPin;
            create.IsEnabled = usable && binding.SelectedItem is BindingChoice;
            join.IsEnabled = usable && enrollment.Visibility == Visibility.Visible && joinPeer.SelectedItem is JoinPeerChoice;
            check.IsEnabled = usable && remote;

            remove.IsEnabled = usable && remote && meshEpoch is not null && admin.Visibility == Visibility.Visible;
            resetLocal.IsEnabled = usable && meshEpoch is not null;
            refresh.IsEnabled = usable;
            admit.IsEnabled = usable && candidate.SelectedItem is PeerChoice;
            back.IsEnabled = !working;
        }

        private async Task ConfirmMutationAsync(bool local)
        {
            if (working || resetting || session is not { } s || !Current(s) || meshEpoch is not { } epoch) return;
            bool administrator = admin.Visibility == Visibility.Visible;
            var target = members.SelectedItem as MemberChoice;
            if (!local && (!administrator || target is null || target.Pin == localPin)) return;
            string action = !local ? "Remove from network" : administrator ? "Reset local mesh" : "Leave network";
            string explanation = !local
                ? $"Remove {target!.Label} from this LAN mesh? Devices that receive the updated roster will stop accepting this member. Direct pairing and saved routes will stay."
                : administrator
                    ? "Clear this device’s LAN mesh and stop administering it? This does not revoke the roster saved on other devices. Direct pairings, saved routes and this device’s identity will stay."
                    : "Clear this device’s LAN mesh? This does not remove this device from the administrator’s roster. Direct pairings, saved routes and this device’s identity will stay.";
            var launcher = local ? resetLocal : remove;
            var dialog = new ContentDialog
            {
                XamlRoot = section.XamlRoot, Title = action, Content = new TextBlock { Text = explanation, TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = action, CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close,
            };
            confirming = dialog;
            working = true;
            bool cleared = false;
            UpdateButtons();
            try
            {
                if (await dialog.ShowAsync() != ContentDialogResult.Primary || !Current(s) || meshEpoch != epoch) return;
                if (!local)
                {
                    var ct = s.Lifetime.Token;
                    await Task.Run(() => mesh.Remove(target!.Pin, ct, epoch), ct);
                    if (Current(s)) notice.Text = "Device removed from the signed roster. Other devices must receive the updated roster.";
                    return;
                }

                resetting = true;
                // Acquire the shared reset gate before this window can retire its session.
                var reset = mesh.ResetLocalAsync(administrator, CancellationToken.None, epoch);
                Retire(s);
                notice.Text = "Clearing local LAN mesh…";
                await reset;
                if (disposed) return;
                cleared = true;
                ClearRoster();
                roster.Visibility = Visibility.Collapsed;
                notice.Text = administrator ? "Local mesh reset. Direct pairings and saved routes were kept." :
                    "Left the LAN mesh on this device. Direct pairings and saved routes were kept.";
            }
            catch (Exception error) when (WindowsLanMesh.Expected(error) || error is System.Runtime.InteropServices.COMException)
            {
                if (!disposed && (resetting || Current(s))) notice.Text = local ?
                    "Could not clear the local LAN mesh. Reopen LAN mesh and try again." :
                    "Could not remove the member. Check the current roster and try again.";
            }
            finally
            {
                confirming = null;
                if (resetting || Current(s))
                {
                    resetting = working = refreshing = false;
                    if (!disposed)
                    {
                        UpdateForeground();
                        _ = RefreshAsync();
                        (cleared ? back : launcher).Focus(FocusState.Programmatic);
                    }
                }
            }
        }

        private async Task RunAsync(string progress, string? success, Func<Session, CancellationToken, Task> run,
            Action? done = null, bool joining = false)
        {
            if (working || session is not { } s || !Current(s)) return;
            working = true;
            UpdateButtons();
            notice.Text = progress;
            try
            {
                await run(s, s.Lifetime.Token);
                if (!Current(s)) return;
                done?.Invoke();
                if (success is not null) notice.Text = success;
            }
            catch (Exception error) when (WindowsLanMesh.Expected(error) || error is System.Runtime.InteropServices.COMException)
            {
                if (Current(s)) notice.Text = joining
                    ? error is WindowsLanMesh.JoinFailure failure ? failure.Message : "Could not save the LAN mesh on this device. Reopen LAN mesh and try again."
                    : "The LAN mesh operation could not be completed. Check the peer and LAN path, then try again.";
            }
            finally
            {
                if (ReferenceEquals(session, s))
                {
                    working = false;
                    UpdateButtons();
                    _ = RefreshAsync();
                }
            }
        }

        private Task LoadCandidatesAsync()
        {
            IReadOnlyList<WindowsLanMesh.Admission> eligible = [];
            return RunAsync("Reading verified LAN pairings…", null, async (s, ct) =>
                eligible = await Task.Run(() => mesh.Candidates(ct), ct), () =>
            {
                candidate.ItemsSource = eligible.Select(a => new PeerChoice(a)).ToArray();
                notice.Text = eligible.Count == 0 ? "No eligible paired devices. Finish Add Device and verify a direct LAN route first." :
                    "Select a paired device, then choose Admit selected device.";
            });
        }
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            timer.Stop();
            owner.Activated -= Activated;
            owner.AppWindow.Changed -= WindowChanged;
            devices.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, visibilityToken);
            UpdateForeground();
        }
    }
}
