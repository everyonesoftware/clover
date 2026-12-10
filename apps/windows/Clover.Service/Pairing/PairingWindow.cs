using System.Runtime.InteropServices;

using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;
using Windows.System;
using WinRT.Interop;

namespace Clover.Service.Pairing;

internal sealed partial class PairingWindow : IDisposable
{
    private readonly DevicesView view;
    private readonly PairingWindowController controller;
    private readonly Func<bool> running;
    private readonly Action quit;
    private readonly TrayDeviceOverview? overview;
    private CloverUpdateSettings? updates;
    private Func<bool>? backFromSettings;
    private Window? window;
    private bool disposed;

    internal PairingWindow(PairingManager pairing, Action<Action> post, Func<bool> running, Action quit, TrayDeviceOverview? overview = null)
    {
        this.running = running;
        this.quit = quit;
        this.overview = overview;
        view = new DevicesView(() => window is { } owner ? WindowNative.GetWindowHandle(owner) : 0);
        controller = new(pairing, view, post, running,
            overviewFactory: overview is null ? pairing.OpenDeviceOverview : overview.OpenView, learned: pairing.PairedLan);
    }

    internal void Show(TrayWin32.Point anchor)
    {
        if (disposed || !running()) return;
        if (window is { } existing)
        {
            if (existing.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
                presenter.Restore();
            existing.Activate();
            SyncMinimized(existing);
            return;
        }

        var next = window = new Window { Title = "Clover" };
        var appWindow = next.AppWindow;
        appWindow.Changed += WindowChanged;
        next.Closed += (_, _) =>
        {
            appWindow.Changed -= WindowChanged;
            if (!ReferenceEquals(window, next)) return;
            window = null;
            ReleaseSettings();
            controller.Close();
            view.Detach();
        };
        try
        {
            var root = view.Attach();
            next.Content = root;
            view.ThemeTitleBar(next, root);
            BindSettings(root);
            root.KeyDown += (_, key) =>
            {
                // Native flyout/dialog own Escape while open. Never route it to the underlying window.
                if (key.Key != VirtualKey.Escape || view.HasOpenPopup) return;
                key.Handled = true;
                if (backFromSettings?.Invoke() != true) Close();
            };
            var handle = WindowNative.GetWindowHandle(next);
            next.AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "Clover.ico"));
            var area = DisplayArea.GetFromPoint(new PointInt32(anchor.X, anchor.Y), DisplayAreaFallback.Nearest);
            var work = area.WorkArea;
            var origin = area.OuterBounds;
            int x = origin.X + work.X, y = origin.Y + work.Y;
            next.AppWindow.Move(new PointInt32(x, y));
            double scale = Math.Max(96u, GetDpiForWindow(handle)) / 96.0;
            int width = Math.Min(work.Width, (int)Math.Round(890 * scale));
            int height = Math.Min(work.Height, (int)Math.Round(690 * scale));
            next.AppWindow.MoveAndResize(new RectInt32(x + (work.Width - width) / 2,
                y + (work.Height - height) / 2, width, height));
            controller.Open();
            next.Activate();
            _ = updates!.CheckOnStartupAsync();
        }
        catch { Close(); throw; }

        // Minimize/restore changes the state of the existing presenter, not necessarily the presenter object.
        void WindowChanged(AppWindow sender, AppWindowChangedEventArgs args) => SyncMinimized(next);
    }

    private void SyncMinimized(Window owner)
    {
        if (ReferenceEquals(window, owner))
            controller.SetMinimized(owner.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized });
    }

    internal async Task<bool> ConfirmBackgroundIntroducedAsync(TrayWin32.Point anchor, IntroducedCodePresentation presentation, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !PairingNotifications.OnInteractiveDesktop()) return false;
        Show(anchor);
        if (window is not { Content: FrameworkElement root } owner) return false;
        backFromSettings?.Invoke();
        if (!root.IsLoaded)
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            RoutedEventHandler loaded = (_, _) => ready.TrySetResult();
            root.Loaded += loaded;
            try { await ready.Task.WaitAsync(ct); }
            finally { root.Loaded -= loaded; }
        }
        if (!ReferenceEquals(window, owner) || ct.IsCancellationRequested || !PairingNotifications.OnInteractiveDesktop()) return false;
        bool approved = await controller.ConfirmBackgroundIntroducedAsync(presentation, ct);
        return approved && PairingNotifications.OnInteractiveDesktop();
    }

    internal void CompleteBackgroundIntroduced(PairingPeer? peer, Exception? failure) =>
        controller.CompleteBackgroundIntroduced(peer, failure);

    private void BindSettings(FrameworkElement root)
    {
        var devices = (Grid)root.FindName("DevicesSection");
        var settings = (ScrollViewer)root.FindName("SettingsSection");
        var open = (Button)root.FindName("SettingsButton");
        var back = (Button)root.FindName("BackToDevices");
        var sharing = (ToggleSwitch)root.FindName("BackgroundHardwareSharing");
        var sharingStatus = (TextBlock)root.FindName("BackgroundHardwareStatus");
        sharing.IsEnabled = overview is not null;
        if (overview is { } availability)
        {
            sharing.IsOn = availability.BackgroundHardware;
            bool restoring = false;
            sharing.Toggled += (_, _) =>
            {
                if (restoring) return;
                if (availability.SetBackgroundHardware(sharing.IsOn)) { sharingStatus.Text = ""; return; }
                restoring = true;
                sharing.IsOn = availability.BackgroundHardware;
                restoring = false;
                sharingStatus.Text = "Couldn’t save the hardware sharing setting.";
            };
        }
        updates = new CloverUpdateSettings(root, running, quit);
        backFromSettings = () =>
        {
            if (settings.Visibility != Visibility.Visible) return false;
            settings.Visibility = Visibility.Collapsed;
            devices.Visibility = Visibility.Visible;
            controller.ResumeDevices();
            open.Focus(FocusState.Programmatic);
            return true;
        };
        open.Click += (_, _) =>
        {
            controller.SuspendDevices();
            view.Clear();
            devices.Visibility = Visibility.Collapsed;
            settings.Visibility = Visibility.Visible;
            back.Focus(FocusState.Programmatic);
        };
        back.Click += (_, _) => backFromSettings?.Invoke();
    }

    private void ReleaseSettings()
    {
        backFromSettings = null;
        updates?.Dispose();
        updates = null;
    }

    internal void Close()
    {
        if (window is not { } closing) return;
        window = null;
        ReleaseSettings();
        controller.Close();
        view.Detach();
        closing.Close();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Close();
        controller.Dispose();
    }


    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);
}
