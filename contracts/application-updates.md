# Application updates

## Scope and delivery

Within the same app identity, updates replace application binaries, not pairing state or historical user data. Clover Devices Settings on Windows and Android own the user-facing flows. Update transport is independent of peer credentials. There is no background auto-install or downgrade.

The first Clover installation is not an update to Storage. The Storage updater does not offer Clover packages, and Clover does not adopt Storage's private state or permissions. Never instruct users to uninstall or clear Service data to update. Debug-to-release signing changes cannot be made into in-place updates by this feature.

Implementation, compilation, emulator exercise, native Windows upgrade acceptance, physical-phone acceptance and publication are separate evidence gates. A working local implementation is not yet a published update.

## Release selection

- Read the public `everyonesoftware/clover` release inventory, with explicit bounded pagination. Do not assume GitHub Latest has both platforms.
- Ignore drafts and prereleases. Compare platform versions numerically, not lexically or by publication time.
- A platform is published only when its platform-specific manifest is present. Missing platform markers permit searching older releases; corrupt present publication metadata is an error, not permission to report up-to-date.
- Bind selected platform metadata and downloads to their original release. Preserve unchanged platforms' independent versions and source identities.
- Reject malformed/duplicate inventory, unsafe filenames, unexpected download origins, mismatched versions and incomplete platform payloads. Surface network, rate-limit and integrity failures honestly.

## Windows

Use the pinned Velopack SDK and `CloverWindows` package identity. The Windows Devices window shows the shared Current Version panel. **Check for updates** remains available for a manual check or retry. **Download update** and **Restart and install** require separate explicit actions. Keep startup auto-apply disabled. Only enable install after a verified download. Preserve installation-scoped shutdown, pairing state and historical data across updates. Uninstalled development builds must not contact the feed or claim that an update can be applied.

The public feed and full package already form part of Windows release output; Settings must use actual native update APIs rather than launch a browser to the installer. The installed version display must come from build/installation metadata, not the old hardcoded local-slice label.

## Android

The product APK is `com.everyonesoftware.clover.service`. Discover the manifest-backed Android publication, download into application-private staging with bounded transfer and progress, and validate byte length and SHA-256 before installation. Check the archive package ID, version code and signing certificate against the installed identity before handing the payload to Android. Historical releases with two APKs remain immutable but do not add a second package to the current update flow.

Use Android's package installer and user confirmation; never silently approve its prompts. Keep the existing Service package identity, signer and private data. Reject downgrades, certificate mismatch and unrelated packages. Verify staged updates before reuse and resolve the installed version rather than inferring it from the offered release.

## Settings presentation and change history

Native Settings distinguishes the installed version from any offered version. Where change history is displayed, the offered update provides an initially collapsed **What’s new** disclosure. Check, download and installation actions remain explicit.

Change history is loaded on demand, independently of package downloads. Its endpoints
are the installed platform's source identity and the offered platform manifest's
`sourceCommit`, not a guessed version/tag comparison or the release-description body.
Windows uses assembly informational source metadata. Android embeds a source only
for matching clean committed release inputs supplied by `cloverSourceCommit`; older
release installations may resolve their existing publication manifest. Development
and explicitly unknown source identities must remain unavailable rather than describe
another build's history.

Compare and per-commit file responses are bounded and explicitly paginated. The
complete range, endpoints and ancestry must agree before presenting a change count.
Summaries group Improvements and Fixes, omit empty groups, and remove mechanical
subject prefixes without inventing claims. Exclude documentation, CI or other-platform
changes only when their complete changed-file set proves them irrelevant; retain
mixed/shared changes and consider both paths of a rename. Optional Commit details
retain all original subjects, hashes and the exact source range.

Loading, unavailable/retry and confirmed-empty history are distinct. A failed or
truncated history request cannot become a zero-change claim, disable an otherwise
valid download, or overwrite notes belonging to a replacement offer. Check, download,
verification and explicit platform installation remain separate states; no mockup
versions, calibration controls or simulated installer actions belong in production.

## Verification requirements

Test platform-specific selection with releases containing only the other platform, pagination, no update, rate/network errors, malformed publications, integrity failures and downgrade attempts. Test download/install state transitions and concurrent action refusal where supported, not only helper parsing. Native acceptance must exercise actual Settings and OS installation, including pairing-state continuity; fixture packages and mocked responses must be identified as tests rather than production releases.
