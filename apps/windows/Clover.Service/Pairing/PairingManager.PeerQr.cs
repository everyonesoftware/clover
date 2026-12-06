using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ZXing.Common;

namespace Clover.Service.Pairing;

internal sealed partial class PairingManager
{
    internal Task ShowPeerQrAsync(Action<BitMatrix?> display,
        Func<PairingChallenge, CancellationToken, Task<bool>> confirm, CancellationToken ct) => RunAsync(async token =>
    {
        LastRouteSetup = null;
        using var identity = state.OpenIdentity(out var legacy);
        var known = legacy.Select(p => p.Fingerprint).Concat(state.ListPeerEnrollments().Select(p => p.Fingerprint))
            .ToHashSet(StringComparer.Ordinal);
        await PeerQrSession.ShowAsync(identity, Environment.MachineName, known, PairingNetwork.Current,
            endpoint => WindowsPairingIngress.IsIsolated(endpoint.Scope.InterfaceIndex) && Current(endpoint),
            WindowsPairingIngress.HasTailRoute, display, confirm, (peer, session) => state.SavePeerEnrollment(peer, identity, session),
            QrRoutes(identity), token).ConfigureAwait(false);
    }, ct);

    internal Task ScanPeerQrAsync(string text, Func<PairingChallenge, CancellationToken, Task<bool>> confirm,
        CancellationToken ct) => RunAsync(async token =>
    {
        LastRouteSetup = null;
        using var invitation = PeerQrInvitation.Parse(text, DateTimeOffset.UtcNow);
        using var identity = state.OpenIdentity(out var legacy);
        if (identity.GetCertHashString(HashAlgorithmName.SHA256) == invitation.Fingerprint ||
            legacy.Any(peer => peer.Fingerprint == invitation.Fingerprint) ||
            state.ListPeerEnrollments().Any(peer => peer.Fingerprint == invitation.Fingerprint))
            throw new PairingEndpointException("This QR code is for this device or an already paired device.");
        await PeerQrSession.ScanAsync(identity, Environment.MachineName, invitation,
            remote => PairingNetwork.Current(remote.Mode).Where(endpoint => AllowsTarget(endpoint, remote))
                .OrderByDescending(endpoint => endpoint.Scope.PrefixLength)
                .ThenByDescending(endpoint => WindowsPairingIngress.UsesBestIPv4Interface(endpoint.Scope.InterfaceIndex, remote.Address))
                .FirstOrDefault(),
            (local, remote) => Current(local) && AllowsTarget(local, remote),
            confirm, (peer, session) => state.SavePeerEnrollment(peer, identity, session), QrRoutes(identity), token)
            .ConfigureAwait(false);
    }, ct);

    private static bool Current(PairingEndpoint endpoint) => PairingNetwork.Current(endpoint.Mode)
        .Any(e => PairingNetwork.SameEndpoint(e, endpoint));

    private static bool AllowsTarget(PairingEndpoint local, PeerQrEndpoint remote) => !local.Scope.Address.Equals(remote.Address) &&
        (remote.Mode == PairingMode.Tailscale ? WindowsPairingIngress.HasTailRoute(local, remote.Address) :
            local.Scope.ContainsHost(remote.Address));

    private ScopedPeerRouteExchange QrRoutes(X509Certificate2 identity) => (socket, endpoint, stream, receiver, peer, generation,
        requireScope, session) => AutomaticRouteSetup.RunPeerAsync(((IPEndPoint)socket.Client.RemoteEndPoint!).Address,
            endpoint, stream, receiver, identity, peer, generation, state, PairingNetwork.Current, CurrentSelected,
            requireScope, session, WindowsPairingIngress.HasTailRoute, outcome => LastRouteSetup = outcome, qr: true);
}
