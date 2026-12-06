using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Clover.Service.Pairing;

internal static class PeerCrossRuntimeTests
{
    // Opt-in: set both variables to a JDK executable and the compiled Android Service test runtime classpath.
    internal static async Task RunIfConfiguredAsync(X509Certificate2 identity)
    {
        string? java = Environment.GetEnvironmentVariable("CLOVER_PEER_TEST_JAVA");
        string? classpath = Environment.GetEnvironmentVariable("CLOVER_PEER_TEST_CLASSPATH");
        if (java is null && classpath is null) return;
        Check(!string.IsNullOrWhiteSpace(java) && !string.IsNullOrWhiteSpace(classpath), "Set both peer fixture variables.");
        foreach (string mode in new[] { "v1", "v2", "qr" })
        foreach (bool receiver in new[] { true, false })
            await ExerciseAsync(identity, java!, classpath!, receiver, mode);
    }

    private static async Task ExerciseAsync(X509Certificate2 identity, string java, string classpath, bool receiver, string mode)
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
        foreach (var arg in new[] { "-cp", classpath, "com.everyonesoftware.clover.service.pairing.PeerExchangeCrossRuntime",
            receiver ? "false" : "true", port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            identity.GetCertHashString(HashAlgorithmName.SHA256) }) info.ArgumentList.Add(arg);
        if (mode != "v1") info.ArgumentList.Add(mode);
        using var child = Process.Start(info) ?? throw new InvalidOperationException("Could not start Kotlin peer fixture.");
        var stderr = child.StandardError.ReadToEndAsync();
        try
        {
            var ready = (await child.StandardOutput.ReadLineAsync(ct) ?? "").Split(' ');
            Check(ready.Length == 3 && ready[0] == "READY" && ready[2].Length == 64, "Kotlin peer did not bind or announce its fixture leaf.");
            // Intentionally public loopback fixture proof, identical to the JVM fixture.
            using var invitation = mode == "qr" ? PeerQrInvitation.Parse($"clover-peer-qr-v1:{(receiver ? identity.GetCertHashString(HashAlgorithmName.SHA256) : ready[2])}:{DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 120}:{string.Concat(Enumerable.Repeat("12", 32))}:L@192.168.1.10@48553", DateTimeOffset.UtcNow) : null;
            using var connection = receiver ? await listener.AcceptTcpClientAsync(ct) : new TcpClient(AddressFamily.InterNetwork);
            if (!receiver) await connection.ConnectAsync(IPAddress.Loopback, int.Parse(ready[1], System.Globalization.CultureInfo.InvariantCulture), ct);
            PairingPeer? saved = null;
            bool completed = false;
            async Task ExchangeRoutes(Stream stream, bool isReceiver, PairingPeer peer, CancellationToken token)
            {
                Check(saved == peer && isReceiver == receiver, "Route exchange must follow local trust persistence.");
                if (mode == "qr") Check(await AutomaticRouteSetup.ExchangePeerLanHintsAsync(stream, null, token) is null,
                    "Loopback fixture unexpectedly offered a LAN hint.");
                Check(await AutomaticRouteSetup.ExchangePeerHintsAsync(stream, null, token) is null,
                    "Loopback fixture unexpectedly offered a Tailscale hint.");
                await AutomaticRouteSetup.ExchangeAsync(stream, isReceiver, [], (_, _) =>
                    throw new InvalidOperationException("Loopback fixture unexpectedly offered a route."), token, bestEffort: false);
                completed = true;
            }
            PeerRouteExchange? routes = mode != "v1" ? ExchangeRoutes : null;
            var prompt = new TaskCompletionSource<PairingChallenge>(TaskCreationOptions.RunContinuationsAsynchronously);
            var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<bool> Confirm(PairingChallenge challenge, CancellationToken token)
            {
                prompt.SetResult(challenge);
                return decision.Task.WaitAsync(token);
            }
            var exchange = invitation is not null
                ? PairingProtocol.ExchangePeerQrAsync(connection, identity, "Windows 📁", receiver, invitation,
                    Confirm, peer => saved = peer, ct, routes, pin => pin == ready[2])
                : receiver
                ? PairingProtocol.ReceivePeerAsync(connection, identity, "Windows 📁", Confirm, peer => saved = peer, ct, pin => pin == ready[2], routes)
                : PairingProtocol.RequestPeerAsync(connection, identity, "Windows 📁", ready[2], Confirm, peer => saved = peer, ct, routes);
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
            if (mode != "v1") Check(completed && await child.StandardOutput.ReadLineAsync(ct) == "DONE",
                "Both peers must complete the Hint/Ready/Done exchange.");
            await child.WaitForExitAsync(ct);
            Check(child.ExitCode == 0 && saved == new PairingPeer("Android 🚀", ready[2]), "The reciprocal saved leaves must match the fixture identities.");
            Console.WriteLine($"PASS production Kotlin/C# peer enrollment {mode}{(mode != "v1" ? " Hint/Ready/Done" : "")} (Windows {(receiver ? "receiver" : "initiator")})");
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
