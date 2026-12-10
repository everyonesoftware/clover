# Clover for Windows

Clover is a self-contained .NET 10 / WinUI 3 tray app. Open **Clover** from the tray for **Devices**, direct peer pairing and route checks, hardware overview, and Settings. **Quit Clover** closes the window and ends active peer sessions. No LocalSystem service or Windows elevation is needed for routine use.

There is no Clover Browser, local repository engine, logical SDK, application-grant dialog, or file-operation IPC. Clover does not migrate or remove historical repository files, staging files, or grants. Existing pairing identities, saved routes, and peer trust remain in use.

## Pair devices

Open **Clover Service → Devices → +** on both devices. On the same LAN, select the other device and choose **Request pairing**. If nearby pairing cannot reach the other device (for example on isolated guest Wi-Fi), choose **Show QR code** on either device. Scan with Android's Clover scanner or choose **Scan QR image** in Windows Clover and select a current image of the code. Windows does not use a camera. Treat the image as private and delete it after use; Clover does not save or copy the code. The invitation expires within two minutes and can only be used once.

Confirm the same six-digit code on both devices. QR tries scoped LAN first, then a reachable Tailscale endpoint when LAN is unavailable before authentication. Both devices need an active, mutually reachable tailnet for that path. Clover does not change firewall rules. Pairing saves device identities without a coordinator, then verifies available routes independently from each device. It does not grant file access or enable replication.

**Local Network** searches with UDP broadcast and Windows DNS-SD (mDNS) on eligible LAN adapters. mDNS only supplies an address for an exact UDP probe; neither a DNS-SD record nor a UDP reply establishes trust. Search and device details list methods with observed replies. If automatic discovery gets no reply, use **Manual** to enter the other device's local IPv4 address while **Add Device** remains open there. **Find device** sends a discovery request to UDP port **48554** by default. A matching device can be selected for pairing; the UDP port does not change the TCP pairing port or bypass the code confirmation.

If a LAN device reports that it cannot receive pairing requests, its row says **Start pairing on this device** instead of offering **Request pairing**. Select this PC on that other device while **Add Device** remains open here. Older devices that do not report this capability remain selectable. The capability is only a discovery hint; it does not change the device identity check or the two confirmations.

**Tailscale** searches for other Windows Clover Services with **Add Device** open. Both PCs must be connected through Tailscale and permit Clover’s UDP **48554** and TCP **48553** on that path. Clover checks the installed Tailscale client and daemon, then probes only known Windows node IPv4 addresses with exact routes on the selected tunnel. No DNS, subnet sweep, firewall changes, or LAN fallback is used by the Tailscale card. A reply is only a hint: select the device and confirm the same six-digit code on both PCs. For Android, or if search is unavailable, use the existing QR workflow.

## Check a saved connection after enrollment

Select a paired device in **Devices** to request a fresh hardware snapshot. The
same cards as **This Device** show the model, system storage, CPU, RAM, sensors
and system specs reported by the peer. The snapshot names the route it used;
**Connection routes** shows directional checks from this PC, not live reachability.
An unavailable peer is different from an older peer that authenticated and said
sharing was off. Use **Retry routes** even if no route is saved. Clover does not
poll for snapshots or keep one on disk.

Directly paired devices can read this PC’s hardware overview while Devices is open,
not minimized and not showing Settings, even if no peer is selected. To allow
read-only hardware snapshots while Clover is only in the tray, enable **Settings →
Share hardware details in the background**. This is off by default. Trusted route
recovery still works without sharing any hardware details. The snapshot omits IP
addresses, Wi-Fi details and volume paths, and does not grant file access. Requests use TCP **48556**;
existing routes try LAN first and fall back to a saved Tailscale route only on
pre-authentication transport failure. New versions can exchange scoped endpoint
hints over overview v2 or find a paired peer on LAN through recovery UDP **48557**.
Every hint needs its own pinned overview check before Clover saves it. Those
checks do not enroll a device or prove that a temporary listener at TCP **48555**
is open. Windows only opens an
isolated listener on an exact eligible adapter address. Inbound requests must
come from a currently scoped source and match the current direct enrollment;
the receiver does not need a saved reverse route. Unavailable isolation or
changed adapter scope fails closed. The tray reconciles listeners after network changes.
Legacy scoped requests still require
their original network UUID and both enrolled certificates.

