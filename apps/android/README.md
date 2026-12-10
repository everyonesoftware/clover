# Clover for Android

The Android build produces one native app, **Clover** (the Service application,
`com.everyonesoftware.clover.service`). The launcher, production signing identity,
protected pairing identity and direct-peer trust and routes are unchanged. Clover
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
passing statuses: installer **4**, updater restart **5**, pairing UI and socket
fixtures **39**, empty mesh join UI **1**, and overview routes **7**, plus scoped mDNS **1** on API 34 and
later. It never approves an installation prompt. Native hardware and two-device
pairing still require separate device tests.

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
The **Network** card keeps that device’s saved routes and connection actions
visible even if the request fails. A hardware snapshot is not live reachability.
Use **Retry hardware details** after an unavailable or legacy sharing-off result.

While Clover Devices is in the foreground, any directly paired device can read
your model, OS, architecture, processor, memory, system storage totals and sensor
names. No peer needs to be selected on the serving device, and pairing still
does not grant access to files. Clover never sends these readings during pairing
or saves a remote snapshot. The requester uses its own saved, verified route and
a separate pinned TLS endpoint. Saved LAN hostnames are resolved only on eligible
Wi-Fi or Ethernet networks; Tailscale still requires an IPv4 literal. The receiving
device does not need a saved route back, but it must authenticate the enrolled requester and
verify the live path. Android will not accept a request where it cannot enforce
the required interface binding. Leaving Devices or pausing stops serving; pending
replies are rechecked against the original enrollment, live path and foreground
lifetime before publication. A bounded TLS write that already started may finish
before the foreground session retires.

Pairing requires Android 10 or later. Open **Clover** on Android and open Clover from the system tray on Windows.

On the same local network, open **Devices → Add device** on both devices (the **+** beside the Devices heading). Select the other device from the nearby list, then confirm the same six digits on both screens. Some Android kernels don’t let Clover open a safely scoped TCP listener. When Local Network discovery still works, start pairing from that phone; it cannot receive requests. Other Clover versions that understand this capability show the phone without a request button. If neither device can receive requests over LAN, try a QR invitation on an available transport. Pairing saves the two device identities without assigning a coordinator or granting file access. If both devices support automatic route setup, each then tries LAN and eligible Tailscale endpoints, and saves only the routes it verified from that device. Select the peer in **Devices** to see those saved endpoints. They are not live status indicators. The nearby list still discovers peers over LAN only; existing pairings are not backfilled.

If nearby discovery is unavailable, choose **Show QR code** on one device and **Scan QR code** on the other, both from **Add device**. The code expires within two minutes and can be used only once. Clover tries scoped Wi-Fi/Ethernet first, then an eligible active Tailscale route if it cannot reach the first endpoint before authentication. Both devices still need to approve the same six digits. A failed or rejected QR attempt does not trigger any other enrollment method.

In **Add Device**, the **Local Network** info button shows eligible Wi-Fi/Ethernet IPv4 addresses, scoped pairing listeners, and separate UDP broadcast and mDNS activity. Android 14 and later can browse for `_clover-pair._udp.local.` on each eligible network. A resolved IPv4 address is only a hint: Clover requires an exact unicast nonce reply on UDP 48554 before showing the device, then checks its certificate over the existing pinned TCP pairing path. Android does not publish mDNS records: the available public NSD registration API cannot guarantee that only the bound IPv4 address is advertised. UDP broadcast and Manual discovery still work independently. A displayed interface address does not mean Clover opened a listener there. After 30 seconds of active search without a device to show, Clover says it is still searching; the three-minute session limit remains. Android does not scan Tailscale. Existing legacy pairings and saved connections still work.

If the other device doesn’t appear, enter its local IPv4 address under **Manual** and choose **Find device**. Leave the UDP port at **48554** unless the other device is actually listening for discovery on a different port. Keep **Add Device** open on both devices. Clover contacts only that address on the current Wi-Fi or Ethernet link. A matching discovery reply is required before attempting TCP 48553, and Clover does not attempt TCP when the peer says it can only initiate. Both devices still need to approve the same six digits. Manual doesn’t resolve hostnames, use Tailscale, or switch to another pairing method after a failure.

