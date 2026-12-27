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

# The DLL exports that tell a mod.json's engine (the launcher's Library goes by the same: crates/kiln-manage engines.rs
# GREENEYE_MOD_EXPORT, pe.rs EMF_MOD_EXPORT): a Greeneye Loader mod's DLL exports GreeneyeModStart, an EMF mod's
# emf_mod_load, a Kiln plugin's kiln_plugin_main. Both engines' mod.json may name a "dll"; only the DLL tells them apart.
GREENEYE_MOD_EXPORT = "GreeneyeModStart"
EMF_MOD_EXPORT = "emf_mod_load"
KILN_PLUGIN_EXPORT = "kiln_plugin_main"
# The entry points of the mods and plugins Kiln hosts (the launcher's engines.rs `detect_dll` takes a DLL with one for that
# engine's mod, never for a loader): a DLL that exports one is a mod, whatever text it carries (an EMF or shroudlink mod
# built by Greeneye's author names Greeneye too).
MOD_ENTRY_EXPORTS = frozenset({
    GREENEYE_MOD_EXPORT,
    EMF_MOD_EXPORT,
    KILN_PLUGIN_EXPORT,
    "enshwick_mod_abi", "enshwick_mod_query", "enshwick_mod_init",  # Enshwick
    "FlameStartRuntime",  # Flame
    "CreateModInstance",  # Shroudtopia
    "shroudlink_mod_v2", "shroudlink_mod_v1",  # shroudlink
})
MAX_DLL_READ = 64 * 1024 * 1024  # a mod DLL larger than this is not read for its exports
MAX_MANIFEST_READ = 1024 * 1024
# The manifests that make a folder a mod of its own (a package root with one of these is never a game-folder layout).
MOD_MANIFESTS = (
    "kiln.mod.json",
    "kiln.native.json",
    "native.json",
    "pack.toml",
    "mod.json",
    "init.lua",
    "flame.json",
    "shroudtopia.json",
)
# The manifests of engines whose folders may also hold a mod.json (Shrouded Engine Tweaks, Flame, Shroudtopia): such a
# folder's `main` is that engine's, never an EMF Lua mod's.
OTHER_ENGINE_MANIFESTS = ("init.lua", "flame.json", "shroudtopia.json")
# A game-folder package's parts: the server's own mod folders, as ALLOWED_MOD_ROOTS (where the sync may write).
LAYOUT_ROOTS = ALLOWED_MOD_ROOTS
GREENEYE_LOADER_WHY = "Greeneye Loader, Greeneye's own loader: not installed, Kiln runs Greeneye mods itself (kiln-greeneye)"
CLIENT_ONLY_WHY = "made for the game client only: a dedicated server does not run it"


def pe_exports(data: bytes) -> set[str] | None:
    """The names a PE image (a DLL) exports, read from its export directory. None: `data` is no PE image, or one whose
    export directory cannot be read. Nothing is loaded or run."""

    def u16(o: int) -> int:
        if o < 0 or o + 2 > len(data):
            raise ValueError("outside the file")
        return int.from_bytes(data[o:o + 2], "little")

    def u32(o: int) -> int:
        if o < 0 or o + 4 > len(data):
            raise ValueError("outside the file")
        return int.from_bytes(data[o:o + 4], "little")

    try:
        if data[:2] != b"MZ":
            return None
        pe = u32(0x3C)
        if data[pe:pe + 4] != b"PE\0\0":
            return None
        coff = pe + 4
        n_sections, opt_size = u16(coff + 2), u16(coff + 16)
        opt = coff + 20
        magic = u16(opt)
        if magic == 0x20B:  # PE32+
            count_at, dirs = opt + 108, opt + 112
        elif magic == 0x10B:  # PE32
            count_at, dirs = opt + 92, opt + 96
        else:
            return None
        if u32(count_at) < 1:
            return set()
        export_rva = u32(dirs)
        if not export_rva:
            return set()
        spans = []
        for i in range(min(n_sections, 96)):
            s = opt + opt_size + 40 * i
            spans.append((u32(s + 12), max(u32(s + 8), u32(s + 16)), u32(s + 20)))

        def at(rva: int) -> int:
            for va, size, raw in spans:
                if va <= rva < va + size:
                    return raw + (rva - va)
            raise ValueError("an address outside the sections")

        d = at(export_rva)
        count = min(u32(d + 24), 65536)
        names = at(u32(d + 32)) if count else 0
        out: set[str] = set()
        for i in range(count):
            p = at(u32(names + 4 * i))
            end = data.find(b"\0", p, p + 1024)
            if p >= len(data) or end < 0:
                raise ValueError("an export name without its end")
            out.add(data[p:end].decode("ascii", "replace"))
        return out
    except ValueError:
        return None


def is_greeneye_loader(data: bytes) -> bool:
    """Greeneye Loader itself (dbgcore.dll, or its other proxy names: umpdc.dll, cfgmgr32.dll, dinput8.dll on Linux): a
    DLL naming Greeneye that exports no mod's or plugin's entry point (MOD_ENTRY_EXPORTS: not a Greeneye mod, not
    kiln-greeneye, which exports kiln_plugin_main, not another engine's mod). The launcher tells it by the same text
    (engines.rs, Greeneye's row: "greeneye"). Kiln runs Greeneye mods itself, and its core loads every DLL in
    kiln/plugins before it looks for kiln_plugin_main, so the sync never places this one there: it would start a second
    loader in the server."""
    exports = pe_exports(data)
    if exports is None or exports & MOD_ENTRY_EXPORTS:
        return False
    return b"greeneye" in data.lower()


def _json_doc(data: bytes | None) -> dict[str, Any] | None:
    if data is None:
        return None
    try:
        text = data.decode("utf-8-sig")
        try:
            doc = json.loads(text)
        except json.JSONDecodeError:
            # kiln-emf accepts comments in mod.json. Preserve quoted strings, including URLs.
            tokens = r'"(?:[^"\\]|\\.)*"|//[^\r\n]*|/\*.*?\*/'
            doc = json.loads(re.sub(tokens, lambda m: " " if m[0].startswith("/") else m[0], text, flags=re.S))
    except Exception:
        return None
    return doc if isinstance(doc, dict) else None


