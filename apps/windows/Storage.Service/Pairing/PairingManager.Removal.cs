namespace Storage.Service.Pairing;

internal sealed partial class PairingManager
{
    internal Task RemoveDeviceAsync(PairedDevice peer, CancellationToken ct) => RunAsync(token =>
    {
        if (peer.NetworkId == Guid.Empty) state.RemovePeerEnrollment(peer.Fingerprint, token);
        else state.Remove(new(peer.Name, peer.Fingerprint, peer.NetworkId, peer.IsCoordinator), token);
        return Task.CompletedTask;
    }, ct, "Removing the device timed out.");
}
