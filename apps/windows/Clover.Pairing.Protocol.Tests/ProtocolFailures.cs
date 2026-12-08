using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Clover.Service.Pairing;

internal sealed class ProtocolFailures(X509Certificate2 hostIdentity, X509Certificate2 joinIdentity, Guid network,
    Func<CancellationToken, Task<(TcpClient Host, TcpClient Join)>> connect)
{
    public static async Task RunAsync(X509Certificate2 host, X509Certificate2 join, Guid network,
        Func<CancellationToken, Task<(TcpClient, TcpClient)>> connect)
    {
        var tests = new ProtocolFailures(host, join, network, connect);
        await tests.DeclineAsync(true);
        await tests.DeclineAsync(false);
        Console.WriteLine("PASS either peer can decline while the other prompt is pending; no trust saved");
        await tests.CancelAsync();
        Console.WriteLine("PASS cancellation interrupts both confirmations without trust");
        await tests.CancelStalledHandshakeAsync();
        Console.WriteLine("PASS cancellation interrupts a live stalled TLS handshake");
        await tests.RejectSelfAsync();
        Console.WriteLine("PASS identical device certificate rejected");
        await tests.RejectMissingCertificateAsync();
        Console.WriteLine("PASS TLS client without a certificate rejected");
        await tests.RejectMissingProtocolAsync();
        Console.WriteLine("PASS mutual TLS without pairing ALPN rejected before application frames");
        await tests.RejectFrameAsync([2, 255], "Unexpected pairing message", SslProtocols.Tls12);
        await tests.RejectFrameAsync([3, 2, 1, 65], "Unexpected pairing message");
        Console.WriteLine("PASS oversized frame rejected before body arrives; out-of-sequence frame rejected");
        await tests.RejectFrameAsync([2, 2, 1, 10], "Invalid pairing display name");
        await tests.RejectFrameAsync([2, 2, 1, 255], "Invalid pairing display name encoding");
        Console.WriteLine("PASS control characters and malformed UTF-8 rejected");
        await tests.RejectCommitmentAsync();
        Console.WriteLine("PASS wrong nonce commitment rejected before prompting");
        await tests.InterruptedSaveAsync();
        Console.WriteLine("PASS reciprocal save interruption reports local-only trust");
        await tests.MalformedInboundKeepsOfferOpenAsync();
        Console.WriteLine("PASS malformed inbound peer does not close Add Device or retain admission");
        await tests.CancelSessionAfterSaveAsync();
        Console.WriteLine("PASS cancelling Add Device after saving but before acknowledgment reports uncertainty");
        await tests.InitiatorEndpointLossAfterAckAsync(peerEnrollment: true);
        await tests.InitiatorEndpointLossAfterAckAsync(peerEnrollment: false);
        await tests.InitiatorEndpointLossAfterAckAsync(peerEnrollment: true, new CryptographicException("Protected identity unavailable."));
        Console.WriteLine("PASS peer initiator's endpoint loss at save reports uncertainty without changing legacy save errors");
    }

    private async Task DeclineAsync(bool hostDeclines)
    {
        using var clock = Deadline();
        var (host, join) = await connect(clock.Token);
        using var h = host;
        using var j = join;
        var hostPrompt = new Prompt();
        var joinPrompt = new Prompt();
        var hosting = Host(host, clock.Token, hostPrompt.Show);
        var joining = Join(join, clock.Token, joinPrompt.Show);
        await Task.WhenAll(hostPrompt.Shown.Task, joinPrompt.Shown.Task).WaitAsync(clock.Token);
        (hostDeclines ? hostPrompt : joinPrompt).Decision.SetResult(false);
        await RejectAsync<OperationCanceledException>(hosting, clock.Token, "declined");
        await RejectAsync<OperationCanceledException>(joining, clock.Token, "declined");
        Check((hostDeclines ? joinPrompt : hostPrompt).Token.IsCancellationRequested, "Waiting peer prompt was not cancelled");
    }

    private async Task CancelAsync()
    {
        using var clock = Deadline();
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(clock.Token);
        var (host, join) = await connect(clock.Token);
        using var h = host;
        using var j = join;
        var hostPrompt = new Prompt();
        var joinPrompt = new Prompt();
        var hosting = Host(host, operation.Token, hostPrompt.Show);
        var joining = Join(join, operation.Token, joinPrompt.Show);
        await Task.WhenAll(hostPrompt.Shown.Task, joinPrompt.Shown.Task).WaitAsync(clock.Token);
        operation.Cancel();
        await RejectAsync<OperationCanceledException>(hosting, clock.Token);
        await RejectAsync<OperationCanceledException>(joining, clock.Token);
        Check(hostPrompt.Token.IsCancellationRequested && joinPrompt.Token.IsCancellationRequested, "Confirmation wait leaked");
    }

    private async Task RejectSelfAsync()
    {
        using var clock = Deadline();
        var (host, join) = await connect(clock.Token);
        using var h = host;
        using var j = join;
        var hosting = Host(host, clock.Token);
        var joining = PairingProtocol.JoinAsync(join, hostIdentity, "Another name", UnexpectedPrompt, UnexpectedSave, clock.Token);
        await RejectAsync<AuthenticationException>(hosting, clock.Token, "itself");
        await RejectAsync<AuthenticationException>(joining, clock.Token, "itself");
    }

    private async Task CancelStalledHandshakeAsync()
    {
        using var clock = Deadline();
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(clock.Token);
        var (host, join) = await connect(clock.Token);
        using var h = host;
        using var j = join;
        var joining = Join(join, operation.Token, UnexpectedPrompt);
        // Read a real TLS record before cancelling, not just the initial token check.
        var tlsHeader = new byte[5];
        await host.GetStream().ReadExactlyAsync(tlsHeader, clock.Token);
        Check(tlsHeader[0] == 22 && tlsHeader[1] == 3, "Expected a TLS handshake record");
        operation.Cancel();
        await RejectAsync<OperationCanceledException>(joining, clock.Token);
    }

    private async Task RejectMissingCertificateAsync()
    {
        using var clock = Deadline();
        var (host, join) = await connect(clock.Token);
        using var h = host;
        using var j = join;
        using var tls = new SslStream(join.GetStream());
        var hosting = Host(host, clock.Token);
        try { await tls.AuthenticateAsClientAsync(ClientOptions(null), clock.Token); }
        catch (Exception ex) when (ex is AuthenticationException or IOException)
        { /* Provider may reject the client side as well. */ }
        await RejectAsync<AuthenticationException>(hosting, clock.Token);
    }

    private async Task RejectFrameAsync(byte[] malformed, string message,
        SslProtocols versions = SslProtocols.Tls12 | SslProtocols.Tls13)
    {
        using var clock = Deadline();
        var (host, join) = await connect(clock.Token);
        using var h = host;
        using var j = join;
        using var tls = new SslStream(join.GetStream());
        var hosting = Host(host, clock.Token);
        var options = ClientOptions(joinIdentity);
        options.EnabledSslProtocols = versions;
        await tls.AuthenticateAsClientAsync(options, clock.Token);
        Check(tls.IsEncrypted && tls.IsMutuallyAuthenticated, "Malformed frame test requires real mutual TLS");
        await ReadFrameAsync(tls, 1, clock.Token);
        await tls.WriteAsync(malformed, clock.Token);
        await RejectAsync<InvalidDataException>(hosting, clock.Token, message);
    }

    private async Task RejectMissingProtocolAsync()
    {
        using var clock = Deadline();
        var (host, join) = await connect(clock.Token);
        using var h = host;
        using var j = join;
        using var tls = new SslStream(join.GetStream());
        var hosting = Host(host, clock.Token);
        var options = ClientOptions(joinIdentity);
        options.ApplicationProtocols = null;
        try
        {
            await tls.AuthenticateAsClientAsync(options, clock.Token);
            Check(tls.IsEncrypted && tls.IsMutuallyAuthenticated, "Peer had to present a valid TLS client certificate");
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException)
        { /* A provider may reject missing ALPN during TLS rather than after the handshake. */ }
        await RejectAsync<AuthenticationException>(hosting, clock.Token);
    }

    private async Task RejectCommitmentAsync()
    {
        using var clock = Deadline();
        var (host, join) = await connect(clock.Token);
        using var h = host;
        using var j = join;
        using var tls = new SslStream(join.GetStream());
        var hosting = Host(host, clock.Token);
        await tls.AuthenticateAsClientAsync(ClientOptions(joinIdentity), clock.Token);
        await ReadFrameAsync(tls, 1, clock.Token);
        await tls.WriteAsync(new byte[] { 2, 2, 1, 65 }, clock.Token);
        await ReadFrameAsync(tls, 3, clock.Token);
        var commit = new byte[34];
        commit[0] = 4;
        commit[1] = 32;
        await tls.WriteAsync(commit, clock.Token);
        await ReadFrameAsync(tls, 5, clock.Token);
        var reveal = new byte[34];
        reveal[0] = 6;
        reveal[1] = 32;
        await tls.WriteAsync(reveal, clock.Token);
        await RejectAsync<AuthenticationException>(hosting, clock.Token, "commitment");
    }

    private async Task InterruptedSaveAsync()
    {
        using var clock = Deadline();
        var (host, join) = await connect(clock.Token);
        using var h = host;
        using var j = join;
        PairedDevice? local = null;
        var hosting = Host(host, clock.Token, Accept, peer => local = peer);
        var joining = Join(join, clock.Token, Accept, _ => throw new IOException("Test store unavailable"));
        await RejectAsync<PairingUncertainException>(joining, clock.Token, "host saved trust");
        join.Dispose();
        await RejectAsync<PairingUncertainException>(hosting, clock.Token, "Local trust was saved");
        Check(local is not null, "Host must have completed its own write before reporting partial trust");
    }

    private async Task MalformedInboundKeepsOfferOpenAsync()
    {
        using var clock = Deadline();
        var (endpoint, port) = SessionAddress();
        int prompts = 0;
        PairingPeer? saved = null;
        var session = RunReceiver(endpoint, port, (_, _) => { prompts++; return Task.FromResult(true); },
            peer => saved = peer, clock.Token);

        using (var invalid = await ConnectToSessionAsync(endpoint, port, clock.Token))
        using (var tls = new SslStream(invalid.GetStream()))
        {
            var options = ClientOptions(joinIdentity);
            options.ApplicationProtocols = [new("storage-peer-pairing/1")];
            await tls.AuthenticateAsClientAsync(options, clock.Token);
            Check(tls.IsEncrypted && tls.IsMutuallyAuthenticated, "Expected mutual TLS before testing frame rejection");
            await ReadFrameAsync(tls, 1, clock.Token);
            await tls.WriteAsync(new byte[] { 2, 2, 2, 65 }, clock.Token); // Invalid JoinHello name length.
            Check(await tls.ReadAsync(new byte[1], clock.Token) == 0, "Malformed request did not close its socket");
        }

        if (session.IsCompleted) await session;
        Check(prompts == 0 && saved is null, "Malformed inbound peer reached approval or saved trust");
        using var valid = await ConnectToSessionAsync(endpoint, port, clock.Token);
        await PairingProtocol.RequestPeerAsync(valid, joinIdentity, "Valid peer", Fingerprint(hostIdentity),
            Accept, _ => { }, clock.Token);
        await session.WaitAsync(clock.Token);
        Check(prompts == 1 && saved == new PairingPeer("Valid peer", Fingerprint(joinIdentity)),
            "The same Add Device offer must admit and save the next valid peer");
    }

    private async Task CancelSessionAfterSaveAsync()
    {
        using var clock = Deadline();
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(clock.Token);
        var (endpoint, port) = SessionAddress();
        PairingPeer? saved = null;
        var session = RunReceiver(endpoint, port, Accept, peer => saved = peer, operation.Token);
        var beforeFinalAck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var client = await ConnectToSessionAsync(endpoint, port, clock.Token);
        var requesting = PairingProtocol.RequestPeerAsync(client, joinIdentity, "Initiator", Fingerprint(hostIdentity),
            Accept, _ =>
            {
                // The receiver has acknowledged its save, but can't receive JoinSaved while this callback is held.
                beforeFinalAck.SetResult();
                release.Wait(clock.Token);
                throw new IOException("Fixture did not save");
            }, clock.Token);

        try
        {
            await beforeFinalAck.Task.WaitAsync(clock.Token);
            operation.Cancel();
            await RejectAsync<PairingUncertainException>(session, clock.Token, "Local trust was saved");
            Check(saved == new PairingPeer("Initiator", Fingerprint(joinIdentity)), "The receiver must have saved the initiator");
        }
        finally
        {
            release.Set();
            await RejectAsync<PairingUncertainException>(requesting, clock.Token, "could not save");
        }
        using var reopened = PairingDiscovery.ListenManual(endpoint, port);
    }

    private async Task InitiatorEndpointLossAfterAckAsync(bool peerEnrollment, Exception? failure = null)
    {
        using var clock = Deadline();
        var (host, join) = await connect(clock.Token);
        using var h = host;
        using var j = join;
        bool receiverSaved = false;
        var lost = failure ?? new PairingEndpointException("The selected adapter or address is no longer available.");
        void CheckIngress()
        {
            Check(receiverSaved, "Initiator save must only run after the receiver's save acknowledgment");
            throw lost;
        }

        var receiver = peerEnrollment
            ? PairingProtocol.ReceivePeerAsync(host, hostIdentity, "Receiver", Accept, _ => receiverSaved = true, clock.Token)
            : Host(host, clock.Token, Accept, _ => receiverSaved = true);
        var initiator = peerEnrollment
            ? PairingProtocol.RequestPeerAsync(join, joinIdentity, "Initiator", Fingerprint(hostIdentity), Accept, _ => CheckIngress(), clock.Token)
            : Join(join, clock.Token, Accept, _ => CheckIngress());

        try
        {
            var observed = peerEnrollment
                ? (await RejectAsync<PairingUncertainException>(initiator, clock.Token, "could not save")).InnerException
                : await RejectAsync<PairingEndpointException>(initiator, clock.Token);
            Check(ReferenceEquals(observed, lost), "Expected the original save-boundary endpoint error");
        }
        finally
        {
            join.Dispose();
            await RejectAsync<PairingUncertainException>(receiver, clock.Token, "Local trust was saved");
        }
    }

    private Task RunReceiver(PairingEndpoint endpoint, int port,
        Func<PairingChallenge, CancellationToken, Task<bool>> confirm, Action<PairingPeer> save, CancellationToken ct) =>
        PeerPairingSession.RunAsync(hostIdentity, "Receiver", new HashSet<string>(), [endpoint], _ => [endpoint],
            (_, _) => { }, async token => { await Task.Delay(Timeout.InfiniteTimeSpan, token); throw new InvalidOperationException(); },
            confirm, (peer, _) => { save(peer); return Guid.Empty; }, ct, port,
            advertise: (_, _, _, _, token) => Task.Delay(Timeout.InfiniteTimeSpan, token),
            scan: (_, _) => Task.FromResult<IReadOnlyList<NearbyDevice>>([]));

    private static (PairingEndpoint Endpoint, int Port) SessionAddress()
    {
        var iface = NetworkInterface.GetAllNetworkInterfaces().Single(n => n.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            .GetIPProperties().GetIPv4Properties().Index;
        PairingEndpoint endpoint = new(PairingMode.Lan, "receiver", "Receiver", new(IPAddress.Parse("127.0.0.21"), 24, iface));
        using var listener = new TcpListener(endpoint.Scope.Address, 0);
        listener.Start();
        return (endpoint, ((IPEndPoint)listener.LocalEndpoint).Port);
    }

    private static async Task<TcpClient> ConnectToSessionAsync(PairingEndpoint endpoint, int port, CancellationToken ct)
    {
        var client = new TcpClient(new IPEndPoint(IPAddress.Loopback, 0));
        try
        {
            await client.ConnectAsync(endpoint.Scope.Address, port, ct);
            return client;
        }
        catch { client.Dispose(); throw; }
    }

    private static string Fingerprint(X509Certificate2 identity) =>
        identity.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256);

    private Task Host(TcpClient client, CancellationToken ct,
        Func<PairingChallenge, CancellationToken, Task<bool>>? confirm = null, Action<PairedDevice>? save = null) =>
        PairingProtocol.HostAsync(client, hostIdentity, "Host machine", network, confirm ?? UnexpectedPrompt, save ?? UnexpectedSave, ct);

    private Task Join(TcpClient client, CancellationToken ct,
        Func<PairingChallenge, CancellationToken, Task<bool>> confirm, Action<PairedDevice>? save = null) =>
        PairingProtocol.JoinAsync(client, joinIdentity, "Join machine", confirm, save ?? UnexpectedSave, ct);

    private static SslClientAuthenticationOptions ClientOptions(X509Certificate2? identity) => new()
    {
        TargetHost = "storage-pairing",
        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
        ApplicationProtocols = [new SslApplicationProtocol("storage-pairing/1")],
        AllowTlsResume = false,
        CertificateChainPolicy = new X509ChainPolicy { DisableCertificateDownloads = true, RevocationMode = X509RevocationMode.NoCheck },
        ClientCertificates = identity is null ? null : [identity],
        LocalCertificateSelectionCallback = identity is null ? null : (_, _, _, _, _) => identity,
        RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null,
    };

    private static async Task ReadFrameAsync(SslStream stream, byte type, CancellationToken ct)
    {
        var header = new byte[2];
        await stream.ReadExactlyAsync(header, ct);
        Check(header[0] == type, "Unexpected response frame in test");
        await stream.ReadExactlyAsync(new byte[header[1]], ct);
    }

    private static async Task<T> RejectAsync<T>(Task task, CancellationToken deadline, string? message = null) where T : Exception
    {
        try { await task.WaitAsync(deadline); }
        catch (T ex) when (!deadline.IsCancellationRequested && (message is null || ex.Message.Contains(message, StringComparison.Ordinal)))
        {
            return ex;
        }
        throw new InvalidOperationException($"Expected pairing failure {typeof(T).Name}");
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }

    private static Task<bool> UnexpectedPrompt(PairingChallenge challenge, CancellationToken ct) =>
        throw new InvalidOperationException("Invalid peer must not reach user approval");

    private static void UnexpectedSave(PairedDevice peer) => throw new InvalidOperationException("Invalid pairing must not persist trust");
    private static Task<bool> Accept(PairingChallenge challenge, CancellationToken ct) => Task.FromResult(true);
    private static CancellationTokenSource Deadline() => new(TimeSpan.FromSeconds(10));

    private sealed class Prompt
    {
        public TaskCompletionSource Shown { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Decision { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken Token { get; private set; }

        public Task<bool> Show(PairingChallenge challenge, CancellationToken ct)
        {
            Token = ct;
            Shown.SetResult();
            return Decision.Task.WaitAsync(ct);
        }
    }
}
