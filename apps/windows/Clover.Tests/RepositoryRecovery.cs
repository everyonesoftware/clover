using System.Diagnostics;
using System.Text.Json;
using Clover.Service;
using Microsoft.Data.Sqlite;

internal static class RepositoryRecovery
{
    public static async Task Run()
    {
        foreach (string phase in new[] { "staged", "published", "metadata", "ready" })
        {
            string root = Path.Combine(Path.GetTempPath(), "clover-recovery-" + Guid.NewGuid().ToString("N"));
            try
            {
                var source = Path.Combine(root, "input");
                var repo = new RepositoryEngine(root);
                var before = Result(Call(repo, "health", new { }));
                File.WriteAllText(source, "durable fixture bytes");
                var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
                if (string.Equals(Path.GetFileNameWithoutExtension(start.FileName), "dotnet", StringComparison.OrdinalIgnoreCase))
                    start.ArgumentList.Add(typeof(RepositoryRecovery).Assembly.Location);
                foreach (var arg in new[] { "--repository-crash-fixture", root, phase }) start.ArgumentList.Add(arg);
                using var child = Process.Start(start) ?? throw new Exception("Could not start recovery fixture");
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                try { await child.WaitForExitAsync(deadline.Token); }
                catch (OperationCanceledException) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); throw; }
                Require(child.ExitCode == 86, $"abrupt publication boundary {phase} was not reached (child exit {child.ExitCode})");
                var reopened = new RepositoryEngine(root);
                Require(JsonElement.DeepEquals(before, Result(Call(reopened, "health", new { }))), $"unchanged health after {phase}");
                Require(Result(Call(reopened, "listItems", new { })).GetProperty("items").GetArrayLength() == 0, $"no item visible after {phase}");
                using (var db = Open(root))
                    Require((long)Sql(db, "SELECT COUNT(*) FROM policies")! == 0, $"no detached policies after {phase}");
                string[] blobs = Directory.GetFiles(Path.Combine(root, "blobs"));
                string[] staged = Directory.GetFiles(Path.Combine(root, "staging"));
                Require(phase == "staged"
                    ? staged.Length == 1 && blobs.Length == 0 && File.ReadAllText(staged[0]) == "durable fixture bytes"
                    : blobs.Length == 1 && File.ReadAllText(blobs[0]) == "durable fixture bytes",
                    $"preserved expected recovery evidence at {phase}");
                _ = Result(Import(reopened, source));
                Require(Directory.GetFiles(Path.Combine(root, "blobs")).Length == 1, $"retry deduplicates after {phase}");
                Console.WriteLine($"PASS abrupt termination at repository {phase} boundary");
            }
            finally { Directory.Delete(root, recursive: true); }
        }
    }

    public static void Child(string root, string phase)
    {
        RepositoryEngine.CrashFixturePhase = phase;
        _ = Result(Import(new RepositoryEngine(root), Path.Combine(root, "input")));
    }

    internal static JsonElement Import(RepositoryEngine repo, string source) =>
        Call(repo, "createItem", new { name = "recoverable", contentType = "text/plain", sourcePath = source });

    internal static JsonElement Call(RepositoryEngine repo, string op, object args) => repo.Execute(JsonSerializer.SerializeToElement(new { op, args }));

    internal static JsonElement Result(JsonElement envelope)
    {
        Require(envelope.GetProperty("ok").GetBoolean(), envelope.GetRawText());
        return envelope.GetProperty("result");
    }

    internal static void Require(bool success, string name)
    {
        if (!success) throw new Exception("FAIL " + name);
    }

    internal static SqliteConnection Open(string root)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, "metadata.sqlite3"), Pooling = false, ForeignKeys = true
        }.ToString());
        connection.Open();
        return connection;
    }

    internal static object? Sql(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}