def mod_json_dll(doc: dict[str, Any]) -> str | None:
    """The DLL a mod.json names, relative to its folder: its "dll", else "<id>.dll" (Greeneye Loader's and EMF's own
    default). None: no safe relative name."""
    dll = doc.get("dll")
    if isinstance(dll, str) and dll.strip():
        name = dll.strip().replace("\\", "/")
    else:
        mod_id = doc.get("id")
        if not isinstance(mod_id, str) or not mod_id.strip():
            return None
        name = f"{mod_id.strip()}.dll"
    try:
        return safe_rel_path(name)
    except ValueError:
        return None


def _read_capped(path: Path, cap: int) -> bytes | None:
    try:
        if path.is_symlink() or not path.is_file() or path.stat().st_size > cap:
            return None
        return path.read_bytes()
    except OSError:
        return None


def _zip_reader(zip_path: Path) -> Any:
    """`read(rel, cap)` -> the bytes of one entry of a checked zip (None: no such file, or larger than `cap`). A name no
    entry has exactly is matched whatever its case, as Windows, Wine and the loaders find a mod.json's DLL (the check
    refuses two entries that differ only in case)."""
    sizes = {rel: info.file_size for info, rel in inspect_zip_entries(zip_path)}
    folded = {rel.casefold(): rel for rel in sizes}

    def read(rel: str, cap: int) -> bytes | None:
        real = rel if rel in sizes else folded.get(rel.casefold())
        if real is None or sizes[real] > cap:
            return None
        with zipfile.ZipFile(zip_path, "r") as zf:
            return zf.read(real)

    return read


def _folder_reader(folder: Path) -> Any:
    """`read(rel, cap)` -> the bytes of a file of a folder source (None: none, a link, or larger than `cap`), each part of
    `rel` matched whatever its case when no file has it exactly, as `_zip_reader`."""

    def read(rel: str, cap: int) -> bytes | None:
        at = folder
        for part in rel.split("/"):
            if not (at / part).exists():
                try:
                    same = sorted(n for n in os.listdir(at) if n.casefold() == part.casefold())
                except OSError:
                    return None
                if not same:
                    return None
                part = same[0]
            at = at / part
            if at.is_symlink():
                return None
        return _read_capped(at, cap)

    return read


def _folder_files(folder: Path) -> list[str]:
    """The files of a folder source as the sync copies them (dot names left out), relative and with `/`."""
    out: list[str] = []
    for dirpath, dirnames, filenames in os.walk(folder, followlinks=False):
        dirnames[:] = sorted(d for d in dirnames if not d.startswith("."))
        rel = Path(dirpath).relative_to(folder).as_posix()
        for name in sorted(filenames):
            if name.startswith(".") or name in ("Thumbs.db", "desktop.ini"):
                continue
            out.append(name if rel == "." else f"{rel}/{name}")
    return out


def _client_only(root: str, top: set[str], read: Any, inner: str) -> bool:
    """Whether a part of a game-folder package says it is for the game client only, by its own manifest: a Kiln mod's
    kiln.mod.json or a native mod's native.json `"side": "client"`, a Greeneye mod's mod.json `side` other than "both"
    or "server" (Greeneye Loader's default is "client"; kiln-greeneye skips such a mod on a server)."""
    names = {
        "kiln/mods/": ("kiln.mod.json",),
        "kiln/native/": ("kiln.native.json", "native.json"),
        "greeneye/": ("mod.json",),
        "emf/mods/": ("mod.json",),
    }.get(root, ())
    for name in names:
        if name not in top:
            continue
        doc = _json_doc(read(f"{inner}/{name}", MAX_MANIFEST_READ))
        if doc is None:
            return False
        side = str(doc.get("side") or "").strip().lower()
        return side not in ("both", "server") if root == "greeneye/" else side == "client"
    return False


def game_layout(rels: list[str], read: Any) -> tuple[str, list[tuple[str, str, str]], list[str], str | None] | None:
    """A package laid out as the game folder (Greeneye's "Universal" zips: `dbgcore.dll`, `greeneye/<id>/`,
    `kiln/mods/<id>-controls/`, readmes): one with a Greeneye mod folder (`greeneye/<folder>/mod.json`) at its root or
    below its one top folder, and no mod manifest of its own there. Its parts go where its paths say, each a unit of its
    own: every mod folder in the server's mod folders (LAYOUT_ROOTS; a folder with a mod manifest or a DLL at its top),
    and Kiln packages (`kiln/mods/*.kiln`) and plugin DLLs (`kiln/plugins/*.dll`). Left out: parts made for the game
    client only (`_client_only`), Greeneye Loader (`is_greeneye_loader`: Kiln runs Greeneye mods itself, so no second
    loader goes on the server) and every other file (readmes, examples), which stay in the source.

    `rels`: the package's files; `read(rel, cap)` their bytes. Returns (the package folder that stands for the game
    folder, "" or "<top>/"; [(unit, its path in the package, "tree" | "file")]; what is left out, for the log; why
    nothing is installed when no unit is left, else None). None: no game-folder package."""
    bases = [""]
    tops = {r.split("/", 1)[0] for r in rels}
    if len(tops) == 1 and all("/" in r for r in rels):
        bases.append(f"{next(iter(tops))}/")
    for base in bases:
        sub = [r[len(base):] for r in rels if r.startswith(base)]
        if any(r in MOD_MANIFESTS for r in sub):
            continue  # a mod of its own at this level
        if not any(r.endswith("/mod.json") and ((r.startswith("greeneye/") and r.count("/") == 2)
                   or (r.startswith("emf/mods/") and r.count("/") == 3)) for r in sub):
            continue
        present = set(sub)
        units: list[tuple[str, str, str]] = []
        left_out: list[str] = []
        covered: set[str] = set()
        client_only: list[str] = []
        for root in LAYOUT_ROOTS:
            names = sorted({r[len(root):].split("/", 1)[0] for r in sub if r.startswith(root) and len(r) > len(root)})
            for name in names:
                inner = f"{root}{name}"
                files = [r for r in sub if r.startswith(f"{inner}/")]
                if files:
                    top = {f[len(inner) + 1:] for f in files if "/" not in f[len(inner) + 1:]}
                    if not (top & set(MOD_MANIFESTS)) and not any(t.lower().endswith(".dll") for t in top):
                        continue  # not a mod folder: one of the "other files"
                    covered.update(files)
                    if _client_only(root, top, lambda rel, cap: read(base + rel, cap), inner):
                        client_only.append(inner)
                        continue
                    units.append((safe_rel_path(inner), base + inner, "tree"))
                elif inner in present:
                    low = name.lower()
                    if not ((root == "kiln/mods/" and low.endswith(".kiln"))
                            or (root in ("kiln/plugins/", "shroudlink_mods/") and low.endswith(".dll"))):
                        continue
                    covered.add(inner)
                    if low.endswith(".dll") and is_greeneye_loader(read(base + inner, MAX_DLL_READ) or b""):
                        left_out.append(f"{inner} ({GREENEYE_LOADER_WHY})")
                        continue
                    units.append((safe_rel_path(inner), base + inner, "file"))
        if client_only:
            left_out.append(f"{', '.join(client_only)} ({CLIENT_ONLY_WHY})")
        others: list[str] = []
        for r in sub:
            if r in covered:
                continue
            if "/" not in r and r.lower().endswith(".dll") and is_greeneye_loader(read(base + r, MAX_DLL_READ) or b""):
                left_out.append(f"{r} ({GREENEYE_LOADER_WHY})")
            else:
                others.append(r)
        if others:
            shown = ", ".join(others[:4]) + (", ..." if len(others) > 4 else "")
            left_out.append(f"{len(others)} other file{'s' if len(others) != 1 else ''} ({shown}), kept in the source only")
        none_why = None
        if not units:
            none_why = f"{CLIENT_ONLY_WHY} ({', '.join(client_only)})" if client_only else "no mod folder in its game-folder layout"
        return base, units, left_out, none_why
    return None


