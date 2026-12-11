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
    private bool completed;

    [STAThread]
    public static int Main(string[] args)
    {
        if (args[0] == "devices-dispatch")
        {
            Exception? result = null;
            bool devicesCompleted = false;
            ServiceApplication.Run(async () =>
            {
                try
                {
                    await VerifyDevicesDispatchAsync(args[1]);
                    devicesCompleted = true;
                }
                catch (Exception error) { result = error; }
                finally { Current.Exit(); }
            });
            if (result is not null) { Console.Error.WriteLine(result); return 1; }
            if (!devicesCompleted)
            {
                Console.Error.WriteLine("WinUI exited before Devices dispatcher verification completed.");
                return 1;
            }
            Console.WriteLine("PASS native Devices dispatcher activation, same-window restore, and close/reopen");
            return 0;
        }
        NativeQuitOrdering? app = null;
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Start(_ =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            app = new(args[0], args[1]);
        });
        if (app?.failure is { } error) { Console.Error.WriteLine(error); return 1; }
        if (app is not { completed: true })
        {
            Console.Error.WriteLine($"WinUI exited before {args[0]} verification completed.");
            return 1;
        }
        Console.WriteLine($"PASS native {args[0]} retired overview publication before pairing cleanup");
        return 0;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            Verify();
            completed = true;
        }
        catch (Exception error) { failure = error; }
        finally { Exit(); }
    }

    private static async Task VerifyDevicesDispatchAsync(string directory)
    {
        using var lifetime = new CancellationTokenSource(Deadline);
        var controller = new TrayController(async (ready, ct) =>
        {
            ready();
            await Task.Delay(Timeout.Infinite, ct);
        });
        using var tray = new NativeTrayWindow(controller, new PairingManager(directory));
        var message = typeof(NativeTrayWindow).GetMethod("WindowMessage", Private)!;
        var pairing = (PairingWindow)typeof(NativeTrayWindow).GetField("pairingWindow", Private)!.GetValue(tray)!;
        var window = typeof(PairingWindow).GetField("window", Private)!;
        var icon = typeof(NativeTrayWindow).GetField("iconAdded", Private)!;
        try
        {
            await controller.StartAsync().WaitAsync(lifetime.Token);
            icon.SetValue(tray, true);
            Click();
            Click();
            if (window.GetValue(pairing) is not null) throw new Exception("Devices opened inside the Shell callback rather than on the dispatcher.");
            while (window.GetValue(pairing) is not Window { Content: FrameworkElement { IsLoaded: true } })
                await Task.Delay(20, lifetime.Token);
            var original = (Window)window.GetValue(pairing)!;
            var popup = typeof(NativeTrayWindow).GetField("popup", Private)!.GetValue(tray)!;
            var popupWindow = (Window)popup.GetType().GetProperty("Window", Private)!.GetValue(popup)!;
            if (popupWindow.AppWindow.IsVisible) throw new Exception("Opening Devices exposed a second tray window.");
            var presenter = (Microsoft.UI.Windowing.OverlappedPresenter)original.AppWindow.Presenter;
            presenter.Minimize();
            Click();
            while (presenter.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized)
                await Task.Delay(20, lifetime.Token);
            if (!ReferenceEquals(original, window.GetValue(pairing)) || popupWindow.AppWindow.IsVisible)
                throw new Exception("Repeated activation did not restore just the original Devices window.");
            pairing.Close();
            Click();
            Click();
            while (window.GetValue(pairing) is not Window { Content: FrameworkElement { IsLoaded: true } })
                await Task.Delay(20, lifetime.Token);
            if (ReferenceEquals(original, window.GetValue(pairing)) || popupWindow.AppWindow.IsVisible)
                throw new Exception("Reopening Devices did not leave exactly one visible window.");
        }
        finally
        {
            icon.SetValue(tray, false);
            await controller.QuitAsync().WaitAsync(Deadline);
        }

        void Click() => message.Invoke(tray, [(nint)0, TrayPolicy.CallbackMessage, (nuint)0,
            (nint)((TrayPolicy.IconId << 16) | 0x0400)]);
    }

    private void Verify()
    {
        var pairing = new PairingManager(directory);
        var surface = pairing.OpenDeviceOverview();
        using var overview = new TrayDeviceOverview(surface, () => []);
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
    }
}
