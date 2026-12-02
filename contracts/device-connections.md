# Trusted device connections

A Storage device is paired once. A connection route belongs to the identity already established by enrollment, not to a second device record. This contract is for connection checks between a Windows coordinator and a previously enrolled Windows or Android joiner. It does not add catalog access, replication, Browser IPC, or a background transfer daemon.

## Setup and selection

- The Windows coordinator explicitly opens a temporary **Trusted listener**. It can bind one selected LAN address, one selected Tailscale address, or both on a shared TCP port. In dual mode both must bind before the listener is ready; both close on cancellation or expiry. Scope each socket to its selected address/interface as for manual enrollment. It must not accept enrollment. There is no change to LAN discovery, QR, or code confirmation for first-time enrollment.
- The joiner selects **Add connection** for the paired coordinator, chooses LAN or Tailscale, and enters its endpoint using the manual endpoint rules in [device pairing](device-pairing.md). Save the route only after an authenticated check succeeds. Do not change device trust, show a new pairing code, or enroll any other identity. Routes are local to the joiner and independently removable.
- For an automatic connection check, try saved LAN routes first, then saved Tailscale routes. Use a bounded timeout per attempt; this is preference and reachability, not a speed benchmark. Allow fallback after a transport is unavailable or an attempt times out before peer verification completes. Stop on cancellation, certificate/identity failure, wrong network, or invalid authenticated reply. Never treat such a failure as a prompt to re-pair, change pins, or silently downgrade. Report the successful route as a check result, not an ongoing online status.
- Bluetooth is a proposed last resort after IP routes, not an advertised or selectable transport until native implementations and physical-device verification exist. OS Bluetooth bonding and discovery are never substitutes for the Storage identity check.

## Wire check

1. Establish TLS 1.2 or later with ALPN `storage-connection/1`. Both sides authenticate the exact SHA-256 leaf certificate fingerprint against their existing Storage trust records and prove possession of their respective keys. The joiner pins the saved coordinator; the coordinator accepts only an enrolled, non-coordinator device in its own network. The connection check must not use the permissive certificate intake of enrollment.
2. The joiner sends exactly 17 bytes: operation `0x01` followed by the already trusted Storage network UUID as 16 bytes in network order (RFC UUID byte order, not the .NET little-endian GUID representation).
3. The coordinator replies with those same 17 bytes only if the authenticated device and network both match, then closes the connection. The joiner considers the route verified only after the exact reply. No other operations are defined. Keep reads, handshakes, listeners and concurrent attempts bounded; stop on user cancellation.

## Acceptance

Enroll once over LAN. Verify and save LAN and Tailscale routes to the same coordinator; confirm the paired-device list still shows one identity. Close and reopen Service, then verify saved route selection chooses LAN when both routes work and Tailscale when LAN is unreachable. Verify explicit removal, wrong-certificate and wrong-network failures, cancellation without saving a route, and denial of an unenrolled certificate. Use cross-runtime protocol tests as a separate gate from physical Windows/Android and real tailnet verification.
