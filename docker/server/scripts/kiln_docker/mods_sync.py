# SPDX-License-Identifier: MIT
"""Safe mod directory synchronization (/data/mods -> /data/server) and Crucible/.kilnpack modpack sync."""

from __future__ import annotations

import base64
import errno
import hashlib
import json
import os
import re
import secrets
import shutil
import stat
import subprocess
import tempfile
import time
import zipfile
from pathlib import Path
from typing import Any

from .common import (
    copy_tree_no_links,
    env_bool,
    env_str,
    http_download_file,
    http_get_bytes,
    http_get_json,
    log_info,
    log_warn,
    now_utc_stamp,
    read_json_optional,
    refuse_symlinks_tree,
    safe_rel_path,
    sha256_bytes,
    sha256_file,
    write_bytes_atomic,
    write_json_atomic,
)

MAX_ZIP_ENTRIES = 10_000
MAX_ZIP_EXPANDED = 2 * 1024 * 1024 * 1024
MAX_ZIP_FILE = 512 * 1024 * 1024

ALLOWED_MOD_ROOTS = (
    "kiln/mods/",
    "kiln/native/",
    "kiln/plugins/",
    "kiln/eml/mods/",
    "emf/mods/",
    "mods/",
    "shrouded_engine_tweaks/mods/",
    "greeneye/",
    "shroudlink_mods/",
    "ember/mods/",
)

EXPLICIT_KIND_SUBDIRS = {
    "kiln": "kiln/mods",
    "native": "kiln/native",
    "plugins": "kiln/plugins",
    "eml": "kiln/eml/mods",
    "emf": "emf/mods",
    "shroudforge": "mods",
    "flame": "mods",
    "shroudtopia": "mods",
    "enshwick": "mods",
    "set": "shrouded_engine_tweaks/mods",
    "greeneye": "greeneye",
    "shroudlink": "shroudlink_mods",
    "ember": "ember/mods",
}

CRUCIBLE_API = "https://frostdev.io/kiln/crucible/api/v1"
CRUCIBLE_CDN = "https://cdn.frostdev.io"
CRUCIBLE_KEYS_B64 = ("3wedy1u9hKuyGh6UcRGBe1X8YvAiPyeALoIpVaBXK/s=",)
CRUCIBLE_CODE_ALPHABET = set("23456789ABCDEFGHJKMNPQRSTUVWXYZ")
SLUG_RE = re.compile(r"^[a-z0-9][a-z0-9_-]{0,79}$")
VERSION_ID_RE = re.compile(r"^pv_[A-Za-z0-9]{1,37}$")


def _assert_allowed_mod_dest(rel_dst: str) -> str:
    norm = safe_rel_path(rel_dst)
    if not any(norm.startswith(prefix) and len(norm) > len(prefix) for prefix in ALLOWED_MOD_ROOTS):
        raise ValueError(f"destination path {norm!r} is outside allowed mod directories")
    return norm


def _zip_entry_is_symlink(info: zipfile.ZipInfo) -> bool:
    mode = (info.external_attr >> 16) & 0o170000
    return mode == 0o120000


def inspect_zip_entries(zip_path: Path) -> list[tuple[zipfile.ZipInfo, str]]:
    """Validate every entry in a zip file against zip-slip, symlinks, and bomb limits."""
    entries: list[tuple[zipfile.ZipInfo, str]] = []
    seen_folded: set[str] = set()
    total_size = 0
    with zipfile.ZipFile(zip_path, "r") as zf:
        infos = zf.infolist()
        if len(infos) > MAX_ZIP_ENTRIES:
            raise ValueError(f"{zip_path.name}: too many entries ({len(infos)} > {MAX_ZIP_ENTRIES})")
        for info in infos:
            raw_name = info.filename
            if _zip_entry_is_symlink(info):
                raise ValueError(f"{zip_path.name}: symlink entry refused: {raw_name!r}")
            is_dir = info.is_dir() or raw_name.endswith("/")
            cleaned = raw_name.rstrip("/")
            if not cleaned:
                continue
            rel = safe_rel_path(cleaned)
            if is_dir:
                continue
            folded = rel.casefold()
            if folded in seen_folded:
                raise ValueError(f"{zip_path.name}: duplicate entry path: {rel!r}")
            seen_folded.add(folded)
            if info.file_size > MAX_ZIP_FILE:
                raise ValueError(f"{zip_path.name}: entry {rel!r} exceeds per-file limit")
            total_size += info.file_size
            if total_size > MAX_ZIP_EXPANDED:
                raise ValueError(f"{zip_path.name}: expanded size exceeds limit")
            entries.append((info, rel))
    return entries


def extract_zip_safely(zip_path: Path, dest_dir: Path, strip_prefix: str = "") -> list[Path]:
    """Extract validated zip entries into dest_dir without symlinks or traversal."""
    entries = inspect_zip_entries(zip_path)
    if dest_dir.exists() or dest_dir.is_symlink():
        if dest_dir.is_symlink() or dest_dir.is_file():
            dest_dir.unlink()
        else:
            shutil.rmtree(dest_dir)
    dest_dir.mkdir(parents=True, exist_ok=True)
    written: list[Path] = []
    prefix = f"{strip_prefix.rstrip('/')}/" if strip_prefix else ""
    with zipfile.ZipFile(zip_path, "r") as zf:
        total_written = 0
        for info, rel in entries:
            if prefix:
                if not rel.startswith(prefix):
                    continue
                rel_out = rel[len(prefix):]
            else:
                rel_out = rel
            if not rel_out:
                continue
            rel_out = safe_rel_path(rel_out)
            base_name = rel_out.rsplit("/", 1)[-1]
            if base_name in (".DS_Store", "Thumbs.db", "desktop.ini") or base_name.startswith("._"):
                continue
            target = dest_dir / rel_out
            target.parent.mkdir(parents=True, exist_ok=True)
            with zf.open(info, "r") as src, target.open("wb") as dst:
                copied = 0
                while True:
                    chunk = src.read(256 * 1024)
                    if not chunk:
                        break
                    copied += len(chunk)
                    total_written += len(chunk)
                    if copied > MAX_ZIP_FILE or total_written > MAX_ZIP_EXPANDED:
                        raise ValueError(f"{zip_path.name}: actual extracted bytes exceed limit")
                    dst.write(chunk)
            written.append(target)
    return written


def _classify_mod_json(mod_json_bytes: bytes, has_native_plugin_ini: bool = False) -> str:
    """Return destination root ('emf/mods', 'kiln/eml/mods', or 'mods') from a mod.json."""
    try:
        doc = json.loads(mod_json_bytes.decode("utf-8-sig"))
    except Exception:
        return "mods"
    if not isinstance(doc, dict):
        return "mods"
    loader = str(doc.get("loader") or doc.get("engine") or "").strip().lower()
    if loader == "emf" or "emfVersion" in doc:
        return "emf/mods"
    if loader == "eml" or has_native_plugin_ini or "entryAssembly" in doc:
        return "kiln/eml/mods"
    return "mods"


def _has_mod_manifest(folder: Path) -> bool:
    return any(
        (folder / name).is_file()
        for name in (
            "kiln.mod.json",
            "kiln.native.json",
            "native.json",
            "pack.toml",
            "mod.json",
            "init.lua",
            "flame.json",
            "shroudtopia.json",
        )
    )


def _classify_folder(folder: Path, explicit_root: str | None = None) -> str | None:
    if explicit_root is not None:
        return explicit_root
    if (folder / "kiln.mod.json").is_file():
        return "kiln/mods"
    if (folder / "kiln.native.json").is_file() or (folder / "native.json").is_file():
        return "kiln/native"
    if (folder / "pack.toml").is_file():
        return "mods"
    if (folder / "mod.json").is_file():
        return _classify_mod_json(
            (folder / "mod.json").read_bytes(),
            has_native_plugin_ini=(folder / "native-plugin.ini").is_file(),
        )
    if (folder / "init.lua").is_file():
        return "shrouded_engine_tweaks/mods"
    if (folder / "flame.json").is_file() or (folder / "shroudtopia.json").is_file():
        return "mods"
    if any(p.is_file() and p.suffix.lower() == ".dll" for p in folder.iterdir()):
        return "kiln/native"
    return None


