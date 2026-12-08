namespace Clover.Service.Pairing;

// All UI state is owned by the UI thread. Background callbacks are posted and generation-checked.
internal sealed partial class PairingWindowController(PairingManager pairing, IPairingView view, Action<Action> post,
    Func<bool> running, Func<PairingMode, IReadOnlyList<PairingEndpoint>>? endpointInventory = null,
    TimeProvider? timeProvider = null) : IDisposable
{
    private const string UncertainNotice = "Pairing could not be confirmed. Check the paired-device lists on both devices before trying again.";
    private bool open, disposed;
    private int generation;
    private CancellationTokenSource? attempt;
    private bool pairingUncertain;

    internal void Open()
    {
        if (open || disposed || !running()) return;
        open = true;
        ShowDevices();
    }

    private bool Current(int page) => open && page == generation && running();
    private void Page(string title, string help)
    {
        ResetPage();
        view.ShowWorkflow(title, help);
    }

    private void ResetPage()
    {
        generation++;
        devicesPage = null;
    }

    private IPairingControl Button(string text, Action action, PairingArea area = PairingArea.Commands, bool primary = false) =>
        view.Button(text, OnCurrentPage(action), area, primary);

    private Action OnCurrentPage(Action action)
    {
        int page = generation;
        return () => { if (Current(page)) action(); };
    }

    private void CancelPairing()
    {
        if (attempt is null) return;
        attempt.Cancel();
        ShowDevices();
    }

    internal void Close()
    {
        if (!open) return;
        open = false;
        ResetPage();
        attempt?.Cancel();
        connectionPeer = null;
        view.Clear();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Close();
    }
}
