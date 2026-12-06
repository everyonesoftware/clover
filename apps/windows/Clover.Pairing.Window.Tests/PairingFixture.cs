using System.Net;
using ZXing.Common;

namespace Clover.Service.Pairing;

internal sealed record PairingChallenge(string PeerName, string Code);

internal sealed record PairedDevice(string Name, string Fingerprint, Guid NetworkId, bool IsCoordinator)
{
    internal PairedDevice(string name, bool coordinator) : this(name, Guid.NewGuid().ToString(), Guid.Empty, coordinator) { }
}
internal sealed record ConnectionRoute(PairingMode Mode, string Host, int Port);
internal sealed record PeerRoutes(IReadOnlyList<ConnectionRoute> Routes, bool CanAdd);
internal sealed class ConnectionUnavailableException(string message) : IOException(message);

internal sealed class PairingUncertainException(string message, Exception cause) : IOException(message, cause);

internal sealed class PairingManager
{
    internal CancellationToken PeerQrToken;
    internal readonly TaskCompletionSource QrReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task ShowPeerQrAsync(Action<ZXing.Common.BitMatrix?> display,
        Func<PairingChallenge, CancellationToken, Task<bool>> confirm, CancellationToken ct)
    {
        PeerQrToken = ct;
        display(new ZXing.Common.BitMatrix(5));
        QrReady.SetResult();
        return Task.Delay(Timeout.Infinite, ct);
    }
    internal Task ScanPeerQrAsync(string text, Func<PairingChallenge, CancellationToken, Task<bool>> confirm,
        CancellationToken ct) => Task.Delay(Timeout.Infinite, ct);
    internal readonly TaskCompletionSource Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal CancellationToken Token;
    internal volatile bool FailRead;
    internal (PairingEndpoint? Endpoint, int Port, string? Address)? Requested;
    internal IPAddress? QrAddress;
    internal Action<BitMatrix?>? DisplayQr;
    internal Func<PairingChallenge, CancellationToken, Task<bool>>? ConfirmQr;
    internal IReadOnlyList<PairedDevice> Devices = [];
    internal readonly TaskCompletionSource PeerCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource PeerReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Action<IReadOnlyList<IPAddress>, IReadOnlyList<PeerCandidate>>? UpdatePeers;
    internal Func<CancellationToken, Task<PeerCandidate>>? SelectPeer;
    internal Func<PairingChallenge, CancellationToken, Task<bool>>? ConfirmPeer;
    internal CancellationToken PeerToken;

    internal Task AddPeersAsync(Action<IReadOnlyList<IPAddress>, IReadOnlyList<PeerCandidate>> update,
        Func<CancellationToken, Task<PeerCandidate>> select, Func<PairingChallenge, CancellationToken, Task<bool>> confirm,
        CancellationToken ct)
    {
        UpdatePeers = update;
        SelectPeer = select;
        ConfirmPeer = confirm;
        PeerToken = ct;
        PeerReady.TrySetResult();
        return PeerCompletion.Task;
    }
    internal readonly List<ConnectionRoute> Routes = [];
    internal readonly List<PairedDevice> RemovedDevices = [];

    internal Task RemoveDeviceAsync(PairedDevice peer, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Devices.Contains(peer)) throw new IOException("Device no longer paired.");
        RemovedDevices.Add(peer);
        Devices = Devices.Where(device => device != peer).ToArray();
        if (peer.IsCoordinator) Routes.Clear();
        return Task.CompletedTask;
    }

    internal (IReadOnlyList<PairingEndpoint> Endpoints, int Port)? ListenerBatch;
    internal bool HoldListenerReady;
    internal readonly TaskCompletionSource ListenerReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource ListenerCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal CancellationToken ConnectionToken;
    internal PairedDevice? RouteOwner { get; set; }
    internal PairedDevice? LegacyHostedPeer { get; set; }
    internal (PairedDevice Peer, PairingEndpoint Endpoint)? RouteRequest;

    internal PeerRoutes ListRoutes(PairedDevice peer) =>
        RouteOwner is not null && RouteOwner != peer ? throw new IOException("Wrong route owner.") :
        peer == LegacyHostedPeer ? new([], false) : new(Routes.ToArray(), true);

    internal Task HostConnectionsAsync(PairedDevice peer, IReadOnlyList<PairingEndpoint> endpoints, int port, Action ready, CancellationToken ct) =>
        HostConnectionsAsync(endpoints, port, ready, ct);

    internal Task<ConnectionRoute> AddRouteAsync(PairedDevice peer, PairingEndpoint endpoint, string address, int port, CancellationToken ct)
    {
        RouteRequest = (peer, endpoint);
        var parsed = PairingDiscovery.ParseManualAddress(address, port, endpoint.Mode);
        var route = new ConnectionRoute(endpoint.Mode, parsed.Host, parsed.Port);
        Routes.Add(route);
        return Task.FromResult(route);
    }

    internal Task<ConnectionRoute> TestRoutesAsync(PairedDevice peer, CancellationToken ct) => TestRoutesAsync(ct);
    internal PairingRouteOutcome RefreshOutcome = new(0, 0, true);
    internal Task<PairingRouteOutcome> RefreshRoutesAsync(PairedDevice peer, PairingEndpoint endpoint,
        string address, int port, CancellationToken ct) => Task.FromResult(RefreshOutcome);

    internal Task RemoveRouteAsync(PairedDevice peer, ConnectionRoute route, CancellationToken ct) => RemoveRouteAsync(route, ct);

    internal async Task HostConnectionsAsync(IReadOnlyList<PairingEndpoint> endpoints, int port, Action ready, CancellationToken ct)
    {
        ListenerBatch = (endpoints, port);
        ConnectionToken = ct;
        if (HoldListenerReady) await ListenerReady.Task.WaitAsync(ct);
        ready();
        await ListenerCompletion.Task.WaitAsync(ct);
    }

    internal Task<ConnectionRoute> TestRoutesAsync(CancellationToken ct) => Task.FromResult(Routes.Single());
    internal Task RemoveRouteAsync(ConnectionRoute route, CancellationToken ct)
    {
        Routes.Remove(route);
        return Task.CompletedTask;
    }
    internal IReadOnlyList<PairedDevice> List(out bool peerStoreUnavailable)
    {
        peerStoreUnavailable = false;
        return FailRead ? throw new IOException() : Devices;
    }
    internal Task HostAsync(Func<PairingChallenge, CancellationToken, Task<bool>> confirm, CancellationToken ct,
        PairingEndpoint? endpoint, int port)
    {
        Token = ct;
        Requested = (endpoint, port, null);
        return Completion.Task; // Let the test inject the outcome after the window requests cancellation.
    }
    internal Task HostQrAsync(IPAddress address, Action<BitMatrix?> display,
        Func<PairingChallenge, CancellationToken, Task<bool>> confirm, CancellationToken ct)
    {
        QrAddress = address;
        DisplayQr = display;
        ConfirmQr = confirm;
        Token = ct;
        return Completion.Task;
    }
    internal Task JoinAsync(string address, Func<PairingChallenge, CancellationToken, Task<bool>> confirm,
        CancellationToken ct, PairingEndpoint? endpoint, int port)
    {
        Token = ct;
        Requested = (endpoint, port, address);
        return Completion.Task;
    }
}