def _zip_game_layout(zip_path: Path) -> tuple[str, list[tuple[str, str, str]], list[str], str | None] | None:
    return game_layout([rel for _, rel in inspect_zip_entries(zip_path)], _zip_reader(zip_path))


def _folder_game_layout(folder: Path) -> tuple[str, list[tuple[str, str, str]], list[str], str | None] | None:
    return game_layout(_folder_files(folder), _folder_reader(folder))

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


def _classify_mod_json(
    mod_json_bytes: bytes,
    has_native_plugin_ini: bool = False,
    read: Any = None,
    other_manifest: bool = False,
) -> str:
    """Return destination root ('greeneye', 'emf/mods', 'kiln/eml/mods', or 'mods') from a mod.json. `read(rel, cap)`
    reads a file of the mod's folder: the DLL the mod.json names decides first (GreeneyeModStart: Greeneye Loader's,
    whose plugin reads `greeneye/`; emf_mod_load: EMF's, `emf/mods/`), as in the launcher's Library. `other_manifest`:
    the folder also has another engine's manifest (init.lua, flame.json, shroudtopia.json), so a `main` names no EMF
    Lua mod."""
    doc = _json_doc(mod_json_bytes)
    if doc is None:
        return "mods"
    dll = mod_json_dll(doc) if read is not None else None
    exports = pe_exports(read(dll, MAX_DLL_READ) or b"") if dll is not None else None
    if exports and GREENEYE_MOD_EXPORT in exports:
        return "greeneye"
    if exports and EMF_MOD_EXPORT in exports:
        return "emf/mods"
    loader = str(doc.get("loader") or doc.get("engine") or "").strip().lower()
    if loader == "greeneye":
        return "greeneye"
    emf = doc.get("emf")
    # EMF's own manifest key is "emf", the lowest EMF API version the mod needs (EMF src/core/manifest.cpp)
    if loader == "emf" or "emfVersion" in doc or (isinstance(emf, int) and not isinstance(emf, bool)):
        return "emf/mods"
    if loader == "eml" or has_native_plugin_ini or "entryAssembly" in doc:
        return "kiln/eml/mods"
    # an EMF Lua mod: "main" a .lua file and no "dll" (EMF refuses both); EMF's lua mod runs it from emf/mods (the
    # launcher's emf_lua_manifest). A folder with another engine's manifest stays that engine's.
    main = doc.get("main")
    if isinstance(main, str) and main.strip().lower().endswith(".lua") and "dll" not in doc and not other_manifest:
        return "emf/mods"
    return "mods"


def _has_mod_manifest(folder: Path) -> bool:
    return any((folder / name).is_file() for name in MOD_MANIFESTS)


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
            read=_folder_reader(folder),
            other_manifest=any((folder / n).is_file() for n in OTHER_ENGINE_MANIFESTS),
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
        zread = _zip_reader(zip_path)
        root = _classify_mod_json(
            mod_bytes,
            has_native_plugin_ini=("native-plugin.ini" in norm_set),
            read=lambda rel, cap: zread(f"{strip_prefix}/{rel}" if strip_prefix else rel, cap),
            other_manifest=any(n in norm_set for n in OTHER_ENGINE_MANIFESTS),
        )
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


# Game paths a kind folder in /data/mods may hold as the game folder has them (a game-folder package unpacked into
# /data/mods: kiln/mods/<name>, kiln/native/<name>, kiln/plugins/<name>, emf/mods/<name>, ember/mods/<name>): each
# names the kind of what is in it, as its own kind folder does.
NESTED_KIND_ROOTS = frozenset(
    r for r in ALLOWED_MOD_ROOTS if r.count("/") == 2 and r.split("/", 1)[0] in EXPLICIT_KIND_SUBDIRS
)
# Bump when the sync places a source somewhere else than before: `mods_in_sync` is then false until the next sync,
# which moves what an older image placed.
SYNC_RULES = 3


def mod_sources(base: Path, strict: bool = True) -> list[tuple[str, Path, str | None]]:
    """The sources in /data/mods (or in its .kiln-disabled): (path relative to `base`, path, explicit root). A source
    is `<name>`, `<kind folder>/<name>`, or in a kind folder the game folder's own mod folder (`kiln/mods/<name>` and
    the other NESTED_KIND_ROOTS). Dot names are left out. `strict`: a name safe_rel_path refuses raises (the sync);
    else such names and links are left out."""
    out: list[tuple[str, Path, str | None]] = []

    def take(rel: str, path: Path, root: str | None) -> None:
        if not strict:
            if path.is_symlink():
                return
            try:
                safe_rel_path(rel)
            except ValueError:
                return
        else:
            safe_rel_path(rel)
        out.append((rel, path, root))

    for item in sorted(base.iterdir(), key=lambda p: p.name):
        if item.name.startswith(".") or (not strict and item.is_symlink()):
            continue
        kind = item.name.lower()
        if not (item.is_dir() and kind in EXPLICIT_KIND_SUBDIRS and not _has_mod_manifest(item)):
            take(item.name, item, None)
            continue
        for sub in sorted(item.iterdir(), key=lambda p: p.name):
            if sub.name.startswith(".") or (not strict and sub.is_symlink()):
                continue
            nested = f"{kind}/{sub.name.lower()}"
            if sub.is_dir() and f"{nested}/" in NESTED_KIND_ROOTS and not _has_mod_manifest(sub):
                for leaf in sorted(sub.iterdir(), key=lambda p: p.name):
                    if not leaf.name.startswith("."):
                        take(f"{item.name}/{sub.name}/{leaf.name}", leaf, nested)
                continue
            take(f"{item.name}/{sub.name}", sub, EXPLICIT_KIND_SUBDIRS[kind])
    return out


