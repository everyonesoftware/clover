# Clover for Windows

Clover is a self-contained .NET 10 / WinUI 3 tray app. Left-click the tray icon to open **Devices**, direct peer pairing and route checks, hardware overview, and Settings. Right-click for the context menu; it dismisses on Escape or when it loses focus. **Quit Clover** closes the window and ends active peer sessions. No LocalSystem service or Windows elevation is needed for routine use.

There is no Clover Browser, local repository engine, logical SDK, application-grant dialog, or file-operation IPC. Clover does not migrate or remove historical repository files, staging files, or grants. Existing pairing identities, saved routes, and peer trust remain in use.

## Pair devices

Open **Clover Service → Devices → +** on both devices. On the same LAN, select the other device and choose **Request pairing**. If automatic discovery cannot find an otherwise reachable peer, choose **Show QR code** on either device. Scan with Android's Clover scanner or choose **Scan QR image** in Windows Clover and select a current image of the code. Windows does not use a camera. Treat the image as private and delete it after use; Clover does not save or copy the code. The invitation expires within two minutes and can only be used once.

Confirm the same six-digit code on both devices. QR uses scoped LAN and does not bypass a network that isolates devices from each other. Clover does not change firewall rules. Pairing saves device identities without a coordinator, then verifies LAN routes independently on each device. It does not grant file access or enable replication.

**Local Network** searches with UDP broadcast and Windows DNS-SD (mDNS) on eligible LAN adapters. mDNS only supplies an address for an exact UDP probe; neither a DNS-SD record nor a UDP reply establishes trust. Search and device details list methods with observed replies. If automatic discovery gets no reply, use **Manual** to enter the other device's local IPv4 address while **Add Device** remains open there. **Find device** sends a discovery request to UDP port **48554** by default. A matching device can be selected for pairing; the UDP port does not change the TCP pairing port or bypass the code confirmation.

If a LAN device reports that it cannot receive pairing requests, its row says **Start pairing on this device** instead of offering **Request pairing**. Select this PC on that other device while **Add Device** remains open here. Older devices that do not report this capability remain selectable. The capability is only a discovery hint; it does not change the device identity check or the two confirmations.

## Check a saved connection after enrollment

Select a paired device in **Devices** to request a fresh hardware snapshot. The
same cards as **This Device** show the model, system storage, CPU, RAM, sensors
and system specs reported by the peer. The snapshot names the route it used;
**Network** shows the latest directional checks from this PC, not a
continuous connection. The tray checks saved LAN paths to directly paired peers
while it is running, even when Devices is closed. It checks a visible peer more
often, confirms transport loss before showing it, and backs off while a peer
is unavailable. The route row shows when the next retry is due. A verified
recovery refreshes the visible hardware details; routine health checks do not
read hardware. The square **Retry routes** button also works without a saved
route. Clover does not keep remote snapshots on disk.

For a directly paired device, **Network → +** adds a local IPv4 address even
when the current connection is unavailable. Enter just the address, without a
hostname or port. Clover verifies the exact on-link address against the existing
pairing before saving it. Use the row’s **Edit** or **Remove** button to replace
or stop using an address on this PC. If an edit fails, the old address stays
saved. Clover won’t automatically restore a removed or replaced address for
that pairing; use **+** to explicitly verify and re-add it. The device stays paired.

The pulse button beside **Retry routes** opens **Ping** underneath the LAN routes.
Choose **Start** for up to ten sequential round trips on one saved, verified LAN
path. Ping displays the exact LAN address and TCP port it uses. It measures the
authenticated Clover request/reply, not ICMP, TLS setup, or VPN latency. Unanswered
requests appear as gaps and do not affect best or average. If a peer replies but
the exchange times out before completion, the run stops without recording delay
or counting the reply as unanswered. Closing the panel, selecting another device
or hiding Devices stops the run.

Directly paired devices can request this PC’s read-only hardware overview as long
as Clover is running in the tray, including while Devices is closed, minimized, or
showing Settings. **Quit Clover** ends that availability. Trusted routes can still
be verified if hardware readings are unavailable. The snapshot omits IP
addresses, Wi-Fi details and volume paths, and does not grant file access. Requests use TCP **48556**;
only eligible LAN routes are used. Paired health uses the same endpoint, pins and
exact LAN scope, requires overview v2, and carries no hardware or route offers.
Earlier unsupported route records are ignored without removing existing pairings. New versions can exchange scoped endpoint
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

