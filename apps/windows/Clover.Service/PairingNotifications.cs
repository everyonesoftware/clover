using System.Runtime.InteropServices;
using Microsoft.Windows.AppNotifications;

namespace Clover.Service;

// This adapter never receives a challenge. Only this process's live in-memory
// handle can open a session; cold activation cannot restore one.
internal sealed class PairingNotifications(Action<Guid> activate) : IDisposable
{
    private const string Prefix = "pairingRequest=";
    private const string Group = "CloverPairing";
    private AppNotificationManager? manager;
    private Guid? displayed;

    internal void Register()
    {
        try
        {
            if (!AppNotificationManager.IsSupported()) return;
            var current = AppNotificationManager.Default;
            current.NotificationInvoked += OnInvoked;
            try { current.Register(); }
            catch { current.NotificationInvoked -= OnInvoked; throw; }
            manager = current;
        }
        catch (Exception failure) { Log(failure); } // Registration is not required for tray networking.
    }

    internal bool Show(Guid handle)
    {
        if (manager is not { } current) return false;
        try
        {
            if (current.Setting != AppNotificationSetting.Enabled) return false;
            string argument = Prefix + handle.ToString("N");
            var notification = new AppNotification($"""
                <toast launch="{argument}"><visual><binding template="ToastGeneric">
                  <text>Clover pairing request</text><text>Open Clover to review the request.</text>
                </binding></visual></toast>
                """) { Group = Group, Tag = handle.ToString("N"), Expiration = DateTimeOffset.UtcNow.AddSeconds(90), ExpiresOnReboot = true };
            current.Show(notification);
            if (notification.Id == 0) return false;
            displayed = handle;
            return true;
        }
        catch (Exception failure) { Log(failure); return false; }
    }

    private void OnInvoked(AppNotificationManager _, AppNotificationActivatedEventArgs args)
    {
        string argument = args.Argument;
        if (argument.StartsWith(Prefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(argument.AsSpan(Prefix.Length), "N", out var handle)) activate(handle);
    }

    internal async void Remove(Guid handle)
    {
        if (manager is not { } current || displayed != handle) return;
        displayed = null;
        try { await current.RemoveByTagAndGroupAsync(handle.ToString("N"), Group); }
        catch (Exception failure) { Log(failure); }
    }

    public void Dispose()
    {
        if (manager is not { } current) return;
        if (displayed is { } handle) Remove(handle);
        manager = null;
        try
        {
            current.NotificationInvoked -= OnInvoked;
            current.Unregister();
        }
        catch (Exception failure) { Log(failure); }
    }

    private static void Log(Exception failure) =>
        Console.Error.WriteLine($"Clover pairing notifications unavailable (0x{failure.HResult:X8}).");

    // Fail closed on the lock screen, the secure consent desktop, or an
    // inaccessible input desktop. The notification itself contains no code.
    internal static bool OnInteractiveDesktop()
    {
        var desktop = OpenInputDesktop(0, false, 1); // DESKTOP_READOBJECTS
        if (desktop == 0) return false;
        try
        {
            var name = new char[64];
            return GetUserObjectInformation(desktop, 2, name, name.Length * sizeof(char), out int length) &&
                length == 8 * sizeof(char) && name.AsSpan(0, 7).SequenceEqual("Default");
        }
        finally { CloseDesktop(desktop); }
    }

    [DllImport("user32.dll")] private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetUserObjectInformation(nint desktop, int index, [Out] char[] name, int length, out int needed);
}
