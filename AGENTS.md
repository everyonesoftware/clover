# Clover engineering instructions

Read `docs/architecture-proposal.md` and the applicable device contracts before changes. Clover currently focuses on native device networking. The Browser and storage engines were retired without a migration or data deletion.

## Boundaries

- `apps/windows/` contains the native C#/.NET WinUI Clover Service and its tests.
- `apps/android/` contains the native Kotlin Clover Service APK and its tests.
- `contracts/` owns shared device wire formats, verification rules and conformance vectors. Device identities, route verification and pairing decisions stay in the Services.
- `scripts/` contains non-Python build and validation tooling. No Python project code, tests or scripts.
- Never erase or migrate historical user data as part of retiring its code. Preserve linking, persisted pairing identities, release identities and installer behavior unless separately authorized.

## Workflow

Use this shared checkout. Preserve others' edits. Do not commit or push unless requested. Write failing behavior tests before implementation. Give parallel workers disjoint scopes and serialize builds sharing outputs. No emulator leases or host-wide serialization; use task-owned AVDs and explicit serials. Never stop another task's emulator or the shared adb server.

Use the component instructions for Windows .NET and Android Gradle/NDK. The NDK is only needed for Android's network-interface shim. Run the Windows harnesses and Android device validation as separate gates; runtime verification on each OS remains distinct from compilation.

Do not report native Windows runtime success from a Linux cross-build or Android hardware success from an emulator. Do not claim live pairing or mesh connectivity from fixtures. Preserve Windows native PRI generation and modern title-bar styling. Report update failures honestly.

Release automation entrypoint: `.github/workflows/ci.yml` (validate, Android, Windows, serialized release). Compare each platform against its last verified publication; preserve unchanged outputs and source identities. See `contracts/release-automation.md` and `docs/RELEASING.md` for exact inventory, signing requirements, native acceptance and local tests. Creation of the local workflow is not authorization to commit/push, create signing keys, configure secrets or publish. After any authorized push monitor GitHub Actions for the exact SHA to completion.

Keep a single GitHub Latest release link in the root README; release automation must not rewrite the README. Maintain the **Current downloads** table in the release description from verified platform inventories: independent platform versions, direct original asset/checksum links, all required installers and honest signing/availability caveats. Never copy or relabel unchanged outputs. See `docs/CURRENT-DOWNLOADS.md` for the read-only preview and serialized refresh policy; do not publish merely to preview.

## Windows approvals and unattended validation

- Preflight Windows work at task start: identify any required installer, firewall or network-policy change, live test peer, or interactive approval. Ask early for known approvals, with the executable, target, purpose, and scope. Distinguish Windows elevation, firewall consent, and Clover pairing approval; do not assume a networking failure is a firewall denial.
- Default to a standard-user build and the applicable loopback protocol and isolated WinUI harnesses. Require installed-app, real LAN or Tailscale, and two-device checks where the change or acceptance gate calls for them. Report fixture, installed-app, and live-peer evidence separately; a fixture does not replace a required live gate.
- If approval is unavailable, keep working on implementation and all independent checks. Report what passed and the exact blocked check and next action. For recurring prompts, record the prompt wording and executable without collecting credentials or pairing secrets.
- If the same inbound firewall prompt keeps recurring, prefer a dedicated test VM or spare PC with separately approved one-time setup: a stable, access-controlled executable location and rules limited to that executable, required ports and protocols, and the test network. Run routine builds and tests as a standard user. If ordinary users repeatedly hit the same prompt, consider a separately approved, narrowly scoped product setup step rather than elevating Clover during normal use.
- These rules do not authorize system changes. Do not disable UAC or the firewall, run Hermes or Clover as admin for routine work, grant broad exceptions, or bypass OS consent or either peer's Clover pairing approval.
