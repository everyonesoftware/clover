using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Runtime.Versioning;
namespace Clover.Client;
[SupportedOSPlatform("windows")]
public static class ServiceLifetime
{
    // Presence is NOT health: a stopped/starting tray host still owns this mutex.
    public static bool IsHostPresent()
    {
        try
        {
            if (!Mutex.TryOpenExisting("Local\\" + WindowsPeers.PipeName.Replace('\\', '.'), out var host)) return false;
            host.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException) { return true; } // Inaccessible is not proof of absence.
    }
    public static string StopEventName(string executable) => "Local\\Clover.Stop." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(executable).ToUpperInvariant())));
    // Same-user shutdown only; never grants repository access or accepts wire commands.
    public static void StopBundled(string executable)
    {
        try { using var signal = EventWaitHandle.OpenExisting(StopEventName(executable)); signal.Set(); }
        catch (WaitHandleCannotBeOpenedException) { return; }
        using var own = Process.GetCurrentProcess();
        foreach (var process in Process.GetProcessesByName("Clover.Service"))
        {
            using (process)
            {
                try
                {
                    if (process.Id == Environment.ProcessId || process.SessionId != own.SessionId) continue;
                    using var handle = process.SafeHandle;
                    if (InspectPath(handle).Equals(Path.GetFullPath(executable), StringComparison.OrdinalIgnoreCase) && !process.WaitForExit(10000))
                        throw new IOException("Bundled Clover Service did not stop gracefully.");
                }
                catch (InvalidOperationException) { } // Process exited during inspection.
                catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 5) { } // Another user's inaccessible process is not ours.
            }
        }
    }
    private static string InspectPath(Microsoft.Win32.SafeHandles.SafeProcessHandle handle) => WindowsPeers.Inspect(handle).ExecutablePath;
}
