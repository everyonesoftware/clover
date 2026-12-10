using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace Clover.Service.Pairing;

internal sealed partial class PairedLanService
{
    // One slot for both roles, across all listeners and Devices generations.
    private bool introducedBusy;
    private const long VerifiedLifetimeMs = 30_000;

    public async Task<PairingPeer> PairIntroducedAsync(string pin,
        Func<PairingChallenge, CancellationToken, Task<bool>> confirm, CancellationToken ct)
    {
        using var operation = ClaimIntroduced(ct, out var active, requireHandlers: false);
        try
        {
            var token = operation.Token;
            if (!active.Verified.TryGetValue(pin, out var path)) throw LostPath();
            using var identity = openIdentity();
            var local = PairedLanCodec.Pin(identity);
            var binding = path.Endpoint;
            var address = path.Address;
            Validate();
            using var socket = await PairingDiscovery.ConnectAsync(address.ToString(), () => new[] { binding.Scope },
                static (_, _) => throw LostPath(), PairedLanTls.Port, TimeSpan.FromSeconds(2), token, PairingMode.Lan,
                _ => { Validate(); return true; }).ConfigureAwait(false);
            return await PairedLanTls.RequestIntroducedAsync(socket, identity, pin,
                () => RequireSocket(socket, binding, address, incoming: false, token),
                tls => ExchangeIntroducedAsync(tls, active, identity, pin, false,
                    () => RequireSocket(socket, binding, address, incoming: false, token), confirm, token, RequireVerified),
                token).ConfigureAwait(false);

            void Validate() => UseGraph(token, (_, graph) =>
            {
                RequireIntroduced(active, graph, local, pin, token);
                RequireVerified(graph);
                if (Resolve(address, Bindings()) != binding) throw LostPath();
                return true;
            });
            void RequireVerified(PairedLanStore.View graph)
            {
                if (!active.Verified.TryGetValue(pin, out var latest) || Environment.TickCount64 - latest.At >= VerifiedLifetimeMs ||
                    latest.Endpoint != binding || !latest.Address.Equals(address) ||
                    graph.Statements.GetValueOrDefault(pin)?.Addresses.Contains(address) != true) throw LostPath();
            }
        }
        finally { ReleaseIntroduced(); }
    }

    internal async Task ReceiveIntroducedAsync(SslStream tls, X509Certificate2 identity, string pin, Action requirePath,
        CancellationToken ct)
    {
        using var operation = ClaimIntroduced(ct, out var active, requireHandlers: true);
        var handlers = active.Handlers!;
        bool prompted = false;
        PairingPeer? peer = null;
        Exception? error = null;
        try
        {
            peer = await ExchangeIntroducedAsync(tls, active, identity, pin, true, requirePath, (challenge, token) =>
            {
                prompted = true;
                return handlers.Confirm(challenge, token);
            }, operation.Token).ConfigureAwait(false);
        }
        catch (Exception failure) when (Expected(failure)) { error = failure; throw; }
        finally
        {
            try { if (prompted) handlers.Settled(peer, error); }
            finally { ReleaseIntroduced(); }
        }
    }

    private CancellationTokenSource ClaimIntroduced(CancellationToken ct, out ForegroundChecks active, bool requireHandlers)
    {
        lock (foregroundGate)
        {
            ct.ThrowIfCancellationRequested();
            if (introducedBusy || foreground is not { } current || requireHandlers && current.Handlers is null)
                throw new AuthenticationException("Devices is not available for introduced pairing.");
            var operation = CancellationTokenSource.CreateLinkedTokenSource(ct, current.Life.Token);
            introducedBusy = true;
            active = current;
            return operation;
        }
    }

    private void ReleaseIntroduced()
    {
        lock (foregroundGate) introducedBusy = false;
    }

    private void RequireIntroduced(ForegroundChecks active, PairedLanStore.View graph, string local, string pin,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsCurrent(active) || graph.Local != local || !graph.Members.Contains(pin) || graph.Roots.Contains(pin) ||
            pairing.List().Any(peer => peer.Fingerprint == pin))
            throw new AuthenticationException("The introduced device is not currently authorized for pairing.");
    }

    private async Task<PairingPeer> ExchangeIntroducedAsync(SslStream tls, ForegroundChecks active, X509Certificate2 identity,
        string pin, bool receiver, Action requirePath, Func<PairingChallenge, CancellationToken, Task<bool>> confirm,
        CancellationToken ct, Action<PairedLanStore.View>? requireVerified = null)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
        session.CancelAfter(TimeSpan.FromSeconds(90));
        using var hello = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
        hello.CancelAfter(TimeSpan.FromSeconds(5));
        var token = session.Token;
        string local = PairedLanCodec.Pin(identity);
        Check();
        bool approvalStarted = false;
        try
        {
            return await PairingProtocol.ExchangeIntroducedPeerAsync(tls, identity, Environment.MachineName, pin, receiver,
                Confirm, Save, hello.Token, token, AfterSave).ConfigureAwait(false);
        }
        catch (OperationCanceledException failure) when (!ct.IsCancellationRequested &&
            (token.IsCancellationRequested || !approvalStarted && hello.IsCancellationRequested))
        {
            throw new TimeoutException("Introduced pairing expired.", failure);
        }

        void Require(PairedLanStore.View graph)
        {
            RequireIntroduced(active, graph, local, pin, token);
            requireVerified?.Invoke(graph);
            requirePath();
        }
        void Check() => UseGraph(token, (_, graph) => { Require(graph); return true; });
        async Task<bool> Confirm(PairingChallenge challenge, CancellationToken approval)
        {
            approvalStarted = true;
            hello.CancelAfter(Timeout.InfiniteTimeSpan);
            Check();
            if (!await confirm(challenge, approval).ConfigureAwait(false)) return false;
            approval.ThrowIfCancellationRequested();
            Check();
            return true;
        }
        void Save(PairingPeer peer)
        {
            try
            {
                // Retiring Devices or removing/merging a graph root cannot race the local save.
                lock (foregroundGate)
                    UseGraph(token, (_, graph) =>
                    {
                        Require(graph);
                        return pairing.SavePeerEnrollment(peer, identity, token, () => Require(graph));
                    });
            }
            catch (Exception failure) when (Expected(failure) && failure is not (IOException or OperationCanceledException))
            {
                // The regular initiator uncertainty boundary includes failed local writes after HostSaved.
                throw new IOException("The introduced pairing could not save trust.", failure);
            }
        }

        void AfterSave()
        {
            // We are now a direct pair. Recheck scope and foreground, not the old non-direct admission condition.
            token.ThrowIfCancellationRequested();
            if (!IsCurrent(active)) throw new OperationCanceledException("Devices closed during pairing.");
            try { requirePath(); }
            catch (Exception failure) when (Expected(failure) && failure is not (IOException or OperationCanceledException))
            {
                throw new IOException("The introduced pairing lost its scoped LAN path after saving.", failure);
            }
        }
    }
}