def _folder_fingerprint(folder: Path) -> str:
    h = hashlib.sha256()
    for dirpath, dirnames, filenames in os.walk(folder, followlinks=False):
        dirnames[:] = sorted(d for d in dirnames if not d.startswith("."))
        rel = Path(dirpath).relative_to(folder).as_posix()
        for fname in sorted(filenames):
            if fname.startswith("."):
                continue
            p = Path(dirpath) / fname
            st = p.stat()
            h.update(f"{rel}/{fname}:{st.st_size}:{st.st_mtime_ns}\n".encode("utf-8"))
    return h.hexdigest()


def _detect_zip_layout(zip_path: Path, explicit_root: str | None = None) -> tuple[str, str, str]:
    """Return (kind_mode, strip_prefix, dest_name) for a zip mod archive.

    kind_mode is either 'kiln_pkg' (extract single .kiln file), 'dll_plugin' (extract single .dll),
    or a destination mod root directory (e.g. 'kiln/mods', 'kiln/native', 'mods', ...).
    """
    entries = inspect_zip_entries(zip_path)
    rels = [rel for _, rel in entries]
    if not rels:
        raise ValueError(f"{zip_path.name}: archive is empty")

    # Single .kiln package inside release zip (e.g. kilnwarden-0.3.1.zip)
    kiln_files = [r for r in rels if r.lower().endswith(".kiln") and r.count("/") <= 1]
    if len(kiln_files) == 1 and not any(r.endswith("kiln.mod.json") for r in rels):
        return ("kiln_pkg", kiln_files[0], Path(kiln_files[0]).name)

    top_dirs = {r.split("/", 1)[0] for r in rels if "/" in r}
    root_files = {r for r in rels if "/" not in r}
    strip_prefix = ""
    dest_name = zip_path.stem
    norm_rels = rels
    if not root_files and len(top_dirs) == 1:
        only_top = next(iter(top_dirs))
        strip_prefix = only_top
        dest_name = only_top
        norm_rels = [r[len(only_top) + 1:] for r in rels if r.startswith(only_top + "/")]

    safe_rel_path(dest_name)
    norm_set = set(norm_rels)

    if explicit_root is not None:
        return (explicit_root, strip_prefix, dest_name)

    if "kiln.mod.json" in norm_set:
        return ("kiln/mods", strip_prefix, dest_name)
    if "kiln.native.json" in norm_set or "native.json" in norm_set:
        return ("kiln/native", strip_prefix, dest_name)
    if "pack.toml" in norm_set:
        return ("mods", strip_prefix, dest_name)
    if "mod.json" in norm_set:
        mod_rel = f"{strip_prefix}/mod.json" if strip_prefix else "mod.json"
        with zipfile.ZipFile(zip_path, "r") as zf:
            mod_bytes = zf.read(mod_rel)
        root = _classify_mod_json(mod_bytes, has_native_plugin_ini=("native-plugin.ini" in norm_set))
        return (root, strip_prefix, dest_name)
    if "init.lua" in norm_set:
        return ("shrouded_engine_tweaks/mods", strip_prefix, dest_name)
    if "flame.json" in norm_set or "shroudtopia.json" in norm_set:
        return ("mods", strip_prefix, dest_name)

    dlls = [r for r in norm_rels if r.lower().endswith(".dll") and "/" not in r]
    if len(dlls) == 1 and len(norm_rels) == 1:
        return ("dll_plugin", (f"{strip_prefix}/{dlls[0]}" if strip_prefix else dlls[0]), dlls[0])
    if dlls:
        return ("kiln/native", strip_prefix, dest_name)

    raise ValueError(f"{zip_path.name}: could not identify mod type (no kiln.mod.json, mod.json, pack.toml, or .kiln)")


