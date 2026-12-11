# Portable tray behavior and native adapter checks

Run from the repository root after sourcing `/opt/data/tools/storage-env.sh`:

```sh
export DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1
dotnet run --project apps/windows/Clover.Tray.Tests/Clover.Tray.Tests.csproj
node --test apps/windows/Clover.Tray.Tests/native-contract.test.mjs
dotnet build apps/windows/Clover.Service -p:OutputType=Library -p:WindowsAppSDKSelfContained=false -p:SelfContained=false -p:PrepareForRunDependsOn=CopyFilesToOutputDirectory -warnaserror
```

`Clover.Tray.Tests.TrayTestSuite.Run(): Task` is run directly by the executable harness. It links the production portable controller, popup placement/activation policy and Shell data layouts without creating Windows handles. The actual Service project is compiled against the real WinUI references separately.

## Test-first record

Each new behavior was exercised failing before the corresponding implementation:

- Start readiness: failed because status stayed Stopped; passed after awaiting real readiness.
- Startup failure/retry: timed out waiting on readiness; passed after racing/observing runner completion.
- Stop/restart serialization: timed out because no drain occurred; passed after cancellation, drain and action gating.
- Quit during startup: timed out because quit waited behind uncancelled startup; passed after terminal quit cancels before waiting and awaits disposal.
- OS session ending: the native source guard rejected a posted asynchronous quit; the new controller boundary was initially missing. The bounded synchronous boundary now waits for cancellation/disposal before returning success and reports an expired budget without claiming completion.
- Live runner failure: timed out waiting for Error; passed after immediate observation and change notification.
- Shell v4 unpacking: failed signed anchor/id assertion; passed after packed callback decoding.
- DPI/workarea placement: failed scaled-size assertion; passed after scale and workarea clamping.
- Failed disposal: replacement was incorrectly started; passed after refusing replacement following a cleanup failure.
- The remaining Win64 Shell structures are checked for native size and notification version offset; no owner-drawn control structures are needed.

The three Node checks were red for console OutputType, the missing native adapter, and the old non-STA startup/readiness wiring; they are source/integration guards, not native runtime tests.

## Native acceptance contract

- Hidden Shell receiver class: `Clover.Service.TrayHost`. The visible popup is a separate WinUI window excluded from window switchers.
- Window title: `Clover` (initially hidden).
- Notification callback: `WM_APP + 1` (`0x8001`); icon ID: `1`; `NOTIFYICON_VERSION_4`.
- The compact WinUI popup has two native actions: **Open Clover** and **Quit Clover**. Quit remains protected by a confirmation dialog.
- On Windows, check the tray at 100% and at scaled DPI, including regular and contrast themes. Left-click opens Devices directly. Right-click opens only the popup; two rapid right-clicks must not toggle or reopen it. Check Escape, clicking outside, primary activation with the menu up, and reopening the menu after dismissal.
- The real callback accepts WM_LBUTTONUP, NIN_SELECT and NIN_KEYSELECT for primary activation, and WM_CONTEXTMENU for the menu, with version-4 icon-ID packing. No test-only command-line activation exists.
- Icon content: `Assets/Clover.ico` is embedded in the Service executable and deployed for Explorer and the Clover window; `Assets/Clover.png` is used in the tray header.

Windows native UI, accessibility-provider behavior, notification area appearance, Explorer restart, monitor/DPI transitions and installed shutdown still require actual Windows acceptance. Portable tests and linked-source compilation do not establish those outcomes.
