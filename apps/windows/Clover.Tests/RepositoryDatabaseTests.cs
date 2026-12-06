using System.Text;
using System.Text.Json;
using Clover.Client;
using Clover.Service;
using static RepositoryRecovery;

internal static class RepositoryDatabaseTests
{
    public static async Task Run()
    {
        using var fixture = new Fixture();
        await CheckSchemaAndAtomicAudit(fixture);
        await CheckPageBudgets();
    }

    private static async Task CheckSchemaAndAtomicAudit(Fixture f)
    {
        var before = Result(Call(f.Repo, "health", new { }));
        using (var db = Open(f.Root))
            Require((long)Sql(db, "PRAGMA user_version")! == 1, "schema version 1 on disk");
        var item = Result(Import(f.Repo, f.Source));
        var itemId = item.GetProperty("id").GetString();
        var policyId = item.GetProperty("accessPolicyId").GetString();
        JsonElement Grant(params string[] readers) => Call(f.Repo, "setAccessPolicy", new { itemId, expectedRevision = 1, readers });
        var versionId = item.GetProperty("currentVersionId").GetString();
        var reader = JsonSerializer.SerializeToElement(new { principalId = "reader", capabilities = new[] { "readItems" } });
        JsonElement Read() => f.Repo.Execute(JsonSerializer.SerializeToElement(new { op = "readVersion", args = new { versionId } }), reader);
        Require(Code(Read()) == "PermissionDenied", "reader starts denied");
        using (var db = Open(f.Root))
            _ = Sql(db, "CREATE TRIGGER reject_audit BEFORE INSERT ON audit BEGIN SELECT RAISE(ABORT,'audit fault'); END");
        Require(Code(Grant("reader")) == "InternalError", "audit fault fails policy mutation");
        Require(Code(Read()) == "PermissionDenied", "failed audit cannot publish a grant");
        using (var db = Open(f.Root))
        {
            Require((long)Sql(db, "SELECT revision FROM policies")! == 1 && (long)Sql(db, "SELECT COUNT(*) FROM audit")! == 0, "policy and audit rolled back together");
            _ = Sql(db, "DROP TRIGGER reject_audit");
        }
        Require(Result(Grant("reader", "reader", "aaa")).GetProperty("readers").EnumerateArray().Select(v => v.GetString()).SequenceEqual(new[] { "aaa", "reader" }), "deduplicated sorted policy readers");
        _ = Result(Read());
        using (var db = Open(f.Root))
        {
            Require((string?)Sql(db, "SELECT policy_id FROM audit") == policyId && (long)Sql(db, "SELECT revision FROM audit")! == 2 &&
                (string?)Sql(db, "SELECT readers FROM audit") == "[\"aaa\",\"reader\"]", "audit stores the exact committed policy revision and readers");
        }

        using var start = new Barrier(3);
        Task<JsonElement> Rename(string name) => Task.Run(() =>
        {
            if (!start.SignalAndWait(TimeSpan.FromSeconds(10))) throw new Exception("Revision race did not start");
            return Call(new RepositoryEngine(f.Root), "renameItem", new { itemId, expectedRevision = 1, name });
        });
        var first = Rename("first");
        var second = Rename("second");
        Require(start.SignalAndWait(TimeSpan.FromSeconds(10)), "start concurrent revision writers");
        var writes = await Task.WhenAll(first, second);
        Require(writes.Count(r => r.GetProperty("ok").GetBoolean()) == 1 && Code(writes.Single(r => !r.GetProperty("ok").GetBoolean())) == "RevisionConflict", "concurrent revision updates have exactly one winner");
        var reopened = new RepositoryEngine(f.Root);
        var after = Result(Call(reopened, "health", new { }));
        var saved = Result(Call(reopened, "getItem", new { itemId }));
        Require(before.GetProperty("deviceId").GetString() == after.GetProperty("deviceId").GetString() &&
            before.GetProperty("dataStoreId").GetString() == after.GetProperty("dataStoreId").GetString() &&
            saved.GetProperty("revision").GetInt64() == 2 && saved.GetProperty("accessPolicyRevision").GetInt64() == 2, "stable identity and independent persisted revisions");
        using (var db = Open(f.Root)) _ = Sql(db, "PRAGMA user_version=99");
        Require(Code(Call(reopened, "health", new { })) == "InternalError", "reject forward schema");
        using (var db = Open(f.Root)) Require((long)Sql(db, "PRAGMA user_version")! == 99, "forward schema left unchanged");
        Console.WriteLine("PASS schema version, atomic policy audit and competing revisions");
    }

