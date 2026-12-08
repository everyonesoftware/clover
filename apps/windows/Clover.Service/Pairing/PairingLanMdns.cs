using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Clover.Service.Pairing;

internal sealed record MdnsHint(int InterfaceIndex, IPAddress Address, int Port);

internal static class PairingLanMdns
{
    internal static async Task<IReadOnlyList<PeerCandidate>> FindAsync(IReadOnlyList<PairingEndpoint> endpoints,
        Func<PairingEndpoint, IReadOnlyList<PairingEndpoint>> current,
        Func<int, CancellationToken, Task<IReadOnlyList<MdnsHint>>> browse,
        Func<PairingLanScope, IPAddress, int, TimeSpan, CancellationToken, Task<NearbyDevice?>> probe,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var interfaces = endpoints.Where(e => e.Mode == PairingMode.Lan && e.Scope.InterfaceIndex > 0 && IsCurrent(e, current))
            .GroupBy(e => e.Scope.InterfaceIndex);
        var local = endpoints.Select(e => e.Scope.Address).ToHashSet();
        var results = await Task.WhenAll(interfaces.Select(async group =>
        {
            try
            {
                var hints = await browse(group.Key, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                return await Task.WhenAll(hints.Where(h => h.InterfaceIndex == group.Key && h.Port == PairingDiscovery.UdpPort)
                    .Select(h => h.Address).Distinct().Where(ip => !local.Contains(ip) && group.Any(e => e.Scope.ContainsHost(ip)))
                    .Take(8).Select(async ip =>
                {
                    var eligible = group.Where(e => e.Scope.ContainsHost(ip) && Allows(e, ip, current)).ToArray();
                    if (eligible.Length != 1) return null;
                    var binding = eligible[0];
                    try
                    {
                        var reply = await probe(binding.Scope, ip, PairingDiscovery.UdpPort, TimeSpan.FromMilliseconds(800), ct).ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();
                        return reply is { Fingerprint: { } pin } && reply.Address.Equals(ip) && Allows(binding, ip, current)
                            ? new PeerCandidate(reply.Name, pin, ip, DiscoveryBinding: binding, Methods: PeerDiscoveryMethod.Mdns,
                                AcceptsIncomingPairing: reply.AcceptsIncomingPairing) : null;
                    }
                    catch (Exception error) when (OptionalFailure(error)) { return null; }
                })).ConfigureAwait(false);
            }
            catch (Exception error) when (OptionalFailure(error)) { return []; }
        })).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return results.SelectMany(result => result).OfType<PeerCandidate>().ToArray();
    }

    internal static bool IsCurrent(PairingEndpoint endpoint, Func<PairingEndpoint, IReadOnlyList<PairingEndpoint>> current)
    {
        try { return current(endpoint).Any(e => PairingNetwork.SameEndpoint(e, endpoint)); }
        catch (Exception error) when (OptionalFailure(error)) { return false; }
    }

    internal static bool Allows(PairingEndpoint endpoint, IPAddress peer, Func<PairingEndpoint, IReadOnlyList<PairingEndpoint>> current)
    {
        try { return PairingNetwork.AllowsPeer(endpoint, endpoint.Scope.Address, peer, current(endpoint)); }
        catch (Exception error) when (OptionalFailure(error)) { return false; }
    }

    internal static bool OptionalFailure(Exception error) => error is IOException or SocketException or NetworkInformationException
        or PairingEndpointException or EntryPointNotFoundException or DllNotFoundException or TimeoutException;

    internal static IReadOnlyList<PeerCandidate> Merge(IReadOnlyList<PeerCandidate> broadcast, IReadOnlyList<PeerCandidate> mdns) =>
        broadcast.Concat(mdns).GroupBy(candidate => candidate.Fingerprint, StringComparer.Ordinal)
            .Select(group =>
            {
                // Prefer a usable route; keep the original broadcast preference among equally usable routes.
                var preferred = group.Select(peer => peer with { AcceptsIncomingPairing = group.FirstOrDefault(other =>
                    other.Address.Equals(peer.Address) && other.DiscoveryBinding == peer.DiscoveryBinding &&
                    other.AcceptsIncomingPairing is not null)?.AcceptsIncomingPairing })
                    .OrderBy(peer => peer.AcceptsIncomingPairing == false).First();
                return preferred with { Methods = group.Aggregate(PeerDiscoveryMethod.None, (methods, peer) => methods | peer.Methods) };
            })
            .OrderBy(peer => peer.Name, StringComparer.OrdinalIgnoreCase).ThenBy(peer => peer.Fingerprint, StringComparer.Ordinal).ToArray();

    internal static string Describe(PeerDiscoveryMethod methods) => string.Join(", ", new[]
    {
        methods.HasFlag(PeerDiscoveryMethod.Broadcast) ? $"UDP broadcast ({PairingDiscovery.UdpPort})" : null,
        methods.HasFlag(PeerDiscoveryMethod.Mdns) ? "mDNS + exact-address UDP reply" : null,
        methods.HasFlag(PeerDiscoveryMethod.Manual) ? "Manual exact-address UDP reply" : null,
        methods.HasFlag(PeerDiscoveryMethod.Tailscale) ? "Tailscale exact-address UDP reply" : null,
    }.OfType<string>());
}