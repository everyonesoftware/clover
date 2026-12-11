using Clover.Service;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Clover.Tray.Tests;

public static class TrayTestSuite
{
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    public static Task Main() => Run();
    public static async Task Run()
    {
        await StartReportsReadiness();
        Console.WriteLine("PASS StartReportsReadiness");
        await StartupFailureAllowsRetry();
        Console.WriteLine("PASS StartupFailureAllowsRetry");
        await StopDrainsBeforeRestart();
        Console.WriteLine("PASS StopDrainsBeforeRestart");
        await QuitCancelsStartupAndAwaitsDisposal();
        Console.WriteLine("PASS QuitCancelsStartupAndAwaitsDisposal");
        await SessionEndDrainsBeforeReturning();
        Console.WriteLine("PASS SessionEndDrainsBeforeReturning");
        SessionEndDrainsWithoutPumpingContext(whileStarting: false);
        Console.WriteLine("PASS SessionEndDrainsWithoutPumpingContext (running)");
        SessionEndDrainsWithoutPumpingContext(whileStarting: true);
        Console.WriteLine("PASS SessionEndDrainsWithoutPumpingContext (starting)");
        await SessionEndHasABoundedDeadline();
        Console.WriteLine("PASS SessionEndHasABoundedDeadline");
        await RunnerFaultIsObservedWithoutAnotherAction();
        Console.WriteLine("PASS RunnerFaultIsObservedWithoutAnotherAction");
        await UnexpectedCleanExitIsReportedAsError();
        Console.WriteLine("PASS UnexpectedCleanExitIsReportedAsError");
        VersionFourCallbackPreservesSignedAnchors();
        Console.WriteLine("PASS VersionFourCallbackPreservesSignedAnchors");
        PrimaryActivationOpensDevices();
        Console.WriteLine("PASS PrimaryActivationOpensDevices");
        ContextActivationShowsOnlyOneMenu();
        Console.WriteLine("PASS ContextActivationShowsOnlyOneMenu");
        MissingCallbackAnchorUsesIconCenterBeforeCursor();
        Console.WriteLine("PASS MissingCallbackAnchorUsesIconCenterBeforeCursor");
        PopupFitsNegativeMonitorAndDpi();
        Console.WriteLine("PASS PopupFitsNegativeMonitorAndDpi");
        StartupTargetsInstalledServiceOnly();
        Console.WriteLine("PASS StartupTargetsInstalledServiceOnly");
        StartupUncheckAfterExternalRemoval();
        Console.WriteLine("PASS StartupUncheckAfterExternalRemoval");
        StartupDuplicateEnable();
        Console.WriteLine("PASS StartupDuplicateEnable");
        if (OperatingSystem.IsWindows())
        {
            StopOnlySignalsExactInstallation();
            Console.WriteLine("PASS StopOnlySignalsExactInstallation (Windows named event)");
            StartupRegistrationRoundTrip();
            Console.WriteLine("PASS StartupRegistrationRoundTrip (Windows registry)");
        }
        await DisposalFailurePreventsReplacement();
        Console.WriteLine("PASS DisposalFailurePreventsReplacement");
        NativeStructuresMatchWindowsAbi();
        Console.WriteLine("PASS NativeStructuresMatchWindowsAbi");
    }
    [SupportedOSPlatform("windows")]
    private static void StopOnlySignalsExactInstallation()
    {
        string scratch = Path.Combine(Path.GetTempPath(), "Clover test " + Guid.NewGuid().ToString("N"));
        string target = Path.Combine(scratch, "first", "Clover.Service.exe");
        string other = Path.Combine(scratch, "second", "Clover.Service.exe");
        using var targetEvent = new EventWaitHandle(false, EventResetMode.ManualReset, ServiceLifetime.StopEventName(target));
        using var otherEvent = new EventWaitHandle(false, EventResetMode.ManualReset, ServiceLifetime.StopEventName(other));
        ServiceLifetime.StopBundled(target.ToUpperInvariant());
        Check(targetEvent.WaitOne(0), "the same Windows path is signaled independent of case");
        Check(!otherEvent.WaitOne(0), "a separate installation remains untouched");
    }