def mods_signature(mods_dir: Path, protected: set[str] | None = None) -> str:
    """What the sync of /data/mods depends on, cheaply: every name, size and change time under it (dot names left out,
    as the sync skips them), the units it must not touch and SYNC_RULES. Files are not read."""
    h = hashlib.sha256()
    h.update(f"rules:{SYNC_RULES}\n".encode("utf-8"))
    for dest in sorted(protected or ()):
        h.update(f"protected:{dest}\n".encode("utf-8"))
    if not mods_dir.is_dir():
        h.update(b"none\n")
        return h.hexdigest()
    for dirpath, dirnames, filenames in os.walk(mods_dir, followlinks=False):
        dirnames[:] = sorted(d for d in dirnames if not d.startswith("."))
        rel = Path(dirpath).relative_to(mods_dir).as_posix()
        h.update(f"dir:{rel}\n".encode("utf-8", "surrogateescape"))
        # a link to a folder is listed with the folders and never walked: it counts by its name and target (the sync
        # refuses it, so it is a change all the same)
        for name in dirnames:
            link = os.path.join(dirpath, name)
            if os.path.islink(link):
                try:
                    target = os.readlink(link)
                except OSError:
                    target = ""
                h.update(f"link:{rel}/{name}:{target}\n".encode("utf-8", "surrogateescape"))
        for name in sorted(filenames):
            if name.startswith("."):
                continue
            try:
                st = os.lstat(os.path.join(dirpath, name))
            except OSError:
                continue
            h.update(f"{rel}/{name}:{st.st_size}:{st.st_mtime_ns}:{stat.S_IFMT(st.st_mode)}\n".encode("utf-8", "surrogateescape"))
    return h.hexdigest()


def _entry_dests(entry: Any) -> list[str]:
    """The units a manifest entry placed: its `destRels` (a game-folder package's parts), else its `destRel`."""
    if not isinstance(entry, dict):
        return []
    many = entry.get("destRels")
    if isinstance(many, list) and many and all(isinstance(d, str) and d for d in many):
        return [str(d) for d in many]
    one = entry.get("destRel")
    return [one] if isinstance(one, str) and one else []


def _manifest_entry(fp: str, dests: list[str]) -> dict[str, Any]:
    entry: dict[str, Any] = {"fingerprint": fp, "destRel": dests[0]}
    if len(dests) > 1:
        entry["destRels"] = list(dests)
    return entry


def _placed(server_dir: Path, prev: Any, fp: str, dests: list[tuple[str, bool]]) -> bool:
    """Whether the manifest's entry for a source placed these units (rel, is a folder) from this fingerprint, and they
    are all still there."""
    if not isinstance(prev, dict) or prev.get("fingerprint") != fp or _entry_dests(prev) != [d for d, _ in dests]:
        return False
    return all((server_dir / d).is_dir() if tree else (server_dir / d).is_file() for d, tree in dests)


def _write_package_file(dst_path: Path, data: bytes) -> None:
    """Writes a file the sync took out of a package; a `.kiln` is checked as an archive first."""
    dst_path.parent.mkdir(parents=True, exist_ok=True)
    if dst_path.name.lower().endswith(".kiln"):
        with tempfile.NamedTemporaryFile(suffix=".kiln", dir=str(dst_path.parent)) as tmp_kiln:
            tmp_kiln.write(data)
            tmp_kiln.flush()
            inspect_zip_entries(Path(tmp_kiln.name))
    write_bytes_atomic(dst_path, data, mode=0o644)


EMF_ID_RE = re.compile(r"^[a-z0-9_.-]{1,48}$")
MAX_EMF_INI_BYTES = 1024 * 1024


def _ensure_emf_server_enabled_bytes(raw: bytes | None, mod_id: str) -> bytes | None:
    """Ensure `[<mod_id>] enabled=1` in `<server>/kiln/config/emf/<mod_id>.ini` when an EMF mod's mod.json defaults to
    `"enabled": false`. Any existing `enabled` key in the first matching section (case-insensitive, as kiln-emf reads
    it) stays untouched; every other byte (BOM, UTF-16LE, ANSI bytes, comments, line endings, other sections) stays
    byte for byte. UTF-16BE is left untouched."""
    if raw is None:
        return f"[{mod_id}]\nenabled=1\n".encode("utf-8")
    if raw.startswith(b"\xfe\xff"):
        return None
    if raw.startswith(b"\xff\xfe"):
        bom = raw[:2]
        body = raw[2:]
        even = len(body) - (len(body) % 2)
        tail = body[even:]
        units = [int.from_bytes(body[i:i + 2], "little") for i in range(0, even, 2)]
        wide = True
    elif raw.startswith(b"\xef\xbb\xbf"):
        bom = raw[:3]
        tail = b""
        units = list(raw[3:])
        wide = False
    else:
        bom = b""
        tail = b""
        units = list(raw)
        wide = False

    def trim(start: int, stop: int) -> tuple[int, int]:
        while start < stop and units[start] in (0x20, 0x09, 0x0D):
            start += 1
        while stop > start and units[stop - 1] in (0x20, 0x09, 0x0D):
            stop -= 1
        return start, stop

    def ascii_eq(start: int, stop: int, s: str) -> bool:
        if stop - start != len(s):
            return False
        for u, ch in zip(units[start:stop], s.encode("ascii")):
            if u >= 128 or bytes([u]).lower() != bytes([ch]).lower():
                return False
        return True

    at = 0
    inside = False
    section_end: int | None = None
    n = len(units)
    while at < n:
        try:
            stop = units.index(0x0A, at)
            end = stop + 1
        except ValueError:
            stop = n
            end = n
        ls, le = trim(at, stop)
        at = end
        if ls >= le or units[ls] in (ord(";"), ord("#")):
            continue
        if units[ls] == ord("["):
            if inside:
                break
            try:
                close = units.index(ord("]"), ls, le)
            except ValueError:
                close = le
            ns, ne = trim(ls + 1, close)
            if ascii_eq(ns, ne, mod_id):
                inside = True
                section_end = end
        elif inside:
            try:
                eq = units.index(ord("="), ls, le)
            except ValueError:
                continue
            ks, ke = trim(ls, eq)
            if ascii_eq(ks, ke, "enabled"):
                return None

    try:
        first_nl = units.index(0x0A)
        eol = [0x0D, 0x0A] if first_nl > 0 and units[first_nl - 1] == 0x0D else [0x0A]
    except ValueError:
        eol = [0x0A]

    def units_of(s: str) -> list[int]:
        if wide:
            b = s.encode("utf-16-le")
            return [int.from_bytes(b[i:i + 2], "little") for i in range(0, len(b), 2)]
        return list(s.encode("ascii"))

    kv = units_of("enabled=1") + eol
    if section_end is not None:
        ins = kv if section_end > 0 and units[section_end - 1] == 0x0A else eol + kv
        units[section_end:section_end] = ins
    else:
        if units and units[-1] != 0x0A:
            units.extend(eol)
        units.extend(units_of(f"[{mod_id}]") + eol + kv)

    if wide:
        out = bom + b"".join(u.to_bytes(2, "little") for u in units) + tail
    else:
        out = bom + bytes(units) + tail
    return out


