# Verified build handoff over a private Raw feed

A producer and consumer agree on the **entire expected manifest** via an
independent, trusted channel such as an approved CI record. The consumer
compares that record to the requested task, revision, run, platform, toolchain
and input digests before invoking the client. Never use a manifest supplied
only by the feed as the trust anchor. The workflow run and attempt identify
the original evidence in the source repository. This client checks bytes
and freshness only. It cannot certify the producer or decide whether CI passed.

## Setup

Use Python 3.11+ with a dedicated private hosted Raw feed, separate from
public sources. Set PACKORY_ORIGIN to the trusted HTTPS origin without a
path. Plain HTTP is restricted to numeric loopback for local tests. Supply
PACKORY_FEED_READ from the runtime secret store with the exact feed read
grant. Only the producer also needs PACKORY_FEED_PUBLISH for that feed.
Keep grants, real manifests, source mappings and logs outside public Git.
No admin token is needed. The client never follows redirects.

## build-v1

This synthetic shape illustrates the required fields. Replace all example
values with independently verified inputs. Expiration uses Unix seconds.
The example is intentionally expired. Use immutable, version-specific
toolchain identifiers. Artifact names use 1–63 lowercase ASCII letters, digits, hyphens or underscores
and must start and end with a letter or digit. The configuration and lock digests cover exact
bytes agreed on by the project. The run and attempt are positive integers.

```json
{
  "schema": "build-v1",
  "feed": "sample-builds",
  "project": "demo",
  "task": "task-1",
  "repository": "example/demo",
  "commit": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
  "workflow": "compile",
  "run": 100,
  "attempt": 1,
  "platform": "linux-x64",
  "toolchain": "sdk-10-0-402",
  "producer": "ci",
  "artifact": "sample",
  "configuration_sha256": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
  "lock_sha256": "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
  "size": 3,
  "sha256": "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
  "expires": 1700000000
}
```

```sh
python3 scripts/build_handoff.py pin build.json
python3 scripts/build_handoff.py publish build.json input.bin
python3 scripts/build_handoff.py verify build.json --expected "$EXPECTED_MANIFEST_SHA256"
python3 scripts/build_handoff.py fetch build.json output.bin --expected "$EXPECTED_MANIFEST_SHA256"
```

The offline pin command computes the canonical digest for the independently
reviewed task record. Deliver that digest separately from the downloaded
manifest. Both consumer commands require this trusted value. Verify reads
the full payload without installing it. Fetch includes verification, so use
one consumer command per task to avoid redundant downloads.

The producer snapshots input into temporary storage and checks it before
upload. Coordinates are build-{artifact}/{sha256} followed by
manifest-v1-{query_sha256}/{manifest_sha256}. The second digest covers UTF-8 JSON
with sorted keys, compact separators and no trailing newline. A retry accepts
an immutable conflict only after verifying the stored bytes. Partial uploads
without a matching manifest cannot be fetched through this client.

The destination directory must be trusted, writable and support hard links.
The consumer installs a new file only after checking the exact receipt,
length, expiration and SHA-256. Existing destinations are never overwritten.
A nonzero exit means no successful handoff. Recheck the upstream record
and use the approved original artifact path if necessary. No downloaded
content is executed. Expiry affects client acceptance, not server retention.
Budget for both files and for orphaned payloads. Raw feeds retain immutable
content and enforce their configured quotas.

## Acceptance

After a Release build, run
`python3 -m unittest discover -s tests -p test_build_handoff.py -v`.
This exercises a disposable loopback server and synthetic feeds. Cross-host
delivery, independent provenance review, disaster recovery and operational
cost measurements require separate deployment evidence.

## Private discovery

Use a feed per authorization boundary. Project and task labels filter results
within a feed. Every reader of a feed can see its full Raw contents. The
query digest is SHA-256 over the ASCII string project/task/commit with two
literal slashes and no trailing newline. The full commit is 40 lowercase hex
characters. Project and task use the same lowercase identifiers as build-v1.

```sh
python3 scripts/build_handoff.py find sample-builds demo task-1 "$COMMIT"
python3 scripts/build_handoff.py resolve sample-builds demo task-1 "$COMMIT" \
    --expected "$EXPECTED_MANIFEST_SHA256" --output recovered.json
python3 scripts/build_handoff.py fetch recovered.json output.bin \
    --expected "$EXPECTED_MANIFEST_SHA256"
```

Discovery is optional and returns up to 20 unverified candidate digests at a
time. Pass the returned next_cursor to find with --cursor for the next page.
A digest from search cannot substitute for the independent task record.
Candidates may be expired or untrusted. Resolve requires a pinned digest,
validates the feed, project, task, commit and expiry, and creates a new file.
For receipts published by the original client with manifest-{artifact} names,
use fetch or verify with the original manifest, --expected and --legacy-receipt.
They are outside the discovery index. No automatic fallback or re-publication occurs.

### Optional MCP lookup

Set PACKORY_BUILD_DISCOVERY_ENABLED=true only on an MCP-enabled deployment
with OIDC configured. The existing /mcp endpoint registers the read-only
find_project_artifacts tool. Parameters are feedId, project, task, commit
and optional cursor. Every call requires a validated JWT with packory.read
and an explicit packory_feed claim of the form sample-builds:read.
Neither a general administrative role nor a publish-only grant satisfies
this check. Managed feed tokens use the CLI over Raw, never the global MCP
endpoint. Use the CLI for feed-only clients that should not see the global
catalog. MCP and Raw pagination cursors are specific to their own interface.

The tool returns receipt digests only. It never fetches a payload, certifies
a run, or authorizes execution. Disable the option and restart to remove
the tool. The CLI remains usable with exact private feed grants.
