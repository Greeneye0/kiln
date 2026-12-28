# SPDX-License-Identifier: MIT
"""Per-model cook cache: unchanged models are not cooked again when another model or clip of a mod changes.

Each cooked model is keyed by the SHA-256 of every input its result depends on: source glTF/GLB bytes and external
buffers, base model and its render data, resolved materials (game materials and the mod's referenced MaterialBlocks),
step options, shared skeleton, attachment slot, physics specification, tool source files, and the TypeDb layouts of
the types modelcook reads.

Entries are stored outside the mod folder (`KILN_MODEL_CACHE`, else `KILN_DATA_DIR/model-cache`, else
`KILN_OUT/model-cache`, else the platform user cache directory) as content-addressed blobs under `blobs/<p>/<sha256>`
and per-key metadata JSON under `models/<p>/<key>.json`. All writes go to unique temp files and move into place with
`os.replace`, blobs before metadata, and every read verifies sizes, SHA-256 digests and absence of symlinks so a
half-written or corrupt entry is never used and never breaks a cook.
"""
import hashlib
import json
import os
import re
import stat
import struct
import sys
import time
from pathlib import Path

from kfc.adding import sum
from kfc.archive import ContentHash, ResourceKey
from kfc.blob import Decoder

from . import cookpaths as CP, material as MB, physics as PH, places as PL, rendermodel as RM, reuse as RU, steps as S

CACHE_FORMAT = 1
DEFAULT_MAX_MB = 1024
FRESH_SECONDS = 60.0
_SHA256_RE = re.compile(r"^[0-9a-f]{64}$")
# The only names this cache gives its own files: prune() leaves everything else alone, because KILN_MODEL_CACHE may
# name a folder that also holds somebody's own "models".
_SUB_RE = re.compile(r"^[0-9a-f]{2}$")
_ENTRY_RE = re.compile(r"^[0-9a-f]{64}\.json$")
_TMP_RE = re.compile(r"^\.[0-9a-f]{12}\.tmp$")
_DISABLED = frozenset({"", "0", "off", "false", "no", "none"})
_SKIP_DIRS = frozenset({"tests", "lab", "samples", "native", "__pycache__", "node_modules"})

# Layouts affect encoding and validation. The game build is also keyed separately.
CACHE_TYPES = tuple(dict.fromkeys((
    "keen::RenderModel",
    "keen::RenderMaterialResource",
    "keen::ModelHierarchyResource",
    "keen::AttachmentSlot",
    S.GRAPH_TYPE,
    *(name for group in RM.PHYSICS_LAYOUTS.values() for name in group),
)))

# Guard against adding a new input to steps.model without updating key().
MODEL_PARAMS = frozenset({
    "k", "t", "gltf_files", "base", "guid", "mode", "name", "material", "material_map",
    "pixel_sizes", "stem", "subdir", "target", "global_scale", "own_materials", "attach",
    "physics", "features", "mod", "animated", "sources", "bounds", "shared", "mesh",
})


def default_dir():
    """Where the per-model cache lives by default, or None when disabled via KILN_MODEL_CACHE."""
    env = os.environ.get("KILN_MODEL_CACHE")
    if env is not None:
        v = env.strip()
        return None if v.lower() in _DISABLED else Path(v).expanduser()
    for var in ("KILN_DATA_DIR", "KILN_OUT"):
        v = os.environ.get(var, "").strip()
        if v:
            return Path(v).expanduser() / "model-cache"
    if sys.platform == "win32":
        base = os.environ.get("LOCALAPPDATA", "").strip()
        return (Path(base) if base else Path.home() / "AppData" / "Local") / "Kiln" / "model-cache"
    if sys.platform == "darwin":
        return Path.home() / "Library" / "Caches" / "kiln" / "model-cache"
    xdg = os.environ.get("XDG_CACHE_HOME", "").strip()
    return (Path(xdg) if xdg and Path(xdg).is_absolute() else Path.home() / ".cache") / "kiln" / "model-cache"


def default_max_bytes():
    """Soft size cap in bytes (default 1024 MiB, overridden by KILN_MODEL_CACHE_MB)."""
    raw = os.environ.get("KILN_MODEL_CACHE_MB", "").strip()
    if raw:
        try:
            mb = int(raw)
            if mb >= 0:
                return mb << 20
        except ValueError:
            pass
    return DEFAULT_MAX_MB << 20