def _check_emf_path(server: Path, path: Path) -> None:
    """Refuse links and aliases that would give Wine a second spelling of the same path."""
    parent = server
    for part in path.relative_to(server).parts:
        child = parent / part
        if child.is_symlink():
            raise ValueError(f"{child}: a linked EMF path")
        if not child.exists():
            if any(p.name.rstrip(". ").casefold() == part.casefold() for p in parent.iterdir()):
                raise ValueError(f"{child}: another spelling exists on the server")
            return
        parent = child


def _ensure_emf_server_enabled(server_dir: Path, mod_dir: Path) -> None:
    """Write `enabled=1` in `<server>/kiln/config/emf/<id>.ini` for a placed default-off EMF mod."""
    manifest = mod_dir / "mod.json"
    if not manifest.is_file() or manifest.is_symlink():
        return
    doc = _json_doc(_read_capped(manifest, MAX_MANIFEST_READ))
    if doc is None or doc.get("enabled") is not False:
        return
    raw_id = doc.get("id")
    if not isinstance(raw_id, str):
        return
    mod_id = raw_id.lower()
    if not EMF_ID_RE.fullmatch(mod_id) or mod_id.startswith(".") or mod_id.endswith(".") or mod_id == "emf_core":
        return
    safe_rel_path(f"{mod_id}.ini")
    cfg_dir = server_dir / "kiln" / "config" / "emf"
    ini_path = cfg_dir / f"{mod_id}.ini"
    after = None
    mode = 0o644
    # Leave a standalone switch for kiln-emf's one-time import. If only the old settings
    # exist, use them as the initial contents instead of masking them with a blank file.
    for file in (ini_path, server_dir / "emf/config" / ini_path.name):
        _check_emf_path(server_dir, file)
        try:
            meta = file.stat()
        except FileNotFoundError:
            continue
        if not stat.S_ISREG(meta.st_mode) or meta.st_size > MAX_EMF_INI_BYTES:
            return
        edit = _ensure_emf_server_enabled_bytes(file.read_bytes(), mod_id)
        if edit is None:
            return
        if after is None:
            after = edit
            mode = meta.st_mode & 0o777
    if after is None:
        after = _ensure_emf_server_enabled_bytes(None, mod_id)
        assert after is not None
    cfg_dir.mkdir(parents=True, exist_ok=True)
    write_bytes_atomic(ini_path, after, mode=mode)


def _emf_digest(path: Path) -> str:
    """Hash the actual copy, including extra files, before replacing or removing an EMF unit."""
    if path.is_symlink():
        raise ValueError(f"{path}: a link")
    if path.is_file():
        return "file:" + sha256_file(path)
    if not path.is_dir():
        raise ValueError(f"{path}: not a regular mod folder")
    digest = hashlib.sha256()
    for child in sorted(path.iterdir()):
        digest.update(os.fsencode(child.name) + b"\0" + _emf_digest(child).encode("ascii"))
    return "dir:" + digest.hexdigest()


def _emf_target(server: Path, unit: str, receipts: dict[str, str]) -> Path:
    target = server / _assert_allowed_mod_dest(unit)
    _check_emf_path(server, target)
    if len(Path(unit).parts) != 3:
        raise ValueError(f"{unit}: not a plain EMF destination")
    if target.exists() and (unit not in receipts or _emf_digest(target) != receipts[unit]):
        raise ValueError(f"{unit}: placed by hand or changed on the server")
    return target


def _emf_identity(path: Path) -> str:
    if path.is_symlink():
        raise ValueError(f"{path}: a link")
    if path.is_file():
        return path.stem.casefold() if path.suffix.lower() == ".dll" else ""
    manifest = path / "mod.json"
    _check_emf_path(path, manifest)
    doc = _json_doc(_read_capped(manifest, MAX_MANIFEST_READ)) or {}
    return str(doc.get("id") or path.name).casefold()


def _place_emf(server: Path, src: Path, unit: str, inner: str, tree: bool, receipts: dict[str, str]) -> str:
    target = _emf_target(server, unit, receipts)
    with tempfile.TemporaryDirectory(dir=server, prefix=".kiln-emf-") as staging:
        new = Path(staging) / target.name
        if not tree:
            write_bytes_atomic(new, src.read_bytes())
        elif src.is_file():
            extract_zip_safely(src, new, strip_prefix=inner)
        else:
            copy_tree_no_links(src / inner, new)
        mid = _emf_identity(new)
        if mid == "emf_core":
            raise ValueError(f"{unit}: reserved EMF settings name")
        for root in (target.parent, server / "kiln/disabled/emf"):
            _check_emf_path(server, root)
            if root.is_dir():
                for other in root.iterdir():
                    if other != target and (other.name.casefold() == target.name.casefold() or (mid and _emf_identity(other) == mid)):
                        raise ValueError(f"{unit}: the same EMF mod is already in {other.name}")
        digest = _emf_digest(new)
        target.parent.mkdir(parents=True, exist_ok=True)
        old = server / f".kiln-emf-old-{secrets.token_hex(8)}"
        if target.exists():
            _emf_target(server, unit, receipts).rename(old)
        try:
            new.rename(target)
            if tree:
                _ensure_emf_server_enabled(server, target)
        except Exception:
            if not new.exists():
                target.rename(new)
            if old.exists():
                old.rename(target)
            raise
        if old.is_dir():
            shutil.rmtree(old, ignore_errors=True)
        elif old.is_file():
            old.unlink()
        return digest


