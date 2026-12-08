# Windows pairing discovery transport tests

From `apps/windows`, with the pinned .NET SDK:

```sh
dotnet run --project Clover.Pairing.Discovery.Tests
```

The harness links the real service transport sources without starting the Service. It checks same-subnet address policy, strict packet decoding, real UDP query/reply (directed broadcast on Linux), correlation and deduplication, and manual address resolution/connection over real TCP. Socket tests inject loopback scopes and ephemeral ports; production never accepts loopback and always uses UDP 48554 and TCP 48553. No DNS server, firewall changes, repository, or other device is needed to run the tests.

On Windows with an eligible LAN interface, opt in to the real DNS-SD registration, browse, resolve, cancellation and deregistration smoke:

```powershell
$env:CLOVER_TEST_NATIVE_MDNS = '1'
dotnet run --project Clover.Pairing.Discovery.Tests
```

This uses one machine and a temporary `_clover-pair._udp.local.` registration. Two-device multicast delivery and Windows–Android interoperability are separate checks. In Add Device, manual discovery accepts only a dotted IPv4 literal and a UDP port; the mDNS and manual paths both require an exact-address nonce-correlated UDP reply before any candidate can be selected for pinned TLS. Legacy hostname-connect coverage does not describe the Add Device manual path.

The ordinary harness also covers Tailscale JSON with synthetic Windows, Android, expired and ambiguous records; exact-target and retirement behavior with fixture route predicates; and on Windows, the managed `WSASendMsg` path over loopback. The socket test requires the exact selected source address and original UDP port and rejects a wrong port, nonce, destination, and retired binding.

Set `CLOVER_TEST_TAILSCALE_SELF=1` to additionally verify a real signed installation and its running service with `status --json --peers=false`. This does not send discovery traffic to tailnet peers. Actual Wintun ingress/egress, peer reachability under ACLs and Windows Firewall, and two-PC native Add Device pairing require a separate live test.
