# Clover

<!-- current-downloads:start -->
## Current downloads

Choose your platform. Each platform keeps its newest verified manifest-backed publication; versions may differ.

| Platform | Version | Download | Status |
| --- | --- | --- | --- |
| Windows x64 | 0.1.70 | [Installer (.exe)](https://github.com/everyonesoftware/clover/releases/download/v0.1.70/CloverWindows-0.1.70-win-x64-Setup.exe) · [SHA-256](https://github.com/everyonesoftware/clover/releases/download/v0.1.70/CloverWindows-0.1.70-win-x64-Setup.exe.sha256) | Unsigned; Windows may show an unknown-publisher/SmartScreen warning. |
| Android | 0.1.67 | [Service APK](https://github.com/everyonesoftware/clover/releases/download/v0.1.67/Clover-Service-0.1.67.apk) · [Browser APK](https://github.com/everyonesoftware/clover/releases/download/v0.1.67/Clover-Browser-0.1.67.apk) · [SHA-256](https://github.com/everyonesoftware/clover/releases/download/v0.1.67/Clover-android-SHA256SUMS) | Install Service first, then Browser. Signed with the release key. |

Verify SHA-256 checksums before installation. Unchanged platforms retain their original release, version and source identity. These downloads are not an in-app update feed.
<!-- current-downloads:end -->

The tables refresh automatically after publication. See [current download discovery](docs/CURRENT-DOWNLOADS.md) for preview commands and refresh behavior.

### Moving from Storage to Clover

Clover has new Windows installer and Android package IDs. Install Clover separately (on Android, install Clover Service before Clover Browser). It does not upgrade a Storage installation in place or automatically carry over its repository, settings, app grants, or device pairings. Keep the old installation until you have exported and verified the content you need; uninstalling the old Android Service removes its private data. The current-downloads table continues to link to the original, unmodified assets until each platform publishes a Clover build.

A native Windows/Android storage platform in development. Applications address logical Items, immutable ItemVersions and Collections through a device service—not filesystem repositories or other devices.

## Current scope

The initial local vertical slice contains:

- Service-local C# and Kotlin repository engines with the same SQLite schema and conformance cases: stable device/Data Store identities, streamed SHA-256 ingestion, immutable versions, optimistic revisions and independent AccessPolicies.
- Separate native Windows service, logical C# client and WinUI Browser.
- Separate Android service and Compose Browser APKs with authenticated Binder IPC and a Kotlin client.
- Local import, browsing, generated Attributes, version history, retrieval and reference-based Collections.
- Shared tests of real repository behavior, plus platform tests for service transport, denied callers and process restart.

This is **not yet the distributed first release**. Windows and Android support coordinator-free **Add Device** discovery over LAN. When LAN discovery or connectivity is blocked, a short-lived **Add Device** QR can offer both LAN and Tailscale endpoints, and the scanner can try Tailscale if LAN is unreachable. Android scans with its camera; Windows opens a QR image file. After both devices confirm the pairing code, each automatically verifies and saves its own outbound LAN and eligible Tailscale routes. This does not backfill existing pairings or discover unpaired devices over Tailscale. Legacy QR and manual compatibility flows remain separate. See the [peer enrollment contract](contracts/peer-enrollment.md).

Pairing establishes device trust only: cross-device metadata, replication, placement planning, pinning and saved Queries are not implemented. See [application updates](contracts/application-updates.md) for the update flow and its acceptance boundaries. Linux compilation is not Windows runtime verification, and Android emulator tests are not physical-phone acceptance.

The Windows service denies unapproved clients by default. Installed first-party Browser consent and explicitly hash-pinned development enrollment are documented in the Windows README. Android product APKs use the development signing certificate in debug builds; published product APKs use the separate Clover release key. No test Items are seeded into production startup.

## Architecture and contracts

- [Approved architecture](docs/architecture-proposal.md)
- [Initial integration surface](contracts/first-slice.md)
- [Threat model and boundaries](docs/threat-model.md)
- [Original first-release acceptance checklist](docs/acceptance.md)
- [Integrated validation and current limits](docs/validation.md)
- [CI, installers and release activation](docs/RELEASING.md)
- [Installed toolchain evidence](docs/toolchains.md)

Browser processes never access Data Store internals or choose physical placement. Only Services construct trusted actors or pass private paths to their repository engines.

## Build and validate

Run the shared repository scenarios against the Windows engine from the repository root:

```sh
node scripts/test-repositories.mjs
dotnet run --project apps/windows/Clover.Tests -c Release
```

The Android instrumentation suite below runs the same repository scenarios against Android's real SQLite implementation. No Rust toolchain is required; Gradle uses the Android NDK only for the Service's descriptor/interface shim.

### Android

```sh
cd apps/android
bash gradlew :service:testDebugUnitTest :service:lintDebug :service:assembleDebug :service:assembleDebugAndroidTest \
  :browser:testDebugUnitTest :browser:lintDebug :browser:assembleDebug :browser:assembleDebugAndroidTest \
  :denied:assembleDebug :denied:assembleDebugAndroidTest --console=plain --max-workers=2
# Only on a device/emulator explicitly owned for this task:
bash validate-device.sh <owned-serial>
```

Install `service/build/outputs/apk/debug/service-debug.apk` before `browser/build/outputs/apk/debug/browser-debug.apk`. Both must have the same signing identity. The `denied` APK and all androidTest APKs are test fixtures, not product deliverables.

See [Android instructions](apps/android/README.md) and its [validation record](apps/android/VALIDATION.md).

### Windows

On native Windows with .NET 10 and the Windows build tools/SDK:

```powershell
./apps/windows/build.ps1
# Explicit development-only enrollment; read the documented security boundary first.
./apps/windows/start-development.ps1 -EnrollDevelopmentBrowser
```

See [Windows instructions](apps/windows/README.md). Native PRI generation, pickers/drop, title-bar behavior and installation are separate Windows gates.

## Development conventions

Read [AGENTS.md](AGENTS.md). Use this shared checkout, preserve uncommitted work, and do not commit or push without authorization. Every reported runtime result must come from the actual implementation. Platform build outputs remain ignored; source control is not a binary release feed.