def _place_layout(
    server_dir: Path,
    src_path: Path,
    units: list[tuple[str, str, str]],
) -> None:
    """Places a game-folder package's units (`game_layout`) in the server, each where its path in the package says."""
    is_zip = src_path.is_file()
    for unit, path, how in units:
        dst_path = server_dir / _assert_allowed_mod_dest(unit)
        if how == "tree":
            if is_zip:
                extract_zip_safely(src_path, dst_path, strip_prefix=path)
            else:
                copy_tree_no_links(src_path / path, dst_path)
        elif is_zip:
            with zipfile.ZipFile(src_path, "r") as zf:
                _write_package_file(dst_path, zf.read(path))
        else:
            _write_package_file(dst_path, (src_path / path).read_bytes())


def _source_plan(src_path: Path, explicit_root: str | None) -> tuple[str, Any]:
    """How the sync places one /data/mods source:
    - ("layout", (units, left_out)): a game-folder package (`game_layout`), units [(unit, path, "tree" | "file")];
    - ("file", (unit, path in the zip or None)): one file (a .kiln, a .dll, or one taken out of a zip);
    - ("zip", (unit, strip_prefix)): a zip extracted into a folder;
    - ("dir", unit): a folder copied;
    - ("skip", why): not placed.
    Raises ValueError for an archive the sync refuses."""
    name = src_path.name
    low = name.lower()
    if src_path.is_file():
        if low.endswith(".kiln"):
            inspect_zip_entries(src_path)
            return ("file", (_assert_allowed_mod_dest(f"{explicit_root or 'kiln/mods'}/{name}"), None))
        if low.endswith(".dll"):
            if src_path.stat().st_size <= MAX_DLL_READ and is_greeneye_loader(src_path.read_bytes()):
                return ("skip", GREENEYE_LOADER_WHY)
            return ("file", (_assert_allowed_mod_dest(f"{explicit_root or 'kiln/plugins'}/{name}"), None))
        if low.endswith(".zip"):
            layout = _zip_game_layout(src_path)
            if layout is not None:
                _base, units, left_out, none_why = layout
                if none_why is not None:
                    return ("skip", none_why)
                return ("layout", (units, left_out))
            mode, strip_prefix, dest_name = _detect_zip_layout(src_path, explicit_root)
            if mode == "kiln_pkg":
                return ("file", (_assert_allowed_mod_dest(f"kiln/mods/{dest_name}"), strip_prefix))
            if mode == "dll_plugin":
                data = _zip_reader(src_path)(strip_prefix, MAX_DLL_READ)
                if data is not None and is_greeneye_loader(data):
                    return ("skip", GREENEYE_LOADER_WHY)
                return ("file", (_assert_allowed_mod_dest(f"kiln/plugins/{dest_name}"), strip_prefix))
            if mode == "emf/mods":
                mod_rel = f"{strip_prefix}/mod.json" if strip_prefix else "mod.json"
                doc = _json_doc(_zip_reader(src_path)(mod_rel, MAX_MANIFEST_READ))
                if doc is not None and str(doc.get("side") or "").strip().lower() == "client":
                    return ("skip", CLIENT_ONLY_WHY)
            return ("zip", (_assert_allowed_mod_dest(f"{mode}/{dest_name}"), strip_prefix))
        return ("skip", "unsupported file extension")
    if src_path.is_dir():
        layout = _folder_game_layout(src_path)
        if layout is not None:
            _base, units, left_out, none_why = layout
            if none_why is not None:
                return ("skip", none_why)
            return ("layout", (units, left_out))
        root = _classify_folder(src_path, explicit_root)
        if root is None:
            return ("skip", "no recognized mod manifest")
        if root == "emf/mods" and (src_path / "mod.json").is_file():
            doc = _json_doc(_folder_reader(src_path)("mod.json", MAX_MANIFEST_READ))
            if doc is not None and str(doc.get("side") or "").strip().lower() == "client":
                return ("skip", CLIENT_ONLY_WHY)
        return ("dir", _assert_allowed_mod_dest(f"{root}/{name}"))
    return ("skip", "not a file or folder")


def _plan_units(plan: tuple[str, Any]) -> list[str]:
    kind, what = plan
    if kind == "layout":
        return [u for u, _p, _h in what[0]]
    if kind in ("file", "zip"):
        return [what[0]]
    if kind == "dir":
        return [what]
    return []


