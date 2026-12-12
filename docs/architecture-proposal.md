# Clover architecture

## Current scope

Clover has one native Service on each platform: C#/.NET and WinUI on Windows, Kotlin on Android. Services own device identity, LAN discovery, approval, verified LAN routes, [peer health](../contracts/peer-health.md), device overviews and updates. [Peer enrollment](../contracts/peer-enrollment.md) and [route recovery](../contracts/route-recovery.md) are pairwise; discovery and shared address hints do not grant trust.

The Browser, storage engines and their local application APIs are retired. Existing user data is not migrated, cleaned up or opened by the networking-only app. Installer/package identities and device pairing state remain distinct from the retired storage implementation.

[Automatic peer introductions](../contracts/paired-device-transitivity.md) replace the experimental [admin-signed LAN mesh](../contracts/lan-mesh.md). Current ordinary role-free pairing links are the roots of a graph derived from signed direct-pair statements; no old mesh data is reused. Devices can appear before their paths verify. A direct mutually authenticated check does not require the introducer to be online once both endpoints have learned the graph. See [acceptance](acceptance.md) for the remaining physical gate.

## Historical storage proposal

The remainder records earlier design decisions, not current code or a specification to build. Dan approved service-local C# and Kotlin repository engines over the earlier Rust core, and authorized owner-approved offline pin reads with delayed remote revocation. The later peer-to-peer decision superseded the original Windows metadata coordinator. The original local contracts are available in Git history.

## Scope and environment

The supplied engineering brief is the product specification. The initial product has native Windows and Android Clover Browser clients, independent device services, and no required cloud service. A web client is not part of the requested initial demonstration.

