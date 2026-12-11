# Background Clover availability

Background availability changes who owns existing scoped networking, not what a peer is trusted to do. Use the existing [introduced pairing](paired-device-transitivity.md), [overview](device-overview.md), and [route recovery](route-recovery.md) transports and wire formats. No cloud push, relay, new discovery of unpaired devices, new ports, or new standing enrollment offer.

## Lifetime and permissions

- The Windows tray process is the owner when running, including while the Devices window is minimized, closed, or on Settings. Quit retires its listeners and work. An existing window is a consumer, not a second listener owner. Do not require elevation, a new Windows system service, or firewall exceptions outside existing scoped endpoints.
- Android starts a non-exported connected-device foreground service when Clover opens on a supported version. It posts the required ongoing notification without a Clover Stop action. Do not silently restart at boot or after the OS/user stops the app; reopening Clover starts it again. Android notification access is needed to alert the user to a background pairing request, not to serve already paired devices. Neither platform promises reachability while the OS removes the network or suspends Clover.
- Background reachability and bounded route recovery retain current peer/graph authorization, binding and expiry checks. Hardware details are always available on request to directly paired peers while the serving lifetime is active; there is no Clover opt-out, and obsolete preferences are ignored. Preserve the existing inventory-unavailable result, framing and version negotiation. A locked device must not display a code or accept approval before the user opens Clover through the normal OS unlock path.
- Stopping, quitting, losing scope, or losing the relevant peer authorization retires in-flight work and prevents stale callbacks from publishing data or saving state. Recheck the current local identity, enrolled peer generation or graph membership, network scope, and permission at publication. Stopping Clover does not remove saved pairings or routes.

## Incoming introduced requests

1. Use the existing pinned mutual TLS and exact on-link scope, then validate the current graph and enrollment session before offering a local approval. An unknown or already-paired leaf must not generate an introduced-pairing notification. New-device enrollment still requires **Add Device**.
2. Hold at most one pending introduced-pairing attempt per device and bound repeat notification traffic from authenticated senders. The pending approval expires within the existing session deadline; do not automatically retry. Keep the state in memory and withdraw stale notifications. Do not put peer names, codes, pins, addresses, or invitation data in notifications or activation arguments. An opaque local activation handle is not an approval or a credential.
3. Tapping the local notification opens Clover and routes to the existing matching-code confirmation for that exact live session. Activation cannot approve, recreate, or retarget a session; stale activation must not attach to a newer attempt. Keep explicit confirmation on both devices. Preserve the existing uncertain-save outcome if an acknowledgement is lost after a save may have happened.

## Native acceptance

Use the [physical checklist](../docs/acceptance.md#background-availability-physical-acceptance-pending). Keep protocol fixtures, running native process checks, and real two-device acceptance distinct.
