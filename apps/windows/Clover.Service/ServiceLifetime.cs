using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
namespace Clover.Service;
[SupportedOSPlatform("windows")]
internal static class ServiceLifetime
{
    // Keep the pre-removal singleton name so old and new versions cannot own peer state concurrently.
    internal static string HostMutexName => "Local\\LOCAL.Everyonesoftware.Clover.v1." +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(WindowsIdentity.GetCurrent().User!.Value)))[..24];
    public static string StopEventName(string executable) => "Local\\Clover.Stop." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(executable).ToUpperInvariant())));
    // Same-user shutdown only; the signal carries no commands.
    public static void StopBundled(string executable)
    {
        try { using var signal = EventWaitHandle.OpenExisting(StopEventName(executable)); signal.Set(); }
        catch (WaitHandleCannotBeOpenedException) { return; }
        string expected = Path.GetFullPath(executable);
        using var own = Process.GetCurrentProcess();
        foreach (var process in Process.GetProcessesByName("Clover.Service"))
        {
            using (process)
            {
                try
                {
                    if (process.Id == Environment.ProcessId || process.SessionId != own.SessionId) continue;
                    using var handle = process.SafeHandle;
                    if (InspectPath(handle).Equals(expected, StringComparison.OrdinalIgnoreCase) && !process.WaitForExit(10000))
                        throw new IOException("Bundled Clover Service did not stop gracefully.");
                }
                catch (InvalidOperationException) { } // Process exited during inspection.
                catch (Win32Exception e) when (e.NativeErrorCode == 5) { } // Another user's inaccessible process is not ours.
            }
        }
    }

    private static string InspectPath(SafeProcessHandle handle)
    {
        var path = new StringBuilder(32768);
        uint length = (uint)path.Capacity;
        if (!QueryFullProcessImageName(handle, 0, path, ref length)) throw new Win32Exception();
        return path.ToString();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle handle, uint flags, StringBuilder path, ref uint length);
}