def sync_mods_directory(
    server_dir: Path,
    mods_dir: Path,
    state_dir: Path,
    protected_dests: set[str] | None = None,
) -> dict[str, Any]:
    """Sync /data/mods/ entries safely into /data/server/, tracking removals via manifest."""
    manifest_path = state_dir / "mods-sync-manifest.json"
    prev_doc = read_json_optional(manifest_path) or {}
    prev_entries: dict[str, dict[str, Any]] = prev_doc.get("entries", {}) if isinstance(prev_doc, dict) else {}
    protected = protected_dests or set()

    if not mods_dir.exists():
        removed: list[str] = []
        for entry in prev_entries.values():
            rel_dst = entry.get("destRel")
            if not rel_dst or rel_dst in protected:
                continue
            try:
                _assert_allowed_mod_dest(rel_dst)
            except ValueError:
                continue
            target = server_dir / rel_dst
            if target.is_dir():
                shutil.rmtree(target)
                removed.append(rel_dst)
            elif target.is_file() or target.is_symlink():
                target.unlink()
                removed.append(rel_dst)
        if prev_entries:
            write_json_atomic(manifest_path, {"format": 1, "entries": {}})
        return {"synced": [], "removed": removed, "skipped": []}

    refuse_symlinks_tree(mods_dir)

    candidates: list[tuple[str, Path, str | None]] = []
    for item in sorted(mods_dir.iterdir(), key=lambda p: p.name):
        if item.name.startswith("."):
            continue
        safe_rel_path(item.name)
        if item.is_dir() and item.name.lower() in EXPLICIT_KIND_SUBDIRS and not _has_mod_manifest(item):
            explicit_root = EXPLICIT_KIND_SUBDIRS[item.name.lower()]
            for sub in sorted(item.iterdir(), key=lambda p: p.name):
                if sub.name.startswith("."):
                    continue
                rel_src = f"{item.name}/{sub.name}"
                safe_rel_path(rel_src)
                candidates.append((rel_src, sub, explicit_root))
        else:
            candidates.append((item.name, item, None))

    new_entries: dict[str, dict[str, Any]] = {}
    synced: list[str] = []
    skipped: list[str] = []

    for rel_src, src_path, explicit_root in candidates:
        try:
            if src_path.is_file():
                low = src_path.name.lower()
                fp = sha256_file(src_path)
                if low.endswith(".kiln"):
                    inspect_zip_entries(src_path)
                    dst_root = explicit_root or "kiln/mods"
                    rel_dst = _assert_allowed_mod_dest(f"{dst_root}/{src_path.name}")
                    dst_path = server_dir / rel_dst
                    prev = prev_entries.get(rel_src)
                    if prev and prev.get("fingerprint") == fp and prev.get("destRel") == rel_dst and dst_path.is_file():
                        new_entries[rel_src] = prev
                        continue
                    dst_path.parent.mkdir(parents=True, exist_ok=True)
                    write_bytes_atomic(dst_path, src_path.read_bytes(), mode=0o644)
                    new_entries[rel_src] = {"fingerprint": fp, "destRel": rel_dst}
                    synced.append(rel_dst)
                elif low.endswith(".dll"):
                    dst_root = explicit_root or "kiln/plugins"
                    rel_dst = _assert_allowed_mod_dest(f"{dst_root}/{src_path.name}")
                    dst_path = server_dir / rel_dst
                    prev = prev_entries.get(rel_src)
                    if prev and prev.get("fingerprint") == fp and prev.get("destRel") == rel_dst and dst_path.is_file():
                        new_entries[rel_src] = prev
                        continue
                    dst_path.parent.mkdir(parents=True, exist_ok=True)
                    write_bytes_atomic(dst_path, src_path.read_bytes(), mode=0o644)
                    new_entries[rel_src] = {"fingerprint": fp, "destRel": rel_dst}
                    synced.append(rel_dst)
                elif low.endswith(".zip"):
                    mode, strip_prefix, dest_name = _detect_zip_layout(src_path, explicit_root)
                    if mode == "kiln_pkg":
                        rel_dst = _assert_allowed_mod_dest(f"kiln/mods/{dest_name}")
                        dst_path = server_dir / rel_dst
                        prev = prev_entries.get(rel_src)
                        if prev and prev.get("fingerprint") == fp and prev.get("destRel") == rel_dst and dst_path.is_file():
                            new_entries[rel_src] = prev
                            continue
                        with zipfile.ZipFile(src_path, "r") as zf:
                            data = zf.read(strip_prefix)
                        dst_path.parent.mkdir(parents=True, exist_ok=True)
                        with tempfile.NamedTemporaryFile(suffix=".kiln", dir=str(dst_path.parent)) as tmp_kiln:
                            tmp_kiln.write(data)
                            tmp_kiln.flush()
                            inspect_zip_entries(Path(tmp_kiln.name))
                        write_bytes_atomic(dst_path, data, mode=0o644)
                        new_entries[rel_src] = {"fingerprint": fp, "destRel": rel_dst}
                        synced.append(rel_dst)
                    elif mode == "dll_plugin":
                        rel_dst = _assert_allowed_mod_dest(f"kiln/plugins/{dest_name}")
                        dst_path = server_dir / rel_dst
                        prev = prev_entries.get(rel_src)
                        if prev and prev.get("fingerprint") == fp and prev.get("destRel") == rel_dst and dst_path.is_file():
                            new_entries[rel_src] = prev
                            continue
                        with zipfile.ZipFile(src_path, "r") as zf:
                            data = zf.read(strip_prefix)
                        write_bytes_atomic(dst_path, data, mode=0o644)
                        new_entries[rel_src] = {"fingerprint": fp, "destRel": rel_dst}
                        synced.append(rel_dst)
                    else:
                        rel_dst = _assert_allowed_mod_dest(f"{mode}/{dest_name}")
                        dst_path = server_dir / rel_dst
                        prev = prev_entries.get(rel_src)
                        if prev and prev.get("fingerprint") == fp and prev.get("destRel") == rel_dst and dst_path.is_dir():
                            new_entries[rel_src] = prev
                            continue
                        extract_zip_safely(src_path, dst_path, strip_prefix=strip_prefix)
                        new_entries[rel_src] = {"fingerprint": fp, "destRel": rel_dst}
                        synced.append(rel_dst)
                else:
                    skipped.append(f"{rel_src}: unsupported file extension")
            elif src_path.is_dir():
                dst_root = _classify_folder(src_path, explicit_root)
                if dst_root is None:
                    skipped.append(f"{rel_src}: no recognized mod manifest")
                    continue
                fp = _folder_fingerprint(src_path)
                rel_dst = _assert_allowed_mod_dest(f"{dst_root}/{src_path.name}")
                dst_path = server_dir / rel_dst
                prev = prev_entries.get(rel_src)
                if prev and prev.get("fingerprint") == fp and prev.get("destRel") == rel_dst and dst_path.is_dir():
                    new_entries[rel_src] = prev
                    continue
                copy_tree_no_links(src_path, dst_path)
                new_entries[rel_src] = {"fingerprint": fp, "destRel": rel_dst}
                synced.append(rel_dst)
        except Exception as exc:
            log_warn(f"Skipping mod {rel_src!r}: {exc}")
            skipped.append(f"{rel_src}: {exc}")

    active_dests = {v["destRel"] for v in new_entries.values()}
    removed: list[str] = []
    for old_src, old_entry in prev_entries.items():
        old_dst = old_entry.get("destRel")
        if not old_dst or old_dst in active_dests or old_dst in protected:
            continue
        try:
            _assert_allowed_mod_dest(old_dst)
        except ValueError:
            continue
        target = server_dir / old_dst
        if target.is_dir():
            shutil.rmtree(target)
            removed.append(old_dst)
            log_info(f"Removed deleted mod {old_dst} (no longer in {mods_dir})")
        elif target.is_file() or target.is_symlink():
            target.unlink()
            removed.append(old_dst)
            log_info(f"Removed deleted mod {old_dst} (no longer in {mods_dir})")

    write_json_atomic(manifest_path, {"format": 1, "entries": new_entries})
    return {"synced": synced, "removed": removed, "skipped": skipped}


def parse_crucible_target(text: str) -> tuple[str, str] | None:
    """Parse a Crucible share code, URL, or kiln:// link into (kind, normalized_value)."""
    t = text.strip()
    if not t or len(t) > 300:
        return None
    code_chars = "".join(ch.upper() for ch in t if ch not in "- _")
    if len(code_chars) == 8 and all(ch in CRUCIBLE_CODE_ALPHABET for ch in code_chars):
        return ("code", f"{code_chars[:4]}-{code_chars[4:]}")
    if VERSION_ID_RE.fullmatch(t):
        return ("version", t)

    for prefix in (
        "kiln://crucible/",
        "kiln:crucible/",
        "https://frostdev.io/kiln/crucible/",
        "https://www.frostdev.io/kiln/crucible/",
    ):
        if t.startswith(prefix):
            rest = t[len(prefix):].split("?", 1)[0].split("#", 1)[0].strip("/")
            parts = rest.split("/")
            if len(parts) == 2 and parts[0] == "p":
                c = "".join(ch.upper() for ch in parts[1] if ch not in "- _")
                if len(c) == 8 and all(ch in CRUCIBLE_CODE_ALPHABET for ch in c):
                    return ("code", f"{c[:4]}-{c[4:]}")
            elif len(parts) == 2 and parts[0] == "pack" and SLUG_RE.fullmatch(parts[1]):
                return ("pack", parts[1])
            elif len(parts) == 1:
                c = "".join(ch.upper() for ch in parts[0] if ch not in "- _")
                if len(c) == 8 and all(ch in CRUCIBLE_CODE_ALPHABET for ch in c):
                    return ("code", f"{c[:4]}-{c[4:]}")
                if SLUG_RE.fullmatch(parts[0]) and parts[0] not in ("api", "oembed", "copyright"):
                    return ("pack", parts[0])
            return None
    return None


def verify_crucible_envelope(envelope_bytes: bytes, keys_b64: tuple[str, ...] = CRUCIBLE_KEYS_B64) -> dict[str, Any]:
    """Verify Crucible's Ed25519 signed-pack envelope using OpenSSL CLI and return the decoded index dict."""
    env = json.loads(envelope_bytes.decode("utf-8"))
    if env.get("format") != 2 or env.get("kind") != "signed-pack" or env.get("alg") != "ed25519":
        raise ValueError("invalid Crucible signed-pack envelope")
    key_id = env.get("keyId")
    payload_bytes = base64.b64decode(env["payload"], validate=True)
    sig_bytes = base64.b64decode(env["signature"], validate=True)

    matched_raw: bytes | None = None
    for b64_key in keys_b64:
        raw = base64.b64decode(b64_key)
        if hashlib.sha256(raw).hexdigest()[:16] == key_id:
            matched_raw = raw
            break
    if matched_raw is None:
        raise ValueError(f"Crucible envelope signed with unknown keyId {key_id!r}")

    spki_der = bytes.fromhex("302a300506032b6570032100") + matched_raw
    with tempfile.TemporaryDirectory(prefix="kiln-crucible-sig-") as td:
        td_path = Path(td)
        pub_p = td_path / "pub.der"
        sig_p = td_path / "sig.bin"
        pay_p = td_path / "payload.bin"
        pub_p.write_bytes(spki_der)
        sig_p.write_bytes(sig_bytes)
        pay_p.write_bytes(payload_bytes)
        res = subprocess.run(
            ["openssl", "pkeyutl", "-verify", "-pubin", "-keyform", "DER", "-inkey", str(pub_p),
             "-rawin", "-in", str(pay_p), "-sigfile", str(sig_p)],
            capture_output=True,
            text=True,
        )
        if res.returncode != 0:
            raise ValueError(f"Crucible Ed25519 signature verification failed: {res.stderr.strip()}")

    index = json.loads(payload_bytes.decode("utf-8"))
    if index.get("format") != 2 or index.get("kind") != "pack":
        raise ValueError("Crucible payload is not a format-2 pack index")
    return index


