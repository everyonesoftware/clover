using System.Runtime.InteropServices;
using static Storage.Service.TrayWin32;

namespace Storage.Service.Pairing;

internal sealed partial class PairingWindow
{
    private static uint Color(byte r, byte g, byte b) => (uint)(r | (g << 8) | (b << 16));
    private static readonly uint Slate = Color(32, 44, 53), SlateText = Color(234, 243, 248),
        Muted = Color(164, 183, 197), Mint = Color(168, 223, 197), Divider = Color(64, 80, 91),
        Selection = Color(42, 67, 78), Pressed = Color(52, 67, 78),
        DangerText = Color(244, 192, 185), DangerEdge = Color(120, 83, 80);
    private nint deviceBackground;
    private bool highContrast;
    private enum DeviceGlyph { None, Pair, More, Close, Text, Danger }

    [StructLayout(LayoutKind.Sequential)]
    private struct HighContrast { internal uint Size, Flags; internal nint Scheme; }

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadSystemParameters(uint action, uint size, ref HighContrast settings, uint flags);

    private void ReadDevicePalette()
    {
        var settings = new HighContrast { Size = (uint)Marshal.SizeOf<HighContrast>() };
        highContrast = OperatingSystem.IsWindows() &&
            (!ReadSystemParameters(0x0042, settings.Size, ref settings, 0) || (settings.Flags & 1) != 0);
        if (deviceBackground == 0) deviceBackground = CreateSolidBrush(Slate);
        int dark = highContrast ? 0 : 1;
        DwmSetWindowAttribute(hwnd, 20, ref dark, 4);
    }

    private void PaintDevicesBackground(nint dc)
    {
        if (!GetClientRect(hwnd, out var client)) return;
        FillRect(dc, ref client, highContrast ? GetSysColorBrush(5) : deviceBackground);
        var divider = new Rect(Px(182), Px(19), Px(182) + Math.Max(1, Px(1)), Px(309));
        if (highContrast) FillRect(dc, ref divider, GetSysColorBrush(8));
        else PaintFill(dc, ref divider, Divider);
    }

    private nint IconButton(string accessibleName, DeviceGlyph glyph, int x, Action action) =>
        Add("Button", accessibleName, x, 18, 32, 34, 0x0001000b, click: action, glyph: glyph); // WS_TABSTOP | BS_OWNERDRAW

    private void ResizeDeviceRows() => SendMessage(deviceList, 0x01a0, 0, Px(40)); // LB_SETITEMHEIGHT

    private bool DrawDeviceControl(DrawItem draw)
    {
        if (devicesPage is not { } page) return false;
        bool selected = (draw.State & 0x0001) != 0, focused = (draw.State & 0x0010) != 0;
        bool disabled = (draw.State & 0x0004) != 0;
        if (draw.Hwnd == deviceList)
        {
            PaintFill(draw.DC, ref draw.Rect, selected
                ? highContrast ? GetSysColor(13) : Selection
                : highContrast ? GetSysColor(5) : Slate);
            if (draw.ItemId < page.Peers.Count)
            {
                uint ink = highContrast ? GetSysColor(selected ? 14 : 8) : SlateText;
                int iconX = draw.Rect.Left + Px(15), iconY = (draw.Rect.Top + draw.Rect.Bottom) / 2;
                PaintDeviceIcon(draw.DC, iconX, iconY, highContrast ? ink : Mint);
                var name = new Rect(draw.Rect.Left + Px(33), draw.Rect.Top, draw.Rect.Right - Px(5), draw.Rect.Bottom);
                PaintText(draw.DC, page.Peers[(int)draw.ItemId].Name, ref name, ink);
            }
        }
        else
        {
            var button = controls.Find(control => control.Handle == draw.Hwnd && control.Glyph != DeviceGlyph.None);
            if (button is null) return false;
            PaintFill(draw.DC, ref draw.Rect, highContrast ? GetSysColor(selected ? 13 : 5) : selected ? Pressed : Slate);
            uint ink = highContrast ? GetSysColor(disabled ? 17 : selected ? 14 : 8)
                : disabled ? Divider : button.Glyph == DeviceGlyph.Pair || selected || focused ? Mint : Muted;
            if (button.Glyph is DeviceGlyph.Text or DeviceGlyph.Danger)
            {
                bool danger = button.Glyph == DeviceGlyph.Danger;
                uint edge = highContrast ? ink : danger ? DangerEdge : Divider;
                nint pen = CreatePen(0, Math.Max(1, Px(1)), edge);
                if (pen != 0)
                {
                    nint oldPen = SelectObject(draw.DC, pen), oldBrush = SelectObject(draw.DC, GetStockObject(5));
                    RoundRect(draw.DC, draw.Rect.Left, draw.Rect.Top, draw.Rect.Right, draw.Rect.Bottom, Px(7), Px(7));
                    SelectObject(draw.DC, oldBrush);
                    SelectObject(draw.DC, oldPen);
                    DeleteObject(pen);
                }
                var label = new Rect(draw.Rect.Left + Px(6), draw.Rect.Top, draw.Rect.Right - Px(6), draw.Rect.Bottom);
                PaintText(draw.DC, button.Text, ref label, highContrast ? ink : disabled ? Muted : danger ? DangerText : SlateText, center: true);
            }
            else PaintGlyph(draw.DC, (draw.Rect.Left + draw.Rect.Right) / 2, (draw.Rect.Top + draw.Rect.Bottom) / 2, button.Glyph, ink);
        }
        if (focused && (draw.State & 0x0200) == 0) DrawFocusRect(draw.DC, ref draw.Rect); // ODS_NOFOCUSRECT
        return true;
    }

