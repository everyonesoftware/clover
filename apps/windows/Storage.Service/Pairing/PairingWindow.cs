using System.Runtime.InteropServices;

using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;
using Windows.System;
using WinRT.Interop;

namespace Storage.Service.Pairing;

internal sealed partial class PairingWindow : IDisposable
{
    private readonly DevicesView view = new();
    private readonly PairingWindowController controller;
    private readonly Func<bool> running;
    private Window? window;
    private bool disposed;

    internal PairingWindow(PairingManager pairing, Action<Action> post, Func<bool> running)
    {
        this.running = running;
        controller = new(pairing, view, post, running);
    }

    internal void Show(TrayWin32.Point anchor, nint icon)
    {
        if (disposed || !running()) return;
        if (window is { } existing)
        {
            if (existing.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
                presenter.Restore();
            existing.Activate();
            return;
        }

        var next = window = new Window { Title = "Devices — Storage Service" };
        next.Closed += (_, _) =>
        {
            if (!ReferenceEquals(window, next)) return;
            window = null;
            controller.Close();
            view.Detach();
        };
        try
        {
            var root = view.Attach();
            next.Content = root;
            view.ThemeTitleBar(next, root);
            root.KeyDown += (_, key) =>
            {
                // Native flyout/dialog own Escape while open. Never route it to the underlying window.
                if (key.Key != VirtualKey.Escape || view.HasOpenPopup) return;
                key.Handled = true;
                Close();
            };
            var handle = WindowNative.GetWindowHandle(next);
            if (icon != 0)
            {
                SendMessage(handle, 0x0080, 0, icon); // WM_SETICON, small
                SendMessage(handle, 0x0080, 1, icon); // WM_SETICON, large
            }
            var area = DisplayArea.GetFromPoint(new PointInt32(anchor.X, anchor.Y), DisplayAreaFallback.Nearest);
            var work = area.WorkArea;
            var origin = area.OuterBounds;
            int x = origin.X + work.X, y = origin.Y + work.Y;
            next.AppWindow.Move(new PointInt32(x, y));
            double scale = Math.Max(96u, GetDpiForWindow(handle)) / 96.0;
            int width = Math.Min(work.Width, (int)Math.Round(630 * scale));
            int height = Math.Min(work.Height, (int)Math.Round(550 * scale));
            next.AppWindow.MoveAndResize(new RectInt32(x + (work.Width - width) / 2,
                y + (work.Height - height) / 2, width, height));
            controller.Open();
            next.Activate();
        }
        catch { Close(); throw; }
    }

    internal void Close()
    {
        if (window is not { } closing) return;
        window = null;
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

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint hwnd, uint message, nuint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);
}
