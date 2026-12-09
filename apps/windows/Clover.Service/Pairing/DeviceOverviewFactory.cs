namespace Clover.Service.Pairing;

// Windows composition; portable harnesses link the responder separately from inventory.
internal sealed partial class PairingManager
{
    internal IDeviceOverviewSurface OpenDeviceOverview() =>
        new WindowsDeviceOverview(state, ListRoutes, () => LocalPcInventory.ReadHardware().Hardware);
}