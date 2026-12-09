# Clover for Windows — local vertical slice

## What is here

- `Clover.Client`: logical C# SDK, bounded JSON metadata frames and streamed bytes; no repository dependency. Callers provide streams, logical IDs and revision preconditions, never repository/source paths or actor JSON.
- `Clover.Service`: independently runnable per-user Windows background/tray host, without a console or taskbar window. Owns `%LOCALAPPDATA%\Everyonesoftware\Clover\repository`, runs its C# SQLite engine, and stages uploads privately. The root and fixed local-owner actor are constructed here, not accepted over IPC.
- `Clover.Browser`: native WinUI 3, runtime-loaded embedded XAML, Music-style native drag title area and caption buttons. Neutral slate + blue/teal product styling. File picker and drag/drop import, local search, grid/list, generated attributes, item/policy revisions, properties, immutable version history, historical/current export, new versions, rename, collection creation/membership and bounded UTF-8 text preview (text/*, at most 64 KiB). All displayed items and counts come from the service. Installed Browser checks for updates once on launch and shows the result and real installed version in Settings’ shared Current Version panel. Manual checks remain available; downloading and restarting to install are explicit actions. A failed network or integrity check is never reported as up-to-date.
- `Clover.Tests`: .NET 10 executable assertions. The named-pipe harness uses the same framing, dispatcher, SDK and SQLite-backed repository as the Service. It deliberately does **not** exercise or impersonate Windows production identity checks.

`contracts/first-slice.md` is the integration authority for local storage. The service-private repository command envelope is not the public wire protocol. Windows device enrollment is a separate Service workflow; the Browser and repository are still local-only. No remote authority, replication, placement policy or saved-query claims.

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

Keep **Devices** open on the other device. All directly paired devices can read
its hardware overview while Devices is open, not minimized, and not showing
Settings, even if no peer is selected. The hardware snapshot itself omits IP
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
changed adapter scope fails closed. Windows reconciles its listeners after network
changes while Devices is open. Legacy scoped requests still require
their original network UUID and both enrolled certificates.

1. On the coordinator, open **Devices → Trusted listener**. Choose **Manual LAN**, **Tailscale**, or **LAN and Tailscale**, select one adapter/address per chosen transport and enter a shared TCP port (default **48553**), then choose **Open listener**. In dual mode neither listener stays open if either address fails to bind. Once the screen shows that the listeners are open, use the displayed addresses and port on the already paired device. This is separate from **Add device** and does not advertise nearby, show pairing codes or enroll devices. Both listeners expire together after three minutes, or close together when you close them, close Devices or stop Service.
2. On a joined Windows PC, open **Devices → Saved connections → Add connection**. Choose the same transport, then select the local adapter and enter the coordinator's address and port. **Verify and save** authenticates against the existing pairing and saves one endpoint per transport. Replacing an endpoint requires a successful check; **Remove route** only removes the selected local preference.
3. **Test connections** prefers LAN and tries a saved Tailscale route only after LAN transport unavailability or a timeout before the peer certificate is received. It stops on cancellation, invalid Tailscale input, identity/network mismatch, or an invalid authenticated reply. If a saved Tailscale route uses a hostname, remove it or verify and save the coordinator's Tailscale IPv4 address to replace it. The reported transport is a check result, not live status. Saved routes are local and do not enable replication or Browser access.

Portable tests exercise the listener and TLS on loopback and the Devices controller independently of its WinUI view. The Windows x64 compile check does not verify native UI, Schannel, DPAPI, live adapter/firewall behavior or real tailnet connectivity. Two-device native verification, including an Android joiner, remains separate.

## Security and authorization (important)

The production host is Windows-only. Before reading request JSON it:

1. Creates a first-instance, overlapped named pipe with `PIPE_REJECT_REMOTE_CLIENTS` and a protected DACL granting the current Windows SID only.
2. Obtains the connected client PID from the pipe, opens/holds its OS process handle, and resolves package family and executable via Windows APIs.
3. Allows the bundled `Clover.Browser.exe` only when its nonempty OS package family matches the service's own OS package family. This is an installed-package identity boundary, not a client-supplied app name or path grant.
4. Denies unknown packages and **all unpackaged clients by default**. No third-party enrollment endpoint exists.

The Browser also checks the connection-derived server process path against its deployed `Service\Clover.Service.exe`; packaged Browser additionally requires matching package family. The SDK uses identification-level impersonation and current-user-only local connection options. Public operations/argument names are allowlisted and reconstructed, with strict field matching. `sourcePath`, root and actor fields cannot be tunneled. Core authorization remains in force for item operations and current-policy historical reads.

**Installer tooling:** `scripts/build-windows-installer.ps1` performs native Windows self-contained publishing and pinned **Velopack 1.2.161** packaging with a separate nested service and actual native DLL. It requires clean committed release inputs, full Git history, exact count-derived version/source and explicit `-AllowUnsigned`. This checkout has not been installed or launched on Windows by the Linux validation. Published installers with the old placeholder Settings need a one-time manual in-place upgrade to an updater-enabled release; do not uninstall or clear repository/consent state. Unsigned binaries are not publisher-verified and may trigger Windows security warnings.

**Installed first-party consent:** the installed Browser starts its fixed bundled service with `--approve-bundled-browser` on first use. That flag supplies **no executable path or hashes**. The service derives only `../Clover.Browser.exe` from its own `current/Service` installation, shows its own **default-No** Yes/No dialog, and persists the approved exact path plus EXE/DLL SHA-256 under `%LOCALAPPDATA%\Everyonesoftware\Clover\service-config\bundled-browser-grant.json`. This current-user-only ACL directory is separate from repository data and outside the update payload. Denial saves no grant; changed/missing bundle bytes, linked targets or malformed state deny. An upgraded bundle requires new consent. OS-derived caller/peer identity checks still apply; this does not create a third-party or generic same-user allowance. A running locked service must be stopped and restarted with the explicit approval flag; the Browser error explains that approval is required.

**Development enrollment:** `start-development.ps1 -EnrollDevelopmentBrowser` explicitly grants one exact absolute Browser EXE path plus SHA-256 of its EXE and managed DLL for that service host lifetime. Changes require service restart and new explicit enrollment. The Browser cannot enroll itself; installed autostart can request only the service-owned consent dialog, never supply a grant. This is a narrow development allowance, **not** cryptographic isolation of arbitrary full-trust applications. Shared .NET dependencies/runtime and user-owned files remain writable within that OS user's trust boundary. The per-user service, unpackaged grant and repository ACL are not a sandbox against same-user full-trust malware or an administrator; package-identity checks do not change that limitation. No unrestricted “same user = authorized application” fallback exists.

Uploads have a ready handshake, stream exact declared lengths into random service-owned `.partial` files, flush, then call core commit. Interrupted or rejected uploads remove staging and never call core commit; startup removes abandoned `.partial` files. Exports expose only version metadata and bytes, not the core-resolved path; the SDK independently verifies exported SHA-256. Browser save-picker exports use a transacted write and commit only after verified complete transfer. Limits: 1 MiB metadata, 1 GiB content, one active service session, five-minute operation/session timeout; core local listing is capped at 500 and truncation is shown. A client may retain already delivered plaintext; there is no claim of recalling exports.

## Reproducible Linux gates

Known SDK in this environment: `/opt/data/tools/dotnet/dotnet` 10.0.404. WinUI is pinned to the cached, proven `Microsoft.WindowsAppSDK.WinUI` **1.8.260803003**. There are no fabricated WinRT/core stubs.

```bash
cd /opt/data/code/clover
source /opt/data/tools/storage-env.sh
bash apps/windows/validate-linux.sh
```

The validation script exercises the C# engine with real SQLite and compiles the actual Service and Browser against WinUI/SDK packages. The tests also parse the actual shell XML and validate literal typed named-control lookups.

Independent commands:

```bash
dotnet run --project apps/windows/Clover.Tests -c Release
node scripts/test-repositories.mjs
DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 /opt/data/tools/dotnet/dotnet build \
  apps/windows/Clover.Service/Clover.Service.csproj \
  -p:OutputType=Library -p:WindowsAppSDKSelfContained=false -p:SelfContained=false \
  -p:PrepareForRunDependsOn=CopyFilesToOutputDirectory
DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 /opt/data/tools/dotnet/dotnet build \
  apps/windows/Clover.Browser/Clover.Browser.csproj \
  -p:OutputType=Library -p:WindowsAppSDKSelfContained=false -p:SelfContained=false \
  -p:PrepareForRunDependsOn=CopyFilesToOutputDirectory
```

Both builds are **C# compile-only gates**, not deployable executables. The overrides bypass Linux-incompatible manifest and PRI tooling only for those invocations. Native Windows defaults retain self-contained WinUI/runtime and **PRI generation enabled**; both Browser and Service require their own `resources.pri` at publish. Theme resources are merged on launch, not prematurely in the `Application` constructor.

### Windows application icon

The Windows service is branded **Clover** in the notification area and Devices window; the installed executable and service identity remain unchanged. The icon indicates readiness, and the menu contains only **Open Clover** (Devices) and **Quit Clover**. The multiresolution `Assets/Clover.ico` uses the selected Original clover artwork, and the tray header uses the corresponding `Assets/Clover.png`. Both assets are required in the published Service payload. Browser retains its separate teal-folder icon and standalone entry points.

Regenerate Browser's ICO/PNG with `node scripts/generate-windows-icons.mjs` and Clover's with `node scripts/generate-clover-windows-icons.mjs <Chromium-or-Edge-executable>`. Chromium is needed only for regenerating the checked-in artwork. `node --test tests/windows-release.test.mjs tests/windows-tray.test.mjs` checks artwork and tray/packaging wiring. Installed taskbar/tray appearance and existing pinned-shortcut behavior are separate native checks.

TDD evidence: framing, public argument validation/command construction, authorization decision policy and pipe/SDK/native integration were introduced after observed missing-API failures; export SHA verification and wrong-type revision validation had observed RED failures before implementation/fix. Tests are an executable console harness and must be run with `dotnet run`, not `dotnet test` (which would not execute these assertions).

## Build and run on native Windows

The default development and installer outputs now contain **Clover only**, including Devices. The Browser source remains available for separate development; it is not built by the deployment script or included in the installer.

Prerequisites: .NET 10 SDK and Windows build tools/SDK suitable for WinUI resource processing. .NET restores SQLite as a project dependency. There is no separate repository-library build.

From PowerShell:

```powershell
# Native Windows publish; includes the C# repository and its SQLite dependency.
./apps/windows/build.ps1
# Quit any running Clover Service instance before starting this build:
./apps/windows/start-development.ps1
```

Deployment layout:

```text
apps/windows/artifacts/Clover/
  Clover.Service.exe / .dll and self-contained .NET/WinUI payload
  resources.pri
```

To stop the development host gracefully, run `./apps/windows/artifacts/Clover/Clover.Service.exe --stop`. A separately built Browser still requires an explicit service grant; starting Clover grants none.

## Installer packaging and CI lifecycle gate

### Background service and tray controls

Explorer hosts the Clover engine icon in the notification area while the service is running. Left click, right click, and keyboard activation toggle the same WinUI 3 menu. **Open Clover** opens the Devices window for pairing and connection management; **Quit Clover** asks for confirmation. Starting the service does not open a console or popup. **Delete device** is in the selected device’s overflow menu and requires explicit confirmation.

- **Quit Clover** removes the icon and drains active service sessions. Startup failure or an unsolicited listener exit also drains and exits, so Clover can be launched again. The existing installation-scoped `--stop` command and Velopack update/uninstall hooks exit the entire tray host without a confirmation prompt. These paths do not delete repository or approval data.
- The tray does not change Windows startup settings. Existing Clover sign-in registrations remain in place, and uninstall removes only the matching registration. Installation does not opt in.
- Windows logoff/shutdown requests cancellation and waits up to four seconds for service draining inside the session-ending handler, before returning to Windows. A deadline or cleanup failure does not report a successful drain. Forced OS termination can still interrupt work; native session-end acceptance remains required.
- First-party consent and pinned development enrollment remain service-owned. Launching at sign-in neither opens Browser nor changes its grant. Unpackaged installed bundles still require explicit approval. This is a user-session background app, not a LocalSystem Windows service, and it does not start before sign-in.

Portable lifecycle/activation tests run through `Clover.Tests`; on Windows that harness also tests legacy startup registration in a disposable registry key. The installer smoke checks that installation does not opt in and that uninstall removes a seeded registration. `tests/windows-tray.test.mjs` protects packaging and CI wiring, including the GUI PE subsystem and required service icon. On an unlocked Windows desktop, check both mouse buttons and keyboard activation, focus and dismissal, Quit confirmation, and placement on monitors with different DPI. In Devices, open the overflow by mouse and keyboard and check that **Delete device** is unobscured, Escape or Cancel leaves the pairing intact, and explicit confirmation removes only the intended disposable test pairing. These interactions are not established by compilation.

On a **clean, committed native Windows checkout** (not this unborn local checkout):

```powershell
$release = node scripts/release.mjs version | ConvertFrom-Json
./scripts/build-windows-installer.ps1 -Version $release.version -SourceCommit $release.sha `
  -OutputDirectory dist/windows -AllowUnsigned
./scripts/test-windows-installer.ps1 `
  -InstallerPath "dist/windows/CloverWindows-$($release.version)-win-x64-Setup.exe" -EvidenceDirectory artifacts/windows-smoke
```

Windows CI runs `Clover.Tests` and the shared repository scenarios. Packaging publishes the self-contained Service with release version/source metadata, requires SQLite, the native WinUI runtime and `resources.pri`, and hashes **every recursive published payload file against its `lib/app/` ZIP entry**. It disables vpk's default exclusions so symbols/runtime diagnostics cannot disappear silently. Only the pinned tool's `sq.version`, `Squirrel.exe` and `Clover_ExecutionStub.exe` additions are allowed. The flat inventory is specified by `contracts/release-automation.md`; common tooling owns the platform manifest and aggregate checksum. The tool manifest and Browser SDK both pin Velopack 1.2.161.

The lifecycle gate has bounded operations and runs beneath the workflow's **five-minute hard step timeout**. It refuses an existing Clover install/profile/process and uses a task-owned custom install directory. After the real setup, it verifies registration and the installed shortcut, blocks the first service launch at staging initialization, and requires that process to exit. It removes the blocker and verifies Explorer icon registration and named-pipe ownership for the relaunched installed service. The smoke injects `NIN_SELECT` and `WM_CONTEXTMENU` twice each at the owned tray receiver, checking the realized WinUI menu and its dismissal with UI Automation and window visibility. It uses `NIN_KEYSELECT` to reopen, captures actual foreground pixels, and uses UI Automation to verify Quit/Cancel and Open Clover → Devices. This does not verify physical Explorer clicks, keyboard routing, or hidden-overflow hit-testing. Uninstall must stop the still-running service and independently remove files, registration, shortcuts, and processes while leaving the repository intact. Cleanup removes only data proved absent at preflight and generated by this test; cleanup errors fail the gate. A locked/headless runner fails closed.

`Clover.Browser` calls `VelopackApp.Build().SetAutoApplyOnStartup(false)` before WinUI initialization. Fast update/uninstall hooks request graceful shutdown of only its exact bundled service, preventing native-DLL locks. Independently, `Clover.Service.exe --stop` requests the same installation-scoped graceful stop. Uninstall never removes personal repository or consent state. Existing releases already use Velopack, so the transition is an in-place installer upgrade, not a legacy-installer migration.

### In-app updates

The native Settings view follows **Clover, refined**: compact update/version cards,
bottom-anchored Settings navigation and no item inspector while Settings is active.
Local service status/counts and collapsed technical/security details remain available.
**What’s new** loads the exact installed assembly source → offered manifest source
range on demand, not the release-description body or guessed version tags. Complete,
bounded compare and per-commit file pagination preserves shared changes and original
subjects/hashes. Missing source/history or notes failures expose retry without
disabling a valid download. The short installed version stays readable; the full
informational version is available in Technical details.

Settings uses Velopack **1.2.161** and the existing `CloverWindows` / `win-x64` identity. Nothing checks, downloads or applies on startup. Choose **Check for updates**, then **Download update** (with progress), then **Restart and install**. Download alone never requests installation. Uninstalled development builds explain that an installed build is required, without contacting the release feed. Failures are retryable and never shown as “up to date.” The installed version comes from assembly informational metadata, including the release source identity.

The public, cookie/credential-independent transport explicitly pages the GitHub release inventory (100 entries/page, ten-page hard cap); it does not assume GitHub Latest includes Windows. Stable Windows publications require `clover-windows-release.json`. Selection uses the highest numeric Windows version, binds all assets to that exact release, validates the complete platform inventory and feed hash, then validates the full-package size/SHA-256 against both manifest and feed before Velopack receives it. The backend independently reopens the final package in the same SDK locator's `PackagesDir` and checks the offered size/SHA-256 after `DownloadUpdatesAsync` (including its existing-file fast path) and immediately before `ApplyUpdatesAndRestart`. Changed or missing cached bytes cannot enable installation; restart integrity failures clear the Ready state. Malformed present metadata, unexpected origins, missing/duplicate payloads and inventory truncation fail rather than silently falling back. Downgrades and deltas are disabled. This verifies publication integrity, **not publisher signing**: Windows releases remain unsigned.

Restart refuses an in-progress Browser service operation. The existing exact-bundled-service fast update/uninstall shutdown hooks remain unchanged. Repository and consent paths are outside update payloads; no updater code reads or deletes them. A changed Browser bundle still requires the service's explicit approval. Existing published placeholder versions require one manual in-place installer upgrade after an updater-enabled release is published.

`Clover.Update.Tests` links the actual production controller/backend into a portable executable harness. The existing `Clover.Tests` entrypoint runs this suite automatically, so both Linux validation and native installer packaging execute it. Run it independently with `dotnet run --project apps/windows/Clover.Update.Tests`; add `-- --live` for an optional read-only production-inventory/manifest/feed check (no package download or install). `node --test tests/windows-updates.test.mjs` protects Settings, assembly-version, runtime-XAML and lifecycle wiring. Fixture package bytes are test-only, not installable production packages. Compilation and these checks do **not** establish native Settings interaction or a real installed old-to-new upgrade; those remain Windows acceptance gates.

Portable tooling checks: `node --test tests/windows-release.test.mjs` uses real PowerShell parsing and executable recursive-archive corruption/missing/duplicate/traversal checks, plus non-Windows fail-closed execution. PowerShell 7.2+ must be installed (`PWSH` can name an explicit executable); absence is an actionable failure, never a fake parser pass. These are tooling checks, not installed Windows acceptance.

## Remaining native acceptance gates

No Windows window, Windows pipe ACL/PID/package API, file picker, drag/drop, save transaction, native caption interaction, high-DPI rendering or Windows native DLL load was launched in the Linux execution environment. PowerShell publish/development-start scripts have not been executed on Windows. The compile gate does not establish native XAML template/property resolution or that an unsigned deployment is installable. No GUI screenshots or signed package/installer success are claimed.

On Windows verify: independent service startup and missing-DLL error; denied unregistered process before any repository operation; explicitly enrolled Browser only; package identity continuity once actual packaging is introduced; first import via picker and drop; empty/loading/failure state; search/grid/list; inspector revisions/hash/access caveat; new immutable version and historical byte-identical export; rename conflict/refresh; collections; service restart persistence; interrupted import cleanup; corruption export failure and transactional destination preservation; theme/titlebar/system buttons/keyboard/high-DPI; Settings no-update/error/available/download-progress/explicit restart states; installed old-to-new upgrade with unchanged repository IDs/content and renewed explicit Browser consent when hashes change.

Access inspector shows **real policy ID and revision**, the fixed local-owner context and new-item default-private semantics. The frozen API has no `getAccessPolicy`; it cannot enumerate current readers, so the UI explicitly says this rather than inventing a current-private result. Metadata properties are shown as returned; editing generated attributes is not offered.
