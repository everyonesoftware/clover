# Clover engineering instructions

Read `docs/architecture-proposal.md` and `contracts/first-slice.md` before changes. The user approved the proposed stack, initial Windows metadata coordinator limitation, and explicitly authorized offline pin reads with delayed remote revocation. Approval does not mean those features have been implemented.

## Boundaries

- Windows and Android each own a service-private repository engine (C# and Kotlin respectively). Browser processes never call either engine.
- `apps/windows/` contains native WinUI Browser, logical client and separate Windows service.
- `apps/android/` contains separate native Browser/service APKs and the Binder logical client.
- `contracts/` owns logical semantics, cross-platform records, the repository schema and shared conformance vectors. The service-private repository command envelope is not an application protocol.
- `scripts/` contains non-Python build and validation tooling. No Python project code, tests or scripts.
- Browser clients never read repositories, choose data stores, supply trusted identities, or implement replication.
- ItemVersions are immutable. AccessPolicies are independently revisioned and govern historical reads. Policies are desired state; Placement is verified observed state.
- Application capabilities and current Item policy are enforced by services/core, not merely UI.

## Workflow

Use this shared checkout. Preserve others' edits. Do not commit or push unless requested. Write failing behavior tests before implementation. Give parallel workers disjoint scopes and serialize builds sharing outputs. No emulator leases or host-wide serialization; use task-owned AVDs and explicit serials. Never stop another task's emulator or the shared adb server.

Use the component instructions for Windows .NET and Android Gradle/NDK. The NDK is only needed for Android's descriptor and network-interface shim. Run both repository implementations against the same `contracts/repository-vectors.json` before changing repository semantics. Run the Windows integration executable and Android device validation as separate gates; runtime verification on each OS remains distinct from compilation.

Do not report native Windows runtime success from a Linux cross-build or Android hardware success from an emulator. Do not present test fixtures as production Items or claim pairing/replication before real two-device GUI verification. Preserve Windows native PRI generation and modern title-bar styling. Settings update checking must be honest until release artifacts/feed are implemented.

Release automation entrypoint: `.github/workflows/ci.yml` (validate, Android, Windows, serialized release). Compare each platform against its last verified publication; preserve unchanged outputs and source identities. See `contracts/release-automation.md` and `docs/RELEASING.md` for exact inventory, signing requirements, native acceptance and local tests. Creation of the local workflow is not authorization to commit/push, create signing keys, configure secrets or publish. After any authorized push monitor GitHub Actions for the exact SHA to completion.

Keep a single GitHub Latest release link in the root README; release automation must not rewrite the README. Maintain the **Current downloads** table in the release description from verified platform inventories: independent platform versions, direct original asset/checksum links, all required installers and honest signing/availability caveats. Never copy or relabel unchanged outputs. See `docs/CURRENT-DOWNLOADS.md` for the read-only preview and serialized refresh policy; do not publish merely to preview.

## Windows approvals and unattended validation

- Preflight Windows work at task start: identify any required installer, firewall or network-policy change, live test peer, or interactive approval. Ask early for known approvals, with the executable, target, purpose, and scope. Distinguish Windows elevation, firewall consent, and Clover pairing approval; do not assume a networking failure is a firewall denial.
- Default to a standard-user build and the applicable loopback protocol and isolated WinUI harnesses. Require installed-app, real LAN or Tailscale, and two-device checks where the change or acceptance gate calls for them. Report fixture, installed-app, and live-peer evidence separately; a fixture does not replace a required live gate.
- If approval is unavailable, keep working on implementation and all independent checks. Report what passed and the exact blocked check and next action. For recurring prompts, record the prompt wording and executable without collecting credentials or pairing secrets.
- If the same inbound firewall prompt keeps recurring, prefer a dedicated test VM or spare PC with separately approved one-time setup: a stable, access-controlled executable location and rules limited to that executable, required ports and protocols, and the test network. Run routine builds and tests as a standard user. If ordinary users repeatedly hit the same prompt, consider a separately approved, narrowly scoped product setup step rather than elevating Clover during normal use.
- These rules do not authorize system changes. Do not disable UAC or the firewall, run Hermes or Clover as admin for routine work, grant broad exceptions, or bypass OS consent or either peer's Clover pairing approval.
