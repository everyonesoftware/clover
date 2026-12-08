using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Clover.Service.Pairing;

internal delegate Task ScopedPeerRouteExchange(TcpClient socket, PairingEndpoint endpoint, Stream stream, bool receiver,
    PairingPeer peer, Guid generation, Action requireScope, CancellationToken ct);

// Owns all sockets and workers for one open Add Device screen.
internal static partial class PeerPairingSession
{
    static partial void ObserveOutgoingYield();
    static partial void ObserveOutgoingFinalization();
    static partial void ObserveSessionStopping();

    private sealed record OutgoingRequest(PeerCandidate Candidate)
    {
        internal TaskCompletionSource CompetitorAdmitted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal static async Task RunAsync(X509Certificate2 identity, string name, IReadOnlySet<string> known,
        IReadOnlyList<PairingEndpoint> endpoints, Func<PairingEndpoint, IReadOnlyList<PairingEndpoint>> current,
        Action<IReadOnlyList<IPAddress>, IReadOnlyList<PeerCandidate>> update, Func<CancellationToken, Task<PeerCandidate>> select,
        Func<PairingChallenge, CancellationToken, Task<bool>> confirm, Func<PairingPeer, CancellationToken, Guid> save,
        CancellationToken ct, int port = PairingDiscovery.TcpPort,
        Func<string, IReadOnlyList<PairingLanScope>, string, Action, CancellationToken, Task>? advertise = null,
        Func<IReadOnlyList<PairingLanScope>, CancellationToken, Task<IReadOnlyList<NearbyDevice>>>? scan = null,
        ScopedPeerRouteExchange? setupRoutes = null, Action<ManualPeerProbe>? manualReady = null,
        PairingTailscaleSearch? tailSearch = null, Action<TailscaleSearchUpdate>? tailUpdate = null,
        AddDeviceDiagnostics? diagnostics = null)
    {
        var listeners = new List<(PairingEndpoint Endpoint, PairingDiscovery.PairingTcpListener Listener)>();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var token = lifetime.Token;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int acknowledged = 0;
        ExceptionDispatchInfo? uncertainty = null;
        bool canceled = false;
        var gate = new object();
        string localPin = identity.GetCertHashString(HashAlgorithmName.SHA256);
        OutgoingRequest? outgoing = null;
        bool admissionClosed = false;
        TaskCompletionSource? inboundOwner = null;
        Task<PeerCandidate?>? manualProbe = null;
        var workers = new List<Task>();
        var discoveryGate = new object();
        IReadOnlyList<PeerCandidate> broadcastPeers = [], mdnsPeers = [];
        PeerCandidate? manualPeer = null;
        Dictionary<(string Fingerprint, IPAddress Address, PairingEndpoint? Binding), bool?> capabilities = new();
        var udpReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void UdpReady()
        {
            diagnostics?.MarkUdpOpen();
            udpReady.TrySetResult();
        }
        try
        {
            diagnostics?.SetLanBindings(endpoints.Count, 0);
            foreach (var endpoint in endpoints.Take(16))
            {
                try
                {
                    if (current(endpoint).Any(e => PairingNetwork.SameEndpoint(endpoint, e)))
                    {
                        listeners.Add((endpoint, PairingDiscovery.ListenManual(endpoint, port)));
                        diagnostics?.SetLanBindings(endpoints.Count, listeners.Count);
                    }
                }
                catch (Exception error) when (error is SocketException or PairingEndpointException) { }
            }
            if (listeners.Count == 0 && tailSearch is null)
                throw new IOException("No LAN pairing address could be opened. Check the local network and whether the pairing port is in use.");
            var scopes = listeners.Select(bound => bound.Endpoint.Scope).ToArray();
            var addresses = scopes.Select(scope => scope.Address).ToArray();
            if (listeners.Count != 0) manualReady?.Invoke(StartProbe);
            update(addresses, []);
            Func<IPAddress, int, IPAddress, PairingEndpoint?>? tailQuery = tailSearch is null ? null : tailSearch.QueryBinding;
            workers.Add(GuardAsync("LAN UDP responder", () => advertise is null
                ? PairingDiscovery.AdvertiseAsync(name, token, peerScopes: scopes, fingerprint: localPin, ready: UdpReady, tailQuery: tailQuery,
                    lanLive: (scope, peer) => listeners.Any(bound => bound.Endpoint.Scope == scope &&
                        bound.Listener.IsListening && PairingLanMdns.Allows(bound.Endpoint, peer, current)),
                    reportFault: diagnostics is null ? null : diagnostics.Stop)
                : advertise(name, scopes, localPin, UdpReady, token)));
            if (listeners.Count != 0) workers.Add(GuardAsync("LAN UDP broadcast scan", ScanAsync));
            if (tailSearch is not null)
                workers.Add(GuardAsync("Tailscale search", () => tailSearch.RunAsync(udpReady.Task,
                    (endpoint, listener, ct) => GuardAsync("Tailscale TCP listener", async () =>
                    {
                        try { await ReceiveAsync(endpoint, listener, ct).ConfigureAwait(false); }
                        catch (Exception error) when (ct.IsCancellationRequested && error is not PairingUncertainException) { }
                    }),
                    snapshot =>
                    {
                        var peers = snapshot.Peers?.Where(peer => peer.Fingerprint != localPin && !known.Contains(peer.Fingerprint)).ToArray();
                        diagnostics?.ObserveTail(snapshot.Binding is not null, snapshot.Targets, peers?.Length ?? 0);
                        tailUpdate?.Invoke(snapshot with { Peers = peers });
                    }, token, port, reportFault: diagnostics is null ? null : diagnostics.Stop)));
            if (OperatingSystem.IsWindows() && port == PairingDiscovery.TcpPort && scan is null && advertise is null)
            {
                workers.Add(GuardAsync("LAN mDNS scan", ScanMdnsAsync));
                foreach (var (endpoint, _) in listeners.Where(bound => bound.Endpoint.Scope.InterfaceIndex > 0))
                    workers.Add(GuardAsync("LAN mDNS advertisement", () => AdvertiseMdnsAsync(endpoint)));
            }
            foreach (var (endpoint, listener) in listeners)
                workers.Add(GuardAsync("LAN TCP listener", () => ReceiveAsync(endpoint, listener, token)));
            workers.Add(GuardAsync("Pairing request", RequestAsync));
            await completion.Task.WaitAsync(ct).ConfigureAwait(false);

            Task<PeerCandidate?> StartProbe(IPAddress target, int udpPort, CancellationToken caller)
            {
                lock (gate)
                {
                    token.ThrowIfCancellationRequested();
                    if (manualProbe is { IsCompleted: false })
                        throw new PairingEndpointException("A manual search is already in progress.");
                    return manualProbe = Task.Run(async () =>
                    {
                        using var probe = CancellationTokenSource.CreateLinkedTokenSource(token, caller);
                        probe.Token.ThrowIfCancellationRequested();
                        var bound = RequireManualBinding(target);
                        var hint = await PairingDiscovery.ProbePeerAsync(bound.Scope, target, udpPort,
                            TimeSpan.FromSeconds(2), probe.Token).ConfigureAwait(false);
                        PeerCandidate? found = null;
                        if (hint?.Fingerprint is { } pin && pin != localPin && !known.Contains(pin))
                        {
                            RequireManualBinding(target, bound);
                            found = new PeerCandidate(hint.Name, pin, target, bound, Methods: PeerDiscoveryMethod.Manual,
                                AcceptsIncomingPairing: hint.AcceptsIncomingPairing);
                        }
                        lock (discoveryGate)
                        {
                            probe.Token.ThrowIfCancellationRequested();
                            manualPeer = found;
                            PublishCurrent(found is null ? [] : [found]);
                            return found is not null ? WithCapability(found) : null;
                        }
                    }, token);
                }
            }

            PairingEndpoint RequireManualBinding(IPAddress target, PairingEndpoint? expected = null)
            {
                if (addresses.Contains(target))
                    throw new PairingEndpointException("Enter the other device’s IPv4 address, not one of this PC’s addresses.");
                var eligible = new List<PairingEndpoint>();
                foreach (var (endpoint, _) in listeners)
                {
                    if (!endpoint.Scope.ContainsHost(target)) continue;
                    try
                    {
                        if (PairingNetwork.AllowsPeer(endpoint, endpoint.Scope.Address, target, current(endpoint))) eligible.Add(endpoint);
                    }
                    catch (PairingEndpointException) { /* This interface is no longer eligible. */ }
                }
                if (eligible.Count != 1 || (expected is not null && !PairingNetwork.SameEndpoint(eligible[0], expected)))
                    throw new PairingEndpointException("The device needs one available local network path. Check its IPv4 address and your network connection.");
                return eligible[0];
            }

            async Task ScanAsync()
            {
                while (true)
                {
                    var found = await (scan ?? PairingDiscovery.FindPeersAsync)(scopes, token).ConfigureAwait(false);
                    Publish(found.Where(device => device.Fingerprint is not null)
                        .Select(device => new PeerCandidate(device.Name, device.Fingerprint!, device.Address,
                            DiscoveryBinding: listeners.FirstOrDefault(bound => bound.Endpoint.Scope == device.DiscoveryScope).Endpoint,
                            Methods: PeerDiscoveryMethod.Broadcast, AcceptsIncomingPairing: device.AcceptsIncomingPairing))
                        .ToArray(), mdns: false);
                    await Task.Delay(TimeSpan.FromMilliseconds(500), token).ConfigureAwait(false);
                }
            }

            async Task ScanMdnsAsync()
            {
                var bindings = listeners.Select(bound => bound.Endpoint).ToArray();
                while (true)
                {
                    var peers = await PairingLanMdns.FindAsync(bindings, current,
                        (index, ct) => WindowsLanMdns.FindAsync(index, () => bindings.Any(binding =>
                            binding.Scope.InterfaceIndex == index && PairingLanMdns.IsCurrent(binding, current)), ct),
                        PairingDiscovery.ProbePeerAsync, token).ConfigureAwait(false);
                    Publish(peers, mdns: true);
                    await Task.Delay(700, token).ConfigureAwait(false);
                }
            }

            async Task AdvertiseMdnsAsync(PairingEndpoint endpoint)
            {
                await udpReady.Task.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    await WindowsLanMdns.AdvertiseAsync(endpoint.Scope, $"clover-{Guid.NewGuid():N}",
                        () => PairingLanMdns.IsCurrent(endpoint, current), () => { }, token).ConfigureAwait(false);
                }
                catch (Exception error) when (PairingLanMdns.OptionalFailure(error)) { /* Keep LAN UDP discovery and pairing open. */ }
            }

            void Publish(IReadOnlyList<PeerCandidate> peers, bool mdns)
            {
                lock (discoveryGate)
                {
                    token.ThrowIfCancellationRequested();
                    var eligible = peers.Where(peer => peer.Fingerprint != localPin && !known.Contains(peer.Fingerprint)).ToArray();
                    if (mdns) mdnsPeers = eligible;
                    else broadcastPeers = eligible;
                    PublishCurrent(eligible);
                }
            }

            static (string Fingerprint, IPAddress Address, PairingEndpoint? Binding) ProofKey(PeerCandidate peer) =>
                (peer.Fingerprint, peer.Address, peer.ManualBinding ?? peer.DiscoveryBinding);

            PeerCandidate WithCapability(PeerCandidate peer) => peer with { AcceptsIncomingPairing = capabilities.GetValueOrDefault(ProofKey(peer)) };

            bool IsLive(PeerCandidate peer) => ProofKey(peer).Binding is not { } binding || PairingLanMdns.Allows(binding, peer.Address, current);

            // Under discoveryGate: v2 refreshes the binding, but only a fresh v4 changes its capability.
            // With no remaining scoped observation the key is retired, so a later v2 starts at unknown.
            void PublishCurrent(PeerCandidate[] fresh)
            {
                broadcastPeers = broadcastPeers.Where(IsLive).ToArray();
                mdnsPeers = mdnsPeers.Where(IsLive).ToArray();
                if (manualPeer is { } manual && !IsLive(manual)) manualPeer = null;
                var live = broadcastPeers.Concat(mdnsPeers).Select(ProofKey);
                if (manualPeer is { } activeManual) live = live.Append(ProofKey(activeManual));
                var explicitReadings = fresh.Where(peer => peer.AcceptsIncomingPairing is not null)
                    .ToLookup(ProofKey, peer => peer.AcceptsIncomingPairing);
                capabilities = live.Distinct().ToDictionary(key => key,
                    key => explicitReadings[key].FirstOrDefault() ?? capabilities.GetValueOrDefault(key));
                var merged = PairingLanMdns.Merge(broadcastPeers.Select(WithCapability).ToArray(), mdnsPeers.Select(WithCapability).ToArray());
                if (diagnostics is not null) diagnostics.ObserveLan(merged.Count,
                    merged.Aggregate(manualPeer is null ? PeerDiscoveryMethod.None : PeerDiscoveryMethod.Manual,
                        (methods, peer) => methods | peer.Methods));
                update(addresses, merged);
            }

            async Task ReceiveAsync(PairingEndpoint endpoint, TcpListener listener, CancellationToken listenerToken)
            {
                while (true)
                {
                    using var socket = await PairingDiscovery.AcceptSelectedAsync(listener, endpoint, CurrentIngress, listenerToken).ConfigureAwait(false);
                    if (endpoint.Mode == PairingMode.Tailscale && (socket.Client.RemoteEndPoint is not IPEndPoint remote ||
                        tailSearch?.Allows(endpoint, remote.Address) != true)) continue;
                    using var exchange = CancellationTokenSource.CreateLinkedTokenSource(listenerToken);
                    exchange.CancelAfter(TimeSpan.FromSeconds(5));
                    var callbacks = PrepareExchange(endpoint, socket, exchange.Token);
                    TaskCompletionSource? admission = null;
                    bool shown = false;
                    try
                    {
                        PairingDiscovery.SetOutgoingInterface(socket.Client, endpoint.Scope.InterfaceIndex);
                        await PairingProtocol.ReceivePeerAsync(socket, identity, name, async (challenge, approval) =>
                        {
                            CheckScope(endpoint, socket);
                            shown = true;
                            exchange.CancelAfter(Timeout.InfiniteTimeSpan);
                            var approved = await confirm(challenge, approval).ConfigureAwait(false);
                            if (approved && endpoint.Mode == PairingMode.Tailscale) CheckScope(endpoint, socket);
                            return approved;
                        }, callbacks.Save, exchange.Token, fingerprint =>
                        {
                            lock (gate)
                            {
                                // Arbitrate by authenticated identity, not the transport each user selected.
                                // A same-transport Tailscale request must still match the exact selected path.
                                if (admissionClosed || listenerToken.IsCancellationRequested || inboundOwner is not null ||
                                    known.Contains(fingerprint) || (outgoing?.Candidate is { } candidate &&
                                    (candidate.Fingerprint != fingerprint || string.CompareOrdinal(localPin, fingerprint) < 0 ||
                                     (endpoint.Mode == PairingMode.Tailscale && candidate.Mode == PairingMode.Tailscale &&
                                      (candidate.DiscoveryBinding is not { } selected || !PairingNetwork.SameEndpoint(selected, endpoint) ||
                                       socket.Client.RemoteEndPoint is not IPEndPoint source || !source.Address.Equals(candidate.Address))))))
                                    return false;
                                inboundOwner = admission = new(TaskCreationOptions.RunContinuationsAsynchronously);
                                outgoing?.CompetitorAdmitted.TrySetResult();
                            }
                            return true;
                        }, callbacks.Routes, Acknowledge).ConfigureAwait(false);
                        completion.TrySetResult();
                        return;
                    }
                    catch (Exception error)
                    {
                        bool rejected = !listenerToken.IsCancellationRequested && !shown &&
                            error is IOException or InvalidDataException or AuthenticationException or OperationCanceledException or SocketException or PairingEndpointException;
                        bool retired = listenerToken.IsCancellationRequested && !token.IsCancellationRequested && error is not PairingUncertainException;
                        // Only recoverable failures release selection. A terminal outcome settles the session instead.
                        if ((rejected || retired) && admission is not null)
                        {
                            lock (gate)
                            {
                                if (ReferenceEquals(inboundOwner, admission)) inboundOwner = null;
                                admission.SetResult();
                            }
                        }
                        if (!rejected) throw;
                    }
                }

                IReadOnlyList<PairingEndpoint> CurrentIngress()
                {
                    try { return current(endpoint); }
                    catch (Exception error) when (endpoint.Mode == PairingMode.Tailscale &&
                        error is PairingEndpointException or System.Net.NetworkInformation.NetworkInformationException)
                    { return []; } // The Tailscale watcher retires the listener without stopping LAN.
                }
            }

            async Task RequestAsync()
            {
                while (true)
                {
                    var candidate = await select(token).ConfigureAwait(false);
                    if (!CanSelect(candidate)) continue;
                    Task? inbound;
                    OutgoingRequest? request = null;
                    lock (gate)
                    {
                        inbound = inboundOwner?.Task;
                        if (inbound is null) outgoing = request = new(candidate);
                    }
                    if (request is not null)
                    {
                        bool yielded = false;
                        try
                        {
                            await RequestSelectedAsync(candidate).ConfigureAwait(false);
                        }
                        catch (Exception error) when (!token.IsCancellationRequested && error is not PairingUncertainException &&
                            string.CompareOrdinal(localPin, candidate.Fingerprint) > 0 &&
                            error is (IOException or AuthenticationException or SocketException))
                        {
                            // Let the lower fingerprint's TLS request reach admission. Remember it even
                            // if it retires before this worker can resume.
                            try
                            {
                                await request.CompetitorAdmitted.Task.WaitAsync(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
                                yielded = true;
                            }
                            catch (TimeoutException) { }
                            if (!yielded) throw;
                        }
                        finally
                        {
                            lock (gate)
                            {
                                if (yielded && !token.IsCancellationRequested)
                                {
                                    outgoing = null;
                                    inbound = inboundOwner?.Task;
                                }
                                else
                                {
                                    // Stop admission before reporting success or letting GuardAsync report failure.
                                    // Listener cancellation happens later and cannot arbitrate this transition.
                                    admissionClosed = true;
                                }
                            }
                            ObserveOutgoingFinalization();
                        }
                        if (!yielded)
                        {
                            completion.TrySetResult();
                            return;
                        }
                        token.ThrowIfCancellationRequested();
                        ObserveOutgoingYield();
                    }
                    // Do not retry the discarded selection. Wait for the owner to release admission,
                    // then ask for a new explicit selection if the session has not already settled.
                    if (inbound is not null) await inbound.WaitAsync(token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                }
            }

            bool CanSelect(PeerCandidate candidate)
            {
                if (candidate.AcceptsIncomingPairing == false) return false;
                if (candidate.Mode != PairingMode.Lan) return true;
                lock (discoveryGate)
                {
                    var proof = ProofKey(candidate);
                    return capabilities.TryGetValue(proof, out var accepts) ? accepts != false
                        : candidate.DiscoveryBinding is null; // Scoped automatic proof was retired.
                }
            }

            async Task RequestSelectedAsync(PeerCandidate candidate)
            {
                var tailBinding = candidate.Mode == PairingMode.Tailscale ? candidate.DiscoveryBinding : null;
                // Use the existing scoped connector, but only from adapters actually listening in this session.
                using var socket = await PairingDiscovery.ConnectAsync(candidate.Address.ToString(), () =>
                    tailBinding is not null ? [RequireTailBinding(candidate.Address, tailBinding).Scope] :
                    candidate.ManualBinding is { } manual ? [RequireManualBinding(candidate.Address, manual).Scope] :
                    candidate.DiscoveryBinding is { } mdns ? [RequireMdnsBinding(candidate.Address, mdns).Scope] : listeners
                        .Where(bound => current(bound.Endpoint).Any(e => PairingNetwork.SameEndpoint(bound.Endpoint, e)))
                        .Select(bound => bound.Endpoint.Scope).ToArray(), port, TimeSpan.FromSeconds(4),
                    token, candidate.Mode).ConfigureAwait(false);
                var endpoint = tailBinding ?? listeners.Single(bound => bound.Endpoint.Scope.Address.Equals(((IPEndPoint)socket.Client.LocalEndPoint!).Address)).Endpoint;
                if (candidate.ManualBinding is { } binding)
                {
                    RequireManualBinding(candidate.Address, binding);
                    CheckScope(binding, socket);
                }
                if (tailBinding is not null) CheckScope(RequireTailBinding(candidate.Address, tailBinding), socket);
                else if (candidate.DiscoveryBinding is { } discovered)
                    CheckScope(RequireMdnsBinding(candidate.Address, discovered), socket);
                using var exchange = CancellationTokenSource.CreateLinkedTokenSource(token);
                exchange.CancelAfter(TimeSpan.FromSeconds(5));
                var callbacks = PrepareExchange(endpoint, socket, exchange.Token);
                await PairingProtocol.RequestPeerAsync(socket, identity, name, candidate.Fingerprint, async (challenge, approval) =>
                {
                    CheckScope(endpoint, socket);
                    exchange.CancelAfter(Timeout.InfiniteTimeSpan);
                    var approved = await confirm(challenge, approval).ConfigureAwait(false);
                    if (approved && endpoint.Mode == PairingMode.Tailscale) CheckScope(endpoint, socket);
                    return approved;
                }, callbacks.Save, exchange.Token, callbacks.Routes, Acknowledge).ConfigureAwait(false);
            }

            PairingEndpoint RequireTailBinding(IPAddress address, PairingEndpoint binding)
            {
                if (tailSearch?.Allows(binding, address) != true)
                    throw new PairingEndpointException("The Tailscale path for this device is no longer available.");
                return binding;
            }

            PairingEndpoint RequireMdnsBinding(IPAddress address, PairingEndpoint binding)
            {
                if (!listeners.Any(bound => PairingNetwork.SameEndpoint(binding, bound.Endpoint)) ||
                    !PairingLanMdns.Allows(binding, address, current))
                    throw new PairingEndpointException("The local network path for this device is no longer available.");
                return binding;
            }

            void CheckScope(PairingEndpoint endpoint, TcpClient socket)
            {
                if (socket.Client.LocalEndPoint is not IPEndPoint local || socket.Client.RemoteEndPoint is not IPEndPoint remote ||
                    !PairingNetwork.AllowsPeer(endpoint, local.Address, remote.Address, current(endpoint)) ||
                    (endpoint.Mode == PairingMode.Tailscale && tailSearch?.Allows(endpoint, remote.Address) != true))
                    throw new IOException(endpoint.Mode == PairingMode.Tailscale ? "The Tailscale pairing interface changed." : "The LAN pairing interface changed.");
            }

            (Action<PairingPeer> Save, PeerRouteExchange? Routes) PrepareExchange(PairingEndpoint endpoint, TcpClient socket, CancellationToken ct)
            {
                Guid generation = default;
                void RequireScope() => CheckScope(endpoint, socket);
                return (peer =>
                {
                    RequireScope();
                    generation = save(peer, ct);
                }, setupRoutes is null ? null : (stream, receiver, peer, routeToken) =>
                    setupRoutes(socket, endpoint, stream, receiver, peer, generation, RequireScope, routeToken));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            canceled = true;
        }
        catch (Exception) when (Volatile.Read(ref acknowledged) != 0) { /* Optional work cannot change trust. */ }
        catch (Exception error)
        {
            if (!ct.IsCancellationRequested) diagnostics?.Stop("Discovery setup", error);
            throw;
        }
        finally
        {
            ObserveSessionStopping();
            await lifetime.CancelAsync().ConfigureAwait(false);
            Task<PeerCandidate?>? pendingProbe;
            lock (gate) pendingProbe = manualProbe;
            foreach (var bound in listeners) bound.Listener.Dispose();
            await Task.WhenAll(workers).ConfigureAwait(false);
            if (pendingProbe is not null)
                await Task.WhenAny(pendingProbe).ConfigureAwait(false); // The probe caller owns its result; wait only for socket disposal.
        }

        // An external cancellation may reach the wait before the exchange can report
        // possible partial trust. Only reconsider cancellation, not a settled winner.
        if (canceled)
        {
            if (completion.Task.IsCompletedSuccessfully || Volatile.Read(ref acknowledged) != 0) return;
            uncertainty?.Throw();
            ct.ThrowIfCancellationRequested();
        }

        void Acknowledge() => Volatile.Write(ref acknowledged, 1);

        async Task GuardAsync(string worker, Func<Task> run)
        {
            try { await run().ConfigureAwait(false); }
            catch (PairingUncertainException error)
            {
                Interlocked.CompareExchange(ref uncertainty, ExceptionDispatchInfo.Capture(error), null);
                if (!token.IsCancellationRequested)
                {
                    diagnostics?.Stop(worker, error);
                    completion.TrySetException(error);
                }
            }
            catch (Exception) when (token.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (error is not OperationCanceledException) diagnostics?.Stop(worker, error);
                completion.TrySetException(error);
            }
        }
    }

}
