#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Offline local-fixture tests for the post-publication hosted MCP version warning.

Tests tools/release/lib/mcp_health.py and its integration in tools/release/publish.sh
against local loopback HTTP fixtures only (never contacts any live host or deploys a service).

    python3 -I tools/release/test_mcp_health.py
"""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import importlib.util
import json
import os
from pathlib import Path
import shutil
import socket
import subprocess
import sys
import tempfile
import threading
import time
import unittest

HERE = Path(__file__).resolve().parent
DOCS_SITE = HERE.parent / "docs-site"


def load_module(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    mod = importlib.util.module_from_spec(spec)
    sys.modules[name] = mod
    spec.loader.exec_module(mod)
    return mod


mcp_health = load_module("mcp_health", HERE / "lib/mcp_health.py")
resume_mod = load_module("kiln_resume_mcp_test", HERE / "lib/resume.py")
test_beta = load_module("test_beta_fixture", HERE / "test_beta.py")


def health_json(kiln, bundle, *, ok=True, mod_api="0.2.62"):
    return json.dumps(
        {
            "built": "2026-12-15T00:46:15Z",
            "bundle": bundle,
            "commit": "67826bdea0f02fae36abdc97ec1efe9ed1893cd4",
            "kiln": kiln,
            "modApi": mod_api,
            "ok": ok,
        }
    ).encode("utf-8")


class LocalHealthServer:
    """Loopback-only HTTP fixture server supporting customizable responses, delays, and request counting."""

    def __init__(self, handler_fn):
        self.handler_fn = handler_fn
        self.requests = []
        self._lock = threading.Lock()
        self._stop_event = threading.Event()
        parent = self

        class Handler(BaseHTTPRequestHandler):
            protocol_version = "HTTP/1.1"

            def do_GET(self):
                with parent._lock:
                    parent.requests.append((self.command, self.path))
                parent.handler_fn(self, parent._stop_event)

            def log_message(self, fmt, *args):
                pass

        self.server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.server.daemon_threads = True
        self.port = self.server.server_address[1]
        self.url = f"http://127.0.0.1:{self.port}/kiln/mcp/health"
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)
        self.thread.start()

    def close(self):
        self._stop_event.set()
        self.server.shutdown()
        self.server.server_close()
        self.thread.join(timeout=5)


def static_responder(body, *, status=200, headers=None):
    def handle(req, _stop):
        raw = body.encode("utf-8") if isinstance(body, str) else body
        req.send_response(status)
        extra = headers or {}
        if "Content-Type" not in extra:
            req.send_header("Content-Type", "application/json")
        if "Content-Length" not in extra:
            req.send_header("Content-Length", str(len(raw)))
        for k, v in extra.items():
            req.send_header(k, v)
        req.end_headers()
        if raw:
            req.wfile.write(raw)

    return handle


def make_sdk_dir(parent, version, *, include_kiln=True, include_zip=True):
    folder = Path(parent) / f"kiln-{version}"
    (folder / "sdk").mkdir(parents=True, exist_ok=True)
    if include_kiln:
        (folder / "sdk/kiln").write_bytes(b"\x7fELF")
    if include_zip:
        (folder / f"sdk/kiln-mcp-data-{version}.zip").write_bytes(b"PK")
    return folder


class McpHealthUnit(unittest.TestCase):
    def test_matching_versions_pass_without_warning(self):
        program, bundle = mcp_health.parse_health_payload(health_json("0.2.0-dev.33.5", "0.2.0-dev.33.5"))
        self.assertEqual((program, bundle), ("0.2.0-dev.33.5", "0.2.0-dev.33.5"))
        ok, msg = mcp_health.evaluate_health(program, bundle)
        self.assertTrue(ok, msg)
        self.assertIn("matches active data bundle 0.2.0-dev.33.5", msg)
        self.assertNotIn("WARNING", msg)

    def test_older_program_warns_and_points_at_sdk_release(self):
        with tempfile.TemporaryDirectory(prefix="kiln-mcp-unit-") as tmp:
            d335 = make_sdk_dir(tmp, "0.2.0-dev.33.5")
            ok, msg = mcp_health.evaluate_health(
                "0.2.0-dev.31.31",
                "0.2.0-dev.33.5",
                release_version="0.2.0-dev.33.5",
                release_dir=str(d335),
                host="loothing-vps",
            )
            self.assertFalse(ok)
            self.assertIn("WARNING", msg)
            self.assertIn("0.2.0-dev.31.31", msg)
            self.assertIn("0.2.0-dev.33.5", msg)
            self.assertIn(f"tools/mcp-host/deploy.sh {d335} --host loothing-vps", msg)

    def test_newer_program_passes_without_warning(self):
        ok, msg = mcp_health.evaluate_health("0.2.0-dev.33.6", "0.2.0-dev.33.5")
        self.assertTrue(ok, msg)
        self.assertIn("is newer than active data bundle 0.2.0-dev.33.5", msg)
        self.assertNotIn("WARNING", msg)

    def test_33_9_versus_33_10_numeric_ordering(self):
        self.assertEqual(mcp_health.compare_versions("0.2.0-dev.33.9", "0.2.0-dev.33.10"), -1)
        self.assertEqual(mcp_health.compare_versions("0.2.0-dev.33.10", "0.2.0-dev.33.9"), 1)
        self.assertEqual(mcp_health.compare_versions("0.2.0-dev.33.10", "0.2.0"), -1)
        self.assertEqual(mcp_health.compare_versions("0.2.0", "0.2.0-dev.33.10"), 1)

        ok_old, msg_old = mcp_health.evaluate_health("0.2.0-dev.33.9", "0.2.0-dev.33.10", host="loothing-vps")
        self.assertFalse(ok_old)
        self.assertIn("WARNING", msg_old)
        self.assertIn("tools/mcp-host/deploy.sh ~/Kiln-release/kiln-0.2.0-dev.33.10 --host loothing-vps", msg_old)

        ok_new, msg_new = mcp_health.evaluate_health("0.2.0-dev.33.10", "0.2.0-dev.33.9", host="loothing-vps")
        self.assertTrue(ok_new, msg_new)
        self.assertNotIn("WARNING", msg_new)

    def test_33_6_player_update_retaining_33_5_program_and_data(self):
        with tempfile.TemporaryDirectory(prefix="kiln-mcp-336-") as tmp:
            d336 = Path(tmp) / "kiln-0.2.0-dev.33.6"
            d336.mkdir()
            # Matching 33.5 program and data under a 33.6 launcher-only release: no warning
            ok, msg = mcp_health.evaluate_health(
                "0.2.0-dev.33.5",
                "0.2.0-dev.33.5",
                release_version="0.2.0-dev.33.6",
                release_dir=str(d336),
                host="loothing-vps",
            )
            self.assertTrue(ok, msg)
            self.assertNotIn("WARNING", msg)

            # Older 31.31 program with 33.5 data under 33.6 launcher-only: points to 33.5, never 33.6
            ok2, msg2 = mcp_health.evaluate_health(
                "0.2.0-dev.31.31",
                "0.2.0-dev.33.5",
                release_version="0.2.0-dev.33.6",
                release_dir=str(d336),
                host="loothing-vps",
            )
            self.assertFalse(ok2)
            self.assertIn("tools/mcp-host/deploy.sh ~/Kiln-release/kiln-0.2.0-dev.33.5 --host loothing-vps", msg2)
            self.assertNotIn(str(d336), msg2)

            # When sibling 33.5 folder carrying the SDK exists locally, points straight to it
            d335 = make_sdk_dir(tmp, "0.2.0-dev.33.5")
            ok3, msg3 = mcp_health.evaluate_health(
                "0.2.0-dev.31.31",
                "0.2.0-dev.33.5",
                release_version="0.2.0-dev.33.6",
                release_dir=str(d336),
                host="loothing-vps",
            )
            self.assertFalse(ok3)
            self.assertIn(f"tools/mcp-host/deploy.sh {d335} --host loothing-vps", msg3)
            self.assertNotIn(str(d336), msg3)

    def test_expected_bundle_catches_reload_lag_without_false_positive(self):
        with tempfile.TemporaryDirectory(prefix="kiln-mcp-lag-") as tmp:
            d335 = make_sdk_dir(tmp, "0.2.0-dev.33.5")
            # Server still reports 33.4/33.4 right after current.zip moved to 33.5 -> warn now
            ok, msg = mcp_health.evaluate_health(
                "0.2.0-dev.33.4",
                "0.2.0-dev.33.4",
                expected_bundle="0.2.0-dev.33.5",
                release_version="0.2.0-dev.33.5",
                release_dir=str(d335),
                host="loothing-vps",
            )
            self.assertFalse(ok)
            self.assertIn("WARNING", msg)
            self.assertIn("0.2.0-dev.33.5", msg)
            self.assertIn(f"tools/mcp-host/deploy.sh {d335} --host loothing-vps", msg)

            # Server already upgraded to 33.5 binary while 33.4 bundle reloads -> ok
            ok2, msg2 = mcp_health.evaluate_health(
                "0.2.0-dev.33.5",
                "0.2.0-dev.33.4",
                expected_bundle="0.2.0-dev.33.5",
                release_version="0.2.0-dev.33.5",
                release_dir=str(d335),
            )
            self.assertTrue(ok2, msg2)
            self.assertNotIn("WARNING", msg2)

    def test_malformed_payloads_are_rejected(self):
        bad_payloads = [
            b"",
            b"\xff\xfe",
            b"<html>502 Bad Gateway</html>",
            b"{not json",
            b"[]",
            b'"ok"',
            b"null",
            b"{}",
            json.dumps({"kiln": "0.2.0-dev.33.5", "bundle": "0.2.0-dev.33.5"}).encode(),
            health_json("0.2.0-dev.33.5", "0.2.0-dev.33.5", ok=False),
            health_json("0.2.0-dev.33.5", "0.2.0-dev.33.5", ok="true"),
            health_json("0.2.0-dev.33.5", "0.2.0-dev.33.5", ok=1),
            json.dumps({"ok": True, "bundle": "0.2.0-dev.33.5"}).encode(),
            json.dumps({"ok": True, "kiln": "0.2.0-dev.33.5"}).encode(),
            health_json("?", "0.2.0-dev.33.5"),
            health_json("0.2.0-dev.33.5", "?"),
            health_json("0.2.0-dev..1", "0.2.0-dev.33.5"),
            health_json("0.2.0-dev.01", "0.2.0-dev.33.5"),
            health_json("v0.2.0-dev.33.5", "0.2.0-dev.33.5"),
            health_json("0.2.0-dev.33.5\n", "0.2.0-dev.33.5"),
            health_json("0.2.0-dev.33.5", "0.2.0-dev.33.5+beta.x"),
            json.dumps({"ok": True, "kiln": 335, "bundle": "0.2.0-dev.33.5"}).encode(),
            b'{"ok":true,"kiln":"0.2.0-dev.33.5","bundle":"0.2.0-dev.33.5","extra":NaN}',
            b'{"ok":true,"kiln":"0.2.0-dev.33.5","bundle":"0.2.0-dev.33.5","extra":Infinity}',
            b" " * (mcp_health.MAX_BODY_BYTES + 1),
        ]
        for raw in bad_payloads:
            with self.subTest(raw=raw[:60]):
                with self.assertRaises(mcp_health.MalformedHealthError):
                    mcp_health.parse_health_payload(raw)
        huge_ver = json.dumps({"ok": True, "kiln": "x" * 2000, "bundle": "0.2.0-dev.33.5"}).encode()
        with self.assertRaises(mcp_health.MalformedHealthError) as ctx:
            mcp_health.parse_health_payload(huge_ver)
        self.assertLess(len(str(ctx.exception)), 200)

    def test_invalid_timeout_and_unsupported_scheme(self):
        for bad in ("0", "-1", "-inf", "abc", "inf", "nan", "61", True, False):
            with self.subTest(timeout=bad):
                with self.assertRaises(ValueError):
                    mcp_health.validate_timeout(bad)
        for bad_url in ("file:///etc/passwd", "http://[::1", "http://127.0.0.1/health\n"):
            for dry_run in (False, True):
                with self.subTest(url=bad_url, dry_run=dry_run):
                    ok, msg = mcp_health.check_health(bad_url, timeout=1, dry_run=dry_run)
                    self.assertFalse(ok)
                    self.assertIn("unsupported health URL", msg)

    def test_deploy_guidance_messages_and_semver_edge_cases(self):
        self.assertEqual(mcp_health.compare_versions("0.2.0-dev.33.5+beta.1", "0.2.0-dev.33.5"), -1)
        self.assertEqual(mcp_health.compare_versions("0.2.0-dev.33.5+20261215.abc", "0.2.0-dev.33.5"), 0)
        self.assertEqual(mcp_health.compare_versions("0.2.0-dev.33", "0.2.0-dev.33.1"), -1)

        with tempfile.TemporaryDirectory(prefix="kiln-mcp-msg-") as tmp:
            spaced = Path(tmp) / "my releases"
            spaced.mkdir()
            d335 = make_sdk_dir(spaced, "0.2.0-dev.33.5")
            # Unconfirmed failure (timeout/503/malformed) with expected_bundle must say Inspect ... if behind, not unconditional Redeploy
            msg_unconfirmed = mcp_health.deploy_guidance(
                "0.2.0-dev.33.5",
                release_version="0.2.0-dev.33.5",
                release_dir=str(d335),
                host="loothing-vps",
                url="https://frostdev.io/kiln/mcp/health",
                confirmed_behind=False,
            )
            self.assertIn("Inspect https://frostdev.io/kiln/mcp/health; if the hosted MCP program is behind 0.2.0-dev.33.5", msg_unconfirmed)
            self.assertIn(f"tools/mcp-host/deploy.sh '{d335}' --host loothing-vps", msg_unconfirmed)

            # Without release_dir, do not falsely assert release_version lacks an SDK
            msg_nodir = mcp_health.deploy_guidance(
                None,
                release_version="0.2.0-dev.33.5",
                release_dir=None,
                host="loothing-vps",
                confirmed_behind=False,
            )
            self.assertNotIn("does not carry an SDK", msg_nodir)
            self.assertIn("tools/mcp-host/deploy.sh ~/Kiln-release/kiln-<sdk-release> --host loothing-vps", msg_nodir)

            # Incomplete same-version release dir (missing sdk/kiln) must not point deploy.sh at the broken dir
            incomplete = make_sdk_dir(tmp, "0.2.0-dev.33.5", include_kiln=False, include_zip=True)
            msg_incomplete = mcp_health.deploy_guidance(
                "0.2.0-dev.33.5",
                release_version="0.2.0-dev.33.5",
                release_dir=str(incomplete),
                host="loothing-vps",
                confirmed_behind=True,
            )
            self.assertIn("lacks sdk/kiln or sdk/kiln-mcp-data-0.2.0-dev.33.5.zip", msg_incomplete)
            self.assertIn("tools/mcp-host/deploy.sh ~/Kiln-release/kiln-0.2.0-dev.33.5 --host loothing-vps", msg_incomplete)

        # HTTPS -> HTTP downgrade redirect is refused
        import urllib.request
        handler = mcp_health._HttpOnlyRedirectHandler(time.monotonic() + 5.0, 5.0)
        req = urllib.request.Request("https://frostdev.io/kiln/mcp/health", method="GET")
        with self.assertRaises(mcp_health.HealthRequestError) as ctx:
            handler.redirect_request(req, None, 302, "Found", {}, "http://frostdev.io/kiln/mcp/health")
        self.assertIn("redirected from HTTPS", str(ctx.exception))

    def test_resume_py_classifies_mcp_health_as_release_only(self):
        folder_stage = resume_mod.NAMES.index("folder")
        for path in ("tools/release/lib/mcp_health.py", "tools/release/publish.sh", "tools/release/test_mcp_health.py"):
            with self.subTest(path=path):
                self.assertEqual(resume_mod.first_stage(path), folder_stage)


class McpHealthHttp(unittest.TestCase):
    def start_server(self, handler_fn):
        srv = LocalHealthServer(handler_fn)
        self.addCleanup(srv.close)
        return srv

    def run_cli(self, *args):
        return subprocess.run(
            [sys.executable, "-I", str(HERE / "lib/mcp_health.py"), *args],
            capture_output=True,
            text=True,
            timeout=15,
        )

    def test_cli_matching_older_newer_and_33_9_vs_33_10(self):
        cases = [
            ("0.2.0-dev.33.5", "0.2.0-dev.33.5", 0, None),
            ("0.2.0-dev.31.31", "0.2.0-dev.33.5", 1, "kiln-0.2.0-dev.33.5"),
            ("0.2.0-dev.33.6", "0.2.0-dev.33.5", 0, None),
            ("0.2.0-dev.33.9", "0.2.0-dev.33.10", 1, "kiln-0.2.0-dev.33.10"),
            ("0.2.0-dev.33.10", "0.2.0-dev.33.9", 0, None),
        ]
        for kiln_v, bundle_v, want_rc, want_deploy in cases:
            with self.subTest(kiln=kiln_v, bundle=bundle_v):
                srv = self.start_server(static_responder(health_json(kiln_v, bundle_v)))
                r = self.run_cli("--url", srv.url, "--timeout", "2", "--host", "example-host")
                self.assertEqual(r.returncode, want_rc, r.stdout + r.stderr)
                self.assertEqual(srv.requests, [("GET", "/kiln/mcp/health")])
                if want_rc == 0:
                    self.assertIn("hosted MCP health OK", r.stdout)
                    self.assertEqual(r.stderr, "")
                else:
                    self.assertEqual(r.stdout, "")
                    self.assertIn("WARNING", r.stderr)
                    self.assertIn(f"tools/mcp-host/deploy.sh ~/Kiln-release/{want_deploy} --host example-host", r.stderr)

    def test_cli_dry_run_makes_no_http_requests(self):
        srv = self.start_server(static_responder(health_json("0.2.0-dev.31.31", "0.2.0-dev.33.5")))
        r = self.run_cli("--url", srv.url, "--timeout", "2", "--dry-run")
        self.assertEqual(r.returncode, 0, r.stderr)
        self.assertEqual(srv.requests, [])
        self.assertIn("would check", r.stdout)
        self.assertEqual(r.stderr, "")

    def test_header_stall_and_body_stall_timeouts(self):
        def header_stall(_req, stop):
            stop.wait(5.0)

        def body_stall(req, stop):
            req.send_response(200)
            req.send_header("Content-Type", "application/json")
            req.send_header("Content-Length", "100")
            req.end_headers()
            try:
                req.wfile.write(b"{")
                req.wfile.flush()
            except OSError:
                return
            stop.wait(5.0)

        def slow_drip(req, stop):
            req.send_response(200)
            req.send_header("Content-Type", "application/json")
            req.send_header("Content-Length", "100")
            req.end_headers()
            for _ in range(100):
                if stop.is_set():
                    return
                try:
                    req.wfile.write(b" ")
                    req.wfile.flush()
                except OSError:
                    return
                stop.wait(0.06)

        for name, fn in (("header_stall", header_stall), ("body_stall", body_stall), ("slow_drip", slow_drip)):
            with self.subTest(kind=name):
                srv = self.start_server(fn)
                t0 = time.monotonic()
                r = self.run_cli("--url", srv.url, "--timeout", "0.25", "--host", "example-host")
                elapsed = time.monotonic() - t0
                self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
                self.assertLess(elapsed, 3.0, f"{name} did not honor bounded timeout ({elapsed:.2f}s)")
                self.assertIn("WARNING", r.stderr)
                self.assertIn("timed out", r.stderr)
                self.assertIn("tools/mcp-host/deploy.sh", r.stderr)

    def test_http_errors_connection_refused_and_malformed_responses(self):
        # HTTP 503
        srv503 = self.start_server(static_responder(b"unavailable", status=503))
        r = self.run_cli("--url", srv503.url, "--timeout", "2")
        self.assertEqual(r.returncode, 1)
        self.assertIn("HTTP 503", r.stderr)

        # Redirects to non-http(s) schemes are refused
        srv_file_redir = self.start_server(static_responder(b"", status=302, headers={"Location": "file:///etc/passwd"}))
        r = self.run_cli("--url", srv_file_redir.url, "--timeout", "2")
        self.assertEqual(r.returncode, 1)
        self.assertTrue("unsupported URL" in r.stderr or "not allowed" in r.stderr, r.stderr)

        srv_ftp_redir = self.start_server(static_responder(b"", status=302, headers={"Location": "ftp://example.invalid/health"}))
        r = self.run_cli("--url", srv_ftp_redir.url, "--timeout", "2")
        self.assertEqual(r.returncode, 1)
        self.assertIn("unsupported URL", r.stderr)

        # Connection refused on unused loopback port
        sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        sock.bind(("127.0.0.1", 0))
        closed_port = sock.getsockname()[1]
        sock.close()
        r = self.run_cli("--url", f"http://127.0.0.1:{closed_port}/kiln/mcp/health", "--timeout", "2")
        self.assertEqual(r.returncode, 1)
        self.assertIn("WARNING", r.stderr)

        # Malformed JSON and oversized body
        for label, payload in (
            ("broken_json", b"{broken"),
            ("ok_false", health_json("0.2.0-dev.33.5", "0.2.0-dev.33.5", ok=False)),
            ("oversized", b"{" + b" " * (mcp_health.MAX_BODY_BYTES + 100) + b"}"),
        ):
            with self.subTest(label=label):
                srv = self.start_server(static_responder(payload))
                r = self.run_cli("--url", srv.url, "--timeout", "2")
                self.assertEqual(r.returncode, 1)
                self.assertIn("MALFORMED", r.stderr)

        # Non-200 2xx (204) is treated as a request failure
        srv204 = self.start_server(static_responder(b"", status=204))
        r = self.run_cli("--url", srv204.url, "--timeout", "2")
        self.assertEqual(r.returncode, 1)
        self.assertIn("HTTP 204", r.stderr)

    def test_redirect_honors_overall_timeout_and_truncated_body_fails(self):
        # Redirect after 0.15s to a slow endpoint must still honor overall 0.25s timeout
        def redir_then_stall(req, stop):
            if req.path == "/kiln/mcp/health":
                stop.wait(0.15)
                req.send_response(302)
                req.send_header("Location", "/kiln/mcp/health-next")
                req.send_header("Content-Length", "0")
                req.end_headers()
            else:
                stop.wait(5.0)

        srv_redir = self.start_server(redir_then_stall)
        t0 = time.monotonic()
        r = self.run_cli("--url", srv_redir.url, "--timeout", "0.25")
        elapsed = time.monotonic() - t0
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertLess(elapsed, 2.0, f"redirect did not honor bounded timeout ({elapsed:.2f}s)")
        self.assertIn("timed out", r.stderr)

        # Truncated Content-Length even when partial bytes parse as JSON must fail
        def truncated_json(req, _stop):
            body = health_json("0.2.0-dev.33.5", "0.2.0-dev.33.5")
            req.send_response(200)
            req.send_header("Content-Type", "application/json")
            req.send_header("Content-Length", str(len(body) + 50))
            req.end_headers()
            req.wfile.write(body)
            req.wfile.flush()
            req.close_connection = True

        srv_trunc = self.start_server(truncated_json)
        r2 = self.run_cli("--url", srv_trunc.url, "--timeout", "2")
        self.assertEqual(r2.returncode, 1, r2.stdout + r2.stderr)
        self.assertIn("incomplete HTTP response", r2.stderr)


class PublishShMcpCheck(unittest.TestCase):
    """End-to-end tools/release/publish.sh against stubbed remote commands and a real loopback MCP health server."""

    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp(prefix="kiln-pub-mcp-"))
        self.addCleanup(shutil.rmtree, self.tmp, ignore_errors=True)
        self.repo = self.tmp / "repo"
        shutil.copytree(HERE, self.repo / "tools/release", ignore=shutil.ignore_patterns("__pycache__", "linux-build"))
        (self.repo / "tools/docs-site").mkdir(parents=True)
        shutil.copy2(DOCS_SITE / "latest.py", self.repo / "tools/docs-site/latest.py")

        # Tripwire: publish.sh must NEVER execute tools/mcp-host/deploy.sh.
        self.deploy_tripwire = self.tmp / "deploy-was-called"
        deploy = self.repo / "tools/mcp-host/deploy.sh"
        deploy.parent.mkdir(parents=True)
        deploy.write_text(f"#!/usr/bin/env bash\ntouch '{self.deploy_tripwire}'\nexit 99\n")
        deploy.chmod(0o755)

        # Stub roadmap.py inside the scratch copy so publish.sh never touches ~/Work/frostdev.io.
        roadmap = self.repo / "tools/release/roadmap.py"
        roadmap.write_text(
            "#!/usr/bin/env python3\n"
            "import os, sys\n"
            "if os.environ.get('STUB_FAIL_ROADMAP') == '1' and sys.argv[1] != 'where':\n"
            "    print('stub roadmap failure', file=sys.stderr)\n"
            "    sys.exit(1)\n"
            "sys.exit(0)\n"
        )
        roadmap.chmod(0o755)

        self.key = test_beta.Key()
        conf = self.repo / "launcher/src-tauri/tauri.conf.json"
        conf.parent.mkdir(parents=True)
        conf.write_text(json.dumps({"plugins": {"updater": {"pubkey": self.key.pub}}}))

        git_env = dict(
            {k: v for k, v in os.environ.items() if not k.startswith("KILN_SITE_")},
            KILN_SITE_ENV="/dev/null",  # not the site settings of whoever runs this
            GIT_AUTHOR_NAME="t",
            GIT_AUTHOR_EMAIL="t@example.invalid",
            GIT_COMMITTER_NAME="t",
            GIT_COMMITTER_EMAIL="t@example.invalid",
            GIT_CONFIG_GLOBAL="/dev/null",
            GIT_CONFIG_SYSTEM="/dev/null",
        )
        for cmd in (["git", "init", "-q"], ["git", "add", "-A"], ["git", "commit", "-q", "-m", "fixture"]):
            r = subprocess.run(cmd, cwd=self.repo, env=git_env, capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stderr)
        self.commit = subprocess.run(
            ["git", "rev-parse", "--short=7", "HEAD"], cwd=self.repo, capture_output=True, text=True, check=True
        ).stdout.strip()

        self.stub_bin = self.tmp / "stub-bin"
        self.stub_bin.mkdir()
        self.cmd_log = self.tmp / "commands.log"
        self._install_stubs()
        self.base_env = git_env

    def _install_stubs(self):
        (self.stub_bin / "ssh").write_text(
            f"""#!/usr/bin/env bash
