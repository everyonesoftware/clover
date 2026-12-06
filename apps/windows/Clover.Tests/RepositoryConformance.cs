using Clover.Service;
using System.Text;
using System.Text.Json;

internal static class RepositoryConformance
{
    public static void Run(string root)
    {
        Console.InputEncoding = new UTF8Encoding(false);
        Console.OutputEncoding = new UTF8Encoding(false);
        var repository = new RepositoryEngine(root);
        while (Console.ReadLine() is { } line)
        {
            JsonElement response;
            try
            {
                using var request = JsonDocument.Parse(line);
                if (request.RootElement.ValueKind != JsonValueKind.Object ||
                    !request.RootElement.TryGetProperty("actor", out var actor) ||
                    !request.RootElement.TryGetProperty("command", out var command))
                    response = InvalidRequest();
                else
                    response = repository.Execute(command, actor);
            }
            catch (JsonException) { response = InvalidRequest(); }
            Console.WriteLine(response.GetRawText());
            Console.Out.Flush();
        }
    }

    private static JsonElement InvalidRequest() => JsonSerializer.SerializeToElement(new
    {
        ok = false,
        error = new { code = "InvalidArgument", message = "expected a JSON object with actor and command" }
    });
}