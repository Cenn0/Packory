#!/usr/bin/env python3
"""Offline, fail-closed release-evidence verifier. Never executes Packory deployments.

A valid operator signature protects the manifest, but does NOT establish that
the cited real-provider tests actually happened: humans must independently
qualify evidence and custody before signing. This script never prints evidence.
"""
import argparse
import datetime as dt
import hashlib
import json
import pathlib
import re
import subprocess
import sys
import tarfile

GATES = (
    "pg_s3_restore",
    "real_s3_provider",
    "writer_fencing",
    "multi_node_protocol",
    "security_audit",
    "slo_faults",
    "load_interop",
    "supply_chain",
)
FILE = re.compile(r"\A[a-z0-9][a-z0-9._-]{0,99}\.json\Z")
DIGEST = re.compile(r"\A[0-9a-f]{64}\Z")
SHA = re.compile(r"\A[0-9a-f]{40}\Z")
KEY_ID = re.compile(r"\A[A-Za-z0-9_-]{1,64}\Z")
RELEASE_TAG = re.compile(
    r"\Av(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-(alpha|beta|rc)\.(0|[1-9][0-9]*))?\Z"
)
OCI_DIGEST = re.compile(r"\Asha256:[0-9a-f]{64}\Z")
OCI_FILENAME = "packory.oci.tar"
OCI_IMAGE = "ghcr.io/cenn0/packory"
OCI_MANIFEST = "application/vnd.oci.image.manifest.v1+json"
OCI_CONFIG = "application/vnd.oci.image.config.v1+json"
MAX_MANIFEST = 32768
MAX_REPORT = 2 * 1024 * 1024
MAX_RELEASE_ASSET = 2 * 1024 * 1024 * 1024 - 1
MAX_OCI_JSON = 4 * 1024 * 1024


class Rejected(ValueError):
    pass


def exact(obj, keys):
    if type(obj) is not dict or set(obj) != set(keys):
        raise Rejected("schema_invalid")
    return obj


def no_duplicate_keys(pairs):
    obj = {}
    for key, value in pairs:
        if key in obj:
            raise Rejected("schema_duplicate_key")
        obj[key] = value
    return obj


def reject_nonfinite_json(_value):
    raise Rejected("report_invalid")


def bounded_file(path, maximum):
    if path.is_symlink() or not path.is_file():
        raise Rejected("file_unavailable")
    with path.open("rb") as handle:
        value = handle.read(maximum + 1)
    if len(value) > maximum:
        raise Rejected("file_too_large")
    return value


def utc_timestamp(value):
    if not isinstance(value, str) or not re.fullmatch(
        r"[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z", value
    ):
        raise Rejected("timestamp_invalid")
    try:
        return dt.datetime.strptime(value, "%Y-%m-%dT%H:%M:%SZ").replace(
            tzinfo=dt.timezone.utc
        )
    except ValueError as exc:
        raise Rejected("timestamp_invalid") from exc


def load_object(raw):
    try:
        value = json.loads(raw.decode("utf-8", errors="strict"), object_pairs_hook=no_duplicate_keys,
                           parse_constant=reject_nonfinite_json)
    except (UnicodeDecodeError, json.JSONDecodeError) as exc:
        raise Rejected("json_invalid") from exc
    if type(value) is not dict:
        raise Rejected("json_object_required")
    return value


def verify_asset(path, record, name):
    size, digest = record["bytes"], record["sha256"]
    if (record["name"] != name or type(size) is not int or not 0 < size <= MAX_RELEASE_ASSET
            or not isinstance(digest, str) or not DIGEST.fullmatch(digest)
            or path.is_symlink() or not path.is_file() or path.stat().st_size != size):
        raise Rejected("release_asset_invalid")
    with path.open("rb") as stream:
        if hashlib.file_digest(stream, "sha256").hexdigest() != digest:
            raise Rejected("release_asset_digest_mismatch")


