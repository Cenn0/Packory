"""Exchange immutable builds using private Raw feeds. Python 3.11+, standard library."""
import argparse
import hashlib
import http.client
import json
import os
from pathlib import Path
import re
import sys
import tempfile
import time
from urllib.parse import urlsplit


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def digest(data):
    return hashlib.sha256(data).hexdigest()


def unique(pairs):
    result = dict(pairs)
    require(len(result) == len(pairs), "duplicate manifest field")
    return result


def manifest(path):
    with path.open("rb") as stream:
        data = stream.read(16385)
    require(len(data) <= 16384, "manifest too large")
    doc = json.loads(data.decode("utf8"), object_pairs_hook=unique)
    names = "project task workflow platform toolchain producer artifact".split()
    hashes = "configuration_sha256 lock_sha256 sha256".split()
    numbers = "size run attempt expires".split()
    require(isinstance(doc, dict) and set(doc) == set(names + hashes + numbers +
            ["feed", "repository", "commit", "schema"]), "unexpected manifest fields")
    require(doc["schema"] == "build-v1", "unknown schema")
    require(re.fullmatch("[a-z][a-z0-9-]{1,62}[a-z0-9]", doc["feed"]), "invalid feed")
    for key in names:
        require(re.fullmatch(r"[a-z0-9][a-z0-9_-]{0,62}", doc[key]), "invalid " + key)
    require(re.fullmatch(r"[A-Za-z0-9_-]+/[A-Za-z0-9_.-]+", doc["repository"])
            and len(doc["repository"]) <= 200 and "/." not in doc["repository"], "invalid repository")
    require(re.fullmatch("[0-9a-f]{40}", doc["commit"]), "full source revision required")
    for key in hashes:
        require(re.fullmatch("[0-9a-f]{64}", doc[key]), "invalid " + key)
    for key in numbers:
        require(type(doc[key]) is int and 0 < doc[key] < 2**63, "invalid " + key)
    require(doc["expires"] > time.time(), "expired build")
    return doc, json.dumps(doc, sort_keys=True, separators=(",", ":")).encode()


class Feed:
    def __init__(self, base, feed, token):
        url = urlsplit(base)
        require(url.hostname and url.username is None and not url.query and not url.fragment
                and url.path in ("", "/"), "expected registry origin")
        local = url.scheme == "http" and url.hostname in ("127.0.0.1", "::1")
        require(local or url.scheme == "https", "HTTPS required outside loopback")
        require(token and token.isascii() and all(32 < ord(c) < 127 for c in token), "missing or invalid feed grant")
        self.connect = http.client.HTTPConnection if local else http.client.HTTPSConnection
        self.host = url.netloc
        self.prefix = f"/feeds/{feed}/raw/"
        self.token = token

    def request(self, key, *, upload=None, size=0, output=None):
        client = self.connect(self.host, timeout=60)
        try:
            headers = {"Authorization": "Bearer " + self.token}
            if upload is not None:
                headers.update({"Content-Length": str(size), "Content-Type": "application/octet-stream"})
                client.request("PUT", self.prefix + key, upload, headers)
                status = client.getresponse().status
                require(status in (201, 409), f"publication failed (HTTP {status})")
                return
            client.request("GET", self.prefix + key, headers=headers)
            response = client.getresponse()
            require(response.status == 200, f"read failed (HTTP {response.status})")
            h = hashlib.sha256()
            count = 0
            while chunk := response.read(min(65536, size + 1 - count)):
                count += len(chunk)
                require(count <= size, "unexpected extra data")
                h.update(chunk)
                if output is not None:
                    output.write(chunk)
            require(count == size, "incomplete download")
            return h.hexdigest()
        finally:
            client.close()


def exchange(action, path, file, origin, reader, writer=None, *, expected=None):
    require(action in ("publish", "fetch", "verify"), "invalid operation")
    require((file is None) == (action == "verify"), "unexpected or missing file")
    doc, data = manifest(path)
    pin = digest(data)
    if expected is not None:
        require(expected == pin, "unexpected manifest digest")
    feed = Feed(origin, doc["feed"], reader)
    payload = "build-" + doc["artifact"] + "/" + doc["sha256"]
    receipt = "manifest-" + doc["artifact"] + "/" + pin
    size = doc["size"]
    if action == "publish":
        sender = Feed(origin, doc["feed"], writer)
        with file.open("rb") as source, tempfile.TemporaryFile() as copy:
            h = hashlib.sha256()
            while chunk := source.read(65536):
                require(copy.tell() + len(chunk) <= size, "unexpected input size")
                h.update(chunk)
                copy.write(chunk)
            require(copy.tell() == size and h.hexdigest() == doc["sha256"], "input mismatch")
            copy.seek(0)
            sender.request(payload, upload=copy, size=size)
        require(feed.request(payload, size=size) == doc["sha256"], "published bytes differ")
        require(doc["expires"] > time.time(), "expired before publication")
        sender.request(receipt, upload=data, size=len(data))
    require(feed.request(receipt, size=len(data)) == pin, "manifest mismatch")
    if action == "verify":
        require(feed.request(payload, size=size) == doc["sha256"], "digest mismatch")
    if action == "fetch":
        with tempfile.TemporaryDirectory(dir=file.parent) as tmp:
            staged = Path(tmp) / "download"
            with staged.open("xb") as output:
                require(feed.request(payload, size=size, output=output) == doc["sha256"], "digest mismatch")
            require(doc["expires"] > time.time(), "expired during download")
            os.link(staged, file)
    if action != "fetch":
        require(doc["expires"] > time.time(), "expired during exchange")
    return pin


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=["pin", "publish", "fetch", "verify"])
    parser.add_argument("manifest", type=Path, help="independently trusted build-v1 JSON")
    parser.add_argument("file", type=Path, nargs="?")
    parser.add_argument("--expected", help="canonical manifest SHA-256 from the trusted task record")
    args = parser.parse_args()
    try:
        if args.action == "pin":
            require(args.file is None and args.expected is None, "pin takes only the manifest")
            pin = digest(manifest(args.manifest)[1])
        else:
            if args.action != "publish":
                require(args.expected is not None, "consumer requires --expected")
            pin = exchange(args.action, args.manifest, args.file, os.environ["PACKORY_ORIGIN"],
                           os.environ.get("PACKORY_FEED_READ"), os.environ.get("PACKORY_FEED_PUBLISH"),
                           expected=args.expected)
        print(json.dumps({"action": args.action, "manifest_sha256": pin}))
    except (OSError, KeyError, TypeError, RecursionError, ValueError, http.client.HTTPException) as exc:
        print("Build handoff failed:", str(exc) if type(exc) is ValueError else type(exc).__name__,
              file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
