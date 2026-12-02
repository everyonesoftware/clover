using System.Net;
using ZXing.Common;

namespace Storage.Service.Pairing;

internal sealed record PairingChallenge(string PeerName, string Code);
internal sealed record PairedDevice(string Name, bool IsCoordinator);
internal sealed record ConnectionRoute(PairingMode Mode, string Host, int Port);
internal sealed record TrustRecord(string Name);
internal sealed record CoordinatorRoutes(TrustRecord Coordinator, IReadOnlyList<ConnectionRoute> Routes);
internal sealed class ConnectionUnavailableException(string message) : IOException(message);

internal sealed class PairingUncertainException(string message, Exception cause) : IOException(message, cause);

internal sealed class PairingManager
{
    internal readonly TaskCompletionSource Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal CancellationToken Token;
    internal volatile bool FailRead;
    internal (PairingEndpoint? Endpoint, int Port, string? Address)? Requested;
    internal IReadOnlyList<PairedDevice> Devices = [];
    internal readonly List<ConnectionRoute> Routes = [];

    internal (IReadOnlyList<PairingEndpoint> Endpoints, int Port)? ListenerBatch;
    internal bool HoldListenerReady;
    internal readonly TaskCompletionSource ListenerReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource ListenerCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal CancellationToken ConnectionToken;
    internal CoordinatorRoutes ListRoutes() => new(new("Studio PC"), Routes.ToArray());

    internal async Task HostConnectionsAsync(IReadOnlyList<PairingEndpoint> endpoints, int port, Action ready, CancellationToken ct)
    {
        ListenerBatch = (endpoints, port);
        ConnectionToken = ct;
        if (HoldListenerReady) await ListenerReady.Task.WaitAsync(ct);
        ready();
        await ListenerCompletion.Task.WaitAsync(ct);
    }
    internal Task<ConnectionRoute> AddRouteAsync(PairingEndpoint endpoint, string address, int port, CancellationToken ct)
    {
        var parsed = PairingDiscovery.ParseManualAddress(address, port);
        var route = new ConnectionRoute(endpoint.Mode, parsed.Host, parsed.Port);
        Routes.Add(route);
        return Task.FromResult(route);
    }
    internal Task<ConnectionRoute> TestRoutesAsync(CancellationToken ct) => Task.FromResult(Routes.Single());
    internal Task RemoveRouteAsync(ConnectionRoute route, CancellationToken ct)
    {
        Routes.Remove(route);
        return Task.CompletedTask;
    }
    internal IReadOnlyList<PairedDevice> List() => FailRead ? throw new IOException() : Devices;
    internal Task HostAsync(Func<PairingChallenge, CancellationToken, Task<bool>> confirm, CancellationToken ct,
        PairingEndpoint? endpoint, int port)
    {
        Token = ct;
        Requested = (endpoint, port, null);
        return Completion.Task; // Let the test inject the outcome after the window requests cancellation.
    }
    internal Task HostQrAsync(IPAddress address, Action<BitMatrix?> display,
        Func<PairingChallenge, CancellationToken, Task<bool>> confirm, CancellationToken ct) => throw new NotSupportedException();
    internal Task JoinAsync(string address, Func<PairingChallenge, CancellationToken, Task<bool>> confirm,
        CancellationToken ct, PairingEndpoint? endpoint, int port)
    {
        Token = ct;
        Requested = (endpoint, port, address);
        return Completion.Task;
    }
}
