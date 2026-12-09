# Clover for Android — local vertical slice

New Android releases distribute **Clover**, a single APK containing Clover Service.
The Browser remains in the development and test workspace; it is not part of new
public releases. Both apps use one Service-owned private repository:

- `service` — `com.everyonesoftware.clover.service`; the native engine and service-private data live here, in a separate `:engine` process.
- `browser` — `com.everyonesoftware.clover.browser`; Compose UI, document-picker import/export, no repository path or native engine.
- `client` — shared AIDL (`IClover`) and explicit lifecycle-aware binding helper.
- `denied` — **test fixture only**, not a product APK. A same-signer package with the signature permission but no application grant; its instrumentation must fail to read diagnostics.

## Product icon inventory

- Browser retains its teal folder. The shipped Clover app uses the Windows
  Service's three-leaf `Clover.svg` artwork in mint (`#B3E4B5`) on the Windows
  tray background (`#222623`), including in the pairing screen.
- Both application manifests use `@mipmap/ic_launcher` for `icon` and `roundIcon`.
  API-26 adaptive resources use a full-bleed background and centered,
  transparent 108-unit foreground. API-33 resources additionally reference a
  single-color glyph for themed icons. The same
  glyph geometry is preserved inside the central adaptive safe area. Browser has
  its existing launcher activity. The Clover Service launcher opens only the
  device pairing screen and uses the clover icon.
- Browser's root top bar and shared Items/search/Queries empty-state illustration
  use the untinted canonical folder. Detail/collection navigation retains Back.
  Settings intentionally has no product header/About panel. Its updater uses text
  for the two component names, not an embedded product icon. Functional navigation/action/file icons are not product
  branding and remain unchanged.
- Neither product currently posts notifications or defines a notification small
  icon (`Notification.Builder`, `NotificationCompat`, `setSmallIcon`, and
  `startForeground` have no product-source call sites). No notification channel,
  foreground-service lifecycle, or permission is added for branding. Future small
  icons must be transparent, single-color silhouettes, never the opaque full-color
  application tile or adaptive launcher drawable.
- The `denied` APK is a non-product authorization fixture; it remains unbranded.

Regression checks: `node --test tests/android-icons.test.mjs`. The existing
`tests/android-release.test.mjs` imports them so ordinary CI's explicit Android
release-test command also runs the icon guards.

## Build

Prerequisites: JDK 21, Android platform/build tools 36, NDK `29.0.14206865`; Gradle wrapper 8.13, AGP 8.13.2, Kotlin 2.2.21, Java 17 bytecode. Local environment:

```sh
source /opt/data/tools/android-env.sh
cd /opt/data/code/clover
cd apps/android
bash gradlew :service:testDebugUnitTest :service:lintDebug :service:assembleDebug :service:assembleDebugAndroidTest \
  :browser:testDebugUnitTest :browser:lintDebug :browser:assembleDebug :browser:assembleDebugAndroidTest \
  :denied:assembleDebug :denied:assembleDebugAndroidTest --console=plain --max-workers=2
```

The Service repository runs in Kotlin on Android's SQLite. Gradle uses the pinned NDK to compile the Service's small descriptor/interface JNI shim for `x86_64` and `arm64-v8a`; no prebuilt repository library or Cargo is needed. `validate-device.sh` runs the shared repository fixtures against the actual Android engine.

Artifacts under this directory:

```
service/build/outputs/apk/debug/service-debug.apk
browser/build/outputs/apk/debug/browser-debug.apk
service/build/outputs/apk/androidTest/debug/service-debug-androidTest.apk
browser/build/outputs/apk/androidTest/debug/browser-debug-androidTest.apk
denied/build/outputs/apk/debug/denied-debug.apk
denied/build/outputs/apk/androidTest/debug/denied-debug-androidTest.apk
```

When testing Browser, install the debug Service first. The two apps must share their signing certificate for Binder access. Gradle's debug certificate is development-only. No production fixture data is seeded.

## Release builds

