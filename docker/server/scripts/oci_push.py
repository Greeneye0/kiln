#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Chunked OCI/Docker image pusher using Python standard library only.

Exports a local Docker image via `docker save` (or reads an OCI/Docker tar or
directory) and pushes blobs to an OCI Distribution v2 registry using bounded
chunked PATCH requests (16 MiB default) so multi-hundred-MB layers succeed
behind strict single-request size limits (such as Cloudflare Workers Pro's
100 MB request cap).

Supports:
- OCI Image Layout (`index.json` + `blobs/sha256/...`, including Docker 29
  nested indexes and attestation manifests)
- Legacy Docker `save` archives (`manifest.json` + layer tarballs, gzipping
  uncompressed layer tars cleanly when required)
- `GET /v2/` WWW-Authenticate Bearer token exchange and Basic auth fallback
- `HEAD` blob existence skip, chunked `POST`/`PATCH`/`PUT`, and monolithic
  `POST ?digest=...` for small blobs
"""

from __future__ import annotations

import argparse
import base64
import gzip
import hashlib
import http.client
import json
import os
import re
import shutil
import ssl
import subprocess
import sys
import tarfile
import tempfile
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
from dataclasses import dataclass
from pathlib import Path
from typing import Any, BinaryIO, TextIO

DEFAULT_CHUNK_SIZE = 16 * 1024 * 1024
DEFAULT_MONOLITHIC_MAX_BYTES = 1024 * 1024
DEFAULT_TIMEOUT = 120.0
DEFAULT_RETRIES = 4
DEFAULT_RETRY_DELAY = 1.0
COPY_BUF_BYTES = 1024 * 1024

DOCKER_V2_MANIFEST_MEDIA_TYPE = "application/vnd.docker.distribution.manifest.v2+json"
DOCKER_V2_CONFIG_MEDIA_TYPE = "application/vnd.docker.container.image.v1+json"
DOCKER_V2_LAYER_GZIP_MEDIA_TYPE = "application/vnd.docker.image.rootfs.diff.tar.gzip"
DOCKER_V2_MANIFEST_LIST_MEDIA_TYPE = "application/vnd.docker.distribution.manifest.list.v2+json"
OCI_IMAGE_MANIFEST_MEDIA_TYPE = "application/vnd.oci.image.manifest.v1+json"
OCI_IMAGE_INDEX_MEDIA_TYPE = "application/vnd.oci.image.index.v1+json"
EMPTY_JSON_MEDIA_TYPE = "application/vnd.oci.empty.v1+json"
EMPTY_JSON_DIGEST = "sha256:44136fa355b3678a1146ad16f7e8649e94fb4fc21fe77e8310c060f61caaff8a"

IMAGE_MANIFEST_TYPES = {
    DOCKER_V2_MANIFEST_MEDIA_TYPE,
    OCI_IMAGE_MANIFEST_MEDIA_TYPE,
}
INDEX_MANIFEST_TYPES = {
    DOCKER_V2_MANIFEST_LIST_MEDIA_TYPE,
    OCI_IMAGE_INDEX_MEDIA_TYPE,
}

DIGEST_RE = re.compile(r"^sha256:([0-9a-f]{64})$")
AUTH_PARAM_RE = re.compile(r'([A-Za-z0-9_-]+)=("([^"\\]*(?:\\.[^"\\]*)*)"|([^,\s]+))')
RETRYABLE_HTTP_CODES = {408, 429, 500, 502, 503, 504}


class OciPushError(RuntimeError):
    """Raised when archive parsing, auth, or registry upload fails."""


@dataclass(frozen=True)
class TargetRef:
    base_url: str
    repo: str
    reference: str
    raw: str


@dataclass(frozen=True)
class BlobItem:
    digest: str
    size: int
    path: Path | None
    inline_bytes: bytes | None
    media_type: str


@dataclass(frozen=True)
class ManifestItem:
    digest: str
    media_type: str
    raw_bytes: bytes
    is_root: bool


@dataclass(frozen=True)
class UploadPlan:
    format_name: str
    blobs: list[BlobItem]
    manifests: list[ManifestItem]
    root_digest: str
    root_media_type: str


def format_bytes(num_bytes: int) -> str:
    value = float(num_bytes)
    for unit in ("B", "KiB", "MiB", "GiB"):
        if value < 1024.0 or unit == "GiB":
            return f"{int(value)} B" if unit == "B" else f"{value:.2f} {unit}"
        value /= 1024.0
    return f"{num_bytes} B"


def parse_byte_size(raw: str) -> int:
    text = raw.strip()
    m = re.fullmatch(r"(\d+)\s*([KMG]?i?B?)?", text, re.IGNORECASE)
    if not m:
        raise ValueError(f"invalid byte size: {raw!r}")
    base = int(m.group(1))
    suffix = (m.group(2) or "").lower()
    multipliers = {
        "": 1,
        "b": 1,
        "k": 1024,
        "kb": 1000,
        "kib": 1024,
        "m": 1024 * 1024,
        "mb": 1000 * 1000,
        "mib": 1024 * 1024,
        "g": 1024 * 1024 * 1024,
        "gb": 1000 * 1000 * 1000,
        "gib": 1024 * 1024 * 1024,
    }
    if suffix not in multipliers:
        raise ValueError(f"unsupported byte size suffix: {raw!r}")
    value = base * multipliers[suffix]
    if value <= 0:
        raise ValueError(f"byte size must be positive: {raw!r}")
    return value


def sha256_bytes(data: bytes) -> str:
    return f"sha256:{hashlib.sha256(data).hexdigest()}"


def sha256_file(path: Path) -> tuple[str, int]:
    digest = hashlib.sha256()
    total = 0
    with path.open("rb") as fh:
        while True:
            chunk = fh.read(COPY_BUF_BYTES)
            if not chunk:
                break
            digest.update(chunk)
            total += len(chunk)
    return f"sha256:{digest.hexdigest()}", total


def parse_digest(digest: str) -> tuple[str, str]:
    m = DIGEST_RE.fullmatch(digest.strip())
    if not m:
        raise OciPushError(f"unsupported or invalid digest: {digest!r}")
    return "sha256", m.group(1)


def parse_target_ref(
    raw_ref: str,
    registry_override: str | None = None,
    insecure: bool = False,
) -> TargetRef:
    cleaned = raw_ref.strip()
    if not cleaned:
        raise OciPushError("target reference cannot be empty")

    explicit_scheme: str | None = None
    if cleaned.startswith("https://"):
        explicit_scheme = "https"
        cleaned = cleaned[len("https://") :]
    elif cleaned.startswith("http://"):
        explicit_scheme = "http"
        cleaned = cleaned[len("http://") :]

    digest_part: str | None = None
    if "@" in cleaned:
        cleaned, digest_part = cleaned.split("@", 1)
        parse_digest(digest_part)

    last_slash = cleaned.rfind("/")
    last_colon = cleaned.rfind(":")
    tag: str | None = None
    if last_colon > last_slash:
        name_part = cleaned[:last_colon]
        tag = cleaned[last_colon + 1 :]
        if not tag:
            raise OciPushError(f"empty tag in target reference: {raw_ref!r}")
    else:
        name_part = cleaned

    reference = digest_part if digest_part is not None else (tag or "latest")

    host: str | None = None
    if "/" in name_part:
        first, rest = name_part.split("/", 1)
        if "." in first or ":" in first or first == "localhost":
            host = first
            repo = rest
        else:
            repo = name_part
    else:
        repo = name_part

    repo = repo.strip("/")
    if not repo or "//" in repo or ".." in repo.split("/"):
        raise OciPushError(f"invalid repository name in target reference: {raw_ref!r}")

    if registry_override:
        base_url = registry_override.strip().rstrip("/")
        if "://" not in base_url:
            scheme = "http" if insecure else "https"
            base_url = f"{scheme}://{base_url}"
    elif host:
        scheme = explicit_scheme or ("http" if insecure else "https")
        base_url = f"{scheme}://{host}"
    else:
        scheme = explicit_scheme or ("http" if insecure else "https")
        base_url = f"{scheme}://registry.frostdev.io"

    return TargetRef(base_url=base_url, repo=repo, reference=reference, raw=raw_ref)


def _safe_rel_path(root: Path, rel: str) -> Path:
    rel_clean = rel.lstrip("/") if rel.startswith("./") else rel
    rel_path = Path(rel_clean)
    if rel_path.is_absolute() or ".." in rel_path.parts:
        raise OciPushError(f"unsafe relative path in archive: {rel!r}")
    resolved_root = root.resolve()
    candidate = (resolved_root / rel_path).resolve()
    if candidate != resolved_root and not candidate.is_relative_to(resolved_root):
        raise OciPushError(f"path escapes archive root: {rel!r}")
    return candidate


def extract_tar_safely(tar_obj: tarfile.TarFile, dest_dir: Path) -> None:
    resolved_root = dest_dir.resolve()
    deferred_links: list[tarfile.TarInfo] = []

    for member in tar_obj:
        rel_name = member.name
        if rel_name in ("", ".", "./"):
            continue
        rel_path = Path(rel_name)
        if rel_path.is_absolute() or ".." in rel_path.parts:
            raise OciPushError(f"unsafe path in tar archive: {member.name!r}")
        target = (resolved_root / rel_path).resolve()
        if target != resolved_root and not target.is_relative_to(resolved_root):
            raise OciPushError(f"tar entry escapes extraction directory: {member.name!r}")

        if member.isdir():
            target.mkdir(parents=True, exist_ok=True)
        elif member.isreg():
            target.parent.mkdir(parents=True, exist_ok=True)
            src = tar_obj.extractfile(member)
            if src is None:
                continue
            with src, target.open("wb") as out:
                shutil.copyfileobj(src, out, length=COPY_BUF_BYTES)
        elif member.islnk() or member.issym():
            deferred_links.append(member)

    for member in deferred_links:
        target = (resolved_root / Path(member.name)).resolve()
        if member.islnk():
            link_path = Path(member.linkname)
            if link_path.is_absolute() or ".." in link_path.parts:
                raise OciPushError(f"unsafe hardlink in tar archive: {member.linkname!r}")
            src_target = (resolved_root / link_path).resolve()
        else:
            link_path = Path(member.linkname)
            if link_path.is_absolute():
                raise OciPushError(f"unsafe absolute symlink in tar archive: {member.linkname!r}")
            src_target = (target.parent / link_path).resolve()

        if not src_target.is_relative_to(resolved_root):
            raise OciPushError(f"tar link escapes extraction directory: {member.linkname!r}")
        if src_target.is_file():
            target.parent.mkdir(parents=True, exist_ok=True)
            if target.exists():
                target.unlink()
            try:
                os.link(src_target, target)
            except OSError:
                shutil.copyfile(src_target, target)


def export_docker_image_to_dir(source_image: str, dest_dir: Path) -> None:
    proc = subprocess.Popen(
        ["docker", "save", source_image],
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
    )
    assert proc.stdout is not None and proc.stderr is not None
    stderr_chunks: list[bytes] = []

    def _drain_stderr() -> None:
        while True:
            chunk = proc.stderr.read(65536)
            if not chunk:
                break
            stderr_chunks.append(chunk)

    t = threading.Thread(target=_drain_stderr, daemon=True)
    t.start()
    try:
        with tarfile.open(fileobj=proc.stdout, mode="r|*") as tar_obj:
            extract_tar_safely(tar_obj, dest_dir)
    except tarfile.TarError as exc:
        proc.kill()
        proc.wait()
        t.join(timeout=2)
        err_text = b"".join(stderr_chunks).decode("utf-8", errors="replace").strip()
        detail = f": {err_text}" if err_text else ""
        raise OciPushError(f"failed to read `docker save {source_image}` stream ({exc}){detail}") from exc
    finally:
        proc.stdout.close()

    rc = proc.wait()
    t.join(timeout=2)
    if rc != 0:
        err_text = b"".join(stderr_chunks).decode("utf-8", errors="replace").strip()
        raise OciPushError(f"`docker save {source_image}` failed (exit {rc}): {err_text}")


def _ref_split_candidates(ref: str) -> tuple[set[str], str | None]:
    clean = ref.strip()
    full = {clean}
    if "/" not in clean:
        full.add(f"docker.io/library/{clean}")
        full.add(f"library/{clean}")
    elif clean.count("/") == 1 and "." not in clean.split("/", 1)[0]:
        full.add(f"docker.io/{clean}")
    for prefix in ("docker.io/library/", "docker.io/"):
        if clean.startswith(prefix):
            full.add(clean[len(prefix) :])
    tag_only: str | None = None
    last_colon = clean.rfind(":")
    last_slash = clean.rfind("/")
    if last_colon > last_slash:
        tag_only = clean[last_colon + 1 :]
    return full, tag_only


def _ref_candidates(ref: str) -> set[str]:
    full, tag_only = _ref_split_candidates(ref)
    if tag_only:
        full.add(tag_only)
    return full


def _select_oci_index_entry(entries: list[dict[str, Any]], source_ref: str | None) -> dict[str, Any] | None:
    if not entries:
        raise OciPushError("OCI index.json contains no manifests")
    if len(entries) == 1 or not source_ref:
        return entries[0]

    wanted_full, wanted_tag = _ref_split_candidates(source_ref)
    available: list[str] = []
    annotated_entries: list[tuple[dict[str, Any], str]] = []
    for entry in entries:
        anns = entry.get("annotations") or {}
        if not isinstance(anns, dict):
            continue
        for key in ("io.containerd.image.name", "org.opencontainers.image.ref.name"):
            val = anns.get(key)
            if isinstance(val, str):
                available.append(val)
                annotated_entries.append((entry, val))
                entry_full, _ = _ref_split_candidates(val)
                if entry_full & wanted_full:
                    return entry

    # Only fall back to bare-tag annotation (no slash or colon, e.g. org.opencontainers.image.ref.name="latest")
    # so another repository's ":latest" never falsely matches.
    if wanted_tag:
        for entry, val in annotated_entries:
            clean_val = val.strip()
            if "/" not in clean_val and ":" not in clean_val and clean_val == wanted_tag:
                return entry

    if not available:
        return None

    raise OciPushError(
        f"could not match source image {source_ref!r} among {len(entries)} entries in index.json"
        + (f" (available: {', '.join(available)})" if available else "")
    )


def _is_foreign_layer(layer: dict[str, Any]) -> bool:
    mt = str(layer.get("mediaType") or "").split(";", 1)[0].strip().lower()
    is_foreign = mt.startswith("application/vnd.oci.image.layer.nondistributable.") or mt.startswith(
        "application/vnd.docker.image.rootfs.foreign."
    )
    urls = layer.get("urls")
    return bool(
        is_foreign
        and isinstance(urls, list)
        and len(urls) > 0
        and all(isinstance(u, str) and u.startswith(("http://", "https://")) for u in urls)
    )


def _parse_oci_layout(archive_dir: Path, source_ref: str | None) -> UploadPlan:
    index_path = archive_dir / "index.json"
    try:
        index_raw_bytes = index_path.read_bytes()
        index_doc = json.loads(index_raw_bytes.decode("utf-8"))
    except (OSError, UnicodeDecodeError, json.JSONDecodeError) as exc:
        raise OciPushError(f"failed to parse OCI index.json: {exc}") from exc

    entries = index_doc.get("manifests")
    if not isinstance(entries, list) or not entries:
        raise OciPushError("OCI index.json missing non-empty manifests array")

    root_desc = _select_oci_index_entry(entries, source_ref)

    blobs_seen: dict[str, BlobItem] = {}
    blobs_ordered: list[BlobItem] = []
    manifests_seen: dict[str, tuple[str, str, int]] = {}
    manifests_ordered: list[ManifestItem] = []

    def add_blob(item: BlobItem) -> None:
        if item.digest not in blobs_seen:
            blobs_seen[item.digest] = item
            blobs_ordered.append(item)

    def blob_path_for(digest: str) -> Path:
        algo, hex_val = parse_digest(digest)
        return _safe_rel_path(archive_dir, f"blobs/{algo}/{hex_val}")

    def process_manifest_doc(
        orig_digest: str,
        raw_bytes: bytes,
        doc: dict[str, Any],
        media_type: str,
        is_root: bool,
    ) -> tuple[str, str, int]:
        digest = orig_digest
        if media_type in INDEX_MANIFEST_TYPES:
            children = doc.get("manifests")
            if not isinstance(children, list):
                raise OciPushError(f"index manifest {orig_digest} missing manifests array")

            present_children: list[dict[str, Any]] = []
            missing_paths: list[Path] = []
            present_target_digests: set[str] = set()
            for child in children:
                if not isinstance(child, dict):
                    raise OciPushError(f"invalid child manifest entry in {orig_digest}")
                c_digest = child.get("digest")
                if not isinstance(c_digest, str):
                    raise OciPushError(f"child manifest descriptor missing digest in {orig_digest}")
                c_path = blob_path_for(c_digest)
                if c_path.is_file():
                    present_children.append(child)
                    anns = child.get("annotations")
                    if not (isinstance(anns, dict) and anns.get("vnd.docker.reference.type") == "attestation-manifest"):
                        present_target_digests.add(c_digest)
                else:
                    missing_paths.append(c_path)

            if missing_paths:
                kept_children: list[dict[str, Any]] = []
                for child in present_children:
                    anns = child.get("annotations")
                    if (
                        isinstance(anns, dict)
                        and anns.get("vnd.docker.reference.type") == "attestation-manifest"
                        and isinstance(anns.get("vnd.docker.reference.digest"), str)
                        and anns["vnd.docker.reference.digest"] not in present_target_digests
                    ):
                        continue
                    kept_children.append(child)
                if not kept_children or not present_target_digests:
                    raise OciPushError(f"referenced manifest blob not found in archive: {missing_paths[0]}")
            else:
                kept_children = present_children

            updated_children: list[dict[str, Any]] = []
            rewritten = bool(missing_paths)
            for child in kept_children:
                c_digest_orig = str(child["digest"])
                c_digest, _, c_size = visit_manifest(child, is_root=False)
                if c_digest != c_digest_orig or child.get("size") != c_size:
                    rewritten = True
                    child_copy = dict(child)
                    child_copy["digest"] = c_digest
                    child_copy["size"] = c_size
                    updated_children.append(child_copy)
                else:
                    updated_children.append(child)

            if rewritten:
                doc_copy = dict(doc)
                doc_copy["manifests"] = updated_children
                raw_bytes = json.dumps(doc_copy, separators=(",", ":")).encode("utf-8")
                digest = sha256_bytes(raw_bytes)
        elif media_type in IMAGE_MANIFEST_TYPES:
            cfg = doc.get("config")
            if not isinstance(cfg, dict) or not isinstance(cfg.get("digest"), str):
                raise OciPushError(f"image manifest {orig_digest} missing config descriptor")
            cfg_digest = cfg["digest"]
            cfg_mt = str(cfg.get("mediaType") or "")
            cfg_path = blob_path_for(cfg_digest)
            if cfg_path.is_file():
                add_blob(
                    BlobItem(
                        digest=cfg_digest,
                        size=cfg_path.stat().st_size,
                        path=cfg_path,
                        inline_bytes=None,
                        media_type=cfg_mt,
                    )
                )
            elif cfg_mt == EMPTY_JSON_MEDIA_TYPE and cfg_digest == EMPTY_JSON_DIGEST:
                add_blob(
                    BlobItem(
                        digest=cfg_digest,
                        size=2,
                        path=None,
                        inline_bytes=b"{}",
                        media_type=cfg_mt,
                    )
                )
            else:
                raise OciPushError(f"config blob {cfg_digest} missing from archive: {cfg_path}")

            layers = doc.get("layers")
            if not isinstance(layers, list):
                raise OciPushError(f"image manifest {orig_digest} missing layers array")
            for layer in layers:
                if not isinstance(layer, dict) or not isinstance(layer.get("digest"), str):
                    raise OciPushError(f"invalid layer descriptor in manifest {orig_digest}")
                layer_digest = layer["digest"]
                layer_mt = str(layer.get("mediaType") or "")
                layer_path = blob_path_for(layer_digest)
                if not layer_path.is_file():
                    if _is_foreign_layer(layer):
                        continue
                    raise OciPushError(f"layer blob {layer_digest} missing from archive: {layer_path}")
                add_blob(
                    BlobItem(
                        digest=layer_digest,
                        size=layer_path.stat().st_size,
                        path=layer_path,
                        inline_bytes=None,
                        media_type=layer_mt,
                    )
                )
        else:
            raise OciPushError(f"unsupported manifest mediaType {media_type!r} in {orig_digest}")

        manifests_seen[orig_digest] = (digest, media_type, len(raw_bytes))
        manifests_seen[digest] = (digest, media_type, len(raw_bytes))
        manifests_ordered.append(
            ManifestItem(
                digest=digest,
                media_type=media_type,
                raw_bytes=raw_bytes,
                is_root=is_root,
            )
        )
        return digest, media_type, len(raw_bytes)

    def visit_manifest(desc: dict[str, Any], is_root: bool) -> tuple[str, str, int]:
        digest = desc.get("digest")
        if not isinstance(digest, str):
            raise OciPushError("manifest descriptor missing digest")
        parse_digest(digest)
        if digest in manifests_seen:
            return manifests_seen[digest]

        m_path = blob_path_for(digest)
        if not m_path.is_file():
            raise OciPushError(f"referenced manifest blob not found in archive: {m_path}")

        raw_bytes = m_path.read_bytes()
        actual_digest = sha256_bytes(raw_bytes)
        if actual_digest != digest:
            raise OciPushError(f"manifest digest mismatch for {m_path}: expected {digest}, got {actual_digest}")

        try:
            doc = json.loads(raw_bytes.decode("utf-8"))
        except (UnicodeDecodeError, json.JSONDecodeError) as exc:
            raise OciPushError(f"invalid manifest JSON in {digest}: {exc}") from exc

        if not isinstance(doc, dict):
            raise OciPushError(f"manifest {digest} must be a JSON object")

        body_mt = doc.get("mediaType")
        desc_mt = desc.get("mediaType")
        if isinstance(body_mt, str) and body_mt:
            media_type = body_mt.split(";", 1)[0].strip()
        elif isinstance(desc_mt, str) and desc_mt:
            media_type = desc_mt.split(";", 1)[0].strip()
        elif "manifests" in doc:
            media_type = OCI_IMAGE_INDEX_MEDIA_TYPE
        else:
            media_type = OCI_IMAGE_MANIFEST_MEDIA_TYPE

        return process_manifest_doc(digest, raw_bytes, doc, media_type, is_root)

    if root_desc is not None:
        root_digest, root_media_type, _ = visit_manifest(root_desc, is_root=True)
    else:
        index_mt = str(index_doc.get("mediaType") or OCI_IMAGE_INDEX_MEDIA_TYPE).split(";", 1)[0].strip()
        if index_mt not in INDEX_MANIFEST_TYPES:
            index_mt = OCI_IMAGE_INDEX_MEDIA_TYPE
        if index_doc.get("schemaVersion") != 2 or not index_doc.get("mediaType"):
            normalized_index = dict(index_doc)
            normalized_index["schemaVersion"] = 2
            normalized_index["mediaType"] = index_mt
            index_raw_bytes = json.dumps(normalized_index, separators=(",", ":")).encode("utf-8")
            index_doc = normalized_index
        root_digest, root_media_type, _ = process_manifest_doc(
            sha256_bytes(index_raw_bytes), index_raw_bytes, index_doc, index_mt, is_root=True
        )

    return UploadPlan(
        format_name="oci-layout",
        blobs=blobs_ordered,
        manifests=manifests_ordered,
        root_digest=root_digest,
        root_media_type=root_media_type,
    )


class _HashingFileProxy:
    """File wrapper computing SHA-256 and byte count during streaming gzip write."""

    def __init__(self, target_fh: BinaryIO) -> None:
        self._fh = target_fh
        self._hasher = hashlib.sha256()
        self.bytes_written = 0

    def write(self, data: bytes | bytearray | memoryview) -> int:
        raw = bytes(data) if not isinstance(data, bytes) else data
        self._fh.write(raw)
        self._hasher.update(raw)
        self.bytes_written += len(raw)
        return len(raw)

    def flush(self) -> None:
        self._fh.flush()

    def digest(self) -> str:
        return f"sha256:{self._hasher.hexdigest()}"


def _select_legacy_manifest_entry(entries: list[dict[str, Any]], source_ref: str | None) -> dict[str, Any]:
    if not entries:
        raise OciPushError("legacy manifest.json contains no image entries")
    if len(entries) == 1 or not source_ref:
        return entries[0]

    wanted = _ref_candidates(source_ref)
    for entry in entries:
        repo_tags = entry.get("RepoTags") or []
        if not isinstance(repo_tags, list):
            continue
        for rt in repo_tags:
            if isinstance(rt, str) and (_ref_candidates(rt) & wanted):
                return entry
    raise OciPushError(
        f"could not match source image {source_ref!r} among {len(entries)} entries in manifest.json"
    )


def _parse_legacy_docker_save(archive_dir: Path, work_dir: Path, source_ref: str | None) -> UploadPlan:
    manifest_path = archive_dir / "manifest.json"
    try:
        entries = json.loads(manifest_path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError) as exc:
        raise OciPushError(f"failed to parse legacy manifest.json: {exc}") from exc

    if not isinstance(entries, list) or not entries:
        raise OciPushError("legacy manifest.json must be a non-empty JSON array")

    entry = _select_legacy_manifest_entry(entries, source_ref)
    cfg_rel = entry.get("Config")
    layers_rel = entry.get("Layers")
    if not isinstance(cfg_rel, str) or not isinstance(layers_rel, list):
        raise OciPushError("legacy manifest.json entry missing Config or Layers")

    cfg_path = _safe_rel_path(archive_dir, cfg_rel)
    if not cfg_path.is_file():
        raise OciPushError(f"config file missing from legacy archive: {cfg_path}")
    cfg_bytes = cfg_path.read_bytes()
    cfg_digest = sha256_bytes(cfg_bytes)
    cfg_size = len(cfg_bytes)

    blobs_seen: dict[str, BlobItem] = {}
    blobs_ordered: list[BlobItem] = []

    def add_blob(item: BlobItem) -> None:
        if item.digest not in blobs_seen:
            blobs_seen[item.digest] = item
            blobs_ordered.append(item)

    add_blob(
        BlobItem(
            digest=cfg_digest,
            size=cfg_size,
            path=cfg_path,
            inline_bytes=None,
            media_type=DOCKER_V2_CONFIG_MEDIA_TYPE,
        )
    )

    layer_descriptors: list[dict[str, Any]] = []
    for idx, layer_rel in enumerate(layers_rel):
        if not isinstance(layer_rel, str):
            raise OciPushError("legacy manifest.json Layers contains non-string entry")
        src_layer = _safe_rel_path(archive_dir, layer_rel)
        if not src_layer.is_file():
            raise OciPushError(f"layer file missing from legacy archive: {src_layer}")

        with src_layer.open("rb") as fh:
            magic = fh.read(2)

        if magic == b"\x1f\x8b":
            layer_digest, layer_size = sha256_file(src_layer)
            blob_path = src_layer
        else:
            gz_path = work_dir / f"legacy-layer-{idx}.tar.gz"
            with src_layer.open("rb") as src_fh, gz_path.open("wb") as raw_out:
                proxy = _HashingFileProxy(raw_out)
                with gzip.GzipFile(filename="", mode="wb", fileobj=proxy, mtime=0) as gz_fh:
                    shutil.copyfileobj(src_fh, gz_fh, length=COPY_BUF_BYTES)
                proxy.flush()
                layer_digest = proxy.digest()
                layer_size = proxy.bytes_written
            blob_path = gz_path

        add_blob(
            BlobItem(
                digest=layer_digest,
                size=layer_size,
                path=blob_path,
                inline_bytes=None,
                media_type=DOCKER_V2_LAYER_GZIP_MEDIA_TYPE,
            )
        )
        layer_descriptors.append(
            {
                "mediaType": DOCKER_V2_LAYER_GZIP_MEDIA_TYPE,
                "size": layer_size,
                "digest": layer_digest,
            }
        )

    manifest_doc = {
        "schemaVersion": 2,
        "mediaType": DOCKER_V2_MANIFEST_MEDIA_TYPE,
        "config": {
            "mediaType": DOCKER_V2_CONFIG_MEDIA_TYPE,
            "size": cfg_size,
            "digest": cfg_digest,
        },
        "layers": layer_descriptors,
    }
    manifest_bytes = json.dumps(manifest_doc, indent=2).encode("utf-8")
    manifest_digest = sha256_bytes(manifest_bytes)
    manifest_item = ManifestItem(
        digest=manifest_digest,
        media_type=DOCKER_V2_MANIFEST_MEDIA_TYPE,
        raw_bytes=manifest_bytes,
        is_root=True,
    )
    return UploadPlan(
        format_name="docker-legacy",
        blobs=blobs_ordered,
        manifests=[manifest_item],
        root_digest=manifest_digest,
        root_media_type=DOCKER_V2_MANIFEST_MEDIA_TYPE,
    )


def build_upload_plan(archive_dir: Path, work_dir: Path, source_ref: str | None) -> UploadPlan:
    if (archive_dir / "index.json").is_file():
        return _parse_oci_layout(archive_dir, source_ref)
    if (archive_dir / "manifest.json").is_file():
        return _parse_legacy_docker_save(archive_dir, work_dir, source_ref)
    raise OciPushError(
        f"archive directory {archive_dir} has neither index.json (OCI layout) nor manifest.json (Docker save)"
    )


def parse_www_authenticate(header: str) -> tuple[str, dict[str, str]]:
    text = header.strip()
    if not text:
        return "", {}
    parts = text.split(None, 1)
    scheme = parts[0].lower()
    params: dict[str, str] = {}
    if len(parts) > 1:
        for match in AUTH_PARAM_RE.finditer(parts[1]):
            key = match.group(1).lower()
            val = match.group(3) if match.group(3) is not None else (match.group(4) or "")
            val = val.replace('\\"', '"').replace("\\\\", "\\")
            params[key] = val
    return scheme, params


def _append_query_param(url: str, key: str, value: str) -> str:
    split = urllib.parse.urlsplit(url)
    query_pairs = urllib.parse.parse_qsl(split.query, keep_blank_values=True)
    filtered = [(k, v) for k, v in query_pairs if k != key]
    filtered.append((key, value))
    new_query = urllib.parse.urlencode(filtered)
    return urllib.parse.urlunsplit((split.scheme, split.netloc, split.path, new_query, split.fragment))


def _parse_server_range_end(range_header: str | None) -> int | None:
    if not range_header:
        return None
    m = re.fullmatch(r"(?:bytes[=\s]+)?0-(\d+)", range_header.strip(), re.IGNORECASE)
    if not m:
        return None
    return int(m.group(1))


class _NoRedirectHandler(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req: urllib.request.Request, fp: Any, code: int, msg: str, headers: Any, newurl: str) -> None:
        return None


class RegistryClient:
    """Minimal OCI Distribution v2 HTTP client using stdlib urllib only."""

    def __init__(
        self,
        base_url: str,
        repo: str,
        username: str | None,
        password: str | None,
        *,
        chunk_size: int = DEFAULT_CHUNK_SIZE,
        monolithic_max_bytes: int = DEFAULT_MONOLITHIC_MAX_BYTES,
        timeout: float = DEFAULT_TIMEOUT,
        retries: int = DEFAULT_RETRIES,
        retry_delay: float = DEFAULT_RETRY_DELAY,
        log_out: TextIO = sys.stderr,
        quiet: bool = False,
    ) -> None:
        self.base_url = base_url.rstrip("/")
        self.repo = repo
        self.username = username
        self.password = password
        self.chunk_size = chunk_size
        self.monolithic_max_bytes = monolithic_max_bytes
        self.timeout = timeout
        self.retries = retries
        self.retry_delay = retry_delay
        self.log_out = log_out
        self.quiet = quiet
        self._auth_header: str | None = None
        self._checked_blobs: set[str] = set()
        self._uploaded_manifests: set[str] = set()

        handlers: list[urllib.request.BaseHandler] = [_NoRedirectHandler()]
        if self.base_url.startswith("https://"):
            handlers.append(urllib.request.HTTPSHandler(context=ssl.create_default_context()))
        self._opener = urllib.request.build_opener(*handlers)
        self._opener.addheaders = [("User-Agent", "kiln-oci-push/1.0")]

    def _log(self, msg: str) -> None:
        if not self.quiet:
            print(msg, file=self.log_out, flush=True)

    def _basic_auth_header(self) -> str:
        if self.password is None:
            raise OciPushError("registry authentication required, but no password/token was provided")
        user = self.username or ""
        raw = f"{user}:{self.password}".encode("utf-8")
        return "Basic " + base64.b64encode(raw).decode("ascii")

    def _raw_http(
        self,
        method: str,
        url: str,
        headers: dict[str, str] | None = None,
        data: bytes | None = None,
        include_auth: bool = True,
    ) -> tuple[int, dict[str, str], bytes]:
        req_headers = dict(headers or {})
        if include_auth and self._auth_header and "Authorization" not in req_headers:
            req_headers["Authorization"] = self._auth_header
        if data is not None and "Content-Length" not in req_headers:
            req_headers["Content-Length"] = str(len(data))
        elif data is None and method in ("POST", "PUT", "PATCH") and "Content-Length" not in req_headers:
            req_headers["Content-Length"] = "0"

        req = urllib.request.Request(url, data=data, headers=req_headers, method=method)
        try:
            with self._opener.open(req, timeout=self.timeout) as resp:
                body = resp.read()
                resp_headers = {k: v for k, v in resp.headers.items()}
                return resp.status, resp_headers, body
        except urllib.error.HTTPError as exc:
            body = exc.read()
            resp_headers = {k: v for k, v in exc.headers.items()}
            exc.close()
            return exc.code, resp_headers, body

    def _request(
        self,
        method: str,
        url: str,
        headers: dict[str, str] | None = None,
        data: bytes | None = None,
        expected: tuple[int, ...] = (200,),
        allow_404: bool = False,
        auth_retry: bool = True,
    ) -> tuple[int, dict[str, str], bytes]:
        last_err: Exception | None = None
        for attempt in range(self.retries + 1):
            try:
                status, resp_headers, body = self._raw_http(method, url, headers=headers, data=data)
            except (urllib.error.URLError, TimeoutError, http.client.HTTPException, OSError) as exc:
                last_err = exc
                if attempt < self.retries:
                    time.sleep(self.retry_delay * (2**attempt))
                    continue
                raise OciPushError(f"{method} {url} failed after {attempt + 1} attempts: {exc}") from exc

            if status == 401 and auth_retry:
                www_auth = _header_ci(resp_headers, "WWW-Authenticate")
                self._exchange_auth(www_auth)
                return self._request(
                    method,
                    url,
                    headers=headers,
                    data=data,
                    expected=expected,
                    allow_404=allow_404,
                    auth_retry=False,
                )

            if status in RETRYABLE_HTTP_CODES and attempt < self.retries:
                last_err = OciPushError(f"HTTP {status} from {method} {url}")
                time.sleep(self.retry_delay * (2**attempt))
                continue

            if status in expected or (allow_404 and status == 404):
                return status, resp_headers, body

            detail = _summarize_error_body(body)
            raise OciPushError(f"{method} {url} returned unexpected HTTP {status}{detail}")

        raise OciPushError(f"{method} {url} failed: {last_err}")

    def _resolve_upload_url(self, context_url: str, location: str) -> str:
        resolved = urllib.parse.urljoin(context_url, location)
        base_parts = urllib.parse.urlsplit(self.base_url)
        target_parts = urllib.parse.urlsplit(resolved)
        if target_parts.scheme != base_parts.scheme or target_parts.netloc != base_parts.netloc:
            raise OciPushError(
                f"refusing cross-origin or scheme-downgraded upload Location: {resolved!r}"
            )
        return resolved

    def _scope_has_pull_push(self, scope: str) -> bool:
        expected_prefix = f"repository:{self.repo}:"
        for token in scope.split():
            if token.startswith(expected_prefix):
                actions = set(token[len(expected_prefix) :].split(","))
                if "pull" in actions and "push" in actions:
                    return True
        return False

    def _exchange_auth(self, www_authenticate: str | None) -> None:
        if not www_authenticate:
            self._auth_header = self._basic_auth_header()
            return

        scheme, params = parse_www_authenticate(www_authenticate)
        if scheme == "bearer" and "realm" in params:
            token_url = params["realm"]
            realm_scheme = urllib.parse.urlsplit(token_url).scheme.lower()
            if self.base_url.startswith("https://") and realm_scheme != "https":
                raise OciPushError(
                    f"refusing non-HTTPS auth realm {params['realm']!r} for HTTPS registry"
                )
            if "service" in params and params["service"]:
                token_url = _append_query_param(token_url, "service", params["service"])
            scope = params.get("scope") or ""
            if not self._scope_has_pull_push(scope):
                scope = f"repository:{self.repo}:pull,push"
            token_url = _append_query_param(token_url, "scope", scope)

            req_headers = {"Accept": "application/json"}
            if self.password is not None:
                req_headers["Authorization"] = self._basic_auth_header()

            last_err: Exception | None = None
            for attempt in range(self.retries + 1):
                try:
                    status, _, body = self._raw_http(
                        "GET", token_url, headers=req_headers, include_auth=False
                    )
                except (urllib.error.URLError, TimeoutError, http.client.HTTPException, OSError) as exc:
                    last_err = exc
                    if attempt < self.retries:
                        time.sleep(self.retry_delay * (2**attempt))
                        continue
                    raise OciPushError(f"token exchange at {params['realm']} failed: {exc}") from exc

                if status in RETRYABLE_HTTP_CODES and attempt < self.retries:
                    time.sleep(self.retry_delay * (2**attempt))
                    continue

                if status != 200:
                    detail = _summarize_error_body(body)
                    raise OciPushError(
                        f"token exchange at {params['realm']} returned HTTP {status}{detail}"
                    )

                try:
                    payload = json.loads(body.decode("utf-8"))
                except (UnicodeDecodeError, json.JSONDecodeError) as exc:
                    raise OciPushError(f"invalid JSON from token endpoint: {exc}") from exc
                token = payload.get("token") or payload.get("access_token")
                if not isinstance(token, str) or not token:
                    raise OciPushError("token endpoint response did not include token/access_token")
                self._auth_header = f"Bearer {token}"
                return

            raise OciPushError(f"token exchange failed: {last_err}")

        if scheme == "basic":
            self._auth_header = self._basic_auth_header()
            return

        if self.password is not None:
            self._auth_header = self._basic_auth_header()
            return

        raise OciPushError(f"unsupported WWW-Authenticate challenge: {www_authenticate!r}")

    def authenticate(self) -> None:
        ping_url = f"{self.base_url}/v2/"
        for attempt in range(self.retries + 1):
            try:
                status, resp_headers, body = self._raw_http("GET", ping_url, include_auth=False)
            except (urllib.error.URLError, TimeoutError, http.client.HTTPException, OSError) as exc:
                if attempt < self.retries:
                    time.sleep(self.retry_delay * (2**attempt))
                    continue
                raise OciPushError(f"registry ping GET {ping_url} failed: {exc}") from exc

            if status == 200:
                return
            if status == 401:
                self._exchange_auth(_header_ci(resp_headers, "WWW-Authenticate"))
                return
            if status in RETRYABLE_HTTP_CODES and attempt < self.retries:
                time.sleep(self.retry_delay * (2**attempt))
                continue
            detail = _summarize_error_body(body)
            raise OciPushError(f"registry ping GET {ping_url} returned HTTP {status}{detail}")

    def blob_exists(self, digest: str) -> bool:
        if digest in self._checked_blobs:
            return True
        url = f"{self.base_url}/v2/{self.repo}/blobs/{urllib.parse.quote(digest, safe=':')}"
        status, _, _ = self._request("HEAD", url, expected=(200,), allow_404=True)
        if status == 200:
            self._checked_blobs.add(digest)
            return True
        return False

    def _read_blob_slice(self, blob: BlobItem, offset: int, length: int) -> bytes:
        if blob.inline_bytes is not None:
            return blob.inline_bytes[offset : offset + length]
        assert blob.path is not None
        with blob.path.open("rb") as fh:
            fh.seek(offset)
            return fh.read(length)

    def _probe_upload_offset(self, upload_url: str) -> int | None:
        try:
            status, resp_headers, _ = self._request("GET", upload_url, expected=(200, 204))
        except OciPushError:
            return None
        if status not in (200, 204):
            return None
        end = _parse_server_range_end(_header_ci(resp_headers, "Range"))
        if end is None:
            return None
        return end

    def _abort_upload(self, upload_url: str) -> None:
        try:
            self._request("DELETE", upload_url, expected=(200, 202, 204))
        except OciPushError:
            pass

    def _upload_blob_chunked(self, blob: BlobItem) -> None:
        start_url = f"{self.base_url}/v2/{self.repo}/blobs/uploads/"
        session_attempts = max(2, self.retries + 1)
        part = self.chunk_size
        refused = ""

        for session_idx in range(session_attempts):
            _, start_headers, _ = self._request(
                "POST", start_url, data=b"", headers={"Content-Length": "0"}, expected=(202,)
            )
            location = _header_ci(start_headers, "Location")
            if not location:
                raise OciPushError(f"POST {start_url} returned 202 without Location header")
            upload_url = self._resolve_upload_url(start_url, location)

            offset = 0
            chunk_count = max(1, (blob.size + part - 1) // part) if blob.size > 0 else 0
            chunk_idx = 0
            restart_session = False

            while offset < blob.size:
                chunk_idx += 1
                chunk = self._read_blob_slice(blob, offset, part)
                if not chunk:
                    raise OciPushError(f"unexpected EOF reading {blob.digest} at offset {offset}")
                end = offset + len(chunk) - 1
                patch_headers = {
                    "Content-Type": "application/octet-stream",
                    "Content-Length": str(len(chunk)),
                    "Content-Range": f"{offset}-{end}",
                }

                chunk_done = False
                chunk_auth_retried = False
                attempt = 0
                while attempt <= self.retries:
                    try:
                        status, patch_resp_headers, body = self._raw_http(
                            "PATCH", upload_url, headers=patch_headers, data=chunk
                        )
                    except (urllib.error.URLError, TimeoutError, http.client.HTTPException, OSError) as exc:
                        if attempt < self.retries:
                            time.sleep(self.retry_delay * (2**attempt))
                            attempt += 1
                            probed_end = self._probe_upload_offset(upload_url)
                            if probed_end is not None and probed_end == end and end > 0:
                                offset = end + 1
                                chunk_done = True
                                break
                            if probed_end is not None and (
                                (offset == 0 and probed_end == 0) or (offset > 0 and probed_end + 1 == offset)
                            ):
                                continue
                            restart_session = True
                            break
                        raise OciPushError(
                            f"PATCH {upload_url} range {offset}-{end} failed after {attempt + 1} attempts: {exc}"
                        ) from exc

                    if status == 401:
                        if chunk_auth_retried:
                            self._abort_upload(upload_url)
                            raise OciPushError(
                                f"PATCH {upload_url} range {offset}-{end} returned HTTP 401 after token refresh"
                            )
                        chunk_auth_retried = True
                        self._exchange_auth(_header_ci(patch_resp_headers, "WWW-Authenticate"))
                        continue

                    if status in (202, 204):
                        next_loc = _header_ci(patch_resp_headers, "Location")
                        if next_loc:
                            upload_url = self._resolve_upload_url(upload_url, next_loc)
                        self._log(
                            f"  chunk {chunk_idx}/{chunk_count}: {offset}-{end} ({format_bytes(len(chunk))})"
                        )
                        offset = end + 1
                        chunk_done = True
                        break

                    if status == 416:
                        probed_end = self._probe_upload_offset(upload_url)
                        if probed_end is not None and probed_end == end and end > 0:
                            offset = end + 1
                            chunk_done = True
                            break
                        restart_session = True
                        break

                    if status in RETRYABLE_HTTP_CODES and attempt < self.retries:
                        time.sleep(self.retry_delay * (2**attempt))
                        attempt += 1
                        probed_end = self._probe_upload_offset(upload_url)
                        if probed_end is not None and probed_end == end and end > 0:
                            offset = end + 1
                            chunk_done = True
                            break
                        if probed_end is not None and (
                            (offset == 0 and probed_end == 0) or (offset > 0 and probed_end + 1 == offset)
                        ):
                            continue
                        restart_session = True
                        break

                    detail = _summarize_error_body(body)
                    if status == 403 and not _registry_said_it(body):
                        # A filter in front of the registry (Cloudflare) takes the bytes of this part for an attack. The same part is
                        # refused every time; cut in other places, the same blob goes through.
                        refused = f"; HTTP 403 for range {offset}-{end}, not from the registry itself{detail}"
                        part = _smaller_part(part, offset)
                        self._log(f"  range {offset}-{end} was refused in front of the registry: again in parts of {format_bytes(part)}")
                        restart_session = True
                        break

                    self._abort_upload(upload_url)
                    raise OciPushError(
                        f"PATCH {upload_url} range {offset}-{end} returned HTTP {status}{detail}"
                    )

                if restart_session:
                    break
                if not chunk_done:
                    restart_session = True
                    break

            if restart_session:
                self._abort_upload(upload_url)
                if session_idx + 1 < session_attempts:
                    self._log(f"  restarting chunked upload session for {blob.digest[:19]}...")
                    time.sleep(self.retry_delay * (2**session_idx))
                    continue
                raise OciPushError(f"chunked upload of {blob.digest} failed after {session_attempts} sessions{refused}")

            final_url = _append_query_param(upload_url, "digest", blob.digest)
            try:
                self._request(
                    "PUT",
                    final_url,
                    data=b"",
                    headers={"Content-Length": "0"},
                    expected=(201, 202, 204),
                )
            except OciPushError:
                # If a prior PUT finalized and deleted the upload session before a dropped response,
                # a retry gets 404 BLOB_UPLOAD_UNKNOWN even though the blob is already committed.
                if self.blob_exists(blob.digest):
                    return
                raise
            self._checked_blobs.add(blob.digest)
            return

    def upload_blob(self, blob: BlobItem) -> str:
        if self.blob_exists(blob.digest):
            self._log(f"skip blob {blob.digest[:19]}... ({format_bytes(blob.size)}, already present)")
            return "skipped"

        effective_mono = min(self.monolithic_max_bytes, self.chunk_size)
        if blob.size < effective_mono:
            payload = self._read_blob_slice(blob, 0, blob.size)
            mono_url = _append_query_param(
                f"{self.base_url}/v2/{self.repo}/blobs/uploads/",
                "digest",
                blob.digest,
            )
            self._log(f"push blob {blob.digest[:19]}... ({format_bytes(blob.size)}, monolithic)")
            status, resp_headers, _ = self._request(
                "POST",
                mono_url,
                data=payload,
                headers={
                    "Content-Type": "application/octet-stream",
                    "Content-Length": str(len(payload)),
                },
                expected=(201, 202),
            )
            if status == 202:
                loc = _header_ci(resp_headers, "Location")
                if not loc:
                    raise OciPushError("monolithic upload fallback returned 202 without Location")
                upload_url = self._resolve_upload_url(mono_url, loc)
                final_url = _append_query_param(upload_url, "digest", blob.digest)
                self._request(
                    "PUT",
                    final_url,
                    data=payload,
                    headers={
                        "Content-Type": "application/octet-stream",
                        "Content-Length": str(len(payload)),
                    },
                    expected=(201, 202, 204),
                )
            self._checked_blobs.add(blob.digest)
            return "monolithic"

        chunk_count = max(1, (blob.size + self.chunk_size - 1) // self.chunk_size) if blob.size > 0 else 0
        self._log(
            f"push blob {blob.digest[:19]}... ({format_bytes(blob.size)}, {chunk_count} chunks of <= {format_bytes(self.chunk_size)})"
        )
        self._upload_blob_chunked(blob)
        return "chunked"

    def upload_manifest(self, reference: str, media_type: str, raw_bytes: bytes) -> None:
        key = f"{reference}@{sha256_bytes(raw_bytes)}"
        if reference.startswith("sha256:") and key in self._uploaded_manifests:
            return
        url = f"{self.base_url}/v2/{self.repo}/manifests/{urllib.parse.quote(reference, safe=':')}"
        self._log(f"put manifest {self.repo}:{reference} ({media_type}, {len(raw_bytes)} B)")
        self._request(
            "PUT",
            url,
            data=raw_bytes,
            headers={
                "Content-Type": media_type,
                "Content-Length": str(len(raw_bytes)),
            },
            expected=(200, 201, 202),
        )
        self._uploaded_manifests.add(key)


def _header_ci(headers: dict[str, str], name: str) -> str | None:
    target = name.lower()
    for k, v in headers.items():
        if k.lower() == target:
            return v
    return None


def _registry_said_it(body: bytes) -> bool:
    """A registry answers an error with {"errors": [...]}. Anything else comes from something in front of it."""
    try:
        doc = json.loads(body)
    except ValueError:
        return False
    return isinstance(doc, dict) and isinstance(doc.get("errors"), list)


def _smaller_part(part: int, refused_at: int) -> int:
    """The next part size after a filter refused the part that began at `refused_at`: no part begins there again."""
    part -= max(1, part // 8)
    while refused_at and part > 1 and refused_at % part == 0:
        part -= max(1, part // 8)
    return max(1, part)


def _summarize_error_body(body: bytes) -> str:
    if not body:
        return ""
    text = body.decode("utf-8", errors="replace").strip()
    if len(text) > 400:
        text = text[:400] + "..."
    return f": {text}"


def _resolve_credentials(args: argparse.Namespace) -> tuple[str | None, str | None]:
    user = args.user or os.environ.get("REGISTRY_PUSH_USER") or os.environ.get("DOCKER_USERNAME")
    password: str | None = None
    if args.password_stdin:
        password = sys.stdin.readline().rstrip("\r\n")
        if not password:
            raise OciPushError("--password-stdin received an empty password/token")
    elif args.password_env:
        password = os.environ.get(args.password_env)
        if not password:
            raise OciPushError(f"password environment variable {args.password_env!r} is unset or empty")
    else:
        for env_name in ("REGISTRY_PUSH_TOKEN", "REGISTRY_PASSWORD", "DOCKER_PASSWORD"):
            val = os.environ.get(env_name)
            if val:
                password = val
                break
    return user, password


def _print_dry_run_plan(
    plan: UploadPlan,
    targets: list[TargetRef],
    chunk_size: int,
    monolithic_max_bytes: int,
    out: TextIO,
) -> None:
    effective_mono = min(monolithic_max_bytes, chunk_size)
    print(f"Dry-run OCI push plan (format={plan.format_name}, root={plan.root_digest}):", file=out)
    for blob in plan.blobs:
        if blob.size < effective_mono:
            mode = "monolithic POST"
        else:
            chunks = max(1, (blob.size + chunk_size - 1) // chunk_size)
            mode = f"{chunks} x PATCH <= {format_bytes(chunk_size)}"
        print(f"  blob {blob.digest}  {format_bytes(blob.size)}  [{mode}]", file=out)
    for m in plan.manifests:
        if not m.is_root:
            print(f"  child manifest {m.digest} ({m.media_type})", file=out)
    for tgt in targets:
        print(
            f"  target PUT {tgt.base_url}/v2/{tgt.repo}/manifests/{tgt.reference} ({plan.root_media_type})",
            file=out,
        )


def push_image(
    targets: list[TargetRef],
    *,
    source_image: str | None = None,
    oci_tar: Path | None = None,
    oci_dir: Path | None = None,
    username: str | None = None,
    password: str | None = None,
    chunk_size: int = DEFAULT_CHUNK_SIZE,
    monolithic_max_bytes: int = DEFAULT_MONOLITHIC_MAX_BYTES,
    timeout: float = DEFAULT_TIMEOUT,
    retries: int = DEFAULT_RETRIES,
    retry_delay: float = DEFAULT_RETRY_DELAY,
    dry_run: bool = False,
    quiet: bool = False,
    log_out: TextIO = sys.stderr,
) -> UploadPlan:
    if not targets:
        raise OciPushError("at least one target reference is required")

    with tempfile.TemporaryDirectory(prefix="oci-push-") as tmp_root_str:
        tmp_root = Path(tmp_root_str)
        work_dir = tmp_root / "work"
        work_dir.mkdir(parents=True, exist_ok=True)

        if oci_dir is not None:
            archive_dir = oci_dir
            if not archive_dir.is_dir():
                raise OciPushError(f"--oci-dir not found: {archive_dir}")
        elif oci_tar is not None:
            if not oci_tar.is_file():
                raise OciPushError(f"--oci-tar not found: {oci_tar}")
            archive_dir = tmp_root / "archive"
            archive_dir.mkdir(parents=True, exist_ok=True)
            with tarfile.open(oci_tar, mode="r:*") as tar_obj:
                extract_tar_safely(tar_obj, archive_dir)
        else:
            src = source_image or targets[0].raw
            archive_dir = tmp_root / "archive"
            archive_dir.mkdir(parents=True, exist_ok=True)
            if not quiet:
                print(f"Exporting local Docker image {src}...", file=log_out, flush=True)
            export_docker_image_to_dir(src, archive_dir)

        plan = build_upload_plan(archive_dir, work_dir, source_image or targets[0].raw)
        if dry_run:
            _print_dry_run_plan(plan, targets, chunk_size, monolithic_max_bytes, log_out)
            return plan

        clients: dict[tuple[str, str], RegistryClient] = {}
        for tgt in targets:
            key = (tgt.base_url, tgt.repo)
            client = clients.get(key)
            if client is None:
                client = RegistryClient(
                    tgt.base_url,
                    tgt.repo,
                    username,
                    password,
                    chunk_size=chunk_size,
                    monolithic_max_bytes=monolithic_max_bytes,
                    timeout=timeout,
                    retries=retries,
                    retry_delay=retry_delay,
                    log_out=log_out,
                    quiet=quiet,
                )
                client.authenticate()
                for blob in plan.blobs:
                    client.upload_blob(blob)
                for m in plan.manifests:
                    if not m.is_root:
                        client.upload_manifest(m.digest, m.media_type, m.raw_bytes)
                clients[key] = client

            root_manifest = next(m for m in plan.manifests if m.is_root)
            client.upload_manifest(tgt.reference, root_manifest.media_type, root_manifest.raw_bytes)
            if not quiet:
                print(f"Pushed {tgt.base_url}/{tgt.repo}:{tgt.reference} ({plan.root_digest})", file=log_out)

    return plan


def build_arg_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        description="Push a Docker/OCI image using chunked PATCH blob uploads (stdlib Python only)."
    )
    parser.add_argument(
        "targets",
        nargs="+",
        help="Target repository:tag references (e.g. registry.frostdev.io/kiln/server:latest)",
    )
    input_group = parser.add_mutually_exclusive_group()
    input_group.add_argument(
        "--source",
        help="Local Docker image reference to export via `docker save` (default: first target)",
    )
    input_group.add_argument(
        "--oci-tar",
        type=Path,
        help="Path to an existing `docker save` or `docker buildx --output type=oci` tar archive",
    )
    input_group.add_argument(
        "--oci-dir",
        type=Path,
        help="Path to an extracted OCI Image Layout or legacy Docker save directory",
    )
    parser.add_argument(
        "--registry",
        help="Override registry base URL (e.g. https://registry.frostdev.io or http://127.0.0.1:8080)",
    )
    parser.add_argument(
        "--insecure",
        action="store_true",
        help="Use plain HTTP instead of HTTPS when inferring registry scheme from target ref",
    )
    parser.add_argument(
        "--chunk-size",
        default=str(DEFAULT_CHUNK_SIZE),
        help="Chunk size per PATCH request (bytes or K/M/G suffix, default: 16MiB)",
    )
    parser.add_argument(
        "--monolithic-max-bytes",
        default=str(DEFAULT_MONOLITHIC_MAX_BYTES),
        help="Max blob size for single-request POST ?digest=... (default: 1MiB)",
    )
    parser.add_argument(
        "--user",
        help="Registry username (default: REGISTRY_PUSH_USER or DOCKER_USERNAME env var)",
    )
    pw_group = parser.add_mutually_exclusive_group()
    pw_group.add_argument(
        "--password-env",
        help="Environment variable name containing registry push token/password (default: REGISTRY_PUSH_TOKEN)",
    )
    pw_group.add_argument(
        "--password-stdin",
        action="store_true",
        help="Read registry push token/password from stdin",
    )
    parser.add_argument(
        "--timeout",
        type=float,
        default=DEFAULT_TIMEOUT,
        help=f"Per-request HTTP timeout in seconds (default: {int(DEFAULT_TIMEOUT)})",
    )
    parser.add_argument(
        "--retries",
        type=int,
        default=DEFAULT_RETRIES,
        help=f"Retries on transient network/5xx errors (default: {DEFAULT_RETRIES})",
    )
    parser.add_argument(
        "--retry-delay",
        type=float,
        default=DEFAULT_RETRY_DELAY,
        help=argparse.SUPPRESS,
    )
    parser.add_argument(
        "--dry-run",
        action="store_true",
        help="Inspect image/archive and print upload plan without writing to the registry",
    )
    parser.add_argument(
        "-q",
        "--quiet",
        action="store_true",
        help="Suppress progress output",
    )
    return parser


def main(argv: list[str] | None = None) -> int:
    parser = build_arg_parser()
    args = parser.parse_args(argv)

    try:
        chunk_size = parse_byte_size(args.chunk_size)
        monolithic_raw = str(args.monolithic_max_bytes).strip()
        monolithic_max_bytes = 0 if monolithic_raw == "0" else parse_byte_size(monolithic_raw)
    except ValueError as exc:
        parser.error(str(exc))

    try:
        targets = [
            parse_target_ref(raw, registry_override=args.registry, insecure=args.insecure)
            for raw in args.targets
        ]
        user, password = _resolve_credentials(args)
        push_image(
            targets,
            source_image=args.source,
            oci_tar=args.oci_tar,
            oci_dir=args.oci_dir,
            username=user,
            password=password,
            chunk_size=chunk_size,
            monolithic_max_bytes=monolithic_max_bytes,
            timeout=args.timeout,
            retries=args.retries,
            retry_delay=args.retry_delay,
            dry_run=args.dry_run,
            quiet=args.quiet,
        )
    except OciPushError as exc:
        print(f"oci_push: error: {exc}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
