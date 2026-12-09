namespace Clover.Service.Pairing;

internal interface IDeviceOverviewSurface : IDisposable
{
    Task StartAsync(IReadOnlyList<PairedDevice> peers);
    Task<DeviceOverviewReply> RequestAsync(PairedDevice peer, CancellationToken ct);
    bool CanShare(PairedDevice peer);
    bool IsSharing(PairedDevice peer);
    void SetSharing(PairedDevice peer, bool enabled);
}
