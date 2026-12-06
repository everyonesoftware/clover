using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Clover.Service;

// Device-service private. The public host allowlists and reconstructs each command.
internal sealed partial class RepositoryEngine(string repositoryRoot)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly Actor LocalOwner = new("local-owner", new(StringComparer.Ordinal)
    {
        "readItems", "createItems", "createVersions", "modifyItems", "manageAccess", "manageCollections",
        "executeQueries", "readDiagnostics"
    });
    private static readonly Lazy<string> Schema = new(() =>
    {
        using var resource = typeof(RepositoryEngine).Assembly.GetManifestResourceStream("Clover.Service.RepositorySchema.sql")
            ?? throw new InvalidOperationException("Repository schema resource is missing.");
        using var reader = new StreamReader(resource);
        return reader.ReadToEnd();
    });

    public JsonElement Execute(JsonElement command) => ExecuteChecked(command, () => LocalOwner);
    public JsonElement Execute(JsonElement command, JsonElement actor) => ExecuteChecked(command, () => Actor.Parse(actor));

    private JsonElement ExecuteChecked(JsonElement command, Func<Actor> parseActor)
    {
        try
        {
            var actor = parseActor();
            var op = Text(command, "op");
            var args = Field(command, "args");
            if (args.ValueKind != JsonValueKind.Object) throw Failure("InvalidArgument", "args must be an object");

            string root = Path.GetFullPath(repositoryRoot);
            Directory.CreateDirectory(Path.Combine(root, "blobs"));
            Directory.CreateDirectory(Path.Combine(root, "staging"));
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(root, "metadata.sqlite3"), Pooling = false, DefaultTimeout = 10,
                ForeignKeys = true
            }.ToString());
            connection.Open();
            using (var configure = connection.CreateCommand())
            {
                configure.CommandText = "PRAGMA user_version";
                var version = (long)configure.ExecuteScalar()!;
                CheckSchemaVersion(version);
                configure.CommandText = "PRAGMA journal_mode=WAL";
                if (!string.Equals((string?)configure.ExecuteScalar(), "wal", StringComparison.OrdinalIgnoreCase))
                    throw Failure("InternalError", "could not enable repository WAL");
                configure.CommandText = "PRAGMA synchronous=FULL";
                configure.ExecuteNonQuery();
            }

            // An immediate transaction makes checks and mutations one snapshot and
            // serializes first-open bootstrap and content publication between processes.
            using var transaction = connection.BeginTransaction(deferred: false);
            var session = new Transaction(connection, transaction, root);
            var schemaVersion = session.Scalar<long>("PRAGMA user_version");
            CheckSchemaVersion(schemaVersion);
            if (schemaVersion == 0)
            {
                session.Write(Schema.Value);
                foreach (var key in new[] { "deviceId", "dataStoreId" })
                    session.Write("INSERT OR IGNORE INTO identity(key,value) VALUES ($p0,$p1)", key, Id());
                session.Write("PRAGMA user_version=1");
            }
            // Preserve the initialized identity even if the first command is denied,
            // as in the original engine; command authorization still runs in its own transaction.
            if (schemaVersion == 0)
            {
                transaction.Commit();
                using var firstCommand = connection.BeginTransaction(deferred: false);
                return ExecuteTransaction(new Transaction(connection, firstCommand, root), firstCommand, actor, op, args);
            }
            return ExecuteTransaction(session, transaction, actor, op, args);
        }
        catch (RepositoryError error) { return Error(error.Code, error.Message); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return Error("IoError", error.Message); }
        catch (ArgumentException error) { return Error("IoError", error.Message); }
        catch (JsonException error) { return Error("InvalidArgument", error.Message); }
        catch (Exception error) when (error is SqliteException or InvalidOperationException or OverflowException or InvalidCastException)
        { return Error("InternalError", error.Message); }
    }

    private static JsonElement ExecuteTransaction(Transaction session, SqliteTransaction transaction, Actor actor, string op, JsonElement args)
    {
        var response = Encode(new { ok = true, result = session.Dispatch(actor, op, args) });
        PublicationBoundary("ready");
        transaction.Commit();
        return response;
    }

    // Only the linked test harness implements this method. The production compiler
    // omits the calls entirely; there is no runtime switch for the fault hooks.
    static partial void PublicationBoundary(string phase);

    private static void CheckSchemaVersion(long version)
    {
        if (version > 1) throw Failure("InternalError", "repository schema is newer than this core");
    }

    private static JsonElement Error(string code, string message) => Encode(new { ok = false, error = new { code, message } });
    private static JsonElement Encode(object value) => JsonSerializer.SerializeToElement(value, JsonOptions);
    private static string Id() => Guid.NewGuid().ToString("D");
    private static RepositoryError Failure(string code, string message) => new(code, message);
    private static JsonElement Field(JsonElement v, string key) => v.ValueKind == JsonValueKind.Object && v.TryGetProperty(key, out var value) ? value : default;
    private static string? Nonempty(JsonElement v) => v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } text ? text : null;
    private static string Text(JsonElement v, string key) => Nonempty(Field(v, key)) ?? throw Failure("InvalidArgument", $"{key} must be a nonempty string");
    private static void Revision(JsonElement args, long actual)
    {
        var value = Field(args, "expectedRevision");
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out long expected) || expected < 1)
            throw Failure("InvalidArgument", "expectedRevision must be a positive integer");
        if (expected != actual) throw Failure("RevisionConflict", "revision is stale");
    }

    private sealed class RepositoryError(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }

    private sealed record Actor(string Principal, HashSet<string> Capabilities)
    {
        public static Actor Parse(JsonElement actor)
        {
            string principal = Text(actor, "principalId");
            var caps = Field(actor, "capabilities");
            if (caps.ValueKind != JsonValueKind.Array) throw Failure("PermissionDenied", "missing capabilities");
            var capabilities = new HashSet<string>(StringComparer.Ordinal);
            foreach (var cap in caps.EnumerateArray())
            {
                if (cap.ValueKind != JsonValueKind.String) throw Failure("InvalidArgument", "invalid capability");
                capabilities.Add(cap.GetString()!);
            }
            return new(principal, capabilities);
        }

        public void Require(string capability)
        {
            if (!Capabilities.Contains(capability)) throw Failure("PermissionDenied", "missing capability");
        }
    }

    private sealed partial class Transaction(SqliteConnection connection, SqliteTransaction transaction, string root)
    {
        private SqliteCommand Command(string sql, object[] values)
        {
            var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            for (int i = 0; i < values.Length; ++i) command.Parameters.AddWithValue("$p" + i, values[i]);
            return command;
        }

        public void Write(string sql, params object[] values)
        {
            using var command = Command(sql, values);
            command.ExecuteNonQuery();
        }

        public T Scalar<T>(string sql, params object[] values)
        {
            using var command = Command(sql, values);
            return command.ExecuteScalar() is T result ? result : throw Failure("InternalError", "missing or invalid repository value");
        }

        private T Required<T>(string sql, Func<SqliteDataReader, T> map, string missing, params object[] values)
        {
            using var command = Command(sql, values);
            using var reader = command.ExecuteReader();
            return reader.Read() ? map(reader) : throw Failure("NotFound", missing);
        }

        private IEnumerable<JsonElement> Rows(string sql, Func<SqliteDataReader, object> map, params object[] values)
        {
            using var command = Command(sql, values);
            using var reader = command.ExecuteReader();
            while (reader.Read()) yield return Encode(map(reader));
        }

        private string Now() => Scalar<string>("SELECT strftime('%Y-%m-%dT%H:%M:%fZ','now')");

        private static object Page(string field, IEnumerable<JsonElement> rows)
        {
            const int maxBytes = 400 * 1024, maxRecords = 500;
            // Include the complete success envelope; false is longer than true.
            int bytes = Encoding.UTF8.GetByteCount("""{"ok":true,"result":{"":[],"hasMore":false}}""") + Encoding.UTF8.GetByteCount(field);
            var records = new List<JsonElement>();
            bool hasMore = false;
            foreach (var row in rows)
            {
                int added = Encoding.UTF8.GetByteCount(row.GetRawText()) + (records.Count == 0 ? 0 : 1);
                if (records.Count == maxRecords || added > maxBytes - bytes) { hasMore = true; break; }
                records.Add(row);
                bytes += added;
            }
            return new Dictionary<string, object> { [field] = records, ["hasMore"] = hasMore };
        }

        public object Dispatch(Actor actor, string op, JsonElement args) => op switch
        {
            "health" => Health(actor),
            "listItems" => ListItems(actor),
            "getItem" => GetItem(actor, args),
            "createItem" => CreateItem(actor, args),
            "createVersion" => CreateVersion(actor, args),
            "renameItem" => RenameItem(actor, args),
            "setAccessPolicy" => SetAccessPolicy(actor, args),
            "listVersions" => ListVersions(actor, args),
            "readVersion" => ReadVersion(actor, args),
            "createCollection" => CreateCollection(actor, args),
            "listCollections" => ListCollections(actor),
            "listCollectionItems" => ListCollectionItems(actor, args),
            "addToCollection" or "removeFromCollection" or "deleteCollection" => ChangeCollection(actor, op, args),
            _ => throw Failure("UnsupportedOperation", "operation not supported")
        };

        private object Health(Actor actor)
        {
            actor.Require("readDiagnostics");
            return new
            {
                deviceId = Scalar<string>("SELECT value FROM identity WHERE key='deviceId'"),
                dataStoreId = Scalar<string>("SELECT value FROM identity WHERE key='dataStoreId'"),
                itemCount = Scalar<long>("SELECT COUNT(*) FROM items"),
                versionCount = Scalar<long>("SELECT COUNT(*) FROM versions"),
                status = "healthy"
            };
        }
    }
}
