using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Clover.Service.Pairing;

internal static class IntroducedPairingTests
{
    internal static async Task RunAsync(string parent, X509Certificate2 initiator, X509Certificate2 root,
        X509Certificate2 receiver, X509Certificate2 outsider, PairedLanStore.View learned, CancellationToken ct)
    {
        string from = PairedLanCodec.Pin(initiator), to = PairedLanCodec.Pin(receiver), via = PairedLanCodec.Pin(root);
        string outside = PairedLanCodec.Pin(outsider);
        var receiveDir = Path.Combine(parent, "introduced-receiver");
        var requestDir = Path.Combine(parent, "introduced-initiator");
        var receiveState = new PairingState(receiveDir, _ => new X509Certificate2(receiver));
        var requestState = new PairingState(requestDir, _ => new X509Certificate2(initiator));
        receiveState.SavePeerEnrollment(new("Locally saved introducer", via), receiver, ct);
        var seeded = new PairedLanStore(receiveDir);
        var before = seeded.Refresh(receiver, Environment.MachineName, [], [via], ct);
        seeded.Merge(before, via, learned.Statements.Values.Where(s => s.Pin != to).ToArray(), ct);
        var service = new PairedLanService(receiveDir, receiveState, () => new X509Certificate2(receiver));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int prompts = 0;
        IntroducedPairingHandlers NoPrompt() => new((_, _) =>
        {
            Interlocked.Increment(ref prompts);
            return Task.FromResult(false);
        }, (_, _) => { });

        await Denied(initiator, to); // Tray availability not started and Devices not available.
        await BackgroundAsync();
        await RejectStaleActivationAsync();
        await RetireBackgroundAsync();
        service.SetDevicesAvailable(true); // Available for sync, but no live approval consumer.
        await Denied(initiator, to);
        service.SetDevicesAvailable(true, NoPrompt());
        await Denied(root, to); // A direct root cannot pair over the introduced ALPN.
        await Denied(outsider, to);
        await Denied(initiator, outside); // Wrong receiver leaf, no fallback.
        var legacy = new TrustRecord("Already paired with legacy enrollment", from, PairingState.HostedNetworkId(receiver), false);
        receiveState.Save(legacy, receiver);
        await Denied(initiator, to);
        receiveState.Remove(legacy, ct);
        Check(prompts == 0 && !HasReceiverPair(), "Unavailable, direct, unintroduced and wrong-leaf requests must never prompt or save");
        await RejectAsync(service.PairIntroducedAsync(from, (_, _) => throw new Exception("No fresh verification"), ct));

        foreach (string scenario in new[] { "declined", "retired", "root removed", "paired", "scope lost after save", "uncertain" })
        {
            var receiverCode = new TaskCompletionSource<PairingChallenge>(TaskCreationOptions.RunContinuationsAsynchronously);
            var initiatorCode = new TaskCompletionSource<PairingChallenge>(TaskCreationOptions.RunContinuationsAsynchronously);
            var receiverDecision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var initiatorDecision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            PairingPeer? received = null;
            Exception? failed = null;
            service.SetDevicesAvailable(true, new((challenge, token) =>
            {
                receiverCode.SetResult(challenge);
                return receiverDecision.Task.WaitAsync(token);
            }, (peer, error) => (received, failed) = (peer, error)));
            var session = ExchangeAsync(initiator, to, (challenge, token) =>
            {
                initiatorCode.SetResult(challenge);
                return initiatorDecision.Task.WaitAsync(token);
            }, peer =>
            {
                if (scenario == "uncertain") throw new IOException("Fixture lost initiator trust write");
                requestState.SavePeerEnrollment(peer, initiator, ct);
            }, scenario == "scope lost after save" ? () =>
            {
                if (HasReceiverPair()) throw new IOException("Fixture lost live scope after durable publication");
            } : null);
            var codes = await Task.WhenAll(receiverCode.Task, initiatorCode.Task).WaitAsync(ct);
            Check(codes[0].Code == codes[1].Code && codes[0].Code.Length == 6 && codes[1].PeerName == Environment.MachineName,
                "Introduced pairing must use the ordinary matching code and wire hello");
            Check(!HasReceiverPair() && requestState.ListPeerEnrollments().Count == 0, "Displaying a code does not save either device");
            switch (scenario)
            {
                case "declined":
                    await Denied(initiator, to); // The other authenticated introduced operation cannot stack a prompt.
                    await ExchangeBundle();
                    initiatorDecision.SetResult(true);
                    receiverDecision.SetResult(false);
                    break;
                case "retired":
                    service.SetDevicesAvailable(false);
                    initiatorDecision.SetResult(false);
                    break;
                case "root removed":
                    receiveState.RemovePeerEnrollment(via, ct);
                    receiverDecision.SetResult(true);
                    initiatorDecision.SetResult(true);
                    break;
                default:
                    receiverDecision.SetResult(true);
                    Check(!HasReceiverPair(), "Receiver approval alone cannot save the initiator");
                    initiatorDecision.SetResult(true);
                    break;
            }
            if (scenario == "paired")
            {
                await Task.WhenAll(session.Client, session.Server);
                Check(received?.Fingerprint == from && failed is null && HasReceiverPair() &&
                    requestState.ListPeerEnrollments().Single().Fingerprint == to, "Both approvals must save normal peer enrollments and complete both acknowledgments");
                receiveState.RemovePeerEnrollment(from, ct);
                requestState.RemovePeerEnrollment(to, ct);
            }
            else if (scenario is "uncertain" or "scope lost after save")
            {
                try { await session.Client; throw new Exception("Missing initiator uncertainty"); }
                catch (PairingUncertainException) { }
                try { await session.Server; throw new Exception("Missing receiver uncertainty"); }
                catch (PairingUncertainException) { }
                Check(HasReceiverPair() && requestState.ListPeerEnrollments().Count == 0, "Uncertainty must preserve the already saved peer without inventing a reciprocal write");
                receiveState.RemovePeerEnrollment(from, ct);
            }
            else
            {
                await RejectAsync(session.Client);
                await RejectAsync(session.Server);
                Check(received is null && failed is not null && !HasReceiverPair() && requestState.ListPeerEnrollments().Count == 0,
                    "Decline or retirement must leave peer enrollments unchanged");
                if (scenario == "root removed")
                {
                    Check(failed is AuthenticationException, "A peer losing its only authorized graph path must be rejected on approval");
                    receiveState.SavePeerEnrollment(new("Locally saved introducer", via), receiver, ct);
                }
            }
        }
        Console.WriteLine("PASS introduced ALPN uses mutual code and exact leaves; hidden, busy, unintroduced and direct requests fail closed, bundle still works, and durable saves preserve uncertainty");

        bool HasReceiverPair() => receiveState.ListPeerEnrollments().Any(p => p.Fingerprint == from);

        async Task BackgroundAsync()
        {
            var shown = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
            var settled = new TaskCompletionSource<PairingPeer?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var receiverDecision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var senderCode = new TaskCompletionSource<PairingChallenge>(TaskCreationOptions.RunContinuationsAsynchronously);
            var senderDecision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var broker = new BackgroundPairingApproval(handle => shown.SetResult(handle), _ => { },
                (peer, _) => settled.TrySetResult(peer));
            service.SetBackgroundApproval(broker);
            try
            {
                await Denied(outsider, to);
                await Denied(root, to);
                Check(!shown.Task.IsCompleted, "Unintroduced and directly paired leaves do not notify in the background");
                using var notified = CancellationTokenSource.CreateLinkedTokenSource(ct);
                notified.CancelAfter(TimeSpan.FromSeconds(4));
                var operation = ExchangeAsync(initiator, to, (challenge, token) =>
                {
                    senderCode.SetResult(challenge);
                    return senderDecision.Task.WaitAsync(token);
                }, peer => requestState.SavePeerEnrollment(peer, initiator, ct));
                Guid handle;
                try { handle = await shown.Task.WaitAsync(notified.Token); }
                catch (OperationCanceledException) { await RejectAsync(operation.Server); throw new Exception("Authenticated introduced request never notified with Devices closed"); }

                await Denied(initiator, to);
                await ExchangeBundle();
                Check(!HasReceiverPair() && requestState.ListPeerEnrollments().Count == 0, "Notification alone cannot save trust");
                Check(!broker.TryOpen(Guid.NewGuid(), (_, _) => throw new Exception("Stale activation must not prompt")), "Unknown notification handle must fail");
                var expected = await senderCode.Task.WaitAsync(ct);
                Check(broker.TryOpen(handle, (presentation, token) => presentation.PresentAsync((challenge, prompt) =>
                {
                    Check(challenge.Code == expected.Code, "Activation must surface the same session's matching code");
                    return receiverDecision.Task.WaitAsync(prompt);
                }, token)), "Live notification must open the pending confirmation");
                Check(!broker.TryOpen(handle, (_, _) => throw new Exception("Duplicate activation must not prompt")), "Notification can only be used once");
                senderDecision.SetResult(true);
                Check(!HasReceiverPair(), "Activating the notification is not receiver consent");
                receiverDecision.SetResult(true);
                await Task.WhenAll(operation.Client, operation.Server);
                Check((await settled.Task.WaitAsync(ct))?.Fingerprint == from && HasReceiverPair() &&
                    requestState.ListPeerEnrollments().Single().Fingerprint == to, "Both approvals must complete the same background pairing");
                receiveState.RemovePeerEnrollment(from, ct);
                requestState.RemovePeerEnrollment(to, ct);
                var repeatedDecision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var repeated = ExchangeAsync(initiator, to, (_, token) => repeatedDecision.Task.WaitAsync(token),
                    _ => throw new Exception("Rate-limited request saved"));
                await RejectAsync(repeated.Server); // A rate-limited request can reach the sender's confirmation stage.
                repeatedDecision.SetResult(false);
                await RejectAsync(repeated.Client);
                Console.WriteLine("PASS background introduced pairing waits for exact notification activation and both decisions; rejects outsider, duplicate and rate-limited requests");
            }
            finally { service.SetBackgroundApproval(null); }
        }

        async Task RejectStaleActivationAsync()
        {
            var stale = new List<string>();
            foreach (bool revokeRoot in new[] { false, true })
            foreach (bool afterActivation in new[] { false, true })
            {
                var presented = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var withdrawn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                bool enteredDispatch = false;
                bool scopeLost = false;
                BackgroundPairingApproval? broker = null;
                broker = new(handle => receiveState.WithPairedLanRoots((_, _) =>
                {
                    // Hold the real state gate across invalidation and activation so the
                    // periodic monitor cannot retire the request before this click.
                    if (!afterActivation) Retire();
                    broker!.TryOpen(handle, (presentation, token) =>
                    {
                        enteredDispatch = true;
                        if (afterActivation) Retire(); // The queued UI callback now runs after revocation.
                        return presentation.PresentAsync((_, _) =>
                        {
                            presented.TrySetResult();
                            return Task.FromResult(false);
                        }, token);
                    });
                    return true;

                    void Retire()
                    {
                        if (revokeRoot) receiveState.RemovePeerEnrollment(via, ct);
                        else scopeLost = true;
                    }
                }), _ => withdrawn.TrySetResult(), (_, _) => { });
                service.SetBackgroundApproval(broker);
                try
                {
                    var operation = ExchangeAsync(initiator, to, (_, _) => Task.FromResult(true),
                        _ => throw new Exception("Stale activation saved enrollment"), () =>
                        {
                            if (scopeLost) throw new IOException("Fixture route retired");
                        });
                    await RejectAsync(operation.Server);
                    await RejectAsync(operation.Client);
                    await withdrawn.Task.WaitAsync(ct);
                    if (presented.Task.IsCompleted)
                        stale.Add($"{(revokeRoot ? "graph revoked" : "route lost")} {(afterActivation ? "at dispatch" : "before click")}");
                    Check(enteredDispatch == afterActivation, "Only live activation should reach the UI dispatch boundary");
                    Check(!HasReceiverPair() && requestState.ListPeerEnrollments().Count == 0, "Stale activation changed trust");
                }
                finally
                {
                    service.SetBackgroundApproval(null);
                    if (revokeRoot) receiveState.SavePeerEnrollment(new("Locally saved introducer", via), receiver, ct);
                }
            }
            Check(stale.Count == 0, "Activation presented a code before monitor retirement: " + string.Join(", ", stale));
            Console.WriteLine("PASS background activation suppresses codes after graph revocation and route loss before the next monitor check");
        }

        async Task RetireBackgroundAsync()
        {
            foreach (string reason in new[] { "tray retired", "scope lost", "notification unavailable" })
            {
                var shown = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
                var withdrawn = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
                var senderDecision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var broker = new BackgroundPairingApproval(handle => shown.SetResult(handle), handle => withdrawn.SetResult(handle), (_, _) => { });
                int scopeLost = 0;
                service.SetBackgroundApproval(broker);
                try
                {
                    var operation = ExchangeAsync(initiator, to, (_, token) => senderDecision.Task.WaitAsync(token),
                        _ => throw new Exception("Retired pairing saved on initiator"), () =>
                        {
                            if (Volatile.Read(ref scopeLost) != 0) throw new IOException("Fixture route retired");
                        });
                    var handle = await shown.Task.WaitAsync(ct);
                    if (reason == "tray retired") service.SetBackgroundApproval(null);
                    else if (reason == "scope lost") Volatile.Write(ref scopeLost, 1);
                    else broker.Unavailable(handle);
                    Check(await withdrawn.Task.WaitAsync(ct) == handle, "Retirement must withdraw the exact notice");
                    Check(!broker.TryOpen(handle, (_, _) => throw new Exception("Retired handle opened a prompt")), "Retired notification reactivated");
                    senderDecision.TrySetResult(false);
                    await RejectAsync(operation.Client);
                    await RejectAsync(operation.Server);
                    Check(!HasReceiverPair() && requestState.ListPeerEnrollments().Count == 0 &&
                        receiveState.ListPeerEnrollments().Single().Fingerprint == via, "Retirement mutated trust");
                }
                finally { service.SetBackgroundApproval(null); senderDecision.TrySetResult(false); }
            }
            Console.WriteLine("PASS lost scope, unavailable notifications and tray retirement withdraw the exact pending notice and preserve trust");
        }

        async Task Denied(X509Certificate2 client, string target)
        {
            var operation = ExchangeAsync(client, target, (_, _) => throw new Exception("Denied initiator must not prompt"),
                _ => throw new Exception("Denied client must not save"));
            await RejectAsync(operation.Client);
            await RejectAsync(operation.Server);
        }

        (Task<PairingPeer> Client, Task Server) ExchangeAsync(X509Certificate2 client, string target,
            Func<PairingChallenge, CancellationToken, Task<bool>> approve, Action<PairingPeer> save, Action? scoped = null)
        {
            return (Request(), Serve(scoped));
            async Task<PairingPeer> Request()
            {
                using var socket = new TcpClient();
                await socket.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
                return await PairedLanTls.RequestIntroducedAsync(socket, client, target, () => { }, tls =>
                    PairingProtocol.ExchangeIntroducedPeerAsync(tls, client, "Requesting device", target, false,
                        approve, save, ct, ct), ct);
            }
        }

        async Task Serve(Action? scoped = null)
        {
            using var socket = await listener.AcceptTcpClientAsync(ct);
            await PairedLanTls.ServeAsync(socket, receiver, pin => pin == from || pin == via,
                (_, _, _) => learned.Bundle(), () => { }, ct,
                (tls, pin) => service.ReceiveIntroducedAsync(tls, receiver, pin, scoped ?? (() => { }), ct));
        }

        async Task ExchangeBundle()
        {
            var serve = Serve();
            using var client = new TcpClient();
            await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
            bool merged = false;
            await PairedLanTls.FetchAsync(client, initiator, to, _ => learned.Bundle(), (_, _, _) => merged = true, () => { }, ct);
            await serve;
            Check(merged, "Ordinary bundle ALPN must work while an introduced approval is pending");
        }
    }

    private static async Task RejectAsync(Task task)
    {
        try { await task; }
        catch (Exception failure) when (failure is AuthenticationException or IOException or OperationCanceledException) { return; }
        throw new Exception("An unauthorized or declined introduced exchange succeeded");
    }

    private static void Check(bool ok, string reason) { if (!ok) throw new Exception(reason); }
}