If Android denies the scanner access to the local network while a VPN is active and discovery cannot start, **Local Network search details** points to the VPN as a possible cause. Check the VPN’s local network settings, or try scanning the other device’s QR invitation while leaving the VPN connected. Clover does not bypass the VPN’s policy.

**Copy diagnostics** in Local Network search details copies a support report to the clipboard, even if discovery stopped or could not start. It includes the app version, Android API, eligible and listening binding counts, scoped discovery counters, and any recorded socket startup failure stages, exception classes, and numeric codes Android or the native shim provided. It distinguishes the VPN status at copy time from any status observed at the scanner’s network-bind failure. These readings do not identify the VPN or prove what blocked LAN traffic. The report excludes addresses, interface and device names, pairing secrets, and raw exception text. Clover does not upload the report.

For the opt-in socket fixture, install the debug Service and its test APK on a task-owned emulator with associated Wi-Fi, then run `node apps/android/validate-lan-capability.mjs <serial> <true|false>` from the repository root (the boolean is whether the image allows the production scoped TCP listener). The fixture requires the emulator’s `10.0.2.2` Wi-Fi path to reach the host loopback. It verifies directed v2/v4 UDP probes and that exactly one TCP connection is made, to the peer that advertises it can receive requests. It does not perform TLS approval or physical LAN testing.

To exercise the diagnostics copy with a real startup failure on a task-owned API-29 emulator with one eligible Wi-Fi interface, run the instrumentation method `com.everyonesoftware.clover.service.PairingActivityTest#localAddressesRemainVisibleWhenNearbyListenerCannotOpen` with `-e exerciseNativeDiagnosticFailure true`. The fixture reserves UDP 48554 so scoped discovery cannot open; the ordinary invocation uses a network-independent fixture instead.

### Saved connections to a previously paired PC

When both Services negotiate pairing v2, they can check routes after both devices save trust. Android saves only the addresses this phone verified; route failure does not undo pairing. Automatic LAN checks use a verified on-link Wi-Fi or Ethernet network, with no unbound retry. On TCP 48555, Android can advertise a temporary LAN endpoint, a Tailscale endpoint, or both. Each endpoint requires a known peer IPv4 address, an exact local IPv4 bind, and kernel ingress-interface binding with readback. Tailscale additionally requires the phone’s active VPN, a single eligible tunnel IPv4 address, and an installed tunnel route to the peer. A listener closes after Done or on abort; VPN loss also closes its active check. Android omits any endpoint it cannot scope and can still verify the PC’s advertised routes. Physical-device ingress over Tailscale remains unverified.

To let Windows contact the phone later, open **Connection tools** under the paired PC in Android Clover Service. Choose **Open LAN listener** or **Open Tailscale listener** and enter the PC’s matching IPv4 address. **Listen for checks only** uses TCP 48555; enter the displayed phone endpoint in Windows **Add connection**. **Listen for route refresh** uses TCP 48553; enter the displayed phone endpoint in Windows **Refresh routes**. Keep the listener screen open. It is restricted to the paired coordinator and expires after up to 60 seconds, or closes on cancellation, path loss, or pairing removal. If the binding cannot be verified, it does not open. A check-only listener does not save a route on the phone.

To start refresh from the phone instead, open a temporary refresh listener for it in Windows Clover Service, then choose **Connection tools → Refresh routes** in Android and enter the displayed endpoint. Android and Windows can independently verify routes advertised on TCP 48555. Android saves only locally verified routes after both peers exchange Done and keeps previously saved routes for modes that did not verify. The Android receiver knows the peer address for the listener’s transport; before it has read the other device’s offers, it can only open a listener on another transport if it has a saved IPv4 address for that transport. Refresh does not pair again or change trust. To retire trust and all associated routes on the phone, choose **Remove pairing** and confirm; this does not change the PC or any files.