def verify_oci_manifest(path, expected_digest, source_sha):
    if not isinstance(expected_digest, str) or not OCI_DIGEST.fullmatch(expected_digest):
        raise Rejected("oci_manifest_digest_invalid")
    with tarfile.open(path, "r:") as archive:
        members = {}
        for member in archive:
            name = member.name.removeprefix("./")
            if len(members) >= 512 or name in members:
                raise Rejected("oci_archive_inventory_invalid")
            members[name] = member

        def read(name):
            member = members.get(name)
            if not member or not member.isfile() or not 0 < member.size <= MAX_OCI_JSON:
                raise Rejected("oci_archive_member_invalid")
            with archive.extractfile(member) as stream:
                return stream.read()

        def blob(descriptor, media_type, digest):
            if (type(descriptor) is not dict or descriptor.get("mediaType") != media_type
                    or descriptor.get("digest") != digest or type(descriptor.get("size")) is not int
                    or "urls" in descriptor or "data" in descriptor):
                raise Rejected("oci_descriptor_invalid")
            data = read("blobs/sha256/" + digest[7:])
            if len(data) != descriptor["size"] or "sha256:" + hashlib.sha256(data).hexdigest() != digest:
                raise Rejected("oci_manifest_digest_mismatch")
            return load_object(data)

        index = load_object(read("index.json"))
        manifests = index.get("manifests")
        if (load_object(read("oci-layout")) != {"imageLayoutVersion": "1.0.0"}
                or index.get("schemaVersion") != 2 or type(manifests) is not list or len(manifests) != 1):
            raise Rejected("oci_archive_layout_invalid")
        manifest = blob(manifests[0], OCI_MANIFEST, expected_digest)
        config_ref = manifest.get("config")
        digest = config_ref.get("digest") if type(config_ref) is dict else None
        if not isinstance(digest, str) or not OCI_DIGEST.fullmatch(digest):
            raise Rejected("oci_config_digest_invalid")
        config = blob(config_ref, OCI_CONFIG, digest)
        image_config = config.get("config")
        labels = image_config.get("Labels") if type(image_config) is dict else None
        if (manifest.get("schemaVersion") != 2 or manifest.get("mediaType") != OCI_MANIFEST
                or config.get("os") != "linux" or config.get("architecture") != "amd64"
                or type(labels) is not dict or labels.get("org.opencontainers.image.revision") != source_sha
                or labels.get("org.opencontainers.image.source") != "https://github.com/Cenn0/Packory"):
            raise Rejected("oci_image_identity_mismatch")


def verify_candidate(doc, directory, source_sha, release_tag, candidate_release_id):
    if (not isinstance(release_tag, str) or len(release_tag) > 100 or not RELEASE_TAG.fullmatch(release_tag)
            or type(candidate_release_id) is not int or candidate_release_id < 1
            or doc["release_tag"] != release_tag or type(doc["candidate_release_id"]) is not int
            or doc["candidate_release_id"] != candidate_release_id):
        raise Rejected("candidate_identity_mismatch")
    archive_name = f"packory-{release_tag[1:]}-linux-x64.tar.gz"
    distribution = exact(doc["distribution"], ("name", "bytes", "sha256"))
    oci = exact(doc["oci"], ("name", "bytes", "sha256", "manifest_digest", "reference"))
    if oci["reference"] != f"{OCI_IMAGE}:{release_tag[1:]}":
        raise Rejected("oci_release_target_mismatch")
    if directory.is_symlink() or not directory.is_dir() or {item.name for item in directory.iterdir()} != {
        archive_name, OCI_FILENAME
    }:
        raise Rejected("candidate_inventory_mismatch")
    verify_asset(directory / archive_name, distribution, archive_name)
    verify_asset(directory / OCI_FILENAME, oci, OCI_FILENAME)
    verify_oci_manifest(directory / OCI_FILENAME, oci["manifest_digest"], source_sha)
    return {
        "distribution_sha256": distribution["sha256"],
        "oci_archive_sha256": oci["sha256"],
        "oci_manifest_digest": oci["manifest_digest"],
    }


