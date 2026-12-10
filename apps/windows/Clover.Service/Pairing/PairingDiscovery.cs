using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace Clover.Service.Pairing;

// Display-only discovery result. The address and name do not establish identity.
internal sealed record NearbyDevice(string Name, IPAddress Address, string? Fingerprint = null,
    bool? AcceptsIncomingPairing = null, PairingLanScope? DiscoveryScope = null);
[Flags]
internal enum PeerDiscoveryMethod { None = 0, Broadcast = 1, Mdns = 2, Manual = 4, Tailscale = 8 }
internal sealed record PeerCandidate(string Name, string Fingerprint, IPAddress Address, PairingEndpoint? ManualBinding = null,
    PairingEndpoint? DiscoveryBinding = null, PeerDiscoveryMethod Methods = PeerDiscoveryMethod.None, bool? AcceptsIncomingPairing = null)
{
    internal PairingMode Mode => DiscoveryBinding?.Mode ?? PairingMode.Lan;
}
internal delegate Task<PeerCandidate?> ManualPeerProbe(IPAddress address, int port, CancellationToken ct);
internal sealed record TailscaleSearchUpdate(string? Error, PairingEndpoint? Binding = null,
    IReadOnlyList<PeerCandidate>? Peers = null, int Targets = 0);

internal static class PairingDiscovery
{
    internal const int TcpPort = 48553;
    internal const int UdpPort = 48554;
    internal const int OverviewPort = 48556;
    internal const int RecoveryUdpPort = 48557;
    private const string TailscaleAddressRequired = "Enter a Tailscale device IPv4 address. Windows Tailscale connections do not resolve hostnames.";
    private const int MaxProbes = 16;
    private const int MaxResults = 32;
    private const int MaxConnectAttempts = 8;
    private static readonly TimeSpan ScanWindow = TimeSpan.FromMilliseconds(1250);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromMilliseconds(900);

    internal static IReadOnlyList<IPAddress> LocalAddresses() =>
        PairingLanScope.Current().Select(scope => scope.Address).Distinct().ToArray();

    internal static bool IsLocalPeer(IPAddress address) => FindScope(address, PairingLanScope.Current()) is not null;

    internal sealed class PairingTcpListener(IPAddress address, int port) : TcpListener(address, port)
    {
        // Server is not a read-only accessor on all runtimes: it can reapply
        // ExclusiveAddressUse, which is illegal once the socket is bound.
        internal bool IsListening => Active;
    }

    internal static PairingTcpListener ListenManual(PairingEndpoint? endpoint, int port)
    {
        var listener = new PairingTcpListener(endpoint?.Scope.Address ?? IPAddress.Any, port) { ExclusiveAddressUse = true };
        try
        {
            if (endpoint is not null) SetOutgoingInterface(listener.Server, endpoint.Scope.InterfaceIndex);
            listener.Start(backlog: 2);
            return listener;
        }
        catch { listener.Dispose(); throw; }
    }

    private static bool IsLocalPeerOnAddress(IPAddress peer, IPAddress local, IReadOnlyList<PairingLanScope> scopes) =>
        !scopes.Any(scope => scope.Address.Equals(peer)) &&
        scopes.Any(scope => scope.Address.Equals(local) && scope.ContainsHost(peer));

    internal static async Task<TcpClient> AcceptLocalAsync(TcpListener listener, IReadOnlyList<IPAddress> local,
        Func<IReadOnlyList<PairingLanScope>> scopes, CancellationToken ct)
    {
        while (true)
        {
            var connection = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            bool admitted = false;
            try
            {
                admitted = connection.Client.LocalEndPoint is IPEndPoint target && local.Contains(target.Address) &&
                    connection.Client.RemoteEndPoint is IPEndPoint source &&
                    IsLocalPeerOnAddress(source.Address, target.Address, scopes());
                if (admitted) return connection;
            }
            finally { if (!admitted) connection.Dispose(); }
        }
    }

