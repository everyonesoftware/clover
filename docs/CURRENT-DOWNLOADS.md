# Current platform downloads

The root README links to GitHub Latest. The newest stable numeric Clover release description contains the generated **Current downloads** table. Windows and Android are resolved independently from verified published platform inventories, not from whichever assets happen to be attached to GitHub Latest. Unchanged platforms retain their original release URLs, versions and source identities. Discovery never rebuilds, copies or relabels binaries.

## Source of truth

`scripts/current-downloads.mjs` uses the existing Clover release contract and paginated GitHub release/asset discovery. Only stable, non-draft `v0.1.N` releases are eligible. A platform requires its complete manifest-backed inventory, valid source/tag identity and matching published size/digest metadata. Malformed published manifests fail closed rather than silently substituting an older release. Publishers remain responsible for actual payload-byte verification; a download table is not additional native runtime acceptance or an in-app update feed.

- **Windows x64:** the original installer and its SHA-256 sidecar. Windows installers are unsigned; unknown-publisher/SmartScreen warnings are expected.
- **Android:** new releases provide one release-key-signed Clover APK and the platform SHA-256 inventory. It updates the existing Clover Service package in place. Older verified releases retain both original APK links until superseded by a new Android publication.
- An unpublished platform is explicitly marked unavailable. Clover's approved initial scope has no web client; there is no invented web download.

These are early local-storage releases. Pairing, replication, distributed acceptance and in-app automatic updating are not implied by a published installer. The tooling also reads historical Storage manifests without renaming the downloads. New Clover package IDs require a separate install; see [moving from Storage to Clover](../README.md#moving-from-storage-to-clover) before removing a service with local data.

## Read-only preview

From the checkout, with authenticated `gh` available:

```sh
node scripts/current-downloads.mjs --repository everyonesoftware/clover --output-directory "$TMPDIR/clover-download-preview"
```

Preview writes `downloads.json` and `release-notes.md` locally. It does not read or update the README or change GitHub.

## Automated refresh

The existing `.github/workflows/ci.yml` refreshes only the release-description table in its serialized final `release` job after platform publication. Main-branch no-op/docs-only runs can repair a stale table without creating a new binary release. There is no extra push-triggered workflow or platform rebuild solely to update the table. The same release-publication lock covers publisher and refresh writes. Other visible active main CI runs defer refresh; the owning run is excluded only after its platform dependencies have finished. A later main run retries deferred work.

A deliberate live refresh requires separate authorization because it edits a release description:

```sh
node scripts/current-downloads.mjs --repository everyonesoftware/clover --publish
```

Do not run `--publish` merely to preview the table. Do not rerun pre-change workflow revisions to refresh it: those revisions still contain the old README writer.

## Preservation and concurrency limits

The updater replaces only the managed block and preserves surrounding release prose. If there are no markers, it prepends the block; duplicate or broken markers are rejected. Release notes are read back before success is reported; idempotent reruns avoid unnecessary changes. Asset contents, source identities, release titles, draft/prerelease flags and Latest policy are not edited by table refresh.

All automated writers must share `storage-release-publication`; the lock name stays unchanged so a rerun of a pre-rebrand workflow cannot publish concurrently. Do not overlap manual CLI refreshes with CI. **Do not edit release descriptions manually while a refresh is running.** A fresh pre-PATCH read rejects observable changes and post-PATCH readback verifies the result, but release-body GET/PATCH is not atomic against a human edit between requests. Do not claim a supported release-body compare-and-swap or invent `If-Match` guarantees. A later run can repair partial completion, but cannot recover an undetected overlapping manual edit.

## Validation

```sh
node --test tests/current-downloads.test.mjs tests/release.test.mjs tests/ci-workflow.test.mjs
```

Tests use disposable fixtures for write paths. Live previews are read-only. No native rebuild, emulator or Windows runtime claim is needed for a documentation-table change; existing platform publication gates remain separate.
