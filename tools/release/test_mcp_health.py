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
            b" " * (mcp_health.MAX_BODY_BYTES + 1),
        ]
        for raw in bad_payloads:
            with self.subTest(raw=raw[:60]):
                with self.assertRaises(mcp_health.MalformedHealthError):
                    mcp_health.parse_health_payload(raw)

    def test_invalid_timeout_and_unsupported_scheme(self):
        for bad in ("0", "-1", "abc", "inf", "nan", "61"):
            with self.subTest(timeout=bad):
                with self.assertRaises(ValueError):
                    mcp_health.validate_timeout(bad)
        ok, msg = mcp_health.check_health("file:///etc/passwd", timeout=1)
        self.assertFalse(ok)
        self.assertIn("unsupported health URL", msg)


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
        roadmap.write_text("#!/usr/bin/env python3\nimport sys\nsys.exit(0)\n")
        roadmap.chmod(0o755)

        self.key = test_beta.Key()
        conf = self.repo / "launcher/src-tauri/tauri.conf.json"
        conf.parent.mkdir(parents=True)
        conf.write_text(json.dumps({"plugins": {"updater": {"pubkey": self.key.pub}}}))

        git_env = dict(
            os.environ,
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
if [[ $1 == release && $2 == view && " $* " == *" --json isDraft "* ]]; then
  echo true
  exit 0
fi
exit 0
"""
        )
        (self.stub_bin / "curl").write_text(
            f"""#!/usr/bin/env bash
echo "curl $*" >> '{self.cmd_log}'
url="${{@: -1}}"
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

    def run_publish(self, release_dir, *, health_url, timeout="2", current_mcp="", extra_args=()):
        if self.cmd_log.exists():
            self.cmd_log.unlink()
        env = dict(self.base_env)
        env["PATH"] = f"{self.stub_bin}:{os.environ['PATH']}"
        env["STUB_RELEASE_DIR"] = str(release_dir)
        env["STUB_CURRENT_MCP"] = current_mcp
        env["KILN_MCP_HEALTH_URL"] = health_url
        env["KILN_MCP_HEALTH_TIMEOUT"] = str(timeout)
        env["KILN_SITE_DIR"] = str(self.tmp / "site")
        r = subprocess.run(
            ["bash", str(self.repo / "tools/release/publish.sh"), str(release_dir), "--host", "example-host", *extra_args],
            cwd=self.repo,
            env=env,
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
        self.assertIn(f"tools/mcp-host/deploy.sh {d335} --host example-host", r.stderr)

        # Malformed JSON
        srv_bad = self.start_server(static_responder(b'{"ok":true,"kiln":"?","bundle":"0.2.0-dev.33.5"}'))
        r2 = self.run_publish(d335, health_url=srv_bad.url, extra_args=("--yes",))
        self.assertEqual(r2.returncode, 0, r2.stdout + r2.stderr)
        self.assertIn("WARNING: HOSTED MCP HEALTH RESPONSE MALFORMED", r2.stderr)
        self.assertIn("== Hosted MCP server version check", r2.stderr)

        # Invalid timeout config still warns without breaking player release
        r3 = self.run_publish(d335, health_url=srv_bad.url, timeout="not-a-number", extra_args=("--yes",))
        self.assertEqual(r3.returncode, 0, r3.stdout + r3.stderr)
        self.assertIn("timeout must be a positive number", r3.stderr)


if __name__ == "__main__":
    unittest.main()
