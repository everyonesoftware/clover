namespace Clover.Service.Pairing;

// Hand the UI a session-bound presenter, not the raw code: activation may
// need to wait for the window to load before it can show the confirmation.
internal sealed class IntroducedCodePresentation(PairingChallenge challenge, CancellationToken session, Action requireLive)
{
    internal void RequireLive()
    {
        session.ThrowIfCancellationRequested();
        requireLive();
        session.ThrowIfCancellationRequested();
    }

    internal Task<bool> PresentAsync(Func<PairingChallenge, CancellationToken, Task<bool>> show, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RequireLive();
        ct.ThrowIfCancellationRequested();
        return show(challenge, ct);
    }
}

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
