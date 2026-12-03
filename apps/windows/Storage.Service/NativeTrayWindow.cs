using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Storage.Client;
using Storage.Service.Pairing;
using Windows.System;
using static Storage.Service.TrayWin32;

namespace Storage.Service;

internal sealed class NativeTrayWindow : IDisposable
{
    // Explorer owns the notification-area icon. This HWND receives Shell and session
    // messages only; both visible windows run on the WinUI STA.
    private const uint Dispatch = 0x8002;
    private const uint NIM_SETFOCUS = 3;
    private const int NIN_SELECT = 0x0400, NIN_KEYSELECT = 0x0401, WM_CONTEXTMENU = 0x007b;
    private readonly TrayController controller;
    private readonly PairingWindow pairingWindow;
    private readonly WindowProc procedure;
    private readonly string executable = Environment.ProcessPath!;
    private readonly ConcurrentQueue<Action> posted = new();
    private readonly nint instance = GetModuleHandle(null);
    private readonly uint taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private nint hwnd, icon;
    private NotifyIcon notification;
    private Popup? popup;
    private Point anchor;
    private ContentDialog? quitDialog;
    private bool registered, iconAdded, quitting, operationPending, disposed;
    private bool startupAvailable, readingStartup;
    private string? uiError, startupError;

    internal NativeTrayWindow(TrayController controller, PairingManager pairing)
    {
        this.controller = controller;
        pairingWindow = new PairingWindow(pairing, Post, () => !quitting && !operationPending && controller.Status == TrayStatus.Running);
        procedure = WindowMessage;
    }

    internal void Initialize()
    {
        icon = LoadImage(0, Path.Combine(AppContext.BaseDirectory, "Assets", "Storage.ico"), 1, 0, 0, 0x50); // LR_LOADFROMFILE | LR_DEFAULTSIZE
        if (icon == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "Storage tray icon could not be loaded.");
        var windowClass = new WindowClass
        {
            Size = (uint)Marshal.SizeOf<WindowClass>(), Proc = Marshal.GetFunctionPointerForDelegate(procedure),
            Instance = instance, Name = TrayPolicy.WindowClass
        };
        if (RegisterClassEx(ref windowClass) == 0) throw new Win32Exception();
        registered = true;
        // A hidden top-level window (not HWND_MESSAGE) receives TaskbarCreated broadcasts.
        hwnd = CreateWindowEx(0x80, TrayPolicy.WindowClass, TrayPolicy.WindowTitle, 0x80000000,
            0, 0, 0, 0, 0, 0, instance, 0);
        if (hwnd == 0) throw new Win32Exception();
        controller.Changed += ControllerChanged;
        AddIcon();
        // Also wakes the host for a stop signal queued before the HWND existed.
        Post(() => StartAction(() => controller.StartAsync()));
    }

    internal void RequestQuit() => Post(BeginQuit);
    private void ControllerChanged() => Post(Refresh);
    private void Post(Action action)
    {
        if (Volatile.Read(ref disposed)) return;
        posted.Enqueue(action);
        nint target = Interlocked.CompareExchange(ref hwnd, 0, 0);
        if (target != 0) PostMessage(target, Dispatch, 0, 0);
    }

    private sealed class Popup
    {
        internal Window Window { get; }
        internal nint Handle => WinRT.Interop.WindowNative.GetWindowHandle(Window);
        internal FrameworkElement Root { get; }
        internal TextBlock Status { get; }
        internal Button Browse { get; }
        internal Button StartStop { get; }
        internal FontIcon StartStopGlyph { get; }
        internal TextBlock StartStopLabel { get; }
        internal Button Restart { get; }
        internal Button Devices { get; }
        internal ToggleSwitch Startup { get; }
        internal Button Quit { get; }

