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
toolchain identifiers. The configuration and lock digests cover exact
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
manifest-{artifact}/{manifest_sha256}. The second digest covers UTF-8 JSON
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
