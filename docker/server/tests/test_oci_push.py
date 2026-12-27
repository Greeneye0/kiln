# SPDX-License-Identifier: MIT
"""Unit and mocked HTTP registry tests for oci_push.py and push.sh."""

from __future__ import annotations

import base64
import hashlib
import http.server
import io
import json
import os
import shlex
import shutil
import stat
import subprocess
import tarfile
import tempfile
import threading
import unittest
import urllib.parse
import uuid
from pathlib import Path
from typing import Any

import helpers  # noqa: F401
import oci_push


def _sha256_digest(data: bytes) -> str:
    return f"sha256:{hashlib.sha256(data).hexdigest()}"


def _add_tar_bytes(tf: tarfile.TarFile, name: str, data: bytes) -> None:
    info = tarfile.TarInfo(name=name)
    info.size = len(data)
    info.mode = 0o644
    tf.addfile(info, io.BytesIO(data))


def make_oci_layout_tar(
    path: Path,
    *,
    tag_annotation: str = "registry.frostdev.io/kiln/server:0.2.0-dev.32.34",
    layer_blobs: list[bytes],
    with_nested_index: bool = True,
    with_attestation: bool = True,
    omit_manifest_body_mediatype: bool = False,
) -> dict[str, Any]:
    """Create a Docker 29 / BuildKit OCI Image Layout tar archive."""
    config_bytes = json.dumps(
        {"architecture": "amd64", "os": "linux", "rootfs": {"type": "layers", "diff_ids": []}}
    ).encode("utf-8")
    config_digest = _sha256_digest(config_bytes)

    blobs: dict[str, bytes] = {config_digest: config_bytes}
    layer_descs: list[dict[str, Any]] = []
    for raw in layer_blobs:
        dig = _sha256_digest(raw)
        blobs[dig] = raw
        layer_descs.append(
            {
                "mediaType": "application/vnd.oci.image.layer.v1.tar+gzip",
                "digest": dig,
                "size": len(raw),
            }
        )

    img_manifest: dict[str, Any] = {
        "schemaVersion": 2,
        "config": {
            "mediaType": "application/vnd.oci.image.config.v1+json",
            "digest": config_digest,
            "size": len(config_bytes),
        },
        "layers": layer_descs,
    }
    if not omit_manifest_body_mediatype:
        img_manifest["mediaType"] = oci_push.OCI_IMAGE_MANIFEST_MEDIA_TYPE
    img_manifest_bytes = json.dumps(img_manifest).encode("utf-8")
    img_manifest_digest = _sha256_digest(img_manifest_bytes)
    blobs[img_manifest_digest] = img_manifest_bytes

    expected_manifests: dict[str, bytes] = {img_manifest_digest: img_manifest_bytes}
    root_digest = img_manifest_digest
    root_bytes = img_manifest_bytes
    root_mt = oci_push.OCI_IMAGE_MANIFEST_MEDIA_TYPE

    if with_nested_index:
        index_manifests: list[dict[str, Any]] = [
            {
                "mediaType": oci_push.OCI_IMAGE_MANIFEST_MEDIA_TYPE,
                "digest": img_manifest_digest,
                "size": len(img_manifest_bytes),
                "platform": {"architecture": "amd64", "os": "linux"},
            }
        ]
        if with_attestation:
            empty_cfg = b"{}"
            empty_cfg_digest = _sha256_digest(empty_cfg)
            assert empty_cfg_digest == oci_push.EMPTY_JSON_DIGEST
            blobs[empty_cfg_digest] = empty_cfg

            in_toto = b'{"_type":"https://in-toto.io/Statement/v1"}'
            in_toto_digest = _sha256_digest(in_toto)
            blobs[in_toto_digest] = in_toto

            att_manifest = {
                "schemaVersion": 2,
                "mediaType": oci_push.OCI_IMAGE_MANIFEST_MEDIA_TYPE,
                "config": {
                    "mediaType": oci_push.EMPTY_JSON_MEDIA_TYPE,
                    "digest": empty_cfg_digest,
                    "size": 2,
                },
                "layers": [
                    {
                        "mediaType": "application/vnd.in-toto+json",
                        "digest": in_toto_digest,
                        "size": len(in_toto),
                    }
                ],
            }
            att_bytes = json.dumps(att_manifest).encode("utf-8")
            att_digest = _sha256_digest(att_bytes)
            blobs[att_digest] = att_bytes
            expected_manifests[att_digest] = att_bytes
            index_manifests.append(
                {
                    "mediaType": oci_push.OCI_IMAGE_MANIFEST_MEDIA_TYPE,
                    "digest": att_digest,
                    "size": len(att_bytes),
                    "annotations": {
                        "vnd.docker.reference.digest": img_manifest_digest,
                        "vnd.docker.reference.type": "attestation-manifest",
                    },
                    "platform": {"architecture": "unknown", "os": "unknown"},
                }
            )

        inner_index = {
            "schemaVersion": 2,
            "mediaType": oci_push.OCI_IMAGE_INDEX_MEDIA_TYPE,
            "manifests": index_manifests,
        }
        root_bytes = json.dumps(inner_index).encode("utf-8")
        root_digest = _sha256_digest(root_bytes)
        root_mt = oci_push.OCI_IMAGE_INDEX_MEDIA_TYPE
        blobs[root_digest] = root_bytes
        expected_manifests[root_digest] = root_bytes

    top_index = {
        "schemaVersion": 2,
        "mediaType": oci_push.OCI_IMAGE_INDEX_MEDIA_TYPE,
        "manifests": [
            {
                "mediaType": root_mt,
                "digest": root_digest,
                "size": len(root_bytes),
                "annotations": {"io.containerd.image.name": tag_annotation},
            }
        ],
    }

    with tarfile.open(path, "w") as tf:
        _add_tar_bytes(tf, "oci-layout", b'{"imageLayoutVersion":"1.0.0"}')
        _add_tar_bytes(tf, "index.json", json.dumps(top_index).encode("utf-8"))
        for dig, raw in blobs.items():
            hex_part = dig.split(":", 1)[1]
            _add_tar_bytes(tf, f"blobs/sha256/{hex_part}", raw)

    return {
        "blobs": blobs,
        "manifests": expected_manifests,
        "root_digest": root_digest,
        "root_bytes": root_bytes,
        "config_digest": config_digest,
    }