The two product modules apply shared `release.gradle`. Pass the committed-history
count derived by `node scripts/release.mjs version` as `-PcloverCommitCount=N`:
`versionName=0.1.N`, `versionCode=N`, with `N` in `1..65534`. Local debug builds
without the property retain `0.1.0` / code `1`; no Git history is needed for them.
Release tasks require the explicit count and never fall back to the debug signing identity. Clover package IDs and signature
permission remain unchanged.

CI uses Clover's existing release signing identity. The workflow maps the
`STORAGE_*` repository secrets to `CLOVER_*` build variables, decodes the keystore
into a private runner-temporary file, and supplies its path as `CLOVER_KEYSTORE_PATH`.
See [release signing configuration](../../docs/RELEASING.md#signing-configuration-and-remaining-activation).
Do not put key material or passwords in Gradle properties, command-line arguments,
repository files or logs. Missing/partial values and a missing keystore fail closed.
A disposable validation key is not a production identity and must never be published.

From the repository root, after setting up the JDK/SDK/NDK and the signing
environment:

```sh
bash apps/android/gradlew -p apps/android :service:assembleRelease \
  -PcloverCommitCount="$COMMIT_COUNT" -PcloverSourceCommit="$SOURCE_COMMIT" --no-daemon --console=plain --max-workers=2
node scripts/package-android.mjs --version "$RELEASE_VERSION" --directory dist/android
node scripts/release.mjs manifest --platform android --directory dist/android
```

Packaging requires the SDK's real `apksigner` and `apkanalyzer`. It verifies a
single non-debug signer, the exact `com.everyonesoftware.clover.service` ID and
embedded version, and the descriptor shim for both ABIs without the retired
native repository library. It stages only `Clover-0.1.N.apk` into a new or empty
directory; the release manifest command adds `Clover-android-SHA256SUMS` and
`clover-android-release.json`. No Browser release build or fixture APK is needed.
The existing package ID and production key allow an in-place upgrade from a
release-signed Clover Service without clearing its repository. The launcher says
**Clover**; an older Clover Browser may still be installed separately.

`node --test tests/android-release.test.mjs` runs SDK-independent mocked-boundary
checks. With an installed SDK/JDK, set `CLOVER_ANDROID_GRADLE_TESTS=1` to also run
actual Gradle fail-closed configuration checks. Real signed/debug APK builds and
real signature verification are separately recorded in `VALIDATION.md`.

## Device verification

Use only an explicitly owned emulator; never adopt another task's device, start an emulator implicitly, or kill the shared adb server. Leave any VPN disconnected for the standard pairing instrumentation (it tests the production joiner's no-VPN rejection). The updater validation used its own `clover-updates-task29` AVD at `emulator-5586`; the earlier `emulator-5592` target in historical records is not implicitly available to other tasks.

After a **normal native-containing build**, the emulator owner can run:

```sh
source /opt/data/tools/android-env.sh
cd /opt/data/code/clover/apps/android
bash validate-device.sh emulator-5592
```

On Windows, when the Gradle init script redirects module outputs to a task-owned directory, set `CLOVER_ANDROID_BUILD_ROOT` to that absolute directory and `CLOVER_ANDROID_DEVICE_LOG_DIR` to a scratch log directory. The full wrapper also requires the higher-version debug update fixtures in the Browser test APK.

This script installs six APKs, tests actual cross-process Binder import/list/read/version retention, same-signer ungranted caller denial, cold process-death persistence (seed → force-stop service → verify), and the actual Compose Browser against the actual service and native engine. It rejects missing/wrong JUnit totals, negative test status codes, skipped tests and instrumentation crashes, rather than relying on adb's exit status.

Expected passing counts: service Binder 8, denied caller 1, cold seed 1, cold verify 1, same-client cold binding restart 1, listing notice UI 2, Browser 2. `build/device-validation/` receives stdout logs plus real `items-grid.png` and `item-details.png` screenshots. Binding-death callbacks are injected only for deterministic lifecycle cases; the cold-binding test separately force-stops the actual service process, requires the old Binder to fail a ping, reconnects the same client, and checks stable identity/exact bytes. The Browser test creates one uniquely named fixture file through Binder; it never inserts directly into service clover. Fixture items remain on the task-owned emulator for inspection. A cold test must be explicitly selected with phase `seed` or `verify`; do not run the entire service test package without a phase.

