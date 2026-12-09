namespace Clover.Service.Pairing;

internal interface IDeviceOverviewSurface : IDisposable
{
    Task StartAsync(IReadOnlyList<PairedDevice> peers);
    Task<DeviceOverviewReply> RequestAsync(PairedDevice peer, CancellationToken ct);
}
