# Offline PostgreSQL/S3 snapshot and isolated restore (experimental)

The operator-only `scripts/pg_s3_snapshot.py` is a **first implementation** of a coordinated, hash-verified offline metadata/object backup. It requires all Packory writes stopped and obtains the same PostgreSQL session advisory lock as the Packory writer. While holding that lock, it runs `pg_dump`, snapshots **all S3 object versions** under the selected Packory prefix (including `recovery/quarantine`), records delete markers and schema-aware SHA-256 fingerprints of every selected PostgreSQL row (including V7 Skill release decisions and MCP Registry review/audit tables), verifies SHA-256 of every saved file and atomically publishes the snapshot directory.

A restore only targets a **different, empty PostgreSQL database** and a **different versioned S3 bucket with an empty Packory key prefix**. It verifies all snapshot bytes, copies the **currently live** object generations and verifies their SHA-256, then runs transactional `pg_restore` and verifies database row counts and the per-table canonical row SHA-256 fingerprints for schema 2 and newer snapshots. Current snapshot format **4** retains the four authoritative Skill security and MCP Registry tables introduced by format 3 for Packory database schema V7, and adds Maven metadata reference validation for Packory database schema V11 and later. Older snapshot formats remain readable only for compatible earlier database schemas: format 3 is rejected for V11+, format 2 lacks complete Skill/MCP approval-ledger evidence for V7+, and format 1 verifies only row counts. On any failure the operator must discard/isolate the partial target before retrying. It never overwrites source assets or attempts production rollback automatically.

## Requirements

The optional AI feature adds four authoritative tables independently of the
core schema number: `skill_ai_configuration`, `skill_ai_jobs`,
`skill_ai_requests` and `skill_ai_audit`. New backups detect the complete
set and fingerprint all four, including policy revisions, encrypted
credentials and budget reservations. A partial set is rejected. Existing
snapshots with no AI tables retain their older verification profile; they
are not proof of AI policy/budget recovery. Restore compares the actual
restored table fingerprints, so a dump containing unrecorded AI tables
cannot pass as complete evidence. Keep the encryption keyring separately
in the operator's secret backup; it is never exported into public evidence.

Connector-enabled installations also maintain authoritative MCP and database
connector table groups independently of the core database schema. New backups
include fingerprints for every table in each present group; an incomplete
group or a connector ledger without a versioned core schema is rejected.
Older snapshots without these groups are not proof of connector recovery.
Treat the database dump and credential keyring as sensitive recovery material;
verify restored connector identities, authorization and credential usability
in an isolated environment before enabling any connector.

- Packory writers stopped; independent operational confirmation of an offline window.
- PostgreSQL client binaries `pg_dump` and `pg_restore`; Python 3, `boto3`, `psycopg[binary]`. For a PostgreSQL 16 source and target, use both tools from PostgreSQL 16. For different major versions, select a `pg_dump` that supports the source server and a `pg_restore` that can read the archive and restore it to the target. PostgreSQL does not guarantee loading a dump into an older server major version. Check the actual binaries and verify the combination on an isolated target before relying on it. [PostgreSQL pg_dump documentation](https://www.postgresql.org/docs/16/app-pgdump.html) · [PostgreSQL pg_restore documentation](https://www.postgresql.org/docs/16/app-pgrestore.html)
- Existing `PGHOST`, `PGPORT`, `PGUSER`, `PGDATABASE`, `PGPASSWORD` environment variables loaded **outside Git and shell history**. The exact source database and restored target database must be separate.
- Least-privileged PostgreSQL account able to obtain the Packory advisory lock and read all relevant tables; S3 ListBucketVersions/GetObjectVersion and target PutObject rights.
- S3 source and target bucket **versioning enabled**, unique non-empty `--prefix`. Default endpoint uses AWS HTTPS; explicit third-party S3 origin must be HTTPS. HTTP loopback permitted only for local test emulator.
- Enough temporary disk to hold the PostgreSQL dump **and every S3 object version**, including historical/quarantine bytes; default object capacity limit is 100 GiB.

## Example (private, isolated operator workstation)

```sh
python3 -m pip install 'boto3>=1.35,<2' 'psycopg[binary]>=3,<4'
# Set PGHOST, PGPORT, PGDATABASE, PGUSER and PGPASSWORD using a secret manager.
# Use short-lived workload credentials / IAM role for S3.
# Check the client versions for the source and target PostgreSQL servers.
pg_dump --version
pg_restore --version
python3 scripts/pg_s3_snapshot.py backup --snapshot /secure/offline-copy-001 \
  --bucket disposable-source-bucket --prefix 'packory/' --writes-stopped-confirmed

python3 scripts/pg_s3_snapshot.py verify --snapshot /secure/offline-copy-001

# Change PGDATABASE and S3 credentials to an entirely separate EMPTY target.
python3 scripts/pg_s3_snapshot.py restore --snapshot /secure/offline-copy-001 \
  --target-bucket disposable-restore-bucket \
  --writes-stopped-confirmed --isolated-restore-confirmed
```

**Never commit the resulting snapshot/report, database names, bucket names, logs, object keys, personal data, cloud credentials or operator paths to the public repository.**

## Guarantees and boundaries

**Works in code:** a versioned offline snapshot format, per-object SHA-256 verification, explicit freeze/lease precondition, isolated current-state restore, and PostgreSQL per-table row fingerprint comparison for schema 2 and newer snapshots. Formats 3 and 4 on Packory database V7 additionally require Skill approval decisions and MCP Registry review/audit tables to exist **before taking a backup**, and both compare those four tables against an isolated restore. Format 4 also validates Maven metadata references for database V11+. For V13, V14 and V15 it additionally covers the required feed npm tags, Cargo yank records and npm deprecations, respectively, including their reference inventories. For database schema V16, table fingerprints also cover the npm artifact digest table (`npm_digests`). Legacy schema 1 snapshots verify only recorded row counts. **Legacy schema 2 snapshots generated against Packory database V7 also lack full Skill/MCP approval-ledger fingerprint coverage.** They remain readable for compatibility but must not be accepted as complete release/identity recovery evidence. Both limitations require independent inspection before an operational restore. The fingerprint format uses PostgreSQL JSON rendering and C collation; use compatible PostgreSQL versions when comparing source and target.

**Tests:** Synthetic S3 and snapshot-corruption tests in `tests/test_pg_s3_snapshot.py` and `tests/test_pg_s3_snapshot_feeds.py` (CI), including detection of changed metadata without changed row counts and tampered feed inventories, and missing/tampered Skill approval and MCP Registry review fingerprints. CI exercises an isolated restore against a real PostgreSQL 16 service and a Moto S3 emulator, but there is no independent real-provider recovery acceptance. These hashes do not prove referential integrity between every metadata record and artifact bytes or successful native-client reads.

**Not officially Packory-supported/production-recommended:** full coordinated restoration on the actual provider, independently measured RPO/RTO, large dataset performance, history/retention/legal hold reconstruction, migration of storage credentials, key rotation, DB sequences post-restore or native client integrity verification across all six adapters. `pg_restore --single-transaction` cannot reverse already written S3 objects after failure.

**Critical historical-version limitation:** backup archives every S3 version, but automated restore materializes only *current live generations*. Original S3-assigned VersionIds, delete markers, object retention, legal holds, lifecycle policy and timestamps are **not** recreated. An operator must retain and protect historical backup evidence separately and explicitly review these semantics before any production restore. This does **not** close M1.1/M1.2 real-provider or MS6 release gates.

For the production release checklist see [release gates](release-gates.md) and the [S3 provider probe](s3-provider-conformance.md).
