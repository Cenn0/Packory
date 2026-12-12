#!/usr/bin/env python3
"""Real Keycloak + Packory MCP Streamable HTTP authorization smoke, synthetic only.

Uses only Python stdlib; tokens are injected via ephemeral environment variables
and are never printed, stored in repository files or sent to arbitrary hosts.
"""
import hashlib
import json
import os
import urllib.error
import urllib.request

BASE = os.environ["PACKORY_TEST_MCP_BASE"]
REGULAR = os.environ["PACKORY_TEST_MCP_REGULAR_TOKEN"]
VALIDATION = os.environ["PACKORY_TEST_MCP_VALIDATION_TOKEN"]
assert BASE in ("http://127.0.0.1:18083", "http://localhost:18083")


def decode(content):
    text = content.decode("utf-8")
    if text.lstrip().startswith("{"):
        return json.loads(text)
    for line in text.splitlines():
        if line.startswith("data:"):
            item = json.loads(line[5:].strip())
            if item.get("id") is not None:
                return item
    raise AssertionError("MCP did not return a JSON-RPC response")


class Session:
    def __init__(self, token):
        self.token = token
        # MCP 2026-07-28 is stateless: there is no initialize handshake.
        # Every request carries version/client metadata and mirrored headers.

    def post(self, method, params, id_number):
        payload = {"jsonrpc": "2.0", "method": method}
        request_params = dict(params or {})
        request_params["_meta"] = {
            "io.modelcontextprotocol/protocolVersion": "2026-07-28",
            "io.modelcontextprotocol/clientInfo": {
                "name": "packory-validation-security-smoke", "version": "1.0.0"
            },
            "io.modelcontextprotocol/clientCapabilities": {},
        }
        payload["params"] = request_params
        if id_number is not None:
            payload["id"] = id_number
        headers = {
            "Authorization": "Bearer " + self.token,
            "Content-Type": "application/json",
            "Accept": "application/json, text/event-stream",
            "Mcp-Protocol-Version": "2026-07-28",
            "Mcp-Method": method,
        }
        if method == "tools/call":
            headers["Mcp-Name"] = request_params["name"]
        request = urllib.request.Request(
            BASE + "/mcp", json.dumps(payload).encode("utf-8"),
            headers=headers, method="POST",
        )
        try:
            with urllib.request.urlopen(request, timeout=20) as response:
                body = response.read(128 * 1024 + 1)
        except urllib.error.HTTPError as exc:
            # Never include HTTP header dump or request details (contains token).
            return {"http_status": exc.code}
        if len(body) > 128 * 1024:
            raise AssertionError("MCP response exceeds bounded contract")
        if id_number is None:
            return {}
        return decode(body)


def call(session, tool, arguments, call_id):
    return session.post("tools/call", {"name": tool, "arguments": arguments}, call_id)


reader = Session(REGULAR)
ordinary_tools = reader.post("tools/list", {}, 2)
assert "result" in ordinary_tools, ordinary_tools
assert any(tool["name"] == "search_artifacts"
           for tool in ordinary_tools["result"]["tools"])
denied = call(reader, "get_validation_findings", {"alias": "synthetic-run"}, 3)
assert denied.get("error") or denied.get("result", {}).get("isError") \
    or denied.get("http_status") in (401, 403), "Catalog token accessed validation results"
assert "SYNTHETIC_PASS" not in json.dumps(denied)

validated = Session(VALIDATION)
listing = call(validated, "list_validation_runs", {}, 4)
assert "result" in listing and not listing["result"].get("isError"), listing
assert "synthetic-run" in json.dumps(listing), "Validated run not listed"
findings = call(validated, "get_validation_findings", {"alias": "synthetic-run"}, 5)
assert "result" in findings and not findings["result"].get("isError"), findings
body = json.dumps(findings)
assert "SYNTHETIC_PASS" in body and "rsa_pss_sha256_verified" in body, "Missing signed findings"
unknown = call(validated, "get_validation_findings", {"alias": "unknown"}, 6)
assert "unavailable" in json.dumps(unknown)
print("Real Keycloak MCP scope isolation, signed synthetic export and missing-alias tests passed.")

# Synthetic data in two isolated feeds with identical coordinates.
from build_handoff import receipt_name

def seed(path, data, method="POST"):
    request = urllib.request.Request(BASE + path, data=data, method=method, headers={
        "Authorization": "Bearer " + os.environ["PACKORY_TEST_BUILD_ADMIN"],
        "Content-Type": "application/json" if method == "POST" else "application/octet-stream"})
    with urllib.request.urlopen(request, timeout=15) as result:
        assert result.status in (200, 201)

query = dict(feedId="alpha-feed", project="demo", task="task-1", commit="a" * 40)
name = receipt_name("demo", "task-1", query["commit"])
payload = b"synthetic-receipt"
pin = hashlib.sha256(payload).hexdigest()
for feed in ("alpha-feed", "beta-feed"):
    seed("/api/v1/admin/feeds/drafts", json.dumps(dict(
        id=feed, mode="hosted", kind="raw", displayName="Synthetic")).encode())
    seed("/api/v1/admin/feeds/" + feed + "/activate", b"")
    seed("/feeds/" + feed + "/raw/" + name + "/" + pin, payload, "PUT")
lookup = call(reader, "find_project_artifacts", query, 7)
assert "result" in lookup and not lookup["result"].get("isError") and pin in json.dumps(lookup)
for session, feed in ((reader, "beta-feed"), (validated, "alpha-feed")):
    denied = call(session, "find_project_artifacts", dict(query, feedId=feed), 8)
    assert denied.get("error") or denied.get("result", {}).get("isError")
    assert pin not in json.dumps(denied)
seed("/api/v1/admin/feeds/alpha-feed/deactivate", b"")
hidden = call(reader, "find_project_artifacts", query, 9)
assert "unavailable" in json.dumps(hidden) and pin not in json.dumps(hidden)
print("Keycloak private build discovery passed for exact grant, denial and deactivation.")
