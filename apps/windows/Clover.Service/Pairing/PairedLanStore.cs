using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Clover.Service.Pairing;

// The owner serializes Refresh/Merge with current pairing reads. No transport or
// discovery address in this store can create a local direct grant.
internal sealed class PairedLanStore(string directory)
{
    private readonly string path = Path.Combine(directory, "paired-lan-statements.v1");
    private readonly string marker = Path.Combine(directory, "paired-lan-sequence-initialized.v1");
    private View? current;
    private bool markerVerified;

    internal sealed record View(string Local, string[] Roots, IReadOnlyDictionary<string, PairedLanStatement> Statements,
        IReadOnlySet<string> Members, IReadOnlyDictionary<string, string> FirstHops)
    {
        internal byte[] Bundle() => PairedLanCodec.EncodeBundle(Statements.Values);
    }

    internal View Refresh(X509Certificate2 identity, string name, IEnumerable<IPAddress> addresses, IEnumerable<string> roots,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var local = PairedLanCodec.Pin(identity);
        var direct = roots.Order(StringComparer.Ordinal).ToArray();
        if (!identity.HasPrivateKey || direct.Length > PairedLanCodec.RoomLimit || direct.Contains(local) ||
            direct.Distinct().Count() != direct.Length || direct.Any(pin => !PairedLanCodec.ValidPin(pin))) throw Invalid();
        var ordered = PairedLanCodec.OrderAddresses(addresses);
        var saved = current?.Statements ?? Load(local);
        if (current is { } active && active.Local != local) throw Invalid();
        var prior = saved.GetValueOrDefault(local);
        if (prior is not null && name == prior.Name && ordered.SequenceEqual(prior.Addresses) && direct.SequenceEqual(prior.Neighbors))
        {
            EnsureMarker(local, ct);
            return current ??= NewView(local, direct, saved);
        }
        if (prior?.Sequence == long.MaxValue) throw Invalid();
        var next = new Dictionary<string, PairedLanStatement>(saved, StringComparer.Ordinal)
        {
            [local] = PairedLanCodec.Sign(identity, (prior?.Sequence ?? 0) + 1, name, ordered, direct),
        };
        Save(next, ct);
        EnsureMarker(local, ct);
        return current = NewView(local, direct, next);
    }

    internal View Merge(View before, string sender, IReadOnlyList<PairedLanStatement> records, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ReferenceEquals(current, before) || !before.Members.Contains(sender) || sender == before.Local ||
            !records.Any(s => s.Pin == sender)) throw new AuthenticationException("The paired LAN peer is not currently authorized.");
        if (records.Count is < 1 or > PairedLanCodec.RoomLimit || records.Select(s => s.Pin).Distinct().Count() != records.Count)
            throw Invalid();
        var candidates = new Dictionary<string, PairedLanStatement>(before.Statements, StringComparer.Ordinal);
        foreach (var incoming in records)
        {
            if (candidates.TryGetValue(incoming.Pin, out var old))
            {
                if (incoming.Sequence < old.Sequence) continue;
                if (incoming.Sequence == old.Sequence)
                {
                    if (!incoming.SameBody(old)) throw Invalid();
                    continue;
                }
            }
            // Forwarding cannot replace the authoritative local counter/body.
            if (incoming.Pin == before.Local) throw Invalid();
            candidates[incoming.Pin] = incoming;
        }
        var effective = NewView(before.Local, before.Roots, candidates);
        foreach (var pin in candidates.Keys.Where(pin => !before.Statements.ContainsKey(pin) && !effective.Members.Contains(pin)).ToArray())
            candidates.Remove(pin);
        if (candidates.Count > PairedLanCodec.RoomLimit) throw Invalid();
        if (!effective.Members.Contains(sender))
        {
            // Keep authenticated withdrawals as anti-replay evidence, but a
            // connection that loses authorization cannot introduce any new trust.
            if (effective.Members.IsSubsetOf(before.Members) && Changed())
            {
                Save(candidates, ct);
                current = effective;
            }
            throw new AuthenticationException("The paired LAN peer is no longer authorized.");
        }
        if (!Changed()) return before;
        Save(candidates, ct);
        return current = effective;

        bool Changed() => candidates.Count != before.Statements.Count ||
            candidates.Any(s => !ReferenceEquals(before.Statements.GetValueOrDefault(s.Key), s.Value));
    }

    private static View NewView(string local, string[] roots, IReadOnlyDictionary<string, PairedLanStatement> statements)
    {
        var members = roots.ToHashSet(StringComparer.Ordinal);
        var firstHops = roots.ToDictionary(pin => pin, StringComparer.Ordinal);
        // Roots enter the FIFO in pin order. Within each distance, all paths from
        // a smaller first hop are visited before paths from a larger first hop.
        var pending = new Queue<string>(roots);
        while (pending.TryDequeue(out var pin))
        {
            if (!statements.TryGetValue(pin, out var author)) continue;
            foreach (var peer in author.Neighbors)
                if (peer != local && statements.TryGetValue(peer, out var neighbor) && neighbor.Neighbors.Contains(pin) && members.Add(peer))
                {
                    firstHops.Add(peer, firstHops[pin]);
                    pending.Enqueue(peer);
                }
        }
        return new(local, roots, statements, members, firstHops);
    }

    private IReadOnlyDictionary<string, PairedLanStatement> Load(string local)
    {
        byte[] bytes;
        try { bytes = PairingFiles.Read(path, PairedLanCodec.BundleLimit); }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            if (ReadMarker() is not null) throw Invalid();
            return new Dictionary<string, PairedLanStatement>(StringComparer.Ordinal);
        }
        var saved = PairedLanCodec.DecodeBundle(bytes).ToDictionary(s => s.Pin, StringComparer.Ordinal);
        // An initialized marker is also a binding — a remote record matching a
        // different identity in the bundle must never substitute for the author.
        if (!saved.ContainsKey(local) || ReadMarker() is { } pin && pin != local) throw Invalid();
        return saved;
    }

    private string? ReadMarker()
    {
        try { return Encoding.ASCII.GetString(PairingFiles.Read(marker, 64)); }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private void EnsureMarker(string pin, CancellationToken ct)
    {
        if (markerVerified) return;
        var prior = ReadMarker();
        if (prior is null) PairingFiles.Write(marker, Encoding.ASCII.GetBytes(pin), replace: false, ct);
        else if (prior != pin) throw Invalid();
        markerVerified = true;
    }

    private void Save(IReadOnlyDictionary<string, PairedLanStatement> records, CancellationToken ct) =>
        PairingFiles.Write(path, PairedLanCodec.EncodeBundle(records.Values), replace: true, ct);

    private static InvalidDataException Invalid() => new("Paired LAN identity, sequence, or room state is invalid or exceeds capacity.");
}