def open_default():
    """A ModelCache at default_dir(), or None when caching is turned off."""
    d = default_dir()
    return None if d is None else ModelCache(d, max_bytes=default_max_bytes())


def resolve(spec):
    """Turn a recipe.run(..., cache=...) argument into a ModelCache or None."""
    if spec is None or spec is False:
        return None
    if isinstance(spec, ModelCache):
        return spec
    if spec is True:
        return open_default()
    if isinstance(spec, (str, os.PathLike)):
        return ModelCache(Path(spec), max_bytes=default_max_bytes())
    raise TypeError(f"cache: expected None, bool, path or ModelCache, got {type(spec).__name__}")


_TOOL_FP = None


def tool_fingerprint():
    """SHA-256 over the shipped Python sources of modelcook, kfc and animcook (excluding tests/labs/caches).
    Returns None if any source file cannot be read so the cook bypasses the cache instead of colliding."""
    global _TOOL_FP
    if _TOOL_FP is not None:
        return _TOOL_FP
    here = Path(__file__).resolve().parent.parent  # tools/modelcook
    tools = here.parent
    roots = [("modelcook", here), ("kfc", tools / "kfc" / "kfc"), ("anicook", tools / "animcook" / "anicook")]
    h = hashlib.sha256()
    seen = 0
    for tag, root in roots:
        if not root.is_dir():
            continue
        files = []
        for dirpath, dirnames, filenames in os.walk(root):
            dirnames[:] = sorted(d for d in dirnames if not d.startswith(".") and d not in _SKIP_DIRS)
            for fn in sorted(filenames):
                if fn.endswith(".py") and not fn.startswith("."):
                    files.append(Path(dirpath) / fn)
        for f in sorted(files):
            rel = f.relative_to(root).as_posix()
            h.update(f"{tag}/{rel}\0".encode("utf-8"))
            try:
                data = f.read_bytes()
            except OSError:
                return None
            h.update(struct.pack("<Q", len(data)))
            h.update(data)
            seen += 1
    if not seen:
        return None
    _TOOL_FP = h.hexdigest()
    return _TOOL_FP


def types_fingerprint(t, memo=None):
    """SHA-256 of the TypeDb layouts modelcook uses, independent of their addresses."""
    def compute():
        closure = [{k: v for k, v in rec.items() if k != "rva"} for rec in t.closure(CACHE_TYPES)["types"]]
        return hashlib.sha256(json.dumps(closure, sort_keys=True, separators=(",", ":")).encode("utf-8")).hexdigest()
    return memo.once(("cache:types", id(t)), compute) if memo is not None else compute()


def _stamp(st):
    return st.st_dev, st.st_ino, st.st_size, st.st_mtime_ns, st.st_ctime_ns


def sources_unchanged(files, memo):
    """Skip publishing under an earlier key if a source was edited between fingerprinting and cooking."""
    try:
        for path in files:
            norm = os.path.normcase(os.path.abspath(path))
            for p, stamp in memo.asked[("cache:stamps", norm)]:
                if os.name == "nt":
                    # On Windows path stat and fstat can disagree about ctime on the same file.
                    # Compare with the same handle-based query we used while hashing the source.
                    with p.open("rb") as f:
                        current = os.fstat(f.fileno())
                else:
                    current = p.stat()
                if _stamp(current) != stamp:
                    return False
    except (KeyError, OSError):
        return False
    return True