def sync_mods_directory(
    server_dir: Path,
    mods_dir: Path,
    state_dir: Path,
    protected_dests: set[str] | None = None,
    running: bool = False,
) -> dict[str, Any]:
    """Sync /data/mods/ entries safely into /data/server/, tracking removals via manifest.

    A source becomes one unit in the server, or several: a game-folder package (`game_layout`, Greeneye's "Universal"
    zips) places each of its mod folders where its path says (its manifest entry lists them in `destRels`). The
    manifest also keeps `sourcesSig` (`mods_signature`, taken before the sources are read) for `mods_in_sync`."""
    manifest_path = state_dir / "mods-sync-manifest.json"
    prev_doc = read_json_optional(manifest_path) or {}
    prev_entries: dict[str, dict[str, Any]] = prev_doc.get("entries", {}) if isinstance(prev_doc, dict) else {}
    if not isinstance(prev_entries, dict):
        prev_entries = {}
    protected = protected_dests or set()
    sources_sig = mods_signature(mods_dir, protected)
    receipts = {u: h for row in prev_entries.values() if isinstance(row, dict) and isinstance(row.get("emfCopies"), dict)
                for u, h in row["emfCopies"].items() if u in _entry_dests(row)}

    def remove_unit(rel_dst: str, why: str) -> bool:
        try:
            _assert_allowed_mod_dest(rel_dst)
        except ValueError:
            return False
        target = server_dir / rel_dst
        if rel_dst.startswith("emf/mods/"):
            try:
                _emf_target(server_dir, rel_dst, receipts)
            except (ValueError, OSError) as exc:
                log_warn(f"Keeping {rel_dst}: {exc}")
                return False
        if target.is_dir() and not target.is_symlink():
            shutil.rmtree(target)
        elif target.is_file() or target.is_symlink():
            target.unlink()
        else:
            return False
        log_info(f"Removed {rel_dst} ({why})")
        return True

    if mods_dir.exists():
        refuse_symlinks_tree(mods_dir)

    new_entries: dict[str, dict[str, Any]] = {}
    synced: list[str] = []
    skipped: list[str] = []
    left_out_all: list[str] = []
    keep_emf: set[str] = set()
    deferred: set[str] = set()

    def defer(src: str) -> None:
        if src in prev_entries:
            new_entries[src] = prev_entries[src]
        if src not in deferred:
            deferred.add(src)
            skipped.append(f"{src}: EMF changes wait for the server to stop")

    for rel_src, src_path, explicit_root in (mod_sources(mods_dir) if mods_dir.exists() else []):
        try:
            plan = _source_plan(src_path, explicit_root)
            kind, what = plan
            if kind == "skip":
                skipped.append(f"{rel_src}: {what}")
                if what == GREENEYE_LOADER_WHY or what.startswith(CLIENT_ONLY_WHY):
                    log_info(f"Not installing {rel_src}: {what}")
                continue
            fp = _folder_fingerprint(src_path) if src_path.is_dir() else sha256_file(src_path)
            prev = prev_entries.get(rel_src)
            if running and any(u.startswith("emf/mods/") for u in _plan_units(plan) + _entry_dests(prev)):
                # Keep the whole source together, including the old receipt for a later update/removal.
                if (isinstance(prev, dict) and prev.get("fingerprint") == fp and _plan_units(plan) == _entry_dests(prev)
                        and all((server_dir / u).exists() for u in _entry_dests(prev))):
                    new_entries[rel_src] = prev
                else:
                    defer(rel_src)
                continue
            if kind == "layout":
                units, left_out = what
                dests = [(u, how == "tree") for u, _p, how in units]
                if _placed(server_dir, prev, fp, dests):
                    new_entries[rel_src] = prev
                    continue
                placed = []
                copies = {}
                for u, inner, how in units:
                    if u.startswith("emf/mods/"):
                        if u in _entry_dests(prev) and prev.get("fingerprint") == fp and (server_dir / u).exists():
                            if u in receipts:
                                copies[u] = receipts[u]
                            placed.append(u)
                            continue
                        try:
                            copies[u] = _place_emf(server_dir, src_path, u, inner, how == "tree", receipts)
                        except (ValueError, OSError) as exc:
                            keep_emf.add(u)
                            left_out.append(f"{u} ({exc})")
                            continue
                    else:
                        _place_layout(server_dir, src_path, [(u, inner, how)])
                    placed.append(u)
                    synced.append(u)
                log_info(f"{rel_src}: a package laid out as the game folder; installed {', '.join(placed)}")
                for note in left_out:
                    log_info(f"{rel_src}: left out {note}")
                left_out_all.extend(f"{rel_src}: {note}" for note in left_out)
                if placed:
                    new_entries[rel_src] = _manifest_entry(fp, placed)
                    if copies:
                        new_entries[rel_src]["emfCopies"] = copies
                continue
            unit = _plan_units(plan)[0]
            tree = kind in ("zip", "dir")
            if _placed(server_dir, prev, fp, [(unit, tree)]):
                new_entries[rel_src] = prev
                continue
            dst_path = server_dir / unit
            if unit.startswith("emf/mods/"):
                digest = _place_emf(server_dir, src_path, unit, what[1] if kind == "zip" else "", tree, receipts)
                new_entries[rel_src] = {**_manifest_entry(fp, [unit]), "emfCopies": {unit: digest}}
                synced.append(unit)
                continue
            if kind == "file":
                inner = what[1]
                if inner is None:  # a .kiln checked already (_source_plan), or a .dll
                    write_bytes_atomic(dst_path, src_path.read_bytes(), mode=0o644)
                else:
                    with zipfile.ZipFile(src_path, "r") as zf:
                        _write_package_file(dst_path, zf.read(inner))
            elif kind == "zip":
                extract_zip_safely(src_path, dst_path, strip_prefix=what[1])
            else:
                copy_tree_no_links(src_path, dst_path)
            new_entries[rel_src] = _manifest_entry(fp, [unit])
            synced.append(unit)
        except Exception as exc:
            keep_emf.update(u for u in _entry_dests(prev_entries.get(rel_src)) if u.startswith("emf/mods/"))
            log_warn(f"Skipping mod {rel_src!r}: {exc}")
            skipped.append(f"{rel_src}: {exc}")

    if running:
        for src, old in prev_entries.items():
            if src not in new_entries and any(u.startswith("emf/mods/") for u in _entry_dests(old)):
                defer(src)
    active_dests = {d for v in new_entries.values() for d in _entry_dests(v)}
    removed = []
    for old_entry in prev_entries.values():
        for old_dst in _entry_dests(old_entry):
            if old_dst in active_dests or old_dst in protected or old_dst in removed or old_dst in keep_emf:
                continue
            if remove_unit(old_dst, f"no longer from {mods_dir}"):
                removed.append(old_dst)

    write_json_atomic(manifest_path, {"format": 1, "entries": new_entries, "sourcesSig": sources_sig, "pendingEmf": bool(deferred)})
    return {"synced": synced, "removed": removed, "skipped": skipped, "leftOut": left_out_all}


def mods_in_sync(
    server_dir: Path,
    mods_dir: Path,
    state_dir: Path,
    protected_dests: set[str] | None = None,
    running: bool = False,
) -> bool:
    """Whether the last mods sync is still current, cheaply: /data/mods unchanged since (`mods_signature`, as the
    manifest keeps it) and every unit the manifest lists still in the server. Nothing is read but names and sizes."""
    protected = protected_dests or set()
    doc = read_json_optional(state_dir / "mods-sync-manifest.json") or {}
    entries = doc.get("entries") if isinstance(doc, dict) else None
    return (
        isinstance(doc, dict)
        and isinstance(entries, dict)
        and (running or not doc.get("pendingEmf"))
        and doc.get("sourcesSig") == mods_signature(mods_dir, protected)
        and all(
            (server_dir / d).exists()
            for entry in entries.values()
            for d in _entry_dests(entry)
            if d not in protected
        )
    )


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


def source_dests(src_path: Path, explicit_root: str | None = None) -> list[str]:
    """The units (relative to the server folder) a /data/mods source is synced to, as `sync_mods_directory` places
    them: one, or a game-folder package's parts. Raises ValueError with the reason when the sync skips or refuses it
    (also an archive it refuses); [] for what is not a mod at all (a readme)."""
    plan = _source_plan(src_path, explicit_root)
    if plan[0] == "skip":
        if plan[1] in ("unsupported file extension", "not a file or folder", "no recognized mod manifest"):
            return []
        raise ValueError(plan[1])
    return _plan_units(plan)


