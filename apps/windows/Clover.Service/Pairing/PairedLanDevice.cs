namespace Clover.Service.Pairing;

internal sealed record PairedLanDevice(string Pin, string Name, bool Verified, string? IntroducedBy = null)
{
    internal string Status => Verified ? "Direct LAN verified recently" : "Direct LAN not verified";
    internal string Subtitle => $"Learned through pairing · {Status}";
}

internal sealed record IntroducedPairingHandlers(
    Func<PairingChallenge, CancellationToken, Task<bool>> Confirm,
    Action<PairingPeer?, Exception?> Settled);

internal interface IPairedLanDevices
{
    event Action? Changed;
    IReadOnlyList<PairedLanDevice> Devices { get; }
    void SetDevicesAvailable(bool available, IntroducedPairingHandlers? handlers = null);
    Task<PairingPeer> PairIntroducedAsync(string pin, Func<PairingChallenge, CancellationToken, Task<bool>> confirm, CancellationToken ct);
}