    internal static async Task<TcpClient> AcceptSelectedAsync(TcpListener listener, PairingEndpoint bound,
        Func<IReadOnlyList<PairingEndpoint>> current, CancellationToken ct)
    {
        while (true)
        {
            var connection = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            bool admitted = false;
            try
            {
                admitted = connection.Client.LocalEndPoint is IPEndPoint target && bound.Scope.Address.Equals(target.Address) &&
                    connection.Client.RemoteEndPoint is IPEndPoint source &&
                    PairingNetwork.AllowsPeer(bound, target.Address, source.Address, current());
                if (admitted) return connection;
            }
            finally { if (!admitted) connection.Dispose(); }
        }
    }

    internal static async Task AdvertiseAsync(string name, CancellationToken ct, PairingEndpoint? endpoint = null,
        IReadOnlyList<PairingLanScope>? peerScopes = null, string? fingerprint = null, Action? ready = null,
        Func<IPAddress, int, IPAddress, PairingEndpoint?>? tailQuery = null, Func<PairingLanScope, IPAddress, bool>? lanLive = null,
        Action<string, Exception>? reportFault = null)
    {
        ct.ThrowIfCancellationRequested();
        string? stage = "read discovery scopes";
        try
        {
            var scopes = peerScopes ?? (endpoint is null ? PairingLanScope.Current() : new[] { endpoint.Scope });
            using var socket = OpenDiscoveryListener(UdpPort, tailQuery is not null, stageChanged: value => stage = value);
            stage = "signal discovery readiness";
            ready?.Invoke();
            stage = null; // The receive loop reports its own stage.
            await AdvertiseAsync(name, scopes, socket, ct, fingerprint, tailQuery, lanLive, reportFault).ConfigureAwait(false);
        }
        catch (Exception error) when (stage is not null && reportFault is not null &&
            !ct.IsCancellationRequested && error is not OperationCanceledException)
        {
            ReportResponderFault(reportFault, stage, error);
            throw;
        }
    }