def make_legacy_docker_save_tar(
    path: Path,
    *,
    repo_tag: str = "registry.frostdev.io/kiln/server:0.2.0-dev.32.34",
    raw_layer_payload: bytes,
    gzipped_layer_payload: bytes,
) -> dict[str, Any]:
    """Create a legacy Docker `save` archive with raw tar + pre-gzipped layers."""
    cfg_bytes = json.dumps({"architecture": "amd64", "os": "linux"}).encode("utf-8")
    cfg_hex = hashlib.sha256(cfg_bytes).hexdigest()

    # Build a valid uncompressed tar for layer 0
    raw_tar_buf = io.BytesIO()
    with tarfile.open(fileobj=raw_tar_buf, mode="w") as ltf:
        _add_tar_bytes(ltf, "app/hello.txt", raw_layer_payload)
    raw_layer_tar = raw_tar_buf.getvalue()

    # Build a valid gzipped tar for layer 1
    gz_tar_buf = io.BytesIO()
    with tarfile.open(fileobj=gz_tar_buf, mode="w:gz") as ltf:
        _add_tar_bytes(ltf, "app/world.txt", gzipped_layer_payload)
    gz_layer_tar = gz_tar_buf.getvalue()

    manifest_json = [
        {
            "Config": f"{cfg_hex}.json",
            "RepoTags": [repo_tag],
            "Layers": ["layer0/layer.tar", "layer1/layer.tar"],
        }
    ]
    with tarfile.open(path, "w") as tf:
        _add_tar_bytes(tf, f"{cfg_hex}.json", cfg_bytes)
        _add_tar_bytes(tf, "layer0/layer.tar", raw_layer_tar)
        _add_tar_bytes(tf, "layer1/layer.tar", gz_layer_tar)
        _add_tar_bytes(tf, "manifest.json", json.dumps(manifest_json).encode("utf-8"))

    return {
        "config_bytes": cfg_bytes,
        "config_digest": f"sha256:{cfg_hex}",
        "raw_layer_tar": raw_layer_tar,
        "gz_layer_tar": gz_layer_tar,
        "gz_layer_digest": _sha256_digest(gz_layer_tar),
    }


class MockRegistryState:
    def __init__(
        self,
        *,
        auth_mode: str = "bearer",
        expected_user: str = "kiln-ci",
        expected_password: str = "super-secret-token-value",
        location_query_suffix: str = "",
    ) -> None:
        self.auth_mode = auth_mode
        self.expected_user = expected_user
        self.expected_password = expected_password
        self.location_query_suffix = location_query_suffix
        self.issued_tokens: set[str] = set()
        self.lock = threading.Lock()
        self.blobs: dict[str, bytes] = {}
        self.manifests: dict[tuple[str, str], tuple[str, bytes]] = {}
        self.uploads: dict[str, dict[str, Any]] = {}
        self.requests: list[dict[str, Any]] = []
        self.patch_ranges: list[tuple[str, str, int]] = []
        self.inject_patch_failures: list[dict[str, Any]] = []
        self.filtered: bytes | None = None  # a part that begins with these bytes is refused before the registry sees it
        self.denied = False  # the registry itself refuses every part

    def check_auth(self, headers: http.client.HTTPMessage) -> bool:
        if self.auth_mode == "none":
            return True
        auth = headers.get("Authorization") or ""
        if self.auth_mode == "bearer":
            if not auth.startswith("Bearer "):
                return False
            tok = auth[len("Bearer ") :]
            return tok in self.issued_tokens
        if self.auth_mode == "basic":
            if not auth.startswith("Basic "):
                return False
            raw = base64.b64decode(auth[len("Basic ") :]).decode("utf-8")
            return raw == f"{self.expected_user}:{self.expected_password}"
        return False


