using System.Reflection;
using Clover.Service;
using Clover.Service.Pairing;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

// Run via native-quit-ordering.targets in an isolated publish of the real Service.
internal sealed partial class NativeQuitOrdering(string entry, string directory) : Application
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(8);
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private Exception? failure;

    [STAThread]
    public static int Main(string[] args)
    {
        NativeQuitOrdering? app = null;
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Start(_ =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            app = new(args[0], args[1]);
        });
        if (app?.failure is { } error) { Console.Error.WriteLine(error); return 1; }
        return app is null ? 1 : 0;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try { Verify(); }
        catch (Exception error) { failure = error; }
        finally { Exit(); }
    }

    private void Verify()
    {
        var pairing = new PairingManager(directory);
        var surface = pairing.OpenDeviceOverview();
        using var overview = new TrayDeviceOverview(surface, () => [], directory);
        var drainStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDrain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = new TrayController(async (ready, ct) =>
        {
            using var stop = ct.Register(() => drainStarted.TrySetResult());
            var worker = overview.RunAsync(ct);
            ready();
            try { await worker.ConfigureAwait(false); }
            finally { await releaseDrain.Task.WaitAsync(Deadline).ConfigureAwait(false); }
        });
        if (entry == "session-end") releaseDrain.SetResult(); // This entry must wait for the worker.
        using var tray = new NativeTrayWindow(controller, pairing, overview);
        // No Initialize(): do not register an Explorer icon or app notifications.
        // The shipping Quit handler, Refresh and pairing gate are still exercised.
        controller.StartAsync().WaitAsync(Deadline).GetAwaiter().GetResult();
        var foregroundGate = typeof(PairedLanService).GetField("foregroundGate", Private)!.GetValue(pairing.PairedLan)!;
        var isRetired = typeof(WindowsDeviceOverview).GetProperty("IsRetired", Private)!;
        var windowMessage = typeof(NativeTrayWindow).GetMethod("WindowMessage", Private)!;
        using var held = new ManualResetEventSlim();
        using var entering = new ManualResetEventSlim();
        Thread sta = Thread.CurrentThread;
        bool Retired() => (bool)isRetired.GetValue(surface)!;
        var observe = Task.Run(() =>
        {
            lock (foregroundGate)
            {
                if (Retired()) throw new Exception("Fixture overview retired before Quit.");
                held.Set();
                if (!entering.Wait(Deadline) || !SpinWait.SpinUntil(
                    () => (sta.ThreadState & ThreadState.WaitSleepJoin) != 0, Deadline))
                    throw new Exception("Quit did not reach the held pairing cleanup gate.");
                if (!Retired()) throw new Exception($"{entry} entered pairing cleanup before retiring overview publication.");
            }
        });
        try
        {
            if (!held.Wait(Deadline)) throw new Exception("Could not hold the pairing cleanup gate.");
            bool retiredBeforeDispatch = false;
            entering.Set();
            switch (entry)
            {
                case "confirmed-quit": // The shared entry called by the confirmed tray dialog and updater.
                    typeof(NativeTrayWindow).GetMethod("BeginQuit", Private)!.Invoke(tray, null);
                    break;
                case "stop-request":
                    tray.RequestQuit();
                    retiredBeforeDispatch = Retired();
                    windowMessage.Invoke(tray, [(nint)0, 0x8002u, (nuint)0, (nint)0]);
                    break;
                case "session-end":
                    windowMessage.Invoke(tray, [(nint)0, 0x0016u, (nuint)1, (nint)0]);
                    break;
                default: throw new ArgumentException(entry);
            }
            observe.WaitAsync(Deadline).GetAwaiter().GetResult();
            if (entry == "stop-request" && !retiredBeforeDispatch)
                throw new Exception("The installation stop request waited for the tray dispatcher to retire publication.");
            drainStarted.Task.WaitAsync(Deadline).GetAwaiter().GetResult();
            if (entry == "session-end" ? controller.Status != TrayStatus.Stopped : controller.Status != TrayStatus.Stopping)
                throw new Exception("Quit used the wrong drain behavior for this entry.");
        }
        finally
        {
            releaseDrain.TrySetResult();
            controller.QuitAsync().WaitAsync(Deadline).GetAwaiter().GetResult();
        }
        if (controller.Status != TrayStatus.Stopped) throw new Exception("Quit failed to drain the overview worker.");
        Console.WriteLine($"PASS native {entry} retired overview publication before pairing cleanup");
    }
}