In Windows Clover Service, open the temporary trusted connections listener for the transport you want to check. On Android, select **Add connection** under the paired PC, choose **Local network (LAN)** or **Tailscale**, enter the displayed endpoint, and select **Save connection**. A successful mutual certificate and Clover network check saves or replaces that transport’s address on this phone; no new pairing code is needed. Cancel stops the save if publication has not started; once publication begins, Clover reports the actual save result. Removing a connection leaves the PC paired. Replace any older Tailscale hostname entry with the PC’s Tailscale IPv4 address; Clover does not attempt the older name.

**Test connections** checks saved LAN first and tries saved Tailscale only if LAN is unavailable before certificate verification. A certificate or authenticated reply failure stops the check. The result reports which route passed this check; it is not an online indicator and does not enable transfers. See the [trusted connection contract](../../contracts/device-connections.md).

For the opt-in `TrustedConnectionDeviceTest` on a disposable enrolled installation, pass `-e expectedHost 'Fixture PC' -e trustedPhase save -e trustedLan 10.0.2.2:48889` to instrumentation with a matching synthetic coordinator listener, optionally adding `-e trustedTailscale <Tailscale-IPv4-endpoint>` on a configured VPN. Force-stop Service between invocations to verify persistence: run phase `fallback` with LAN unreachable and Tailscale still listening, `reject` with a wrong certificate or authenticated reply at the saved LAN endpoint, or `remove` to delete only the saved LAN route. These checks do not substitute for native Windows and physical Android on a real tailnet.

## Join a LAN network

First pair with the Windows network administrator and ask them to add this
phone to their network. Open **Devices → LAN network → Join network**, select
the paired administrator and choose **Join network**. Both devices must be on
the same local network with a verified saved LAN route and Clover running on
Windows. The phone verifies the selected pairing, both LAN addresses and its
membership in the current signed roster before saving. Android does not create
networks or admit other members. Both devices need a Clover version that
supports paired join; Android requires TLS 1.3. Ordinary pairing and Tailscale
are unchanged.

The member list is not an online-device list. **Check connection** verifies a
direct outgoing path, separately from an observed incoming check. While Devices
is open, Clover syncs with the administrator and with members whose outgoing path
it has already verified in that session. Closing Devices or losing the link
clears verification evidence. On Android devices that cannot safely bind the
listener to the exact interface, outgoing checks can still work but incoming
checks are unavailable.

Use **Leave network** in the LAN network section of **Devices** and confirm to
clear this device's mesh state, including when the local roster cannot be read.
This leaves the device identity, direct pairings and saved connections intact.
It does not remove the device from the administrator's roster. To participate
again, explicitly select the paired administrator and join while still admitted.

For mixed-runtime tests, run
`com.everyonesoftware.clover.service.pairing.LanMeshCrossRuntime` with the Android
Service's JVM test classes, runtime app classes JAR, test resources and Kotlin
stdlib on the JVM classpath. Arguments are `client|server PORT P12 PASSWORD
TARGET-PIN ROSTER-FILE EXPECTED-REVISION`. Only use disposable test identities.
The socket is loopback; the signed file is raw roster bytes. As client the
expected revision is the reply; as server it is the request. To drive the
production Android UI over emulator Wi-Fi, the same runner accepts `avd
ANDROID-PIN ANDROID-IP ADMIN-PIN-FILE`. Run
`LanMeshInteropDeviceTest#prepareOwnedIdentity` on a fresh owned emulator with
`-e ownedMeshEmulator true` and read `files/mesh-fixture-pin` with package-scoped
`run-as`. Start the host fixture, copy its disposable admin pin to
`files/mesh-fixture-admin-pin` in the app via `run-as`, and run
`LanMeshInteropDeviceTest#confirmAndSyncOverScopedWifi` with the same opt-in flag.
The host must print its `PASS` line and the instrumented method must pass.
This checks the explicit selection, join-only ALPN and request, safe rejection
feedback, emulator-to-host TLS, signed third-member removal, and the foreground
port lifecycle, not physical LAN interoperability. On the same owned emulator,
the separate `LanMeshInteropDeviceTest#confirmedLeaveRecoversUnreadableMeshWithoutRemovingIdentityPairingOrRoutes`
method with `-e ownedMeshEmulator true` checks cancel/confirm and durable
preservation of pairing and routes without the host fixture.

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