def _crucible_mod_wanted_for_server(mod_entry: dict[str, Any], optional_choices: dict[str, bool]) -> bool:
    env = mod_entry.get("env") or {}
    if isinstance(env, dict) and env.get("server") == "unsupported":
        return False
    kind = str(mod_entry.get("kind") or "")
    if kind == "xhl":
        return False
    if mod_entry.get("dep") == "optional":
        mid = str(mod_entry.get("id") or "")
        if mid in optional_choices:
            return optional_choices[mid]
        default_on = mod_entry.get("default")
        return True if default_on is None else bool(default_on)
    return True


def _parse_optional_switches(raw: str) -> dict[str, bool]:
    out: dict[str, bool] = {}
    for tok in raw.split(","):
        tok = tok.strip()
        if not tok:
            continue
        if "=" in tok:
            mid, state = tok.split("=", 1)
            out[mid.strip()] = state.strip().lower() in ("on", "true", "1", "yes")
        else:
            out[tok] = True
    return out


def fetch_crucible_pack_to_file(
    target_str: str,
    cache_dir: Path,
    optional_choices: dict[str, bool] | None = None,
    verify_signature: bool = True,
) -> tuple[str, Path]:
    """Resolve a Crucible pack target, download server-side archives, verify hashes, and assemble a .kilnpack."""
    parsed = parse_crucible_target(target_str)
    if parsed is None:
        raise ValueError(f"not a recognized Crucible target: {target_str!r}")
    kind, ident = parsed
    if kind == "code":
        located = http_get_json(f"{CRUCIBLE_API}/codes/{ident}")
        ver_obj = located.get("version") or {}
        version_id = ver_obj.get("id")
    elif kind == "pack":
        pack_doc = http_get_json(f"{CRUCIBLE_API}/packs/{ident}")
        pack = pack_doc.get("pack") or {}
        version_id = pack.get("latest")
    else:
        version_id = ident

    if not version_id or not VERSION_ID_RE.fullmatch(str(version_id)):
        raise ValueError(f"Crucible target {target_str!r} has no ready version")

    try:
        envelope = http_get_bytes(f"{CRUCIBLE_CDN}/m/{version_id}.json", max_bytes=2 * 1024 * 1024)
    except Exception:
        envelope = http_get_bytes(f"{CRUCIBLE_API}/versions/{version_id}/index", max_bytes=2 * 1024 * 1024)

    if verify_signature:
        index = verify_crucible_envelope(envelope)
    else:
        raw_env = json.loads(envelope.decode("utf-8"))
        index = json.loads(base64.b64decode(raw_env["payload"]).decode("utf-8"))

    crucible_meta = index.get("crucible") or {}
    if crucible_meta.get("version") and crucible_meta.get("version") != version_id:
        raise ValueError("Crucible index version mismatch")

    choices = optional_choices or {}
    choices_sig = sha256_bytes(
        json.dumps(sorted(choices.items()), separators=(",", ":")).encode("utf-8")
    )[:12]
    archives_dir = cache_dir / "crucible"
    archives_dir.mkdir(parents=True, exist_ok=True)
    out_pack = archives_dir / f"{version_id}-{choices_sig}.kilnpack"
    tmp_pack = archives_dir / f".{version_id}-{choices_sig}.kilnpack.tmp"

    parts_to_pack: list[tuple[str, str, Path]] = []
    for mod in index.get("mods") or []:
        if not _crucible_mod_wanted_for_server(mod, choices):
            continue
        fmeta = mod.get("file") or {}
        sha = fmeta["sha256"]
        size = int(fmeta["size"])
        url = fmeta.get("url") or f"{CRUCIBLE_CDN}/f/{sha}.zip"
        arc_path = archives_dir / "f" / f"{sha}.zip"
        if not arc_path.is_file() or sha256_file(arc_path) != sha:
            _, dl_size = http_download_file(url, arc_path, max_bytes=size, expected_sha256=sha)
            if dl_size != size:
                raise ValueError(f"size mismatch for mod {mod.get('id')}: expected {size}, got {dl_size}")
        parts_to_pack.append((str(mod.get("kind")), str(mod["path"]), arc_path))

    layer = index.get("layer")
    if isinstance(layer, dict) and layer.get("file"):
        fmeta = layer["file"]
        sha = fmeta["sha256"]
        size = int(fmeta["size"])
        url = fmeta.get("url") or f"{CRUCIBLE_CDN}/l/{sha}.zip"
        arc_path = archives_dir / "l" / f"{sha}.zip"
        if not arc_path.is_file() or sha256_file(arc_path) != sha:
            _, dl_size = http_download_file(url, arc_path, max_bytes=size, expected_sha256=sha)
            if dl_size != size:
                raise ValueError(f"size mismatch for pack layer: expected {size}, got {dl_size}")
        parts_to_pack.append(("kiln", str(layer.get("path") or "layer"), arc_path))

    override_blobs: list[tuple[str, bytes]] = []
    for ov in index.get("overrides") or []:
        sha = ov["sha256"]
        raw_size = ov.get("size")
        size = int(raw_size) if raw_size is not None else 64 * 1024 * 1024
        url = ov.get("url") or f"{CRUCIBLE_CDN}/b/{sha}"
        blob_path = archives_dir / "b" / sha
        if not blob_path.is_file() or sha256_file(blob_path) != sha:
            _, dl_size = http_download_file(url, blob_path, max_bytes=size, expected_sha256=sha)
            if raw_size is not None and dl_size != size:
                raise ValueError(f"size mismatch for override {ov.get('path')}: expected {size}, got {dl_size}")
        side = str(ov.get("side") or "both")
        ov_dir = "overrides" if side == "both" else ("client-overrides" if side == "client" else "server-overrides")
        ov_rel = safe_rel_path(f"{ov_dir}/{ov['path']}")
        override_blobs.append((ov_rel, blob_path.read_bytes()))

    index_bytes = (json.dumps(index, indent=2, ensure_ascii=False) + "\n").encode("utf-8")
    try:
        with zipfile.ZipFile(tmp_pack, "w", compression=zipfile.ZIP_STORED) as out_zf:
            out_zf.writestr("kiln-modpack.json", index_bytes)
            for mod_kind, zip_prefix, arc_path in parts_to_pack:
                arc_entries = inspect_zip_entries(arc_path)
                if mod_kind == "plugin" and len(arc_entries) != 1:
                    raise ValueError(f"plugin archive {arc_path.name} must hold exactly one file")
                with zipfile.ZipFile(arc_path, "r") as in_zf:
                    for info, rel in arc_entries:
                        dst_name = zip_prefix if mod_kind == "plugin" else f"{zip_prefix}/{rel}"
                        dst_name = safe_rel_path(dst_name)
                        with in_zf.open(info, "r") as src_entry, out_zf.open(dst_name, "w") as dst_entry:
                            shutil.copyfileobj(src_entry, dst_entry, length=256 * 1024)
            for ov_rel, blob in override_blobs:
                out_zf.writestr(ov_rel, blob)
        os.replace(tmp_pack, out_pack)
    except Exception:
        tmp_pack.unlink(missing_ok=True)
        raise
    return str(version_id), out_pack


