using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Clover.Service.Pairing;

internal static class PeerRoutePublicationTests
{
    private enum TailPath { Live, MissingValidator, Unavailable, MissingHint, DifferentHint, LostBeforeDone }

    internal static async Task RunAsync(X509Certificate2 local, X509Certificate2 peerIdentity, Func<X509Certificate2> makeIdentity,
        Func<CancellationToken, Task<(TcpClient Host, TcpClient Join)>> connect)
    {
        var lanRoute = new ConnectionRoute(PairingMode.Lan, "192.168.99.32", AutomaticRouteSetup.Port);
        var tailRoute = new ConnectionRoute(PairingMode.Tailscale, "100.72.1.32", AutomaticRouteSetup.Port);
        PairingEndpoint lan = new(PairingMode.Lan, "lan", "Fixture LAN", new(IPAddress.Parse("192.168.99.31"), 24, 1));
        PairingEndpoint tail = new(PairingMode.Tailscale, "tail", "Fixture Tailscale", new(IPAddress.Parse("100.72.1.31"), 32, 2));
        var peer = new PairingPeer("Enrolled fixture", Pin(peerIdentity));
        using var outsider = makeIdentity();
        await ExerciseAsync(wrongTailPin: false, sendDone: true, loseScope: false);
        await ExerciseAsync(wrongTailPin: true, sendDone: true, loseScope: false);
        await ExerciseAsync(wrongTailPin: false, sendDone: false, loseScope: false);
        await ExerciseAsync(wrongTailPin: false, sendDone: true, loseScope: true);
        foreach (var path in Enum.GetValues<TailPath>().Where(path => path != TailPath.Live))
            await ExerciseAsync(wrongTailPin: false, sendDone: true, loseScope: false, path);
        Console.WriteLine("PASS role-free route probes run independently over TLS; only verified modes publish after peer Done with live scope");
        Console.WriteLine("PASS nearby Add Device omits Tailscale without an exact live path and discards a path lost before publication");

        async Task ExerciseAsync(bool wrongTailPin, bool sendDone, bool loseScope, TailPath path = TailPath.Live)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var ct = deadline.Token;
            string directory = Path.Combine(Path.GetTempPath(), "clover-peer-publication-" + Guid.NewGuid().ToString("N"));
            PairingState Reopen() => new(directory, _ => new X509Certificate2(local));
            var generation = Reopen().SavePeerEnrollment(peer, local, ct);
            var releaseLan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool scoped = true;
            bool tailLive = path != TailPath.Unavailable;
            int tailIngressChecks = 0, tailProbes = 0;
            PairingRouteOutcome? outcome = null;
            var (control, fixture) = await connect(ct);
            using (control)
            using (fixture)
            try
            {
                var work = AutomaticRouteSetup.RunPeerAsync(IPAddress.Parse(lanRoute.Host), lan, control.GetStream(), true,
                    local, peer, generation, Reopen(), mode => mode == PairingMode.Lan ? [lan] : [tail], endpoint =>
                    {
                        if (endpoint.Mode == PairingMode.Tailscale) Interlocked.Increment(ref tailIngressChecks);
                        return []; // The synthetic addresses cannot bind a native listener.
                    },
                    () => { if (!Volatile.Read(ref scoped)) throw new ConnectionUnavailableException("Fixture lost control scope."); },
                    ct, report: result => outcome = result, probe: ProbeAsync,
                    tailRoute: path == TailPath.MissingValidator ? null : (endpoint, address) => endpoint == tail &&
                        (address.ToString() is "100.72.1.32" or "100.72.1.33") && Volatile.Read(ref tailLive));
                var wire = fixture.GetStream();
                await wire.WriteAsync(Convert.FromHexString(path switch
                {
                    TailPath.MissingHint => "4800000000",
                    TailPath.DifferentHint => "4864480121",
                    _ => "4864480120",
                }), ct);
                var ready = new byte[7];
                await wire.ReadExactlyAsync(ready, ct);
                Need(ready.SequenceEqual(Convert.FromHexString("486448011F5200")), "Expected eligibility hint then the receiver's empty Ready; no listener was bound.");
                await wire.WriteAsync(Convert.FromHexString("520201C0A86320BDAB0264480120BDAB"), ct);
                var done = new byte[1];
                await wire.ReadExactlyAsync(done, ct);
                Need(done[0] == 0x44 && Reopen().ListPeerRoutes(peer.Fingerprint).Count == 0,
                    "Both real probes must settle before local Done, but even verified routes stay unpublished until peer Done.");
                if (loseScope) Volatile.Write(ref scoped, false);
                if (path == TailPath.LostBeforeDone) Volatile.Write(ref tailLive, false);
                if (sendDone) await wire.WriteAsync(done, ct);
                else fixture.Client.Shutdown(SocketShutdown.Send);
                try { await work.WaitAsync(ct); }
                catch (EndOfStreamException) when (!sendDone) { }
                catch (ConnectionUnavailableException) when (loseScope) { }
                var canProbeTail = path is TailPath.Live or TailPath.LostBeforeDone;
                var expected = sendDone && !loseScope ? (wrongTailPin || path != TailPath.Live ? new[] { lanRoute } : [lanRoute, tailRoute]) : [];
                Need(tailIngressChecks == (path is TailPath.Live or TailPath.LostBeforeDone or TailPath.DifferentHint ? 1 : 0) &&
                    tailProbes == (canProbeTail ? 1 : 0), $"{path}: nearby Tailscale requires exact live scope before listening or probing.");
                Need(Reopen().ListPeerRoutes(peer.Fingerprint).SequenceEqual(expected) && outcome?.Saved == expected.Length &&
                    outcome.Completed == (sendDone && !loseScope) && outcome.Attempted == 2 &&
                    outcome.Lan == RouteVerification.Verified &&
                    outcome.Tailscale == (wrongTailPin ? RouteVerification.AuthenticationRejected :
                        path == TailPath.Live ? RouteVerification.Verified : RouteVerification.Unavailable),
                    "A rejected mode, missing Done or retired control scope must not produce a saved route.");
                Need(Reopen().ListPeerEnrollments().SequenceEqual([peer]), "Post-pairing route outcomes cannot affect trust.");
            }
            finally { Directory.Delete(directory, recursive: true); }

            async Task ProbeAsync(ConnectionRoute route, PairingEndpoint selected, CancellationToken token)
            {
                // Translate only the fixture's two advertised literals to separate loopback sockets.
                // Run the real role-free TLS check and reply rather than scripting a verified result.
                bool isLan = route.Mode == PairingMode.Lan;
                Need(route == (isLan ? lanRoute : tailRoute) && selected == (isLan ? lan : tail), "Check the selected mode and exact advertised endpoint.");
                if (!isLan) Interlocked.Increment(ref tailProbes);
                if (isLan && path is TailPath.Live or TailPath.LostBeforeDone) await releaseLan.Task.WaitAsync(token);
                try
                {
                    var (server, client) = await connect(token);
                    using (server)
                    using (client)
                    {
                        bool wrong = !isLan && wrongTailPin;
                        var responder = TrustedConnectionProtocol.ReplyPeerAsync(server, wrong ? outsider : peerIdentity,
                            pin => pin == Pin(local), token);
                        bool rejected = false;
                        try { await TrustedConnectionProtocol.CheckPeerAsync(client, local, peer.Fingerprint, token); }
                        catch (AuthenticationException) when (wrong) { rejected = true; throw; }
                        finally
                        {
                            if (rejected) client.Dispose();
                            try { await responder.WaitAsync(token); }
                            catch (Exception ex) when (rejected && ex is IOException or AuthenticationException) { }
                        }
                    }
                }
                finally { if (!isLan) releaseLan.TrySetResult(); }
            }
        }
    }

    private static string Pin(X509Certificate2 certificate) => certificate.GetCertHashString(HashAlgorithmName.SHA256);
    private static void Need(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}
