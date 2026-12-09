namespace Clover.Service.Pairing;

// Windows composition; portable harnesses link the responder separately from inventory.
internal sealed partial class PairingManager
{
    internal IDeviceOverviewSurface OpenDeviceOverview() =>
        new WindowsDeviceOverview(state, ListRoutes, () => LocalPcInventory.ReadHardware().Hardware, publishRoute: PublishOverviewRoute);

    private void PublishOverviewRoute(PairedDevice peer, System.Security.Cryptography.X509Certificates.X509Certificate2 identity,
        Guid? generation, ConnectionRoute route, CancellationToken ct, Action requireScope)
    {
        if (peer.NetworkId != Guid.Empty) Routes.PublishOverview(route, identity, ToTrust(peer), generation, ct, requireScope);
        else if (generation is { } active) state.PublishPeerOverview(peer.Fingerprint, identity, active, route, ct, requireScope);
        else throw new IOException("This enrollment does not have a route generation.");
    }
}