def sync_modpack(
    server_dir: Path,
    state_dir: Path,
    kilnctl_bin: str = "kilnctl",
    environ: dict[str, str] | None = None,
    runner: Any = None,
) -> dict[str, Any]:
    """Fetch and install a .kilnpack or Crucible pack via `kilnctl pack server`."""
    env = os.environ if environ is None else environ
    url = env_str("KILN_MODPACK_URL", "", env).strip()
    sync_mode = env_str("KILN_MODPACK_SYNC", "on_start", env).strip().lower()
    if sync_mode not in ("on_start", "always", "off"):
        raise ValueError(f"KILN_MODPACK_SYNC must be on_start, always, or off, got {sync_mode!r}")

    if not url or sync_mode == "off":
        return {"status": "disabled"}

    state_file = state_dir / "modpack-state.json"
    state = read_json_optional(state_file) or {}
    optional_raw = env_str("KILN_MODPACK_OPTIONAL", "", env).strip()
    optional_map = _parse_optional_switches(optional_raw) if optional_raw else {}
    allow_http = env_bool("KILN_MODPACK_ALLOW_HTTP", False, env)
    apply_settings = env_bool("KILN_MODPACK_APPLY_SETTINGS", True, env)
    config_mode = env_str("SERVER_CONFIG_MODE", "merge", env).strip().lower()
    no_settings = (not apply_settings) or (config_mode == "file")
    run_cmd = runner or subprocess.run

    pack_path: Path
    pack_id_key: str

    crucible = parse_crucible_target(url)
    if crucible is not None:
        ver_id, pack_path = fetch_crucible_pack_to_file(
            url,
            cache_dir=state_dir / "modpacks",
            optional_choices=optional_map,
        )
        pack_id_key = f"crucible:{ver_id}"
        pack_sha = sha256_file(pack_path)
    elif url.startswith("http://") or url.startswith("https://"):
        dl_dir = state_dir / "modpacks"
        dl_dir.mkdir(parents=True, exist_ok=True)
        url_hash = sha256_bytes(url.encode("utf-8"))[:16]
        pack_path = dl_dir / f"remote-{url_hash}.kilnpack"
        pack_sha, _ = http_download_file(url, pack_path, max_bytes=2 * 1024 * 1024 * 1024, allow_http=allow_http)
        pack_id_key = f"url:{pack_sha}"
    else:
        pack_path = Path(url)
        if not pack_path.is_file():
            raise FileNotFoundError(f"KILN_MODPACK_URL local file not found: {pack_path}")
        pack_sha = sha256_file(pack_path)
        pack_id_key = f"file:{pack_sha}"

    options_sig = {
        "optional": dict(sorted(optional_map.items())),
        "noSettings": no_settings,
    }
    if (
        sync_mode == "on_start"
        and state.get("appliedKey") == pack_id_key
        and state.get("appliedUrl") == url
        and state.get("appliedOptions") == options_sig
    ):
        log_info(f"Modpack already synced ({pack_id_key}); skipping")
        return {"status": "unchanged", "key": pack_id_key}

    if crucible is None:
        v_res = run_cmd([kilnctl_bin, "pack", "verify", str(pack_path)], capture_output=True, text=True)
        if v_res.returncode != 0:
            raise RuntimeError(f"kilnctl pack verify failed: {(v_res.stderr or v_res.stdout).strip()}")

    cmd = [kilnctl_bin, "pack", "server", str(pack_path), "--dir", str(server_dir), "--yes", "--confirm"]
    if no_settings:
        cmd.append("--no-settings")
    for mid, on in sorted(optional_map.items()):
        cmd.extend(["--optional", f"{mid}={'on' if on else 'off'}"])

    log_info(f"Installing server modpack from {url} via kilnctl pack server")
    res = run_cmd(cmd, capture_output=True, text=True)
    if res.returncode != 0:
        raise RuntimeError(f"kilnctl pack server failed: {(res.stderr or res.stdout).strip()}")

    write_json_atomic(
        state_file,
        {
            "format": 1,
            "appliedUrl": url,
            "appliedKey": pack_id_key,
            "appliedOptions": options_sig,
            "sha256": pack_sha,
            # the units the pack placed (kiln-manage's server receipt right after `kilnctl pack server`, which makes
            # the launcher-placed copies exactly the pack's): their origin is `modpack` (control-port.md section 8)
            "units": server_receipt_units(server_dir),
        },
    )
    return {"status": "applied", "key": pack_id_key, "sha256": pack_sha}


# ---------------------------------------------------------------------------------------------------------------
# The control port's mod changes (control-port.md section 8): every unit in the server has an origin, and a change to
# a `folder` unit is made in /data/mods (the source moves first, then the sync), so the image's sync stays the only
# writer of its manifest and the change survives the next start.

REMOVED_DIR = ".kiln-removed"
DISABLED_DIR = ".kiln-disabled"
TMP_PREFIX = ".kiln-tmp-"
MOD_FILE_SUFFIXES = (".kiln", ".zip", ".dll")
SERVER_RECEIPT = "kiln/state/server-library.json"  # kiln-manage server::control ENGINE_RECEIPT
KILN_RECEIPT = "kiln/.install.json"
DISK_RESERVE = 2 * 1024 * 1024 * 1024  # the disk guard's 2 GiB (control::jail::DiskGuard)

ORIGIN_FOLDER = "folder"
ORIGIN_SERVER = "server"
ORIGIN_MODPACK = "modpack"
ORIGIN_KILNWARDEN = "kilnwarden"
ORIGIN_KILN = "kiln"
WHY_READ_ONLY = "host-folder-read-only"


class ModChangeRefused(Exception):
    """A change refused with a reason code (`why`) the launcher shows."""

    def __init__(self, why: str, message: str, detail: dict[str, Any] | None = None):
        super().__init__(message)
        self.why = why
        self.detail = detail or {}


def server_receipt_units(server_dir: Path) -> list[str]:
    """The units kiln-manage's server receipt lists, relative to the server folder."""
    doc = read_json_optional(server_dir / SERVER_RECEIPT) if (server_dir / SERVER_RECEIPT).is_file() else None
    if not isinstance(doc, dict):
        return []
    out: list[str] = []
    base = os.path.normpath(str(server_dir))
    for key in doc:
        p = os.path.normpath(str(key))
        if not os.path.isabs(p):
            rel = p
        elif p.startswith(base + os.sep):
            rel = p[len(base) + 1:]
        else:
            continue
        rel = rel.replace(os.sep, "/")
        try:
            out.append(safe_rel_path(rel))
        except ValueError:
            continue
    return sorted(set(out))


def source_dest(src_path: Path, explicit_root: str | None = None) -> str | None:
    """The unit (relative to the server folder) a /data/mods source is synced to, as `sync_mods_directory` places it.
    None: the sync skips it (not a mod). Raises ValueError for an archive the sync refuses."""
    name = src_path.name
    low = name.lower()
    if src_path.is_file():
        if low.endswith(".kiln"):
            inspect_zip_entries(src_path)
            return _assert_allowed_mod_dest(f"{explicit_root or 'kiln/mods'}/{name}")
        if low.endswith(".dll"):
            return _assert_allowed_mod_dest(f"{explicit_root or 'kiln/plugins'}/{name}")
        if low.endswith(".zip"):
            mode, _strip, dest_name = _detect_zip_layout(src_path, explicit_root)
            if mode == "kiln_pkg":
                return _assert_allowed_mod_dest(f"kiln/mods/{dest_name}")
            if mode == "dll_plugin":
                return _assert_allowed_mod_dest(f"kiln/plugins/{dest_name}")
            return _assert_allowed_mod_dest(f"{mode}/{dest_name}")
        return None
    if src_path.is_dir():
        root = _classify_folder(src_path, explicit_root)
        return _assert_allowed_mod_dest(f"{root}/{name}") if root is not None else None
    return None


def _explicit_root_of(src_rel: str) -> str | None:
    parts = src_rel.split("/")
    if len(parts) == 2 and parts[0].lower() in EXPLICIT_KIND_SUBDIRS:
        return EXPLICIT_KIND_SUBDIRS[parts[0].lower()]
    return None


