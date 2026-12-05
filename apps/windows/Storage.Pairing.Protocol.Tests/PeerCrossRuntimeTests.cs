using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Storage.Service.Pairing;

internal static class PeerCrossRuntimeTests
{
    // Opt-in: set both variables to a JDK executable and the compiled Android Service test runtime classpath.
    internal static async Task RunIfConfiguredAsync(X509Certificate2 identity)
    {
        string? java = Environment.GetEnvironmentVariable("STORAGE_PEER_TEST_JAVA");
        string? classpath = Environment.GetEnvironmentVariable("STORAGE_PEER_TEST_CLASSPATH");
        if (java is null && classpath is null) return;
        Check(!string.IsNullOrWhiteSpace(java) && !string.IsNullOrWhiteSpace(classpath), "Set both peer fixture variables.");
        foreach (bool receiver in new[] { true, false })
            await ExerciseAsync(identity, java!, classpath!, receiver);
    }

    private static async Task ExerciseAsync(X509Certificate2 identity, string java, string classpath, bool receiver)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        if (receiver) listener.Start();
        var port = receiver ? ((IPEndPoint)listener.LocalEndpoint).Port : 0;
        var info = new ProcessStartInfo(java)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var arg in new[] { "-cp", classpath, "com.everyonesoftware.storage.service.pairing.PeerExchangeCrossRuntime",
            receiver ? "false" : "true", port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            identity.GetCertHashString(HashAlgorithmName.SHA256) }) info.ArgumentList.Add(arg);
        using var child = Process.Start(info) ?? throw new InvalidOperationException("Could not start Kotlin peer fixture.");
        var stderr = child.StandardError.ReadToEndAsync();
        try
        {
            var ready = (await child.StandardOutput.ReadLineAsync(ct) ?? "").Split(' ');
            Check(ready.Length == 3 && ready[0] == "READY" && ready[2].Length == 64, "Kotlin peer did not bind or announce its fixture leaf.");
            using var connection = receiver ? await listener.AcceptTcpClientAsync(ct) : new TcpClient(AddressFamily.InterNetwork);
            if (!receiver) await connection.ConnectAsync(IPAddress.Loopback, int.Parse(ready[1], System.Globalization.CultureInfo.InvariantCulture), ct);
            PairingPeer? saved = null;
            var prompt = new TaskCompletionSource<PairingChallenge>(TaskCreationOptions.RunContinuationsAsynchronously);
            var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<bool> Confirm(PairingChallenge challenge, CancellationToken token)
            {
                prompt.SetResult(challenge);
                return decision.Task.WaitAsync(token);
            }
            var exchange = receiver
                ? PairingProtocol.ReceivePeerAsync(connection, identity, "Windows 📁", Confirm, peer => saved = peer, ct, pin => pin == ready[2])
                : PairingProtocol.RequestPeerAsync(connection, identity, "Windows 📁", ready[2], Confirm, peer => saved = peer, ct);
            if (await Task.WhenAny(prompt.Task, exchange).WaitAsync(ct) == exchange) await exchange;
            var challenge = await prompt.Task.WaitAsync(ct);
            Check(challenge.PeerName == "Android 🚀" && challenge.Code.Length == 6 && challenge.Code.All(char.IsAsciiDigit),
                "C# did not receive the expected TLS identity name and six-digit comparison code.");
            var kotlinPrompt = await child.StandardOutput.ReadLineAsync(ct);
            Check(kotlinPrompt == $"PROMPT {challenge.Code}" && saved is null, "Both roles must show the same code before approval or persistence.");
            decision.SetResult(true);
            await child.StandardInput.WriteLineAsync("APPROVE".AsMemory(), ct);
            await child.StandardInput.FlushAsync(ct);
            await exchange.WaitAsync(ct);
            Check(await child.StandardOutput.ReadLineAsync(ct) == "SAVED", "Kotlin did not confirm reciprocal persistence.");
            await child.WaitForExitAsync(ct);
            Check(child.ExitCode == 0 && saved == new PairingPeer("Android 🚀", ready[2]), "The reciprocal saved leaves must match the fixture identities.");
            Console.WriteLine($"PASS production Kotlin/C# peer enrollment (Windows {(receiver ? "receiver" : "initiator")})");
        }
        catch (Exception error)
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
            throw new InvalidOperationException($"Kotlin/C# peer fixture failed: {await stderr}", error);
        }
    }

    private static void Check(bool value, string reason)
    {
        if (!value) throw new InvalidOperationException(reason);
    }
}
