namespace Clover.Service;

internal readonly record struct TrayBounds(int X, int Y, int Width, int Height);
internal enum TrayActivation { Ignore, Show, Hide }
internal static class TrayPolicy
{
    internal const string WindowClass = "Clover.Service.TrayHost";
    internal const string WindowTitle = "Clover";
    internal const uint CallbackMessage = 0x8001;
    internal const uint IconId = 1;
    internal const int Width = 310, Height = 108;
    private const int NIN_SELECT = 0x0400, NIN_KEYSELECT = 0x0401, WM_CONTEXTMENU = 0x007b;
    internal static (int Code, int Id, int X, int Y) Decode(nuint wParam, nint lParam) =>
        ((int)((nuint)lParam & 0xffff), (int)(((nuint)lParam >> 16) & 0xffff), unchecked((short)(wParam & 0xffff)), unchecked((short)((wParam >> 16) & 0xffff)));
    internal static TrayActivation Activate(nuint wParam, nint lParam, bool visible, bool blocked,
        Func<int, int, bool> onMonitor, Func<(int Left, int Top, int Right, int Bottom)?> iconRect,
        Func<(int X, int Y)?> cursor, out (int X, int Y) anchor)
    {
        var (code, id, x, y) = Decode(wParam, lParam);
        anchor = default;
        if (blocked || id != IconId || code is not (NIN_SELECT or NIN_KEYSELECT or WM_CONTEXTMENU)) return TrayActivation.Ignore;
        if (visible) return TrayActivation.Hide;
        bool validPoint = (x, y) != (-1, -1) && onMonitor(x, y);
        if (validPoint && code != WM_CONTEXTMENU)
        {
            anchor = (x, y);
            return TrayActivation.Show;
        }

        if (iconRect() is { } rect && rect.Right > rect.Left && rect.Bottom > rect.Top)
        {
            // Shell v4 doesn't guarantee WM_CONTEXTMENU coordinates. Keep them
            // only when corroborated; otherwise use the middle of the icon.
            if (validPoint && x >= rect.Left && x < rect.Right && y >= rect.Top && y < rect.Bottom)
            {
                anchor = (x, y);
                return TrayActivation.Show;
            }
            int centerX = (int)(rect.Left + ((long)rect.Right - rect.Left) / 2);
            int centerY = (int)(rect.Top + ((long)rect.Bottom - rect.Top) / 2);
            if (onMonitor(centerX, centerY))
            {
                anchor = (centerX, centerY);
                return TrayActivation.Show;
            }
        }
        if (cursor() is not { } point) return TrayActivation.Ignore;
        anchor = point;
        return TrayActivation.Show;
    }

    internal static TrayBounds Place(int anchorX, int anchorY, uint dpi, TrayBounds work, bool dialog = false)
    {
        int width = Math.Min(work.Width, (int)((dialog ? 420 : Width) * dpi / 96));
        int height = Math.Min(work.Height, (int)((dialog ? 280 : Height) * dpi / 96));
        return new(Math.Clamp(anchorX - width, work.X, work.X + work.Width - width),
            Math.Clamp(anchorY - height, work.Y, work.Y + work.Height - height), width, height);
    }
    internal static string BrowserPath(string serviceDirectory)
    {
        var directory = new DirectoryInfo(Path.GetFullPath(serviceDirectory));
        if (!directory.Name.Equals("Service", StringComparison.OrdinalIgnoreCase) || directory.Parent is null)
            throw new IOException("The installed Service directory is required to open Clover.");
        return Path.Combine(directory.Parent.FullName, "Clover.Browser.exe");
    }
}
