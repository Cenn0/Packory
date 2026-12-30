"""Integration checks with an isolated, temporary Packory server."""
import http.client
import json
import os
from pathlib import Path
import secrets
import socket
import subprocess
import sys
import tempfile
import time
import unittest

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "scripts"))
from build_handoff import Feed, digest, exchange, manifest, receipt_name


class Handoff(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        tmp = tempfile.TemporaryDirectory()
        cls.addClassCleanup(tmp.cleanup)
        cls.root = Path(tmp.name)
        cls.admin = secrets.token_hex(32)
        with socket.socket() as sock:
            sock.bind(("127.0.0.1", 0))
            cls.port = sock.getsockname()[1]
        cls.origin = f"http://127.0.0.1:{cls.port}"
        env = {k: v for k, v in os.environ.items()
               if not k.startswith(("ASPNETCORE_", "PACKORY_"))}
        env.update(PACKORY_ADMIN_TOKEN=cls.admin, PACKORY_DATA_DIRECTORY=str(cls.root / "data"),
                   PACKORY_PUBLIC_BASE_URL=cls.origin, ASPNETCORE_URLS=cls.origin)
        proc = subprocess.Popen(["dotnet", str(ROOT / "src/Packory/bin/Release/net10.0/Packory.dll")],
                                env=env, cwd=cls.root, stdout=subprocess.DEVNULL)
        cls.addClassCleanup(proc.wait, 10)
        cls.addClassCleanup(proc.terminate)
        for _ in range(100):
            if proc.poll() is not None:
                raise RuntimeError("local server stopped")
            client = http.client.HTTPConnection("127.0.0.1", cls.port, timeout=3)
            try:
                client.request("GET", "/health/ready")
                if client.getresponse().status == 200:
                    break
            except OSError:
                pass
            finally:
                client.close()
            time.sleep(.15)
        else:
            raise RuntimeError("readiness timeout")

        def post(path, body):
            client = http.client.HTTPConnection("127.0.0.1", cls.port, timeout=10)
            try:
                client.request("POST", path, json.dumps(body) if body else b"",
                               {"Authorization": "Bearer " + cls.admin, "Content-Type": "application/json"})
                result = client.getresponse()
                if not 200 <= result.status < 300:
                    raise RuntimeError(f"fixture setup failed: HTTP {result.status}")
                return result.read()
            finally:
                client.close()

        for feed in ("alpha-feed", "beta-feed"):
            post("/api/v1/admin/feeds/drafts", dict(id=feed, kind="raw", mode="hosted", displayName="Synthetic"))
            post("/api/v1/admin/feeds/" + feed + "/activate", None)

        def grant(role, scope):
            return json.loads(post("/api/admin/tokens", dict(role=role, namespace="feed:" + scope,
                                                             expiresInHours=1)))["token"]
        cls.read = grant("read", "alpha-feed:read")
        cls.write = grant("write", "alpha-feed:publish")
        cls.other = grant("read", "beta-feed:read")

    def setUp(self):
        tmp = tempfile.TemporaryDirectory(dir=self.root)
        self.addCleanup(tmp.cleanup)
        self.src, self.dst, self.spec = [Path(tmp.name) / x for x in ("input", "output", "build.json")]
        data = self.id().encode() * 2048
        self.src.write_bytes(data)
        self.doc = dict(schema="build-v1", feed="alpha-feed", artifact="sample", project="demo", task="task-1",
                        repository="example/demo", workflow="compile", producer="ci", platform="linux-x64",
                        toolchain="sdk-10", configuration_sha256="b"*64, lock_sha256="c"*64, commit="a"*40,
                        sha256=digest(data), size=len(data), run=100, attempt=1, expires=int(time.time())+600)
        self.spec.write_text(json.dumps(self.doc))

    def publish(self):
        return exchange("publish", self.spec, self.src, self.origin, self.read, self.write)

    def fetch(self):
        return exchange("fetch", self.spec, self.dst, self.origin, self.read)

    def test_artifact_suffix_matches_raw_coordinates(self):
        for name in ("sample-", "sample_"):
            with self.subTest(name=name):
                self.spec.write_text(json.dumps({**self.doc, "artifact": name}))
                with self.assertRaisesRegex(ValueError, "invalid artifact"):
                    manifest(self.spec)
        for name in ("a", "1", "sample_1", "sample-a"):
            with self.subTest(name=name):
                self.spec.write_text(json.dumps({**self.doc, "artifact": name}))
                self.assertEqual(self.publish(), digest(manifest(self.spec)[1]))

    def test_roundtrip_retry_no_overwrite(self):
        pin = self.publish()
        self.assertEqual(self.publish(), pin)
        self.assertEqual(self.fetch(), pin)
        self.assertEqual(self.dst.read_bytes(), self.src.read_bytes())
        with self.assertRaises(FileExistsError):
            self.fetch()

    def test_cli_independent_pin_and_read_only_verification(self):
        def run(*args, consumer=True):
            env = dict(os.environ, PACKORY_ORIGIN=self.origin, PACKORY_FEED_READ=self.read)
            env.pop("PACKORY_FEED_PUBLISH", None)
            if not consumer:
                env["PACKORY_FEED_PUBLISH"] = self.write
            return subprocess.run([sys.executable, ROOT / "scripts/build_handoff.py", *args],
                                  env=env, capture_output=True, text=True, timeout=20)

        pin = json.loads(run("pin", self.spec).stdout)["manifest_sha256"]
        self.assertEqual(run("publish", self.spec, self.src, consumer=False).returncode, 0)
        query = ["alpha-feed", "demo", "task-1", "a"*40]
        page = json.loads(run("find", *query).stdout)
        self.assertIn(pin, page["unverified_candidates"])
        self.assertIsNone(page["next_cursor"])
        self.assertNotEqual(run("find", "beta-feed", *query[1:]).returncode, 0)
        self.assertEqual(json.loads(run("find", *query[:-1], "b"*40).stdout)["unverified_candidates"], [])
        recovered = self.dst.with_suffix(".json")
        self.assertNotEqual(run("resolve", *query, "--expected", "0"*64, "--output", recovered).returncode, 0)
        self.assertFalse(recovered.exists())
        self.assertEqual(run("resolve", *query, "--expected", pin, "--output", recovered).returncode, 0)
        self.assertEqual(manifest(recovered), manifest(self.spec))
        self.assertNotEqual(run("resolve", *query, "--expected", pin, "--output", recovered).returncode, 0)
        self.assertEqual(run("verify", self.spec, "--expected", pin).returncode, 0)
        self.assertNotEqual(run("fetch", self.spec, self.dst).returncode, 0)
        self.assertNotEqual(run("fetch", self.spec, self.dst, "--expected", "0"*64).returncode, 0)
        self.assertFalse(self.dst.exists())
        self.assertEqual(run("fetch", recovered, self.dst, "--expected", pin).returncode, 0)
        self.assertEqual(self.dst.read_bytes(), self.src.read_bytes())

    def test_wrong_grant_and_revision(self):
        self.publish()
        with self.assertRaisesRegex(ValueError, "403"):
            exchange("fetch", self.spec, self.dst, self.origin, self.other)
        for key, value in [("commit", "d"*40), ("project", "other"), ("attempt", 2)]:
            self.spec.write_text(json.dumps({**self.doc, key: value}))
            with self.assertRaisesRegex(ValueError, "404"):
                self.fetch()
        self.assertFalse(self.dst.exists())

    def test_input_and_manifest_rejected(self):
        self.src.write_bytes(b"bad")
        with self.assertRaises(ValueError):
            self.publish()
        for key, value in [("expires", 1), ("extra", True), ("size", True), ("feed", "../x")]:
            self.spec.write_text(json.dumps({**self.doc, key: value}))
            with self.assertRaises(ValueError):
                manifest(self.spec)
        self.spec.write_text('{"run":2,' + json.dumps(self.doc)[1:])
        with self.assertRaisesRegex(ValueError, "duplicate"):
            manifest(self.spec)

    def test_legacy_receipt_only_by_explicit_request(self):
        sender = Feed(self.origin, self.doc["feed"], self.write)
        data = self.src.read_bytes()
        sender.request("build-sample/" + digest(data), upload=data, size=len(data))
        _, raw = manifest(self.spec)
        sender.request("manifest-sample/" + digest(raw), upload=raw, size=len(raw))
        with self.assertRaisesRegex(ValueError, "404"):
            self.fetch()
        self.assertEqual(exchange("fetch", self.spec, self.dst, self.origin, self.read,
                                  expected=digest(raw), legacy=True), digest(raw))
        self.assertEqual(data, self.dst.read_bytes())

    def test_paged_discovery_rechecks_feed_and_query(self):
        feed = Feed(self.origin, "alpha-feed", self.read)
        sender = Feed(self.origin, "alpha-feed", self.write)
        name = receipt_name("paging", "check", "a"*40)
        pins = []
        for i in range(21):
            data = str(i).encode()
            pins.append(digest(data))
            sender.request(name + "/" + pins[-1], upload=data, size=len(data))
        first = feed.candidates(name)
        self.assertEqual(first["unverified_candidates"], sorted(pins)[:20])
        second = feed.candidates(name, first["next_cursor"])
        self.assertEqual(second["unverified_candidates"], sorted(pins)[20:])
        with self.assertRaisesRegex(ValueError, "400"):
            feed.candidates(receipt_name("paging", "other", "a"*40), first["next_cursor"])

    def test_partial_and_conflicting_publication(self):
        sender = Feed(self.origin, self.doc["feed"], self.write)
        bad = b"x" * self.doc["size"]
        sender.request("build-sample/" + self.doc["sha256"], upload=bad, size=len(bad))
        with self.assertRaisesRegex(ValueError, "published bytes differ"):
            self.publish()
        with self.assertRaisesRegex(ValueError, "404"):
            self.fetch()
        _, data = manifest(self.spec)
        sender.request(receipt_name("demo", "task-1", "a"*40) + "/" + digest(data), upload=data, size=len(data))
        with self.assertRaisesRegex(ValueError, "digest mismatch"):
            self.fetch()
        self.assertFalse(self.dst.exists())