1. On the coordinator, open **Devices → Open trusted listener**. Select a LAN adapter/address and enter a TCP port (default **48553**), then choose **Open listener**. Use the displayed address and port on the already paired device. This listener does not advertise, show pairing codes or enroll devices. It expires after three minutes, and closes when you close it, close Devices or quit Clover.
2. On a joined Windows PC, open **Devices → Add connection**. Select the local LAN adapter and enter the coordinator’s address and port. **Verify and save** checks the existing pairing before replacing a saved route. **Remove route** only removes the selected local preference.
3. **Test connections** uses saved LAN routes. The reported route is a check result, not live status. Saved routes do not enable replication.

## Devices learned through pairing

Pair devices normally through **Add Device**, approving the matching code on both devices. Existing role-free pairings also participate. **Devices** automatically learns peers connected by a chain of mutual pairing statements. Learned rows are not direct pairings and do not grant hardware details, saved-route actions, or file access. Legacy coordinator pairings and retired mesh rosters do not grant this trust; existing data is not migrated or deleted.

A learned row can appear before Clover verifies a **direct LAN** connection. Clover continues checking authorized peers while running in the tray. Once the statements have propagated, the intermediate device need not be online for the two endpoints to verify each other. The Windows listener uses scoped TCP **48558** and stops when you quit. It makes no firewall changes and does not relay traffic. Verification is directional and not a promise that a device is still online.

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

Run `dotnet run --project apps/windows/Clover.Pairing.Protocol.Tests -c Release -- --manual-overview-ip`
for the authenticated IP editing fixture with disposable state and loopback
Schannel sockets. It does not contact real peers or verify physical LAN scope.

To run Devices activation and Quit ordering regressions in a scratch-only WinUI process (no installation, Explorer registration, or live peers), use a fresh `$scratch` directory:

```powershell
$fixture = (Resolve-Path apps/windows/Clover.Tray.Tests/native-quit-ordering.targets).Path
dotnet publish apps/windows/Clover.Service -c Release -r win-x64 -warnaserror --artifacts-path "$scratch/build" -o "$scratch/publish" "-p:CustomAfterMicrosoftCommonTargets=$fixture"
if ($LASTEXITCODE -ne 0) { throw 'Native Quit fixture publish failed' }
foreach ($entry in 'devices-dispatch','confirmed-quit','stop-request','session-end') {
    $stdout = "$scratch/$entry.stdout.log"
    $stderr = "$scratch/$entry.stderr.log"
    $fixtureArgs = @($entry, ('"' + "$scratch/$entry" + '"'))
    $process = Start-Process "$scratch/publish/Clover.Service.exe" -ArgumentList $fixtureArgs `
        -PassThru -RedirectStandardOutput $stdout -RedirectStandardError $stderr
    if (!$process.WaitForExit(30000)) { Stop-Process -Id $process.Id; throw "Native fixture timed out: $entry" }
    $output = Get-Content $stdout
    $output | Write-Output
    Get-Content $stderr | Write-Output
    $expected = if ($entry -eq 'devices-dispatch') {
        'PASS native Devices dispatcher activation, same-window restore, and close/reopen'
    } else {
        "PASS native $entry retired overview publication before pairing cleanup"
    }
    if ($process.ExitCode -ne 0 -or $output -cnotcontains $expected) { throw "Native fixture failed: $entry" }
}
```

Run `dotnet run --project apps/windows/Clover.Pairing.Protocol.Tests -c Release -- --paired-lan` for ordinary pairing, the shared CLP1 vectors, replay, and A→C and C→A without B. On Windows this uses disposable DPAPI identities and Schannel over loopback. It does not verify host firewall behavior or physical network paths.

Set `CLOVER_TEST_ISOLATED_RECOVERY_UDP=1` to use an ephemeral UDP responder port in the Windows protocol fixtures if an existing Clover process owns the fixed recovery port. With approval to test the host LAN, `CLOVER_TEST_LAN_QR_BIND=1` also enables the real adapter QR bind/cancel check. Neither fixture proves pairing with a physical peer.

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