def _gltf_fingerprint(path, memo):
    """(basename, sha256_of_gltf_bytes, [(uri, sha256_of_external_buffer), ...]), or None if unreadable."""
    norm = os.path.normcase(os.path.abspath(path))

    def compute():
        stamps = []

        def read(source):
            with source.open("rb") as f:
                stamps.append((source, _stamp(os.fstat(f.fileno()))))
                return f.read()

        p = Path(path)
        try:
            raw = read(p)
        except OSError:
            return None
        sha = hashlib.sha256(raw).hexdigest()
        try:
            if raw[:4] == b"glTF":
                if len(raw) < 12:
                    return None
                _, _, length = struct.unpack_from("<III", raw, 0)
                if length > len(raw):
                    return None
                o = 12
                doc = None
                while o + 8 <= length:
                    clen, ctype = struct.unpack_from("<II", raw, o)
                    if o + 8 + clen > length:
                        return None
                    if ctype == 0x4E4F534A:
                        doc = json.loads(raw[o + 8:o + 8 + clen].decode("utf-8"))
                    o += 8 + clen
                if not isinstance(doc, dict):
                    return None
            else:
                doc = json.loads(raw.decode("utf-8"))
                if not isinstance(doc, dict):
                    return None
        except (OSError, ValueError, struct.error):
            return None
        buffers = doc.get("buffers", [])
        if not isinstance(buffers, list):
            return None
        externals = []
        for b in buffers:
            if not isinstance(b, dict):
                return None
            uri = b.get("uri")
            if uri is None:
                continue
            if not isinstance(uri, str):
                return None
            if uri.startswith("data:"):
                continue
            ext = p.parent / uri
            try:
                ext_bytes = read(ext)
            except OSError:
                return None
            externals.append((uri, hashlib.sha256(ext_bytes).hexdigest()))
        memo.asked[("cache:stamps", norm)] = stamps
        return p.name, sha, externals

    return memo.once(("cache:gltf", norm), compute)


