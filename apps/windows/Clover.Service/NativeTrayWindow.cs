using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Clover.Service.Pairing;
using Windows.System;
using static Clover.Service.TrayWin32;

namespace Clover.Service;

internal sealed class NativeTrayWindow : IDisposable
{
    // Explorer owns the notification-area icon. This HWND receives Shell and session
    // messages only; both visible windows run on the WinUI STA.
    private const uint Dispatch = 0x8002;
    private const uint NIM_SETFOCUS = 3;
    private readonly TrayController controller;
    private readonly PairingWindow pairingWindow;
    private readonly PairedLanService pairedLan;
    private readonly TrayDeviceOverview? overview;
    private readonly PairingNotifications pairingNotifications;
    private readonly BackgroundPairingApproval backgroundApproval;
    private readonly WindowProc procedure;
    private readonly ConcurrentQueue<Action> posted = new();
    private readonly nint instance = GetModuleHandle(null);
    private readonly uint taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private nint hwnd, icon;
    private NotifyIcon notification;
    private Popup? popup;
    private uint? lastContextMessage;
    private Point anchor;
    private ContentDialog? quitDialog;
    private bool registered, iconAdded, quitting, disposed, iconRetryPending;
    private bool devicesActivationPending;
    private string? loggedError;
    private bool CanShowTray => !quitting && controller.Status == TrayStatus.Running;

    internal NativeTrayWindow(TrayController controller, PairingManager pairing, TrayDeviceOverview? overview = null)
    {
        this.controller = controller;
        this.overview = overview;
        pairedLan = pairing.PairedLan;
        pairingWindow = new PairingWindow(pairing, Post, () => CanShowTray, BeginQuit, overview);
        pairingNotifications = new(handle => Post(() => ActivatePairingNotification(handle)));
        backgroundApproval = new(handle => Post(() => ShowPairingNotification(handle)),
            handle => Post(() => pairingNotifications.Remove(handle)),
            (peer, failure) => Post(() => pairingWindow.CompleteBackgroundIntroduced(peer, failure)));
        procedure = WindowMessage;
    }

    internal void Initialize()
    {
        icon = LoadImage(0, Path.Combine(AppContext.BaseDirectory, "Assets", "Clover.ico"), 1,
            GetSystemMetrics(49), GetSystemMetrics(50), 0x10); // SM_CXSMICON / SM_CYSMICON, LR_LOADFROMFILE
        if (icon == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "Clover tray icon could not be loaded.");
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
        if (taskbarCreated == 0) Console.Error.WriteLine("Could not register the Explorer taskbar recreation message.");
        controller.Changed += ControllerChanged;
        pairingNotifications.Register();
        pairedLan.SetBackgroundApproval(backgroundApproval);
        // Also wakes the host for a stop signal queued before the HWND existed.
        Post(() => { if (!quitting) _ = StartServiceAsync(); });
    }

    internal void RequestQuit()
    {
        overview?.SignalRetirement();
        Post(BeginQuit);
    }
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
        internal Button OpenClover { get; }
        internal Button Quit { get; }

