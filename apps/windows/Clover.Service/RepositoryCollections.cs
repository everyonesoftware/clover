using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Clover.Service;

internal sealed partial class RepositoryEngine
{
    private sealed partial class Transaction
    {
        private sealed record CollectionRecord(string id, string name, long revision, string createdAt);
        private static CollectionRecord Collection(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetString(3));

        private CollectionRecord OwnedCollection(Actor actor, string id) =>
            Required("SELECT id,name,revision,created,owner FROM collections WHERE id=$p0", r =>
            {
                if (r.GetString(4) != actor.Principal) throw Failure("PermissionDenied", "collection is private");
                return Collection(r);
            }, "collection not found", id);

        private object CreateCollection(Actor actor, JsonElement args)
        {
            actor.Require("manageCollections");
            var id = Id();
            Write("INSERT INTO collections VALUES ($p0,$p1,$p2,1,$p3)", id, Text(args, "name"), actor.Principal, Now());
            return OwnedCollection(actor, id);
        }

        private object ListCollections(Actor actor)
        {
            actor.Require("readItems");
            return Page("collections", Rows("SELECT id,name,revision,created FROM collections WHERE owner=$p0 ORDER BY created,id LIMIT 501",
                Collection, actor.Principal));
        }

        private object ListCollectionItems(Actor actor, JsonElement args)
        {
            actor.Require("readItems");
            var id = Text(args, "collectionId");
            OwnedCollection(actor, id);
            return Page("items", Rows(ItemRows + " JOIN memberships m ON m.item_id=i.id WHERE m.collection_id=$p1 AND " + Readable +
                " ORDER BY m.item_id LIMIT 501", ItemRecord, actor.Principal, id));
        }

        private object ChangeCollection(Actor actor, string op, JsonElement args)
        {
            actor.Require("manageCollections");
            var id = Text(args, "collectionId");
            Revision(args, OwnedCollection(actor, id).revision);
            if (op == "deleteCollection")
            {
                Write("DELETE FROM collections WHERE id=$p0", id);
                return new { deleted = true };
            }

            var item = Text(args, "itemId");
            if (op == "addToCollection")
            {
                actor.Require("readItems");
                Authorize(actor, item, write: false);
                Write("INSERT OR IGNORE INTO memberships VALUES ($p0,$p1)", id, item);
            }
            else Write("DELETE FROM memberships WHERE collection_id=$p0 AND item_id=$p1", id, item);
            Write("UPDATE collections SET revision=revision+1 WHERE id=$p0", id);
            return OwnedCollection(actor, id);
        }
    }
}