The task API-29 image reports night mode locked off: `cmd uimode night yes` still returns `no`. Existing screenshots from that image are light-theme evidence only, regardless of filenames. Dark-theme runtime evidence needs a device/image where the actual night configuration changes. Manually exercise document-picker import, current/historical export, export-and-open, grid/list toggle, collections and navigation; test APIs do not replace these platform-picker acceptance gates.

## Security and limits

- Android enforces a signature binding permission. Each Binder method additionally resolves the authenticated UID to its packages, verifies the signing certificate, and requires the exact first-party Browser package grant. The service's own UID is permitted for its internal instrumentation. Package name, caller JSON and a shared certificate alone are insufficient.
- The service constructs `local-owner` and its explicit capability list. No caller can submit `actor`, `repository`, `sourcePath` or a raw native command. Query names and exact field sets are allowlisted, type-checked and reconstructed; reads use a dedicated descriptor method.
- Import/new-version bytes cross IPC as file descriptors. At most two Binder threads stage imports concurrently; additional imports fail promptly rather than queue. Metadata/hash reads have a separate two-worker executor with a bounded 16-entry queue and 30-second waits. Staging has a 10-second idle deadline, a 60-second overall deadline and 1 GiB limit. Sources are nonblocking and polled in at most 250 ms increments; reliable producer cancellation is checked before publication. The service closes owned descriptors on every exit and on destruction, and removes staging files. A tiny service-only NDK shim sets `O_NONBLOCK` on API 26–29, which lack a public Java fcntl setter; Gradle compiles it for both supported ABIs without rebuilding Rust. Callers perform synchronous Binder calls on IO dispatchers, not the UI thread. No base64/large JSON content transport.
- Read authorization and hash verification happen in the core before the service returns a read-only descriptor. No internal content path is returned in public JSON. Core error messages are replaced with safe platform messages.
- Argument JSON is bounded at 16 KiB; response JSON at 512 KiB. This local slice has bounded listings, not a production paging API. The Browser exposes actual `hasMore` flags for items, collection contents, collections and versions instead of treating partial results as complete; name search applies only to loaded items. Durable upload jobs/progress and quota scheduling remain future work.
- Browser exports by copying the service descriptor into the user's chosen destination. “Export and open” opens that destination, not a repository path or a browser-hosted content engine.
- Backup and device-transfer extraction are disabled; Android application isolation remains the boundary. Browser uses network access for the public release updater. Service uses it for foreground, user-initiated pairing on the LAN or a selected Tailscale VPN path and requests camera access only when scanning.

## UI scope

Items have real loading/empty/error states, name search, adaptive grid/list, file import, attributes, immutable history, new-version import, current/historical export and export-and-open. Collections can be created, browsed and populated with references to existing items. Diagnostics show actual service health/counts/stable IDs. Light/dark follow the system.

Saved Queries and replication are not implemented. Settings checks the public GitHub release inventory for the Android publication, independently of Windows; see the update flow below. Collection removal/deletion, rename and access-policy mutation exist in the service allowlist but are not exposed in this initial UI. This is not full first-release acceptance.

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
Use **Retry hardware details** after an unavailable or sharing-off result.

Hardware sharing is off by default. **Share with this device** allows only that
paired device to read your model, OS, architecture, processor, memory, system
storage totals and sensor names while the Clover Devices screen stays in the
foreground. Clover never sends these readings during pairing or saves a remote
snapshot. The requester uses its own saved, verified route and a separate pinned
TLS endpoint. Saved LAN hostnames are resolved only on eligible Wi-Fi or Ethernet
networks; Tailscale still requires an IPv4 literal. The receiving device does not
need a saved route back, but it must authenticate the enrolled requester and
verify the live path. Android will not accept a request where it cannot enforce
the required interface binding. The sharing switch stays disabled and off until
a secure listener is available for the selected peer. Losing the last listener
revokes the grant; reopening Devices or resuming never restores it.