    private static void StartupTargetsInstalledServiceOnly()
    {
        string root = Path.Combine(Path.GetTempPath(), "Clover test " + Guid.NewGuid().ToString("N"));
        string executable = Path.Combine(root, "current", "Service", "Clover.Service.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
        try
        {
            File.WriteAllText(executable, "fixture");
            Check(!WindowsStartup.IsInstalledService(executable), "loose development service cannot register");
            File.WriteAllText(Path.Combine(root, "Update.exe"), "fixture");
            Check(WindowsStartup.IsInstalledService(executable), "installed current service is eligible");
            Check(!WindowsStartup.IsInstalledService(Path.Combine(root, "current", "Other.exe")), "Only the exact Clover service is a startup target");
            Check(WindowsStartup.Command(executable) == $"\"{executable}\"", "command quotes the installed service and passes no arguments");
        }
        finally { Directory.Delete(root, recursive: true); }
    }
    [SupportedOSPlatform("windows")]
    private static void StartupRegistrationRoundTrip()
    {
        // Exercise the real registry operations without making CI's next sign-in launch anything.
        string path = @"Software\CloverStartupTest-" + Guid.NewGuid().ToString("N");
        string service = @"C:\Test Clover\current\Service\Clover.Service.exe";
        string other = @"C:\Other Clover\current\Service\Clover.Service.exe";
        try
        {
            using (var key = Registry.CurrentUser.CreateSubKey(path))
            {
                Check(!WindowsStartup.IsRegistered(key, service), "startup is off before an explicit toggle");
                WindowsStartup.SetEnabled(key, service, true);
                Check(key.GetValueKind(WindowsStartup.ValueName) == RegistryValueKind.String, "registration is a literal command");
            }
            using var reopened = Registry.CurrentUser.OpenSubKey(path, writable: true)!;
            Check(WindowsStartup.IsRegistered(reopened, service), "registration survives reopening the key");
            try { WindowsStartup.SetEnabled(reopened, other, true); throw new Exception("different installation overwrote startup"); }
            catch (IOException) { }
            WindowsStartup.SetEnabled(reopened, other, false);
            Check(WindowsStartup.IsRegistered(reopened, service), "disabling preserves another installation's entry");
            WindowsStartup.Remove(reopened, other);
            Check(WindowsStartup.IsRegistered(reopened, service), "uninstall preserves another installation's entry");
            WindowsStartup.SetEnabled(reopened, service, false);
            Check(reopened.GetValue(WindowsStartup.ValueName) is null, "disabling removes the matching registration");
            WindowsStartup.SetEnabled(reopened, service, true);
            WindowsStartup.Remove(reopened, service);
            Check(reopened.GetValue(WindowsStartup.ValueName) is null, "uninstall removes the matching registration");
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(path, throwOnMissingSubKey: false); }
    }
    private static void StartupUncheckAfterExternalRemoval()
    {
        string service = Path.Combine(Path.GetTempPath(), "Clover.Service.exe");
        object? entry = WindowsStartup.Command(service);
        entry = null; // Another writer removes the entry after the tray showed it checked.
        WindowsStartup.SetEnabled(service, false, () => entry, value => entry = value, () => entry = null);
        Check(entry is null, "unchecking after external removal must not recreate the startup entry");
    }
    private static void StartupDuplicateEnable()
    {
        string service = Path.Combine(Path.GetTempPath(), "Clover.Service.exe");
        object? entry = null;
        void Enable() => WindowsStartup.SetEnabled(service, true, () => entry, value => entry = value, () => entry = null);
        Enable();
        Enable();
        Check(Equals(entry, WindowsStartup.Command(service)), "enabling twice must leave startup enabled");
    }
    private static async Task SessionEndDrainsBeforeReturning()
    {
        var draining = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool disposed = false;
        var controller = new TrayController(async (ready, token) =>
        {
            ready();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { draining.SetResult(); await release.Task; disposed = true; }
        });
        await controller.StartAsync();
        var boundary = Task.Run(() => controller.EndSession(TimeSpan.FromSeconds(3)));
        await draining.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check(!boundary.IsCompleted && !disposed, "OS session handler must retain control until service disposal");
        release.SetResult();
        Check(await boundary && disposed && controller.Status == TrayStatus.Stopped, "OS session handler drains before returning success");
    }
    private static void SessionEndDrainsWithoutPumpingContext(bool whileStarting)
    {
        var budget = TimeSpan.FromSeconds(2);
        var context = new QueuedSynchronizationContext();
        var previous = SynchronizationContext.Current;
        bool disposed = false;
        var controller = new TrayController(async (ready, token) =>
        {
            if (!whileStarting) ready();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { disposed = true; }
        });

        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            var start = controller.StartAsync();
            if (!whileStarting) context.PumpUntil(start, budget);
            Check(controller.Status == (whileStarting ? TrayStatus.Starting : TrayStatus.Running), "service reached the requested pre-shutdown state");

            // Like WM_ENDSESSION, this blocks the same thread that started the controller.
            Check(controller.EndSession(budget) && disposed && controller.Status == TrayStatus.Stopped,
                $"Session end from {(whileStarting ? "Starting" : "Running")} must drain without pumping the UI context");
            Check(start.Wait(budget) && start.Result, "session end must also release the startup action");
        }
        finally
        {
            // Pump only for cleanup so a failing test can release captured continuations.
            try { context.PumpUntil(controller.QuitAsync(), budget); }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
        }
    }

