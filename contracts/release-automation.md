# Release automation integration contract

This task adds one Music-pattern CI workflow without committing/pushing the currently uncommitted application. Music is read-only reference material. New tooling uses Node, PowerShell and existing platform build tools, not Python.

## Pipeline

Single `.github/workflows/ci.yml`: `validate`, `android`, `windows`, `release`. One build job per platform; platform builds run in parallel after shared validation. PRs validate/build but never publish or read release signing secrets. Main pushes and manual main dispatch publish successful selected platform outputs via one serialized final job. Selection compares source inputs against each platform's last verified publication, not the preceding push. Unchanged outputs remain in their original release with original version/source identity; never copy/relabel/rebuild just to fill a new release. Manual component choices: auto/all/android/windows; all/android/windows force chosen platform(s). Docs-only no-op pushes produce no release.

## Version and manifest API owned by parent

`node scripts/release.mjs version [--github-output PATH]` derives `count`, `version=0.1.<count>`, `tag=v0.1.<count>`, and `sha` from a full, committed Git history. Refuse unborn/shallow history and count outside 1..65534. Application binaries and manifests use the derived release version.

`node scripts/release.mjs manifest --platform android|windows --directory PATH` validates actual output names, derives current source identity, writes platform SHA256SUMS and `clover-<platform>-release.json`. Publication revalidates local bytes, source/tag, exact platform inventory, and verifies downloaded remote bytes after writes.

Manifest schema: `{schemaVersion:1,platform:"android"|"windows",version:"0.1.N",count:N,tag:"v0.1.N",sourceCommit:"<40 lowercase hex>",signing:"release-key"|"unsigned",files:[{name,bytes,sha256}]}`. Files lists every platform payload plus its platform checksum file, excluding the manifest itself. Flat names only; no paths, links, duplicates or arbitrary files. Sidecar and sum files use lowercase SHA256 and two spaces before filename.

## Android owned outputs

`dist/android/Clover-0.1.N.apk`
Parent generates `Clover-android-SHA256SUMS` and `clover-android-release.json`.

The APK is the existing Clover Service application (`com.everyonesoftware.clover.service`), signed with its existing release key so it can upgrade in place. The Browser is no longer built. Existing releases with two APKs are immutable and remain readable as historical baselines; new Android publication requires the single-APK inventory. CI reads the existing `STORAGE_KEYSTORE_BASE64`, `STORAGE_KEYSTORE_PASSWORD`, `STORAGE_KEY_ALIAS`, and `STORAGE_KEY_PASSWORD` GitHub secrets and maps them to the corresponding `CLOVER_*` build variables. Never reuse Music's identity or substitute debug signing. Missing secrets on a release-producing job must give a clear error and fail closed. Do not generate or publish private signing keys unless separately authorized. Gradle property `cloverCommitCount` sets the release versionName/versionCode. First local developer build without history may retain 0.1.0/code1, but release builds require a positive explicit/derived committed count and complete signing configuration.

Android Gradle builds the Kotlin Service and compiles its network-interface shim with the NDK. The Android job owns unit/lint/build and instrumented checks. Windows executes its pairing, tray and updater tests before packaging.

## Windows owned outputs

Under `dist/windows/`:

- `CloverWindows-0.1.N-win-x64-Setup.exe`
- `CloverWindows-0.1.N-win-x64-Setup.exe.sha256`
- `CloverWindows-0.1.N-win-x64-full.nupkg`
- `releases.win-x64.json`
- `assets.win-x64.json`
- `RELEASES-win-x64`

Parent generates `Clover-windows-SHA256SUMS` and `clover-windows-release.json`.

Use Velopack 1.2.161 and retain the `CloverWindows` package identity. The Windows build ships Clover (`Clover.Service.exe`) as its main executable, without Clover Browser or a storage engine. Include the self-contained WinUI/.NET payload and `resources.pri`. Validate recursive payload inventory rather than merely feed hashes. The native Windows gate must install the package, open the real Clover popup and Devices view, and verify uninstall with the service initially running. Refuse publication on smoke failure and retain evidence with a hard timeout. Auto-apply remains disabled.

The installed Service needs no Browser enrollment or storage IPC. Preserve the local, installation-scoped shutdown path required by update/uninstall and do not weaken pairing approval or network scope checks. Run installer acceptance only against the task-installed app on an isolated runner.

Settings update behavior is specified in [application updates](application-updates.md); packaging a feed alone does not prove the flow. Preserve pairing state and historical user data on Windows across updates, uninstall and lifecycle cleanup; test-owned temporary data only. No legacy Inno/MSIX migration is involved. Native installed-upgrade acceptance is separate from compilation and portable updater tests.
