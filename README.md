# Clover

[Latest release](https://github.com/everyonesoftware/clover/releases/latest)

Clover connects devices through native Windows and Android apps.

## Current scope

Windows and Android support **Add Device** over LAN, including a matching code both devices must approve. A short-lived QR invitation can offer LAN and Tailscale endpoints. Android scans with its camera; Windows opens a QR image file. Paired devices verify and save routes independently and can request a hardware overview where supported. See the [peer enrollment](contracts/peer-enrollment.md) and [route recovery](contracts/route-recovery.md) contracts.

Development builds also include an opt-in [LAN mesh](contracts/lan-mesh.md). A Windows administrator can explicitly admit and remove members; Windows and Android members learn changes from a signed roster and can verify a direct LAN path. Local leave/reset does not erase ordinary pairings. The physical three-device test is still outstanding. There is no relay or automatic address recovery in this slice. An [equal-member mesh](contracts/lan-mesh-log.md) is planned, not implemented. See [application updates](contracts/application-updates.md) for each platform's updater.

The Browser and storage engines have been retired. Existing repository files are neither migrated nor deleted by this change, but this version does not open or export them. If you need to export existing content, use a compatible older build first. Do not clear app data or uninstall an Android Service to update it. The older Storage product and Clover have different Windows installer and Android package identities; installing Clover does not migrate Storage's state.

## Architecture and contracts

- [Current architecture and mesh direction](docs/architecture-proposal.md)
- [Threat model and boundaries](docs/threat-model.md)
- [Mesh acceptance checklist](docs/acceptance.md)
- [Validation boundaries and historical evidence](docs/validation.md)
- [CI, installers and release activation](docs/RELEASING.md)
- [Installed toolchain evidence](docs/toolchains.md)

## Build and validate

### Android

```sh
cd apps/android
bash build-update-fixtures.sh
bash gradlew :service:testDebugUnitTest :service:lintDebug :service:assembleDebug :service:assembleDebugAndroidTest --console=plain --max-workers=2
# Only on a device/emulator explicitly owned for this task:
bash validate-device.sh <owned-serial>
```

The debug product is `service/build/outputs/apk/debug/service-debug.apk`; the instrumentation APK is a fixture, not a deliverable.

See [Android instructions](apps/android/README.md) and its [validation record](apps/android/VALIDATION.md).

### Windows

On native Windows with .NET 10 and the Windows build tools/SDK:

```powershell
./apps/windows/build.ps1
```

See [Windows instructions](apps/windows/README.md). Native PRI generation, tray and Devices behavior, and installation are separate Windows gates.

## Development conventions

Read [AGENTS.md](AGENTS.md). Use this shared checkout, preserve uncommitted work, and do not commit or push without authorization. Every reported runtime result must come from the actual implementation. Platform build outputs remain ignored; source control is not a binary release feed.