    internal static Socket OpenDiscoveryListener(int port, bool tailReplies = false, Action<string>? stageChanged = null)
    {
        stageChanged?.Invoke("create discovery socket");
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            stageChanged?.Invoke("configure discovery socket");
            if (OperatingSystem.IsWindows()) socket.ExclusiveAddressUse = true;
            if (tailReplies) socket.SendTimeout = 200;
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
            stageChanged?.Invoke("bind discovery socket");
            socket.Bind(new IPEndPoint(IPAddress.Any, port));
            return socket;
        }
        catch { socket.Dispose(); throw; }
    }

    internal static async Task AdvertiseAsync(string name, IReadOnlyList<PairingLanScope> scopes, Socket socket,
        CancellationToken ct, string? fingerprint = null, Func<IPAddress, int, IPAddress, PairingEndpoint?>? tailQuery = null,
        Func<PairingLanScope, IPAddress, bool>? lanLive = null, Action<string, Exception>? reportFault = null,
        bool recovery = false)
    {
        var replies = new Dictionary<PairingLanScope, Socket>();
        string stage = "prepare discovery receive loop";
        try
        {
            string label = PairingLanProtocol.DisplayName(name);
            var packet = new byte[(fingerprint is null ? PairingLanProtocol.PacketSize : PairingLanProtocol.PeerPacketSize) + 1];
            var localAddresses = scopes.Select(s => s.Address).ToHashSet();
            long recoveryWindow = 0;
            int recoveryBudget = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                stage = "receive datagram";
                var received = await ReceiveAsync(socket, packet, ct).ConfigureAwait(false);
                stage = "inspect packet metadata and query";
                if (received is not { } query || query.RemoteEndPoint is not IPEndPoint peer || peer.Port == 0 ||
                    localAddresses.Contains(peer.Address)) continue;
                if (tailQuery is not null && fingerprint is not null &&
                    PairingLanProtocol.TryReadPeerQuery(packet.AsSpan(0, query.ReceivedBytes), out var tailNonce, tailnet: true))
                {
                    stage = "Tailscale scope check";
                    if (tailQuery(query.PacketInformation.Address, query.PacketInformation.Interface, peer.Address) is { } tail)
                    {
                        ct.ThrowIfCancellationRequested();
                        stage = "Tailscale reply";
                        try { PairingTailscaleUdp.Reply(socket, tail.Scope, peer, PairingLanProtocol.PeerReply(tailNonce, label, fingerprint, tailnet: true)); }
                        catch (SocketException) when (!ct.IsCancellationRequested) { /* No unscoped reply. */ }
                    }
                    continue;
                }
                Guid nonce = default;
                bool capability = fingerprint is not null &&
                    PairingLanProtocol.TryReadCapabilityQuery(packet.AsSpan(0, query.ReceivedBytes), out nonce);
                bool valid = capability || (!recovery && (fingerprint is null ? PairingLanProtocol.TryReadQuery(packet.AsSpan(0, query.ReceivedBytes), out nonce)
                    : PairingLanProtocol.TryReadPeerQuery(packet.AsSpan(0, query.ReceivedBytes), out nonce)));
                if (!valid) continue;
                if (recovery)
                {
                    long now = Environment.TickCount64;
                    if (now - recoveryWindow >= 1000 || recoveryWindow == 0) (recoveryWindow, recoveryBudget) = (now, 64);
                    if (recoveryBudget == 0) continue;
                    recoveryBudget--;
                }

                // Check the ingress adapter, destination and source together. A matching
                // private subnet on a different interface does not qualify this packet.
                foreach (var scope in scopes)
                {
                    stage = "match LAN ingress";
                    if (query.PacketInformation.Interface != scope.InterfaceIndex || !scope.ContainsHost(peer.Address) ||
                        !(scope.Address.Equals(query.PacketInformation.Address) ||
                          Equals(scope.Broadcast, query.PacketInformation.Address))) continue;
                    stage = scope.Address.Equals(query.PacketInformation.Address) ? "LAN unicast scope check" : "LAN broadcast scope check";
                    if (lanLive?.Invoke(scope, peer.Address) == false) continue;
                    try
                    {
                        stage = "open scoped LAN reply socket";
                        if (!replies.TryGetValue(scope, out var replySocket))
                        {
                            replySocket = OpenUdp(scope, broadcast: false);
                            replies.Add(scope, replySocket);
                        }
                        stage = "encode LAN reply";
                        byte[] response = fingerprint is null ? PairingLanProtocol.Reply(nonce, label)
                            : capability ? PairingLanProtocol.CapabilityReply(nonce, label, fingerprint, acceptsIncomingPairing: true)
                            : PairingLanProtocol.PeerReply(nonce, label, fingerprint);
                        stage = "send LAN reply";
                        await replySocket.SendToAsync(response, SocketFlags.None, peer, ct)
                            .ConfigureAwait(false);
                    }
                    catch (SocketException) when (!ct.IsCancellationRequested) { /* Adapter or route went away. */ }
                    break; // At most one unicast reply per solicitation.
                }
            }
        }
        catch (Exception error) when (reportFault is not null && !ct.IsCancellationRequested && error is not OperationCanceledException)
        {
            ReportResponderFault(reportFault, stage, error);
            throw;
        }
        finally
        {
            foreach (var reply in replies.Values) reply.Dispose();
        }
    }

    private static void ReportResponderFault(Action<string, Exception> report, string stage, Exception error)
    {
        try { report($"LAN UDP responder / {stage}", error); }
        catch (Exception) { /* A diagnostic must not replace the original socket failure. */ }
    }

    internal static Task<IReadOnlyList<NearbyDevice>> FindAsync(CancellationToken ct) =>
        FindAsync(PairingLanScope.Current(), static scope => scope.Broadcast, UdpPort, ScanWindow, ct);

    internal static Task<IReadOnlyList<NearbyDevice>> FindPeersAsync(IReadOnlyList<PairingLanScope> scopes, CancellationToken ct) =>
        FindAsync(scopes, static scope => scope.Broadcast, UdpPort, ScanWindow, ct, peerMode: true);

    internal static (IPAddress Address, int Port) ParsePeerProbe(string address, string port)
    {
        if (!IPAddress.TryParse(address, out var literal) || literal.AddressFamily != AddressFamily.InterNetwork ||
            literal.ToString() != address)
            throw new PairingEndpointException("Enter an IPv4 address in dotted-decimal form, such as 192.168.1.20.");
        if (port.Length is < 1 or > 5 || !port.All(char.IsAsciiDigit) || !int.TryParse(port, out var number) ||
            number is < 1 or > 65535 || number.ToString(System.Globalization.CultureInfo.InvariantCulture) != port)
            throw new PairingEndpointException("Enter a UDP discovery port from 1 to 65535.");
        return (literal, number);
    }

    internal static async Task<NearbyDevice?> ProbePeerAsync(PairingLanScope scope, IPAddress target, int port,
        TimeSpan window, CancellationToken ct) =>
        await ProbePeerCoreAsync(scope, target, port, window, ct, null).ConfigureAwait(false);

    internal static Task<NearbyDevice?> ProbeTailPeerAsync(PairingLanScope scope, IPAddress target, int port,
        TimeSpan window, CancellationToken ct, Func<bool> live) => ProbePeerCoreAsync(scope, target, port, window, ct, live);

    private static async Task<NearbyDevice?> ProbePeerCoreAsync(PairingLanScope scope, IPAddress target, int port,
        TimeSpan window, CancellationToken ct, Func<bool>? tailLive)
    {
        ct.ThrowIfCancellationRequested();
        if (port is < 1 or > 65535 || scope.Address.Equals(target) || (tailLive is null && !scope.ContainsHost(target)))
            throw new PairingEndpointException("Enter a different device’s IPv4 address on the local subnet and a valid UDP discovery port.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(window);
        var token = deadline.Token;
        bool tailnet = tailLive is not null;
        using var socket = OpenUdp(scope, broadcast: false, receivePackets: true, mode: tailnet ? PairingMode.Tailscale : PairingMode.Lan);
        Guid nonce = Guid.NewGuid();
        Guid capabilityNonce = tailnet ? default : Guid.NewGuid();
        NearbyDevice? legacy = null;
        var packet = new byte[PairingLanProtocol.PeerPacketSize + 1];
        try
        {
            if (tailLive is not null && !tailLive()) return null;
            await socket.SendToAsync(PairingLanProtocol.PeerQuery(nonce, tailnet), SocketFlags.None, new IPEndPoint(target, port), token)
                .ConfigureAwait(false);
            if (!tailnet)
                await socket.SendToAsync(PairingLanProtocol.CapabilityQuery(capabilityNonce), SocketFlags.None, new IPEndPoint(target, port), token)
                    .ConfigureAwait(false);
            while (true)
            {
                var received = await ReceiveAsync(socket, packet, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (received is { } reply && reply.RemoteEndPoint is IPEndPoint sender && sender.Address.Equals(target) &&
                    (!tailnet || sender.Port == port) &&
                    reply.PacketInformation.Interface == scope.InterfaceIndex && scope.Address.Equals(reply.PacketInformation.Address))
                {
                    if (!tailnet && PairingLanProtocol.TryReadCapabilityReply(packet.AsSpan(0, reply.ReceivedBytes), capabilityNonce,
                        out var name, out var pin, out var accepts))
                        return new NearbyDevice(name, target, pin, accepts);
                    if (PairingLanProtocol.TryReadPeerReply(packet.AsSpan(0, reply.ReceivedBytes), nonce, out name, out pin, tailnet))
                    {
                        if (tailLive is not null) return tailLive() ? new NearbyDevice(name, target, pin) : null;
                        legacy ??= new NearbyDevice(name, target, pin);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested) { return legacy; }
    }

    internal static async Task<IReadOnlyList<NearbyDevice>> FindAsync(IReadOnlyList<PairingLanScope> scopes,
        Func<PairingLanScope, IPAddress?> destination, int port, TimeSpan window, CancellationToken ct, bool peerMode = false,
        Func<PairingLanScope, IPAddress, string, bool>? acceptRecovery = null,
        Func<PairingLanScope, IPAddress, bool>? sendRecovery = null, bool acceptPairedLanHint = false)
    {
        ct.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(window);
        var localAddresses = scopes.Select(s => s.Address).ToHashSet();
        var devices = new Dictionary<(IPAddress Address, string? Fingerprint, PairingLanScope? Scope), NearbyDevice>();
        var targets = scopes.Select(scope => (Scope: scope, Target: destination(scope)))
            .Where(probe => probe.Target is not null)
            .Distinct()
            .Take(MaxProbes);
        await Task.WhenAll(targets.Select(probe => ScanAsync(probe.Scope, probe.Target!))).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return devices.Values.OrderBy(device => device.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(device => device.Address.ToString(), StringComparer.Ordinal).ToArray();

        async Task ScanAsync(PairingLanScope scope, IPAddress target)
        {
            try
            {
                deadline.Token.ThrowIfCancellationRequested();
                using var socket = OpenUdp(scope, broadcast: true);
                Guid nonce = Guid.NewGuid();
                Guid capabilityNonce = peerMode ? Guid.NewGuid() : default;
                if (acceptRecovery is null)
                {
                    var solicitation = peerMode ? PairingLanProtocol.PeerQuery(nonce) : PairingLanProtocol.Query(nonce);
                    await socket.SendToAsync(solicitation, SocketFlags.None, new IPEndPoint(target, port), deadline.Token)
                        .ConfigureAwait(false);
                }
                if (peerMode && (sendRecovery is null || sendRecovery(scope, target)))
                    await socket.SendToAsync(PairingLanProtocol.CapabilityQuery(capabilityNonce), SocketFlags.None,
                        new IPEndPoint(target, port), deadline.Token).ConfigureAwait(false);
                var packet = new byte[(peerMode ? PairingLanProtocol.PeerPacketSize : PairingLanProtocol.PacketSize) + 1];
                while (!deadline.IsCancellationRequested)
                {
                    var received = await ReceiveAsync(socket, packet, deadline.Token).ConfigureAwait(false);
                    if (received is not { } reply || reply.RemoteEndPoint is not IPEndPoint sender ||
                        reply.PacketInformation.Interface != scope.InterfaceIndex ||
                        !scope.Address.Equals(reply.PacketInformation.Address) || localAddresses.Contains(sender.Address) ||
                        !scope.ContainsHost(sender.Address) || (acceptRecovery is not null && !target.Equals(scope.Broadcast) && !sender.Address.Equals(target))) continue;
                    string? fingerprint = null;
                    string name = "";
                    bool accepts = false;
                    bool capability = peerMode && PairingLanProtocol.TryReadCapabilityReply(packet.AsSpan(0, reply.ReceivedBytes),
                        capabilityNonce, out name, out fingerprint, out accepts);
                    bool valid = capability || (peerMode ? PairingLanProtocol.TryReadPeerReply(packet.AsSpan(0, reply.ReceivedBytes), nonce, out name, out fingerprint)
                        : PairingLanProtocol.TryReadReply(packet.AsSpan(0, reply.ReceivedBytes), nonce, out name));
                    bool recoveryName = name == "Clover" || (acceptPairedLanHint && name == "Clover paired LAN");
                    if (!valid || (acceptRecovery is not null && (!capability || !accepts || !recoveryName || fingerprint is null ||
                        !acceptRecovery(scope, sender.Address, fingerprint)))) continue;
                    lock (devices)
                    {
                        PairingLanScope? binding = peerMode ? scope : null;
                        var key = (sender.Address, fingerprint, binding);
                        var device = new NearbyDevice(name, sender.Address, fingerprint, capability ? accepts : null, binding);
                        if (devices.TryGetValue(key, out var previous))
                        {
                            if (capability && previous.AcceptsIncomingPairing is null) devices[key] = device;
                        }
                        else if (devices.Count < MaxResults) devices.Add(key, device);
                    }
                }
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
            catch (SocketException) { /* Another adapter or manual entry may still work. */ }
        }
    }

    internal static Task<TcpClient> ConnectAsync(string hostOrAddress, CancellationToken ct) =>
        ConnectAsync(hostOrAddress, PairingLanScope.Current, TcpPort, ConnectTimeout, ct, PairingMode.Lan);

    internal static Task<TcpClient> ConnectAsync(string hostOrAddress, PairingMode mode, int port,
        PairingEndpoint? selected, CancellationToken ct) => ConnectAsync(hostOrAddress, () =>
        {
            var current = PairingNetwork.Current(mode);
            if (selected is not null)
            {
                if (!current.Any(e => PairingNetwork.SameEndpoint(e, selected)))
                    throw new PairingEndpointException("The selected adapter or address is no longer available.");
                return new[] { selected.Scope };
            }
            if (mode != PairingMode.Lan) throw new PairingEndpointException("Select the local Tailscale adapter first.");
            return current.Select(e => e.Scope).ToArray();
        }, port, ConnectTimeout, ct, mode);

    internal static Task<TcpClient> ConnectAsync(string hostOrAddress, Func<IReadOnlyList<PairingLanScope>> scopes,
        int port, TimeSpan timeout, CancellationToken ct, PairingMode mode,
        Func<PairingLanScope, bool>? beforeConnect = null) => ConnectAsync(hostOrAddress, scopes,
        static (host, token) => Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, token), port, timeout, ct, mode, beforeConnect);

    internal static async Task<TcpClient> ConnectAsync(string hostOrAddress, Func<IReadOnlyList<PairingLanScope>> scopes,
        Func<string, CancellationToken, Task<IPAddress[]>> resolve, int port, TimeSpan timeout, CancellationToken ct,
        PairingMode mode = PairingMode.Lan, Func<PairingLanScope, bool>? beforeConnect = null)
    {
        ct.ThrowIfCancellationRequested();
        var (host, literal, actualPort) = ParseManualAddress(hostOrAddress, port, mode);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        try
        {
            var candidates = literal is not null ? [literal] : mode == PairingMode.Lan
                ? await resolve(host, deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false)
                : throw new PairingEndpointException(TailscaleAddressRequired);
            deadline.Token.ThrowIfCancellationRequested();
            var local = scopes();
            var eligible = candidates.Distinct().Select(address => (Address: address, Scope: mode == PairingMode.Lan
                    ? FindScope(address, local) : local.Count == 1 && PairingNetwork.IsTailscaleDevice(local[0].Address) &&
                        PairingNetwork.IsTailscaleDevice(address) && !address.Equals(local[0].Address) ? local[0] : (PairingLanScope?)null))
                .Where(pair => pair.Scope.HasValue).Take(MaxConnectAttempts).ToArray();
            deadline.Token.ThrowIfCancellationRequested();
            if (eligible.Length == 0)
                throw new NoScopedPairingRouteException(mode == PairingMode.Tailscale
                    ? "Enter a different Tailscale device IPv4 address and check the selected adapter."
                    : "Enter an IPv4 address or hostname on the selected local subnet.");

            Exception? lastFailure = null;
            foreach (var (address, scope) in eligible)
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                attempt.CancelAfter(AttemptTimeout);
                var client = new TcpClient(AddressFamily.InterNetwork);
                bool handedOff = false;
                try
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    BindOutgoing(client.Client, scope!.Value, mode);
                    if (beforeConnect is not null && !beforeConnect(scope.Value)) continue;
                    deadline.Token.ThrowIfCancellationRequested();
                    await client.ConnectAsync(address, actualPort, attempt.Token).ConfigureAwait(false);
                    deadline.Token.ThrowIfCancellationRequested();
                    handedOff = true;
                    return client;
                }
                catch (OperationCanceledException) when (!deadline.IsCancellationRequested && attempt.IsCancellationRequested)
                {
                    lastFailure = new TimeoutException("The local pairing endpoint did not respond.");
                }
                catch (SocketException error) when (!deadline.IsCancellationRequested) { lastFailure = error; }
                finally { if (!handedOff) client.Dispose(); }
            }
            deadline.Token.ThrowIfCancellationRequested();
            throw lastFailure ?? new NoScopedPairingRouteException("The selected network path is no longer available.");
        }
        catch (Exception error) when (deadline.IsCancellationRequested && error is OperationCanceledException or SocketException)
        {
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException("The local pairing connection timed out.", error);
        }
    }

    internal static int ParsePort(string text) =>
        text.Length is >= 1 and <= 5 && text.All(char.IsAsciiDigit) && int.TryParse(text, out int port) && port is >= 1 and <= 65535
            ? port : throw new ArgumentException("Enter a TCP port from 1 to 65535.");

    internal static (string Host, IPAddress? Literal, int Port) ParseManualAddress(string hostOrAddress, int port,
        PairingMode mode = PairingMode.Lan)
    {
        ArgumentNullException.ThrowIfNull(hostOrAddress);
        if (!Enum.IsDefined(mode)) throw new PairingEndpointException("Choose LAN or Tailscale.");
        var host = hostOrAddress.Trim();
        const string scheme = "clover://";
        const string oldScheme = "storage://";
        if (host.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) host = host[scheme.Length..];
        else if (host.StartsWith(oldScheme, StringComparison.OrdinalIgnoreCase)) host = host[oldScheme.Length..];
        int separator = host.IndexOf(':');
        if (separator >= 0)
        {
            port = ParsePort(host[(separator + 1)..]);
            host = host[..separator];
        }
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        if (host.Length is >= 1 and <= 253)
        {
            if (IPAddress.TryParse(host, out var address) && address.AddressFamily == AddressFamily.InterNetwork &&
                host == address.ToString())
            {
                if (mode == PairingMode.Tailscale && !PairingNetwork.IsTailscaleDevice(address))
                    throw new PairingEndpointException(TailscaleAddressRequired);
                return (host, address, port);
            }
            // A Windows system lookup is not scoped to the selected Tailscale adapter.
            if (mode == PairingMode.Tailscale) throw new PairingEndpointException(TailscaleAddressRequired);
            var labels = (host.EndsWith('.') ? host[..^1] : host).Split('.');
            if (address is null && !host.All(c => char.IsAsciiDigit(c) || c == '.') &&
                labels.All(label => label.Length is >= 1 and <= 63 && char.IsAsciiLetterOrDigit(label[0]) &&
                    char.IsAsciiLetterOrDigit(label[^1]) && label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')))
                return (host, null, port);
        }
        if (mode == PairingMode.Tailscale) throw new PairingEndpointException(TailscaleAddressRequired);
        throw new ArgumentException("Enter a hostname or dotted IPv4 address, optionally with a port or clover:// prefix.");
    }

    private static PairingLanScope? FindScope(IPAddress address, IReadOnlyList<PairingLanScope> scopes)
    {
        PairingLanScope? best = null;
        foreach (var scope in scopes)
        {
            if (scope.Address.Equals(address)) return null;
            if (scope.ContainsHost(address) && (best is null || scope.PrefixLength > best.Value.PrefixLength)) best = scope;
        }
        return best;
    }

    private static Socket OpenUdp(PairingLanScope scope, bool broadcast, bool receivePackets = false, PairingMode mode = PairingMode.Lan)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            if (broadcast) socket.EnableBroadcast = true;
            if (broadcast || receivePackets)
                socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
            BindOutgoing(socket, scope, mode);
            return socket;
        }
        catch { socket.Dispose(); throw; }
    }

    private static void BindOutgoing(Socket socket, PairingLanScope scope, PairingMode mode = PairingMode.Lan)
    {
        if (mode == PairingMode.Lan) socket.Ttl = 1; // Do not send LAN traffic through a router.
        SetOutgoingInterface(socket, scope.InterfaceIndex);
        socket.Bind(new IPEndPoint(scope.Address, 0));
    }

    internal static void SetOutgoingInterface(Socket socket, int interfaceIndex)
    {
        if (OperatingSystem.IsWindows())
        {
            // Winsock IP_UNICAST_IF uses an interface index in network byte order.
            const int IpUnicastIf = 31;
            Span<byte> option = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(option, interfaceIndex);
            socket.SetRawSocketOption((int)SocketOptionLevel.IP, IpUnicastIf, option);
        }
    }

    private static async ValueTask<SocketReceiveMessageFromResult?> ReceiveAsync(Socket socket, byte[] packet,
        CancellationToken ct)
    {
        try
        {
            var received = await socket.ReceiveMessageFromAsync(packet, SocketFlags.None,
                new IPEndPoint(IPAddress.Any, 0), ct).ConfigureAwait(false);
            return (received.SocketFlags & SocketFlags.Truncated) == 0 ? received : null;
        }
        catch (SocketException error) when (!ct.IsCancellationRequested &&
            error.SocketErrorCode is SocketError.MessageSize or SocketError.ConnectionReset)
        {
            // Winsock can report oversized datagrams and asynchronous ICMP errors this way.
            return null;
        }
    }
}
