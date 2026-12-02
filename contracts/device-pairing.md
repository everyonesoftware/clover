# Service-private device enrollment

Scope: Windows coordinator, Windows or Android 10+ joiner. This contract enrolls device trust only. It does not extend Browser IPC, share folders, synchronize catalog entries or transfer file contents. Android cannot host a network in this slice. Keep credentials and private keys within Storage Service.

## Entry paths

- **Windows → Windows, LAN**: the host chooses **Add device**. A joiner can select a nearby host or type its local endpoint. UDP discovery is a hint and is available only with the default TCP port 48553. Use the original `storage-pairing/1` TLS ALPN.
- **Windows → Android, scan**: the host chooses **Add Android phone**. The phone scans in Storage Service. A QR-only offer is not advertised over UDP, and it never accepts the manual-pairing ALPN.
- **Windows → Android, manual LAN**: the host chooses **Add device**. The phone types the local endpoint. Use the original manual ALPN and the same comparison/approval screens. Unsuccessful QR parsing, authentication, or negotiation must not retry via the manual mode.
- **Windows → Windows or Android, Tailscale**: both sides explicitly select **Tailscale** for manual enrollment. The host listens on the selected Tailscale interface address, not all interfaces. The joiner enters the host's Tailscale IPv4 address. No LAN discovery, QR offer, or fallback to a LAN connection applies. Tailscale must already be connected and permit the joiner to reach the selected TCP port.

### Manual endpoints and network scope

- Manual entry accepts a hostname or canonical IPv4 address, with an optional port (`host:48553`), or a Storage endpoint URL (`storage://host:48553`). A port can also be supplied separately and must agree if given in both places. Use TCP 48553 if omitted; explicit ports are decimal 1–65535. An endpoint is not a website: no HTTP(S), user info, paths, query, or fragment. IPv6 and arbitrary public Internet endpoints are outside this slice.
- LAN requires a directly attached private or link-local IPv4 subnet on the selected connection. Tailscale requires a suitable local Tailscale connection and device IPv4 addresses in `100.64.0.0/10` excluding Tailscale's reserved services and ranges. An address in that block alone does not establish the route or authorize a device. Neither a hostname match, VPN reachability, nor a transport choice replaces the authenticated exchange and both user approvals.
- Windows checks the selected Tailscale adapter. Android checks the active VPN source and tunnel route, not the VPN app's identity. Both accept only eligible canonical IPv4 literals in Tailscale mode, including in Storage endpoint URLs. Neither platform calls the system resolver for Tailscale pairing or trusted connection checks. LAN hostname entry is unchanged.
- The manual endpoint and transport choice do not change framing or ALPN and do not add paths for catalog sync, file transfer, or application IPC.

## QR offer

The QR carries exactly the ASCII string `storage-pair-v1:<ipv4>:<fingerprint>:<network>:<expiry>:<secret>`:

| Field | Encoding |
| --- | --- |
| ipv4 | Canonical dotted decimal IPv4 on a supported directly attached private or link-local network; no port override |
| fingerprint | SHA-256 of the exact host leaf certificate's DER, 64 uppercase hexadecimal digits |
| network | Coordinator UUID, 32 lowercase hexadecimal digits, no hyphens |
| expiry | Expiry expressed in decimal Unix seconds; at most the short enrollment window |
| secret | 32 random bytes, 64 uppercase hexadecimal digits |

Only `storage-pairing-qr/1` applies. Android verifies the enrolled candidate's certificate fingerprint during TLS, before sending the secret, and compares the coordinator UUID with HostHello. The host accepts at most one connection for the explicit offer. It closes the offer on cancellation, expiry, use or interrupted attempt. QR payloads and secrets must not be placed in logs, Binder outputs, saved instance state, screenshots used as evidence, or durable preferences. If the devices are on different networks or inbound pairing is blocked, a correct QR code does not provide reachability.

## Encrypted exchange

The authoritative manual wire implementation is `apps/windows/Storage.Service/Pairing/PairingProtocol.cs`. Both sides prove possession of their respective candidate device keys in encrypted TLS; the connection is not treated as a trusted peer at this point. The manual and QR versions share the same bounded framing: one-byte type, one-byte length, then the indicated number of bytes. HostHello includes the 16-byte big-endian UUID and a length-prefixed UTF-8 host name; JoinHello contains a length-prefixed UTF-8 joiner name. For QR only, the joiner then sends frame 11 with the 32-byte raw secret; the host validates it in constant time and rejects invalid or expired offers before entering the normal commitment exchange. In either mode, ordered certificate digests, names, network ID and fresh committed random values bind the identical six-digit confirmation code to this exchange. It is not an invitation or an authentication secret typed into a form.

Both service UIs identify the peer and require an explicit positive decision after the person compares the codes. A mismatch or cancellation before both decisions must not enroll either device. The devices save independently, with the host acknowledging its save before the joiner saves. A lost completion acknowledgment after one save can leave one-sided state; surface that as unconfirmed, not a successful completion or a guaranteed rollback. Compare both device lists before retrying the same pairing. Do not auto-replay an uncertain enrollment.

## Acceptance

- Run old Windows/manual cases unchanged, plus valid and wrong/expired QR proof tests and Android pin/network mismatch tests. Verify no trust is saved merely on scanning or on one approval.
- Open the actual service screens. Exercise the QR path and manual fallback, deny camera permission, cancel/mismatch, and verify the paired-device record survives restart. Keep a C# loopback-host/Android emulator result distinct from an installed Windows host and physical-camera acceptance.
- With a Windows coordinator and a Windows or Android joiner on different physical networks, exercise Tailscale IPv4 with default and custom ports, disconnected VPN, denied reachability, and the wrong network selection. Verify both reject MagicDNS without a lookup. Check both device lists after restart; keep simulated network evidence distinct from installed two-device tailnet acceptance.
