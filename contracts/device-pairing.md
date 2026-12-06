# Service-private device enrollment

Scope: Windows coordinator, Windows or Android 10+ joiner. This contract enrolls device trust only. It does not extend Browser IPC, share folders, synchronize catalog entries or transfer file contents. Android cannot host a network in this slice. Keep credentials and private keys within Clover Service.

## Entry paths

- **Windows → Windows, LAN**: the host chooses **Add device**. A joiner can select a nearby host or type its local endpoint. UDP discovery is a hint and is available only with the default TCP port 48553. Use the manual ALPN family.
- **Windows → Android, scan**: the host chooses **Add Android phone**. The phone scans in Clover Service. A QR-only offer is not advertised over UDP, and it never accepts the manual-pairing ALPN.
- **Windows → Android, manual LAN**: the host chooses **Add device**. The phone types the local endpoint. Use the manual ALPN family and the same comparison/approval screens. Unsuccessful QR parsing, authentication, or negotiation must not retry via the manual mode.
- **Windows → Windows or Android, Tailscale**: both sides explicitly select **Tailscale** for manual enrollment. The host listens on the selected Tailscale interface address, not all interfaces. The joiner enters the host's Tailscale IPv4 address. No LAN discovery, QR offer, or fallback to a LAN connection applies. Tailscale must already be connected and permit the joiner to reach the selected TCP port.

### Manual endpoints and network scope

- Manual entry accepts a hostname or canonical IPv4 address, with an optional port (`host:48553`), or a Clover endpoint URL (`clover://host:48553`). A port can also be supplied separately and must agree if given in both places. Use TCP 48553 if omitted; explicit ports are decimal 1–65535. An endpoint is not a website: no HTTP(S), user info, paths, query, or fragment. IPv6 and arbitrary public Internet endpoints are outside this slice.
- LAN requires a directly attached private or link-local IPv4 subnet on the selected connection. Tailscale requires a suitable local Tailscale connection and device IPv4 addresses in `100.64.0.0/10` excluding Tailscale's reserved services and ranges. An address in that block alone does not establish the route or authorize a device. Neither a hostname match, VPN reachability, nor a transport choice replaces the authenticated exchange and both user approvals.
- Windows checks the selected Tailscale adapter. Android checks the active VPN source and tunnel route, not the VPN app's identity. Both accept only eligible canonical IPv4 literals in Tailscale mode, including in `clover://` endpoint URLs. Both continue to accept `storage://` as a legacy alias. Neither platform calls the system resolver for Tailscale pairing or trusted connection checks. LAN hostname entry is unchanged.
- The manual endpoint and transport choice do not change framing or the ALPN family and do not add paths for catalog sync, file transfer, or application IPC.

### ALPN negotiation

The Clover rebrand leaves published QR, TLS ALPN and handshake transcript literals unchanged so the name change does not split the device protocol.

- Manual enrollment (including Windows nearby discovery): prefer `storage-pairing/2`, with `storage-pairing/1` as the legacy fallback.
- QR enrollment: prefer `storage-pairing-qr/2`, with `storage-pairing-qr/1` as the legacy fallback.
- Each side offers only the two versions for the selected entry path, in descending order. TLS negotiates the common version in that handshake; fallback does not mean a second connection, retry after a failed check, or switching between QR and manual. The discovery and QR payload versions, enrollment frames, proof and confirmation transcript are unchanged under v2. V1 ends at enrollment without automatic route setup.

## QR offer

The QR carries exactly the ASCII string `storage-pair-v1:<ipv4>:<fingerprint>:<network>:<expiry>:<secret>`:

| Field | Encoding |
| --- | --- |
| ipv4 | Canonical dotted decimal IPv4 on a supported directly attached private or link-local network; no port override |
| fingerprint | SHA-256 of the exact host leaf certificate's DER, 64 uppercase hexadecimal digits |
| network | Coordinator UUID, 32 lowercase hexadecimal digits, no hyphens |
| expiry | Expiry expressed in decimal Unix seconds; at most the short enrollment window |
| secret | 32 random bytes, 64 uppercase hexadecimal digits |

Only the QR ALPN family applies. Android verifies the candidate's certificate fingerprint during TLS, before sending the secret, and compares the coordinator UUID with HostHello. The host accepts at most one connection for the explicit offer. It closes the offer on cancellation, expiry, use or interrupted attempt. QR payloads and secrets must not be placed in logs, Binder outputs, saved instance state, screenshots used as evidence, or durable preferences. If the devices are on different networks or inbound pairing is blocked, a correct QR code does not provide reachability.

## Encrypted exchange

The authoritative manual wire implementation is `apps/windows/Clover.Service/Pairing/PairingProtocol.cs`. Both sides prove possession of their respective candidate device keys in encrypted TLS; the connection is not treated as a trusted peer at this point. The manual and QR versions share the same bounded framing: one-byte type, one-byte length, then the indicated number of bytes. HostHello includes the 16-byte big-endian UUID and a length-prefixed UTF-8 host name; JoinHello contains a length-prefixed UTF-8 joiner name. For QR only, the joiner then sends frame 11 with the 32-byte raw secret; the host validates it in constant time and rejects invalid or expired offers before entering the normal commitment exchange. In either mode, ordered certificate digests, names, network ID and fresh committed random values bind the identical six-digit confirmation code to this exchange. It is not an invitation or an authentication secret typed into a form.

Both service UIs identify the peer and require an explicit positive decision after the person compares the codes. A mismatch or cancellation before both decisions must not enroll either device. The devices save independently, with the host acknowledging its save before the joiner saves. A lost completion acknowledgment after one save can leave one-sided state; surface that as unconfirmed, not a successful completion or a guaranteed rollback. Compare both device lists before retrying the same pairing. Do not auto-replay an uncertain enrollment.

## After enrollment

Only v2 can start automatic route setup, after the joiner's `JoinSaved` acknowledgment. See [trusted connections](device-connections.md) for the separate check protocol and the v2 Ready/Done exchange. Completing Ready/Done with zero verified routes is not the same as an incomplete exchange. Neither result revokes trust or grants application access.

Android's automatic LAN probe uses a verified on-link Wi-Fi/Ethernet Network and source address; it omits a route it cannot verify. Its automatic inbound LAN listener is temporary and closes after the exchange or on abort. To let Windows check a phone later, explicitly open **Open LAN listener** for the already paired coordinator in Android Clover Service and enter that PC's LAN IPv4 address. The check-only listener exposes the phone's verified LAN IPv4 on TCP 48555 for up to 60 seconds while the screen stays open; it closes on cancellation, expiry, or loss of the path or enrollment. If Android cannot enforce the exact address and ingress interface binding, no listener is offered. This action is not enrollment and does not modify trust or save a route on the phone. Windows can add the displayed endpoint using a trusted check against the phone's existing enrolled identity.

## Acceptance

- Run old Windows/manual cases unchanged, plus valid and wrong/expired QR proof tests and Android pin/network mismatch tests. Check that v2 is preferred and that matching v1-only peers still enroll without Ready/Done. Verify no trust is saved merely on scanning or on one approval.
- Open the actual service screens. Exercise the QR path and manual fallback, deny camera permission, cancel/mismatch, and verify the paired-device record survives restart. Keep a C# loopback-host/Android emulator result distinct from an installed Windows host and physical-camera acceptance.
- With a Windows coordinator and a Windows or Android joiner on different physical networks, exercise Tailscale IPv4 with default and custom ports, disconnected VPN, denied reachability, and the wrong network selection. Verify both reject MagicDNS without a lookup. Check both device lists after restart; keep simulated network evidence distinct from installed two-device tailnet acceptance.
