using Clover.Service.Pairing;
using ZXing.Common;

// Represents the controller's semantic view only; it does not emulate WinUI input or popups.
internal sealed class TestPairingView : IPairingView
{
    public Task<string?> PickQrImageAsync(CancellationToken ct) => Task.FromResult<string?>(null);
    internal const string PeersName = "Paired devices", Adapters = "This PC’s adapter and IPv4 address";
    private readonly List<TestControl> controls = [];
    private readonly Dictionary<string, TestInput> inputs = [];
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
        menuOpen = false;
        controls.RemoveAll(control => control.Area is PairingArea.Detail or PairingArea.DetailCommands);
    }

    public void Clear() { Reset(); IsOpen = false; }
    public void ShowQr(BitMatrix? modules) => Qr = modules;

    private void Reset()
    {
        focused = null;
        menuOpen = false;
        Pending = null; // The old dialog result can still be injected by the test.
        PeerPrompt = null;
        controls.Clear();
        inputs.Clear();
        Qr = null;
        IsOpen = true;
    }

    public IPairingControl PairAction(Action action) => Button("Add Device", action);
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
    public IPairingInput Edit(string name, int limit, string placeholder = "")
    {
        Label(name);
        return inputs[name] = new TestInput();
    }

    internal bool HasText(string text) => controls.Any(control => IsVisible(control) && control.Text.Contains(text, StringComparison.Ordinal));
    internal bool Disabled(string label) => !Find(label).Enabled;
    internal bool Focused(string label) => focused?.Text == label;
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
        private int selected = -1;
        public int SelectedIndex
        {
            get => selected;
            set { if (selected != value) { selected = value; SelectionChanged?.Invoke(); } }
        }
        public event Action? SelectionChanged;
        public void Clear() { labels.Clear(); SelectedIndex = -1; }
        public void Add(string label) => labels.Add(label);
    }
    private sealed class TestInput : IPairingInput { public string Text { get; set; } = ""; }
}
