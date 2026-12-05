# Peer enrollment wire contract

Status: Windows and Android 10+ use this protocol for **Add Device** on LAN and store role-free trust separately from legacy enrollment. Both TLS roles are exercised across the production Kotlin and C# exchange implementations; physical Android–Windows LAN discovery and pairing remain a separate acceptance gate. Tailscale discovery and route verification for new peers are not implemented. Legacy enrollment and route protocols remain available separately; there is no automatic downgrade.

## LAN discovery

An open Add Device screen listens on eligible local IPv4 addresses on TCP 48553 and solicits or answers UDP discovery on port 48554. Peer discovery uses 119-byte `STPD` version 2 packets. Byte 5 is 1 for a query or 2 for a reply; the next 16 bytes are the query UUID in network byte order. The remaining query bytes are zero. Replies echo the UUID, then carry a one-byte name length and a 64-byte zero-padded UTF-8 name field, followed by the 32-byte receiver leaf digest. The sender address comes from the scoped UDP reply, not from its payload. Discovery packets do not authorize enrollment. For simultaneous requests between the same two peers, prefer the connection initiated by the lexicographically lower leaf fingerprint if both requests are already pending.

## Transport and identity

The initiator is the TLS client; the receiver is the TLS server. These roles last for one session. Use mutually authenticated TLS 1.2 or 1.3 with exactly the ALPN `storage-peer-pairing/1`; do not retry a failed attempt using a legacy ALPN. Disable TLS resumption and renegotiation. The Service must use its configured device identity. Reject missing or identical leaves. The initiator must match the receiver's exact SHA-256 leaf DER fingerprint to the selected discovery candidate before accepting any application messages or showing a code. Discovery is an unauthenticated hint, not a grant of trust. The receiver treats the initiator's leaf as a candidate until the comparison and approvals succeed.

## Frames

Each message is one byte type, one byte length, then exactly that many bytes. Types 1 and 2 are receiver and initiator hello, in that order. Their payloads contain one byte name length followed by 1–128 bytes of strict UTF-8. No network UUID is sent. Names must be nonblank, trimmed, and contain no Unicode controls, format characters, line separators or paragraph separators. The confirmation screen uses the TLS exchange name, not the discovery name.

Let `T` be SHA-256 of ASCII `storage-peer-pairing/1 transcript` plus one NUL byte, then the receiver and initiator leaf SHA-256 digests, then the receiver and initiator hello payloads. Each device contributes a fresh cryptographically random 32-byte nonce. Its commitment is SHA-256 of ASCII `storage-pairing/1 commitment` plus one NUL byte, one role byte (1 receiver, 2 initiator), `T`, and its nonce. Types 3 and 4 carry the receiver and initiator commitments in order; types 5 and 6 carry their nonce reveals in order. Verify the receiver commitment before sending the initiator reveal; verify the initiator commitment before showing the receiver prompt. Reject malformed, unexpected, or invalid frames without saving trust.

The code is computed from SHA-256 of ASCII `storage-pairing/1 code` plus one NUL byte, `T`, then the receiver and initiator nonces. Read the first eight digest bytes as unsigned big-endian, take modulo 1,000,000, and render six zero-padded decimal digits. Always show the code and require explicit approval on both devices.

## Decisions and persistence boundary

With no payload, type 7 is initiator approval, type 8 is receiver save acknowledgment, type 9 is initiator save acknowledgment, and type 10 is explicit rejection. The receiver can save only after local approval and type 7. The initiator sends type 7 only after local approval, then saves only after type 8. Each saves the other's name and leaf fingerprint, not an initiator/receiver role or network owner. No application data access is granted. Explicit rejection before both approvals must save nothing. Interruption during acknowledgment can leave one-sided state; never silently retry or claim confirmed mutual enrollment. Session management must bound concurrent prompts and retries and provide cancellation and deadlines. This wire version does not exchange routes.
