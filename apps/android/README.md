# Clover for Android

The Android build produces one native app, **Clover** (the Service application,
`com.everyonesoftware.clover.service`). The launcher, production signing identity,
protected pairing identity, direct-peer trust, and saved LAN routes are unchanged. Clover
no longer builds or exposes a Browser, repository engine or storage Binder API.
Updating Clover does not delete or migrate repository data already stored by an
older version. A separately installed legacy Browser is not uninstalled by Clover.

## Build and verify

Use JDK 21, Android platform and build-tools 36, and NDK `29.0.14206865`.
Gradle compiles the network JNI shim for `x86_64` and `arm64-v8a`. It provides
socket ingress binding, UDP ingress filtering and packet metadata; it does not
open files or a repository.

From the repository root:

```sh
bash apps/android/gradlew -p apps/android :service:testDebugUnitTest :service:lintDebug \
  :service:assembleDebug :service:assembleDebugAndroidTest --no-daemon --max-workers=2
node --test tests/android-release.test.mjs tests/android-updates.test.mjs tests/android-update-finalization.test.mjs
```

Before running device instrumentation, generate the test-only higher-version
Service fixture. This builds debug version code 2, copies it into instrumentation
assets, and restores the version-code-1 debug product. No production key is
required, and nothing is installed until the explicit device command:

```sh
bash apps/android/build-update-fixtures.sh
bash apps/android/validate-device.sh <task-owned-serial>
```

With isolated Gradle outputs, set `CLOVER_ANDROID_BUILD_ROOT` to the directory
containing the relocated `service` build directory and pass the same Gradle
options to the fixture helper. Set `CLOVER_ANDROID_DEVICE_LOG_DIR` for isolated
instrumentation logs. Use only an explicitly owned emulator or test device, with
no active VPN for the ordinary pairing suite. The wrapper installs two test APKs
(the debug Service and its instrumentation APK), and requires exact individual
passing statuses: installer **4**, updater Settings **1**, updater restart **5**, pairing UI and socket
fixtures **42**, empty mesh join UI **1**, paired LAN **2**, overview routes and health **11**,
background availability **1**, and background introduced pairing **2**, plus scoped
mDNS **1** on API 34 and later. It never approves an installation prompt. Native hardware and two-device
pairing still require separate device tests.

After installing those APKs on an explicitly owned, Wi-Fi-associated AVD, run
`node apps/android/validate-saved-ping.mjs <serial> <avd-name>` against the synthetic
host-loopback peer. It verifies the production scoped client, authenticated replies,
an unanswered timeout gap, and retirement on route or enrollment replacement.
An authenticated reply without completion stops the run without adding RTT or loss. This
does not establish physical LAN connectivity or cross-platform interoperability.

Run `node apps/android/validate-peer-ip-edit.mjs <serial> <avd-name>` on the
same owned emulator to verify the production IP editor against a synthetic
mutual-TLS peer on host loopback. It counts the exact TCP attempts and tests
authenticated add, replacement, removal, re-add, a wrong peer and cancellation.

## Release build

