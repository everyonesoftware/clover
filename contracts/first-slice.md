# First vertical slice: frozen integration surface

Status: approved architecture; this document fixes the initial cross-worker integration surface. Local storage only in this slice. Do not claim device pairing, replication, or global metadata authority is implemented.

## Internal repository commands (service use only)

Windows implements the repository in C#, and Android implements it in Kotlin. Each device Service owns its repository; both implementations follow this contract and run the same [conformance scenarios](repository-vectors.json). The Service decides the trusted actor and constructs each command. Paths, trusted identities, and arbitrary repository commands are never accepted through public client IPC. Large content crosses public IPC as streams/file descriptors, never base64 JSON.

Both engines use [SQLite schema 1](repository-schema.sql), `metadata.sqlite3`, immutable SHA-256-addressed `blobs/`, and service-owned `staging/`. This preserves the on-disk format of the previous engine without changing profile locations or moving data between apps. A newer schema must be rejected without downgrading it. Blob publication must finish before the metadata transaction can commit; abandoned staging files and complete unreferenced blobs may be left for recovery, not opportunistically deleted.

Trusted actor example: `{"principalId":"local-owner","capabilities":["readItems","createItems","createVersions","modifyItems","manageAccess","manageCollections","executeQueries","readDiagnostics"]}`. Missing capabilities deny. Initial platform hosts use the same local owner principal; this is not a claim of established distributed owner identity. App identity is separately authenticated by the host.

Request: `{"op":"listItems","args":{}}`.
Success: `{"ok":true,"result":...}`.
Error: `{"ok":false,"error":{"code":"PermissionDenied","message":"..."}}`.

## Operations

- `health {}` -> `{deviceId,dataStoreId,itemCount,versionCount,status:"healthy"}`. Stable IDs survive reopening.
- `listItems {}` -> `{items:[Item],hasMore:bool}`. All listing operations return at most 500 records and a complete success envelope no larger than 400 KiB in UTF-8. Return `hasMore` for a truncated prefix (even if no record fits); it is not a continuation token.
- `createItem {name,contentType,sourcePath}` -> `Item`. `sourcePath` is a service-private staged file, never a client-supplied path.
- `getItem {itemId}` -> `Item`.
- `createVersion {itemId,expectedRevision,sourcePath}` -> `Item`.
- `listVersions {itemId}` -> `{versions:[ItemVersion]}`.
- `readVersion {versionId}` -> `{path,version:ItemVersion}`. Service-only internal resolution after authorization; public host streams/copies bytes, never returns the path. Verify content before resolving as healthy.
- `renameItem {itemId,expectedRevision,name}` -> `Item`.
- `setAccessPolicy {itemId,expectedRevision,readers:[principalId]}` -> `AccessPolicy`. `expectedRevision` is the AccessPolicy revision. Owner retains access; changes are audited and apply to all versions without changing Item revision/content.
- `createCollection {name}` -> `Collection`.
- `listCollections {}` -> `{collections:[Collection]}`.
- `addToCollection {collectionId,itemId,expectedRevision}` -> `Collection`.
- `removeFromCollection {collectionId,itemId,expectedRevision}` -> `Collection`.
- `deleteCollection {collectionId,expectedRevision}` -> `{deleted:true}`; never deletes Items.
- `listCollectionItems {collectionId}` -> `{items:[Item]}`.

## Records

Item: `{id,name,contentType,revision,currentVersionId,accessPolicyId,accessPolicyRevision,createdAt,modifiedAt,attributes:{byteLength,sha256},properties:{}}`. Times are RFC3339 UTC strings. Default owner-private. Attributes are generated, not caller-editable.

ItemVersion: `{id,itemId,sha256,byteLength,createdAt}`. Unique immutable IDs even for identical content.

AccessPolicy: `{id,revision,ownerPrincipalId,readers:[...]}`.

Collection: `{id,name,revision,createdAt}`. Per-owner private in this slice; item reads remain independently authorized.

Errors: `PermissionDenied`, `NotFound`, `RevisionConflict`, `InvalidArgument`, `IntegrityError`, `IoError`, `InternalError`, `UnsupportedOperation`.

## Acceptance boundaries

Transactional metadata, immutable versions, service-side capability checks AND current Item AccessPolicy checks, hash-verified reads, atomic content publication, revision conflicts, stable store identity, independent AccessPolicy revision and current/historical access checks are required. Recovery must never publish partial content. UI shows real empty, loading, error and data states; no seeded production Items or fabricated transfer/device rows.

Platform public SDKs expose logical import/read/list/version operations. Service IPC must allowlist operations and reconstruct internal commands; never tunnel arbitrary repository commands. Diagnostics may expose stable identities/counts, but not repository paths. Networking, saved Queries and policy placement planning may remain visibly not yet implemented. Do not claim full first-release acceptance.
