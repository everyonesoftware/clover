using Clover.Service.Pairing;
using ZXing.Common;

// Represents the controller's semantic view only; it does not emulate WinUI input or popups.
internal sealed class TestPairingView : IPairingView
{
    public Task<string?> PickQrImageAsync(CancellationToken ct) => Task.FromResult<string?>(null);
    internal const string PeersName = "Devices", Adapters = "This PC’s adapter and IPv4 address";
    public void AddLocalDeviceRow() => Peers.Add("This Device");
    public void ShowLocalDevice() => Label("This Device", PairingArea.Detail, PairingTextStyle.Heading);
    public void ShowLearnedDevice(PairedLanDevice device, Action? pair)
    {
        learnedStatus ??= Label("", PairingArea.Detail);
        learnedStatus.Text = device.Status;
        controls.RemoveAll(control => control.Text == "Pair" || control.Text.StartsWith("Introduced by ", StringComparison.Ordinal));
        if (device.IntroducedBy is { } name) Label($"Introduced by {name}", PairingArea.Detail);
        Button("Pair", pair ?? (() => { }), PairingArea.Detail).Enabled = pair is not null;
    }
    private IPairingText? learnedStatus;
    public void ShowPairedDevice(string name, string hardwareNotice)
    {
        Label(name, PairingArea.Detail, PairingTextStyle.Heading);
        hardwareStatus = Label(hardwareNotice, PairingArea.Detail);
    }
    private IPairingText? hardwareStatus;
    private IPairingText? hardwareModel;
    public void SetPairedHardware(string notice, DeviceHardware? hardware)
    {
        hardwareStatus!.Text = notice;
        hardwareModel ??= Label("", PairingArea.Detail);
        hardwareModel.Text = hardware?.Model ?? "";
    }
    internal IReadOnlyList<RouteRow> RouteRows { get; private set; } = [];
    internal string? RouteNotice { get; private set; }
    public void SetConnectionRoutes(IReadOnlyList<RouteRow> rows, string? notice) => (RouteRows, RouteNotice) = (rows, notice);
    internal PeerPingPresentation? PingPanel { get; private set; }
    internal Action? ActivatePing { get; private set; }
    public IPairingControl RoutePing(string name, Action toggle, Action startStop)
    {
        ActivatePing = startStop;
        return Button($"Ping {name}", toggle, PairingArea.Overview);
    }
    public void SetPeerPing(PeerPingPresentation? presentation, bool restoreFocus) => PingPanel = presentation;
    internal IReadOnlyList<string> DeviceRows => ((TestList)Peers).Labels;
    private readonly List<TestControl> controls = [];
    private readonly Dictionary<string, TestInput> inputs = [];
    private readonly Dictionary<PairingArea, Func<string>> addDetails = [];
    private readonly Dictionary<PairingArea, Func<string>> copyDiagnostics = [];
    private readonly Dictionary<PeerCandidate, TestControl> peerRequests = [];
    internal bool Searching { get; private set; }
    private TestControl? focused;
    private bool menuOpen;
    internal Confirmation? Pending { get; private set; }
    internal BitMatrix? Qr { get; private set; }
    internal PeerConfirmation? PeerPrompt { get; private set; }
    internal sealed record PeerConfirmation(string PeerName, string Code)
    {
        internal TaskCompletionSource<bool> Decision { get; } = new();
    }
    public Task<bool> ConfirmPeerAsync(PairingChallenge challenge, CancellationToken ct)
    {
        if (PeerPrompt is not null) throw new Exception("A second pairing dialog was opened.");
        PeerPrompt = new(challenge.PeerName, challenge.Code);
        return PeerPrompt.Decision.Task.WaitAsync(ct);
    }
    internal void ResolvePeer(bool approve)
    {
        var pending = PeerPrompt ?? throw new Exception("No pairing dialog to resolve.");
        PeerPrompt = null;
        pending.Decision.SetResult(approve);
    }
    internal bool IsOpen { get; private set; }
    public IPairingList Peers { get; private set; } = null!;

    public void ShowDevices()
    {
        Reset();
        Peers = List(PeersName, 0);
    }

    public void ShowWorkflow(string title, string help)
    {
        Reset();
        Label(title);
        Label(help);
    }

    public void ClearDetails()
    {
        learnedStatus = null;
        hardwareStatus = hardwareModel = null;
        menuOpen = false;
        controls.RemoveAll(control => control.Area is PairingArea.Detail or PairingArea.DetailCommands or PairingArea.Overview);
    }

    public void Clear() { Reset(); IsOpen = false; }
    public void ShowQr(BitMatrix? modules) => Qr = modules;

    private void Reset()
    {
        learnedStatus = null;
        hardwareStatus = hardwareModel = null;
        focused = null;
        menuOpen = false;
        Pending = null; // The old dialog result can still be injected by the test.
        PeerPrompt = null;
        controls.Clear();
        inputs.Clear();
        addDetails.Clear();
        copyDiagnostics.Clear();
        peerRequests.Clear();
        Searching = false;
        Qr = null;
        IsOpen = true;
    }