    private static async Task CheckPageBudgets()
    {
        using var f = new Fixture();
        for (var i = 0; i < 500; ++i) _ = Result(Call(f.Repo, "createCollection", new { name = "collection" }));
        var full = Result(Call(f.Repo, "listCollections", new { }));
        Require(full.GetProperty("collections").GetArrayLength() == 500 && !full.GetProperty("hasMore").GetBoolean(), "exactly 500 rows do not truncate");
        _ = Result(Call(f.Repo, "createCollection", new { name = "additional" }));
        var truncated = Result(Call(f.Repo, "listCollections", new { }));
        Require(truncated.GetProperty("collections").GetArrayLength() == 500 && truncated.GetProperty("hasMore").GetBoolean(), "501 rows expose prefix and truncation");
        const int budget = 400 * 1024;
        var name = string.Concat(Enumerable.Repeat("界\"\u0001😀", 200));
        using (var db = Open(f.Root))
        {
            using var command = db.CreateCommand();
            command.CommandText = "UPDATE collections SET name=$name";
            command.Parameters.AddWithValue("$name", name);
            command.ExecuteNonQuery();
        }
        var envelope = Call(f.Repo, "listCollections", new { });
        var page = Result(envelope);
        var rows = page.GetProperty("collections");
        Require(rows.GetArrayLength() is > 0 and < 500 && page.GetProperty("hasMore").GetBoolean() &&
            Encoding.UTF8.GetByteCount(envelope.GetRawText()) <= budget && rows.EnumerateArray().All(row => row.GetProperty("name").GetString() == name), "byte bound counts actual complete escaped Unicode envelope");
        Console.WriteLine("PASS repository listing row and escaped UTF-8 envelope limits");

        // The public response must not re-escape already budgeted names into a frame
        // larger than the application protocol permits.
        using (var db = Open(f.Root))
            _ = Sql(db, $"UPDATE collections SET name='{new string('<', 1024)}'");
        using var exchange = new MemoryStream();
        await Frames.WriteAsync(exchange, WireJson.Bytes(new WireRequest("listCollections", WireJson.Element(new { }))));
        long responseOffset = exchange.Position;
        exchange.Position = 0;
        await new ServiceSession(f.Repo, Path.Combine(f.Root, "unused")).RunAsync(exchange, CancellationToken.None);
        exchange.Position = responseOffset;
        var frame = await Frames.ReadAsync(exchange);
        var wirePage = WireJson.Read<WireResponse>(frame);
        Require(wirePage.Ok && wirePage.Result.GetProperty("hasMore").GetBoolean() && frame.Length <= budget + 40,
            "public transport keeps the already budgeted response small");
        Console.WriteLine("PASS large public listing retains repository byte budget");
    }

    private static string? Code(JsonElement envelope) => envelope.TryGetProperty("error", out var error) ? error.GetProperty("code").GetString() : null;

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "clover-database-" + Guid.NewGuid().ToString("N"));
        public string Source => Path.Combine(Root, "source");
        public RepositoryEngine Repo { get; }
        public Fixture()
        {
            Directory.CreateDirectory(Root);
            File.WriteAllText(Source, "database fixture bytes");
            Repo = new RepositoryEngine(Root);
        }
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
