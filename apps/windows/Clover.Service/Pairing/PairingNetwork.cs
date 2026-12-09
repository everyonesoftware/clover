using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Clover.Service.Pairing;

internal enum PairingMode { Lan, Tailscale }
internal sealed record PairingAdapter(string Id, string Name, string Description, int Index, IReadOnlyList<PairingLanScope> Addresses,
    bool LanEligible = true);
internal sealed record PairingEndpoint(PairingMode Mode, string AdapterId, string Name, PairingLanScope Scope);
internal class PairingEndpointException(string message) : ArgumentException(message);
internal sealed class NoScopedPairingRouteException(string message) : PairingEndpointException(message);

internal static partial class PairingNetwork
{
    private static bool IsTailscale(PairingAdapter adapter)
    {
        // tailscaled defaults to a Tailscale alias and creates a Wintun adapter
        // with tunnel type Tailscale. Windows may append a device-instance suffix.
        const string description = "Tailscale Tunnel";
        const string suffixed = description + " #";
        return adapter.Name.Equals("Tailscale", StringComparison.OrdinalIgnoreCase) ||
            adapter.Description.Equals(description, StringComparison.OrdinalIgnoreCase) ||
            (adapter.Description.StartsWith(suffixed, StringComparison.OrdinalIgnoreCase) &&
                adapter.Description.Length > suffixed.Length && adapter.Description[suffixed.Length..].All(char.IsAsciiDigit));
    }

    internal static IReadOnlyList<PairingEndpoint> Current(PairingMode mode) => Select(mode, Snapshot());

    internal static IReadOnlyList<PairingEndpoint> Select(PairingMode mode, IReadOnlyList<PairingAdapter> adapters)
    {
        var candidates = adapters.Where(a => mode == PairingMode.Tailscale ? IsTailscale(a) : !IsTailscale(a) && a.LanEligible).ToArray();
        if (mode == PairingMode.Tailscale && (candidates.Length != 1 || candidates[0].Addresses.Count != 1)) return [];

        var addresses = adapters.SelectMany(a => a.Addresses).ToArray();
        var result = candidates.SelectMany(a => a.Addresses.Where(s => a.Index > 0 && a.Index == s.InterfaceIndex &&
            (mode == PairingMode.Tailscale ? IsTailscaleDevice(s.Address) :
                PairingLanScope.TryCreate(s.Address, s.PrefixLength, s.InterfaceIndex, out _)) &&
            addresses.Count(local => local.Address.Equals(s.Address)) == 1)
            .Select(s => new PairingEndpoint(mode, a.Id, a.Name, s))).ToArray();
        return mode == PairingMode.Tailscale && result.Length != 1 ? [] : result;
    }

    internal static bool IsTailscaleDevice(IPAddress address)
    {
        bool eligible = IsCanonicalTailscaleDevice(address);
        AllowFixtureTailAddress(address, ref eligible);
        return eligible;
    }

    internal static bool IsCanonicalTailscaleDevice(IPAddress address) => address.GetAddressBytes() is
        [100, >= 64 and <= 127, _, _] and not ([100, 100, 0 or 100, _] or [100, 115, 92 or 93, _] or [100, 101, 102, 103]);

    static partial void AllowFixtureTailAddress(IPAddress address, ref bool eligible);

    internal static bool AllowsPeer(PairingEndpoint bound, IPAddress target, IPAddress peer,
        IReadOnlyList<PairingEndpoint> current) => bound.Scope.Address.Equals(target) &&
        current.Any(e => SameEndpoint(e, bound)) &&
        !current.Any(e => e.Scope.Address.Equals(peer)) && (bound.Mode == PairingMode.Tailscale
            ? IsTailscaleDevice(peer) : bound.Scope.ContainsHost(peer));

    internal static bool SameEndpoint(PairingEndpoint a, PairingEndpoint b) =>
        a.Mode == b.Mode && a.AdapterId == b.AdapterId && a.Scope == b.Scope;

    internal static bool Advertises(PairingMode mode, int port) => mode == PairingMode.Lan && port == PairingDiscovery.TcpPort;

    private static IReadOnlyList<PairingAdapter> Snapshot()
    {
        var adapters = new List<PairingAdapter>();
        if (!Socket.OSSupportsIPv4) return adapters;
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up || !adapter.Supports(NetworkInterfaceComponent.IPv4)) continue;
            try
            {
                var properties = adapter.GetIPProperties();
                int index = properties.GetIPv4Properties().Index;
                var addresses = properties.UnicastAddresses.Where(unicast => unicast.Address.AddressFamily == AddressFamily.InterNetwork &&
                    (!OperatingSystem.IsWindows() || unicast.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred))
                    .Select(u => new PairingLanScope(u.Address, u.PrefixLength, index)).ToArray();
                adapters.Add(new(adapter.Id, adapter.Name, adapter.Description, index, addresses,
                    adapter.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)));
            }
            catch (NetworkInformationException)
            {
                // Keep a disappearing named adapter in the snapshot as an ambiguity, never infer from its range.
                adapters.Add(new(adapter.Id, adapter.Name, adapter.Description, 0, []));
            }
        }
        return adapters;
    }
}