using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace Clover.Service.Pairing;

// Inventory is an address hint, not proof of Clover or enrollment authority.
internal static class PairingTailscaleStatus
{
    internal const int OutputLimit = 2 * 1024 * 1024;
    internal const int PeerLimit = 256;

    internal static HashSet<IPAddress> Parse(ReadOnlyMemory<byte> json, IPAddress expected, bool selfOnly = false)
    {
        if (json.Length > OutputLimit) throw Invalid();
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 24, AllowDuplicateProperties = false });
        var root = document.RootElement;
        if (!HasString(root, "BackendState", "Running") || !HasTrue(root, "TUN") ||
            !root.TryGetProperty("Self", out var self) || !HasString(self, "OS", "windows") ||
            Address(root) is not { } rootAddress || !rootAddress.Equals(expected) ||
            Address(self) is not { } selfAddress || !selfAddress.Equals(expected)) throw Invalid();
        if (selfOnly) return [];
        if (!root.TryGetProperty("Peer", out var peers)) throw Invalid();
        if (peers.ValueKind == JsonValueKind.Null) return [];
        if (peers.ValueKind != JsonValueKind.Object) throw Invalid();
        var seen = new HashSet<IPAddress> { expected };
        var eligible = new HashSet<IPAddress>();
        int count = 0;
        foreach (var entry in peers.EnumerateObject())
        {
            if (++count > PeerLimit || entry.Value.ValueKind != JsonValueKind.Object) throw Invalid();
            var node = entry.Value;
            if (Address(node) is not { } address) continue; // IPv6-only/non-device records are not targets.
            if (!seen.Add(address)) throw Invalid();
            if (HasString(node, "OS", "windows") && HasTrue(node, "InNetworkMap") &&
                (!node.TryGetProperty("Expired", out var expired) || expired.ValueKind == JsonValueKind.False))
                eligible.Add(address);
        }
        return eligible;
    }

    private static IPAddress? Address(JsonElement node)
    {
        if (!node.TryGetProperty("TailscaleIPs", out var ips) || ips.ValueKind == JsonValueKind.Null) return null;
        if (ips.ValueKind != JsonValueKind.Array || ips.GetArrayLength() > 16) throw Invalid();
        IPAddress? ipv4 = null;
        foreach (var value in ips.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } text ||
                !IPAddress.TryParse(text, out var ip)) throw Invalid();
            if (ip.AddressFamily != AddressFamily.InterNetwork)
            {
                if (ip.IsIPv4MappedToIPv6 || ip.ScopeId != 0) throw Invalid();
                continue;
            }
            if (ip.ToString() != text || ipv4 is not null || !PairingNetwork.IsTailscaleDevice(ip)) throw Invalid();
            ipv4 = ip;
        }
        return ipv4;
    }

    private static bool HasString(JsonElement node, string property, string expected) => node.ValueKind == JsonValueKind.Object &&
        node.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String && value.ValueEquals(expected);
    private static bool HasTrue(JsonElement node, string property) => node.ValueKind == JsonValueKind.Object &&
        node.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;
    private static InvalidDataException Invalid() => new("Tailscale did not report an unambiguous Windows tunnel and peer inventory.");
}
