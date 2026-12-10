using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Clover.Service.Pairing;

// Durable membership is independent of direct enrollment. Only explicit Create/Join
// can initialize it; a network message can replace an existing record, never create one.
internal sealed class LanMeshStore(string directory)
{
    private readonly string path = Path.Combine(directory, "lan-mesh-v1.json");
    private readonly object gate = new();
    // Changes only on local lifecycle transitions, not on signed revisions.
    private long epoch;
    internal long Epoch => Volatile.Read(ref epoch);
    private const int Limit = 16 * 1024;
    internal sealed record AdminBinding(string AdapterId, int PrefixLength);
    // Local-only metadata: signatures and ordinary roster frames never contain pairing generations.
    private sealed record Saved(string LocalPin, AdminBinding? Binding, byte[] Packet, Dictionary<string, Guid>? Admissions = null);
    internal sealed record Snapshot(LanMeshRoster Roster, AdminBinding? Binding, IReadOnlyDictionary<string, Guid> Admissions);

    internal bool HasRecord()
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    internal Snapshot? Read(X509Certificate2 identity, long? expectedEpoch = null)
    {
        lock (gate)
        {
            RequireEpoch(expectedEpoch);
            return ReadCore(LanMeshCodec.Pin(identity));
        }
    }

    internal void Create(X509Certificate2 identity, LanMeshRoster roster, AdminBinding? binding, Action recheck, CancellationToken ct,
        long? expectedEpoch = null)
    {
        lock (gate)
        {
            RequireEpoch(expectedEpoch);
            var local = LanMeshCodec.Pin(identity);
            if (ReadCore(local) is not null) throw new IOException("This installation already has a LAN mesh.");
            Write(local, roster, binding, false, recheck, ct);
            Interlocked.Increment(ref epoch);
        }
    }

    internal LanMeshRoster Admit(X509Certificate2 identity, LanMeshMember candidate, Guid generation, Action<Snapshot> recheck, CancellationToken ct,
        long expectedEpoch)
    {
        lock (gate)
        {
            RequireEpoch(expectedEpoch);
            string local = LanMeshCodec.Pin(identity);
            var active = ReadCore(local) ?? throw NoMesh();
            var roster = active.Roster;
            if (roster.AdminPin != local) throw new IOException("Only the LAN mesh administrator can admit a device.");
            if (roster.Find(candidate.Pin) is not null) throw new IOException("This device is already a member.");
            if (roster.Members.Count == 16 || roster.Revision == uint.MaxValue) throw new IOException("The LAN mesh roster is full.");
            ct.ThrowIfCancellationRequested();
            recheck(active);
            var signed = LanMeshCodec.Sign(identity, roster.Network, roster.Revision + 1, roster.Members.Append(candidate));
            var admissions = new Dictionary<string, Guid>(active.Admissions) { [candidate.Pin] = generation };
            Write(local, signed, active.Binding, true, () => recheck(active), ct, admissions);
            return signed;
        }
    }

    internal void Remove(X509Certificate2 identity, string memberPin, CancellationToken ct, long expectedEpoch)
    {
        lock (gate)
        {
            RequireEpoch(expectedEpoch);
            string local = LanMeshCodec.Pin(identity);
            var active = ReadCore(local) ?? throw NoMesh();
            var roster = active.Roster;
            if (local != roster.AdminPin) throw new IOException("Only the LAN mesh administrator can remove a device.");
            if (memberPin == local) throw new IOException("Use Reset local mesh for this device.");
            if (roster.Find(memberPin) is null) throw new IOException("The selected device is not a member.");
            if (roster.Revision == uint.MaxValue) throw new IOException("The LAN mesh cannot publish another roster revision.");
            ct.ThrowIfCancellationRequested();
            var signed = LanMeshCodec.Sign(identity, roster.Network, roster.Revision + 1, roster.Members.Where(m => m.Pin != memberPin));
            Write(local, signed, active.Binding, true, static () => { }, ct, active.Admissions);
        }
    }

    internal void ResetLocal(X509Certificate2 identity, bool administrator, CancellationToken ct, long expectedEpoch)
    {
        lock (gate)
        {
            RequireEpoch(expectedEpoch);
            var active = ReadCore(LanMeshCodec.Pin(identity)) ?? throw NoMesh();
            if ((active.Binding is not null) != administrator) throw new IOException("The local LAN mesh role changed.");
            ct.ThrowIfCancellationRequested();
            File.Delete(path);
            Interlocked.Increment(ref epoch);
        }
    }

