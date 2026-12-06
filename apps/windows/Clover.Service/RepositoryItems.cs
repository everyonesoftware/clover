using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Clover.Service;

internal sealed partial class RepositoryEngine
{
    private sealed partial class Transaction
    {
        private const string ItemRows = """
            SELECT i.id,i.name,i.content_type,i.revision,i.current_version,i.policy_id,p.revision,
                   i.created,i.modified,v.bytes,v.sha
            FROM items i JOIN policies p ON i.policy_id=p.id JOIN versions v ON v.id=i.current_version
            """;
        private const string VersionRows = "SELECT id,item_id,sha,bytes,created FROM versions";
        private const string Readable = "(p.owner=$p0 OR EXISTS (SELECT 1 FROM json_each(p.readers) WHERE type='text' AND value=$p0))";

        private static object ItemRecord(SqliteDataReader r) => new
        {
            id = r.GetString(0), name = r.GetString(1), contentType = r.GetString(2), revision = r.GetInt64(3),
            currentVersionId = r.GetString(4), accessPolicyId = r.GetString(5), accessPolicyRevision = r.GetInt64(6),
            createdAt = r.GetString(7), modifiedAt = r.GetString(8),
            attributes = new { byteLength = r.GetInt64(9), sha256 = r.GetString(10) }, properties = new { }
        };

        private sealed record VersionRecord(string id, string itemId, string sha256, long byteLength, string createdAt);
        private static VersionRecord Version(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetString(4));
        private sealed record Policy(string Id, long Revision, string Owner, string ReadersJson);

        private object Item(string id) => Required(ItemRows + " WHERE i.id=$p0", ItemRecord, "item not found", id);

        private Policy Authorize(Actor actor, string item, bool write)
        {
            var policy = Required("SELECT p.id,p.revision,p.owner,p.readers FROM policies p JOIN items i ON i.policy_id=p.id WHERE i.id=$p0",
                r => new Policy(r.GetString(0), r.GetInt64(1), r.GetString(2), r.GetString(3)), "item not found", item);
            if (policy.Owner == actor.Principal) return policy;
            if (!write)
            {
                try
                {
                    using var readers = JsonDocument.Parse(policy.ReadersJson);
                    if (readers.RootElement.ValueKind == JsonValueKind.Array &&
                        readers.RootElement.EnumerateArray().Any(r => r.ValueKind == JsonValueKind.String && r.GetString() == actor.Principal))
                        return policy;
                }
                catch (JsonException) { /* Invalid persisted reader data never grants access. */ }
            }
            throw Failure("PermissionDenied", "item policy denies access");
        }

        private object GetItem(Actor actor, JsonElement args)
        {
            actor.Require("readItems");
            var item = Text(args, "itemId");
            Authorize(actor, item, write: false);
            return Item(item);
        }

        private object ListItems(Actor actor)
        {
            actor.Require("readItems");
            return Page("items", Rows(ItemRows + " WHERE " + Readable + " ORDER BY i.created,i.id LIMIT 501", ItemRecord, actor.Principal));
        }

        private object CreateItem(Actor actor, JsonElement args)
        {
            actor.Require("createItems");
            var name = Text(args, "name");
            var type = Text(args, "contentType");
            var blob = Ingest(root, Text(args, "sourcePath"));
            string item = Id(), version = Id(), policy = Id(), now = Now();
            Write("INSERT INTO policies VALUES ($p0,$p1,1,'[]')", policy, actor.Principal);
            Write("INSERT INTO items VALUES ($p0,$p1,$p2,1,$p3,$p4,$p5,$p5)", item, name, type, version, policy, now);
            PublicationBoundary("metadata");
            Write("INSERT INTO versions VALUES ($p0,$p1,$p2,$p3,$p4)", version, item, blob.Hash, blob.Length, now);
            return Item(item);
        }

        private object CreateVersion(Actor actor, JsonElement args)
        {
            actor.Require("createVersions");
            var item = Text(args, "itemId");
            Authorize(actor, item, write: true);
            CheckItemRevision(args, item);
            var blob = Ingest(root, Text(args, "sourcePath"));
            string version = Id(), now = Now();
            Write("INSERT INTO versions VALUES ($p0,$p1,$p2,$p3,$p4)", version, item, blob.Hash, blob.Length, now);
            Write("UPDATE items SET current_version=$p0,revision=revision+1,modified=$p1 WHERE id=$p2", version, now, item);
            return Item(item);
        }

        private void CheckItemRevision(JsonElement args, string item) => Revision(args,
            Required("SELECT i.revision FROM items i JOIN versions v ON v.id=i.current_version WHERE i.id=$p0", r => r.GetInt64(0), "item not found", item));

        private object RenameItem(Actor actor, JsonElement args)
        {
            actor.Require("modifyItems");
            var item = Text(args, "itemId");
            Authorize(actor, item, write: true);
            CheckItemRevision(args, item);
            Write("UPDATE items SET name=$p0,revision=revision+1,modified=$p1 WHERE id=$p2", Text(args, "name"), Now(), item);
            return Item(item);
        }

        private object SetAccessPolicy(Actor actor, JsonElement args)
        {
            actor.Require("manageAccess");
            var policy = Authorize(actor, Text(args, "itemId"), write: true);
            Revision(args, policy.Revision);
            var values = Field(args, "readers");
            if (values.ValueKind != JsonValueKind.Array) throw Failure("InvalidArgument", "readers must be an array");
            // Match the original UTF-8 byte order (UTF-16 ordinal order differs for supplementary characters).
            var readers = new SortedSet<string>(Comparer<string>.Create((a, b) =>
                Encoding.UTF8.GetBytes(a!).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(b!))));
            foreach (var value in values.EnumerateArray())
                readers.Add(Nonempty(value) ?? throw Failure("InvalidArgument", "reader must be a nonempty principal"));
            var json = Encode(readers).GetRawText();
            var next = checked(policy.Revision + 1);
            Write("UPDATE policies SET revision=$p0,readers=$p1 WHERE id=$p2", next, json, policy.Id);
            Write("INSERT INTO audit VALUES ($p0,$p1,$p2,$p3,$p4,$p5)", Id(), policy.Id, actor.Principal, next, json, Now());
            return new { id = policy.Id, revision = next, ownerPrincipalId = policy.Owner, readers };
        }

        private object ListVersions(Actor actor, JsonElement args)
        {
            actor.Require("readItems");
            var item = Text(args, "itemId");
            Authorize(actor, item, write: false);
            return Page("versions", Rows(VersionRows + " WHERE item_id=$p0 ORDER BY created,id LIMIT 501", Version, item));
        }

        private object ReadVersion(Actor actor, JsonElement args)
        {
            actor.Require("readItems");
            var version = Required(VersionRows + " WHERE id=$p0", Version, "version not found", Text(args, "versionId"));
            Authorize(actor, version.itemId, write: false);
            if (version.byteLength < 0) throw Failure("IntegrityError", "invalid length");
            if (version.sha256.Length != 64 || version.sha256.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
                throw Failure("IntegrityError", "invalid stored blob hash");
            string path = Path.Combine(root, "blobs", version.sha256);
            VerifyBlob(path, version.sha256, version.byteLength);
            return new { path, version };
        }
    }
}