1. On the coordinator, open **Devices → Trusted listener**. Choose **Manual LAN**, **Tailscale**, or **LAN and Tailscale**, select one adapter/address per chosen transport and enter a shared TCP port (default **48553**), then choose **Open listener**. In dual mode neither listener stays open if either address fails to bind. Once the screen shows that the listeners are open, use the displayed addresses and port on the already paired device. This is separate from **Add device** and does not advertise nearby, show pairing codes or enroll devices. Both listeners expire together after three minutes, or close together when you close them, close Devices or stop Service.
2. On a joined Windows PC, open **Devices → Saved connections → Add connection**. Choose the same transport, then select the local adapter and enter the coordinator's address and port. **Verify and save** authenticates against the existing pairing and saves one endpoint per transport. Replacing an endpoint requires a successful check; **Remove route** only removes the selected local preference.
3. **Test connections** prefers LAN and tries a saved Tailscale route only after LAN transport unavailability or a timeout before the peer certificate is received. It stops on cancellation, invalid Tailscale input, identity/network mismatch, or an invalid authenticated reply. If a saved Tailscale route uses a hostname, remove it or verify and save the coordinator's Tailscale IPv4 address to replace it. The reported transport is a check result, not live status. Saved routes are local and do not enable replication.

## Devices learned through pairing

Pair devices normally through **Add Device**, approving the matching code on both devices. Existing role-free pairings also participate. **Devices** automatically learns peers connected by a chain of mutual pairing statements. Learned rows are not direct pairings and do not grant hardware details, saved-route actions, or file access. Legacy coordinator pairings and retired mesh rosters do not grant this trust; existing data is not migrated or deleted.

A learned row can appear before Clover verifies a **direct LAN** connection. Clover continues checking authorized peers while running in the tray. Once the statements have propagated, the intermediate device need not be online for the two endpoints to verify each other. The Windows listener uses scoped TCP **48558** and stops when you quit. It makes no firewall changes and does not use Tailscale or relay traffic. Verification is directional and not a promise that a device is still online.

An introduced device can request pairing while Devices is closed or minimized. Clover’s notification does not show the peer or its code. Click the live notification to open the matching-code confirmation; both people still have to approve. Expired notifications cannot reopen a session. If Windows notifications are unavailable, open Devices before retrying. New, unintroduced devices still require **Add Device**.

Forgetting a direct pairing removes that local pairing. A device may still be reachable via another trusted pairing path, and an offline peer can retain an older view until it syncs. There is no network-wide removal.

## Build and validate

On Windows, from the repository root:

```powershell
./apps/windows/build.ps1 -OutputDirectory <new-empty-directory>
./apps/windows/start-development.ps1 -Deployment <that-directory>
& <that-directory>/Clover.Service.exe --stop
node --test tests/windows-service-only.test.mjs tests/windows-release.test.mjs tests/windows-tray.test.mjs tests/windows-updates.test.mjs
```

Run each executable harness using `dotnet run --project apps/windows/<suite> -c Release`:

- `Clover.Tray.Tests`: lifecycle, exact-path stop signal, native tray structures and isolated registry tests.
- `Clover.Update.Tests`: production controller/backend, verified manifests and package bytes, updater notes and real Devices XAML. Optional `-- --live` does a read-only production inventory check without installing anything.
- `Clover.Pairing.Protocol.Tests`, `Clover.Pairing.Discovery.Tests`, `Clover.Pairing.State.Tests` and `Clover.Pairing.Window.Tests`: dedicated peer, native Windows and UI-controller harnesses.

To run the Quit ordering regression in a scratch-only WinUI process (no installation, Explorer registration, or live peers), use a fresh `$scratch` directory:

```powershell
$fixture = (Resolve-Path apps/windows/Clover.Tray.Tests/native-quit-ordering.targets).Path
dotnet publish apps/windows/Clover.Service -c Release -r win-x64 -warnaserror --artifacts-path "$scratch/build" -o "$scratch/publish" "-p:CustomAfterMicrosoftCommonTargets=$fixture"
if ($LASTEXITCODE -ne 0) { throw 'Native Quit fixture publish failed' }
foreach ($entry in 'confirmed-quit','stop-request','session-end') {
    & "$scratch/publish/Clover.Service.exe" $entry "$scratch/$entry" | Write-Output
    if ($LASTEXITCODE -ne 0) { throw "Native Quit fixture failed: $entry" }
}
```

Run `dotnet run --project apps/windows/Clover.Pairing.Protocol.Tests -c Release -- --paired-lan` for ordinary pairing, the shared CLP1 vectors, replay, and A→C and C→A without B. On Windows this uses disposable DPAPI identities and Schannel over loopback. It does not verify host firewall behavior or physical network paths.

The same test executable keeps the **retired mesh** probes for compatibility testing only. They are not compiled into the Service. Only pass disposable fixture keys. Set `CLOVER_MESH_PROBE_PASSWORD` to the fixture PKCS#12 password (unset for a passwordless fixture):

- `--mesh-probe identity <new-pfx>` creates a disposable PKCS#12 key and prints its pin.
- `--mesh-probe sign <admin-pfx> <32-hex-network-id> <revision> <members.tsv>` prints a signed roster as Base64. TSV rows are uppercase pin, display name, and IPv4 address; include the admin.
- `--mesh-probe serve <pfx> <roster-file>` listens once on an ephemeral loopback port and prints `READY <port> <pin>` then `DONE <revision>`.
- `--mesh-probe fetch <pfx> <roster-file> <target-pin> <port>` uses loopback and prints the authenticated reply as Base64. Both probe roles accept a raw `CLM1` packet, Base64, or invitation text; either may represent an admin or a member.
- `--mesh-probe serve-join <admin-pfx> <roster-file>` adds the paired join ALPN to the fixture listener. The fixture treats members of the signed test roster as pre-authorized; the native lifecycle tests exercise the actual durable pairing-generation check separately.
- `--mesh-probe fetch-join <member-pfx> <admin-pin> <signed-member-ipv4> <signed-admin-ipv4> <port>` sends the zero request and verifies both fixture addresses in the returned roster without an invitation.

`apps/windows/validate-linux.sh` exercises the portable harnesses and only compiles the Windows project. It does not verify native WinUI resources, Explorer behavior or live two-device pairing.

## Installer and updates

Install from the project’s GitHub Latest release. The unsigned Velopack installer launches `Clover.Service.exe` from `current`. Portable builds are not installed, do not register for startup and cannot update in-app. See [release automation](../../docs/RELEASING.md) for publication and [current download inventory](../../docs/CURRENT-DOWNLOADS.md).

The tray does not add new sign-in entries. Upgrade repairs previously enabled legacy Clover startup entries; uninstall removes only a matching Clover entry. The installation-scoped `--stop` command and Velopack hooks signal the same executable path before replacing or removing payloads. No hook touches the old repository, staging, or grant paths or deletes peer data.

The installed app checks for updates when Devices is opened. Settings shows the stamped app version, a manual check, verified offers and optional source-range notes. Download and restart are explicit, and neither a failed check nor a development build reports itself current. Package data is verified before restart. An in-place upgrade requires a disposable Windows account for acceptance; source, fixture, compile and native-scratch checks do not prove an installed upgrade.

The installer smoke requires an unlocked disposable account with no existing Clover installation, process or profile. It checks Explorer tray registration, injected callbacks, WinUI paint and Devices activation, startup fault recovery, graceful stop/relaunch, and uninstall while Clover is running. It verifies legacy repository and grant fixture bytes after uninstall. It does not prove physical input or live two-device pairing.