    public IPairingControl PairAction(Action action) => Button("Add Device", action);
    public IPairingControl AddDeviceBack(Action action) => Button("Back to devices", action);
    public IPairingText AddDeviceCard(PairingArea area, string title, string status, Func<string>? details,
        Func<string>? diagnostics)
    {
        Label(title, area);
        if (details is not null) addDetails.Add(area, details);
        if (diagnostics is not null) copyDiagnostics.Add(area, diagnostics);
        return Label(status, area);
    }
    public void SetAddDeviceSearching(bool searching, PairingArea area = PairingArea.LocalNetwork)
    {
        if (area == PairingArea.LocalNetwork) Searching = searching;
    }
    internal string Details(PairingArea area) => addDetails[area]();
    internal string? CopyDiagnostics(PairingArea area) => copyDiagnostics.TryGetValue(area, out var copy) ? copy() : null;
    public void SetAddDevicePeers(PairingArea area, IReadOnlyList<PeerCandidate> peers, bool canRequest, Action<PeerCandidate> request)
    {
        foreach (var retired in peerRequests.Keys.Except(peers).Where(peer => peerRequests[peer].Area == area).ToArray())
        {
            controls.Remove(peerRequests[retired]);
            peerRequests.Remove(retired);
        }
        foreach (var peer in peers)
        {
            if (!peerRequests.TryGetValue(peer, out var control))
                peerRequests.Add(peer, control = peer.AcceptsIncomingPairing == false
                    ? Add(new TestControl(this, $"{peer.Name}: Start pairing on this device", area))
                    : Add(new TestControl(this, $"Request pairing with {peer.Name}", area, () => request(peer))));
            control.Enabled = canRequest;
        }
    }
    public IPairingControl DeviceActions(Action delete)
    {
        Button("Delete device", () => { menuOpen = false; delete(); }, PairingArea.DetailCommands).Visible = false;
        return Button("More device actions", () => menuOpen = true, PairingArea.DetailCommands);
    }
    public IPairingControl CloseDetails(Action action) => Button("Close device details", action, PairingArea.Detail);
    public Task<bool> ConfirmDeletionAsync(string peerName)
    {
        if (Pending is not null) throw new Exception("A second dialog was opened.");
        Pending = new(peerName);
        return Pending.Decision.Task;
    }
    internal void Resolve(bool approve)
    {
        var pending = Pending ?? throw new Exception("No dialog to resolve.");
        Pending = null;
        pending.Decision.SetResult(approve);
    }
    internal sealed record Confirmation(string PeerName)
    {
        internal TaskCompletionSource<bool> Decision { get; } = new();
    }

    public IPairingText Label(string text, PairingArea area = PairingArea.Body, PairingTextStyle style = PairingTextStyle.Normal) =>
        Add(new TestControl(this, text, area));
    public IPairingControl Button(string text, Action action, PairingArea area = PairingArea.Commands, bool primary = false) =>
        Add(new TestControl(this, text, area, action));
    public IPairingList List(string name, double height, PairingArea area = PairingArea.Body) => Add(new TestList(this, name, area));
    public IPairingInput Edit(string name, int limit, string placeholder = "", PairingArea area = PairingArea.Body)
    {
        Label(name, area);
        return inputs[name] = new TestInput();
    }

    internal bool HasText(string text) => controls.Any(control => IsVisible(control) && control.Text.Contains(text, StringComparison.Ordinal));
    internal bool IsEnabled(string text) => controls.Any(control => IsVisible(control) && control.Text == text && control.Enabled);
    internal bool Disabled(string label) => !Find(label).Enabled;
    internal bool Focused(string label) => focused?.Text == label;
    internal string[] Actions() => controls.Where(c => IsVisible(c) && c.Action is not null).Select(c => c.Text).ToArray();
    internal string InputText(string name) => inputs[name].Text;
    internal void Click(string label)
    {
        var control = Find(label);
        if (!control.Enabled || !IsVisible(control) || control.Action is not { } action)
            throw new Exception("Unavailable button: " + label);
        action();
    }
    internal Action Capture(string label) => Find(label).Action ?? throw new Exception("Missing action " + label);
    internal void Select(string name, int index) => ((TestList)Find(name)).SelectedIndex = index;
    internal void EnterText(string name, string value) => inputs[name].Text = value;

    private bool IsVisible(TestControl control) => control.Visible || control.Text == "Delete device" && menuOpen;
    private TestControl Find(string label) => controls.Single(control => control.Text == label);
    private T Add<T>(T control) where T : TestControl { controls.Add(control); return control; }

    private class TestControl(TestPairingView owner, string text, PairingArea area, Action? action = null) : IPairingText
    {
        internal PairingArea Area { get; } = area;
        internal Action? Action { get; } = action;
        public string Text { get; set; } = text;
        public bool Enabled { get; set; } = true;
        public bool Visible { get; set; } = true;
        public bool HasFocus => ReferenceEquals(owner.focused, this);
        public void Focus() => owner.focused = this;
    }
    private sealed class TestList(TestPairingView owner, string name, PairingArea area) : TestControl(owner, name, area), IPairingList
    {
        private readonly List<string> labels = [];
        internal IReadOnlyList<string> Labels => labels;
        private int selected = -1;
        public int SelectedIndex
        {
            get => selected;
            set { if (selected != value) { selected = value; SelectionChanged?.Invoke(); } }
        }
        public event Action? SelectionChanged;
        public void Clear() { labels.Clear(); SelectedIndex = -1; }
        public void Add(string label) => labels.Add(label);
        public void ReplaceLearned(int start, IReadOnlyList<PairedLanDevice> peers)
        {
            labels.RemoveRange(start, labels.Count - start);
            labels.AddRange(peers.Select(p => p.Name));
        }
    }
    private sealed class TestInput : IPairingInput { public string Text { get; set; } = ""; }
}
