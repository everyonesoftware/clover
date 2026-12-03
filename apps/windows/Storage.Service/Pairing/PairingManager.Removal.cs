namespace Storage.Service.Pairing;

internal sealed partial class PairingManager
{
    internal Task RemoveDeviceAsync(PairedDevice peer, CancellationToken ct) => RunAsync(token =>
    {
        state.Remove(new(peer.Name, peer.Fingerprint, peer.NetworkId, peer.IsCoordinator), token);
        return Task.CompletedTask;
    }, ct, "Removing the device timed out.");
}
