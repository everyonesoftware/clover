using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Clover.Service.Pairing;

internal enum PairingMode { Lan = 0, Retired = 1 }
internal sealed record PairingAdapter(string Id, string Name, string Description, int Index, IReadOnlyList<PairingLanScope> Addresses,
    bool LanEligible = true);
internal sealed record PairingEndpoint(PairingMode Mode, string AdapterId, string Name, PairingLanScope Scope);
internal class PairingEndpointException(string message) : ArgumentException(message);
internal sealed class NoScopedPairingRouteException(string message) : PairingEndpointException(message);

internal static partial class PairingNetwork
{
    internal static IReadOnlyList<PairingEndpoint> Current(PairingMode mode) => Select(mode, Snapshot());

    internal static IReadOnlyList<PairingEndpoint> Select(PairingMode mode, IReadOnlyList<PairingAdapter> adapters)
    {
        if (mode != PairingMode.Lan) return [];
        var addresses = adapters.SelectMany(a => a.Addresses).ToArray();
        return adapters.Where(a => a.LanEligible).SelectMany(a => a.Addresses.Where(s => a.Index > 0 && a.Index == s.InterfaceIndex &&
            PairingLanScope.TryCreate(s.Address, s.PrefixLength, s.InterfaceIndex, out _) &&
            addresses.Count(local => local.Address.Equals(s.Address)) == 1)
            .Select(s => new PairingEndpoint(PairingMode.Lan, a.Id, a.Name, s))).ToArray();
    }

    internal static bool AllowsPeer(PairingEndpoint bound, IPAddress target, IPAddress peer,
        IReadOnlyList<PairingEndpoint> current) => bound.Mode == PairingMode.Lan && bound.Scope.Address.Equals(target) &&
        current.Any(e => SameEndpoint(e, bound)) && !current.Any(e => e.Scope.Address.Equals(peer)) && bound.Scope.ContainsHost(peer);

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
                    adapter.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211 &&
                    (!OperatingSystem.IsWindows() || WindowsPairingIngress.IsPhysicalLan(index))));
            }
            catch (NetworkInformationException)
            {
                // Do not infer an address or scope for a disappearing adapter.
                adapters.Add(new(adapter.Id, adapter.Name, adapter.Description, 0, []));
            }
        }
        return adapters;
    }
}