def key(k, t, gltf_files, base, *, guid=None, mode=None, name=None, material=None, material_map=None,
        pixel_sizes=None, stem=None, subdir="cooked", target=None, global_scale=None, own_materials=None, attach=None,
        physics=None, features=frozenset(), mod=None, animated=None, bounds=None, memo=None, exe_sha256=None):
    """Cache key for one steps.model(...) invocation -> (sha256_hex, [[gltf_idx, uri, sha256], ...]) or (None, None).

    Returns (None, None) whenever an input is missing or invalid so steps.model runs directly and produces the exact
    StepError/GltfError."""
    if not gltf_files:
        return None, None
    if physics is not None and physics.cloth and len(gltf_files) > 1:
        return None, None
    if base is None and not guid:
        return None, None
    memo = memo if memo is not None else RU.Shared()

    rm_t = t.get("keen::RenderModel")
    mat_t = t.get("keen::RenderMaterialResource")
    if rm_t is None or mat_t is None:
        return None, None
    th_rm, th_mat = rm_t["hash"], mat_t["hash"]

    gltf_info = []
    external_specs = []
    for idx, f in enumerate(gltf_files):
        fp = _gltf_fingerprint(f, memo)
        if fp is None:
            return None, None
        fname, fsha, exts = fp
        gltf_info.append([fname, fsha, [[u, s] for u, s in exts]])
        for u, s in exts:
            external_specs.append([idx, u, s])

    base_desc, base_key, base_info = {"materials": []}, None, None
    if base is not None:
        try:
            base_key = ResourceKey(base, th_rm, 0)
        except Exception:
            return None, None
        if not k.has(base_key):
            return None, None

        def load_base():
            raw = k.read(base_key)
            desc = memo.once(("model", base_key), lambda: Decoder(t).decode(th_rm, raw))
            blob = k.read_content(ContentHash(desc["renderData"]["hash"]))
            return S.sha256(raw), S.sha256(blob), desc

        try:
            base_raw_sha, base_blob_sha, base_desc = memo.once(("cache:base", base_key), load_base)
        except Exception:
            return None, None
        base_info = [base_key.guid, base_raw_sha, base_blob_sha]

    try:
        out_guid, eff_mode = S.model_identity(guid, base_key.guid if base_key else None, mode)
    except Exception:
        return None, None
    if eff_mode == "override" and not k.has(ResourceKey(out_guid, th_rm, 0)):
        return None, None
    if eff_mode == "new" and k.by_guid(out_guid):
        return None, None

    mmap = dict(material_map or {})
    refs = sorted({r for r in ([material] + list(mmap.values()) + [m["material"] for m in base_desc.get("materials", [])]) if r is not None}, key=str)
    mat_info = []
    for g in refs:
        if not MB.GUID.match(str(g)):
            if not own_materials:
                mat_info.append([g, "missing"])
                continue
            try:
                got = MB.entry(g, own_materials["blocks"], own_materials["mod"])
            except MB.MaterialError:
                return None, None
            if got is None:
                mat_info.append([g, "missing"])
            else:
                mat_info.append([g, "block", got, bool(k.has(ResourceKey(got["material"], th_mat, 0)))])
        else:
            try:
                ng = S._norm_guid(g)
            except Exception:
                return None, None
            in_game = bool(k.has(ResourceKey(ng, th_mat, 0)))
            mat_sha = memo.once(("cache:mat_sha", ng), lambda ng=ng: S.sha256(k.read(ResourceKey(ng, th_mat, 0)))) if in_game else None
            mat_info.append([g, "guid", ng, in_game, mat_sha])

    if target is not None:
        bind_hex = b"".join(struct.pack("<d", float(x)) for m in target.bind for row in m for x in row).hex()
        target_info = {
            "guid": target.guid,
            "names": list(target.names),
            "bind": bind_hex,
            "parents": list(target.parents) if target.parents is not None else None,
            "source": target.source,
            "joint_count": target.joint_count,
            "game_guid": target.game_guid,
            "game_joints": target.game_joints,
        }
        if target.bone_set is not None:  # a mod's bone set: the model's sidecar says which, its hash included
            target_info["boneSet"] = target.bone_set
        if global_scale is None:
            of = target.game_guid or target.guid
            if base_desc.get("hierarchy") == target.guid:
                scale_info = ["base"]
            elif k.by_guid(of):
                sc = memo.once(("scale", of), lambda: S.global_scale_of(k, t, of))
                scale_info = ["game", struct.pack("<f", sc).hex()]
            else:
                scale_info = ["default"]
        else:
            scale_info = ["explicit", struct.pack("<d", float(global_scale)).hex()]
    else:
        target_info = None
        scale_info = None if global_scale is None else ["explicit", struct.pack("<d", float(global_scale)).hex()]

    if attach is not None:
        if target is None:
            return None, None
        try:
            joint = memo.once(("joint", target.guid, attach), lambda: S.attach_joint(k, t, target, attach))
        except S.StepError:
            return None, None
        attach_info = [repr(attach), str(attach), joint]
    else:
        attach_info = None

    physics_info = None
    if physics is not None:
        physics_info = {
            "spec": PH.spec_hash(physics),
            "model": physics.model,
            "where": physics.where,
            "cloth_where": [c.where for c in physics.cloth],
            "chains_where": [c.where for c in physics.chains],
        }

    tool_fp = tool_fingerprint()
    if tool_fp is None:
        return None, None
    eff_name = name or Path(gltf_files[0]).stem
    eff_stem = stem or eff_name
    payload = {
        "format": CACHE_FORMAT,
        "kiln": CP.kiln_version(),
        "tool_id": CP.tool_id(),
        "game": [k.version, exe_sha256 or t.dump.get("exe_sha256")],
        "platform": sys.platform,
        "tool": tool_fp,
        "types": types_fingerprint(t, memo),
        "gltfs": gltf_info,
        "base": base_info,
        "guid": out_guid,
        "mode": eff_mode,
        "name": eff_name,
        "stem": eff_stem,
        "subdir": subdir,
        "own_materials": own_materials["mod"] if own_materials else None,
        "material": material,
        "material_map": sorted(mmap.items()),
        "materials": mat_info,
        "pixel_sizes": pixel_sizes,
        "bounds": bounds,
        "global_scale": global_scale,
        "scale_info": scale_info,
        "target": target_info,
        "attach": attach_info,
        "physics": physics_info,
        "features": sorted(features),
        "mod": mod,
        "animated": animated,
    }
    digest = hashlib.sha256(json.dumps(payload, sort_keys=True, separators=(",", ":")).encode("utf-8")).hexdigest()
    return digest, external_specs


def _no_symlink(path):
    """Raise OSError if `path` exists and is a symlink."""
    try:
        st = os.lstat(CP.fs_path(path))
    except FileNotFoundError:
        return None
    if stat.S_ISLNK(st.st_mode):
        raise OSError(f"refusing symlink in cache: {path}")
    return st


def _check_chain(root, *parts):
    """Verify root and every existing component below it are not symlinks."""
    cur = Path(root)
    st = _no_symlink(cur)
    if st is not None and not stat.S_ISDIR(st.st_mode):
        raise OSError(f"cache root is not a directory: {cur}")
    for part in parts:
        cur = cur / part
        _no_symlink(cur)
    return cur