At the time of the proposal, the original checkout had an unborn `main` branch and no application files. The toolchain and published-artifact state have changed since then; see [toolchain evidence](toolchains.md) and the [latest release](https://github.com/everyonesoftware/clover/releases/latest).

Music's Windows implementation uses WinUI, `ExtendsContentIntoTitleBar`, `SetTitleBar`, and caption colors. Reuse its native title-bar approach, not a web wrapper.

## 1. Proposed architecture

```text
Windows Clover Browser                Android Clover Browser APK
  C# / WinUI 3                           Kotlin / Compose
          |                                       |
  C# logical client SDK                  Kotlin logical client SDK
          | named pipe                            | Binder / AIDL + file descriptors
          v                                       v
Windows Clover Service                Android Clover Service APK
  C# repository engine                    Kotlin repository engine
          |                                       |
  Local SQLite + private files            Local SQLite + private files

Device services <====== authenticated TLS device protocol ======> device services
```

In that design, Browser processes did not call a repository engine, read its database, handle peer credentials, or choose blob paths. Each Service owned its engine and repository, alongside native IPC, OS identity, networking, and lifecycle integration. The two engines shared a repository contract and conformance scenarios.

## 2. Technology recommendation and alternatives

- Windows: C# on .NET 10, WinUI 3, a separately running per-user service process, and a C# client library. No LocalSystem privilege requirement for the first release. Installer and startup registration must make the service independently startable and observable.
- Android: Kotlin, Jetpack Compose, a separate service APK and Browser APK, Binder/AIDL, and file-descriptor streaming. The service's sandbox owns the repository; its UI owns pairing and application-grant approval. The Browser requests logical operations only.
- Repository: C# on Windows and Kotlin on Android, using the same SQLite schema and conformance fixtures. This removes the cross-compiled repository library and its FFI build path. Android's unrelated descriptor/interface shim remains native for the older APIs it supports.
- Persistence: SQLite with foreign keys, migrations, transactions, explicit durability settings, and optimistic entity revisions; private content-addressed SHA-256 blob storage. SQLite's transaction does not include arbitrary filesystem blob writes, so recovery is a first-class subsystem.
- Contracts: versioned JSON Schema for logical request/response records, structured Query AST, event envelopes, and shared conformance fixtures. C# and Kotlin SDKs use native transports. TypeScript is appropriate for contract tooling and a future SDK; it need not run inside either native service.
- Device protocol: separate, versioned control messages and bounded content streams over an established TLS implementation. No custom cryptographic primitives.
- Tradeoff: each platform implements the authorization, integrity, and recovery rules, so conformance runs on both. Add repository behavior changes and bug regressions to the shared contract and fixture suite, not just one platform's local runner.

## 3. Proposed repository structure

```text
apps/windows/                 WinUI Browser, client SDK, platform service host
apps/android/                 Browser APK, service APK, client SDK
contracts/                    repository schema/fixtures, logical APIs, peer protocol
tests/                        shared and cross-process tests
  conformance/                shared behavioral vectors
  integration/                IPC, restart, transfers, two-service scenarios
  acceptance/                 GUI evidence and release checklist
docs/                         architecture, threat model, protocol, decisions
scripts/                      non-Python build and validation tooling
.github/workflows/            one eventual push workflow
```

Only create directories as real code or documentation arrives. No placeholder platform applications. Do not commit or push without authorization. The future push workflow has one build job per platform plus shared validation/final publication if needed; unchanged platform publications retain their verified source identities.

## 4. Core entity relationships

- `CloverNetwork`: if needed, a stable authorization scope identifier, not the identity of a first device or a holder of authority. No coordinator or required central service.
- `Device`: stable cryptographic identity, platform/capabilities, trust state. Connectivity is observed separately, not a claim a remote caller can assert.
- `DataStore`: stable random ID and medium identity where available, associated with a device. A mount/path is a mutable service-private binding. A missing medium must not silently become a new empty store with the old identity.
- `ApplicationIdentity` and `ApplicationGrant`: OS-bound app identity and independently mutable operation capabilities.
- `Item`: stable ID, name/content type, properties, current-version reference, independent AccessPolicy reference, revision, timestamps, deletion state.
- `ItemVersion`: immutable ID, Item ID, blob hash/length, verified content metadata, creator and creation timestamp. Unique version IDs remain distinct even when content hashes coincide.
- `AccessPolicy`: separate ID, owner, grants, revision. New Items get owner-private policies; owner-private content can replicate to that owner's trusted devices without becoming public.
- `PolicySet`: independent mutable replication, locality, encryption, retention categories; references can target Items, Collections, or Queries. Unsupported requirements return explicit unsupported states, never false compliance.
- `Collection` and `CollectionMembership`: many-to-many membership; deleting a Collection never deletes its Items.
- `SavedQuery`: name, versioned structured condition tree, revision. Query evaluation always intersects with caller authorization.
- `Placement`: version ID, Data Store ID, verification state and evidence timestamp. Device reachability and current availability are separate from last verification.
- `Transfer`: durable resumable work state, expected hashes/length, offsets/chunks, attempts and errors.
- `AuditEvent` and `OutboxEvent`: transactional operation record and durable propagation cursor.

Properties are user-editable metadata. Attributes are generated by the service. Content type validation and hashing happen at ingestion; client-provided values are not blindly promoted to verified attributes.

## 5. Logical application API outline

Each operation receives an authenticated service-side caller context, never a trusted `appId` supplied in a request body.

- Items: create, get, list/search, patch metadata with expected revision, tombstone.
- Uploads: begin, stream, inspect progress, commit, cancel. Commit supports new Item or new immutable ItemVersion with expected Item revision.
- Versions: list, get metadata, read content by version ID. Historical reads evaluate the Item's current AccessPolicy.
- Properties/Attributes: patch properties with revision; read service-generated attributes.
- Access: read/update policy with expected policy revision; list audit changes.
- Policies: read/update desired state; inspect satisfaction and reasons for degradation.
- Collections: create/update/delete, add/remove membership, list contents, manage policies.
- Queries: create/update/delete, execute structured filters, save/name definitions.
- Locality: pin/unpin Item, Collection or Query results to a device ID, never a Data Store/path. Define precedence as the union of required localities plus the strongest required replica count. Conflicts are unsatisfied requirements, not silent weakening.
- Devices: list registered identities and observed connectivity/capabilities.
- Diagnostics: enumerate store health, transfer queue, actual placement and service status, with separate administrative capabilities.
- Events: subscribe from durable cursor; bounded replay; explicit resnapshot-required result after cursor expiry. Delivery is at least once and consumers deduplicate event IDs.

All mutable entities use revision preconditions. Request IDs provide mutation idempotency. Errors distinguish denied, missing, stale revision, offline authority, unsupported policy, unavailable content, invalid definition and integrity failure. Listings use bounded pages. Large content never rides inside JSON or Binder transactions.

## 6. Process and application authorization

### Windows

Use explicitly secured, local-only named pipes; reject remote clients. Pipe ACLs are an OS-user boundary, not sufficient app authorization. Verify connection-derived process/token/package identity and bind it to a user-approved enrollment and capabilities. Prefer packaged application identity for the first client. Do not treat executable paths, request-supplied names, or possession of the OS user account as independent application identity. Specify enrollment/update identity continuity and test spoofing before exposing third-party registration. Unpackaged third-party applications are unsupported until a credible identity mechanism is implemented.

A per-user full-trust Windows process cannot be presented as protection against an administrator or every malicious process running with the same user's unrestricted powers. The threat model must state this limitation.

### Android

Capture Binder calling UID before switching threads or clearing identity; resolve package/signing identity and consult stored grants on every operation. Never accept a package name alone as authentication. Separate APKs do not use shared UID or shared repository files. Export only the deliberate IPC surface; service-owned user consent establishes app grants. Descriptor-based transfers remain bound to caller identity and authorization. Service-owned approval UI cannot be replaced by the requesting app's consent assertion.

The service is bound while clients are active, persists durable jobs, and uses appropriate scheduled work and user-visible foreground transfer execution. Do not promise a permanently running unrestricted Android daemon or instant replication while Android has suspended it. The foreground two-device demonstration is the initial timing guarantee.

## 7. Pairing, communication and authority

### Pairing (target)

The current [enrollment](../contracts/device-pairing.md) and [trusted connections](../contracts/device-connections.md) contracts describe the legacy implementation. The new protocol must preserve existing pins and saved routes without widening trust, changing a pinned identity, or treating old enrollment as data access.

1. On Windows and Android, **Add Device** starts LAN discovery and can receive requests while the screen stays open if scoped listening is available. Show local pairing addresses and port and a live list of other devices with their observed discovery methods. Discovery never establishes trust.
2. The device that requests pairing is the initiator; the other is the receiver. Resolve simultaneous requests to one attempt. Both Services display the same short code bound to the encrypted session and candidate identities, and both require explicit approval. Neither role survives pairing.
3. Save peer identity pins only after both approvals. Close or expire offers and reject replays. If the final save cannot be confirmed on both peers, distinguish that outcome from both successful pairing and ordinary cancellation; do not replay it automatically.
4. After enrollment, automatically verify available supported routes in both directions against the saved peer pins. Save only verified routes. Route failure does not imply trust failure. Pairing is not transitive and does not grant file or metadata access.

Keys remain in service-owned platform-protected storage. Revoking a device removes its protocol access; deleting already exported plaintext is not promised. Discovery uses authenticated connection/heartbeat observations, LAN hints and explicit fallback connection hints. LAN multicast never establishes trust. No cross-NAT availability or cloud relay is promised for release one.

### Decentralized metadata (target)

There is no designated coordinator or global write sequence. Services exchange authenticated, authorized changes directly over verified peer routes. No particular device has to be online; remote bytes still require a reachable, authorized replica. A paired device key authenticates the peer but does not by itself establish an owner principal, application capability, or grant to an Item.

Peers can record authorized local edits durably without claiming other devices have seen or accepted them. The sync contract must distinguish retries, causal successors and concurrent edits, and converge regardless of delivery order. Merge independent edits, retain competing immutable file versions, and surface conflicts without using wall-clock order to discard a version. Authorize incoming changes rather than trusting a peer's assertion of authority. A stale or concurrent grant must not undo a revocation; any later regrant must be explicit, authorized and account for that revocation. Offline reads of verified pins remain subject to the decision below.

### Replication

Plan against desired count, distinct devices and required locality; place verified version replicas without application-chosen stores. Transfer into private staging, checkpoint progress, verify final SHA-256 and length, atomically publish the blob, then transactionally publish complete metadata/placement plus outbox event. Never expose staging content as complete. Retry uses existing verified blobs and durable transfer state; hash presence does not grant access. Query and Collection locality reconciliation is durable and reacts to membership/metadata changes.

Startup recovery handles filesystem publication succeeding before metadata commit (recoverable orphan), never the reverse (complete metadata referencing missing content). Garbage collection is conservative, reference-aware and separated from publication. Crash tests must cover every boundary. Report policy satisfaction separately from historical replica verification and present reachability; an offline replica is not automatically lost, and an online device is not proof of correct bytes.

## 8. Integrity, access revocation, and explicit decision gate

A disconnected device cannot learn a revocation that happened elsewhere. Consequently these two promises cannot both be unconditional:

- always read pinned content while disconnected;
- immediately enforce a new remote AccessPolicy against every read everywhere.

The approved model is owner-authorized offline reads of verified pins with clearly disclosed delayed remote revocation. Apply a learned revocation to authorization state and check current policy on reads, including historical versions. Do not introduce time-based pinning as a workaround. Transfer streams require defined revocation checkpoints; previously delivered bytes and external file exports cannot be recalled.

## 9. Implementation roadmap and acceptance gates

0. Run shared repository conformance on both real engines. Pin tested tool/dependency versions, not floating latest versions.
1. Local Windows vertical slice: C# engine, migrations, identity, one Data Store, transactional import/versioning, secure local client, real WinUI drag/drop, browsing, preview and export. Verify actual GUI and restart persistence.
2. Android local slice: dedicated service APK, authenticated Binder SDK, native Browser, file picker/import/export, collections and offline repository restart tests. Verify on an owned emulator and then a physical phone.
3. Network slice: unified native Add Device and confirmations, mutually authenticated peer routes, durable decentralized metadata propagation, verified bidirectional transfer, placements, and interrupted-transfer retry. Verify pairing in both directions on Windows and Android. Use three devices to demonstrate operation without a required hub, no implicit transitive trust, and reconnection after concurrent edits and revocation.
4. Abstractions: full inspectors, properties/attributes, collections, structured Queries, independent AccessPolicies, replication/locality policies and Item/Collection/Query pinning.
5. Hardening: denied-app tests; current/historical revocation tests under the approved model; concurrent revisions; corrupt/interrupted transfer and crash recovery; offline/online and service lifecycle tests; real Windows and phone demonstration. Settings include honest update checking states; no fake update feed.

Milestones are complete only with their stated native runtime evidence. A Linux test, Windows cross-build, emulator test, installer build and physical-device demonstration are separate gates. This document records the architecture decision, not current implementation completion; see the root README and component validation records for present evidence.

## Reference notes

Platform references retrieved during preparation:

1. Microsoft, WinUI 3 — `https://learn.microsoft.com/en-us/windows/apps/winui/winui3/`
2. Microsoft, Named Pipe Security and Access Rights — `https://learn.microsoft.com/en-us/windows/win32/ipc/named-pipe-security-and-access-rights`
3. Android Developers, AIDL — `https://developer.android.com/develop/background-work/services/aidl`
4. Android Developers, Binder API reference — `https://developer.android.com/reference/android/os/Binder`
5. Android Developers, Foreground service timeouts — `https://developer.android.com/develop/background-work/services/fgs/timeout`
6. SQLite, Atomic Commit — `https://sqlite.org/atomiccommit.html`
7. SQLite, Isolation — `https://sqlite.org/isolation.html`

These support platform feasibility and constraints, not implementation or runtime acceptance. WinUI selection is informed by [1]; explicit named-pipe security by [2]; Android lifecycle limitations by [5]; database transaction isolation and recovery considerations by [6][7].