        internal Popup()
        {
            using var stream = typeof(Popup).Assembly.GetManifestResourceStream("Storage.Service.TrayPopup.xaml")!;
            using var reader = new StreamReader(stream);
            Root = (FrameworkElement)XamlReader.Load(reader.ReadToEnd());
            T Control<T>(string name) => (T)Root.FindName(name);
            Status = Control<TextBlock>("Status");
            Browse = Control<Button>("Browse");
            StartStop = Control<Button>("StartStop");
            StartStopGlyph = Control<FontIcon>("StartStopGlyph");
            StartStopLabel = Control<TextBlock>("StartStopLabel");
            Restart = Control<Button>("Restart");
            Devices = Control<Button>("Devices");
            Startup = Control<ToggleSwitch>("Startup");
            Quit = Control<Button>("Quit");
            Window = new Window { Title = TrayPolicy.WindowTitle };
            Window.Content = Root;
            Window.AppWindow.IsShownInSwitchers = false;
            var presenter = (OverlappedPresenter)Window.AppWindow.Presenter;
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsResizable = presenter.IsMinimizable = presenter.IsMaximizable = false;
            presenter.IsAlwaysOnTop = true;
        }
    }

    private Popup CreatePopup()
    {
        var view = new Popup();
        view.Window.Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated && quitDialog is null) Hide();
        };
        view.Window.AppWindow.Closing += async (_, args) =>
        {
            if (disposed) return;
            args.Cancel = true;
            await ConfirmQuitAsync(view);
        };
        var escape = new KeyboardAccelerator { Key = VirtualKey.Escape };
        escape.Invoked += (_, args) =>
        {
            if (quitDialog is not null) return;
            Hide();
            if (iconAdded) Shell_NotifyIcon(NIM_SETFOCUS, ref notification);
            args.Handled = true;
        };
        view.Root.KeyboardAccelerators.Add(escape);
        view.Root.Loaded += (_, _) => { if (IsWindowVisible(view.Handle)) view.Browse.Focus(FocusState.Programmatic); };
        view.Browse.Click += (_, _) => Browse();
        view.StartStop.Click += (_, _) => StartAction(() => controller.Status == TrayStatus.Running ? controller.StopAsync() : controller.StartAsync());
        view.Restart.Click += (_, _) => { if (controller.Status == TrayStatus.Running) StartAction(() => controller.RestartAsync()); };
        view.Devices.Click += (_, _) =>
        {
            if (quitting || operationPending || controller.Status != TrayStatus.Running) return;
            try { pairingWindow.Show(anchor, icon); Hide(); }
            catch (Exception error)
            {
                Console.Error.WriteLine(error.GetType().Name);
                uiError = "Couldn't open Devices. Try again.";
                Refresh();
            }
        };
        view.Startup.Toggled += (_, _) => SetStartup(view.Startup.IsOn);
        view.Quit.Click += async (_, _) => await ConfirmQuitAsync(view);
        return view;
    }

    private void Refresh()
    {
        var status = controller.Status;
        if (status != TrayStatus.Running) pairingWindow.Close();
        (string text, string statusStyle) = status switch
        {
            TrayStatus.Running => ("Running", "RunningStatus"),
            TrayStatus.Starting => ("Starting…", "TransitionStatus"),
            TrayStatus.Stopping => ("Stopping…", "TransitionStatus"),
            TrayStatus.Error => ("Error", "ErrorStatus"),
            _ => ("Stopped", "StoppedStatus")
        };
        if (popup is { } view)
        {
            string? failure = uiError ?? controller.Error ?? startupError;
            view.Status.Text = failure is null ? text : text + " — " + failure.Replace('\r', ' ').Replace('\n', ' ');
            view.Status.Style = (Style)view.Root.Resources[statusStyle];
            bool enabled = !quitting && !operationPending && status is not (TrayStatus.Starting or TrayStatus.Stopping);
            bool running = status == TrayStatus.Running;
            view.StartStopLabel.Text = running ? "Stop service" : "Start service";
            view.StartStopGlyph.Glyph = running ? "\uE71A" : "\uE768";
            AutomationProperties.SetName(view.StartStop, view.StartStopLabel.Text);
            view.StartStop.IsEnabled = enabled;
            view.Restart.IsEnabled = view.Devices.IsEnabled = enabled && status == TrayStatus.Running;
            view.Quit.IsEnabled = view.Browse.IsEnabled = !quitting;
            view.Startup.IsEnabled = !quitting && startupAvailable;
        }
        notification.Tip = "Storage — " + text;
        if (iconAdded) { notification.Flags = 0x04 | 0x80; Shell_NotifyIcon(1, ref notification); }
    }

    private void ReadStartup(string? writeError = null)
    {
        startupError = writeError;
        bool registeredForStartup = false;
        startupAvailable = WindowsStartup.IsInstalledService(executable);
        try { registeredForStartup = startupAvailable && WindowsStartup.IsRegistered(executable); }
        catch (Exception e) when (IsStartupError(e)) { startupError ??= "Cannot read startup setting."; }
        readingStartup = true;
        try { if (popup is { } view) view.Startup.IsOn = registeredForStartup; }
        finally { readingStartup = false; }
    }

    private void SetStartup(bool enabled)
    {
        if (readingStartup || quitting || !startupAvailable) return;
        string? writeError = null;
        try { WindowsStartup.SetEnabled(executable, enabled); }
        catch (Exception e) when (IsStartupError(e)) { writeError = "Cannot change startup setting: " + e.Message; }
        ReadStartup(writeError);
        Refresh();
    }

    private static bool IsStartupError(Exception e) => e is IOException or UnauthorizedAccessException or System.Security.SecurityException;

    private void AddIcon()
    {
        if (quitting) return;
        notification = new NotifyIcon
        {
            Size = (uint)Marshal.SizeOf<NotifyIcon>(), Hwnd = hwnd, Id = TrayPolicy.IconId,
            Flags = 0x01 | 0x02 | 0x04 | 0x80, Callback = TrayPolicy.CallbackMessage, Icon = icon,
            Tip = "Storage — " + controller.Status, Info = "", InfoTitle = ""
        };
        iconAdded = Shell_NotifyIcon(0, ref notification);
        if (iconAdded)
        {
            notification.Version = 4; // Reapply after every Explorer registration.
            if (!Shell_NotifyIcon(4, ref notification)) RemoveIcon();
        }
        if (iconAdded) KillTimer(hwnd, 1); else SetTimer(hwnd, 1, 1000, 0);
    }

    private void RemoveIcon()
    {
        if (!iconAdded) return;
        Shell_NotifyIcon(2, ref notification);
        iconAdded = false;
    }

    private void Show(int x, int y)
    {
        if (quitting || quitDialog is not null) return;
        var view = popup ??= CreatePopup();
        anchor = new Point { X = x, Y = y };
        if (x == -1 && y == -1) GetCursorPos(out anchor);
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromPoint(anchor, 2), ref info)) throw new Win32Exception();
        nint target = view.Handle;
        // Position the actual per-monitor-aware HWND on the destination monitor before reading its DPI.
        SetWindowPos(target, 0, info.Work.Left, info.Work.Top, 0, 0, 0x0015);
        var bounds = TrayPolicy.Place(anchor.X, anchor.Y, GetDpiForWindow(target),
            new(info.Work.Left, info.Work.Top, info.Work.Right - info.Work.Left, info.Work.Bottom - info.Work.Top));
        view.Window.AppWindow.MoveAndResize(new(bounds.X, bounds.Y, bounds.Width, bounds.Height));
        ReadStartup(); Refresh();
        view.Window.Activate();
        if (!IsWindowVisible(target)) view.Window.AppWindow.Show();
        SetForegroundWindow(target);
        view.Browse.Focus(FocusState.Programmatic);
    }

    private void Hide()
    {
        if (popup is { } view && IsWindowVisible(view.Handle)) view.Window.AppWindow.Hide();
    }

    private void Browse()
    {
        if (quitting) return;
        try
        {
            string browser = TrayPolicy.BrowserPath(AppContext.BaseDirectory);
            if (!File.Exists(browser)) throw new FileNotFoundException("The installed Storage Browser is unavailable.");
            var start = new ProcessStartInfo(browser) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(browser)! };
            start.ArgumentList.Add("--from-tray");
            using var process = Process.Start(start) ?? throw new IOException("Storage Browser did not start.");
            Hide();
        }
        catch (Exception e) when (e is IOException or Win32Exception or UnauthorizedAccessException or InvalidOperationException)
        { uiError = e.Message; Refresh(); }
    }

    private async Task ConfirmQuitAsync(Popup view)
    {
        if (quitting || quitDialog is not null || view.Root.XamlRoot is not { } root) return;
        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = "Quit Storage Service?",
            Content = "Storage will stop serving applications until you start it again.",
            PrimaryButtonText = "Quit", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close
        };
        quitDialog = dialog;
        try { if (await dialog.ShowAsync() == ContentDialogResult.Primary) BeginQuit(); }
        catch (Exception e) when (e is COMException or InvalidOperationException)
        { uiError = "Couldn't open quit confirmation."; Refresh(); }
        finally { quitDialog = null; }
    }

    private void StartAction(Func<Task> action)
    {
        if (operationPending || quitting) return;
        operationPending = true; pairingWindow.Close(); uiError = null; Refresh();
        _ = ObserveActionAsync(action);
    }

    private async Task ObserveActionAsync(Func<Task> action)
    {
        string? failure = null;
        try { await action().ConfigureAwait(false); }
        catch (Exception e) { failure = e.Message; }
        Post(() => { operationPending = false; uiError = failure; Refresh(); });
    }

    private void BeginQuit()
    {
        if (quitting) return;
        quitting = true; pairingWindow.Close(); Refresh();
        _ = DrainAndExitAsync();
    }

    private async Task DrainAndExitAsync()
    {
        try { await controller.QuitAsync().ConfigureAwait(false); }
        catch (Exception e) { Console.Error.WriteLine(e.Message); }
        finally { Post(Exit); }
    }

    private void EndSession()
    {
        quitting = true; pairingWindow.Close();
        try
        {
            if (!controller.EndSession(TimeSpan.FromSeconds(4)))
                Console.Error.WriteLine("Windows session ended before Storage could confirm a complete service drain.");
        }
        finally { Exit(); }
    }

    private void Exit()
    {
        RemoveIcon();
        Application.Current.Exit();
    }

    private nint WindowMessage(nint window, uint message, nuint wParam, nint lParam)
    {
        try
        {
            if (message == taskbarCreated) { iconAdded = false; AddIcon(); return 0; }
            if (message == TrayPolicy.CallbackMessage)
            {
                var callback = TrayPolicy.Decode(wParam, lParam);
                if (callback.Id == TrayPolicy.IconId && callback.Code is NIN_SELECT or NIN_KEYSELECT or WM_CONTEXTMENU)
                {
                    int x = callback.X, y = callback.Y;
                    if (callback.Code == WM_CONTEXTMENU)
                    {
                        var identity = new IconIdentifier { Size = (uint)Marshal.SizeOf<IconIdentifier>(), Hwnd = hwnd, Id = TrayPolicy.IconId };
                        if (Shell_NotifyIconGetRect(ref identity, out var rect) == 0) { x = rect.Right; y = rect.Bottom; }
                        else { GetCursorPos(out var point); x = point.X; y = point.Y; }
                    }
                    if (quitDialog is null && popup is { } view && IsWindowVisible(view.Handle) && callback.Code != WM_CONTEXTMENU) Hide();
                    else Show(x, y);
                }
                return 0;
            }
            switch (message)
            {
                case Dispatch: while (posted.TryDequeue(out var action)) action(); return 0;
                case 0x0113: if (wParam == 1) AddIcon(); return 0;
                case 0x0011: return 1; // WM_QUERYENDSESSION
                case 0x0016: if (wParam != 0) EndSession(); return 0;
            }
        }
        catch (Exception e)
        {
            // Never unwind across the Shell WndProc.
            Console.Error.WriteLine(e);
            uiError = "Couldn't open the Storage Service tray. Try again.";
        }
        return DefWindowProc(window, message, wParam, lParam);
    }

    public void Dispose()
    {
        if (disposed) return;
        Volatile.Write(ref disposed, true);
        controller.Changed -= ControllerChanged;
        pairingWindow.Dispose();
        RemoveIcon();
        if (hwnd != 0) { KillTimer(hwnd, 1); DestroyWindow(hwnd); hwnd = 0; }
        if (registered) UnregisterClass(TrayPolicy.WindowClass, instance);
        if (icon != 0) DestroyIcon(icon);
        GC.KeepAlive(procedure);
    }
}