    private void RequireEpoch(long? expected)
    {
        if (expected is { } value && value != epoch) throw new IOException("The local LAN mesh changed. Try again.");
    }

    internal LanMeshRoster Accept(X509Certificate2 identity, string peer, LanMeshRoster incoming, bool allowStale,
        Action recheck, CancellationToken ct, long? expectedEpoch = null)
    {
        lock (gate)
        {
            RequireEpoch(expectedEpoch);
            return AcceptCore(identity, peer, incoming, allowStale, recheck, ct);
        }
    }

    internal ValueTask Reply(X509Certificate2 identity, string peer, LanMeshRoster incoming,
        Func<LanMeshRoster, ValueTask> write, Action recheck, CancellationToken ct, long? expectedEpoch = null)
    {
        lock (gate)
        {
            RequireEpoch(expectedEpoch);
            return write(AcceptCore(identity, peer, incoming, true, recheck, ct));
        }
    }

    internal ValueTask ReplyJoin(X509Certificate2 identity, string peer, Guid? generation, Func<LanMeshRoster, ValueTask> write,
        Action<Snapshot> recheck, long epoch)
    {
        lock (gate)
        {
            RequireEpoch(epoch);
            var local = LanMeshCodec.Pin(identity);
            var active = ReadCore(local) ?? throw NoMesh();
            if (active.Binding is null || local != active.Roster.AdminPin || generation is null ||
                !active.Admissions.TryGetValue(peer, out var admitted) || generation != admitted) throw Mismatch();
            LanMeshProtocol.RequireMembers(active.Roster, local, peer);
            recheck(active);
            return write(active.Roster);
        }
    }

    private LanMeshRoster AcceptCore(X509Certificate2 identity, string peer, LanMeshRoster incoming, bool allowStale,
        Action recheck, CancellationToken ct)
    {
        string local = LanMeshCodec.Pin(identity);
        var active = ReadCore(local) ?? throw NoMesh();
        var roster = active.Roster;
        LanMeshProtocol.ValidateAgainst(roster, incoming, local, peer, allowStale);
        if (active.Binding is not null && !roster.Admin.Address.Equals(incoming.Admin.Address)) throw Mismatch();
        ct.ThrowIfCancellationRequested();
        recheck();
        if (incoming.Revision <= roster.Revision) return roster;
        Write(local, incoming, active.Binding, true, recheck, ct, active.Admissions);
        return incoming;
    }

    private Snapshot? ReadCore(string local)
    {
        try
        {
            var saved = JsonSerializer.Deserialize<Saved>(PairingFiles.Read(path, Limit));
            if (saved?.Packet is null || saved.LocalPin != local) throw Mismatch();
            var roster = LanMeshCodec.Decode(saved.Packet);
            Validate(local, roster, saved.Binding);
            var admissions = saved.Admissions ?? [];
            if (saved.Binding is null && admissions.Count != 0 || admissions.Any(p => p.Value == Guid.Empty || p.Key == local || roster.Find(p.Key) is null))
                throw Mismatch();
            return new(roster, saved.Binding, admissions);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (JsonException error) { throw new IOException("The local LAN mesh record is invalid.", error); }
    }

    private void Write(string local, LanMeshRoster roster, AdminBinding? binding, bool replace, Action recheck, CancellationToken ct,
        IReadOnlyDictionary<string, Guid>? admissions = null)
    {
        Validate(local, roster, binding);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Saved(local, binding, roster.Packet.ToArray(),
            admissions?.Where(p => roster.Find(p.Key) is not null).ToDictionary()));
        if (bytes.Length > Limit) throw new IOException("The LAN mesh record exceeds its size limit.");
        PairingFiles.Write(path, bytes, replace, ct, recheck);
    }

    private static void Validate(string local, LanMeshRoster roster, AdminBinding? binding)
    {
        if (roster.Find(local) is null || (local == roster.AdminPin) != (binding is not null) ||
            binding is { } b && (string.IsNullOrEmpty(b.AdapterId) || b.AdapterId.Length > 128 ||
                !PairingLanScope.TryCreate(roster.Admin.Address, b.PrefixLength, interfaceIndex: 1, out _))) throw Mismatch();
    }

    internal static IOException NoMesh() => new("Create or join a LAN mesh first.");
    private static AuthenticationException Mismatch() => new("The saved LAN mesh does not match this Clover identity or binding.");
}
