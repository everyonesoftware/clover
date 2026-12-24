using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Clover.Service.Pairing;

internal static class ManualOverviewIpTests
{
    internal static async Task RunAsync(X509Certificate2 host, X509Certificate2 client, Func<X509Certificate2> create)
    {
        using var wrong = create();
        foreach (bool legacy in new[] { false, true }) await Exercise(legacy);

        async Task Exercise(bool legacy)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ct = timeout.Token;
            int index = NetworkInterface.GetAllNetworkInterfaces().First(n => n.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                .GetIPProperties().GetIPv4Properties().Index;
            var scope = new PairingLanScope(IPAddress.Parse("127.0.76.2"), 24, index);
            var root = Path.Combine(Path.GetTempPath(), "clover-manual-ip-" + Guid.NewGuid().ToString("N"));
            try
            {
                var network = legacy ? PairingState.HostedNetworkId(host) : Guid.Empty;
                var pin = DeviceOverviewTls.Pin(host);
                var clientPin = DeviceOverviewTls.Pin(client);
                var peer = new PairedDevice("Fixture peer", pin, network, legacy);
                var trust = new TrustRecord(peer.Name, pin, network, legacy);
                var roleFree = new PairingPeer(peer.Name, pin);
                PairingState Reopen() => new(root, _ => new(client));
                var state = Reopen();
                Guid? generation = legacy ? state.Save(trust, client) : state.SavePeerEnrollment(roleFree, client, ct);
                TrustedRoutes Legacy(PairingState owner) => new(root, owner, (_, _, _, _, _) => throw new InvalidOperationException());
                PeerRoutes Saved(PairingState owner) => legacy ? Legacy(owner).ListForPeer(trust) : owner.ListPeerRouteDetails(pin);
                string first = "192.168.74.41", replacement = "192.168.74.42", unavailable = "192.168.74.43";
                var other = new PairingPeer("Other paired peer", DeviceOverviewTls.Pin(wrong));
                var otherGeneration = state.SavePeerEnrollment(other, client, ct);
                var otherRoute = new ConnectionRoute(PairingMode.Lan, replacement, 48555);
                state.PublishPeerRoutes(other, client, otherGeneration, [otherRoute], ct, () => { });
                var trustBefore = Directory.GetFiles(root).ToDictionary(p => p, File.ReadAllBytes);
                bool scoped = true;
                using var surface = new WindowsDeviceOverview(state, _ => Saved(state), () => throw new InvalidOperationException(),
                    new(mode => scoped ? [new(mode, "fixture", "fixture", scope)] : [], _ => true, (_, _) => true, (_, _) => scoped));

                foreach (string invalid in new[] { "localhost", "192.168.074.41", "192.168.74.41:48556", "100.64.1.2", "127.0.0.1", " 192.168.74.41", "192.168.74" })
                    Need((await Edit(null, invalid))?.StartsWith("Enter a local IPv4") == true, "Invalid input passed IPv4 admission.");
                Need(Saved(Reopen()).Routes.Count == 0, "Rejected input changed the route store.");
                Need(await VerifyAt(host, 41, () => Edit(null, first)) is null, "The exact paired peer should save even with no initial route.");
                Need(Saved(Reopen()).ManualIps?.SequenceEqual([first]) == true, "Authenticated add did not survive reopening.");
                Need((await Edit(null, first))?.Contains("already saved") == true, "Duplicate add was admitted.");
                Need((await Edit(first, unavailable))?.Contains("Couldn’t reach") == true, "TCP refusal must report unreachable, not wrong device.");
                Need((await VerifyAt(wrong, 42, () => Edit(first, replacement)))?.Contains("different device") == true, "Wrong leaf was not distinguished from refusal.");
                Need(Saved(Reopen()).Routes.Single().Host == first, "A failed edit discarded or changed the previous address.");

                using (var refused = new TcpListener(IPAddress.Parse("127.0.76.43"), DeviceOverviewWire.Port))
                using (var stop = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    refused.Start();
                    var held = surface.ChangeIpAsync(peer, first, unavailable, stop.Token);
                    using var socket = await refused.AcceptTcpClientAsync(ct);
                    await stop.CancelAsync();
                    try { await held; throw new Exception("Cancellation should retire an unverified candidate."); }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                }
                Need(Saved(Reopen()).Routes.Single().Host == first, "Cancellation changed the saved route.");
                Need(await VerifyAt(host, 42, () => Edit(first, replacement), () => scoped = false) is not null,
                    "Scope loss during an authenticated exchange should not publish.");
                scoped = true;
                Need(Saved(Reopen()).Routes.Single().Host == first, "A lost path discarded the previous route.");
                Need(await VerifyAt(host, 42, () => Edit(first, replacement)) is null &&
                    Saved(Reopen()).ManualIps?.SequenceEqual([replacement]) == true, "Verified edit did not replace exactly one IP.");

                var bootstrap = new ConnectionRoute(PairingMode.Lan, first, 48555);
                if (legacy) Legacy(state).PublishVerified([bootstrap], client, trust, generation, ct);
                else state.PublishPeerRoutes(roleFree, client, generation!.Value, [bootstrap], ct, () => { });
                try
                {
                    var recovered = PairingState.OverviewRoute(first);
                    if (legacy) Legacy(state).PublishOverview(recovered, client, trust, generation, ct, () => { });
                    else state.PublishPeerOverview(pin, client, generation!.Value, recovered, ct, () => { });
                    throw new Exception("Recovery proof unexpectedly restored a replaced IP.");
                }
                catch (OverviewIpException) { }
                Need(Saved(Reopen()).Routes.Single().Host == replacement, "Automatic publication restored a replaced IP.");
                Need(await Edit(replacement, null) is null && Saved(Reopen()).Routes.Count == 0, "Remove must be local, durable and require no network connection.");
                Need(Reopen().ListPeerRoutes(other.Fingerprint).SequenceEqual([otherRoute]), "Suppression retired the same IP on another peer.");
                Need(trustBefore.All(r => File.ReadAllBytes(r.Key).SequenceEqual(r.Value)), "Editing IP addresses changed trust bytes.");
                Need(await VerifyAt(host, 41, () => Edit(null, first)) is null &&
                    Saved(Reopen()).ManualIps?.SequenceEqual([first]) == true, "Explicit proof must clear suppression for that address.");

                if (legacy)
                {
                    var checkRoute = bootstrap with { Port = 48553 };
                    var checkedRoutes = new List<ConnectionRoute>();
                    TrustedRoutes Checks() => new(root, Reopen(), (route, _, _, _, _) =>
                    {
                        checkedRoutes.Add(route);
                        return Task.CompletedTask;
                    });
                    await Checks().CheckAndSaveAsync(checkRoute, client, trust, generation, ct);
                    Need(Saved(Reopen()).Routes.SequenceEqual([PairingState.OverviewRoute(first), checkRoute]),
                        "A manual overview IP must not hide a distinct legacy trusted-check route at the same IP from Saved routes.");
                    Need(await Checks().TestAsync(trust, ct) == checkRoute && checkedRoutes.SequenceEqual([checkRoute, checkRoute]),
                        "Test connections must use the original trusted-check endpoint, not the overview route.");
                    Checks().Remove(trust, checkRoute, ct);
                    Need(Saved(Reopen()).Routes.SequenceEqual([PairingState.OverviewRoute(first)]),
                        "Removing the distinct legacy check route must keep the manual overview IP.");
                    Console.WriteLine("PASS same-IP legacy trusted route remains listed, testable and independently removable");
                }

                void ReplaceEnrollment()
                {
                    if (legacy) { state.Remove(trust, ct); state.Save(trust, client); }
                    else { state.RemovePeerEnrollment(pin, ct); state.SavePeerEnrollment(roleFree, client, ct); }
                }
                Need(await VerifyAt(host, 42, () => Edit(first, replacement), ReplaceEnrollment) is not null &&
                    Saved(Reopen()).Routes.Count == 0, "Re-enrolling the same leaf must retire manual state and reject an old in-flight edit.");
                Console.WriteLine($"PASS manual overview IP {(legacy ? "legacy coordinator" : "role-free")}: strict input, authenticated add/edit, duplicate, wrong leaf, refusal, cancellation, scope and enrollment retirement, suppression and re-add");

                Task<string?> Edit(string? oldIp, string? newIp) => surface.ChangeIpAsync(peer, oldIp, newIp, ct);
                async Task<string?> VerifyAt(X509Certificate2 server, int suffix, Func<Task<string?>> change, Action? collect = null)
                {
                    using var incoming = new TcpListener(IPAddress.Parse($"127.0.76.{suffix}"), DeviceOverviewWire.Port);
                    incoming.Start();
                    var pending = change();
                    using var bound = await incoming.AcceptTcpClientAsync(ct);
                    try
                    {
                        await DeviceOverviewTls.ServeAsync(bound, server, leaf => leaf == clientPin ? network : null,
                            () => { collect?.Invoke(); return null; }, write => write(), ct);
                    }
                    catch (Exception error) when ((server == wrong || collect is not null) && (error is IOException or AuthenticationException or SocketException)) { }
                    return await pending;
                }
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        }
    }

    private static void Need(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