    private void PaintText(nint dc, string text, ref Rect rect, uint ink, bool center = false)
    {
        nint oldFont = SelectObject(dc, bodyFont);
        SetTextColor(dc, ink);
        SetBkMode(dc, 1); // TRANSPARENT
        DrawText(dc, text, -1, ref rect, 0x8824u | (center ? 1u : 0)); // ellipsis, no prefix, single line, vertically centered
        SelectObject(dc, oldFont);
    }

    private void PaintDeviceIcon(nint dc, int x, int y, uint ink)
    {
        // The pairing record carries no platform hint. Use a generic device glyph.
        nint pen = CreatePen(0, Math.Max(1, Px(1)), ink);
        if (pen == 0) return;
        nint oldPen = SelectObject(dc, pen), oldBrush = SelectObject(dc, GetStockObject(5)); // NULL_BRUSH
        RoundRect(dc, x - Px(7), y - Px(7), x + Px(8), y + Px(8), Px(3), Px(3));
        Stroke(dc, x - Px(2), y + Px(4), x + Px(3), y + Px(4));
        SelectObject(dc, oldBrush);
        SelectObject(dc, oldPen);
        DeleteObject(pen);
    }

    private void PaintGlyph(nint dc, int x, int y, DeviceGlyph glyph, uint ink)
    {
        int reach = Px(6);
        if (glyph == DeviceGlyph.More)
        {
            int dot = Math.Max(1, Px(2));
            for (int i = -1; i <= 1; i++)
            {
                int left = x + i * Px(5) - dot / 2;
                var rect = new Rect(left, y - dot / 2, left + dot, y - dot / 2 + dot);
                PaintFill(dc, ref rect, ink);
            }
            return;
        }
        nint pen = CreatePen(0, Math.Max(1, Px(2)), ink);
        if (pen == 0) return;
        nint old = SelectObject(dc, pen);
        if (glyph == DeviceGlyph.Pair)
        {
            Stroke(dc, x - reach, y, x + reach + 1, y);
            Stroke(dc, x, y - reach, x, y + reach + 1);
        }
        else
        {
            Stroke(dc, x - reach, y - reach, x + reach + 1, y + reach + 1);
            Stroke(dc, x - reach, y + reach, x + reach + 1, y - reach - 1);
        }
        SelectObject(dc, old);
        DeleteObject(pen);
    }

    private static void Stroke(nint dc, int x1, int y1, int x2, int y2)
    {
        MoveToEx(dc, x1, y1, 0);
        LineTo(dc, x2, y2);
    }

    private static void PaintFill(nint dc, ref Rect rect, uint color)
    {
        nint brush = CreateSolidBrush(color);
        if (brush == 0) return;
        FillRect(dc, ref rect, brush);
        DeleteObject(brush);
    }
}
