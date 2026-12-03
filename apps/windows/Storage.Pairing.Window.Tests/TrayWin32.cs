using System.Text;
using System.Runtime.InteropServices;

namespace Storage.Service;

// Only the native boundary is substituted. Send the same WM_COMMAND/WM_CLOSE messages to the real window procedure.
internal static class TrayWin32
{
    internal struct Point { public int X, Y; }
    internal readonly record struct Rect(int Left, int Top, int Right, int Bottom);
    [StructLayout(LayoutKind.Sequential)]
    internal struct DrawItem { internal uint Type, Id, ItemId, Action, State; internal nint Hwnd, DC; internal Rect Rect; internal nuint Data; }
    internal struct MonitorInfo { public uint Size; public Rect Work; }
    internal struct WindowClass
    {
        public uint Size;
        public nint Proc, Instance, Cursor, Icon, SmallIcon, Background;
        public string Name;
    }
    internal struct Message { public nint Hwnd; public uint Id; public nuint WParam; }
    internal delegate nint WindowProc(nint window, uint message, nuint wParam, nint lParam);
    private sealed record Control(string Kind, string Text, int Id, uint Style, bool Enabled = true, int SelectedIndex = -1);
    private static readonly Dictionary<nint, Control> Controls = [];
    private static int next;
    private static WindowProc? dispatch;
    private static nint focus;
    internal static nint Window { get; private set; }
    internal static void Click(string text)
    {
        Invoke(ButtonHandle(text));
    }
    internal static nint ButtonHandle(string text) => Controls.Single(x => x.Value.Kind == "Button" && x.Value.Text == text).Key;
    internal static void Invoke(nint handle) => dispatch!(Window, 0x0111,
        Controls.TryGetValue(handle, out var control) ? (ushort)control.Id : 0u, handle);
    internal static bool ButtonFocused(string text) => ButtonHandle(text) == focus;
    internal static bool HasStyle(string text, uint mask, uint style) => (Controls[ButtonHandle(text)].Style & mask) == style;
    internal static bool ListHasStyle(int id, uint style) => (Controls.Values.Single(c => c.Id == id).Style & style) == style;
    internal static (string? Text, int Strokes, bool Focused) DrawRow(int id, uint index)
    {
        PaintText = null;
        PaintStrokes = 0;
        PaintFocused = false;
        var item = new DrawItem { Hwnd = Controls.Single(c => c.Value.Id == id).Key, ItemId = index, State = 0x11, Rect = new(0, 0, 146, 40) };
        nint data = Marshal.AllocHGlobal(Marshal.SizeOf<DrawItem>());
        try
        {
            Marshal.StructureToPtr(item, data, false);
            if (dispatch!(Window, 0x002b, (nuint)id, data) == 0) throw new Exception("Device row was not drawn");
            return (PaintText, PaintStrokes, PaintFocused);
        }
        finally { Marshal.FreeHGlobal(data); }
    }
    private static string? PaintText;
    private static int PaintStrokes;
    private static bool PaintFocused;
    internal static bool Press(Pairing.PairingWindow window, nuint key)
    {
        var message = new Message { Hwnd = focus == 0 ? Window : focus, Id = 0x0100, WParam = key };
        return window.HandleMessage(ref message);
    }
    internal static void Close() => dispatch!(Window, 0x0010, 0, 0);
    internal static bool HasText(string text) => Controls.Values.Any(c => c.Text.Contains(text, StringComparison.Ordinal));
    internal static bool Disabled(string text) => !Controls.Values.Single(c => c.Text == text).Enabled;
    internal static void EnterText(int id, string text) => SetWindowText(Controls.Single(c => c.Value.Id == id).Key, text);
    internal static void Select(int id, int index)
    {
        nint handle = Controls.Single(c => c.Value.Id == id).Key;
        SendMessage(handle, 0x0186, (nuint)index, 0);
        dispatch!(Window, 0x0111, (nuint)(0x10000 | id), handle); // LBN_SELCHANGE
    }
    internal static bool ListFocused(int id) => Controls.TryGetValue(focus, out var control) && control.Id == id;
    internal static nint GetModuleHandle(string? name) => 1;
    internal static nint LoadCursor(nint module, nint id) => 1;
    internal static int RegisterClassEx(ref WindowClass windowClass)
    {
        dispatch = System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<WindowProc>(windowClass.Proc);
        return 1;
    }
    internal static void UnregisterClass(string name, nint instance) => dispatch = null;
    internal static nint MonitorFromPoint(Point point, int flags) => 1;
    internal static bool GetMonitorInfo(nint monitor, ref MonitorInfo info)
    {
        info.Work = new Rect(0, 0, 1920, 1080);
        return true;
    }
    internal static nint CreateWindowEx(uint extended, string kind, string text, uint style, int x, int y,
        int width, int height, nint parent, nint id, nint instance, nint parameters)
    {
        nint handle = ++next;
        if (parent == 0) Window = handle;
        else Controls[handle] = new Control(kind, text, (int)id, style);
        return handle;
    }
    internal static void DestroyWindow(nint handle)
    {
        if (handle == Window) { Window = focus = 0; Controls.Clear(); }
        else Controls.Remove(handle);
    }
    internal static bool IsChild(nint parent, nint child) => parent == Window && Controls.ContainsKey(child);
    internal static void EnableWindow(nint handle, bool enabled) => Controls[handle] = Controls[handle] with { Enabled = enabled };
    internal static bool IsWindowEnabled(nint handle) => Controls.TryGetValue(handle, out var control) && control.Enabled;
    internal static void SetWindowText(nint handle, string text) => Controls[handle] = Controls[handle] with { Text = text };
    internal static void GetWindowText(nint handle, StringBuilder text, int capacity) => text.Append(Controls[handle].Text);
    internal static nint GetFocus() => focus;
    internal static void SetFocus(nint handle) => focus = handle;
    internal static nint GetForegroundWindow() => Window;
    internal static void SetForegroundWindow(nint handle) { }
    internal static void ShowWindow(nint handle, int command) { }
    internal static void DwmSetWindowAttribute(nint handle, int attr, ref int value, int size) { }
    internal static uint GetDpiForWindow(nint handle) => 96;
    internal static bool IsDialogMessage(nint handle, ref Message message) => false;
    internal static void SetTextColor(nint dc, uint color) { }
    internal static void SetBkColor(nint dc, uint color) { }
    internal static uint GetSysColor(int index) => 0;
    internal static nint GetSysColorBrush(int index) => 0;
    internal static void MessageBox(nint handle, string text, string title, uint type) => throw new Exception(text);
    internal static nint DefWindowProc(nint handle, uint message, nuint wParam, nint lParam) => 0;
    internal static void SetWindowPos(nint handle, nint after, int x, int y, int width, int height, uint flags) { }
    internal static void InvalidateRect(nint handle, nint rect, bool erase) { }
    internal static nint CreateFont(int height, int width, int esc, int orientation, int weight, uint italic,
        uint underline, uint strike, uint charset, uint output, uint clip, uint quality, uint family, string face) => 1;
    internal static void DeleteObject(nint handle) { }
    internal static nint SendMessage(nint handle, uint message, nuint wParam, nint lParam)
    {
        if (message == 0x00f5) Invoke(handle);
        if (message == 0x0188) return Controls[handle].SelectedIndex;
        if (message == 0x0186) Controls[handle] = Controls[handle] with { SelectedIndex = (int)wParam };
        return 0;
    }
    internal static nint SendText(nint handle, uint message, nuint wParam, string text) => 0;
    internal static nint BeginPaint(nint handle, out int paint) { paint = 0; return 0; }
    internal static void EndPaint(nint handle, ref int paint) { }
    internal static bool GetClientRect(nint handle, out Rect rect) { rect = default; return false; }
    internal static void FillRect(nint dc, ref Rect rect, nint brush) { }
    internal static nint GetStockObject(int index) => 0;
    internal static nint CreateSolidBrush(uint color) => 1;
    internal static nint CreatePen(int style, int width, uint color) => 1;
    internal static nint SelectObject(nint dc, nint handle) => 1;
    internal static int SetBkMode(nint dc, int mode) => 1;
    internal static void DrawText(nint dc, string text, int count, ref Rect rect, uint flags) => PaintText = text;
    internal static void DrawFocusRect(nint dc, ref Rect rect) => PaintFocused = true;
    internal static void MoveToEx(nint dc, int x, int y, nint old) { }
    internal static void LineTo(nint dc, int x, int y) => PaintStrokes++;
    internal static void RoundRect(nint dc, int left, int top, int right, int bottom, int width, int height) => PaintStrokes++;
}