Use the committed-history count from `node scripts/release.mjs version` and the
exact source SHA. Release tasks fail closed without the established production
signing configuration and never fall back to the debug signer. See
[release signing configuration](../../docs/RELEASING.md#signing-configuration-and-remaining-activation).
Keep credentials out of Gradle properties, command-line arguments, source files
and logs.

```sh
bash apps/android/gradlew -p apps/android :service:assembleRelease \
  -PcloverCommitCount="$COMMIT_COUNT" -PcloverSourceCommit="$SOURCE_COMMIT" --no-daemon --max-workers=2
node scripts/package-android.mjs --version "$RELEASE_VERSION" --directory dist/android
node scripts/release.mjs manifest --platform android --directory dist/android
```

The public inventory contains `Clover-0.1.N.apk`, `Clover-android-SHA256SUMS`,
and `clover-android-release.json`. The product uses the clover glyph as its
standard, round and themed launcher icon and retains the same launcher component.

## Add a device

The **Clover** header uses the clover mark. Its gear opens the app’s **Settings**, which shows the installed version and offers **Refresh paired devices**.

**This Device** is the first row in **Devices**. It is a local inspector, not a
paired device. Open it to read Android’s current internal storage, processor,
memory, local link addresses, Wi-Fi capabilities and connection, sensors, and
system details. The snapshot refreshes when reopened. Unsupported or inaccessible
readings are not inferred from the illustration or device model. The inspector
does not send or save these readings and does not ask for additional permissions.

Select a paired device to request its current hardware details. On a phone its
overview opens as a separate page; on a wide screen it opens beside the list.
The **Routes to this device** card shows authenticated connection status and has a
refresh icon labeled **Retry routes**. The **Network** card keeps saved routes and
connection actions visible even if the request fails. From **Network**, open **Ping**
and select **Start** to measure up to ten authenticated Clover round trips over one
verified saved LAN path. Ping is not ICMP or a VPN check; it excludes connection and
TLS setup, and unanswered samples appear as gaps. **Stop**, closing the sheet,
switching devices, or hiding Clover ends the run. A hardware snapshot is not
live reachability; Clover fetches fresh details when a visible route recovers.

While Clover is running, any directly paired device can read
your model, OS, architecture, processor, memory, system storage totals and sensor
names. No peer needs to be selected on the serving device, and pairing still
does not grant access to files. Clover never sends these readings during pairing
or saves a remote snapshot. The requester uses its own saved, verified route and
a separate pinned TLS endpoint. Saved LAN hostnames are resolved only on eligible
Wi-Fi or Ethernet networks. The receiving
device does not need a saved route back, but it must authenticate the enrolled requester and
verify the live path. Android will not accept a request where it cannot enforce
the required interface binding. Pending replies are rechecked against the original
enrollment, live path and serving lifetime before publication.

Opening Clover starts background availability for paired connectivity, route recovery,
and hardware requests. The service checks directly paired routes over the same scoped,
pinned TLS listener, without fetching hardware. Checks target about sixty seconds when
idle and five seconds while the peer's details are visible. A confirmed loss triggers
short retries before slowing down; a local link change starts checks on the new scope.
A peer can return or change addresses without reopening Devices or pairing again.
Only freshly authenticated routes are saved. There are no Clover settings to turn
these off. Allow Clover notifications in Android Settings if you want alerts for
introduced devices requesting pairing. Already paired devices do not need notifications
to connect. Android can still stop the app, and a disconnected network or suspension can make Clover
unreachable. Reopen Clover after Android stops it; Clover does not start at boot.

To diagnose background TCP 48556 startup, capture `adb -s <serial> logcat -v threadtime -s CloverOverview:I`
while starting Clover or refreshing its background bindings. This tag is separate from Add Device diagnostics.
It reports the eligible binding count when checked, a skip reason or the scoped open result (including
numeric errno when available). An `ingress_scope` failure distinguishes `setsockopt`, `getsockopt`,
`readback_mismatch` and `invalid_input`. A mismatch reports the existing `ENODEV` result, not a syscall errno.
`ready` means startup succeeded, not that a peer can reach the phone.
The tag contains no addresses, interface or device names, credentials, exception text, or per-request activity.

Pairing requires Android 10 or later. Open **Clover** on Android and open Clover from the system tray on Windows.

Under a directly paired device’s **Network**, use **Add IP address** to enter one
on-link Wi-Fi or Ethernet IPv4 address. Clover verifies the paired identity over
TCP 48556 before saving it locally. Edit replaces an address only after the new
one verifies. Remove keeps the device paired and stops trying that address from
this phone; automatic discovery cannot restore it unless you verify and add it
again. **Automatic** and **Manual** identify where each saved address came from,
not whether the device is currently reachable.

On the same local network, open **Devices → Add device** on both devices (the **+** beside the Devices heading). Select the other device from the nearby list, then confirm the same six digits on both screens. Some Android kernels don’t let Clover open a safely scoped TCP listener. When Local Network discovery still works, start pairing from that phone; it cannot receive requests. Other Clover versions that understand this capability show the phone without a request button. At least one device must be able to receive requests on the local network, including when using QR. Pairing saves the two device identities without assigning a coordinator or granting file access. If both devices support automatic route setup, each then checks scoped LAN endpoints and saves only the routes it verified. Select the peer in **Devices** to see those saved endpoints. They are not live status indicators. Existing pairings are not backfilled.

An introduced device with a verified direct LAN connection has a **Pair** action next to its name. Open **Devices** to initiate. The receiver can keep **Devices** open or, if Android allows pairing alerts, tap the private Clover pairing request notification to review the pending code. Both people must still approve the same six digits. New-device pairing still requires **Add Device**. Introduced pairing uses the verified LAN address only; a failed attempt does not fall back to discovery or another pairing method. **Introduced by** identifies the saved peer on the shortest trusted introduction path, not a relay. After confirmed pairing the device appears as an ordinary paired device without the introduction label.

If nearby discovery is unavailable, choose **Show QR code** on one device and **Scan QR code** on the other, both from **Add device**. The code expires within two minutes and can be used only once. Clover uses only scoped Wi-Fi or Ethernet addresses from the invitation. Both devices still need to approve the same six digits. A failed or rejected QR attempt does not trigger any other enrollment method.

In **Add Device**, the **Local Network** info button shows eligible Wi-Fi/Ethernet IPv4 addresses, scoped pairing listeners, and separate UDP broadcast and mDNS activity. Android 14 and later can browse for `_clover-pair._udp.local.` on each eligible network. A resolved IPv4 address is only a hint: Clover requires an exact unicast nonce reply on UDP 48554 before showing the device, then checks its certificate over the existing pinned TCP pairing path. Android does not publish mDNS records: the available public NSD registration API cannot guarantee that only the bound IPv4 address is advertised. UDP broadcast and Manual discovery still work independently. A displayed interface address does not mean Clover opened a listener there. After 30 seconds of active search without a device to show, Clover says it is still searching; the three-minute session limit remains. Existing pairing trust and saved LAN connections still work.

If the other device doesn’t appear, enter its local IPv4 address under **Manual** and choose **Find device**. Leave the UDP port at **48554** unless the other device is actually listening for discovery on a different port. Keep **Add Device** open on both devices. Clover contacts only that address on the current Wi-Fi or Ethernet link. A matching discovery reply is required before attempting TCP 48553, and Clover does not attempt TCP when the peer says it can only initiate. Both devices still need to approve the same six digits. Manual doesn’t resolve hostnames or switch to another pairing method after a failure.

If Android denies the scanner access to the local network while a VPN is active and discovery cannot start, **Local Network search details** points to the VPN as a possible cause. Check the VPN’s local network settings. QR pairing also requires a reachable local network address. Clover does not bypass the VPN’s policy.

**Copy diagnostics** in Local Network search details copies a support report to the clipboard, even if discovery stopped or could not start. It includes the app version, Android API, eligible and listening binding counts, scoped discovery counters, and any recorded socket startup failure stages, exception classes, and numeric codes Android or the native shim provided. It distinguishes the VPN status at copy time from any status observed at the scanner’s network-bind failure. These readings do not identify the VPN or prove what blocked LAN traffic. The report excludes addresses, interface and device names, pairing secrets, and raw exception text. Clover does not upload the report.

For the opt-in socket fixture, install the debug Service and its test APK on a task-owned emulator with associated Wi-Fi, then run `node apps/android/validate-lan-capability.mjs <serial> <true|false>` from the repository root (the boolean is whether the image allows the production scoped TCP listener). The fixture requires the emulator’s `10.0.2.2` Wi-Fi path to reach the host loopback. It verifies directed v2/v4 UDP probes and that exactly one TCP connection is made, to the peer that advertises it can receive requests. It does not perform TLS approval or physical LAN testing.

To exercise the diagnostics copy with a real startup failure on a task-owned API-29 emulator with one eligible Wi-Fi interface, run the instrumentation method `com.everyonesoftware.clover.service.PairingActivityTest#localAddressesRemainVisibleWhenNearbyListenerCannotOpen` with `-e exerciseNativeDiagnosticFailure true`. The fixture reserves UDP 48554 so scoped discovery cannot open; the ordinary invocation uses a network-independent fixture instead.

### Saved connections to a previously paired PC

When both Services negotiate pairing v2, they can check routes after both devices save trust. Android saves only the addresses this phone verified; route failure does not undo pairing. Automatic LAN checks use a verified on-link Wi-Fi or Ethernet network, with no unbound retry. On TCP 48555, Android can advertise a temporary LAN endpoint with a known peer IPv4 address, an exact local IPv4 bind, and kernel ingress-interface binding with readback. A listener closes after Done or on abort. Android omits any endpoint it cannot scope and can still verify the PC’s advertised LAN route.

To let Windows contact the phone later, open **Connection tools** under the paired PC in Android Clover Service. Choose **Open LAN listener** and enter the PC’s local IPv4 address. **Listen for checks only** uses TCP 48555; enter the displayed phone endpoint in Windows **Add connection**. **Listen for route refresh** uses TCP 48553; enter the displayed phone endpoint in Windows **Refresh routes**. Keep the listener screen open. It is restricted to the paired coordinator and expires after up to 60 seconds, or closes on cancellation, path loss, or pairing removal. If the binding cannot be verified, it does not open. A check-only listener does not save a route on the phone.

To start refresh from the phone instead, open a temporary refresh listener for it in Windows Clover Service, then choose **Connection tools → Refresh routes** in Android and enter the displayed endpoint. Android and Windows can independently verify LAN routes advertised on TCP 48555. Android saves only locally verified routes after both peers exchange Done and keeps the previous route if the new one did not verify. Refresh does not pair again or change trust. To retire trust and all associated routes on the phone, choose **Remove pairing** and confirm; this does not change the PC or any files.

For the legacy trusted-connection protocol, open the temporary LAN trusted connections listener in Windows Clover Service. On Android, select **Connection tools → Add connection** under the paired PC, enter the displayed endpoint, and select **Save connection**. A successful mutual certificate and Clover network check saves or replaces the LAN address on this phone; no new pairing code is needed. Use **Add IP address** instead to explicitly restore a removed IP. Historical unsupported routes are not used.

**Test connections** checks the saved LAN route. A certificate or authenticated reply failure stops the check. The result reports whether the route passed this check; it is not an online indicator and does not enable transfers. See the [trusted connection contract](../../contracts/device-connections.md).

For the opt-in `TrustedConnectionDeviceTest` on a disposable enrolled installation, pass `-e expectedHost 'Fixture PC' -e trustedPhase save -e trustedLan 10.0.2.2:48889` to instrumentation with a matching synthetic coordinator listener. Force-stop Service between invocations to verify persistence: run phase `unavailable` with the LAN listener unreachable, `reject` with a wrong certificate or authenticated reply at the saved LAN endpoint, or `remove` to delete only the saved LAN route. These checks do not substitute for native Windows and physical Android on the same LAN.

## Automatically connected devices on the local network

Pair two people through **Devices → Add Device** and confirm the matching code
on both devices. Compatible devices in the same connected group of ordinary
pairings can appear in Devices automatically. Clover distinguishes a discovered
device from a direct local network connection that passed a mutual identity
check. Devices learned this way do not receive hardware overview, saved-route
management, or other direct-pair permissions.

Android exchanges signed pairing statements while Devices is in the foreground
or background availability is active, and only on a scoped Wi-Fi or Ethernet path. Android requires TLS 1.3
for these exchanges; if the platform cannot safely bind an inbound listener,
it may still make outgoing checks. Forgetting a pairing changes the local trust
graph; it does not remove the other device from someone else's pairings or
instantly revoke every remote path. Existing pairings, saved routes and the
retired roster files are preserved. See the
[paired-device transitivity contract](../../contracts/paired-device-transitivity.md).

`PairedLanTest` checks the shared signed vectors and durable state;
`PairedLanProtocolTest` exercises the production exchange over JVM loopback TLS.
The existing CI `LanMeshDeviceTest` selector checks that Add Device remains and
the separate network workflow is gone. Run `PairedLanDeviceTest` on an owned
emulator to check the learned row and the AndroidKeyStore TLS roles. Loopback
or emulator tests do not replace the physical three-device LAN gate.

## Application updates

In Clover **Settings**, check for a newer Android version, download the update,
allow Clover as an installation source if Android requires it, choose **Install
Clover update**, then **Continue installation** to open Android’s confirmation.
Clover never grants source permission or confirms an installation on your
behalf. The updater verifies the exact single-APK release inventory, file length,
SHA-256, package, Android version metadata and current signing identity before
handing a single standalone session to Android. Android verifies and installs
only after its own consent and policy checks. Cancellation and restart retain
ownership of any installer session until Android confirms cleanup.

**What’s new** loads changes between the installed and offered source commits.
Historical split release inventories can locate an installed source for notes;
only a current single-APK publication can be offered for installation. Older
versions that lack this updater can be updated by installing the production-signed
Clover APK over the existing Service. Do not uninstall or clear app data to
upgrade. Debug signing is separate from the production signing identity.
