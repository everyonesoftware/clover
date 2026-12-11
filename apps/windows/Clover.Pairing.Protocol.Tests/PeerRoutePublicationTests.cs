using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Clover.Service.Pairing;

internal static class PeerRoutePublicationTests
{

    internal static async Task RunAsync(X509Certificate2 local, X509Certificate2 peerIdentity, Func<X509Certificate2> makeIdentity,
        Func<CancellationToken, Task<(TcpClient Host, TcpClient Join)>> connect)
    {
        var lanRoute = new ConnectionRoute(PairingMode.Lan, "192.168.99.32", AutomaticRouteSetup.Port);

        PairingEndpoint lan = new(PairingMode.Lan, "lan", "Fixture LAN", new(IPAddress.Parse("192.168.99.31"), 24, 1));

        var peer = new PairingPeer("Enrolled fixture", Pin(peerIdentity));
        using var outsider = makeIdentity();
        await ExerciseAsync(wrongTailPin: false, sendDone: true, loseScope: false);
        await ExerciseAsync(wrongTailPin: true, sendDone: true, loseScope: false);
        await ExerciseAsync(wrongTailPin: false, sendDone: false, loseScope: false);
        await ExerciseAsync(wrongTailPin: false, sendDone: true, loseScope: true);
        Console.WriteLine("PASS mixed-version LAN routes publish only after peer Done and live scope");

        async Task ExerciseAsync(bool wrongTailPin, bool sendDone, bool loseScope)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var ct = deadline.Token;
            string directory = Path.Combine(Path.GetTempPath(), "clover-peer-publication-" + Guid.NewGuid().ToString("N"));
            PairingState Reopen() => new(directory, _ => new X509Certificate2(local));
            var generation = Reopen().SavePeerEnrollment(peer, local, ct);
            bool scoped = true;
            PairingRouteOutcome? outcome = null;
            var (control, fixture) = await connect(ct);
            using (control)
            using (fixture)
            try
            {
                var work = AutomaticRouteSetup.RunPeerAsync(IPAddress.Parse(lanRoute.Host), lan, control.GetStream(), true,
                    local, peer, generation, Reopen(), mode => mode == PairingMode.Lan ? [lan] : throw new Exception("Unexpected inventory mode"),
                    _ => [], // The synthetic addresses cannot bind a native listener.
                    () => { if (!Volatile.Read(ref scoped)) throw new ConnectionUnavailableException("Fixture lost control scope."); },
                    ct, report: result => outcome = result, probe: ProbeAsync);
                var wire = fixture.GetStream();
                await wire.WriteAsync(Convert.FromHexString("4864480120"), ct);
                var ready = new byte[7];
                await wire.ReadExactlyAsync(ready, ct);
                Need(ready.SequenceEqual(Convert.FromHexString("48000000005200")), "Expected a zero reserved hint and no unbound offer.");
                await wire.WriteAsync(Convert.FromHexString("520201C0A86320BDAB0264480120BDAB"), ct);
                var done = new byte[1];
                await wire.ReadExactlyAsync(done, ct);
                Need(done[0] == 0x44 && Reopen().ListPeerRoutes(peer.Fingerprint).Count == 0,
                    "Both real probes must settle before local Done, but even verified routes stay unpublished until peer Done.");
                if (loseScope) Volatile.Write(ref scoped, false);

                if (sendDone) await wire.WriteAsync(done, ct);
                else fixture.Client.Shutdown(SocketShutdown.Send);
                try { await work.WaitAsync(ct); }
                catch (EndOfStreamException) when (!sendDone) { }
                catch (ConnectionUnavailableException) when (loseScope) { }
                ConnectionRoute[] expected = sendDone && !loseScope && !wrongTailPin ? [lanRoute] : [];
                Need(Reopen().ListPeerRoutes(peer.Fingerprint).SequenceEqual(expected) && outcome?.Saved == expected.Length &&
                    outcome.Completed == (sendDone && !loseScope) && outcome.Attempted == 1 &&
                    outcome.Lan == (wrongTailPin ? RouteVerification.AuthenticationRejected : RouteVerification.Verified),
                    "A rejected mode, missing Done or retired control scope must not produce a saved route.");
                Need(Reopen().ListPeerEnrollments().SequenceEqual([peer]), "Post-pairing route outcomes cannot affect trust.");
            }
            finally { Directory.Delete(directory, recursive: true); }

            async Task ProbeAsync(ConnectionRoute route, PairingEndpoint selected, CancellationToken token)
            {
                // Translate only the fixture's two advertised literals to separate loopback sockets.
                // Run the real role-free TLS check and reply rather than scripting a verified result.
                Need(route == lanRoute && selected == lan, "Check only the exact advertised LAN endpoint.");
                {
                    var (server, client) = await connect(token);
                    using (server)
                    using (client)
                    {
                        bool wrong = wrongTailPin;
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

            }
        }
    }

    private static string Pin(X509Certificate2 certificate) => certificate.GetCertHashString(HashAlgorithmName.SHA256);
    private static void Need(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}
