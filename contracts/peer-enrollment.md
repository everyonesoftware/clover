# Peer enrollment wire contract

Windows and Android 10+ use this protocol for **Add Device** on LAN and store role-free trust separately from legacy enrollment. Physical Android–Windows discovery and pairing remain a separate acceptance gate. Tailscale discovery before pairing is outside this contract. Legacy enrollment and route protocols remain available separately; there is no automatic downgrade to those protocols.

## LAN discovery

An open Add Device screen listens on eligible local IPv4 addresses on TCP 48553 and solicits or answers UDP discovery on port 48554. Peer discovery uses 119-byte `STPD` version 2 packets. Byte 5 is 1 for a query or 2 for a reply; the next 16 bytes are the query UUID in network byte order. The remaining query bytes are zero. Replies echo the UUID, then carry a one-byte name length and a 64-byte zero-padded UTF-8 name field, followed by the 32-byte receiver leaf digest. The sender address comes from the scoped UDP reply, not from its payload. Discovery packets do not authorize enrollment. For simultaneous requests between the same two peers, prefer the connection initiated by the lexicographically lower leaf fingerprint if both requests are already pending.

## Transport and identity

The initiator is the TLS client; the receiver is the TLS server. These roles last for one session. Use mutually authenticated TLS 1.2 or 1.3. Services that implement post-pairing route setup prefer `storage-peer-pairing/2` and also support `storage-peer-pairing/1` in the same ALPN negotiation. A v1 session never exchanges route frames. Do not reconnect with v1 or any legacy enrollment ALPN after a failure. Disable TLS resumption and renegotiation. The Service must use its configured device identity. Reject missing or identical leaves. The initiator must match the receiver's exact SHA-256 leaf DER fingerprint to the selected discovery candidate before accepting any application messages or showing a code. Discovery is an unauthenticated hint, not a grant of trust. The receiver treats the initiator's leaf as a candidate until the comparison and approvals succeed.

## Frames

Each message is one byte type, one byte length, then exactly that many bytes. Types 1 and 2 are receiver and initiator hello, in that order. Their payloads contain one byte name length followed by 1–128 bytes of strict UTF-8. No network UUID is sent. Names must be nonblank, trimmed, and contain no Unicode controls, format characters, line separators or paragraph separators. The confirmation screen uses the TLS exchange name, not the discovery name.

Let `T` be SHA-256 of ASCII `storage-peer-pairing/1 transcript` plus one NUL byte, then the receiver and initiator leaf SHA-256 digests, then the receiver and initiator hello payloads. Each device contributes a fresh cryptographically random 32-byte nonce. Its commitment is SHA-256 of ASCII `storage-pairing/1 commitment` plus one NUL byte, one role byte (1 receiver, 2 initiator), `T`, and its nonce. Types 3 and 4 carry the receiver and initiator commitments in order; types 5 and 6 carry their nonce reveals in order. Verify the receiver commitment before sending the initiator reveal; verify the initiator commitment before showing the receiver prompt. Reject malformed, unexpected, or invalid frames without saving trust.

The code is computed from SHA-256 of ASCII `storage-pairing/1 code` plus one NUL byte, `T`, then the receiver and initiator nonces. Read the first eight digest bytes as unsigned big-endian, take modulo 1,000,000, and render six zero-padded decimal digits. Always show the code and require explicit approval on both devices.

## Decisions and persistence boundary

With no payload, type 7 is initiator approval, type 8 is receiver save acknowledgment, type 9 is initiator save acknowledgment, and type 10 is explicit rejection. The receiver can save only after local approval and type 7. The initiator sends type 7 only after local approval, then saves only after type 8. Each saves the other's name and leaf fingerprint, not an initiator/receiver role or network owner. No application data access is granted. Explicit rejection before both approvals must save nothing. Interruption during acknowledgment can leave one-sided state; never silently retry or claim confirmed mutual enrollment. Session management must bound concurrent prompts and retries and provide cancellation and deadlines.

## Post-pairing routes (v2)

V2 does not change the hello, confirmation transcript label, or approval frames. After the initiator sends `JoinSaved` (type 9) and the receiver reads it, use the already authenticated enrollment stream for [role-free route setup](device-connections.md#role-free-post-pairing-routes). Failure or cancellation after confirmed trust is saved is a route outcome, not grounds to undo trust or ask for another code. Existing pairings are not backfilled by this extension.

## Multi-address QR invitation

The **Add Device** QR is an explicit, short-lived invitation to role-free enrollment, not evidence of reachability or trust. Hosts publish only endpoints whose exact-address, interface-scoped temporary pairing listener has successfully opened. IPv4 only: eligible on-link LAN addresses and eligible Tailscale tunnel addresses, not arbitrary public IPs or hostnames. A QR invitation can be Tailscale-only and does not require LAN discovery. This does not discover unpaired devices over Tailscale.

The QR contains ASCII `clover-peer-qr-v1:<pin>:<expiry>:<secret>:<endpoints>`:

- `pin`: SHA-256 of the receiver's exact leaf DER, as 64 uppercase hexadecimal characters.
- `expiry`: positive canonical decimal Unix seconds. The receiver issues an offer for at most 120 seconds; scanners reject expired offers or expiry more than 150 seconds in the future. The receiver enforces its own expiry regardless of the scanner's clock.
- `secret`: 32 cryptographically random bytes, as 64 uppercase hexadecimal characters.
- `endpoints`: one to eight unique comma-separated `L@<ipv4>@<port>` or `T@<ipv4>@<port>` records (for example, `L@192.168.1.10@48553,T@100.64.1.2@48553`). Require canonical dotted IPv4 and canonical decimal port 1–65535. Reject duplicates, invalid or wrong-mode addresses, and malformed invitations before opening sockets. Publishers put LAN first, sort addresses within each mode using ordinal address text, and reserve space for a usable Tailscale endpoint if one exists.

The scanner automatically tries scoped candidates, spending only a short initial budget on LAN if Tailscale is eligible. Only pre-pin transport unavailability permits another endpoint attempt. Authentication rejection (including a leaf mismatch), cancellation, or any failure after entering the authenticated enrollment exchange never causes another attempt. Use no unbound retry, DNS, background scanning, or fallback to another enrollment protocol. Listen only on advertised, scoped interfaces; recheck the accepted socket and current path before admitting TLS. Retire the invitation and listeners on success, cancel, expiry, or loss of scope. Never log or persist an invitation or its secret.

Use mutual TLS with the sole ALPN `storage-peer-qr/1` and the same TLS settings as nearby enrollment. The initiator pins the receiver before sending the proof. On the authenticated stream, the initiator sends frame type 11 with the 32 raw secret bytes. The receiver compares in constant time and atomically claims the valid offer once across all listeners; an invalid proof does not consume it. On valid proof the receiver returns empty frame type 12. Continue with the existing role-free enrollment frames (without a coordinator UUID), replacing the transcript label with ASCII `storage-peer-qr/1 transcript` and one NUL byte. The decision and save rules are unchanged: both devices must see and approve the matching six-digit code. The QR never grants access by itself.

After the final save acknowledgment, both QR peers write then read a fixed LAN hint (`0x4C` and four octets of an eligible local LAN IPv4 address, or four zero octets). Then use the normal v2 Tailscale Hint/Ready/Done exchange and fresh authenticated route checks. Use the actual local/remote enrollment addresses for its transport; the other transport may use the hints to establish exact peer scope. A hint does not authorize an address or relax ingress or egress checks. Save only verified routes from the local device. A route failure does not undo confirmed trust.