Pause and switch changes use the same gate as the last consent read and the
bounded TLS frame write. Revocation that wins the gate prevents a snapshot;
if the write already won, the frame may finish before revocation takes effect.
Inventory collection, trust and path checks, and descriptor cleanup do not run
under this consent gate.

Pairing requires Android 10 or later. Open **Clover** (not Clover Browser) on Android and open Clover from the system tray on Windows.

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

## Application updates

The deferred Browser's updater still requires both APKs. It cannot install a
new Service-only publication; download the new `Clover-0.1.N.apk` manually and
install it over the existing release-signed Service. The flow below describes
historical two-APK releases and retained Browser tests, not the current distribution.

Settings shows the real installed Browser version in the compact **Current Version**
heading. PackageManager's Browser and Service identities are independently checked
for update eligibility; the retired Package versions section is not displayed.
The Settings-only application header/refresh action, Updates heading, About Clover
and Appearance sections are omitted; the five-tab navigation is retained.

**What’s new** loads the complete installed-to-offered source range on demand,
grouped into Improvements and Fixes with original subjects/hashes in Commit details.
Complete per-commit file metadata determines platform relevance; mixed/shared changes
are retained. Missing source identity, truncated history and network errors remain
unavailable/retry states without blocking a valid download. `cloverSourceCommit`
embeds source identity only for matching clean committed release inputs; debug builds
deliberately retain unknown source identity. CI supplies the same SHA as the release
manifest. This is not a release-description or version-tag-based changelog.

User flow: **Check now → Download update** (combined byte progress) → allow
installs from Clover in Android Settings if necessary → **Install Service update**
→ **Continue installation…** → Android's Service confirmation → return to Settings
→ **Install Browser update** → **Continue installation…** → Android's Browser confirmation. No permission or install
prompt is automatically approved. Check/download/install actions are serialized;
cancellation and retries keep both installed packages and Service data intact.

The credential-free client enumerates at most 20 pages of 100 public GitHub releases,
ignores drafts/prereleases and releases without `clover-android-release.json`, and
validates the highest numeric Android publication's complete three-file inventory.
A corrupt present marker, failed request or incomplete pagination is an error, never
an “up to date” result. Both versioned APKs are required. HTTPS origins/redirects,
metadata sizes, download sizes/deadlines, SHA-256, exact package IDs/versions and
current signing certificates are checked before OS-owned sessions are prepared.
Installed versions may not be lowered. The installed Service/Browser signer must
match, and each APK must match its installed product; signing-key rotation is not
silently accepted. Android is the final cryptographic/install-policy authority.

All supported Android versions (API 26+) use one public, user-confirmed package
session at a time: **Service first, then Browser**. Browser is not eligible until
PackageManager observes Service at the selected version with the verified installed
signing identity. Returning from Service installation refreshes both real versions
and exposes a separate Browser action; it never automatically installs Browser.
Expect two OS confirmations when both products need updating. Equal-version
components are verified but not reinstalled. Download metadata and OS session IDs
are private durable state; Activity recreation does not cancel process-owned work.
After process death, incomplete files are not trusted: retry downloads both from
the start, and cached complete pairs are revalidated before use. Pending Android
confirmation and installer results survive controller recreation. No automatic
startup install, repository read, uninstall, data clear, credential or service grant
change is part of updating.

Older published builds with placeholder Settings need **one manual in-place upgrade**
to an updater-enabled release, using both APKs signed with their existing identity.
Debug APKs cannot update to a differently signed release; never uninstall Service
or clear its data as a workaround. This implementation is not itself publication.

### Updater instrumentation fixtures

Before running `validate-device.sh`, generate the explicit **test-only debug APKs**:

```sh
source /opt/data/tools/storage-env.sh
bash apps/android/build-update-fixtures.sh
bash apps/android/validate-device.sh <task-owned-serial>
```

The helper builds code-2 debug Service/Browser APKs into ignored
`browser/build/update-fixtures/updates/`, embeds those files only in the instrumentation
APK, then restores normal code-1 product outputs. It never builds/releases with a
production key, installs packages, or approves OS prompts. Do not run Gradle clean
between fixture generation and instrumentation packaging. New exact expected counts:
updater installer **4**, updater Settings **4**, updater restart/real commit **5**,
Browser-UID continuity seed **1** and cold verify **1**, plus the existing **16** tests
(**31** total). The phased continuity test imports and reads a test-only 65,539-byte
fixture through real Binder, persisting the actual store/device/version IDs for
verification after each separately OS-approved installation.
The Settings permission test opens the real per-source Android Settings page and
returns without granting it; real install acceptance remains a separately user-confirmed
device gate. See `VALIDATION.md` for the observed pre-existing Service-test flake,
the final full passing gate, and separate updater/runtime results.

Official API references checked for this implementation: Android
`PackageInstaller.SessionParams` (standalone, API 26+),
`SessionParams.setRequireUserAction` (API 31), `Session.commit`,
`STATUS_PENDING_USER_ACTION`, `PackageManager.canRequestPackageInstalls`, and
`Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES`. The API-29 archive parser also needs
`GET_SIGNATURES` alongside `GET_SIGNING_CERTIFICATES` to collect certificates;
verification still compares current `apkContentsSigners`, not signing history.

### Sequential native acceptance

The final source was rebuilt into code-2 debug fixtures, then into normal code-1
products. `build/update-validation/sequential/final2-full-build.log` records the
full product/JVM/lint build; `final2-device-gate.log` passed all 31 exact-count tests
on the task-owned API-29 emulator. Browser JVM: 23 tests; Service JVM: 5 tests,
with no failures/errors/skips. Node updater guards: 8 passing. Red evidence includes
`policy-red.log`, `identities-red.log`, `equal-version-red.log` and source/count
regressions; the original real atomic OS-commit failure is retained separately in
`../review-final-atomic-commit-red.log` relative to this evidence directory.

`build/update-validation/sequential/os-final/` retains inspected screenshots, real
OS journals/package dumps, installed-APK hashes, post-upgrade cold/Binder logs and
`verified-result.json`. Actual Settings and OS UI upgraded **Service 1→2**, then
**Browser 1→2**, with a real Service decline/retry and Browser process death while
Service consent was pending. After each successful step, Service cold verification
and Browser-UID reads returned the original exact 65,539 bytes with unchanged real
store/device IDs. Pulled installed APK hashes exactly match the final code-2 fixtures.
No install/download action is offered once both installed products match.

This is a **debug-fixture emulator acceptance**, not publication or public-download
acceptance: fixture bytes and synthetic release metadata were staged in Browser's
private directory using `run-as`; production archive/hash/signer validation and the
actual Settings controller/session path were then used. Source permission and OS
install consent were explicitly clicked in the real UI for these same-debug-signer
fixtures. Automated pending-consent tests temporarily set the owned source app-op
only to exercise real commit/recovery; they never approve installation and are not
upgrade proof. A pre-publication failed atomic attempt's journal was preserved in
`legacy-atomic-journal.xml` and renamed on this test AVD to isolate the sequential
tests; its stranded OS children were not silently swept. No Service data was cleared.
An intermediate successful run was restored to code-1 via debug-only `adb install
-r -d` solely as test setup for the final-source rerun; the final recorded upgrades
were performed through the actual OS UI, not adb replacement.

API-26, API-31+ and physical-phone runtime acceptance remain separate unverified
gates. The policy JVM tests cover API 26/28/29/31/36, not native execution on those
other OS versions. No production key, publication, repository migration, frozen
Binder protocol change, uninstall or automatic Browser installation was involved.
See `VALIDATION.md` for the parent-owned validation summary and remaining gates.
