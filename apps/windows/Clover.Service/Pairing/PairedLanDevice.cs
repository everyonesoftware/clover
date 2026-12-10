namespace Clover.Service.Pairing;

internal sealed record PairedLanDevice(string Pin, string Name, bool Verified)
{
    internal string Status => Verified ? "Direct LAN verified recently" : "Direct LAN not verified";
    internal string Subtitle => $"Learned through pairing · {Status}";
}

internal interface IPairedLanDevices
{
    event Action? Changed;
    IReadOnlyList<PairedLanDevice> Devices { get; }
    void SetDevicesAvailable(bool available);
}
