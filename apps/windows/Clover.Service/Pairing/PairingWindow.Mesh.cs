using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace Clover.Service.Pairing;

internal sealed partial class PairingWindow
{
    private sealed class MeshPage : IDisposable
    {
        private readonly WindowsLanMesh mesh;
        private readonly Window owner;
        private readonly Grid devices;
        private readonly ScrollViewer section;
        private readonly Button open, back, create, join, refresh, admit, copy, check;
        private readonly StackPanel enrollment, roster, admin;
        private readonly ComboBox binding, candidate;
        private readonly TextBox invitation;
        private readonly ListView members;
        private readonly TextBlock summary, notice;
        private readonly DispatcherQueueTimer timer;
        private readonly long visibilityToken;
        private readonly Action suspendDevices, resumeDevices;
        private Session? session;
        private Task stopped = Task.CompletedTask;
        private IReadOnlyList<PairingEndpoint> bindings = [];
        private MemberChoice[] choices = [];
        private string? localPin;
        private bool active, disposed, working, refreshing;

        private sealed record Session(WindowsLanMesh.Foreground Surface, CancellationTokenSource Lifetime);
        private sealed record BindingChoice(PairingEndpoint Endpoint)
        {
            public override string ToString() => $"{Endpoint.Scope.Address} — {Endpoint.Name}";
        }
        private sealed record PeerChoice(WindowsLanMesh.Admission Admission)
        {
            public override string ToString() => $"{Admission.Name} — {Admission.Address} — {Admission.Pin[..12]}";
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
            create = Get<Button>("MeshCreate");
            join = Get<Button>("MeshJoin");
            refresh = Get<Button>("MeshRefreshCandidates");
            admit = Get<Button>("MeshAdmit");
            copy = Get<Button>("MeshCopy");
            check = Get<Button>("MeshCheck");
            invitation = Get<TextBox>("MeshInvitation");
            invitation.MaxLength = LanMeshCodec.InvitationLimit;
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
            invitation.TextChanged += (_, _) => UpdateButtons();
            create.Click += (_, _) =>
            {
                if (binding.SelectedItem is BindingChoice item)
                    _ = RunAsync("Creating network…", "Network created.", (s, ct) =>
                        Task.Run(() => mesh.Create(item.Endpoint, Environment.MachineName, ct), ct));
            };
            join.Click += (_, _) =>
            {
                string text = invitation.Text;
                _ = RunAsync("Checking the invitation with its administrator…", "Joined the network.", (s, ct) =>
                    Task.Run(() => mesh.JoinAsync(text, ct), ct), () => invitation.Text = "");
            };
            refresh.Click += (_, _) => _ = LoadCandidatesAsync();
            admit.Click += (_, _) =>
            {
                if (candidate.SelectedItem is PeerChoice item)
                    _ = RunAsync("Admitting selected device…", "Device admitted. Select it in Members to copy its invitation.",
                        (s, ct) => Task.Run(() => mesh.Admit(item.Admission, ct), ct), () => candidate.ItemsSource = null);
            };
            check.Click += (_, _) =>
            {
                if (members.SelectedItem is MemberChoice item && item.Pin != localPin)
                    _ = RunAsync("Checking direct LAN connection…", "Direct LAN check verified from this device.",
                        (s, ct) => Task.Run(() => s.Surface.CheckAsync(item.Pin, ct), ct));
            };
            copy.Click += (_, _) => _ = CopyAsync();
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
            bool use = !disposed && active && owner.AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized }
                && (devices.Visibility == Visibility.Visible || section.Visibility == Visibility.Visible);
            if (use && session is null && stopped.IsCompleted)
            {
                session = new(mesh.OpenForeground(), new());
                if (section.Visibility == Visibility.Visible) _ = RefreshAsync();
            }
            else if (use && session is null) _ = RestartAfterStopAsync(stopped);
            else if (!use && session is not null)
            {
                var retiring = session;
                session = null;
                retiring.Lifetime.Cancel();
                stopped = StopAsync(retiring);
                working = refreshing = false;
                choices = [];
                members.Items.Clear();
                candidate.ItemsSource = null;
                if (section.Visibility == Visibility.Visible)
                {
                    summary.Text = "LAN mesh paused while Devices is not active.";
                    notice.Text = "";
                }
            }
            UpdateButtons();
        }

