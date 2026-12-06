using System.Reflection;
using EveryoneSoftware.WindowsCommon;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Clover.Browser; // Shared updater source; no Browser assembly dependency.

namespace Clover.Service.Pairing;

internal sealed class CloverUpdateSettings : IDisposable
{
    private readonly WindowsUpdatesPanel panel;
    private readonly WindowsUpdateController controller;
    private readonly DispatcherQueue dispatcher;
    private bool disposed;

    internal CloverUpdateSettings(ContentControl host, Func<bool> canRestart, Action quit)
    {
        dispatcher = host.DispatcherQueue;
        var assembly = typeof(CloverUpdateSettings).Assembly;
        string version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
            ?? assembly.GetName().Version?.ToString() ?? "unknown";
        panel = new WindowsUpdatesPanel("Clover", version);
        // Use ServiceTheme's normal accent pair even when starting in high contrast.
        panel.SetBadgeColors(ServiceApplication.NormalBrushColor("AccentButtonBackground"),
            ServiceApplication.NormalBrushColor("AccentButtonForeground"));
        var backend = new WindowsUpdateBackend(new WindowsGithubSource(), null, quit);
        controller = new WindowsUpdateController(backend, () => canRestart() ? Task.CompletedTask
            : Task.FromException(new InvalidOperationException("Clover is busy.")));
        panel.CheckRequested += Check;
        panel.DownloadRequested += Download;
        panel.RestartRequested += Restart;
        controller.Changed += OnChanged;
        Render(controller.Status);
        host.Content = panel.View;
    }

    private async void Check(object? sender, EventArgs args) => await controller.CheckAsync();
    private async void Download(object? sender, EventArgs args) => await controller.DownloadAsync();
    private async void Restart(object? sender, EventArgs args) => await controller.RestartAsync();
    private void OnChanged(WindowsUpdateStatus _) => dispatcher.TryEnqueue(() =>
    {
        if (!disposed) Render(controller.Status);
    });

    private void Render(WindowsUpdateStatus state)
    {
        var phase = state.Phase switch
        {
            WindowsUpdatePhase.Idle => UpdatePhase.Idle,
            WindowsUpdatePhase.Checking => UpdatePhase.Checking,
            WindowsUpdatePhase.Current => UpdatePhase.Current,
            WindowsUpdatePhase.Available => UpdatePhase.Available,
            WindowsUpdatePhase.Downloading or WindowsUpdatePhase.Verifying => UpdatePhase.Downloading,
            WindowsUpdatePhase.Ready => UpdatePhase.Ready,
            WindowsUpdatePhase.Restarting => UpdatePhase.Restarting,
            WindowsUpdatePhase.Error => UpdatePhase.Error,
            WindowsUpdatePhase.NotInstalled => UpdatePhase.NotInstalled,
            _ => throw new ArgumentOutOfRangeException(nameof(state))
        };
        string message = phase == UpdatePhase.NotInstalled
            ? "Install Clover using the Windows installer to enable in-app updates. Development builds cannot update."
            : state.Message;
        panel.Render(new(phase, message, state.Version, state.Progress), restartAllowed: phase == UpdatePhase.Ready);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        panel.CheckRequested -= Check;
        panel.DownloadRequested -= Download;
        panel.RestartRequested -= Restart;
        controller.Changed -= OnChanged;
        controller.Dispose();
        panel.Dispose();
    }
}