def _check_source_rel(src_rel: str) -> str:
    """A source in /data/mods: `<name>` or `<kind folder>/<name>`, no dot names (the sync skips them)."""
    rel = safe_rel_path(src_rel)
    parts = rel.split("/")
    if any(p.startswith(".") for p in parts):
        raise ModChangeRefused("invalid", f"{rel}: a name starting with a dot is not a mod source")
    if len(parts) > 2 or (len(parts) == 2 and parts[0].lower() not in EXPLICIT_KIND_SUBDIRS):
        raise ModChangeRefused("invalid", f"{rel}: not a source the mods sync reads")
    return rel


def probe_writable(folder: Path) -> bool:
    """Whether files can be made in `folder` (a host mounts /data/mods read-only to keep the list to themselves). A full
    disk is not read-only: the change itself then answers `disk-full`."""
    try:
        folder.mkdir(parents=True, exist_ok=True)
        probe = folder / f".kiln-probe-{secrets.token_hex(6)}"
        fd = os.open(str(probe), os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_NOFOLLOW", 0), 0o600)
        os.close(fd)
        probe.unlink()
        return True
    except OSError as exc:
        if exc.errno in (errno.EROFS, errno.EACCES, errno.EPERM):
            return False
        if exc.errno in (errno.ENOSPC, errno.EDQUOT):
            return True
        raise


def _kiln_receipt_paths(server_dir: Path) -> list[str]:
    try:
        doc = read_json_optional(server_dir / KILN_RECEIPT)
    except (OSError, ValueError):
        return []
    files = doc.get("files") if isinstance(doc, dict) else None
    if not isinstance(files, list):
        return []
    return [str(f["path"]).replace("\\", "/") for f in files if isinstance(f, dict) and isinstance(f.get("path"), str)]


def _covers(paths: list[str], dest: str) -> bool:
    prefix = dest.rstrip("/") + "/"
    return any(p == dest or p.startswith(prefix) for p in paths)


def modpack_units(server_dir: Path, state_dir: Path, environ: dict[str, str] | None = None) -> list[str]:
    """The units a configured modpack placed (none while KILN_MODPACK_URL is unset or its sync is off)."""
    env = os.environ if environ is None else environ
    url = env_str("KILN_MODPACK_URL", "", env).strip()
    if not url or env_str("KILN_MODPACK_SYNC", "on_start", env).strip().lower() == "off":
        return []
    state = read_json_optional(state_dir / "modpack-state.json") or {}
    if not isinstance(state, dict) or not state.get("appliedKey"):
        return []
    units = state.get("units")
    if isinstance(units, list):
        return [str(u) for u in units if isinstance(u, str)]
    return server_receipt_units(server_dir)  # applied before the units were recorded


def kilnwarden_unit(state_dir: Path) -> str | None:
    doc = read_json_optional(state_dir / "kilnwarden-state.json") if (state_dir / "kilnwarden-state.json").is_file() else None
    rel = doc.get("managedModRel") if isinstance(doc, dict) else None
    return str(rel) if isinstance(rel, str) and rel else None


def _manifest_entries(state_dir: Path) -> dict[str, str]:
    """{source in /data/mods: unit} from the sync's manifest."""
    doc = read_json_optional(state_dir / "mods-sync-manifest.json") or {}
    entries = doc.get("entries", {}) if isinstance(doc, dict) else {}
    out: dict[str, str] = {}
    if isinstance(entries, dict):
        for src, entry in sorted(entries.items()):
            if isinstance(entry, dict) and isinstance(entry.get("destRel"), str):
                out[str(src)] = entry["destRel"]
    return out


def folder_units(state_dir: Path) -> dict[str, str]:
    """{unit: source in /data/mods} from the sync's manifest."""
    out: dict[str, str] = {}
    for src, dest in _manifest_entries(state_dir).items():
        out.setdefault(dest, src)
    return out


def disabled_units(mods_dir: Path) -> dict[str, str]:
    """{unit: source relative to /data/mods/.kiln-disabled}: the `folder` units switched off, laid out as in /data/mods
    (`<name>` or `<kind folder>/<name>`). Links and what the sync would refuse are left out."""
    base = mods_dir / DISABLED_DIR
    if base.is_symlink() or not base.is_dir():
        return {}
    found: list[tuple[str, Path, str | None]] = []
    for item in sorted(base.iterdir(), key=lambda p: p.name):
        if item.name.startswith(".") or item.is_symlink():
            continue
        if item.is_dir() and item.name.lower() in EXPLICIT_KIND_SUBDIRS and not _has_mod_manifest(item):
            for sub in sorted(item.iterdir(), key=lambda p: p.name):
                if not sub.name.startswith(".") and not sub.is_symlink():
                    found.append((f"{item.name}/{sub.name}", sub, EXPLICIT_KIND_SUBDIRS[item.name.lower()]))
        else:
            found.append((item.name, item, None))
    out: dict[str, str] = {}
    for rel, path, root in found:
        try:
            dest = source_dest(path, root)
        except (ValueError, OSError, zipfile.BadZipFile):
            continue
        if dest is not None:
            out.setdefault(dest, rel)
    return out


def mod_owner(
    server_dir: Path,
    mods_dir: Path,
    state_dir: Path,
    dest: str,
    environ: dict[str, str] | None = None,
) -> dict[str, Any]:
    """`mods_owner {dest}`: who owns a unit (`dest`, relative to the server folder) and whether it can be changed.
    `{origin, src, srcRel, writable, why, exists, disabled}`: `src` is the source's path in the container (a `folder`
    unit's /data/mods entry), `srcRel` the same relative to /data/mods. A `folder` unit switched off (no copy in the
    server, its source in `.kiln-disabled`) answers `disabled: true`, and its `srcRel` is relative to `.kiln-disabled`
    (what `enable` takes)."""
    rel = safe_rel_path(dest)
    out: dict[str, Any] = {"dest": rel, "src": None, "srcRel": None, "exists": (server_dir / rel).exists(), "disabled": False}
    if _covers(_kiln_receipt_paths(server_dir), rel):
        return {**out, "origin": ORIGIN_KILN, "writable": False, "why": ORIGIN_KILN}
    if kilnwarden_unit(state_dir) == rel:
        return {**out, "origin": ORIGIN_KILNWARDEN, "writable": False, "why": ORIGIN_KILNWARDEN}
    if rel in modpack_units(server_dir, state_dir, environ):
        return {**out, "origin": ORIGIN_MODPACK, "writable": False, "why": ORIGIN_MODPACK}
    src_rel = folder_units(state_dir).get(rel)
    off_rel = disabled_units(mods_dir).get(rel) if src_rel is None and not out["exists"] else None
    if src_rel is not None or off_rel is not None:
        writable = probe_writable(mods_dir)
        return {
            **out,
            "origin": ORIGIN_FOLDER,
            "src": str(mods_dir / src_rel) if src_rel is not None else str(mods_dir / DISABLED_DIR / str(off_rel)),
            "srcRel": src_rel if src_rel is not None else off_rel,
            "disabled": src_rel is None,
            "writable": writable,
            "why": None if writable else WHY_READ_ONLY,
        }
    return {**out, "origin": ORIGIN_SERVER, "writable": True, "why": None}


def _check_comes_back(
    server_dir: Path,
    mods_dir: Path,
    state_dir: Path,
    kept: Path,
    src_rel: str,
    environ: dict[str, str] | None,
) -> str | None:
    """The unit a source moved back into /data/mods (`enable`, `put_back`) makes. Refused when that unit has another
    owner: the sync would copy over a `modpack`, `kilnwarden` or `kiln` unit, a `server` unit (lane B's, never the
    manager's), or the unit another /data/mods source makes already."""
    try:
        dest = source_dest(kept, _explicit_root_of(src_rel))
    except (ValueError, OSError, zipfile.BadZipFile):
        return None  # the sync skips it: nothing in the server changes
    if dest is None:
        return None
    owner = mod_owner(server_dir, mods_dir, state_dir, dest, environ)
    origin = owner["origin"]
    if origin in (ORIGIN_MODPACK, ORIGIN_KILNWARDEN, ORIGIN_KILN):
        raise ModChangeRefused(origin, f"{dest} belongs to the {origin} now; {src_rel} stays where it is")
    if origin == ORIGIN_SERVER and owner["exists"]:
        raise ModChangeRefused(ORIGIN_SERVER, f"{dest} is in the server folder now (not from /data/mods); {src_rel} stays where it is")
    if (
        origin == ORIGIN_FOLDER
        and not owner["disabled"]
        and owner["srcRel"] != src_rel
        and ((mods_dir / str(owner["srcRel"])).exists() or (mods_dir / str(owner["srcRel"])).is_symlink())
    ):
        raise ModChangeRefused("exists", f"{dest} comes from /data/mods/{owner['srcRel']} now; {src_rel} stays where it is")
    return dest


def _clean_stale_tmp(mods_dir: Path, older_than_s: float = 3600.0) -> None:
    """`.kiln-tmp-*` folders a put left when the manager stopped half way (the sync skips them; they only take space)."""
    now = time.time()
    for p in mods_dir.glob(f"{TMP_PREFIX}*"):
        try:
            if p.is_dir() and not p.is_symlink() and now - p.lstat().st_mtime > older_than_s:
                shutil.rmtree(p, ignore_errors=True)
        except OSError:
            continue


def _free_bytes(path: Path) -> int:
    st = os.statvfs(str(path))
    return st.f_bavail * st.f_frsize


def _tree_bytes(path: Path) -> int:
    total = 0
    for dirpath, _dirs, files in os.walk(path, followlinks=False):
        for f in files:
            try:
                total += os.lstat(os.path.join(dirpath, f)).st_size
            except OSError:
                pass
    return total


def _new_removed_dir(mods_dir: Path) -> tuple[str, Path]:
    base = mods_dir / REMOVED_DIR
    base.mkdir(parents=True, exist_ok=True)
    stamp = now_utc_stamp()
    for n in range(1, 1000):
        name = stamp if n == 1 else f"{stamp}-{n}"
        target = base / name
        try:
            target.mkdir()
            return name, target
        except FileExistsError:
            continue
    raise ModChangeRefused("busy", "too many removals this second")


def _move(src: Path, dst: Path) -> None:
    if src.is_symlink():
        raise ModChangeRefused("invalid", f"{src.name}: a link is not a mod source")
    if dst.exists() or dst.is_symlink():
        raise ModChangeRefused("exists", f"{dst.name} is there already")
    dst.parent.mkdir(parents=True, exist_ok=True)
    try:
        os.rename(src, dst)
    except OSError as exc:
        if exc.errno in (errno.EROFS, errno.EACCES, errno.EPERM):
            raise ModChangeRefused(WHY_READ_ONLY, "the host's mods folder (/data/mods) is read-only") from exc
        raise


def _prune_empty(folder: Path, stop: Path) -> None:
    while folder != stop and stop in folder.parents:
        try:
            folder.rmdir()
        except OSError:
            return
        folder = folder.parent


def _upload_path(upload: Path, uploads_dir: Path) -> str:
    """The upload's real path, refused unless it is in the control port's uploads folder (checked before anything else
    looks at it, also its size)."""
    real_up = os.path.realpath(str(upload))
    real_dir = os.path.realpath(str(uploads_dir))
    if not upload.is_absolute() or not real_up.startswith(real_dir + os.sep):
        raise ModChangeRefused("invalid", "the upload is not one of the control port's uploads")
    return real_up


def _copy_upload(upload: Path, uploads_dir: Path, dst: Path) -> int:
    """Copies an upload the control port took (`/data/state/control/uploads/...`) to `dst`, never through a link."""
    real_up = _upload_path(upload, uploads_dir)
    flags = os.O_RDONLY | getattr(os, "O_NOFOLLOW", 0) | getattr(os, "O_NONBLOCK", 0)
    try:
        fd = os.open(real_up, flags)
    except OSError as exc:
        raise ModChangeRefused("not-found", "the upload is gone (an upload is kept 1 hour)") from exc
    try:
        st = os.fstat(fd)
        if not stat.S_ISREG(st.st_mode):
            raise ModChangeRefused("invalid", "the upload is not a file")
        with os.fdopen(fd, "rb", closefd=False) as src, dst.open("xb") as out:
            shutil.copyfileobj(src, out, length=1024 * 1024)
            out.flush()
            os.fsync(out.fileno())
        os.chmod(dst, 0o644)
        return st.st_size
    finally:
        os.close(fd)


def change_mods(
    server_dir: Path,
    mods_dir: Path,
    state_dir: Path,
    req: dict[str, Any],
    sync_fn: Any,
    uploads_dir: Path | None = None,
    save_dir: Path | None = None,
    environ: dict[str, str] | None = None,
) -> dict[str, Any]:
    """`mods_change {action, src?, dest?, upload?, name?, by}` -> `{ok, changed, synced, why, ...}`.

    - `put` (`upload`, `name`, `dest?`): the upload becomes `/data/mods/<name>` (.kiln, .zip or .dll); a source with
      that name, the source of the unit it makes (also one switched off), and the source of `dest` move to
      `.kiln-removed/` first. A unit in the server that is not from /data/mods is refused (`why: server`, with `dest`):
      the daemon replaces it in place.
    - `remove` (`dest` or `src`): the unit's source moves to `.kiln-removed/<stamp>/<srcRel>`.
    - `disable` (`dest` or `src`): the source moves to `.kiln-disabled/<srcRel>`; `enable` (`src`: that srcRel, or
      `dest`: the unit) moves it back.
    - `put_back` (`name`: `<stamp>/<srcRel>` under `.kiln-removed/`): moves it back.

    Only `folder` units change here (the daemon changes `server` units with kiln-manage's local server code); `modpack`,
    `kilnwarden` and `kiln` units are refused, and so is everything while /data/mods is read-only. A source that comes
    back (`enable`, `put_back`) must not make a unit another owner has. The source moves first, then `sync_fn()` runs
    the mods sync: if anything stops between the two, the next sync finishes the job.
    """
    action = str(req.get("action") or "").strip().lower()
    result: dict[str, Any] = {"ok": True, "action": action, "changed": False, "synced": False, "why": None}
    tmp_dir: Path | None = None
    try:
        if action not in ("put", "remove", "disable", "enable", "put_back"):
            raise ModChangeRefused("invalid", f"unknown mods_change action {action!r}")
        if not probe_writable(mods_dir):
            raise ModChangeRefused(WHY_READ_ONLY, "the host's mods folder (/data/mods) is read-only")

        if action in ("remove", "disable"):
            dest = req.get("dest")
            if isinstance(dest, str) and dest:
                owner = mod_owner(server_dir, mods_dir, state_dir, dest, environ)
                if owner["origin"] != ORIGIN_FOLDER:
                    raise ModChangeRefused(owner["why"] or owner["origin"], f"{owner['dest']} is not from the host's mods folder ({owner['origin']})")
                if owner["disabled"]:
                    if action == "disable":
                        raise ModChangeRefused("exists", f"{owner['dest']} is switched off already")
                    raise ModChangeRefused("not-found", f"{owner['dest']} is switched off; switch it on first")
                src_rel = _check_source_rel(owner["srcRel"])
                result["dest"] = owner["dest"]
            else:
                src_rel = _check_source_rel(str(req.get("src") or ""))
                unit = _manifest_entries(state_dir).get(src_rel)
                if unit is not None:
                    # the same owners as by `dest`: removing this source makes the sync delete its unit's copy
                    owner = mod_owner(server_dir, mods_dir, state_dir, unit, environ)
                    if owner["origin"] != ORIGIN_FOLDER:
                        raise ModChangeRefused(owner["why"] or owner["origin"], f"{unit} is not from the host's mods folder ({owner['origin']})")
                result["dest"] = unit
            src = mods_dir / src_rel
            if src.exists() or src.is_symlink():
                if action == "remove":
                    stamp, holder = _new_removed_dir(mods_dir)
                    _move(src, holder / src_rel)
                    result["removed"] = f"{stamp}/{src_rel}"
                else:
                    target = mods_dir / DISABLED_DIR / src_rel
                    if target.exists() or target.is_symlink():
                        stamp, holder = _new_removed_dir(mods_dir)
                        _move(target, holder / src_rel)
                        result["replaced"] = [f"{stamp}/{src_rel}"]
                    _move(src, target)
                    result["disabled"] = src_rel
                result["changed"] = True
            # a source already gone: the sync below removes its copy

        elif action == "enable":
            dest = req.get("dest")
            if not req.get("src") and isinstance(dest, str) and dest:
                off = disabled_units(mods_dir).get(safe_rel_path(dest))
                if off is None:
                    raise ModChangeRefused("not-found", f"{dest} is not switched off")
                src_rel = _check_source_rel(off)
            else:
                src_rel = _check_source_rel(str(req.get("src") or ""))
            held = mods_dir / DISABLED_DIR / src_rel
            if not (held.exists() or held.is_symlink()):
                raise ModChangeRefused("not-found", f"{src_rel} is not switched off")
            result["dest"] = _check_comes_back(server_dir, mods_dir, state_dir, held, src_rel, environ)
            _move(held, mods_dir / src_rel)
            _prune_empty(held.parent, mods_dir / DISABLED_DIR)
            result["changed"] = True
            result["src"] = src_rel

        elif action == "put_back":
            name = safe_rel_path(str(req.get("name") or ""))
            parts = name.split("/", 1)
            if len(parts) != 2:
                raise ModChangeRefused("invalid", f"{name}: expected <stamp>/<name> under {REMOVED_DIR}")
            src_rel = _check_source_rel(parts[1])
            kept = mods_dir / REMOVED_DIR / name
            if not (kept.exists() or kept.is_symlink()):
                raise ModChangeRefused("not-found", f"{name} is not in {REMOVED_DIR}")
            result["dest"] = _check_comes_back(server_dir, mods_dir, state_dir, kept, src_rel, environ)
            _move(kept, mods_dir / src_rel)
            _prune_empty(kept.parent, mods_dir / REMOVED_DIR)
            result["changed"] = True
            result["src"] = src_rel

        else:  # put
            name = str(req.get("name") or "")
            if "/" in name or not name or name.startswith("."):
                raise ModChangeRefused("invalid", f"{name!r}: a mod file name, without folders")
            safe_rel_path(name)
            if not name.lower().endswith(MOD_FILE_SUFFIXES):
                raise ModChangeRefused("invalid", f"{name}: a mod file is a .kiln, .zip or .dll")
            if uploads_dir is None or not isinstance(req.get("upload"), str):
                raise ModChangeRefused("invalid", "put needs the upload's file")
            upload = Path(str(req["upload"]))
            real_up = Path(_upload_path(upload, uploads_dir))
            size = real_up.stat().st_size if real_up.is_file() and not real_up.is_symlink() else 0
            free = _free_bytes(mods_dir)
            need = 2 * size + DISK_RESERVE + (_tree_bytes(save_dir) if save_dir is not None and save_dir.is_dir() else 0)
            if free < need:
                raise ModChangeRefused("disk-full", f"not enough free space: {need} bytes needed, {free} free",
                                       {"need": need, "free": free})
            _clean_stale_tmp(mods_dir)
            tmp_dir = mods_dir / f"{TMP_PREFIX}{secrets.token_hex(8)}"
            tmp_dir.mkdir(mode=0o755)
            staged = tmp_dir / name
            _copy_upload(upload, uploads_dir, staged)
            try:
                dest = source_dest(staged)
            except (ValueError, zipfile.BadZipFile) as exc:
                raise ModChangeRefused("invalid", f"{name}: {exc}") from exc
            if dest is None:
                raise ModChangeRefused("invalid", f"{name}: not a mod the server takes")
            result["dest"] = dest
            owner = mod_owner(server_dir, mods_dir, state_dir, dest, environ)
            if owner["origin"] in (ORIGIN_MODPACK, ORIGIN_KILNWARDEN, ORIGIN_KILN):
                raise ModChangeRefused(owner["origin"], f"{dest} belongs to the {owner['origin']}; it cannot be replaced")
            if owner["origin"] == ORIGIN_SERVER and owner["exists"]:
                # control-port.md section 8: a `server` unit with the same destination is replaced in place (the daemon)
                raise ModChangeRefused(ORIGIN_SERVER, f"{dest} is in the server folder, not from /data/mods; it is replaced there")
            # what this replaces moves aside first: (where it is, where it goes in .kiln-removed/<stamp>/)
            away: list[tuple[Path, str]] = []
            if (mods_dir / name).exists() or (mods_dir / name).is_symlink():
                away.append((mods_dir / name, name))
            if owner["origin"] == ORIGIN_FOLDER and owner["srcRel"]:
                s = _check_source_rel(str(owner["srcRel"]))
                p = mods_dir / DISABLED_DIR / s if owner["disabled"] else mods_dir / s
                if (p.exists() or p.is_symlink()) and all(q != p for q, _ in away):
                    away.append((p, s))
            asked = req.get("dest")
            if isinstance(asked, str) and asked and asked != dest:
                other = mod_owner(server_dir, mods_dir, state_dir, asked, environ)
                if other["origin"] == ORIGIN_FOLDER and not other["disabled"] and other["srcRel"]:
                    s = _check_source_rel(str(other["srcRel"]))
                    p = mods_dir / s
                    if (p.exists() or p.is_symlink()) and all(q != p for q, _ in away):
                        away.append((p, s))
            moved: list[tuple[Path, Path]] = []
            holder: Path | None = None
            try:
                if away:
                    stamp, holder = _new_removed_dir(mods_dir)
                    for p, s in away:
                        if (holder / s).exists():
                            raise ModChangeRefused("exists", f"{s} is in .kiln-removed/{stamp} already")
                        _move(p, holder / s)
                        moved.append((p, holder / s))
                    result["replaced"] = [f"{stamp}/{s}" for _, s in away]
                _move(staged, mods_dir / name)
            except BaseException:
                for back_to, now_at in reversed(moved):  # nothing half done: what moved aside comes back
                    try:
                        os.rename(now_at, back_to)
                    except OSError as exc:
                        log_warn(f"mods_change put: could not move {now_at} back to {back_to}: {exc}")
                    else:
                        _prune_empty(now_at.parent, holder)
                if holder is not None:
                    _prune_empty(holder, mods_dir / REMOVED_DIR)
                raise
            result["changed"] = True
            result["src"] = name
    except ModChangeRefused as exc:
        result.update({"ok": False, "why": exc.why, "error": str(exc), **({"detail": exc.detail} if exc.detail else {})})
        return result
    except ValueError as exc:  # a path or name safe_rel_path refuses
        result.update({"ok": False, "why": "invalid", "error": str(exc)})
        return result
    except OSError as exc:
        if exc.errno in (errno.ENOSPC, errno.EDQUOT):
            why = "disk-full"
        elif exc.errno in (errno.EROFS, errno.EACCES, errno.EPERM):
            why = WHY_READ_ONLY
        else:
            why = "io-error"
        result.update({"ok": False, "why": why, "error": f"{exc.strerror or exc}"})
        return result
    finally:
        if tmp_dir is not None:
            shutil.rmtree(tmp_dir, ignore_errors=True)

    try:
        sync_fn()
        result["synced"] = True
    except Exception as exc:  # the move is done: the next sync finishes it
        log_warn(f"mods_change {action}: the mods sync failed ({exc}); the next start finishes it")
        result["syncError"] = str(exc)
    if result["changed"]:
        result["message"] = "Takes effect at the next start of the server"
    return result