def _ensure_dir(root, *parts):
    """Create root/parts refusing any symlink along the way."""
    cur = Path(root)
    st = _no_symlink(cur)
    if st is None:
        CP.fs_path(cur).mkdir(parents=True, exist_ok=True)
        st = _no_symlink(cur)
    if st is None or not stat.S_ISDIR(st.st_mode):
        raise OSError(f"cache root is not a directory: {cur}")
    for part in parts:
        cur = cur / part
        st = _no_symlink(cur)
        if st is None:
            CP.fs_path(cur).mkdir(exist_ok=True)
            st = _no_symlink(cur)
        if st is None or not stat.S_ISDIR(st.st_mode):
            raise OSError(f"cache path is not a directory: {cur}")
    return cur


def _read_file_strict(path):
    """Read a regular non-symlink file, returning its bytes or raising OSError."""
    st = _no_symlink(path)
    if st is None or not stat.S_ISREG(st.st_mode):
        raise OSError(f"not a regular file: {path}")
    flags = os.O_RDONLY | getattr(os, "O_BINARY", 0) | getattr(os, "O_NOFOLLOW", 0)
    fd = os.open(CP.fs_path(path), flags)
    try:
        if not stat.S_ISREG(os.fstat(fd).st_mode):
            raise OSError(f"not a regular file: {path}")
        with os.fdopen(fd, "rb") as f:
            fd = -1
            return f.read()
    finally:
        if fd >= 0:
            os.close(fd)


def _write_atomic(parent, name, data):
    """Write `data` to a short unique temp file in `parent` and atomically replace `parent / name`."""
    flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_BINARY", 0) | getattr(os, "O_NOFOLLOW", 0)
    dst = CP.fs_path(parent / name)
    for _ in range(16):
        tmp = CP.fs_path(parent / f".{os.urandom(6).hex()}.tmp")
        try:
            fd = os.open(tmp, flags, 0o600)
        except FileExistsError:
            continue
        try:
            with os.fdopen(fd, "wb") as f:
                fd = -1
                f.write(data)
            os.replace(tmp, dst)
        except BaseException:
            if fd >= 0:
                os.close(fd)
            try:
                tmp.unlink(missing_ok=True)
            except OSError:
                pass
            raise
        return
    raise OSError(f"no free temporary file name in {parent}")


def _metadata_hash(doc):
    # A corrupt entry can still parse as JSON. Cover the file-to-blob mapping, report and manifest rows too.
    return hashlib.sha256(json.dumps(doc, separators=(",", ":")).encode("utf-8")).hexdigest()