        private async Task RestartAfterStopAsync(Task retirement)
        {
            await retirement;
            if (!disposed && ReferenceEquals(retirement, stopped)) UpdateForeground();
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
            invitation.Text = "";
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
                var (snapshot, available) = await Task.Run(() =>
                {
                    var value = s.Surface.Read();
                    return (value, value.Roster is null ? mesh.Bindings() : Array.Empty<PairingEndpoint>());
                }, s.Lifetime.Token);
                if (!Current(s)) return;
                Render(snapshot, available);
            }
            catch (Exception error) when (WindowsLanMesh.Expected(error))
            {
                if (Current(s))
                {
                    enrollment.Visibility = roster.Visibility = Visibility.Collapsed;
                    summary.Text = "The saved LAN mesh or local network could not be read.";
                }
            }
            finally { if (ReferenceEquals(session, s)) { refreshing = false; UpdateButtons(); } }
        }

        private void Render(WindowsLanMesh.Status snapshot, IReadOnlyList<PairingEndpoint> available)
        {
            if (snapshot.Roster is not { } network)
            {
                roster.Visibility = Visibility.Collapsed;
                enrollment.Visibility = Visibility.Visible;
                summary.Text = available.Count == 0 ? "No network joined. No eligible local LAN address is available for Create." :
                    "No network joined. Select an address to create a network, or paste an invitation to join.";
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
            roster.Visibility = Visibility.Visible;
            localPin = snapshot.LocalPin;
            bool isAdmin = localPin == network.AdminPin;
            admin.Visibility = isAdmin ? Visibility.Visible : Visibility.Collapsed;
            string role = isAdmin ? "Administrator" : "Member";
            summary.Text = $"{role} · Roster revision {network.Revision} · " + (snapshot.Listening
                ? "Listening for direct LAN checks." : "Not listening on a scoped LAN address.");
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
            bool usable = !working && session is not null && section.Visibility == Visibility.Visible;
            bool remote = members.SelectedItem is MemberChoice choice && choice.Pin != localPin;
            create.IsEnabled = usable && binding.SelectedItem is BindingChoice;
            join.IsEnabled = usable && invitation.Text.Length != 0;
            check.IsEnabled = usable && remote;
            copy.IsEnabled = usable && remote && admin.Visibility == Visibility.Visible;
            refresh.IsEnabled = usable;
            admit.IsEnabled = usable && candidate.SelectedItem is PeerChoice;
            back.IsEnabled = !working;
        }

        private async Task RunAsync(string progress, string? success, Func<Session, CancellationToken, Task> run, Action? done = null)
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
                if (Current(s)) notice.Text = error is IOException or InvalidDataException or PairingEndpointException ? error.Message :
                    "The LAN mesh operation could not be completed. Check the peer, scope and invitation, then try again.";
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
        private Task CopyAsync()
        {
            if (members.SelectedItem is not MemberChoice item || item.Pin == localPin) return Task.CompletedTask;
            string? text = null;
            return RunAsync("Preparing invitation…", null, async (s, ct) =>
                text = await Task.Run(() => mesh.Export(item.Pin), ct), () =>
            {
                var data = new DataPackage();
                data.SetText(text!);
                bool copied = Clipboard.SetContentWithOptions(data, new ClipboardContentOptions
                { IsAllowedInHistory = false, IsRoamable = false });
                notice.Text = copied ? "Invitation copied. Share it privately with the selected member." : "Windows could not copy the invitation.";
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
            invitation.Text = "";
            UpdateForeground();
        }
    }
}