def source_dest(src_path: Path, explicit_root: str | None = None) -> str | None:
    """The first unit `source_dests` names (None: none). Raises ValueError as it does."""
    dests = source_dests(src_path, explicit_root)
    return dests[0] if dests else None


def _explicit_root_of(src_rel: str) -> str | None:
    parts = src_rel.split("/")
    if len(parts) == 2 and parts[0].lower() in EXPLICIT_KIND_SUBDIRS:
        return EXPLICIT_KIND_SUBDIRS[parts[0].lower()]
    if len(parts) == 3 and f"{parts[0].lower()}/{parts[1].lower()}/" in NESTED_KIND_ROOTS:
        return f"{parts[0].lower()}/{parts[1].lower()}"
    return None


def _check_source_rel(src_rel: str) -> str:
    """A source in /data/mods: `<name>`, `<kind folder>/<name>` or `<kind folder>/<game folder>/<name>`
    (`mod_sources`), no dot names (the sync skips them)."""
    rel = safe_rel_path(src_rel)
    parts = rel.split("/")
    if any(p.startswith(".") for p in parts):
        raise ModChangeRefused("invalid", f"{rel}: a name starting with a dot is not a mod source")
    if len(parts) > 1 and _explicit_root_of(rel) is None:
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


def _manifest_entries(state_dir: Path) -> dict[str, list[str]]:
    """{source in /data/mods: its units} from the sync's manifest (a game-folder package has several)."""
    doc = read_json_optional(state_dir / "mods-sync-manifest.json") or {}
    entries = doc.get("entries", {}) if isinstance(doc, dict) else {}
    out: dict[str, list[str]] = {}
    if isinstance(entries, dict):
        for src, entry in sorted(entries.items()):
            dests = _entry_dests(entry)
            if dests:
                out[str(src)] = dests
    return out


def folder_units(state_dir: Path) -> dict[str, str]:
    """{unit: source in /data/mods} from the sync's manifest."""
    out: dict[str, str] = {}
    for src, dests in _manifest_entries(state_dir).items():
        for dest in dests:
            out.setdefault(dest, src)
    return out


def disabled_units(mods_dir: Path) -> dict[str, str]:
    """{unit: source relative to /data/mods/.kiln-disabled}: the `folder` units switched off, laid out as in /data/mods
    (`mod_sources`); a game-folder package's units all name the same source. Links and what the sync would refuse are
    left out."""
    base = mods_dir / DISABLED_DIR
    if base.is_symlink() or not base.is_dir():
        return {}
    out: dict[str, str] = {}
    for rel, path, root in mod_sources(base, strict=False):
        try:
            dests = source_dests(path, root)
        except (ValueError, OSError, zipfile.BadZipFile):
            continue
        for dest in dests:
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
) -> list[str]:
    """The units a source moved back into /data/mods (`enable`, `put_back`) makes. Refused when one of them has
    another owner: the sync would copy over a `modpack`, `kilnwarden` or `kiln` unit, a `server` unit (lane B's, never
    the manager's), or the unit another /data/mods source makes already."""
    try:
        dests = source_dests(kept, _explicit_root_of(src_rel))
    except (ValueError, OSError, zipfile.BadZipFile):
        return []  # the sync skips it: nothing in the server changes
    for dest in dests:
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
    return dests


def _set_dests(result: dict[str, Any], dests: list[str]) -> None:
    """A change's units: `dest` the first (or None), `dests` all of them when a game-folder package has several."""
    result["dest"] = dests[0] if dests else None
    if len(dests) > 1:
        result["dests"] = list(dests)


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
                units = _manifest_entries(state_dir).get(src_rel, [])
                for unit in units:
                    # the same owners as by `dest`: removing this source makes the sync delete its units' copies
                    owner = mod_owner(server_dir, mods_dir, state_dir, unit, environ)
                    if owner["origin"] != ORIGIN_FOLDER:
                        raise ModChangeRefused(owner["why"] or owner["origin"], f"{unit} is not from the host's mods folder ({owner['origin']})")
                _set_dests(result, units)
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
            _set_dests(result, _check_comes_back(server_dir, mods_dir, state_dir, held, src_rel, environ))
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
            _set_dests(result, _check_comes_back(server_dir, mods_dir, state_dir, kept, src_rel, environ))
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
                dests = source_dests(staged)
            except (ValueError, zipfile.BadZipFile) as exc:
                raise ModChangeRefused("invalid", f"{name}: {exc}") from exc
            if not dests:
                raise ModChangeRefused("invalid", f"{name}: not a mod the server takes")
            _set_dests(result, dests)
            dest = dests[0]
            owners = [mod_owner(server_dir, mods_dir, state_dir, d, environ) for d in dests]
            for owner in owners:
                if owner["origin"] in (ORIGIN_MODPACK, ORIGIN_KILNWARDEN, ORIGIN_KILN):
                    raise ModChangeRefused(owner["origin"], f"{owner['dest']} belongs to the {owner['origin']}; it cannot be replaced")
            for owner in owners:
                if owner["origin"] == ORIGIN_SERVER and owner["exists"]:
                    # control-port.md section 8: a `server` unit with the same destination is replaced in place (the
                    # daemon; `dest` names it)
                    result["dest"] = owner["dest"]
                    raise ModChangeRefused(ORIGIN_SERVER, f"{owner['dest']} is in the server folder, not from /data/mods; it is replaced there")
            # what this replaces moves aside first: (where it is, where it goes in .kiln-removed/<stamp>/)
            away: list[tuple[Path, str]] = []
            if (mods_dir / name).exists() or (mods_dir / name).is_symlink():
                away.append((mods_dir / name, name))
            for owner in owners:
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
        report = sync_fn()
        if isinstance(report, dict) and result.get("src"):
            prefix = f"{result['src']}: "
            notes = [line for key in ("leftOut", "skipped") for line in report.get(key, []) if line.startswith(prefix)]
            if notes:
                result["leftOut"] = notes
        result["synced"] = True
    except Exception as exc:  # the move is done: the next sync finishes it
        log_warn(f"mods_change {action}: the mods sync failed ({exc}); the next start finishes it")
        result["syncError"] = str(exc)
    if result["changed"]:
        result["message"] = "Takes effect at the next start of the server"
    return result