class ModelCache:
    """Content-addressed on-disk cache of cooked models."""

    def __init__(self, root, max_bytes=DEFAULT_MAX_MB << 20):
        self.root = Path(root)
        self.max_bytes = max_bytes
        self.last_hits = 0
        self.last_total = 0

    def note_run(self, hits, total):
        """Record the hit count of the most recent recipe run for CLI visibility."""
        self.last_hits = hits
        self.last_total = total

    def _model_path(self, k):
        return _check_chain(self.root, "models", k[:2], f"{k}.json")

    def _blob_path(self, sha):
        return _check_chain(self.root, "blobs", sha[:2], sha)

    def get(self, k, gltf_files, *, blob_memo=None):
        """Return (files, entries, report, read_paths) for key `k`, or None on miss or any integrity failure."""
        if not isinstance(k, str) or not _SHA256_RE.match(k):
            return None
        try:
            mpath = self._model_path(k)
            raw = _read_file_strict(mpath)
            doc = json.loads(raw.decode("utf-8"))
            if not isinstance(doc, dict) or doc.pop("metadata_sha256", None) != _metadata_hash(doc):
                return None
        except (OSError, ValueError, RecursionError):
            return None
        if doc.get("format") != CACHE_FORMAT or doc.get("key") != k:
            return None
        file_specs = doc.get("files")
        entries = doc.get("entries")
        report = doc.get("report")
        external = doc.get("external")
        if (not isinstance(file_specs, list) or not file_specs or not isinstance(entries, list)
                or not isinstance(report, dict) or report.get("ok") is not True or not isinstance(external, list)):
            return None

        # Verify every external buffer referenced when this entry was recorded still exists with matching bytes.
        read = set()
        for item in external:
            if not (isinstance(item, list) and len(item) == 3):
                return None
            idx, uri, expected_sha = item
            if (type(idx) is not int or not (0 <= idx < len(gltf_files))
                    or not isinstance(uri, str) or not isinstance(expected_sha, str) or not _SHA256_RE.match(expected_sha)):
                return None
            ext = Path(gltf_files[idx]).parent / uri
            try:
                if hashlib.sha256(ext.read_bytes()).hexdigest() != expected_sha:
                    return None
            except OSError:
                return None
            read.add(ext)

        files = {}
        blob_paths = []
        for spec in file_specs:
            if not isinstance(spec, dict):
                return None
            rel, sha, size = spec.get("rel"), spec.get("sha256"), spec.get("size")
            if (not isinstance(rel, str) or not isinstance(sha, str) or not _SHA256_RE.match(sha)
                    or type(size) is not int or size < 0 or rel in files):
                return None
            cached = blob_memo.get((sha, size)) if blob_memo is not None else None
            if cached is not None:
                data = cached
            else:
                try:
                    bpath = self._blob_path(sha)
                    data = _read_file_strict(bpath)
                except OSError:
                    return None
                if len(data) != size or hashlib.sha256(data).hexdigest() != sha:
                    return None
                if blob_memo is not None:
                    blob_memo[(sha, size)] = data
                blob_paths.append(bpath)
            files[rel] = data

        for p in (mpath, *blob_paths):
            try:
                os.utime(CP.fs_path(p), None)
            except OSError:
                pass
        return files, entries, report, read

    def put(self, k, files, entries, report, external, *, written=None, digest=None):
        """Atomically store one validated model result. Never raises on I/O errors. Returns True if stored."""
        if not isinstance(k, str) or not _SHA256_RE.match(k) or not isinstance(report, dict) or report.get("ok") is not True or not files:
            return False
        try:
            file_specs = []
            for rel, data in files.items():
                sha = digest(data) if digest is not None else hashlib.sha256(data).hexdigest()
                if written is None or (sha, len(data)) not in written:
                    bdir = _ensure_dir(self.root, "blobs", sha[:2])
                    bpath = bdir / sha
                    needs_write = True
                    try:
                        existing = _read_file_strict(bpath)
                        if len(existing) == len(data) and hashlib.sha256(existing).hexdigest() == sha:
                            needs_write = False
                    except OSError:
                        needs_write = True
                    if needs_write:
                        try:
                            _write_atomic(bdir, sha, data)
                        except PermissionError:
                            # On Windows a concurrent reader or AV scan may momentarily hold the existing content-addressed blob.
                            existing = _read_file_strict(bpath)
                            if len(existing) != len(data) or hashlib.sha256(existing).hexdigest() != sha:
                                raise
                    # Keep reused or freshly written blobs younger than FRESH_SECONDS before writing the model JSON
                    # so a concurrent prune cannot delete the blob in the gap before it is referenced.
                    try:
                        os.utime(CP.fs_path(bpath), None)
                    except OSError:
                        pass
                    if written is not None:
                        written.add((sha, len(data)))
                file_specs.append({"rel": rel, "sha256": sha, "size": len(data)})

            mdir = _ensure_dir(self.root, "models", k[:2])
            payload = {
                "format": CACHE_FORMAT,
                "key": k,
                "files": file_specs,
                "entries": entries,
                "report": report,
                "external": external,
            }
            payload["metadata_sha256"] = _metadata_hash(payload)
            _write_atomic(mdir, f"{k}.json", json.dumps(payload, separators=(",", ":")).encode("utf-8"))
            return True
        except (OSError, ValueError, TypeError):
            return False

    def prune(self, now=None):
        """Evict oldest entries older than FRESH_SECONDS when over max_bytes, then drop unreferenced blobs."""
        if self.max_bytes is None:
            return
        try:
            st = _no_symlink(self.root)
            if st is None or not stat.S_ISDIR(st.st_mode):
                return
        except OSError:
            return
        lock_fd = -1
        try:
            lock_path = self.root / ".prune.lock"
            _no_symlink(lock_path)
            lock_fd = os.open(CP.fs_path(lock_path), os.O_CREAT | os.O_RDWR | getattr(os, "O_NOFOLLOW", 0), 0o600)
            if not PL.lock_ex(lock_fd):
                os.close(lock_fd)
                return  # another cook is already pruning this cache
        except OSError:
            if lock_fd >= 0:
                os.close(lock_fd)
            return
        try:
            self._prune_locked(time.time() if now is None else now)
        finally:
            if lock_fd >= 0:
                PL.unlock(lock_fd)
                os.close(lock_fd)

    def _prune_locked(self, now):
        models = []  # (mtime, path, size, set_of_blob_shas)
        refcount = {}
        models_root = self.root / "models"
        try:
            if _no_symlink(models_root) is not None and CP.fs_path(models_root).is_dir():
                for sub in CP.fs_path(models_root).iterdir():
                    try:
                        if not _SUB_RE.match(sub.name) or _no_symlink(sub) is None or not sub.is_dir():
                            continue
                        for p in sub.iterdir():
                            try:
                                mst = _no_symlink(p)
                                if mst is None or not stat.S_ISREG(mst.st_mode):
                                    continue
                                if _TMP_RE.match(p.name):
                                    if now - mst.st_mtime >= FRESH_SECONDS:
                                        p.unlink(missing_ok=True)
                                    continue
                                if not _ENTRY_RE.match(p.name):
                                    continue
                                try:
                                    doc = json.loads(_read_file_strict(p).decode("utf-8"))
                                    shas = {s["sha256"] for s in doc.get("files", [])
                                            if isinstance(s, dict) and isinstance(s.get("sha256"), str) and _SHA256_RE.match(s["sha256"])}
                                    if doc.get("format") != CACHE_FORMAT or not shas:
                                        raise ValueError("invalid")
                                except (OSError, ValueError, TypeError):
                                    if now - mst.st_mtime >= FRESH_SECONDS:
                                        p.unlink(missing_ok=True)
                                    continue
                                models.append((mst.st_mtime, p, mst.st_size, shas))
                                for s in shas:
                                    refcount[s] = refcount.get(s, 0) + 1
                            except OSError:
                                continue
                    except OSError:
                        continue
        except OSError:
            return

        blobs = {}  # sha -> (path, size, mtime)
        blobs_root = self.root / "blobs"
        try:
            if _no_symlink(blobs_root) is not None and CP.fs_path(blobs_root).is_dir():
                for sub in CP.fs_path(blobs_root).iterdir():
                    try:
                        if not _SUB_RE.match(sub.name) or _no_symlink(sub) is None or not sub.is_dir():
                            continue
                        for p in sub.iterdir():
                            try:
                                bst = _no_symlink(p)
                                if bst is None or not stat.S_ISREG(bst.st_mode):
                                    continue
                                if _TMP_RE.match(p.name):
                                    if now - bst.st_mtime >= FRESH_SECONDS:
                                        p.unlink(missing_ok=True)
                                    continue
                                if _SHA256_RE.match(p.name):
                                    blobs[p.name] = (p, bst.st_size, bst.st_mtime)
                            except OSError:
                                continue
                    except OSError:
                        continue
        except OSError:
            return

        total = sum(sz for _, _, sz, _ in models) + sum(sz for _, sz, _ in blobs.values())
        surviving_shas = set(refcount)
        if total > self.max_bytes:
            models.sort(key=lambda item: item[0])
            for mtime, p, sz, shas in models:
                if total <= self.max_bytes:
                    break
                if now - mtime < FRESH_SECONDS:
                    continue
                try:
                    p.unlink(missing_ok=True)
                except OSError:
                    continue
                total -= sz
                for s in shas:
                    left = refcount.get(s, 1) - 1
                    if left <= 0:
                        refcount.pop(s, None)
                        surviving_shas.discard(s)
                        if s in blobs:
                            total -= blobs[s][1]
                    else:
                        refcount[s] = left

        for sha, (bp, _, bmtime) in blobs.items():
            if sha not in surviving_shas and now - bmtime >= FRESH_SECONDS:
                try:
                    bp.unlink(missing_ok=True)
                except OSError:
                    pass