class MockRegistryServer:
    def __init__(self, state: MockRegistryState) -> None:
        self.state = state

        class Handler(http.server.BaseHTTPRequestHandler):
            protocol_version = "HTTP/1.1"

            def log_message(self, format: str, *args: Any) -> None:  # noqa: A002
                pass

            def _send(
                self,
                status: int,
                body: bytes = b"",
                headers: dict[str, str] | None = None,
            ) -> None:
                self.send_response(status)
                for k, v in (headers or {}).items():
                    self.send_header(k, v)
                self.send_header("Content-Length", str(len(body)))
                self.send_header("Docker-Distribution-Api-Version", "registry/2.0")
                self.end_headers()
                if self.command != "HEAD" and body:
                    self.wfile.write(body)

            def _read_body(self) -> bytes:
                cl = self.headers.get("Content-Length")
                if cl is None:
                    return b""
                n = int(cl)
                return self.rfile.read(n) if n > 0 else b""

            def _challenge_headers(self, scope: str | None = None) -> dict[str, str]:
                if state.auth_mode == "basic":
                    return {"WWW-Authenticate": 'Basic realm="mock-registry"'}
                host = self.headers.get("Host") or f"127.0.0.1:{self.server.server_address[1]}"
                parts = [f'realm="http://{host}/_registry/token"', 'service="registry.frostdev.io"']
                if scope:
                    parts.append(f'scope="{scope}"')
                return {"WWW-Authenticate": "Bearer " + ",".join(parts)}

            def _record(self, method: str, path: str, query: str) -> None:
                with state.lock:
                    state.requests.append({"method": method, "path": path, "query": query})

            def _handle(self) -> None:
                parsed = urllib.parse.urlsplit(self.path)
                path = parsed.path
                query = parsed.query
                body = self._read_body()
                self._record(self.command, path, query)

                if path == "/v2/" or path == "/v2":
                    if not state.check_auth(self.headers):
                        self._send(401, b'{"errors":[{"code":"UNAUTHORIZED"}]}', self._challenge_headers())
                        return
                    self._send(200, b"{}", {"Content-Type": "application/json"})
                    return

                if path == "/_registry/token":
                    auth = self.headers.get("Authorization") or ""
                    if not auth.startswith("Basic "):
                        self._send(401, b'{"errors":[{"code":"UNAUTHORIZED"}]}')
                        return
                    decoded = base64.b64decode(auth[len("Basic ") :]).decode("utf-8")
                    if decoded != f"{state.expected_user}:{state.expected_password}":
                        self._send(401, b'{"errors":[{"code":"UNAUTHORIZED"}]}')
                        return
                    tok = f"foci1p.test.{uuid.uuid4().hex}"
                    with state.lock:
                        state.issued_tokens.add(tok)
                    payload = json.dumps({"token": tok, "access_token": tok, "expires_in": 3600}).encode("utf-8")
                    self._send(200, payload, {"Content-Type": "application/json"})
                    return

                if not path.startswith("/v2/"):
                    self._send(404, b'{"errors":[{"code":"UNSUPPORTED"}]}')
                    return

                if not state.check_auth(self.headers):
                    self._send(401, b'{"errors":[{"code":"UNAUTHORIZED"}]}', self._challenge_headers())
                    return

                if path.endswith("/blobs/uploads/") or path.endswith("/blobs/uploads"):
                    repo = path[len("/v2/") :].rsplit("/blobs/uploads", 1)[0]
                    qs = urllib.parse.parse_qs(query)
                    if self.command == "POST" and "digest" in qs:
                        dig = qs["digest"][0]
                        if _sha256_digest(body) != dig:
                            self._send(400, b'{"errors":[{"code":"DIGEST_INVALID"}]}')
                            return
                        with state.lock:
                            state.blobs[dig] = body
                        self._send(
                            201,
                            b"",
                            {"Location": f"/v2/{repo}/blobs/{dig}", "Docker-Content-Digest": dig},
                        )
                        return
                    if self.command == "POST":
                        uid = str(uuid.uuid4())
                        with state.lock:
                            state.uploads[uid] = {"repo": repo, "buf": bytearray()}
                        loc = f"/v2/{repo}/blobs/uploads/{uid}{state.location_query_suffix}"
                        self._send(202, b"", {"Location": loc, "Docker-Upload-UUID": uid, "Range": "0-0"})
                        return

                if "/blobs/uploads/" in path:
                    prefix, uid = path.rsplit("/blobs/uploads/", 1)
                    repo = prefix[len("/v2/") :]
                    with state.lock:
                        sess = state.uploads.get(uid)
                    if sess is None or sess["repo"] != repo:
                        self._send(404, b'{"errors":[{"code":"BLOB_UPLOAD_UNKNOWN"}]}')
                        return

                    loc = f"/v2/{repo}/blobs/uploads/{uid}{state.location_query_suffix}"
                    if self.command == "GET":
                        n = len(sess["buf"])
                        rng = "0-0" if n <= 0 else f"0-{n - 1}"
                        self._send(204, b"", {"Location": loc, "Docker-Upload-UUID": uid, "Range": rng})
                        return

                    if self.command == "DELETE":
                        with state.lock:
                            state.uploads.pop(uid, None)
                        self._send(204, b"")
                        return

                    if self.command == "PATCH":
                        cr = self.headers.get("Content-Range")
                        if not cr or "-" not in cr:
                            self._send(416, b'{"errors":[{"code":"RANGE_NOT_SATISFIABLE"}]}')
                            return
                        start_s, end_s = cr.split("-", 1)
                        start, end = int(start_s), int(end_s)
                        if state.filtered is not None and body.startswith(state.filtered):
                            self._send(403, b"<!DOCTYPE html><title>Attention Required! | Cloudflare</title>")
                            return
                        if state.denied:
                            self._send(403, b'{"errors":[{"code":"DENIED","message":"requested access to the resource is denied"}]}')
                            return

                        with state.lock:
                            inj = state.inject_patch_failures.pop(0) if state.inject_patch_failures else None

                        if inj is not None:
                            if inj.get("commit_before_fail"):
                                if start == len(sess["buf"]) and len(body) == end - start + 1:
                                    sess["buf"].extend(body)
                            self._send(inj.get("status", 503), b'{"errors":[{"code":"INTERNAL_ERROR"}]}')
                            return

                        if start != len(sess["buf"]) or len(body) != end - start + 1:
                            n = len(sess["buf"])
                            rng = "0-0" if n <= 0 else f"0-{n - 1}"
                            self._send(416, b'{"errors":[{"code":"RANGE_NOT_SATISFIABLE"}]}', {"Range": rng})
                            return

                        sess["buf"].extend(body)
                        with state.lock:
                            state.patch_ranges.append((uid, cr, len(body)))
                        n = len(sess["buf"])
                        self._send(
                            202,
                            b"",
                            {"Location": loc, "Docker-Upload-UUID": uid, "Range": f"0-{n - 1}"},
                        )
                        return

                    if self.command == "PUT":
                        qs = urllib.parse.parse_qs(query)
                        dig = qs.get("digest", [""])[0]
                        if body:
                            sess["buf"].extend(body)
                        assembled = bytes(sess["buf"])
                        if _sha256_digest(assembled) != dig:
                            self._send(400, b'{"errors":[{"code":"DIGEST_INVALID"}]}')
                            return
                        with state.lock:
                            state.blobs[dig] = assembled
                            state.uploads.pop(uid, None)
                        self._send(
                            201,
                            b"",
                            {"Location": f"/v2/{repo}/blobs/{dig}", "Docker-Content-Digest": dig},
                        )
                        return

                if "/blobs/" in path:
                    prefix, dig = path.rsplit("/blobs/", 1)
                    _repo = prefix[len("/v2/") :]
                    with state.lock:
                        blob = state.blobs.get(dig)
                    if blob is None:
                        self._send(404, b'{"errors":[{"code":"BLOB_UNKNOWN"}]}')
                        return
                    # a HEAD answer gets the blob's size once and no body (_send writes none)
                    self._send(200, blob, {"Docker-Content-Digest": dig})
                    return

                if "/manifests/" in path:
                    prefix, ref = path.rsplit("/manifests/", 1)
                    repo = prefix[len("/v2/") :]
                    if self.command == "PUT":
                        doc = json.loads(body.decode("utf-8"))
                        mt = self.headers.get("Content-Type", "")
                        if doc.get("mediaType") and doc["mediaType"] != mt:
                            self._send(400, b'{"errors":[{"code":"MANIFEST_INVALID"}]}')
                            return
                        dig = _sha256_digest(body)
                        with state.lock:
                            if "manifests" in doc:
                                for child in doc["manifests"]:
                                    if (repo, child["digest"]) not in state.manifests:
                                        self._send(400, b'{"errors":[{"code":"MANIFEST_BLOB_UNKNOWN"}]}')
                                        return
                            else:
                                cfg = doc["config"]
                                if cfg["digest"] not in state.blobs:
                                    self._send(400, b'{"errors":[{"code":"MANIFEST_BLOB_UNKNOWN"}]}')
                                    return
                                for layer in doc["layers"]:
                                    if layer["digest"] not in state.blobs:
                                        self._send(400, b'{"errors":[{"code":"MANIFEST_BLOB_UNKNOWN"}]}')
                                        return
                            state.manifests[(repo, dig)] = (mt, body)
                            state.manifests[(repo, ref)] = (mt, body)
                        self._send(
                            201,
                            b"",
                            {"Location": f"/v2/{repo}/manifests/{dig}", "Docker-Content-Digest": dig},
                        )
                        return

                self._send(404, b'{"errors":[{"code":"UNSUPPORTED"}]}')

            def do_GET(self) -> None:  # noqa: N802
                self._handle()

            def do_HEAD(self) -> None:  # noqa: N802
                self._handle()

            def do_POST(self) -> None:  # noqa: N802
                self._handle()

            def do_PATCH(self) -> None:  # noqa: N802
                self._handle()

            def do_PUT(self) -> None:  # noqa: N802
                self._handle()

            def do_DELETE(self) -> None:  # noqa: N802
                self._handle()

        self._httpd = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.base_url = f"http://127.0.0.1:{self._httpd.server_address[1]}"
        self._thread = threading.Thread(target=self._httpd.serve_forever, daemon=True)

    def __enter__(self) -> MockRegistryServer:
        self._thread.start()
        return self

    def __exit__(self, *args: Any) -> None:
        self._httpd.shutdown()
        self._httpd.server_close()
        self._thread.join(timeout=2)


