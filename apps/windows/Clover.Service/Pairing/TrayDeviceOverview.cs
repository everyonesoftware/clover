namespace Clover.Service.Pairing;

// The tray owns one listener/recovery surface. Windows borrow the request view,
// not the sockets; window lifetime does not affect inbound overview requests.
internal sealed class TrayDeviceOverview : IDisposable
{
    private readonly WindowsDeviceOverview surface;
    private readonly Func<IReadOnlyList<PairedDevice>> peers;

    private readonly object gate = new();
    private readonly SemaphoreSlim refresh = new(1, 1);
    private bool disposed;

    internal TrayDeviceOverview(WindowsDeviceOverview surface, Func<IReadOnlyList<PairedDevice>> peers)
    {
        this.surface = surface;
        this.peers = peers;
    }

    internal async Task RunAsync(CancellationToken ct)
    {
        surface.BindOwnerLifetime(ct);
        surface.EnableHealth();
        // Quit must withdraw publication even while StartAsync is still reconciling.
        using var stop = ct.UnsafeRegister(static owner => ((TrayDeviceOverview)owner!).Dispose(), this);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await RefreshAsync(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            }
        }
        finally { Dispose(); }
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        await refresh.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.Run(async () =>
            {
                IReadOnlyList<PairedDevice> current;
                try { current = peers(); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException) { current = []; }
                ct.ThrowIfCancellationRequested();
                await surface.StartAsync(current).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
        finally { refresh.Release(); }
    }

    internal IDeviceOverviewSurface OpenView()
    {
        lock (gate)
        {
            if (disposed) throw new ObjectDisposedException(nameof(TrayDeviceOverview));
            return new View(this);
        }
    }

    internal void SignalRetirement() => surface.SignalRetirement();

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
        }
        surface.Dispose();
    }

    private sealed class View : IDeviceOverviewSurface
    {
        private readonly TrayDeviceOverview owner;
        private readonly object gate = new();
        private readonly CancellationTokenSource life = new();
        private bool closed;
        private PairedDevice? visible;

        internal View(TrayDeviceOverview owner)
        {
            this.owner = owner;
        }

        public Task StartAsync(IReadOnlyList<PairedDevice> _) => WithLifetime(CancellationToken.None, async token =>
        {
            await owner.RefreshAsync(token).ConfigureAwait(false);
            return true;
        });
        public Task<DeviceOverviewReply> RequestAsync(PairedDevice peer, CancellationToken ct) =>
            WithLifetime(ct, token => owner.surface.RequestAsync(peer, token));
        public Task<DeviceOverviewReply> RecheckAsync(PairedDevice peer, ConnectionRoute? preferred, CancellationToken ct) =>
            WithLifetime(ct, token => owner.surface.RecheckAsync(peer, preferred, token));
        public Task<string?> ChangeIpAsync(PairedDevice peer, string? previous, string? address, CancellationToken ct) =>
            WithLifetime(ct, token => owner.surface.ChangeIpAsync(peer, previous, address, token));
        public Task<PeerPingResult> PingAsync(PairedDevice peer, Action<TimeSpan?> sample, CancellationToken ct,
            Action<ConnectionRoute>? routeSelected = null) => WithLifetime(ct, token => owner.surface.PingAsync(peer, sample, token, routeSelected));
        public void SetVisiblePeer(PairedDevice? peer)
        {
            lock (gate)
            {
                if (closed || visible == peer) return;
                if (visible is null)
                {
                    owner.surface.RoutesChanged += RouteChanged;
                    owner.surface.RouteRecovered += Recovered;
                    owner.surface.NetworkChanged += NetworkScopeChanged;
                }
                else if (peer is null)
                {
                    owner.surface.RoutesChanged -= RouteChanged;
                    owner.surface.RouteRecovered -= Recovered;
                    owner.surface.NetworkChanged -= NetworkScopeChanged;
                }
                if (visible is not null) owner.surface.ChangeHealthVisibility(visible, false);
                Volatile.Write(ref visible, peer);
                if (visible is not null) owner.surface.ChangeHealthVisibility(visible, true);
            }
        }
        public void RetryRoutes(PairedDevice peer) => owner.surface.RetryRoutes(peer);
        public RouteHealth Health(PairedDevice peer) => owner.surface.Health(peer);
        public event Action<PairedDevice>? RoutesChanged;
        public event Action<PairedDevice, ConnectionRoute>? RouteRecovered;
        public event Action? NetworkChanged;
        private bool Shows(PairedDevice peer) => Volatile.Read(ref visible) is { } active &&
            active.Fingerprint == peer.Fingerprint && active.NetworkId == peer.NetworkId;
        private void RouteChanged(PairedDevice peer) { if (Shows(peer)) RoutesChanged?.Invoke(peer); }
        private void Recovered(PairedDevice peer, ConnectionRoute route) { if (Shows(peer)) RouteRecovered?.Invoke(peer, route); }
        private void NetworkScopeChanged() { if (Volatile.Read(ref visible) is not null) NetworkChanged?.Invoke(); }

        private async Task<T> WithLifetime<T>(CancellationToken ct, Func<CancellationToken, Task<T>> work)
        {
            CancellationTokenSource linked;
            lock (gate)
            {
                if (closed) throw new OperationCanceledException();
                linked = CancellationTokenSource.CreateLinkedTokenSource(ct, life.Token);
            }
            using (linked) return await work(linked.Token).ConfigureAwait(false);
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (closed) return;
                SetVisiblePeer(null);
                closed = true;
            }
            using (life) life.Cancel();
        }
    }
}