echo "ssh $*" >> '{self.cmd_log}'
if [[ $2 == readlink && $3 == */mcp/current.zip ]]; then
  printf '%s' "${{STUB_CURRENT_MCP:-}}"
  exit 0
fi
if [[ ${{STUB_FAIL_MCP_MOVE:-0}} == 1 && $2 == *"/mcp/"* && $2 == *"mv -T"* ]]; then
  echo "stub ssh mcp move failed" >&2
  exit 1
fi
if [[ $2 == *"test -f"*feed.json* ]]; then
  exit 44
fi
exit 0
"""
        )
        (self.stub_bin / "rsync").write_text(
            f"""#!/usr/bin/env bash
echo "rsync $*" >> '{self.cmd_log}'
exit 0
"""
        )
        (self.stub_bin / "gh").write_text(
            f"""#!/usr/bin/env bash
echo "gh $*" >> '{self.cmd_log}'
# STUB_STATE: a folder that keeps what a run changed, for a run after it (a file "published")
if [[ $1 == release && $2 == view && " $* " == *" --json isDraft "* ]]; then
  if [[ -e ${{STUB_STATE:-/none}}/published ]]; then echo false; else echo true; fi
  exit 0
fi
if [[ $1 == release && $2 == edit && " $* " == *" --draft=false "* && -n ${{STUB_STATE:-}} ]]; then touch "$STUB_STATE/published"; fi
if [[ $1 == release && $2 == upload && -n ${{STUB_FAIL_POINTER:-}} && $3 == "$STUB_FAIL_POINTER" ]]; then echo "stub upload failed" >&2; exit 1; fi
# the draft's files, as github-draft.sh put them there (STUB_DRAFT_GONE: one that is not; STUB_DRAFT_CUT: one cut off)
if [[ $1 == release && $2 == view && " $* " == *" --json assets "* ]]; then
  for f in "$STUB_RELEASE_DIR"/runtime/kiln-runtime-*; do
    n=${{f##*/}}
    [[ -n ${{STUB_DRAFT_GONE:-}} && $n == *"$STUB_DRAFT_GONE" ]] && continue
    sum=${{STUB_DRAFT_SUM:-$(sha256sum <"$f" | cut -d' ' -f1)}}
    if [[ -n ${{STUB_DRAFT_CUT:-}} && $n == *"$STUB_DRAFT_CUT" ]]; then echo "1 $n"; elif [[ " $* " == *.digest* ]]; then echo "$(stat -c %s "$f") $n sha256:$sum"; else echo "$(stat -c %s "$f") $n"; fi
  done
  exit 0
fi
exit 0
"""
        )
        (self.stub_bin / "curl").write_text(
            f"""#!/usr/bin/env bash
echo "curl $*" >> '{self.cmd_log}'
url="${{@: -1}}"
# what a run after a stop asks: the manifest into a file, its status on stdout (STUB_LIVE_<channel>: the version that is
# there, "none" for no manifest, "empty" for an empty answer, "down" for no answer)
if [[ " $* " == *" -w "* ]]; then
  while (($#)); do [[ $1 == -o ]] && out=$2; shift; done
  case "$url" in */dev/*|*/updates-dev/*) live=${{STUB_LIVE_DEV:-}} ;; */beta/*|*/updates-beta/*) live=${{STUB_LIVE_BETA:-}} ;; esac
  case "$live" in
    down) exit 28 ;;
    none) printf 404; echo "not found" >"$out" ;;
    empty) printf 200; : >"$out" ;;
    "") cat "$STUB_RELEASE_DIR/updates/github/latest.json" >"$out"; printf 200 ;;
    *) printf '{{"version": "%s"}}' "$live" >"$out"; printf 200 ;;
  esac
  exit 0
fi
case "$url" in
  */updates/beta/latest.json|*/updates-beta/latest.json)
    cat "$STUB_RELEASE_DIR/updates/frostdev.io/beta/latest.json"
    ;;
  */updates/dev/latest.json)
    cat "$STUB_RELEASE_DIR/updates/frostdev.io/dev/latest.json"
    ;;
  */SHA256SUMS)
    exit 0
    ;;
  # the launchers' runtime download (STUB_SITE_GONE: one that answers 404; STUB_SITE_CUT: one cut off)
  */downloads/*/runtime/kiln-runtime-*)
    if [[ -n ${{STUB_SITE_GONE:-}} && $url == *"$STUB_SITE_GONE" ]]; then echo "curl: (22) 404" >&2; exit 22; fi
    size=$(stat -c %s "$STUB_RELEASE_DIR/runtime/${{url##*/}}") || exit 22
    [[ -n ${{STUB_SITE_CUT:-}} && $url == *"$STUB_SITE_CUT" ]] && size=1
    printf 'HTTP/2 200\r\nContent-Length: %s\r\n\r\n' "$size"
    ;;
  # the same on GitHub: 404 while the release is a draft (STUB_GH_GONE, STUB_GH_CUT; STUB_GH_LATE: that many asks fail first)
  https://github.com/*/releases/download/v*/kiln-runtime-*)
    if ! grep -q "gh release edit .*--draft=false" '{self.cmd_log}' && [[ ! -e ${{STUB_STATE:-/none}}/published ]]; then echo "curl: (22) 404" >&2; exit 22; fi
    if [[ -n ${{STUB_GH_GONE:-}} && $url == *"$STUB_GH_GONE" ]]; then echo "curl: (22) 404" >&2; exit 22; fi
    (( $(grep -c "curl .*$url" '{self.cmd_log}') > ${{STUB_GH_LATE:-0}} )) || exit 22
    size=$(stat -c %s "$STUB_RELEASE_DIR/runtime/${{url##*/}}") || exit 22
    [[ -n ${{STUB_GH_CUT:-}} && $url == *"$STUB_GH_CUT" ]] && size=1
    printf 'HTTP/2 302\r\nContent-Length: 0\r\n\r\nHTTP/2 200\r\nContent-Length: %s\r\n\r\n' "$size"
    ;;
  *)
    echo "unexpected curl url: $url" >&2
    exit 1
    ;;
