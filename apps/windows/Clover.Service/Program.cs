using System.Runtime.Versioning;
using Clover.Service.Pairing;
namespace Clover.Service;
internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows()) { Console.Error.WriteLine("Clover requires Windows."); return 2; }
        string executable = Environment.ProcessPath!;
        Velopack.VelopackApp.Build().SetAutoApplyOnStartup(false)
            .OnAfterInstallFastCallback(_ => WindowsStartup.RepairLegacyRegistration(executable))
            .OnAfterUpdateFastCallback(_ => WindowsStartup.RepairLegacyRegistration(executable))
            .OnBeforeUpdateFastCallback(_ => ServiceLifetime.StopBundled(executable))
            .OnBeforeUninstallFastCallback(_ =>
            {
                try { ServiceLifetime.StopBundled(executable); }
                finally { WindowsStartup.Remove(executable); }
            }).Run();
        return RunWindows(args, executable);
    }
    [SupportedOSPlatform("windows")]
    private static int RunWindows(string[] args, string executable)
    {
        try
        {
            if (args is ["--stop"]) { ServiceLifetime.StopBundled(executable); return 0; }
            if (args.Length != 0) throw new ArgumentException("Usage: Clover.Service [--stop]");
            using var singleton = new Mutex(true, ServiceLifetime.HostMutexName, out bool owns);
            if (!owns) { Console.Error.WriteLine("Clover is already running for this user."); return 3; }
            using var stopEvent = new EventWaitHandle(false, EventResetMode.ManualReset, ServiceLifetime.StopEventName(executable));
            string pairingDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Everyonesoftware", "Clover", "pairing");
            var pairing = new PairingManager(pairingDirectory);
            using var overview = new TrayDeviceOverview(pairing.OpenDeviceOverview(), () => pairing.List(out _), pairingDirectory);
            var controller = new TrayController((ready, ct) => RunAvailabilityAsync(pairing.PairedLan, overview, ready, ct));
            using var tray = new NativeTrayWindow(controller, pairing, overview);
            var stopRegistration = ThreadPool.RegisterWaitForSingleObject(stopEvent, (_, _) => tray.RequestQuit(), null, Timeout.Infinite, true);
            try
            {
                return ServiceApplication.Run(tray);
            }
            finally
            {
                overview.SignalRetirement();
                stopRegistration.Unregister(null);
                controller.QuitAsync().GetAwaiter().GetResult();
                singleton.ReleaseMutex();
            }
        }
        catch (Exception error) { Console.Error.WriteLine(error.Message); return 1; }
    }

    private static async Task RunAvailabilityAsync(PairedLanService pairedLan, TrayDeviceOverview overview,
        Action ready, CancellationToken ct)
    {
        using var life = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task recovery = overview.RunAsync(life.Token);
        Task lan = pairedLan.RunServiceAsync(ready, life.Token);
        await Task.WhenAny(lan, recovery).ConfigureAwait(false);
        await life.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(lan, recovery).ConfigureAwait(false);
    }
}