def validate(root, expected_sha, public_key, key_id, now=None, *,
             candidate_dir=None, release_tag=None, candidate_release_id=None, github_output=None):
    root = pathlib.Path(root)
    public_key = pathlib.Path(public_key)
    if root.is_symlink() or not root.is_dir():
        raise Rejected("evidence_root_invalid")
    if not SHA.fullmatch(expected_sha):
        raise Rejected("revision_invalid")
    if not KEY_ID.fullmatch(key_id):
        raise Rejected("key_id_invalid")
    if public_key.is_symlink() or not public_key.is_file():
        raise Rejected("trust_anchor_invalid")
    if b"-----BEGIN PUBLIC KEY-----" not in bounded_file(public_key, 8192):
        raise Rejected("trust_anchor_invalid")

    manifest = root / "release-manifest.json"
    signature = root / "release-manifest.sig"
    raw = bounded_file(manifest, MAX_MANIFEST)
    bounded_file(signature, 8192)
    try:
        doc = json.loads(raw.decode("utf-8", errors="strict"),
                         object_pairs_hook=no_duplicate_keys)
    except (UnicodeDecodeError, json.JSONDecodeError) as exc:
        raise Rejected("schema_invalid") from exc

    candidate_inputs = (candidate_dir, release_tag, candidate_release_id)
    needs_candidate = any(value is not None for value in candidate_inputs)
    if (needs_candidate or github_output is not None) and not all(value is not None for value in candidate_inputs):
        raise Rejected("candidate_inputs_required")
    fields = (
        "schema_version", "revision", "audience", "environment", "verifier_key_id",
        "issued_at", "expires_at", "gates"
    )
    if needs_candidate:
        fields += ("release_tag", "candidate_release_id", "distribution", "oci")
    exact(doc, fields)
    if type(doc["schema_version"]) is not int or doc["schema_version"] != (2 if needs_candidate else 1):
        raise Rejected("schema_version_invalid")
    if (doc["revision"] != expected_sha or
        doc["audience"] != "packory-production-acceptance" or
        doc["environment"] != "isolated-production-like" or
        doc["verifier_key_id"] != key_id):
        raise Rejected("identity_mismatch")

    issued = utc_timestamp(doc["issued_at"])
    expires = utc_timestamp(doc["expires_at"])
    current = now or dt.datetime.now(dt.timezone.utc)
    if (issued > current + dt.timedelta(minutes=5) or expires <= current or
        expires <= issued or expires - issued > dt.timedelta(days=30)):
        raise Rejected("evidence_not_current")

    exact(doc["gates"], GATES)
    observed = set()
    for gate in GATES:
        entry = exact(doc["gates"][gate], ("status", "report", "sha256"))
        filename = entry["report"]
        if (entry["status"] != "pass" or
            not isinstance(filename, str) or not FILE.fullmatch(filename) or
            ".." in filename or
            not isinstance(entry["sha256"], str) or
            not DIGEST.fullmatch(entry["sha256"]) or
            filename in observed):
            raise Rejected("gate_invalid")
        observed.add(filename)
        content = bounded_file(root / filename, MAX_REPORT)
        if hashlib.sha256(content).hexdigest() != entry["sha256"]:
            raise Rejected("evidence_digest_mismatch")
        # A signed hash of arbitrary bytes is not an acceptable JSON report.
        # Only validate syntax and object shape here: a reviewer must still
        # inspect provenance, test coverage and truthful gate conclusions.
        try:
            report = json.loads(content.decode("utf-8", errors="strict"),
                                object_pairs_hook=no_duplicate_keys,
                                parse_constant=reject_nonfinite_json)
        except (UnicodeDecodeError, json.JSONDecodeError) as exc:
            raise Rejected("report_invalid") from exc
        if type(report) is not dict:
            raise Rejected("report_invalid")

    # Validate the detached signature over the EXACT manifest bytes.
    # No shell, no unsigned fallback, no network or agent-selected command.
    try:
        completed = subprocess.run(
            ["openssl", "dgst", "-sha256", "-verify", str(public_key),
             "-signature", str(signature), "-sigopt", "rsa_padding_mode:pss",
             "-sigopt", "rsa_pss_saltlen:-1"],
            input=raw, capture_output=True, timeout=5, check=False,
        )
    except (OSError, subprocess.TimeoutExpired) as exc:
        raise Rejected("signature_verification_unavailable") from exc
    if completed.returncode != 0:
        raise Rejected("signature_invalid")
    if needs_candidate:
        digests = verify_candidate(doc, pathlib.Path(candidate_dir), expected_sha, release_tag, candidate_release_id)
        if github_output is not None:
            with pathlib.Path(github_output).open("a", encoding="utf-8", newline="\n") as output:
                for name, value in digests.items():
                    output.write(f"{name}={value}\n")
    return len(GATES)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--evidence-dir", required=True)
    parser.add_argument("--expected-sha", required=True)
    parser.add_argument("--public-key", required=True)
    parser.add_argument("--key-id", required=True)
    parser.add_argument("--candidate-dir")
    parser.add_argument("--release-tag")
    parser.add_argument("--candidate-release-id", type=int)
    parser.add_argument("--github-output", type=pathlib.Path,
                        help="Emit verified candidate digests to the current Actions step output file")
    args = parser.parse_args(argv)
    try:
        count = validate(args.evidence_dir, args.expected_sha,
                         args.public_key, args.key_id, candidate_dir=args.candidate_dir,
                         release_tag=args.release_tag, candidate_release_id=args.candidate_release_id,
                         github_output=args.github_output)
    except (Rejected, OSError, TypeError, KeyError, tarfile.TarError, RecursionError) as exc:
        code = str(exc) if isinstance(exc, Rejected) else "evidence_invalid"
        print(f"BLOCKED: {code}", file=sys.stderr)
        return 1
    print(f"VERIFIED: {count} signed, digest-bound gate records for requested revision")
    if args.candidate_dir is not None:
        print("VERIFIED: approved candidate distribution and OCI archive for the requested public tag")
    print("Operator must still independently qualify evidence authenticity and adequacy.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