        internal Popup()
        {
            using var stream = typeof(Popup).Assembly.GetManifestResourceStream("Clover.Service.TrayPopup.xaml")!;
            using var reader = new StreamReader(stream);
            Root = (FrameworkElement)XamlReader.Load(reader.ReadToEnd());
            T Control<T>(string name) => (T)Root.FindName(name);
            OpenClover = Control<Button>("OpenClover");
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
            lastContextMessage = null;
            Hide();
            if (iconAdded) Shell_NotifyIcon(NIM_SETFOCUS, ref notification);
            args.Handled = true;
        };
        view.Root.KeyboardAccelerators.Add(escape);
        view.Root.Loaded += (_, _) => { if (IsWindowVisible(view.Handle)) FocusPrimary(view); };
        view.OpenClover.Click += (_, _) => QueueOpenClover(anchor);
        view.Quit.Click += async (_, _) => await ConfirmQuitAsync(view);
        return view;
    }

    private void Refresh()
    {
        SyncIcon();
        string? failure = controller.Error;
        if (failure is not null && failure != loggedError) Console.Error.WriteLine($"Clover service error: {failure}");
        loggedError = failure;
        if (!quitting && controller.Status == TrayStatus.Error)
        {
            BeginQuit();
            return;
        }
        if (!CanShowTray)
        {
            if (quitting) pairedLan.SetBackgroundApproval(null);
            quitDialog?.Hide();
            Hide();
            pairingWindow.Close();
        }
    }

    private void ShowPairingNotification(Guid handle)
    {
        if (!backgroundApproval.IsPending(handle)) return;
        if (!CanShowTray || !pairingNotifications.Show(handle)) backgroundApproval.Unavailable(handle);
    }

    private void ActivatePairingNotification(Guid handle)
    {
        if (!CanShowTray || !PairingNotifications.OnInteractiveDesktop()) return;
        if (!backgroundApproval.TryOpen(handle, (presentation, ct) =>
        {
            // Keep a hidden WinUI window even if this was the first time the
            // user opened Devices. Closing it must not end the tray STA.
            popup ??= CreatePopup();
            return pairingWindow.ConfirmBackgroundIntroducedAsync(GetCursorPos(out var cursor) ? cursor : anchor, presentation, ct);
        })) return;
        pairingNotifications.Remove(handle);
        Hide();
    }

    private void SyncIcon()
    {
        if (!CanShowTray)
        {
            KillTimer(hwnd, 1);
            iconRetryPending = false;
            RemoveIcon();
            return;
        }
        if (iconAdded) return;
        notification = new NotifyIcon
        {
            Size = (uint)Marshal.SizeOf<NotifyIcon>(), Hwnd = hwnd, Id = TrayPolicy.IconId,
            Flags = 0x01 | 0x02 | 0x04 | 0x80, Callback = TrayPolicy.CallbackMessage, Icon = icon,
            Tip = "Clover", Info = "", InfoTitle = ""
        };
        iconAdded = Shell_NotifyIcon(0, ref notification);
        if (iconAdded)
        {
            notification.Version = 4; // Reapply after every Explorer registration.
            if (!Shell_NotifyIcon(4, ref notification)) RemoveIcon();
        }
        if (iconAdded)
        {
            KillTimer(hwnd, 1);
            iconRetryPending = false;
            if (!CanShowTray) RemoveIcon();
        }
        else if (!iconRetryPending)
        {
            iconRetryPending = SetTimer(hwnd, 1, 1000, 0) != 0;
            Console.Error.WriteLine(iconRetryPending
                ? "Explorer did not register the Clover tray icon; retrying."
                : "Explorer did not register the Clover tray icon, and the retry timer could not be started.");
        }
    }

    private void RemoveIcon()
    {
        if (!iconAdded) return;
        Shell_NotifyIcon(2, ref notification);
        iconAdded = false;
    }

    private void Show(int x, int y)
    {
        if (!CanShowTray || devicesActivationPending) return;
        var view = popup ??= CreatePopup();
        anchor = new Point { X = x, Y = y };
        PlacePopup(view, moveToMonitor: true);
        nint target = view.Handle;
        view.Window.Activate();
        if (!IsWindowVisible(target)) view.Window.AppWindow.Show();
        SetForegroundWindow(target);
        // A popup that never acquired foreground will never receive a loss-of-focus event.
        if (GetForegroundWindow() != target) { Hide(); return; }
        FocusPrimary(view);
    }

    private void QueueOpenClover(Point point)
    {
        if (!CanShowTray || disposed || devicesActivationPending || quitDialog is not null) return;
        // Shell callbacks can reenter while WinUI is creating an HWND or activating it.
        // Own the entire activation (including the hidden tray popup) until it completes.
        devicesActivationPending = true;
        if (DispatcherQueue.GetForCurrentThread().TryEnqueue(() =>
        {
            try { if (!disposed) OpenClover(point); }
            finally { devicesActivationPending = false; }
        })) return;
        devicesActivationPending = false;
    }

    private void OpenClover(Point point)
    {
        if (!CanShowTray || quitDialog is not null) return;
        lastContextMessage = null;
        try
        {
            // A hidden WinUI window keeps the STA alive after Devices closes, even
            // when the user has never opened the tray menu.
            popup ??= CreatePopup();
            Hide();
            pairingWindow.Show(point);
        }
        catch (Exception error) { Console.Error.WriteLine($"Couldn't open Clover: {error}"); }
    }

    private void PlacePopup(Popup view, bool moveToMonitor = false, bool dialog = false)
    {
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromPoint(anchor, 2), ref info)) throw new Win32Exception();
        // Move the per-monitor-aware HWND before reading its destination DPI.
        if (moveToMonitor) SetWindowPos(view.Handle, 0, info.Work.Left, info.Work.Top, 0, 0, 0x0015);
        var bounds = TrayPolicy.Place(anchor.X, anchor.Y, GetDpiForWindow(view.Handle),
            new(info.Work.Left, info.Work.Top, info.Work.Right - info.Work.Left, info.Work.Bottom - info.Work.Top), dialog);
        view.Window.AppWindow.MoveAndResize(new(bounds.X, bounds.Y, bounds.Width, bounds.Height));
    }

    private static void FocusPrimary(Popup view) => view.OpenClover.Focus(FocusState.Programmatic);

    private void Hide()
    {
        if (popup is { } view && IsWindowVisible(view.Handle)) view.Window.AppWindow.Hide();
    }

    private async Task ConfirmQuitAsync(Popup view)
    {
        if (!CanShowTray || quitDialog is not null || view.Root.XamlRoot is not { } root || !IsWindowVisible(view.Handle)) return;
        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = "Quit Clover?",
            Content = "Clover will close and end any active peer sessions.",
            PrimaryButtonText = "Quit", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close
        };
        quitDialog = dialog;
        try
        {
            PlacePopup(view, dialog: true);
            if (await dialog.ShowAsync() == ContentDialogResult.Primary) BeginQuit();
        }
        catch (Exception e) { Console.Error.WriteLine($"Clover quit confirmation failed: {e}"); }
        finally
        {
            quitDialog = null;
            if (!disposed && CanShowTray && IsWindowVisible(view.Handle))
            {
                try { PlacePopup(view); view.Quit.Focus(FocusState.Programmatic); }
                catch (Exception e) { Console.Error.WriteLine(e); Hide(); }
            }
        }
    }

    private async Task StartServiceAsync()
    {
        try { await controller.StartAsync().ConfigureAwait(false); }
        catch (Exception e)
        {
            Console.Error.WriteLine($"Clover service startup failed: {e}");
            Post(BeginQuit);
        }
    }

    private void BeginQuit()
    {
        if (quitting) return;
        // Refresh can wait on pairing's foreground gate. Retire publication
        // without taking a lock or running cancellation callbacks on the STA.
        overview?.SignalRetirement();
        quitting = true;
        try { Refresh(); }
        finally { _ = DrainAndExitAsync(); }
    }

    private async Task DrainAndExitAsync()
    {
        try { await controller.QuitAsync().ConfigureAwait(false); }
        catch (Exception e) { Console.Error.WriteLine(e.Message); }
        finally { Post(Exit); }
    }

    private void EndSession()
    {
        overview?.SignalRetirement();
        quitting = true;
        try
        {
            try { Refresh(); }
            catch (Exception e) { Console.Error.WriteLine(e); }
            if (!controller.EndSession(TimeSpan.FromSeconds(4)))
                Console.Error.WriteLine("Windows session ended before Clover could confirm a complete service drain.");
        }
        finally { Exit(); }
    }

    private void Exit()
    {
        pairingNotifications.Dispose();
        RemoveIcon();
        Application.Current.Exit();
    }

    private static bool OnMonitor(int x, int y) => MonitorFromPoint(new Point { X = x, Y = y }, 0) != 0;

    private (int Left, int Top, int Right, int Bottom)? IconRect()
    {
        var identity = new IconIdentifier { Size = (uint)Marshal.SizeOf<IconIdentifier>(), Hwnd = hwnd, Id = TrayPolicy.IconId };
        return Shell_NotifyIconGetRect(ref identity, out var rect) == 0
            ? (rect.Left, rect.Top, rect.Right, rect.Bottom) : null;
    }

    private static (int X, int Y)? Cursor() => GetCursorPos(out var point) ? (point.X, point.Y) : null;

    private nint WindowMessage(nint window, uint message, nuint wParam, nint lParam)
    {
        try
        {
            if (taskbarCreated != 0 && message == taskbarCreated) { iconAdded = false; SyncIcon(); return 0; }
            if (message == TrayPolicy.CallbackMessage)
            {
                uint messageTime = unchecked((uint)GetMessageTime());
                // The second right click may first transfer focus to Explorer, hiding
                // the popup before Explorer delivers the second context callback.
                bool recentContext = lastContextMessage is uint previous &&
                    unchecked(messageTime - previous) < GetDoubleClickTime();
                switch (TrayPolicy.Activate(wParam, lParam, popup is { } view && IsWindowVisible(view.Handle),
                    !CanShowTray || !iconAdded || quitDialog is not null, OnMonitor, IconRect, Cursor, out var point, recentContext))
                {
                    case TrayActivation.Show:
                        lastContextMessage = messageTime;
                        Show(point.X, point.Y);
                        break;
                    case TrayActivation.OpenClover:
                        QueueOpenClover(new Point { X = point.X, Y = point.Y });
                        break;
                }
                return 0;
            }
            switch (message)
            {
                case Dispatch: while (posted.TryDequeue(out var action)) action(); return 0;
                case 0x0113: if (wParam == 1) SyncIcon(); return 0;
                case 0x0011: return 1; // WM_QUERYENDSESSION
                case 0x0016: if (wParam != 0) EndSession(); return 0;
            }
        }
        catch (Exception e)
        {
            // Never unwind across the Shell WndProc.
            Console.Error.WriteLine(e);
        }
        return DefWindowProc(window, message, wParam, lParam);
    }

    public void Dispose()
    {
        if (disposed) return;
        overview?.SignalRetirement();
        Volatile.Write(ref disposed, true);
        controller.Changed -= ControllerChanged;
        pairedLan.SetBackgroundApproval(null);
        pairingNotifications.Dispose();
        pairingWindow.Dispose();
        RemoveIcon();
        if (hwnd != 0) { KillTimer(hwnd, 1); DestroyWindow(hwnd); hwnd = 0; }
        if (registered) UnregisterClass(TrayPolicy.WindowClass, instance);
        if (icon != 0) DestroyIcon(icon);
        GC.KeepAlive(procedure);
    }
}
