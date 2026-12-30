# API and native client compatibility (experimental)

**Hosted feeds:** NuGet, npm, Cargo, PyPI, OCI, Maven, Go and Raw have independent private routes and exact feed grants. Their native route table is [below](#private-hosted-feed-api-e0), with limits in [feed operations](feeds.md). Passing local native/provider/restore results and the completed published-commit GitHub checks are recorded in [E0 acceptance](e0-acceptance.md).

**Go hosted:** global publication uses multipart POST `/api/go/modules`; private publication uses `/feeds/{id}/api/go/modules` (module, version, mod, zip, optional time). Responses include the archive SHA-256 and locally computed Go `h1:` integrity; this is not external checksum-database verification. Native clients consume `/go/` or the authorized `/feeds/{id}/go/` root. Upstream mirroring remains separate E3 work. See [global Go](go-proxy.md) and [private Go](feeds.md#go-modules).

All endpoints are relative to `PACKORY_PUBLIC_BASE_URL`. Example values assume `http://localhost:8080` for loopback-only development. Registry URLs embed the configured public origin and must be routable by the client.

## Authentication

The global NuGet v3 routes return a `WWW-Authenticate: Basic` challenge on
unauthenticated **401** responses so native `dotnet`/NuGet clients can retry
with configured source credentials. A valid read-only token still receives
**403** when attempting a publish; no anonymous access or additional grants
are introduced. Basic credentials require TLS outside isolated loopback tests.

Three optional environment variables define independent static permissions:

| Variable | Allowed operations |
| --- | --- |
| `PACKORY_ADMIN_TOKEN` | Global/private read, write and administrator operations |
| `PACKORY_WRITE_TOKEN` | Global read and publish, subject to configured namespace policy |
| `PACKORY_READ_TOKEN` | Global read |

Token values must be **at least 32 characters**, distinct, and delivered via `Authorization: Bearer <token>` or (for NuGet publish) `X-NuGet-ApiKey: <token>`. NuGet native restore can also authenticate using HTTP Basic where the password is the token. Tokens are compared in constant time after SHA-256 hashing in memory.

When confidential OIDC browser SSO is configured, `GET /auth/login` starts code + PKCE sign-in. `GET /auth/session` reports the validated browser role. The dashboard sends its server-managed cookie with `X-Packory-Browser: 1`; unsafe `/api/*` requests also carry the session CSRF token. An `admin` browser role can use administrator APIs without entering a static API token. The dashboard hides its token fallback while signed in. Native registry reads and MCP requests remain bearer-only. Native registry writes accept the browser session only after the operator enables `PACKORY_BROWSER_NATIVE_PUBLISH_ENABLED`; they still require the browser opt-in header, CSRF token and the usual namespace or exact feed grant. The global Go upload under `/api/go/modules` is subject to the same opt-in. A logged-in identity without an explicit Packory role gains no administrator access. See [OIDC browser SSO](oidc-keycloak.md#interactive-dashboard-sso-opt-in).

`PACKORY_ANONYMOUS_READ=true` by default. Setting it to `false` blocks anonymous registry and catalog requests. Health endpoints and the dashboard HTML remain public. Browsers can use an enabled SSO session or a page-memory Bearer token fallback; native clients need their own supported credentials. Authentication must be protected with HTTPS except for loopback testing.

Private hosted routes always authenticate, regardless of anonymous global read configuration. They require an exact managed `feed:{id}:read`/`feed:{id}:publish` grant or a corresponding validated OIDC feed claim; generic static read/write tokens do not grant access. Publish permits same-feed read. When anonymous global reads are disabled, scoped managed credentials cannot read global registries or catalog data. The authenticated OCI `/v2/` handshake does not confer repository permission. See [feed authorization](feeds.md#exact-feed-authorization).

## Private namespace reservations

Operators may set `PACKORY_RESERVED_NUGET_PREFIXES` (comma-separated ID prefixes, matched case-insensitively) and `PACKORY_RESERVED_NPM_SCOPES` (comma-separated lowercase scopes, each beginning with `@`). For matching package names, Packory returns only locally hosted/cached metadata and artifacts and **never calls a configured public upstream**. A missing privately reserved package returns 404. Prefixes apply to the complete NuGet ID string, so use a deliberate delimiter (for example `internal.`) to avoid unintentionally reserving additional IDs. Both settings are optional but recommended wherever internal package names could collide with public ones.

## Explicit namespace blocking

Optional `PACKORY_DENIED_NUGET_PREFIXES` and `PACKORY_DENIED_NPM_SCOPES` configuration deny **both reads and writes** for matching names with 403. Distinguish these blocklists from `PACKORY_RESERVED_*`, which prohibit public-upstream fallback but permit local hosted packages. A blocklist alone does not implement malware scanning, licensing approval or per-user policy.

## Administrative audit and write throttling

`GET /api/admin/audit?limit=50&before=<exclusive-id>` returns up to 100 events, newest first, including successful hosted publications and selected management actions such as feed lifecycle changes. Administrator access is required; an ordinary write token receives 403 and missing credentials receive 401. Fields are `id`, `action`, `kind`, `name`, `version`, `actor` and `createdAt`. Actors identify credential classes or managed-token IDs rather than a person. Tokens, passwords, IP addresses and email addresses are not written into these rows. Publication metadata and its audit event share a metadata transaction; blob storage remains outside that transaction.

Writes to NuGet push, npm publish and Skills import are subject to `PACKORY_PUBLISH_REQUESTS_PER_MINUTE` (default `60`) separately per credential class. Requests exceeding the limit receive HTTP 429. Since the limiter is in-process, its counters reset on restart and it does not coordinate multiple instances; it is not a replacement for upstream rate limiting at the reverse proxy.

## Native-client compatibility evidence

The PR CI executes `scripts/smoke-hosted.sh` with .NET 10 and npm under Node.js 22: `dotnet pack` / `dotnet nuget push` for a privately reserved package, then a NuGet source-cleared project restore/build; plus `npm publish` for `@packory-smoke/demo`, then unauthenticated `npm install` and fresh-cache `npm ci`. The source restrictions prevent public registry fallback in these tests. These are tested behaviors, not certification of the full native protocol. `scripts/smoke-nuget.sh` and `scripts/smoke-npm.sh` remain external mirror acceptance tests in a separate scheduled GitHub workflow.

Private feed tests additionally exercise independently authorized same-name revisions in two feeds. .NET SDK 10.0.402, npm 11.9.0, Go 1.24.13, Cargo 1.99.1, Python 3.12/pip 26.2.1/Twine 6.2.0, Helm 3.22.0, Maven 3.9.11/OpenJDK 17.0.20 and curl 8.5.0 have passed the documented local SQLite/filesystem scenarios. The npm/Cargo/PyPI/Helm profiles also passed against PostgreSQL 16 and Moto S3. These versioned observations do not establish untested client/provider combinations. Full commands, per-scenario coverage, local suite totals and the GitHub gate are in [E0 acceptance](e0-acceptance.md).

## NuGet v3

- Service index: `GET /nuget/v3/index.json`
- Flat container versions: `GET /nuget/v3/flatcontainer/{lower-id}/index.json`
- Content: `GET /nuget/v3/flatcontainer/{lower-id}/{lower-version}/{lower-id}.{lower-version}.nupkg`
- Hash: same location plus `.sha512`
- Manifest: `GET /nuget/v3/flatcontainer/{lower-id}/{lower-version}/{lower-id}.nuspec`
- Registration: `GET /nuget/v3/registration/{lower-id}/index.json`, plus discovered pages and leaves
- Search (indexed packages): `GET /nuget/v3/search?q={text}&skip=0&take=20`
- Hosted publish: `PUT /nuget/v3/push` with multipart/form-data and `X-NuGet-ApiKey`

Global registration discovers exact hosted package IDs and sorts versions
semantically before paging. A hosted registration page or leaf returns 503
if a referenced package is missing, corrupt, or lacks a recorded SHA-512.
An upstream entry for the same version cannot replace the hosted entry.

Global and private NuGet package parsing uses a bounded ZIP profile: at most
10,000 entries, a central directory no larger than 4 MiB, and exactly one root
`.nuspec` whose actual decompressed bytes are at most 1 MiB. Multi-disk and
ZIP64 directory trailers are rejected. These limits apply to hosted uploads,
cached upstream packages and later nuspec reads; clients whose packages exceed
the profile need a separate compatibility review rather than a larger upload
limit alone.

Verify end-to-end using an **isolated** NuGet.Config to ensure the SDK does not silently fall back to nuget.org:

```xml
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="packory" value="http://localhost:8080/nuget/v3/index.json" allowInsecureConnections="true" />
  </packageSources>
</configuration>
```

Run `dotnet restore --configfile NuGet.Config` after adding a dependency. Network access from Packory to nuget.org is still required for uncached packages. For HTTPS remove the insecure opt-in.

**Important:** the experimental does not expose a fully featured NuGet server API: symbols, vulnerability resources, unlisting, repository signatures, and advanced NuGet protocol behaviors are not included. NuGet client compatibility is tested incrementally and should be treated as **basic** until the live smoke workflow succeeds.

## npm

Global hosted publishes validate the tarball layout and its package identity.
New hosted and mirrored tarballs are bound to a SHA-512 and byte length in
the metadata database. A mirror refetch must match that binding even when
upstream metadata changes. Older cached entries without a binding still
require their existing integrity evidence. If the bytes of such a mirror
entry are missing, download returns 503. Restore the original bytes and
metadata from a verified backup.

Global Raw writes at `PUT /raw/{name}/{version}` require a positive
`Content-Length`. An unknown length returns 411 and a zero length returns 400.

- Packument: `GET /npm/{package}` (including scoped package names)
- Version metadata: `GET /npm/{package}/{version}`
- Rewritten tarball: `GET /npm/{package}/-/{version}.tgz`
- Search of indexed versions: `GET /npm/-/v1/search?text={term}`
- Hosted publish: `PUT /npm/{package}`, one-version packument with one base64 tarball attachment

`GET` packuments merge upstream data with local hosted versions (local versions take precedence) and replace tarball URLs with Packory URLs. Tarballs are downloaded and cached by version upon first request. Upstream metadata has a best-effort offline file cache. npm publishing requires a pre-configured token; **npm login is not an endpoint** in this experimental.

## Skills and unified catalog

`GET /api/packages?q=example&kind=nuget&limit=50` returns:

```json
{
  "items": [
    { "kind": "nuget", "name": "example.package", "version": "1.2.3", "description": "Example", "origin": "mirror", "updatedAt": "2026-10-16T00:00:00Z" }
  ]
}
```

`GET /api/skills` returns `{ "items": [...] }`. `POST /api/skills` accepts multipart fields `version` and `file` (ZIP). `GET /api/skills/{name}/{version}` returns metadata. Download the immutable ZIP from `/download`, or retrieve just the `SKILL.md` content from `/skill.md`.

Skill imports validate required `name`/`description` metadata and bounded ZIP contents. MCP returns JSON-compatible YAML frontmatter and exact-byte resources. These implemented checks do not establish complete [Agent Skills specification](https://agentskills.io/specification) conformance or runtime correctness; the [static quality profile](skill-quality.md) describes the additional documentation checks.

When skill security enforcement is enabled, administrator endpoints under `/api/security/skills` expose scan state and the exact revision report. A valid but partially inspected report is `SCAN_INCOMPLETE`; its risk score, recommendation and findings remain available to administrators, while the revision stays unavailable for distribution. A report whose only coverage caveat is a missing external reference can enter `NEEDS_REVIEW` when every bundled file was inspected. Severe findings become `QUARANTINED` even in a partial report. `SCAN_FAILED` means no usable scanner report was accepted. Only `NEEDS_REVIEW` can be approved, and approval always requires an explicit administrator decision and matching archive digest. `SCAN_INCOMPLETE` can be declined or explicitly rescanned.

`GET /api/security/skills/{name}/{version}/source` lists files in the exact SHA-256-verified staged ZIP for an administrator. `GET /api/security/skills/{name}/{version}/source/file?path=<archive-path>` returns one UTF-8 text file (up to 256 KiB) as JSON for inert, line-numbered browser review. Other users cannot use these endpoints; unapproved Skills remain absent from public download and MCP routes. Binary files are listed but not previewed. A missing, corrupt or changed staged ZIP yields 503, and the dashboard withholds its Approve control if `SKILL.md` cannot be inspected.

## HTTP error codes

Common codes: `400` malformed names or uploads, `401` no/invalid token, `403` insufficient permission, `404` absent package/skill or authorized inactive feed, `409` immutable revision conflict, `413` artifact too large, `502` upstream/error data, `503` unavailable committed content, and `504` upstream timeout. For private routes, authorization precedes feed/package existence checks: a foreign-feed credential receives 403 rather than learning whether the target exists. Corrupted/missing committed private bundles fail closed with 503; they are never replaced from another origin. Existing global adapters retain their documented error profiles. Readiness is 503 if a hosted blob is missing at startup. npm proxy tarballs require upstream SHA-512 integrity or SHA-1 shasum claims that match the bytes.

## OCI upload and integrity contract

See [OCI endpoints](oci.md) and [chunk recovery / upgrade](oci-upload-recovery.md).
`POST /v2/<repository>/blobs/uploads/` starts a bounded session; use the returned
Location for PATCH, GET, DELETE and final PUT with `?digest=sha256:<hex>`.
PATCH/final PUT may provide inclusive `Content-Range: start-end`. A supplied
range must begin at the committed offset and match Content-Length and the body.
Invalid or replayed ranges return **416** with the current Range and Location;
GET on the session returns **204** with the acknowledged offset. Complete chunks
return **202**, successful digest-verified publication **201**, and cancellation
**204**. Unknown or cross-repository sessions return **404**. Session exhaustion
returns **429** with Retry-After. Existing artifact size limits still return 413.

A process restart can resume current-format sessions on the same data directory;
old session formats without committed offsets are preserved but not trusted.
Filesystem OCI digest corruption is refused with **503** on read/mount, not
returned as artifact bytes. Private OCI applies the same bounded upload model
under `/v2/feeds/{id}/{repository}/` with exact feed/repository session identity.
A Bearer-token issuer, multi-node sessions and broader provider qualification
remain outside this profile.
Referrers honor `artifactType` before setting OCI-Filters-Applied. Accepted subject
associations return OCI-Subject; `tags/list?n=0` returns an empty page.


## Offline artifact integrity inspection

Administrators may inspect catalog references **only** while
`PACKORY_RECOVERY_MAINTENANCE=true` holds the single-writer lease.
`GET /api/admin/integrity/scan?after=0&limit=5` returns a bounded page
of checksum comparisons and explicit missing/unverifiable states. Valid
`after` is a nonnegative offset and `limit` is 1–10. The endpoint rejects
anonymous, read-only and publisher credentials; ordinary running instances
return 409. The response is `Cache-Control: no-store` and rate limited.
For S3 it hashes bytes streamed directly from the configured remote object,
bypassing the potentially stale artifact cache. This is a best-effort
point-in-time observation, never an automatic production certification. See
[operations](operations.md#offline-catalog-reference-integrity-inspection-ms16-experimental)
for interpretation, caveats and a redacted invocation example.


## Private hosted feed API (E0)

Administrator lifecycle routes are `POST /api/v1/admin/feeds/drafts`,
`POST /api/v1/admin/feeds/{id}/activate`, `POST .../{id}/deactivate` and
`DELETE /api/v1/admin/feeds/drafts/{id}` for a never-activated, completely
unreferenced disabled draft. A previously activated feed ID stays reserved
even when empty/deactivated, preserving the identity of managed/OIDC grants;
reactivation remains available. Creation also rejects historically deleted IDs
that retain activation audit, exact managed-grant or pending-publication
references. Managed grants and pending publication intents
also prevent draft deletion.
Activation supports private hosted NuGet, npm, Cargo, PyPI, OCI, Maven, Go
and Raw. Proxy and Skill drafts stay disabled; group mode is not accepted.
Deactivation preserves package data and denies further native traffic.
Inventory includes `isolatedHostedKinds`; the legacy
`isolationSupported: false` compatibility field still describes the
non-routing inventory/default descriptors.

Use revocable tokens via `POST /api/admin/tokens` with
`{"role":"read","namespace":"feed:alpha-feed:read","expiresInHours":1}`
or `role: "write"` and `namespace: "feed:alpha-feed:publish"`.
Every route below enforces exact feed permission, active kind and hosted mode.
There is no anonymous, cross-feed, global or upstream fallback.

The administrator dashboard can create these feed-scoped tokens for an active
private hosted feed. The returned secret is shown once; record it in the
consumer's secret store because Packory does not return it again. Tokens may be
revoked immediately with `DELETE /api/admin/tokens/{id}`. The dashboard does not
list existing managed tokens, so retain the token ID if later revocation is
needed. Draft and inactive feeds cannot receive grants.

| Adapter | Native private operations | Bounded profile |
| --- | --- | --- |
| NuGet | `/feeds/{id}/nuget/v3/index.json`, flat-container lists/files and `PUT/POST push` | Immutable nupkg/SHA-512/nuspec; no private registration/search or symbols |
| npm | `PUT /feeds/{id}/npm/{package}`; `GET/HEAD` packument, version/tag and `{package}/-/{version}.tgz` | One version/attachment; tags supplied during publish; no mutable tag API or unpublish |
| Cargo | `/feeds/{id}/cargo/index/config.json`, sparse index paths; `PUT .../cargo/api/v1/crates/new`; `GET/HEAD .../crates/{name}/{version}/download` | Authenticated sparse registry, immutable metadata/crate bundle; no yank |
| PyPI | `GET/HEAD /feeds/{id}/pypi/simple/` and project pages; `/files/{name}/{filename}`; `POST .../pypi/legacy/` | Simple HTML/JSON and Twine upload; bounded canonical PEP 440 without epochs; no direct dependency URLs or extra-index fallback |
| OCI | `/v2/feeds/{id}/{repository}/blobs/...`, `/manifests/{reference}`, `/tags/list`, `/referrers/{digest}` | SHA-256 digest assets, mutable tags and durable sessions; alternate descriptor URLs rejected, inline data digest/size-bound; no blob/manifest deletion |
| Maven | `PUT/GET/HEAD /feeds/{id}/maven/{artifact-path}`, GA/SNAPSHOT `maven-metadata.xml` and SHA-512/SHA-256/SHA-1/MD5 sidecars | Native release/unique SNAPSHOT deploy, exact atomic metadata with reference/CAS checks; immutable files; no atomic multi-file release or proxy |
| Go | `POST /feeds/{id}/api/go/modules`; `GET /feeds/{id}/go/{module}/@v/list`, `.info/.mod/.zip`, `@latest` | Immutable triplet; native GOAUTH over HTTPS; no upstream mirror or external checksum trust |
| Raw | `PUT/GET/HEAD /feeds/{id}/raw/{name}/{version}`; `GET .../metadata` | Immutable generic bytes with SHA-256/range reads, without a native package format |

OCI preserves the native `/v2/` prefix, so `feeds/` is reserved as a global
OCI repository prefix. Other legacy roots are retained. Schema V11 retains
scoped asset identity and separate OCI tags, and stores exact Maven metadata
atomically in the database. See [Maven metadata contract](maven.md#mutable-metadata-contract). npm/Cargo/PyPI publish metadata
and original bytes in one immutable bundle; Go publishes one immutable
triplet. [Feed operations](feeds.md) gives client configuration, exact
storage/authorization semantics and supported features. Private feed records
are excluded from global REST/MCP discovery; [MCP-P5](mcp-roadmap.md) is separate.


## MCP

The MCP Registry accepts a bounded, inert `server.json` descriptor with remote and/or package distributions; package descriptors never trigger installation, execution, interpolation or outbound requests. See [Registry profile and rejected shapes](mcp-registry-catalog.md). Full official schema conformance, publisher verification and signatures remain separate roadmap tasks.

### Artifact and Skill discovery

The authenticated Streamable HTTP endpoint is `/mcp`. It requires an explicit global Bearer read credential even when REST reads are anonymous. Managed credentials restricted to a feed or publishing namespace receive 403. Native C# SDK tests cover MCP revisions 2025-06-18, 2025-11-25 and 2026-07-28.

| Method/tool | Paging and identity |
| --- | --- |
| `search_artifacts(query, limit=30, kind?, cursor?)` | Global hosted/cached artifacts, including Maven and Raw; `items` and `nextCursor`; limit 1–100 |
| `artifact_versions(kind, name, limit=100, cursor?)` | Exact native name (Maven uses `groupId:artifactId`); lexical version order and `nextCursor`; limit 1–100 |
| `skills/list` | Approved Skill discovery; opaque pages of at most 25 entries |
| `skills/get` | Exact approved manifest, file digests and canonical resource URIs |
| `resources/directory/read` | Direct children of one approved directory; at most 100 entries, archive/directory-bound `nextCursor` |
| `resources/read` | Exact approved file bytes, text or binary as appropriate |
| `find_skill_sections(query, name?, version?, cursor?)` | Bounded heading search in approved global Skills. Returns references without section bodies. |
| `read_skill_section(uri, archiveSha256, startLine, offset=0)` | One verified Markdown section with optional continuation. |

Continue each page with the returned cursor and the original query/kind/name/directory. Cursors grant no permissions and are not historical snapshots. Invalid or mismatched parameters return MCP `InvalidParams` (`-32602`). Skill eligibility is applied before artifact page limits and rechecked for content delivery; private-feed records are excluded from global discovery. See [MCP integration](mcp-security-integration.md) for URI, digest, caching and OAuth metadata behavior.

### Skill section discovery prototype

The read-only section tools apply only to the approved global catalog with Skill approval enforcement enabled.
`find_skill_sections` ranks literal terms against Markdown headings, paths and section text. Results contain a heading and a reference (`uri`, `archiveSha256`, `startLine`), without the section text. Pass both `name` and `version` for exact revision search. Catalog search ranks up to 64 approved revisions together, with a 16 MiB window budget measured after examining each archive. Headings that contain every query term rank above partial matches. Pages contain up to twelve hits. Approval and digest are rechecked before a hit is returned. Continue with the same query and `nextCursor` even if a page is empty. Cached pages also reverify the selected archive bytes within a bounded read budget. Restart search if a cursor has expired or its cached window was evicted. A window is limited to 512 ranked hits and reports `truncated` when it drops lower-ranked hits. Narrow the query or select an exact revision for more focused results.

Pass the three reference fields to `read_skill_section`. An available result includes `status` and `text`. When present, `nextOffset` continues the section in chunks of at most 4,096 UTF-16 code units while preserving Unicode characters. Reuse the same reference for each chunk. Current publication, approval and archive SHA-256 are checked on each call. A stale, revoked or missing reference returns `status: unavailable` without text.

The on-demand index covers standalone ATX headings (`#` through `######`) outside delimited leading frontmatter, fenced code and indented list continuations. It indexes up to 256 headings per file. Each section ends at the next standalone heading. The scan starts with `SKILL.md` and covers up to sixteen bounded UTF-8 Markdown files per revision. It uses the existing per-file and aggregate Markdown byte limits. Treat returned Markdown as document content. The tools do not run it or contact a model provider.

## Read-only Skill quality

`GET /api/v1/skills/{name}/{version}/quality` and MCP `assess_skill_quality(name, version)` return the same deterministic `packory.skill-quality/1` report for the exact published bytes. Reports include archive/manifest SHA-256, coverage, independent dimensions, findings and concrete suggestions. `completed` means the defined checks ran and may include `issues_found`; incomplete coverage stays explicit. No approval, execution or aggregate safety score is implied.

REST follows explicit anonymous-read configuration and otherwise requires global read access. Authentication runs before a separate 60-request/minute per-role in-process limiter. Responses are `no-store`; unavailable, revoked or tampered revisions return REST 404 and MCP `status: unavailable`. The UI action is **Assess quality**. See [Skill quality](skill-quality.md) for resource bounds and exclusions.

## MCP Registry metadata

Packory provides a versioned, bounded **remote/package** MCP server.json catalog separate from its own Streamable HTTP MCP service. For operator staging and digest-bound approval/revocation, use `POST /api/v1/admin/mcp/servers/stage` (raw 16 KiB server.json) and `POST /api/v1/admin/mcp/servers/decide` (name, version, sha256, action and reason). Both require an administrator; publish/revoke decisions are immutable-key and auditable.

The supported Registry v0.1 read contract provides `GET /v0.1/servers`, `GET /v0.1/servers/{serverName}/versions` and `GET /v0.1/servers/{serverName}/versions/{version}` (exact or `latest`). Lists use official `servers`/`metadata` envelopes and opaque `nextCursor`; per-entry Packory review information lives in `_meta["io.github.cenn0.packory/registry"]`. Search is literal and name-only, limits are 1–100/default 30. Encode a complete server name as one path segment. Unsupported synchronization/deleted-record filters are explicitly rejected.

Packory `GET /api/v1/mcp/servers?q=...&limit=25&cursor=...` adds name/title search for the dashboard; explicit offsets remain for legacy clients. `GET /api/v1/mcp/server?name=...&version=...` returns an exact descriptor. MCP tools `search_mcp_servers(query, limit=20, cursor?, version?)` and `get_mcp_server(name, version)` share the published catalog. Every route exposes only approved-for-discovery records; publisher ownership and connection safety remain unverified. Complete supported fields, lifecycle, envelope/digest semantics and remaining Registry work are in [MCP registry catalog](mcp-registry-catalog.md).


### Private npm dist-tag management (V13 preview)

For an active hosted private npm feed, GET
`/feeds/{feedId}/npm/-/package/{encodedPackageName}/dist-tags`
returns effective tag pointers. PUT
`/feeds/{feedId}/npm/-/package/{encodedPackageName}/dist-tags/{tag}`
accepts a JSON string naming an existing immutable version. DELETE
`/feeds/{feedId}/npm/-/package/{encodedPackageName}/dist-tags/{tag}`
writes an audited tombstone. GET requires an exact read grant; PUT and DELETE
require the exact feed publish grant. Historical package bundles remain unchanged;
the packument and version-addressed downloads continue to verify original
checksums. Tag pointers never fall back to a global/upstream npm registry.
V13 is forward-only; see [schema versioning](schema-versioning.md) and
[release gates](release-gates.md).

### Private Raw catalog

`GET /feeds/{feedId}/raw/` accepts `prefix`, `limit` (1–100) and an opaque
`cursor`. Exact feed read/publish grants are required on every page.
The response has `apiVersion`, `items` and `nextCursor`; each item exposes
`name`, `version`, `mediaType`, `sha256`, `size`, `createdAt` and `url`.
401/403 precede catalog access; disabled/wrong-kind feeds return 404, invalid
queries/cursors 400, and invalid committed metadata 503. See [Raw](raw-registry.md).

### Runtime observation totals

`GET /api/admin/metrics` is administrator-only, private/no-store. Returns
`scope: in-process-since-start`, `requests`, `active`, `authorizationDenied`,
`serverErrors` and `rateLimited`. No identifiers or request payloads are
returned. The standard .NET `Packory` Meter supplies live counters/histograms.

### npm deprecation management

`PUT /feeds/{feedId}/npm/-/deprecations/{version}/{encodedName}` uses exact
feed Publish authorization and accepts only a bounded JSON `message` string.
An empty string clears the warning; unknown revision/disabled feed returns
404, invalid/duplicate input 400, oversized body 413, and wrong media type
415. Standard private npm reads expose the effective `deprecated` property.
This route is Packory-specific; immutable package deletion stays disabled.

Native `npm deprecate` uses the private package GET/PUT route instead. The
full packument includes `_rev`; a metadata-only PUT must echo it and preserve
every field except per-version `deprecated`. One atomic transaction applies
all changed versions and their audit events; stale updates return 409. Missing
attachments never authorize a new version or arbitrary manifest/tag changes.

### Browser dashboard administration and model metadata

`GET /api/auth/capabilities` reports the verified credential's role, source
and global-read/write/admin booleans without returning token material. An
invalid submitted token is 401 even when anonymous reads are enabled.
`GET /api/admin/tokens?limit&offset` returns bounded metadata and expiry for
issued managed tokens, never their secret or hash. Administrators may revoke
an ID with `DELETE /api/admin/tokens/{id}`.

`GET /api/v1/feeds/{id}/artifacts` requires the exact feed read/publish grant
or administrator role. It returns a bounded artifact page, client read and
publish endpoints, and logical usage for Raw. Disabled feeds are visible only
to administrators. A normal feed reader cannot gain access to another feed.
`GET /api/packages?limit&offset` and
`GET /api/security/skills?limit&offset` expose `nextOffset` when a further
page exists; staged or unapproved Skills remain outside the public catalog.

`GET /api/skills/review-status` requires the 64-character
`X-Packory-Review-Receipt` issued once by `POST /api/skills`. The receipt is
stored only as a hash, expires after 90 days, and grants access only to that
exact staged revision's status, report and history. A missing or invalid
receipt returns 404. Treat the receipt as a private bearer capability.

`GET /api/v1/models` and `GET /api/v1/model?name&version` expose only
published model descriptors. A writer with a matching `model:{name}`
namespace grant can stage one bounded descriptor with
`POST /api/v1/models/stage`. Administrators inspect staged and historical
records through `GET /api/v1/admin/models` and
`GET /api/v1/admin/model?name&version`, then publish or revoke the exact
descriptor digest using `POST /api/v1/admin/models/decide` with a reason.
Packory validates descriptor shape and HTTPS reference syntax; it neither
fetches nor verifies external model bytes or publisher claims. See
[ADR 0003](adr/0003-model-metadata-catalog.md).

The web Publish page prepares native NuGet, npm, Cargo, PyPI, OCI, Maven, Go
and Raw requests. It does not bypass any native archive, digest, feed or
namespace validation. The SSO cookie is accepted on those write paths only
when the default-off operator setting is enabled and the request supplies
`X-Packory-Browser: 1` plus a valid CSRF header. Browser upload selection is
limited to 64 MiB per file; server limits can be lower. Native client reads
and MCP calls never gain cookie authorization from that setting.

### Private Raw usage and quotas

`GET /feeds/{feedId}/raw/usage` requires the exact active private Raw feed read
grant and returns `feedId`, `artifacts`, `bytes`, `maxBytes`, `maxArtifacts`,
`accounting` and `retention`. Zero limits are disabled. Quota-limited PUTs return
507 before storage mutation. Existing immutable coordinates remain 409. See
[capacity and retention](operations.md#private-raw-feed-capacity-and-retention).

Private npm publication rejects non-string, control-containing or oversized
`deprecated` fields. The read path also rejects malformed persisted warnings
instead of treating an invalid archive's metadata as a valid lifecycle state.


## Managed MCP connectors (administrator-only, optional)

The inert MCP Registry endpoints and active connector APIs are separate. See [Managed MCP connectors](mcp-connectors.md) for deployment policy, OIDC grants and security limits.

All paths below require Packory administrator authorization (static administrator Bearer, verified OIDC admin scope, or CSRF-protected browser administrator SSO). For mutation, the normal writer lease and publish rate limit apply. The connector capability is not an anonymous or generic write-token operation.

| Method | Path | Purpose |
| --- | --- | --- |
| GET | /api/v1/admin/mcp/connectors | List redacted connector definitions and deployment-approved origins |
| GET | /api/v1/admin/mcp/connectors/{id} | Inspect one redacted definition |
| POST | /api/v1/admin/mcp/connectors | Create a connector (revision=0) |
| PUT | /api/v1/admin/mcp/connectors/{id} | Replace configuration using the current revision |
| DELETE | /api/v1/admin/mcp/connectors/{id}?revision=N | Delete only the matching revision |
| POST | /api/v1/admin/mcp/connectors/{id}/probe | Handshake and discover remote MCP tool names and bounded input schemas; never enables tools |
| POST | /api/v1/admin/mcp/connectors/{id}/call | Controlled administrator invocation, only if connector and exact tool are allowed |

Create/update JSON shape (camelCase): id, name, endpoint, enabled, allowedTools (string array), bearerToken (optional, write-only), clearBearerToken (boolean), revision (integer). Create/update return the new revision; successful deletion returns 204 and permanently reserves the ID. Credential presence is returned only as hasBearerToken, never plaintext or encrypted bytes. Tool-call JSON shape: tool (approved tool name), arguments (JSON object). Malformed requests return 400; stale revisions 409; insufficient privileges 401/403; busy operations 429 with `Retry-After: 2`; invalid operator keyring 503; failed remote handshake 502/504. Runtime diagnostics and remote exception messages are replaced with opaque errors.

**MCP client-facing invocation:** An existing authenticated bearer at /mcp can invoke list_connector_tools and call_connector_tool. A non-administrator must present a cryptographically validated OIDC token with packory.read, packory.connector.call and exact packory_connector=connector-id:tool-name claim(s). These claims never authorize editing a connector or reading its remote credential. Tool call argumentsJson is a JSON object encoded as a string.

This API supports approved remote HTTPS Streamable HTTP MCP servers. Native database connections use the separate API below; neither connector API launches local processes.

## Native database connectors (administrator-only, optional)

These connections query external databases; they do not change Packory's own metadata backend. Supported provider IDs are `postgresql`, `mysql`, `mariadb`, `sqlserver` and `oracle`. The same administrator, browser-origin/CSRF and active-writer restrictions described above apply. All responses use `Cache-Control: no-store`. See [Database connectors](database-connectors.md) for complete request examples, native driver behavior, permission setup and result limits.

| Method | Path | Purpose |
| --- | --- | --- |
| GET | `/api/v1/admin/database-connectors` | Redacted definitions, global execution flag, exact approved targets, provider/parameter types and limits |
| GET | `/api/v1/admin/database-connectors/{id}` | One definition with `hasPassword` and `updatedAt` |
| GET | `/api/v1/admin/database-connectors/{id}/audit` | Up to 100 recent administrative/execution events; no SQL, arguments, result rows or credentials |
| POST | `/api/v1/admin/database-connectors` | Create a definition with revision 0; returns 201 and revision 1 |
| PUT | `/api/v1/admin/database-connectors/{id}` | Replace using the current revision; returns 200 with an incremented revision |
| DELETE | `/api/v1/admin/database-connectors/{id}?revision=N` | Delete that revision; returns 204 and permanently reserves the ID |
| POST | `/api/v1/admin/database-connectors/{id}/probe` | Check TLS/login with a fixed vendor-specific SELECT; allowed for a disabled definition if global execution is enabled |
| POST | `/api/v1/admin/database-connectors/{id}/query` | Run one saved query on an enabled connector using typed JSON arguments |

Create/update accepts `{ "definition": { ... }, "password": null, "clearPassword": false }`. The definition contains `id`, `name`, `provider`, `host`, `port`, `database`, `username`, `tlsServerName`, `oracleServerCertificateDn`, `enabled`, `queries` and `revision`. Oracle requires the expected full certificate DN and uses `database` as the service name. Other providers reject an Oracle DN.

Each query contains `name`, `description`, `sql`, `parameters`, `maxRows` and `timeoutSeconds`. Each parameter contains `name`, `type`, `required` and `maxLength`; the accepted types are `string`, `int64`, `decimal`, `bool`, `uuid`, `date` and `datetime`. Templates and declarations must have exactly matching names, with `:` placeholders for Oracle and `@` for other providers. Definitions are limited to 32 queries, each with 32 parameters, 1–1000 rows and a 1–30 second command timeout.

A null/omitted password retains the existing encrypted credential unless its connection identity changes. `clearPassword=true` removes it. An enabled definition needs a password and at least one query. Neither plaintext nor ciphertext is returned. The result of a query request `{ "query": "approved_name", "arguments": { ... } }` contains `id`, `query` and `result`, whose fields are `columns`, `rows`, `truncated`, `sourceDataUntrusted` and `cellsTruncated`. All 64-bit integers and decimal results use invariant JSON strings to preserve precision; callers must also transmit input numeric literals without floating-point rounding.

Unknown fields, duplicate JSON properties, invalid typed values and bodies above 64 KiB are rejected. Arguments are bounded to 32 KiB of UTF-8 JSON. Decimal literals are limited to 128 characters and must be exactly representable as a .NET decimal; rounding and nonzero underflow are rejected before credential access. Typical status codes are 400 for invalid input, 401/403 for authentication or denied execution, 404 for an unknown individual definition, 409 for stale revisions/reserved IDs, 429 with `Retry-After: 2` for a busy gate, 502 for an opaque provider failure, 503 for unavailable writer/keyring and 504 for an application deadline. Database-provider error text is never relayed to clients. A probe proves only connection and the fixed SELECT, not effective database permission safety.

**MCP access:** `list_database_queries` returns only enabled named contracts granted to the caller, excluding SQL, hostnames, usernames and credentials. `run_database_query(connectorId, queryName, argumentsJson)` accepts only an approved name and a JSON-object string. Both require a cryptographically validated OIDC bearer with `packory.read`, `packory.database.read` and exact `packory_database=connector-id:queryName` claims. Wildcards, unrelated read/write tokens and an administrator scope without exact database grants do not authorize this capability. Administrative REST tests remain separate. Query results are untrusted external content.

## Private build handoff

The [build-v1 client and acceptance checks](build-handoff.md) use the existing private Raw routes. Cross-host acceptance and recovery require separate evidence.

## Private build receipt discovery

[Private build lookup](build-handoff.md#private-discovery) adds opt-in
find_project_artifacts for an explicitly authorized OIDC reader of one
private Raw feed. PACKORY_BUILD_DISCOVERY_ENABLED defaults to false.
Managed feed readers use the CLI. The global catalog remains unchanged.
Broader feed enumeration and native installation guidance remain open.