esac
"""
        )
        for name in ("ssh", "rsync", "gh", "curl"):
            (self.stub_bin / name).chmod(0o755)

    def make_release_dir(self, version, *, beta=None, with_sdk=True):
        name = f"{version}-beta.{beta}" if beta else version
        bid = f"{version}+beta.{beta}" if beta else version
        d = self.tmp / f"kiln-{name}"
        if d.exists():
            shutil.rmtree(d)
        subs = ("linux", "windows", "runtime", "source") + (("sdk", "samples") if with_sdk else ())
        for sub in subs:
            (d / sub).mkdir(parents=True, exist_ok=True)
        (d / "README.txt").write_text(
            f"Kiln {name}\nBuilt 2026-12-15 from commit {self.commit} ({'beta' if beta else 'dev'} channel).\n"
        )
        (d / "RELEASE-NOTES.md").write_text(f"# Kiln {name}\n")
        (d / "THIRD-PARTY-NOTICES.txt").write_text("notices\n")
        app = d / "linux" / f"kiln-launcher_{name}_amd64.AppImage"
        app.write_bytes(b"\x7fELF " + name.encode())
        self.key.sign(app, bid)
        (d / "linux" / f"kiln-launcher_{name}_amd64.deb").write_bytes(b"deb")
        setup = d / "windows" / f"kiln-launcher_{name}_x64-setup.exe"
        setup.write_bytes(b"MZ " + name.encode())
        self.key.sign(setup, bid)
        files = [
            f"runtime/kiln-runtime-{version}.zip",
            f"runtime/kiln-runtime-{version}.tar.zst",
            f"runtime/kiln-server-{version}.zip",
            "runtime/INSTALL-RUNTIME.txt",
            "runtime/kilnctl",
            f"source/kiln-{version}-src.tar.gz",
        ]
        if with_sdk:
            files += [
                f"sdk/Kiln.Sdk.{version}.nupkg",
                "sdk/kiln",
                f"sdk/kiln-mcp-data-{name}.zip",
                "sdk/kiln-vscode-0.1.0.vsix",
                "samples/hello-1.0.0.zip",
            ]
        for f in files:
            (d / f).write_bytes(b"PK" if f.endswith(".zip") else b"\x7fELF")
        channels = ["beta"] if beta else ["dev", "beta"]
        for ch in channels + ["github"]:
            base = (
                f"https://github.com/frostdev-ops/kiln/releases/download/v{name}"
                if ch == "github"
                else f"https://frostdev.io/kiln/downloads/{name}"
            )
            out = d / "updates" / ("github" if ch == "github" else f"frostdev.io/{ch}") / "latest.json"
            mch = "beta" if beta else ("beta" if ch == "beta" else "dev")
            extra = ["--beta", str(beta)] if beta else []
            r = subprocess.run(
                [
                    sys.executable,
                    "-I",
                    str(HERE / "lib/release.py"),
                    "manifest",
                    "--version",
                    bid,
                    "--channel",
                    mch,
                    *extra,
                    "--entry",
                    f"linux-x86_64-appimage,linux-x86_64={base}/linux/{app.name}|{app}.sig|{app}",
                    "--out",
                    str(out),
                ],
                capture_output=True,
                text=True,
            )
            self.assertEqual(r.returncode, 0, r.stderr)
        r = subprocess.run([sys.executable, "-I", str(HERE / "lib/release.py"), "sums", str(d)], capture_output=True, text=True)
        self.assertEqual(r.returncode, 0, r.stderr)
        return d

    def run_publish(
        self,
        release_dir,
        *,
        health_url,
        timeout="2",
        current_mcp="",
        extra_args=(),
        stdin_text=None,
        fail_mcp_move=False,
        fail_roadmap=False,
        stubs=None,
        site_env=None,
    ):
        if self.cmd_log.exists():
            self.cmd_log.unlink()
        env = dict(self.base_env)
        env["PATH"] = f"{self.stub_bin}:{os.environ['PATH']}"
        env["STUB_RELEASE_DIR"] = str(release_dir)
        env["STUB_CURRENT_MCP"] = current_mcp
        env["STUB_FAIL_MCP_MOVE"] = "1" if fail_mcp_move else "0"
        env["STUB_FAIL_ROADMAP"] = "1" if fail_roadmap else "0"
        env["KILN_MCP_HEALTH_URL"] = health_url
        env["KILN_MCP_HEALTH_TIMEOUT"] = str(timeout)
        env["KILN_SITE_DIR"] = str(self.tmp / "site")
        env["KILN_PUBLISH_RETRY_SECONDS"] = "0"
        env.update(stubs or {})
        env.update(site_env or {})
        r = subprocess.run(
            ["bash", str(self.repo / "tools/release/publish.sh"), str(release_dir), "--host", "example-host", *extra_args],
            cwd=self.repo,
            env=env,
            input=stdin_text,
            capture_output=True,
            text=True,
            timeout=30,
        )
        self.assertFalse(self.deploy_tripwire.exists(), "publish.sh must never invoke tools/mcp-host/deploy.sh")
        return r

    def start_server(self, handler_fn):
        srv = LocalHealthServer(handler_fn)
        self.addCleanup(srv.close)
        return srv

    # ---- the runtime the launchers download (docs/kiln/launcher/bundle.md): there before a launcher is offered

    def test_both_runtime_files_answer_before_any_manifest_moves(self):
        d = self.make_release_dir("0.2.0-dev.34", with_sdk=False)
        srv = self.start_server(static_responder(health_json("0.2.0-dev.34", "0.2.0-dev.34")))
        r = self.run_publish(d, health_url=srv.url, extra_args=("--yes",))
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        log = self.cmd_log.read_text().splitlines()
        first_move = next(i for i, c in enumerate(log) if "/updates/" in c and c.startswith("ssh") and " mv -f " in c)
        at = lambda what: next((i for i, c in enumerate(log) if what(c)), None)
        published = at(lambda c: c.startswith("gh release edit v0.2.0-dev.34 ") and "--draft=false" in c)
        pointer = at(lambda c: c.startswith("gh release upload updates-dev "))
        # frostdev.io's two files, then the draft is published, then GitHub's two, and only then a manifest moves
        for e in ("tar.zst", "zip"):
            f = f"kiln-runtime-0.2.0-dev.34.{e}"
            site = at(lambda c: c.startswith("curl") and c.endswith(f"https://frostdev.io/kiln/downloads/0.2.0-dev.34/runtime/{f}"))
            github = at(lambda c: c.startswith("curl") and c.endswith(f"https://github.com/frostdev-ops/kiln/releases/download/v0.2.0-dev.34/{f}"))
            self.assertTrue(None not in (site, published, github) and site < published < github < first_move < pointer, log)
        draft = at(lambda c: c.startswith("gh release view v0.2.0-dev.34 ") and "--json assets" in c)
        self.assertTrue(draft is not None and draft < at(lambda c: c.startswith("rsync")), log)

    def test_a_runtime_file_that_is_not_served_whole_stops_before_any_manifest(self):
        d = self.make_release_dir("0.2.0-dev.34", with_sdk=False)
        srv = self.start_server(static_responder(health_json("0.2.0-dev.34", "0.2.0-dev.34")))
        for stub in ("STUB_SITE_GONE", "STUB_SITE_CUT"):
            for end in (".tar.zst", ".zip"):
                with self.subTest(stub=stub, file=end):
                    r = self.run_publish(d, health_url=srv.url, extra_args=("--yes",), stubs={stub: end})
                    self.assertNotEqual(r.returncode, 0, r.stdout)
                    self.assertIn(f"runtime/kiln-runtime-0.2.0-dev.34{end}", r.stderr)
                    self.assertIn("no launcher is offered", r.stderr)
                    log = self.cmd_log.read_text()
                    self.assertNotIn(" mv -f ", log)
                    self.assertNotIn("gh release edit", log)
                    self.assertNotIn("gh release upload", log)

    def test_a_runtime_file_github_does_not_serve_whole_stops_before_any_manifest_and_the_next_run_goes_on(self):
        d = self.make_release_dir("0.2.0-dev.34", with_sdk=False)
        srv = self.start_server(static_responder(health_json("0.2.0-dev.34", "0.2.0-dev.34")))
        for stub in ("STUB_GH_GONE", "STUB_GH_CUT"):
            for end in (".tar.zst", ".zip"):
                with self.subTest(stub=stub, file=end):
                    state = Path(tempfile.mkdtemp(dir=self.tmp))
                    r = self.run_publish(d, health_url=srv.url, extra_args=("--yes",), stubs={stub: end, "STUB_STATE": str(state)})
                    self.assertNotEqual(r.returncode, 0, r.stdout)
                    self.assertIn(f"releases/download/v0.2.0-dev.34/kiln-runtime-0.2.0-dev.34{end} does not answer with the whole file", r.stderr)
                    log = self.cmd_log.read_text()
                    self.assertNotIn(" mv -f ", log)
                    self.assertNotIn("gh release upload", log)
                    # GitHub answers now: the same command goes on, without publishing again
                    r = self.run_publish(d, health_url=srv.url, extra_args=("--yes",), stubs={"STUB_STATE": str(state)})
                    self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
                    self.assertIn("published already: going on from there", r.stdout)
                    log = self.cmd_log.read_text()
                    self.assertNotIn("gh release edit", log)
                    for ch in ("dev", "beta"):
                        self.assertIn(f"/updates/{ch}/latest.json", log)
                        self.assertIn(f"gh release upload updates-{ch} ", log)

    def test_github_may_need_a_moment_after_the_release_is_published(self):
        d = self.make_release_dir("0.2.0-dev.34", with_sdk=False)
        srv = self.start_server(static_responder(health_json("0.2.0-dev.34", "0.2.0-dev.34")))
        r = self.run_publish(d, health_url=srv.url, extra_args=("--yes",), stubs={"STUB_GH_LATE": "3"})
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("gh release upload updates-dev ", self.cmd_log.read_text())

    def test_no_manifest_moves_when_only_the_upload_is_wanted(self):
        d = self.make_release_dir("0.2.0-dev.34", with_sdk=False)
        srv = self.start_server(static_responder(health_json("0.2.0-dev.34", "0.2.0-dev.34")))
        r = self.run_publish(d, health_url=srv.url, stdin_text="y\nn\n")
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        log = self.cmd_log.read_text()
        self.assertIn("/downloads/0.2.0-dev.34/", log)
        for never in (" mv -f ", "gh release edit", "gh release upload", "feed.json"):
            self.assertNotIn(never, log)
        # ... and the publish alone, with nothing uploaded in this run, still asks for both files first
        r = self.run_publish(d, health_url=srv.url, stdin_text="n\ny\n", stubs={"STUB_SITE_GONE": ".zip"})
        self.assertNotEqual(r.returncode, 0, r.stdout)
        self.assertNotIn("gh release edit", self.cmd_log.read_text())

    def test_a_run_after_a_stop_moves_what_is_left_and_never_takes_a_channel_back(self):
        d = self.make_release_dir("0.2.0-dev.34", with_sdk=False)
        srv = self.start_server(static_responder(health_json("0.2.0-dev.34", "0.2.0-dev.34")))
        state = self.tmp / "state"
        state.mkdir()
        # the stop: GitHub's dev pointer could not be moved, after the release was published and frostdev.io's had moved
        r = self.run_publish(d, health_url=srv.url, extra_args=("--yes",), stubs={"STUB_STATE": str(state), "STUB_FAIL_POINTER": "updates-dev"})
        self.assertNotEqual(r.returncode, 0, r.stdout)
        self.assertTrue((state / "published").exists())
        again = {"STUB_STATE": str(state)}
        for live, moves in (({}, True), ({"STUB_LIVE_DEV": "0.2.0-dev.33.9"}, True), ({"STUB_LIVE_DEV": "none"}, True), ({"STUB_LIVE_DEV": "0.2.0-dev.34.1"}, False)):
            with self.subTest(live=live):
                r = self.run_publish(d, health_url=srv.url, extra_args=("--yes",), stubs={**again, **live})
                self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
                log = self.cmd_log.read_text()
                self.assertNotIn("gh release edit", log)
                self.assertEqual("gh release upload updates-dev " in log, moves, log)
                self.assertEqual("/updates/dev/latest.json" in "\n".join(c for c in log.splitlines() if c.startswith("ssh")), moves, log)
                self.assertIn("gh release upload updates-beta ", log)
                if not moves:
                    self.assertIn("The dev channel stays: it offers 0.2.0-dev.34.1 by now, newer than 0.2.0-dev.34.", r.stderr)
        # nobody can tell what is offered now (no answer, or an empty one): nothing changes
        for unknown in ("down", "empty"):
            with self.subTest(live=unknown):
                r = self.run_publish(d, health_url=srv.url, extra_args=("--yes",), stubs={**again, "STUB_LIVE_DEV": unknown})
                self.assertNotEqual(r.returncode, 0, r.stdout)
                self.assertIn("run this again", r.stderr)
                self.assertNotIn("rsync", self.cmd_log.read_text())
        # a test build that is published already: the same rule for the beta channel
        b = self.make_release_dir("0.2.0-dev.35", beta=2, with_sdk=False)
        for live, moves in (("0.2.0-dev.35+beta.1", True), ("0.2.0-dev.35+beta.3", False)):
            r = self.run_publish(b, health_url=srv.url, extra_args=("--yes",), stubs={**again, "STUB_LIVE_BETA": live})
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            self.assertEqual("gh release upload updates-beta " in self.cmd_log.read_text(), moves, live)

    def test_a_published_release_that_holds_another_runtime_is_not_offered(self):
        d = self.make_release_dir("0.2.0-dev.34", with_sdk=False)
        srv = self.start_server(static_responder(health_json("0.2.0-dev.34", "0.2.0-dev.34")))
        state = self.tmp / "state"
        state.mkdir()
        for published in (False, True):
            if published:
                (state / "published").touch()
            r = self.run_publish(d, health_url=srv.url, extra_args=("--yes",), stubs={"STUB_STATE": str(state), "STUB_DRAFT_SUM": "0" * 64})
            self.assertNotEqual(r.returncode, 0, r.stdout)
            self.assertIn("gh release upload v0.2.0-dev.34" if published else "github-draft.sh again", r.stderr)
            log = self.cmd_log.read_text()
            for never in ("rsync", "gh release edit", "gh release upload"):
                self.assertNotIn(never, log)

    def test_a_draft_without_a_whole_runtime_file_stops_before_anything_is_uploaded(self):
        d = self.make_release_dir("0.2.0-dev.34", with_sdk=False)
        srv = self.start_server(static_responder(health_json("0.2.0-dev.34", "0.2.0-dev.34")))
        for stub in ("STUB_DRAFT_GONE", "STUB_DRAFT_CUT"):
            for end in (".tar.zst", ".zip"):
                with self.subTest(stub=stub, file=end):
                    r = self.run_publish(d, health_url=srv.url, extra_args=("--yes",), stubs={stub: end})
                    self.assertNotEqual(r.returncode, 0, r.stdout)
                    self.assertIn(f"kiln-runtime-0.2.0-dev.34{end}", r.stderr)
                    self.assertIn("github-draft.sh", r.stderr)
                    log = self.cmd_log.read_text()
                    self.assertNotIn("rsync", log)
                    self.assertNotIn("gh release edit", log)

    def test_a_wrong_site_stops_a_real_run_before_anything_is_public(self):
        d = self.make_release_dir("0.2.0-dev.33.5", with_sdk=True)
        shutil.copy2(HERE / "roadmap.py", self.repo / "tools/release/roadmap.py")
        site = self.tmp / "other site"
        for rel, text in (("src/lib/kilnRoadmap.ts", ""), ("src/pages/roadmap.astro", ""),
                          ("astro.config.mjs", "export default {\n  site: 'https://site.example',\n};\n")):
            (site / rel).parent.mkdir(parents=True, exist_ok=True)
            (site / rel).write_text(text)
        whole = {"KILN_SITE_DIR": str(site), "KILN_SITE_ORIGIN": "https://site.example", "KILN_SITE_LIVE_HOST": "web1",
                 "KILN_SITE_LIVE_LINK": "/srv/site/current"}
        for bad, why in (
            ({"KILN_SITE_DIR": str(self.tmp)}, "not a site checkout"),
            ({"KILN_SITE_DIR": str(site)}, "is a checkout of site.example, but the links would go to frostdev.io"),
            ({"KILN_SITE_DIR": ""}, "set but empty"),
            ({**whole, "KILN_SITE_ORIGIN": "http://site.example"}, "not an https address"),
            ({**whole, "KILN_SITE_ORIGIN": "https://frostdev.io/kiln"}, "is a checkout of site.example"),
            ({"KILN_SITE_ORIGIN": "https://site.example"}, "go together"),
        ):
            with self.subTest(why=why):
                r = self.run_publish(d, health_url="http://127.0.0.1:9/", extra_args=("--yes",), site_env=bad)
                self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
                self.assertIn(why, r.stderr)
                self.assertFalse(self.cmd_log.exists(), "no ssh, rsync, gh or curl ran")
        # the whole set, but a live link that answers nothing: that one read is all that ran
        r = self.run_publish(d, health_url="http://127.0.0.1:9/", extra_args=("--yes",), site_env=whole)
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("cannot read the live revision", r.stderr)
        self.assertEqual(self.cmd_log.read_text().splitlines(), ["ssh -o BatchMode=yes web1 readlink /srv/site/current"])

    def test_matching_and_newer_programs_succeed_without_warning(self):
        d335 = self.make_release_dir("0.2.0-dev.33.5", with_sdk=True)
        for program in ("0.2.0-dev.33.5", "0.2.0-dev.33.6"):
            with self.subTest(program=program):
                srv = self.start_server(static_responder(health_json(program, "0.2.0-dev.33.5")))
                r = self.run_publish(d335, health_url=srv.url, current_mcp="kiln-mcp-data-0.2.0-dev.33.4.zip", extra_args=("--yes",))
                self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
                self.assertEqual(srv.requests, [("GET", "/kiln/mcp/health")])
                self.assertIn("hosted MCP health OK", r.stdout)
                self.assertNotIn("HOSTED MCP", r.stderr)

    def test_older_program_warns_without_failing_release(self):
        d335 = self.make_release_dir("0.2.0-dev.33.5", with_sdk=True)
        srv = self.start_server(static_responder(health_json("0.2.0-dev.31.31", "0.2.0-dev.33.5")))
        r = self.run_publish(d335, health_url=srv.url, current_mcp="kiln-mcp-data-0.2.0-dev.33.4.zip", extra_args=("--yes",))
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("WARNING: HOSTED MCP PROGRAM IS OLDER THAN DATA BUNDLE", r.stderr)
        self.assertIn("== Hosted MCP server version check", r.stderr)
        self.assertIn(f"tools/mcp-host/deploy.sh {d335} --host example-host", r.stderr)

    def test_33_9_versus_33_10_ordering_through_publish(self):
        d3310 = self.make_release_dir("0.2.0-dev.33.10", with_sdk=True)
        srv_old = self.start_server(static_responder(health_json("0.2.0-dev.33.9", "0.2.0-dev.33.10")))
        r = self.run_publish(d3310, health_url=srv_old.url, current_mcp="kiln-mcp-data-0.2.0-dev.33.9.zip", extra_args=("--yes",))
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("WARNING: HOSTED MCP PROGRAM IS OLDER THAN DATA BUNDLE", r.stderr)
        self.assertIn(f"tools/mcp-host/deploy.sh {d3310} --host example-host", r.stderr)

        d339 = self.make_release_dir("0.2.0-dev.33.9", with_sdk=True)
        srv_new = self.start_server(static_responder(health_json("0.2.0-dev.33.10", "0.2.0-dev.33.9")))
        r2 = self.run_publish(d339, health_url=srv_new.url, current_mcp="kiln-mcp-data-0.2.0-dev.33.8.zip", extra_args=("--yes",))
        self.assertEqual(r2.returncode, 0, r2.stdout + r2.stderr)
        self.assertIn("hosted MCP health OK", r2.stdout)
        self.assertNotIn("HOSTED MCP", r2.stderr)

    def test_33_6_player_update_retaining_33_5_program_and_data(self):
        d336 = self.make_release_dir("0.2.0-dev.33.6", with_sdk=False)
        # Healthy: 33.5 program and 33.5 data retained -> zero warnings
        srv_ok = self.start_server(static_responder(health_json("0.2.0-dev.33.5", "0.2.0-dev.33.5")))
        r = self.run_publish(d336, health_url=srv_ok.url, extra_args=("--yes",))
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("no sdk/kiln-mcp-data-0.2.0-dev.33.6.zip", r.stdout)
        self.assertIn("hosted MCP health OK", r.stdout)
        self.assertNotIn("HOSTED MCP", r.stderr)

        # Behind: 31.31 program with 33.5 data -> warns pointing to 33.5 (never 33.6)
        srv_old = self.start_server(static_responder(health_json("0.2.0-dev.31.31", "0.2.0-dev.33.5")))
        r2 = self.run_publish(d336, health_url=srv_old.url, extra_args=("--yes",))
        self.assertEqual(r2.returncode, 0, r2.stdout + r2.stderr)
        self.assertIn("WARNING: HOSTED MCP PROGRAM IS OLDER THAN DATA BUNDLE", r2.stderr)
        self.assertIn("tools/mcp-host/deploy.sh ~/Kiln-release/kiln-0.2.0-dev.33.5 --host example-host", r2.stderr)
        self.assertNotIn(str(d336), r2.stderr)

        # Sibling 33.5 folder carrying the SDK exists -> points directly at that sibling folder
        d335 = make_sdk_dir(self.tmp, "0.2.0-dev.33.5")
        r3 = self.run_publish(d336, health_url=srv_old.url, extra_args=("--yes",))
        self.assertEqual(r3.returncode, 0, r3.stdout + r3.stderr)
        self.assertIn(f"tools/mcp-host/deploy.sh {d335} --host example-host", r3.stderr)
        self.assertNotIn(str(d336), r3.stderr)

        # Request failure on launcher-only 33.6 -> never points deploy.sh at 33.6
        srv_err = self.start_server(static_responder(b"error", status=502))
        r4 = self.run_publish(d336, health_url=srv_err.url, extra_args=("--yes",))
        self.assertEqual(r4.returncode, 0, r4.stdout + r4.stderr)
        self.assertIn("WARNING: HOSTED MCP HEALTH CHECK FAILED", r4.stderr)
        self.assertIn("tools/mcp-host/deploy.sh ~/Kiln-release/kiln-<sdk-release> --host example-host", r4.stderr)
        self.assertNotIn(str(d336), r4.stderr)

    def test_reload_lag_and_older_hotfix_keeping_newer_bundle(self):
        # Full 33.5 release where server still reports 33.4/33.4 right after current.zip moved to 33.5
        d335 = self.make_release_dir("0.2.0-dev.33.5", with_sdk=True)
        srv_lag = self.start_server(static_responder(health_json("0.2.0-dev.33.4", "0.2.0-dev.33.4")))
        r = self.run_publish(d335, health_url=srv_lag.url, current_mcp="kiln-mcp-data-0.2.0-dev.33.4.zip", extra_args=("--yes",))
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("WARNING: HOSTED MCP PROGRAM IS OLDER THAN DATA BUNDLE", r.stderr)
        self.assertIn(f"tools/mcp-host/deploy.sh {d335} --host example-host", r.stderr)

        # Older hotfix 32.40 keeps newer current.zip 33.5 -> warning points at 33.5, never 32.40
        d3240 = self.make_release_dir("0.2.0-dev.32.40", with_sdk=True)
        srv_old = self.start_server(static_responder(health_json("0.2.0-dev.31.31", "0.2.0-dev.33.5")))
        r2 = self.run_publish(d3240, health_url=srv_old.url, current_mcp="kiln-mcp-data-0.2.0-dev.33.5.zip", extra_args=("--yes",))
        self.assertEqual(r2.returncode, 0, r2.stdout + r2.stderr)
        self.assertIn("the hosted MCP server keeps the newer 0.2.0-dev.33.5", r2.stdout)
        self.assertIn(f"tools/mcp-host/deploy.sh {d335} --host example-host", r2.stderr)
        self.assertNotIn(str(d3240), r2.stderr)

    def test_dry_run_and_beta_test_build_make_no_health_requests(self):
        srv = self.start_server(static_responder(health_json("0.2.0-dev.31.31", "0.2.0-dev.33.5")))
        for version, with_sdk in (("0.2.0-dev.33.5", True), ("0.2.0-dev.33.6", False)):
            d = self.make_release_dir(version, with_sdk=with_sdk)
            r = self.run_publish(d, health_url=srv.url, extra_args=("--dry-run",))
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            self.assertIn(f"would check {srv.url} (read-only, timeout 2s)", r.stdout)
            self.assertNotIn("HOSTED MCP", r.stderr)
        self.assertEqual(srv.requests, [])

        # Beta test build (both dry-run and real --yes): neither latest_mcp nor check_mcp_health runs
        dbeta = self.make_release_dir("0.2.0-dev.33.6", beta=1, with_sdk=False)
        for flags in (("--dry-run",), ("--yes",)):
            r_beta = self.run_publish(dbeta, health_url=srv.url, extra_args=flags)
            self.assertEqual(r_beta.returncode, 0, r_beta.stdout + r_beta.stderr)
            self.assertNotIn("mcp/", r_beta.stdout)
            self.assertNotIn("HOSTED MCP", r_beta.stderr)
        self.assertEqual(srv.requests, [])

    def test_timeout_malformed_and_invalid_timeout_keep_release_exit_zero(self):
        d335 = self.make_release_dir("0.2.0-dev.33.5", with_sdk=True)

        # Timeout
        srv_slow = self.start_server(lambda _req, stop: stop.wait(5.0))
        t0 = time.monotonic()
        r = self.run_publish(d335, health_url=srv_slow.url, timeout="0.25", extra_args=("--yes",))
        elapsed = time.monotonic() - t0
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertLess(elapsed, 4.0)
        self.assertIn("WARNING: HOSTED MCP HEALTH CHECK FAILED", r.stderr)
        self.assertIn("timed out", r.stderr)
        self.assertIn(f"Inspect {srv_slow.url}; if the hosted MCP program is behind 0.2.0-dev.33.5", r.stderr)
        self.assertIn(f"tools/mcp-host/deploy.sh {d335} --host example-host", r.stderr)

        # Malformed JSON
        srv_bad = self.start_server(static_responder(b'{"ok":true,"kiln":"?","bundle":"0.2.0-dev.33.5"}'))
        r2 = self.run_publish(d335, health_url=srv_bad.url, extra_args=("--yes",))
        self.assertEqual(r2.returncode, 0, r2.stdout + r2.stderr)
        self.assertIn("WARNING: HOSTED MCP HEALTH RESPONSE MALFORMED", r2.stderr)
        self.assertIn(f"Inspect {srv_bad.url}; if the hosted MCP program is behind 0.2.0-dev.33.5", r2.stderr)
        self.assertIn("== Hosted MCP server version check", r2.stderr)

        # Invalid timeout config (including leading-dash value and dry-run) warns cleanly without breaking player release
        for bad_timeout in ("not-a-number", "-inf"):
            for flags in (("--yes",), ("--dry-run",)):
                with self.subTest(timeout=bad_timeout, flags=flags):
                    r3 = self.run_publish(d335, health_url=srv_bad.url, timeout=bad_timeout, extra_args=flags)
                    self.assertEqual(r3.returncode, 0, r3.stdout + r3.stderr)
                    self.assertIn("WARNING: HOSTED MCP HEALTH CHECK FAILED", r3.stderr)
                    self.assertIn("The player release itself is unaffected.", r3.stderr)
                    self.assertIn("timeout must be a positive number", r3.stderr)

        # Unsupported URL warns in dry-run too without failing publish.sh
        r4 = self.run_publish(d335, health_url="file:///etc/passwd", extra_args=("--dry-run",))
        self.assertEqual(r4.returncode, 0, r4.stdout + r4.stderr)
        self.assertIn("WARNING: HOSTED MCP HEALTH CHECK FAILED", r4.stderr)
        self.assertIn("unsupported health URL", r4.stderr)

    def test_resumed_publication_runs_health_check_once(self):
        d335 = self.make_release_dir("0.2.0-dev.33.5", with_sdk=True)

        # Interactive resume: frostdev.io already done (n), GitHub now published (y) -> still checks MCP health
        srv_old = self.start_server(static_responder(health_json("0.2.0-dev.31.31", "0.2.0-dev.33.5")))
        r = self.run_publish(d335, health_url=srv_old.url, stdin_text="n\ny\n")
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertEqual(srv_old.requests, [("GET", "/kiln/mcp/health")])
        self.assertIn("WARNING: HOSTED MCP PROGRAM IS OLDER THAN DATA BUNDLE", r.stderr)
        self.assertIn(f"tools/mcp-host/deploy.sh {d335} --host example-host", r.stderr)

        srv_ok = self.start_server(static_responder(health_json("0.2.0-dev.33.5", "0.2.0-dev.33.5")))
        r_ok = self.run_publish(d335, health_url=srv_ok.url, stdin_text="n\ny\n")
        self.assertEqual(r_ok.returncode, 0, r_ok.stdout + r_ok.stderr)
        self.assertEqual(srv_ok.requests, [("GET", "/kiln/mcp/health")])
        self.assertIn("hosted MCP health OK", r_ok.stdout)
        self.assertNotIn("HOSTED MCP", r_ok.stderr)

        # Resumed launcher-only 33.6 hotfix retaining 33.5 program and data
        d336 = self.make_release_dir("0.2.0-dev.33.6", with_sdk=False)
        srv_336_ok = self.start_server(static_responder(health_json("0.2.0-dev.33.5", "0.2.0-dev.33.5")))
        r_336_ok = self.run_publish(d336, health_url=srv_336_ok.url, stdin_text="n\ny\n")
        self.assertEqual(r_336_ok.returncode, 0, r_336_ok.stdout + r_336_ok.stderr)
        self.assertEqual(srv_336_ok.requests, [("GET", "/kiln/mcp/health")])
        self.assertNotIn("HOSTED MCP", r_336_ok.stderr)

        srv_336_old = self.start_server(static_responder(health_json("0.2.0-dev.31.31", "0.2.0-dev.33.5")))
        r_336_old = self.run_publish(d336, health_url=srv_336_old.url, stdin_text="n\ny\n")
        self.assertEqual(r_336_old.returncode, 0, r_336_old.stdout + r_336_old.stderr)
        self.assertIn(f"tools/mcp-host/deploy.sh {d335} --host example-host", r_336_old.stderr)
        self.assertNotIn(str(d336), r_336_old.stderr)

        # Declining both frostdev.io and GitHub makes no MCP health request
        srv_none = self.start_server(static_responder(health_json("0.2.0-dev.31.31", "0.2.0-dev.33.5")))
        r_none = self.run_publish(d335, health_url=srv_none.url, stdin_text="n\nn\n")
        self.assertEqual(r_none.returncode, 0, r_none.stdout + r_none.stderr)
        self.assertEqual(srv_none.requests, [])
        self.assertNotIn("HOSTED MCP", r_none.stderr)

        # Idempotent full rerun when current.zip already points to 33.5 checks once and passes/warns accurately
        srv_rerun = self.start_server(static_responder(health_json("0.2.0-dev.33.5", "0.2.0-dev.33.5")))
        r_rerun = self.run_publish(d335, health_url=srv_rerun.url, current_mcp="kiln-mcp-data-0.2.0-dev.33.5.zip", extra_args=("--yes",))
        self.assertEqual(r_rerun.returncode, 0, r_rerun.stdout + r_rerun.stderr)
        self.assertEqual(srv_rerun.requests, [("GET", "/kiln/mcp/health")])
        self.assertIn("hosted MCP health OK", r_rerun.stdout)
        self.assertNotIn("HOSTED MCP", r_rerun.stderr)

    def test_optional_mcp_move_and_roadmap_failures_keep_release_exit_zero(self):
        d335 = self.make_release_dir("0.2.0-dev.33.5", with_sdk=True)

        # If latest_mcp ssh move fails, check_mcp_health still compares active live versions truthfully
        srv_same = self.start_server(static_responder(health_json("0.2.0-dev.33.4", "0.2.0-dev.33.4")))
        r = self.run_publish(
            d335,
            health_url=srv_same.url,
            current_mcp="kiln-mcp-data-0.2.0-dev.33.4.zip",
            extra_args=("--yes",),
            fail_mcp_move=True,
        )
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("WARNING: the hosted MCP server's data was not moved to 0.2.0-dev.33.5", r.stderr)
        self.assertIn("program 0.2.0-dev.33.4 matches active data bundle 0.2.0-dev.33.4", r.stdout)
        self.assertNotIn("HOSTED MCP PROGRAM IS OLDER", r.stderr)

        # Even if latest_mcp move AND roadmap fail, a stale live MCP program is still warned and release exits 0
        srv_stale = self.start_server(static_responder(health_json("0.2.0-dev.31.31", "0.2.0-dev.33.4")))
        r2 = self.run_publish(
            d335,
            health_url=srv_stale.url,
            current_mcp="kiln-mcp-data-0.2.0-dev.33.4.zip",
            extra_args=("--yes",),
            fail_mcp_move=True,
            fail_roadmap=True,
        )
        self.assertEqual(r2.returncode, 0, r2.stdout + r2.stderr)
        self.assertIn("WARNING: HOSTED MCP PROGRAM IS OLDER THAN DATA BUNDLE", r2.stderr)
        self.assertIn("== Hosted MCP server version check", r2.stderr)
        self.assertIn("WARNING: ROADMAP NOT UPDATED", r2.stderr)
        self.assertIn("tools/mcp-host/deploy.sh ~/Kiln-release/kiln-0.2.0-dev.33.4 --host example-host", r2.stderr)

        # readlink output with CR/whitespace when an older hotfix keeps a newer bundle
        d3240 = self.make_release_dir("0.2.0-dev.32.40", with_sdk=True)
        srv_335_old = self.start_server(static_responder(health_json("0.2.0-dev.31.31", "0.2.0-dev.33.5")))
        r3 = self.run_publish(
            d3240,
            health_url=srv_335_old.url,
            current_mcp=" kiln-mcp-data-0.2.0-dev.33.5.zip\r\n",
            extra_args=("--yes",),
        )
        self.assertEqual(r3.returncode, 0, r3.stdout + r3.stderr)
        self.assertIn("the hosted MCP server keeps the newer 0.2.0-dev.33.5", r3.stdout)
        self.assertIn(f"tools/mcp-host/deploy.sh {d335} --host example-host", r3.stderr)
        self.assertNotIn(str(d3240), r3.stderr)


if __name__ == "__main__":
    unittest.main()
