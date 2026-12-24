using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace Clover.Service.Pairing;

internal sealed partial class WindowsDeviceOverview
{
    private readonly SemaphoreSlim ipEditor = new(1, 1);

    public Task<string?> ChangeIpAsync(PairedDevice peer, string? previous, string? address, CancellationToken cancellation) =>
        Task.Run<string?>(async () =>
        {
            if (address is null && previous is null) return "Select an IP address to remove.";
            var route = address is null ? null : PairingState.OverviewRoute(address);
            if (route is not null && !RecoveredRoutes.Valid(route))
                return "Enter a local IPv4 address, such as 192.168.1.24. Don’t include a hostname or port.";
            using var request = LinkRequest(cancellation, out _);
            var ct = request.Token;
            if (!ipEditor.Wait(0, ct)) return "Another IP address change is still in progress.";
            try
            {
                var (certificate, enrollment) = WithEnrollment(peer, (identity, active) =>
                {
                    ValidateTarget(listRoutes(peer).Routes);
                    return (new X509Certificate2(identity), active);
                });
                using var identity = certificate;
                Action? requireScope = null;
                if (route is not null)
                {
                    try
                    {
                        var result = await FetchRouteAsync(peer, enrollment, route, identity, ct,
                            requireStored: false, manual: true).ConfigureAwait(false);
                        if (result.Reply.Status == DeviceOverviewStatus.SharingOff)
                            return "This device doesn’t support verifying a new IP address.";
                        requireScope = result.RequireLiveScope;
                    }
                    catch (OverviewWrongPeerException) { return "This IP address belongs to a different device."; }
                    catch (ConnectionUnavailableException) { return "Couldn’t reach this device at that IP address on the local network."; }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    { return "The device didn’t finish verifying the IP address in time."; }
                    catch (Exception e) when (e is AuthenticationException or InvalidDataException)
                    { return "Couldn’t verify the paired device at that IP address."; }
                }

                WithEnrollment(peer, (persisted, active) =>
                {
                    if (active != enrollment) throw Rejected();
                    var saved = listRoutes(peer).Routes;
                    lock (gate)
                    {
                        RequirePublication();
                        state.ChangeOverviewIp(persisted, peer.Fingerprint, peer.NetworkId, active.Generation, saved,
                            previous, route, ct, RequirePublication);
                        if (previous is not null) routeEvidence.GetValueOrDefault(peer.Fingerprint)?.Remove((PairingMode.Lan, previous));
                        if (route is not null) SetObservation(peer, route, RouteEvidence.Verified);
                        if (healthChecks.TryGetValue(peer.Fingerprint, out var check) && check.Enrollment == active)
                        {
                            if (route is not null) MarkOutbound(check, peer.Fingerprint, route, path: null);
                            else if (check.Preferred?.Host == previous)
                            {
                                check.Preferred = null;
                                check.OutboundPath = null;
                                check.Due = RecoveryClock();
                            }
                            ArmHealth();
                        }
                    }
                    return true;
                });
                RoutesChanged?.Invoke(peer);
                return null;

                void RequirePublication()
                {
                    ct.ThrowIfCancellationRequested();
                    if (IsRetired) throw new OperationCanceledException(ct);
                    requireScope?.Invoke();
                }
            }
            catch (OverviewIpException e) { return e.Message; }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            { return "The network changed. Try again."; }
            catch (Exception e) when (Expected(e) && !ct.IsCancellationRequested)
            { return "Couldn’t change the saved IP address. The pairing and previous addresses are unchanged."; }
            finally { ipEditor.Release(); }

            void ValidateTarget(IReadOnlyList<ConnectionRoute> routes)
            {
                ct.ThrowIfCancellationRequested();
                if (previous is not null && (!RecoveredRoutes.Valid(PairingState.OverviewRoute(previous)) || !routes.Any(r => r.Host == previous)))
                    throw new OverviewIpException("This IP address is no longer saved.");
                if (route is not null && route.Host != previous && routes.Any(r => r.Host == route.Host))
                    throw new OverviewIpException("This IP address is already saved.");
            }
        }, cancellation);
}