    private sealed class QueuedSynchronizationContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> pending = new();
        public override void Post(SendOrPostCallback callback, object? state) => pending.Enqueue((callback, state));

        public void PumpUntil(Task task, TimeSpan budget)
        {
            if (!SpinWait.SpinUntil(() =>
                {
                    if (task.IsCompleted) return true;
                    if (pending.TryDequeue(out var work)) work.Callback(work.State);
                    return task.IsCompleted;
                }, budget)) throw new TimeoutException("Timed out pumping the test synchronization context");
            task.GetAwaiter().GetResult();
        }
    }

    private static async Task SessionEndHasABoundedDeadline()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = new TrayController(async (ready, token) =>
        {
            using var registration = token.Register(() => cancelled.TrySetResult());
            ready();
            await release.Task; // Simulate native work that cannot stop immediately.
        });
        await controller.StartAsync();
        Check(!controller.EndSession(TimeSpan.Zero), "expired shutdown budget must not claim a completed drain");
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check(!await controller.StartAsync(), "session end remains terminal even when the drain budget expires");
        release.SetResult();
        await controller.QuitAsync().WaitAsync(TimeSpan.FromSeconds(2));
    }
    private static void NativeStructuresMatchWindowsAbi()
    {
        if (IntPtr.Size == 8)
        {
            Check(Marshal.SizeOf<TrayWin32.NotifyIcon>() == 976, "NOTIFYICONDATAW v4 size");
            Check(Marshal.OffsetOf<TrayWin32.NotifyIcon>(nameof(TrayWin32.NotifyIcon.Version)) == 816, "NOTIFYICONDATAW uVersion offset");
            Check(Marshal.SizeOf<TrayWin32.IconIdentifier>() == 40, "NOTIFYICONIDENTIFIER size");
            Check(Marshal.SizeOf<TrayWin32.WindowClass>() == 80, "WNDCLASSEXW size");
        }
    }
    private static async Task DisposalFailurePreventsReplacement()
    {
        int starts = 0;
        var controller = new TrayController(async (ready, token) =>
        {
            starts++; ready();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { throw new IOException("native disposal failed"); }
        });
        await controller.StartAsync();
        await controller.RestartAsync();
        Check(starts == 1 && controller.Status == TrayStatus.Error, "failed disposal must block a replacement core");
        Check(controller.Error == "native disposal failed", "retain cleanup failure");
        await controller.QuitAsync();
    }
    private static void PopupFitsNegativeMonitorAndDpi()
    {
        var work = new TrayBounds(-1920, -120, 1920, 1080);
        var bounds = TrayPolicy.Place(-5, 955, 144, work);
        Check(bounds.Width == 465 && bounds.Height == 162, "WinUI popup scales its compact 310x108 viewport at 150 percent DPI");
        Check(bounds.X >= work.X && bounds.Y >= work.Y && bounds.X + bounds.Width <= 0 && bounds.Y + bounds.Height <= 960, "popup remains inside workarea");
        var small = TrayPolicy.Place(0, 0, 192, new(0, 0, 200, 100));
        Check(small == new TrayBounds(0, 0, 200, 100), "small workarea clamps dimensions and origin");
        var dialog = TrayPolicy.Place(-5, 955, 144, work, dialog: true);
        Check(dialog == new TrayBounds(-635, 535, 630, 420), "quit confirmation gets a larger, work-area-clamped viewport at the same DPI");
    }
    private static void VersionFourCallbackPreservesSignedAnchors()
    {
        var decoded = TrayPolicy.Decode(unchecked((nuint)((uint)(ushort)-1400 | ((uint)(ushort)-80 << 16))), (nint)(0x0401 | (1 << 16)));
        Check(decoded == (0x0401, 1, -1400, -80), "version4 callback splits notification/id and signed coordinates");
    }
    private static void PrimaryActivationOpensDevices()
    {
        foreach (int code in new[] { 0x0400, 0x0401, 0x0202 })
        {
            Check(ActivateTray(code, -86, -28) == (TrayActivation.OpenClover, (-86, -28)), "primary activation must open Clover at the Shell anchor, not the context menu");
            Check(ActivateTray(code, -86, -28, visible: true, recentContext: true).Action == TrayActivation.OpenClover, "primary activation must open Clover even with the context menu visible");
        }
    }

    private static (TrayActivation Action, (int X, int Y) Anchor) ActivateTray(int code, int x, int y,
        bool visible = false, bool blocked = false, bool valid = true, bool hasCursor = true, bool recentContext = false)
    {
        var packed = unchecked((nuint)((uint)(ushort)x | ((uint)(ushort)y << 16)));
        var action = TrayPolicy.Activate(packed, code | (1 << 16), visible, blocked,
            (_, _) => valid, () => valid && x != -1 ? (-96, -38, -76, -18) : null,
            () => hasCursor ? (-70, -20) : null, out var anchor, recentContext);
        return (action, anchor);
    }

    private static void ContextActivationShowsOnlyOneMenu()
    {
        var work = new TrayBounds(-1920, -1200, 1920, 1160);
        var expected = TrayPolicy.Place(-70, -20, 144, work);
        const int contextMenu = 0x007b;
        var (action, anchor) = ActivateTray(contextMenu, -86, -28);
        Check(action == TrayActivation.Show && anchor == (-86, -28), "context activation uses the signed Shell point");
        Check(ActivateTray(contextMenu, -86, -28, visible: true).Action == TrayActivation.Ignore, "a second context callback must not toggle the open menu");
        Check(ActivateTray(contextMenu, -86, -28, recentContext: true).Action == TrayActivation.Ignore, "a rapid second callback must not reopen a recently dismissed menu");
        Check(ActivateTray(contextMenu, -86, -28, blocked: true).Action == TrayActivation.Ignore, "confirmation can't be interrupted");
        Check(ActivateTray(0x0206, -86, -28).Action == TrayActivation.Ignore, "raw right double-click must not launch Clover");
        foreach (var fallback in new[] { ActivateTray(contextMenu, -1, -1), ActivateTray(contextMenu, 0, 0, valid: false) })
            Check(fallback.Action == TrayActivation.Show && TrayPolicy.Place(fallback.Anchor.X, fallback.Anchor.Y, 144, work) == expected,
                "context activation uses the cursor when the callback point is unavailable");
        Check(ActivateTray(contextMenu, -1, -1, hasCursor: false).Action == TrayActivation.Ignore, "don't open on another monitor if neither anchor is available");
    }
    private static void MissingCallbackAnchorUsesIconCenterBeforeCursor()
    {
        foreach (int code in new[] { 0x0400, 0x007b, 0x0401, 0x0202 })
        foreach (var callback in new[] { (-1, -1), (200, 300) })
        {
            var packed = unchecked((nuint)((uint)(ushort)callback.Item1 | ((uint)(ushort)callback.Item2 << 16)));
            var action = TrayPolicy.Activate(packed, code | (1 << 16), false, false,
                (x, _) => x < -1 || code == 0x007b, () => (-180, -80, -148, -56),
                () => throw new Exception("Must not consult cursor when the icon geometry is usable"), out var anchor);
            Check(action == (code == 0x007b ? TrayActivation.Show : TrayActivation.OpenClover) && anchor == (-164, -68),
                $"{code:X4}: missing or invalid callback must use icon center on the icon's monitor, not the cursor's monitor");
        }
        var fallback = TrayPolicy.Activate(nuint.MaxValue, 0x1007b, false, false,
            (_, _) => true, () => (-180, -80, -180, -56), () => (1000, 700), out var cursorAnchor);
        Check(fallback == TrayActivation.Show && cursorAnchor == (1000, 700), "unusable icon geometry falls back to the cursor");
    }
    private static async Task RunnerFaultIsObservedWithoutAnotherAction()
    {
        var fail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = new TrayController(async (ready, _) => { ready(); await fail.Task; throw new IOException("pipe listener failed"); });
        controller.Changed += () => { if (controller.Status == TrayStatus.Error) changed.TrySetResult(); };
        await controller.StartAsync();
        fail.SetResult();
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check(controller.Error == "pipe listener failed", "show the actual runner failure");
        await controller.QuitAsync();
    }
    private static async Task UnexpectedCleanExitIsReportedAsError()
    {
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = new TrayController(async (ready, _) => { ready(); await finish.Task; });
        controller.Changed += () => { if (controller.Status == TrayStatus.Error) failed.TrySetResult(); };
        await controller.StartAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Check(controller.Status == TrayStatus.Running, "fixture reached Running before clean exit");
        finish.SetResult();
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check(controller.Error == "Service worker exited unexpectedly.", "unsolicited clean return is a terminal listener error");
        await controller.QuitAsync().WaitAsync(TimeSpan.FromSeconds(2));
    }
    private static async Task QuitCancelsStartupAndAwaitsDisposal()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var draining = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool disposed = false;
        var controller = new TrayController(async (_, token) =>
        {
            entered.SetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { draining.SetResult(); await release.Task; disposed = true; }
        });
        var start = controller.StartAsync();
        await entered.Task;
        Check(!await controller.RestartAsync(), "restart during startup rejected");
        Task quit = controller.QuitAsync();
        await draining.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check(!quit.IsCompleted && !disposed, "quit must wait for disposal");
        release.SetResult(); await quit; await start;
        Check(disposed && controller.Status == TrayStatus.Stopped, "quit completes after disposal");
        Check(!await controller.StartAsync(), "quit is terminal");
    }
    private static async Task StopDrainsBeforeRestart()
    {
        int starts = 0, disposed = 0;
        var draining = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = new TrayController(async (ready, token) =>
        {
            Interlocked.Increment(ref starts); ready();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { draining.TrySetResult(); await release.Task; Interlocked.Increment(ref disposed); }
        });
        await controller.StartAsync();
        Task<bool> restart = controller.RestartAsync();
        await draining.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check(!restart.IsCompleted && starts == 1, "restart must await disposal of the previous core/session");
        Check(!await controller.StartAsync(), "overlapping start rejected");
        Check(!await controller.StopAsync(), "overlapping stop rejected");
        Check(!await controller.RestartAsync(), "overlapping restart rejected");
        release.SetResult(); await restart;
        Check(starts == 2 && disposed == 1, "fresh session only after old disposal");
        await controller.StopAsync();
        Check(controller.Status == TrayStatus.Stopped && disposed == 2, "stop drains and retains controller");
        await controller.StartAsync(); await controller.QuitAsync();
    }
    private static async Task StartupFailureAllowsRetry()
    {
        int attempts = 0;
        var controller = new TrayController(async (ready, token) =>
        {
            if (Interlocked.Increment(ref attempts) == 1) throw new IOException("health failed");
            ready(); await Task.Delay(Timeout.Infinite, token);
        });
        await controller.StartAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Check(controller.Status == TrayStatus.Error, "startup fault must be reported");
        await controller.StartAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Check(controller.Status == TrayStatus.Running && attempts == 2, "retry must initialize a fresh runner");
        await controller.QuitAsync();
    }
    private static async Task StartReportsReadiness()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = new TrayController(async (ready, token) =>
        {
            entered.SetResult();
            await allowReady.Task.WaitAsync(token);
            ready();
            await Task.Delay(Timeout.Infinite, token);
        });
        var startup = controller.StartAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Check(!startup.IsCompleted && controller.Status == TrayStatus.Starting, "a live but not-yet-ready runner cannot advertise Running");
            allowReady.SetResult();
            Check(await startup.WaitAsync(TimeSpan.FromSeconds(2)), "start accepted");
            Check(controller.Status == TrayStatus.Running, "real readiness must report Running");
        }
        finally { await controller.QuitAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
    }
}
