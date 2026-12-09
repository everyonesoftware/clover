namespace Clover.Service.Pairing;

internal enum RouteEvidence { NeverVerified, Verified, Unavailable, Rejected, LegacySharingOff }
internal sealed record RouteHealth(bool Searching, IReadOnlyDictionary<(PairingMode, string), RouteEvidence> Observed)
{
    internal static RouteHealth Empty { get; } = new(false, new Dictionary<(PairingMode, string), RouteEvidence>());
}

internal interface IDeviceOverviewSurface : IDisposable
{
    Task StartAsync(IReadOnlyList<PairedDevice> peers);
    Task<DeviceOverviewReply> RequestAsync(PairedDevice peer, CancellationToken ct);
    RouteHealth Health(PairedDevice peer) => RouteHealth.Empty;
    event Action<PairedDevice>? RoutesChanged { add { } remove { } }
    event Action? NetworkChanged { add { } remove { } }
}
