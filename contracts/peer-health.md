# Directly paired peer health

Clover measures **reachability from this device**, not whether a peer is globally online. The Windows tray and Android foreground service own health while running; a visible paired-device inspector raises the priority of its peer but does not own the background service. Only directly paired peers are eligible. Health evidence is ephemeral and never grants access, changes pairing, or substitutes for new-route verification.

## Authenticated health exchange

Reuse the [overview](device-overview.md) listener on TCP 48556 and the exact LAN scope, current enrolled TLS leaf pins, deadlines, and network/enrollment guards of [overview v2](route-recovery.md#overview-v2-wire). A health exchange requires ALPN `clover-device-overview/2`; do not fall back to an older health protocol or to fetching hardware for a periodic probe. The existing overview, pairing, and stored identities/routes are unchanged.

| Direction | Exact application bytes |
| --- | --- |
| Initiator → responder | `02` followed by the 16-byte overview enrollment scope (role-free: all zero; legacy: exact network UUID in network byte order) |
| Responder → initiator | `02`, after validating authorization and the live route |
| Initiator → responder | `03`, the receipt of the authenticated response |
| Responder → initiator | `04`, after accepting the receipt and revalidating the live route and enrollment |

Each connection carries one exchange. After reading the receipt, the responder rechecks scope and enrollment, may record the completed incoming exchange, writes the completion marker, and closes the TLS stream. The client requires `04` followed by EOF and rechecks scope and enrollment before recording outbound success. EOF alone is not completion. The responder does not require the client to half-close its TLS stream. A wrong marker, truncated exchange, response trailing bytes, rejected auth, loss of scope or retirement is not positive evidence. No hardware inventory or route offers are included. Unknown or revoked peers receive no positive response. Discovery datagrams are hints only.

## Evidence and scheduling

- Keep successful peer-initiated round trips distinct from local proof of initiating a new connection. A response sent without its receipt is not a completed incoming round trip. A fresh inbound receipt may defer an otherwise redundant idle probe only where its route maps unambiguously to the same live, independently verified saved LAN path. Do not defer after a local failure or route/scope change, for an explicit retry or demand, or beyond two idle intervals since the last direct outbound proof. Successful authenticated outbound overview or recovery exchanges on the same path can count in place of a redundant health check.
- Target one idle check per peer per 60 seconds and one check about every five seconds for a visible peer; stagger start times. Use a quick confirmation after a miss before declaring a previously good path unavailable. Retry confirmed failures on a roughly 1, 2, 5, 10-second schedule with small jitter; after a prolonged unattended outage allow a longer delay. An explicit retry, renewed scope, or verified replacement route can bypass the delay. Cadences are scheduling targets, not hard outage bounds.
- Bound concurrency, budgets and discovery. Coalesce repeated triggers and do not run overlapping liveness probes for the same peer. Treat the cancellation of a retired scope, peer or generation as retirement, not an offline event. Keep transport unavailability separate from authentication/protocol rejection and from an authenticated reply without hardware inventory. Do not rescan after every healthy check or replace persisted routes on the strength of evidence from another device.

## Presentation

Use the route row's status slot for **Connection lost.** and **Trying again in N seconds.**, **Checking connection…** while retrying, and **Verified** when working. Use an icon-only square refresh button accessible as **Retry routes**. Do not show a routine healthy countdown, announce every tick, or repeat the status in the top device panel. Do not display the route direction or saved-route disclaimer text in the visible panel. After a confirmed loss, show no stale hardware as current; a freshly verified path automatically triggers a fresh hardware read for the visible peer.

## Manual peer ping

- **Ping** is an on-demand diagnostic for a directly paired device. Reuse the authenticated health exchange on an eligible saved LAN route; do not dial arbitrary addresses, search for new routes, request inventory, or weaken authentication or scope. Keep measurements for different routes separate. This is a Clover application round trip, not ICMP or a VPN reachability test.
- Measure elapsed monotonic time from immediately before writing the health request to receiving its authenticated `02` response, excluding connection and TLS setup. Only report a measurement after the rest of the exchange completes (`03`, `04`, EOF) and the original scope and enrollment still authorize it. A measurement is not authorization to publish or persist a new route.
- One bounded run at a time for the selected peer, up to ten sequential samples. Stop on user cancellation, panel dismissal, selection change or window/activity retirement. Do not chart missing replies as delay; report them as gaps and exclude them from best/average. Report rejection or a retired route separately from unanswered samples. Show latest latency, best, average and percentage unanswered. Reset the measurements on a fresh run.
- Windows places the panel inside **Network**, beneath the route row. Android opens a native sheet from the peer’s **Network** card. The pulse icon starts the diagnostic; the existing route refresh remains a separate action. Show only paths Clover can actually test.

Third-party status reports, distributed retry ownership, VPN routing, WireGuard, relays and off-LAN recovery are separate work. Establish physical recovery and traffic baselines before using third-party observations to defer direct verification.
