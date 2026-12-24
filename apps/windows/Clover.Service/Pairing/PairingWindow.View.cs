using ZXing.Common;

namespace Clover.Service.Pairing;

// The controller owns navigation, operation lifetimes and identity. The view owns native controls.
internal interface IPairingView
{
    void ShowDevices();
    void ShowWorkflow(string title, string help);
    void ClearDetails();
    void AddLocalDeviceRow();
    void ShowLocalDevice();
    void ShowPairedDevice(string name, string hardwareNotice);
    void ShowLearnedDevice(PairedLanDevice device, Action? pair);
    void SetPairedHardware(string notice, DeviceHardware? hardware);
    void SetConnectionRoutes(IReadOnlyList<RouteRow> rows, string? notice);
    void Clear();
    void ShowQr(BitMatrix? modules);
    Task<string?> PickQrImageAsync(CancellationToken ct);
    IPairingList Peers { get; }
    IPairingControl PairAction(Action action);
    IPairingControl DeviceActions(Action delete);
    IPairingControl CloseDetails(Action action);
    Task<bool> ConfirmDeletionAsync(string peerName);
    Task<bool> ConfirmPeerAsync(PairingChallenge challenge, CancellationToken ct);
    IPairingText Label(string text, PairingArea area = PairingArea.Body, PairingTextStyle style = PairingTextStyle.Normal);
    IPairingControl Button(string text, Action action, PairingArea area, bool primary = false);
    IPairingControl RouteRetry(Action action) => Button("Retry routes", action, PairingArea.Overview);
    IPairingControl RouteAdd(Action action) => Button("Add IP address", action, PairingArea.Overview);
    Task<bool> EditPeerIpAsync(string? previous, bool remove, Func<string?, CancellationToken, Task<string?>> submit,
        CancellationToken ct) => Task.FromResult(false);
    IPairingControl RoutePing(string name, Action toggle, Action startStop) => Button($"Ping {name}", toggle, PairingArea.Overview);
    void SetPeerPing(PeerPingPresentation? presentation, bool restoreFocus = false) { }
    IPairingList List(string name, double height, PairingArea area = PairingArea.Body);
    IPairingInput Edit(string name, int limit, string placeholder = "", PairingArea area = PairingArea.Body);
    IPairingControl AddDeviceBack(Action action);
    IPairingText AddDeviceCard(PairingArea area, string title, string status, Func<string>? details = null,
        Func<string>? diagnostics = null);
    void SetAddDevicePeers(PairingArea area, IReadOnlyList<PeerCandidate> peers, bool canRequest, Action<PeerCandidate> request);
    void SetAddDeviceSearching(bool searching, PairingArea area = PairingArea.LocalNetwork);
}

internal enum PairingArea { Body, Commands, Detail, DetailCommands, Overview, DeviceStatus, LocalNetwork, QrCode, Manual }
internal enum PairingTextStyle { Normal, Heading }
internal sealed record RouteRow(string Mode, string? Address, string Status, RouteEvidence Evidence,
    string? Source = null, Action? Edit = null, Action? Remove = null);
internal interface IPairingControl
{
    bool Enabled { get; set; }
    bool Visible { get; set; }
    bool HasFocus { get; }
    void Focus();
}
internal interface IPairingText : IPairingControl { string Text { get; set; } }
internal interface IPairingInput { string Text { get; set; } }
internal interface IPairingList : IPairingControl
{
    int SelectedIndex { get; set; }
    void Add(string label);
    void ReplaceLearned(int start, IReadOnlyList<PairedLanDevice> peers);
    void Clear();
    event Action? SelectionChanged;
}