class OciPushTests(unittest.TestCase):
    def test_parse_target_ref_variants(self) -> None:
        r1 = oci_push.parse_target_ref("registry.frostdev.io/kiln/server:0.2.0-dev.32.34")
        self.assertEqual((r1.base_url, r1.repo, r1.reference), ("https://registry.frostdev.io", "kiln/server", "0.2.0-dev.32.34"))

        r2 = oci_push.parse_target_ref("127.0.0.1:8080/kiln/server:dev", insecure=True)
        self.assertEqual((r2.base_url, r2.repo, r2.reference), ("http://127.0.0.1:8080", "kiln/server", "dev"))

        r3 = oci_push.parse_target_ref("kiln/server", registry_override="http://127.0.0.1:9999")
        self.assertEqual((r3.base_url, r3.repo, r3.reference), ("http://127.0.0.1:9999", "kiln/server", "latest"))

        r4 = oci_push.parse_target_ref("localhost:5000/kiln/server@" + "sha256:" + ("a" * 64), insecure=True)
        self.assertEqual(r4.base_url, "http://localhost:5000")
        self.assertEqual(r4.repo, "kiln/server")
        self.assertEqual(r4.reference, "sha256:" + ("a" * 64))

    def test_oci_layout_bearer_auth_blob_skip_chunked_boundaries_and_multi_tag(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            tar_path = root / "oci-image.tar"
            # Layer 0: exact 2-chunk boundary (8192 B with 4096 B chunks) -> skipped on HEAD
            # Layer 1: exact 2-chunk boundary (8192 B) -> uploaded in 2 chunks
            # Layer 2: uneven final chunk (10000 B = 4096 + 4096 + 1808) -> uploaded in 3 chunks
            # Layer 3: tiny 256 B layer -> monolithic POST ?digest=...
            layer0 = os.urandom(8192)
            layer1 = b"A" * 4096 + b"B" * 4096
            layer2 = b"C" * 4096 + b"D" * 4096 + b"E" * 1808
            layer3 = b"tiny-layer-bytes" * 16
            archive = make_oci_layout_tar(
                tar_path,
                layer_blobs=[layer0, layer1, layer2, layer3],
                with_nested_index=True,
                with_attestation=True,
            )
            layer0_digest = _sha256_digest(layer0)
            layer1_digest = _sha256_digest(layer1)
            layer2_digest = _sha256_digest(layer2)
            layer3_digest = _sha256_digest(layer3)

            state = MockRegistryState(auth_mode="bearer")
            state.blobs[layer0_digest] = layer0  # already present on registry!

            with MockRegistryServer(state) as srv:
                targets = [
                    oci_push.parse_target_ref("kiln/server:dev", registry_override=srv.base_url),
                    oci_push.parse_target_ref("kiln/server:0.2.0-dev.32.34", registry_override=srv.base_url),
                    oci_push.parse_target_ref("kiln/server:latest", registry_override=srv.base_url),
                ]
                log_buf = io.StringIO()
                oci_push.push_image(
                    targets,
                    oci_tar=tar_path,
                    username=state.expected_user,
                    password=state.expected_password,
                    chunk_size=4096,
                    monolithic_max_bytes=1024,
                    retry_delay=0.01,
                    log_out=log_buf,
                )

            # Verify token exchange occurred via WWW-Authenticate
            token_reqs = [r for r in state.requests if r["path"] == "/_registry/token"]
            self.assertEqual(len(token_reqs), 1)
            self.assertIn("service=registry.frostdev.io", token_reqs[0]["query"])
            self.assertIn("repository%3Akiln%2Fserver%3Apull%2Cpush", token_reqs[0]["query"])

            # Verify skipped layer0 had zero upload requests (only HEAD)
            self.assertIn(f"skip blob {layer0_digest[:19]}...", log_buf.getvalue())
            # Verify exact chunk boundaries for layer1 (2 chunks) and layer2 (3 chunks)
            ranges = [r[1] for r in state.patch_ranges]
            self.assertEqual(
                ranges,
                [
                    "0-4095",
                    "4096-8191",
                    "0-4095",
                    "4096-8191",
                    "8192-9999",
                ],
            )

            # Verify every blob matches byte-for-byte
            self.assertEqual(state.blobs[layer0_digest], layer0)
            self.assertEqual(state.blobs[layer1_digest], layer1)
            self.assertEqual(state.blobs[layer2_digest], layer2)
            self.assertEqual(state.blobs[layer3_digest], layer3)
            self.assertEqual(state.blobs[archive["config_digest"]], archive["blobs"][archive["config_digest"]])

            # Verify child manifests + all 3 target tags exist, and child manifests were uploaded once
            for tag in ("dev", "0.2.0-dev.32.34", "latest"):
                mt, raw = state.manifests[("kiln/server", tag)]
                self.assertEqual(mt, oci_push.OCI_IMAGE_INDEX_MEDIA_TYPE)
                self.assertEqual(raw, archive["root_bytes"])

            manifest_puts = [r for r in state.requests if r["method"] == "PUT" and "/manifests/" in r["path"]]
            # 2 children (amd64 manifest + attestation manifest) + 3 target tags = 5 PUTs total
            self.assertEqual(len(manifest_puts), 5)

    def test_oci_layout_without_body_mediatype_and_location_query_merge(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            tar_path = root / "buildx-oci.tar"
            layer = b"X" * 5000
            archive = make_oci_layout_tar(
                tar_path,
                layer_blobs=[layer],
                with_nested_index=False,
                with_attestation=False,
                omit_manifest_body_mediatype=True,
            )
            state = MockRegistryState(auth_mode="basic", location_query_suffix="?_state=tok123")
            with MockRegistryServer(state) as srv:
                tgt = oci_push.parse_target_ref("kiln/server:v1", registry_override=srv.base_url)
                oci_push.push_image(
                    [tgt],
                    oci_tar=tar_path,
                    username=state.expected_user,
                    password=state.expected_password,
                    chunk_size=2048,
                    retry_delay=0.01,
                    quiet=True,
                )

            self.assertEqual(state.blobs[_sha256_digest(layer)], layer)
            mt, raw = state.manifests[("kiln/server", "v1")]
            self.assertEqual(mt, oci_push.OCI_IMAGE_MANIFEST_MEDIA_TYPE)
            self.assertEqual(raw, archive["root_bytes"])
            put_queries = [r["query"] for r in state.requests if r["method"] == "PUT" and "/blobs/uploads/" in r["path"]]
            self.assertEqual(len(put_queries), 1)
            self.assertIn("_state=tok123", put_queries[0])
            self.assertIn("digest=sha256%3A", put_queries[0])

    def test_legacy_docker_save_gzips_uncompressed_and_preserves_gzipped_layers(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            tar_path = root / "legacy-docker.tar"
            legacy = make_legacy_docker_save_tar(
                tar_path,
                raw_layer_payload=b"hello-legacy-" * 500,
                gzipped_layer_payload=b"already-gz-" * 500,
            )
            state = MockRegistryState(auth_mode="bearer")
            with MockRegistryServer(state) as srv:
                tgt = oci_push.parse_target_ref("kiln/server:legacy", registry_override=srv.base_url)
                oci_push.push_image(
                    [tgt],
                    oci_tar=tar_path,
                    username=state.expected_user,
                    password=state.expected_password,
                    chunk_size=4096,
                    retry_delay=0.01,
                    quiet=True,
                )

            mt, raw_manifest = state.manifests[("kiln/server", "legacy")]
            self.assertEqual(mt, oci_push.DOCKER_V2_MANIFEST_MEDIA_TYPE)
            doc = json.loads(raw_manifest.decode("utf-8"))
            self.assertEqual(doc["config"]["digest"], legacy["config_digest"])
            self.assertEqual(len(doc["layers"]), 2)
            # Layer 0 was uncompressed tar -> gzipped by oci_push
            l0_bytes = state.blobs[doc["layers"][0]["digest"]]
            self.assertTrue(l0_bytes.startswith(b"\x1f\x8b"))
            # Layer 1 was already gzipped -> preserved byte-for-byte
            self.assertEqual(doc["layers"][1]["digest"], legacy["gz_layer_digest"])
            self.assertEqual(state.blobs[legacy["gz_layer_digest"]], legacy["gz_layer_tar"])

    def test_patch_transient_503_recovery_both_uncommitted_and_committed(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            tar_path = root / "retry.tar"
            blob_data = b"0" * 4096 + b"1" * 4096 + b"2" * 1500
            make_oci_layout_tar(
                tar_path,
                layer_blobs=[blob_data],
                with_nested_index=False,
                with_attestation=False,
            )
            state = MockRegistryState(auth_mode="bearer")
            # Failure 1: 503 BEFORE server saves chunk 0 (offset stays 0)
            # Failure 2: 503 AFTER server actually saved chunk 1 (client must advance via GET Range!)
            state.inject_patch_failures = [
                {"status": 503, "commit_before_fail": False},
                {"status": 503, "commit_before_fail": True},
            ]

            with MockRegistryServer(state) as srv:
                tgt = oci_push.parse_target_ref("kiln/server:retry", registry_override=srv.base_url)
                oci_push.push_image(
                    [tgt],
                    oci_tar=tar_path,
                    username=state.expected_user,
                    password=state.expected_password,
                    chunk_size=4096,
                    retries=3,
                    retry_delay=0.01,
                    quiet=True,
                )

            self.assertEqual(state.blobs[_sha256_digest(blob_data)], blob_data)
            get_probes = [r for r in state.requests if r["method"] == "GET" and "/blobs/uploads/" in r["path"]]
            self.assertEqual(len(get_probes), 2)

    def test_patch_416_conflict_aborts_and_restarts_upload_session(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            tar_path = root / "conflict.tar"
            blob_data = b"R" * 4096 + b"S" * 3000
            make_oci_layout_tar(
                tar_path,
                layer_blobs=[blob_data],
                with_nested_index=False,
                with_attestation=False,
            )
            state = MockRegistryState(auth_mode="bearer")
            with MockRegistryServer(state) as srv:
                # Inject 416 on chunk 0 AFTER committing it -> GET Range recovers offset and continues cleanly
                state.inject_patch_failures = [
                    {"status": 416, "commit_before_fail": True},
                ]
                tgt = oci_push.parse_target_ref("kiln/server:restart", registry_override=srv.base_url)
                oci_push.push_image(
                    [tgt],
                    oci_tar=tar_path,
                    username=state.expected_user,
                    password=state.expected_password,
                    chunk_size=4096,
                    retries=2,
                    retry_delay=0.01,
                    quiet=True,
                )

            self.assertEqual(state.blobs[_sha256_digest(blob_data)], blob_data)
            # Chunk 0 was committed before 416 -> probe recovered offset 4096 and uploaded chunk 1 without needing restart!
            # Now force an actual session restart by injecting 416 on chunk 1 AFTER offset=0 where buffer has wrong length:
            state2 = MockRegistryState(auth_mode="bearer")
            with MockRegistryServer(state2) as srv2:
                # Inject 416 on chunk 0 WITH commit_before_fail=True -> probed_end==4095==end -> recovers;
                # Inject 416 on chunk 0 with status 416 and commit_before_fail=False -> probed_end==0 -> Wait:
                # Look at oci_push.py: on 416, oci_push always sets restart_session=True unless probed_end == end and end > 0!
                state2.inject_patch_failures = [{"status": 416, "commit_before_fail": False}]
                tgt2 = oci_push.parse_target_ref("kiln/server:restart2", registry_override=srv2.base_url)
                oci_push.push_image(
                    [tgt2],
                    oci_tar=tar_path,
                    username=state2.expected_user,
                    password=state2.expected_password,
                    chunk_size=4096,
                    retries=2,
                    retry_delay=0.01,
                    quiet=True,
                )
            self.assertEqual(state2.blobs[_sha256_digest(blob_data)], blob_data)
            deletes = [r for r in state2.requests if r["method"] == "DELETE" and "/blobs/uploads/" in r["path"]]
            self.assertEqual(len(deletes), 1)
            posts = [r for r in state2.requests if r["method"] == "POST" and r["query"] == ""]
            self.assertEqual(len(posts), 2)

    def _push_one_layer(self, state: MockRegistryState, blob_data: bytes) -> None:
        with tempfile.TemporaryDirectory() as td, MockRegistryServer(state) as srv:
            tar_path = Path(td) / "one.tar"
            make_oci_layout_tar(tar_path, layer_blobs=[blob_data], with_nested_index=False, with_attestation=False)
            oci_push.push_image(
                [oci_push.parse_target_ref("kiln/server:one", registry_override=srv.base_url)],
                oci_tar=tar_path,
                username=state.expected_user,
                password=state.expected_password,
                chunk_size=4096,
                retries=2,
                retry_delay=0.01,
                quiet=True,
            )

    def test_a_part_refused_in_front_of_the_registry_goes_through_cut_in_other_places(self) -> None:
        blob_data = bytes(range(256)) * 48  # 12 KiB: parts of 4096 begin at 0, 4096 and 8192
        blob_data = blob_data[:8192] + b"like an attack" + blob_data[8206:]
        state = MockRegistryState(auth_mode="bearer")
        state.filtered = b"like an attack"
        self._push_one_layer(state, blob_data)
        self.assertEqual(state.blobs[_sha256_digest(blob_data)], blob_data)
        sessions = list(dict.fromkeys(uid for uid, _, _ in state.patch_ranges))
        self.assertEqual(len(sessions), 2)
        self.assertEqual({n for uid, _, n in state.patch_ranges if uid == sessions[0]}, {4096})
        self.assertEqual([r for uid, r, _ in state.patch_ranges if uid == sessions[1]][:2], ["0-3583", "3584-7167"])
        self.assertEqual(state.uploads, {}, "the refused session is not left behind")

    def test_a_part_that_is_refused_wherever_it_is_cut_ends_with_that_word(self) -> None:
        state = MockRegistryState(auth_mode="bearer")
        state.filtered = b"at the very start"
        with self.assertRaisesRegex(oci_push.OciPushError, r"failed after 3 sessions; HTTP 403 for range 0-\d+, not from the registry itself: .*Cloudflare"):
            self._push_one_layer(state, b"at the very start" + b"x" * 9000)

    def test_the_registrys_own_403_is_final(self) -> None:
        state = MockRegistryState(auth_mode="bearer")
        state.denied = True
        with self.assertRaisesRegex(oci_push.OciPushError, "returned HTTP 403: .*DENIED"):
            self._push_one_layer(state, b"y" * 9000)
        self.assertEqual(len([r for r in state.requests if r["method"] == "POST" and r["query"] == ""]), 1)

    def test_the_next_part_size_never_begins_where_it_was_refused(self) -> None:
        mib = 1024 * 1024
        self.assertEqual(oci_push._smaller_part(16 * mib, 256 * mib), 14 * mib)  # what got 33.37's image through
        for part in (16 * mib, 4096, 9, 2, 1):
            for at in (0, part, 7 * part, 49 * part):
                size = oci_push._smaller_part(part, at)
                self.assertTrue(1 <= size <= part and (not at or size == 1 or at % size), (part, at, size))

    def test_dry_run_makes_zero_registry_writes_and_cli_password_stdin(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            tar_path = root / "dryrun.tar"
            make_oci_layout_tar(
                tar_path,
                layer_blobs=[b"Z" * 9000],
                with_nested_index=False,
                with_attestation=False,
            )
            state = MockRegistryState(auth_mode="bearer")
            with MockRegistryServer(state) as srv:
                # Dry-run should make ZERO HTTP calls at all
                dry = subprocess.run(
                    [
                        "python3",
                        str(helpers.SCRIPTS_DIR / "oci_push.py"),
                        "--oci-tar",
                        str(tar_path),
                        "--registry",
                        srv.base_url,
                        "--chunk-size",
                        "4KiB",
                        "--dry-run",
                        "kiln/server:dry",
                    ],
                    capture_output=True,
                    text=True,
                    check=False,
                )
                self.assertEqual(dry.returncode, 0, dry.stderr)
                self.assertEqual(state.requests, [])
                self.assertIn("3 x PATCH <= 4.00 KiB", dry.stderr)

                # Real CLI push using --password-stdin and --user
                real = subprocess.run(
                    [
                        "python3",
                        str(helpers.SCRIPTS_DIR / "oci_push.py"),
                        "--oci-tar",
                        str(tar_path),
                        "--registry",
                        srv.base_url,
                        "--chunk-size",
                        "4096",
                        "--retry-delay",
                        "0.01",
                        "--user",
                        state.expected_user,
                        "--password-stdin",
                        "kiln/server:stdin-tag",
                    ],
                    input=state.expected_password + "\n",
                    capture_output=True,
                    text=True,
                    check=False,
                )
                self.assertEqual(real.returncode, 0, real.stderr)
                self.assertNotIn(state.expected_password, real.stdout + real.stderr)
                self.assertIn(("kiln/server", "stdin-tag"), state.manifests)

    def test_tar_path_traversal_is_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            evil_tar = root / "evil.tar"
            with tarfile.open(evil_tar, "w") as tf:
                _add_tar_bytes(tf, "../escape.txt", b"nope")
            with self.assertRaises(oci_push.OciPushError):
                oci_push.push_image(
                    [oci_push.parse_target_ref("kiln/server:x", registry_override="http://127.0.0.1:1")],
                    oci_tar=evil_tar,
                    dry_run=True,
                    quiet=True,
                )

    def test_push_sh_loads_registry_env_preserves_overrides_and_pushes_via_oci_push(self) -> None:
        push_sh = Path(__file__).resolve().parent.parent / "push.sh"
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            fake_home = root / "home"
            cfg_dir = fake_home / ".config" / "kiln-release"
            cfg_dir.mkdir(parents=True)
            secret_tok = "top-secret-registry-token-999"
            (cfg_dir / "registry.env").write_text(
                "\n".join(
                    [
                        "REGISTRY_HOST=registry.frostdev.io",
                        "REGISTRY_REPO=kiln/server",
                        "REGISTRY_PUSH_USER=env-user",
                        f"REGISTRY_PUSH_TOKEN={secret_tok}",
                    ]
                )
                + "\n",
                encoding="utf-8",
            )

            # 1. Dry-run: verifies oci_push.py used for frostdev.io, docker push for --ghcr, token never printed
            dry = subprocess.run(
                [
                    "bash",
                    str(push_sh),
                    "--version",
                    "0.2.0-dev.32.34",
                    "--ghcr",
                    "--dry-run",
                ],
                env={
                    "PATH": os.environ["PATH"],
                    "HOME": str(fake_home),
                    "TMPDIR": str(root),
                },
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(dry.returncode, 0, dry.stderr)
            self.assertIn("oci_push.py", dry.stdout)
            self.assertIn("--user env-user", dry.stdout)
            self.assertIn("--password-env REGISTRY_PUSH_TOKEN", dry.stdout)
            self.assertIn("+ docker push ghcr.io/frostdev-ops/kiln-server:dev", dry.stdout)
            self.assertNotIn(secret_tok, dry.stdout + dry.stderr)

            # 2. End-to-end push.sh -> oci_push.py -> mock registry using stub `docker` on PATH
            tar_path = root / "stub-docker-save.tar"
            layer_data = b"M" * 6000
            make_oci_layout_tar(
                tar_path,
                tag_annotation="kiln/server:dev",
                layer_blobs=[layer_data],
                with_nested_index=False,
                with_attestation=False,
            )
            stub_bin = root / "bin"
            stub_bin.mkdir()
            stub_docker = stub_bin / "docker"
            stub_docker.write_text(
                "#!/usr/bin/env bash\n"
                "if [[ $1 == image && $2 == inspect ]]; then exit 0; fi\n"
                f"if [[ $1 == save ]]; then cat {shlex.quote(str(tar_path))}; exit 0; fi\n"
                "echo \"unexpected docker args: $*\" >&2; exit 1\n",
                encoding="utf-8",
            )
            stub_docker.chmod(stub_docker.stat().st_mode | stat.S_IXUSR)

            override_tok = "caller-override-token-123"
            state = MockRegistryState(
                auth_mode="bearer",
                expected_user="env-user",
                expected_password=override_tok,
            )
            with MockRegistryServer(state) as srv:
                env_file_override = root / "custom-registry.env"
                env_file_override.write_text(
                    "\n".join(
                        [
                            f"REGISTRY_HOST={srv.base_url}",
                            "REGISTRY_REPO=kiln/server",
                            "REGISTRY_PUSH_USER=env-user",
                            f"REGISTRY_PUSH_TOKEN={secret_tok}",
                        ]
                    )
                    + "\n",
                    encoding="utf-8",
                )
                res = subprocess.run(
                    [
                        "bash",
                        str(push_sh),
                        "--version",
                        "0.2.0-dev.32.34",
                        "--chunked",
                        "--chunk-size",
                        "2048",
                        "--yes",
                    ],
                    env={
                        "PATH": f"{stub_bin}:{os.environ['PATH']}",
                        "HOME": str(fake_home),
                        "TMPDIR": str(root),
                        "KILN_REGISTRY_ENV": str(env_file_override),
                        # Verify caller env var beats registry.env!
                        "REGISTRY_PUSH_TOKEN": override_tok,
                    },
                    capture_output=True,
                    text=True,
                    check=False,
                )
                self.assertEqual(res.returncode, 0, res.stderr)
                self.assertNotIn(override_tok, res.stdout + res.stderr)
                self.assertNotIn(secret_tok, res.stdout + res.stderr)
                self.assertEqual(state.blobs[_sha256_digest(layer_data)], layer_data)
                for expected_tag in ("dev", "0.2.0-dev.32.34", "latest"):
                    self.assertIn(("kiln/server", expected_tag), state.manifests)

            # 3. Non-frostdev registry uses docker push by default, and oci_push.py when --chunked is set
            non_frost_default = subprocess.run(
                [
                    "bash",
                    str(push_sh),
                    "--registry",
                    "example.invalid/kiln/server",
                    "--version",
                    "0.2.0-dev.32.34",
                    "--dry-run",
                ],
                env={"PATH": os.environ["PATH"], "HOME": str(fake_home), "TMPDIR": str(root)},
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(non_frost_default.returncode, 0, non_frost_default.stderr)
            self.assertIn("+ docker push example.invalid/kiln/server:dev", non_frost_default.stdout)
            self.assertNotIn("oci_push.py", non_frost_default.stdout)

            non_frost_chunked = subprocess.run(
                [
                    "bash",
                    str(push_sh),
                    "--registry",
                    "example.invalid/kiln/server",
                    "--chunked",
                    "--version",
                    "0.2.0-dev.32.34",
                    "--dry-run",
                ],
                env={"PATH": os.environ["PATH"], "HOME": str(fake_home), "TMPDIR": str(root)},
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(non_frost_chunked.returncode, 0, non_frost_chunked.stderr)
            self.assertIn("oci_push.py", non_frost_chunked.stdout)

    def test_dockerfile_ge_proton_trim_preserves_wine_and_mscoree(self) -> None:
        dockerfile = (Path(__file__).resolve().parent.parent / "Dockerfile").read_text(encoding="utf-8")
        for keep_check in (
            'test -x "$ge_root/files/bin/wine"',
            'test -x "$ge_root/files/bin/wineserver"',
            'test -f "$ge_root/files/lib/wine/x86_64-windows/mscoree.dll"',
        ):
            self.assertIn(keep_check, dockerfile)
        for prune_target in (
            '"$ge_root/files/lib/wine/dxvk"',
            '"$ge_root/files/lib/wine/vkd3d-proton"',
            '"$ge_root/files/lib/wine/nvapi"',
            '"$ge_root/protonfixes"',
        ):
            self.assertIn(prune_target, dockerfile)
        self.assertNotIn("files/share/wine/mono", dockerfile)
        self.assertNotIn("files/lib/wine/x86_64-windows", dockerfile.split("rm -rf", 1)[1].split(";", 1)[0])

    def test_sparse_multi_arch_index_prunes_missing_platforms_and_attestations(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            tar_path = root / "sparse-u24.tar"
            layer = b"amd64-layer-bytes" * 300
            cfg_bytes = json.dumps({"architecture": "amd64", "os": "linux"}).encode("utf-8")
            cfg_dig = _sha256_digest(cfg_bytes)
            layer_dig = _sha256_digest(layer)
            amd64_manifest = json.dumps(
                {
                    "schemaVersion": 2,
                    "mediaType": oci_push.OCI_IMAGE_MANIFEST_MEDIA_TYPE,
                    "config": {"mediaType": "application/vnd.oci.image.config.v1+json", "digest": cfg_dig, "size": len(cfg_bytes)},
                    "layers": [{"mediaType": "application/vnd.oci.image.layer.v1.tar+gzip", "digest": layer_dig, "size": len(layer)}],
                }
            ).encode("utf-8")
            amd64_dig = _sha256_digest(amd64_manifest)

            att_payload = b'{"_type":"https://in-toto.io/Statement/v1"}'
            att_payload_dig = _sha256_digest(att_payload)
            amd64_att = json.dumps(
                {
                    "schemaVersion": 2,
                    "mediaType": oci_push.OCI_IMAGE_MANIFEST_MEDIA_TYPE,
                    "config": {"mediaType": oci_push.EMPTY_JSON_MEDIA_TYPE, "digest": oci_push.EMPTY_JSON_DIGEST, "size": 2},
                    "layers": [{"mediaType": "application/vnd.in-toto+json", "digest": att_payload_dig, "size": len(att_payload)}],
                }
            ).encode("utf-8")
            amd64_att_dig = _sha256_digest(amd64_att)

            missing_arm64_dig = "sha256:" + ("1" * 64)
            missing_arm64_att_dig = "sha256:" + ("2" * 64)
            sparse_index = {
                "schemaVersion": 2,
                "mediaType": oci_push.OCI_IMAGE_INDEX_MEDIA_TYPE,
                "manifests": [
                    {
                        "mediaType": oci_push.OCI_IMAGE_MANIFEST_MEDIA_TYPE,
                        "digest": amd64_dig,
                        "size": len(amd64_manifest),
                        "platform": {"architecture": "amd64", "os": "linux"},
                    },
                    {
                        "mediaType": oci_push.OCI_IMAGE_MANIFEST_MEDIA_TYPE,
                        "digest": amd64_att_dig,
                        "size": len(amd64_att),
                        "annotations": {
                            "vnd.docker.reference.digest": amd64_dig,
                            "vnd.docker.reference.type": "attestation-manifest",
                        },
                        "platform": {"architecture": "unknown", "os": "unknown"},
                    },
                    {
                        "mediaType": oci_push.OCI_IMAGE_MANIFEST_MEDIA_TYPE,
                        "digest": missing_arm64_dig,
                        "size": 424,
                        "platform": {"architecture": "arm64", "os": "linux"},
                    },
                    {
                        "mediaType": oci_push.OCI_IMAGE_MANIFEST_MEDIA_TYPE,
                        "digest": missing_arm64_att_dig,
                        "size": 500,
                        "annotations": {
                            "vnd.docker.reference.digest": missing_arm64_dig,
                            "vnd.docker.reference.type": "attestation-manifest",
                        },
                        "platform": {"architecture": "unknown", "os": "unknown"},
                    },
                ],
            }
            sparse_bytes = json.dumps(sparse_index).encode("utf-8")
            sparse_dig = _sha256_digest(sparse_bytes)
            top_index = {
                "schemaVersion": 2,
                "mediaType": oci_push.OCI_IMAGE_INDEX_MEDIA_TYPE,
                "manifests": [
                    {
                        "mediaType": oci_push.OCI_IMAGE_INDEX_MEDIA_TYPE,
                        "digest": sparse_dig,
                        "size": len(sparse_bytes),
                        "annotations": {"io.containerd.image.name": "ubuntu:24.04", "org.opencontainers.image.ref.name": "24.04"},
                    }
                ],
            }
            with tarfile.open(tar_path, "w") as tf:
                _add_tar_bytes(tf, "oci-layout", b'{"imageLayoutVersion":"1.0.0"}')
                _add_tar_bytes(tf, "index.json", json.dumps(top_index).encode("utf-8"))
                for dig, raw in (
                    (cfg_dig, cfg_bytes),
                    (layer_dig, layer),
                    (amd64_dig, amd64_manifest),
                    (att_payload_dig, att_payload),
                    (amd64_att_dig, amd64_att),
                    (sparse_dig, sparse_bytes),
                ):
                    _add_tar_bytes(tf, f"blobs/sha256/{dig.split(':', 1)[1]}", raw)

            state = MockRegistryState(auth_mode="bearer")
            with MockRegistryServer(state) as srv:
                tgt = oci_push.parse_target_ref("kiln/server:sparse", registry_override=srv.base_url)
                oci_push.push_image(
                    [tgt],
                    oci_tar=tar_path,
                    source_image="ubuntu:24.04",
                    username=state.expected_user,
                    password=state.expected_password,
                    chunk_size=2048,
                    retry_delay=0.01,
                    quiet=True,
                )
            mt, pushed_root = state.manifests[("kiln/server", "sparse")]
            self.assertEqual(mt, oci_push.OCI_IMAGE_INDEX_MEDIA_TYPE)
            pushed_doc = json.loads(pushed_root.decode("utf-8"))
            self.assertEqual([m["digest"] for m in pushed_doc["manifests"]], [amd64_dig, amd64_att_dig])

    def test_multi_entry_index_prefers_exact_repo_over_shared_tag_and_untagged_index(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            # 1. Multi-entry index.json with other/repo:latest BEFORE kiln/server:latest
            entries = [
                {"digest": "sha256:" + ("a" * 64), "annotations": {"io.containerd.image.name": "docker.io/other/repo:latest"}},
                {"digest": "sha256:" + ("b" * 64), "annotations": {"io.containerd.image.name": "registry.frostdev.io/kiln/server:latest"}},
            ]
            selected = oci_push._select_oci_index_entry(entries, "registry.frostdev.io/kiln/server:latest")
            self.assertIsNotNone(selected)
            assert selected is not None
            self.assertEqual(selected["digest"], "sha256:" + ("b" * 64))

            # 2. Untagged multi-entry OCI layout treats index.json itself as root index
            layout_dir = root / "untagged-oci"
            (layout_dir / "blobs" / "sha256").mkdir(parents=True)
            cfg = b'{"architecture":"amd64","os":"linux"}'
            cfg_dig = _sha256_digest(cfg)
            m1 = json.dumps(
                {
                    "schemaVersion": 2,
                    "mediaType": oci_push.OCI_IMAGE_MANIFEST_MEDIA_TYPE,
                    "config": {"mediaType": "application/vnd.oci.image.config.v1+json", "digest": cfg_dig, "size": len(cfg)},
                    "layers": [],
                }
            ).encode("utf-8")
            m1_dig = _sha256_digest(m1)
            for dig, raw in ((cfg_dig, cfg), (m1_dig, m1)):
                (layout_dir / "blobs" / "sha256" / dig.split(":", 1)[1]).write_bytes(raw)
            (layout_dir / "oci-layout").write_text('{"imageLayoutVersion":"1.0.0"}', encoding="utf-8")
            (layout_dir / "index.json").write_text(
                json.dumps(
                    {
                        "schemaVersion": 2,
                        "mediaType": oci_push.OCI_IMAGE_INDEX_MEDIA_TYPE,
                        "manifests": [
                            {"mediaType": oci_push.OCI_IMAGE_MANIFEST_MEDIA_TYPE, "digest": m1_dig, "size": len(m1)},
                            {"mediaType": oci_push.OCI_IMAGE_MANIFEST_MEDIA_TYPE, "digest": m1_dig, "size": len(m1)},
                        ],
                    }
                ),
                encoding="utf-8",
            )
            plan = oci_push.build_upload_plan(layout_dir, root / "work", "registry.frostdev.io/kiln/server:latest")
            self.assertEqual(plan.root_media_type, oci_push.OCI_IMAGE_INDEX_MEDIA_TYPE)
            self.assertEqual(len(plan.manifests), 2)

    def test_security_rejects_https_to_http_auth_downgrade_and_cross_origin_location(self) -> None:
        client = oci_push.RegistryClient(
            "https://registry.frostdev.io", "kiln/server", "ci", "top-secret"
        )
        with self.assertRaises(oci_push.OciPushError):
            client._exchange_auth('Bearer realm="http://registry.frostdev.io/_registry/token",service="registry.frostdev.io"')
        with self.assertRaises(oci_push.OciPushError):
            client._resolve_upload_url("https://registry.frostdev.io/v2/kiln/server/blobs/uploads/", "https://evil.example/steal")
        with self.assertRaises(oci_push.OciPushError):
            client._resolve_upload_url("https://registry.frostdev.io/v2/kiln/server/blobs/uploads/", "http://registry.frostdev.io/v2/x")

    def test_put_finalize_recovers_if_blob_already_committed_on_404(self) -> None:
        client = oci_push.RegistryClient(
            "https://registry.frostdev.io", "kiln/server", "ci", "tok", chunk_size=4096, retries=0, quiet=True
        )
        blob_bytes = b"A" * 4096
        dig = _sha256_digest(blob_bytes)
        blob = oci_push.BlobItem(digest=dig, size=len(blob_bytes), path=None, inline_bytes=blob_bytes, media_type="application/octet-stream")

        def fake_request(method: str, url: str, **_kw: object) -> tuple[int, dict[str, str], bytes]:
            if method == "POST":
                return 202, {"Location": "/v2/kiln/server/blobs/uploads/1234"}, b""
            if method == "PUT":
                raise oci_push.OciPushError("PUT returned unexpected HTTP 404: BLOB_UPLOAD_UNKNOWN")
            if method == "HEAD":
                return 200, {"Docker-Content-Digest": dig}, b""
            raise AssertionError(f"unexpected method {method}")

        client._request = fake_request  # type: ignore[method-assign]
        client._raw_http = lambda *_a, **_kw: (202, {}, b"")  # type: ignore[method-assign]
        client._upload_blob_chunked(blob)
        self.assertIn(dig, client._checked_blobs)

    def test_push_sh_safe_env_parser_does_not_execute_shell_syntax(self) -> None:
        push_sh = Path(__file__).resolve().parent.parent / "push.sh"
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            pwn_marker = root / "pwned"
            env_file = root / "registry.env"
            token_val = f"literal$(touch {pwn_marker})token"
            env_file.write_text(
                "\n".join(
                    [
                        "# comment line",
                        "export REGISTRY_HOST=registry.frostdev.io",
                        "REGISTRY_REPO=kiln/server",
                        'REGISTRY_PUSH_USER="ci-user"',
                        f"REGISTRY_PUSH_TOKEN='{token_val}'",
                        f"EVIL=$(touch {pwn_marker})",
                    ]
                )
                + "\n",
                encoding="utf-8",
            )
            dry = subprocess.run(
                ["bash", str(push_sh), "--version", "0.2.0-dev.32.34", "--dry-run"],
                env={
                    "PATH": os.environ["PATH"],
                    "HOME": str(root),
                    "TMPDIR": str(root),
                    "KILN_REGISTRY_ENV": str(env_file),
                },
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(dry.returncode, 0, dry.stderr)
            self.assertFalse(pwn_marker.exists(), "push.sh must never execute shell syntax in registry.env")
            self.assertIn("--user ci-user", dry.stdout)
            self.assertIn("--password-env REGISTRY_PUSH_TOKEN", dry.stdout)
            self.assertNotIn(token_val, dry.stdout + dry.stderr)


if __name__ == "__main__":
    unittest.main()
