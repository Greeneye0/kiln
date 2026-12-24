# SPDX-License-Identifier: MIT
"""Shared utilities: atomic writes, env helpers, path safety, semver, and process helpers."""

from __future__ import annotations

import hashlib
import json
import os
import re
import shutil
import sys
import tempfile
import threading
import urllib.error
import urllib.request
from datetime import datetime, timezone
from pathlib import Path, PurePosixPath
from typing import Any

USER_AGENT = "kiln-docker/1"
WINDOWS_RESERVED = {
    "con", "prn", "aux", "nul",
    *(f"com{i}" for i in range(1, 10)),
    *(f"lpt{i}" for i in range(1, 10)),
}
MOD_NAME_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")
SEMVER_RE = re.compile(
    r"^(?P<maj>0|[1-9]\d*)\.(?P<min>0|[1-9]\d*)\.(?P<pat>0|[1-9]\d*)"
    r"(?:-(?P<pre>[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?"
    r"(?:\+(?P<build>[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?$"
)
SHA256_RE = re.compile(r"^[0-9a-f]{64}$")


def now_utc() -> datetime:
    return datetime.now(timezone.utc)


def now_utc_iso() -> str:
    return now_utc().strftime("%Y-%m-%dT%H:%M:%SZ")


def now_utc_stamp() -> str:
    return now_utc().strftime("%Y%m%dT%H%M%SZ")


class _RotatingLog:
    """An append-only log file, rotated by size (`path`, `path.1` ... `path.<backups>`), 0600. Never raises."""

    def __init__(self, path: Path, max_bytes: int, backups: int):
        self.path = path
        self.max_bytes = max_bytes
        self.backups = backups
        self._fd: int | None = None
        self._size = 0

    def _open(self) -> None:
        self.path.parent.mkdir(parents=True, exist_ok=True)
        self._fd = os.open(str(self.path), os.O_WRONLY | os.O_APPEND | os.O_CREAT | getattr(os, "O_NOFOLLOW", 0), 0o600)
        self._size = os.fstat(self._fd).st_size

    def _rotate(self) -> None:
        self.close()
        for i in range(self.backups, 0, -1):
            src = self.path if i == 1 else self.path.with_name(f"{self.path.name}.{i - 1}")
            dst = self.path.with_name(f"{self.path.name}.{i}")
            try:
                os.replace(src, dst)
            except FileNotFoundError:
                pass
        self._open()

    def write(self, line: str) -> None:
        data = line.encode("utf-8", errors="replace")
        try:
            if self._fd is None:
                self._open()
            if self._size > 0 and self._size + len(data) > self.max_bytes:
                self._rotate()
            assert self._fd is not None
            os.write(self._fd, data)
            self._size += len(data)
        except OSError:
            self.close()

    def close(self) -> None:
        if self._fd is not None:
            try:
                os.close(self._fd)
            except OSError:
                pass
            self._fd = None


_LOG_LOCK = threading.Lock()
_LOG_FILE: _RotatingLog | None = None


def set_log_file(path: Path | None, max_bytes: int = 10 * 1024 * 1024, backups: int = 2) -> None:
    """Also write log lines to `path` (the manager's /data/state/logs/manager.log: 10 MB x 3), or stop (None)."""
    global _LOG_FILE
    with _LOG_LOCK:
        if _LOG_FILE is not None:
            _LOG_FILE.close()
        _LOG_FILE = _RotatingLog(path, max_bytes, backups) if path is not None else None


def log(level: str, msg: str) -> None:
    ts = now_utc_iso()
    stream = sys.stderr if level in ("WARN", "ERROR") else sys.stdout
    line = f"[{ts}] [{level}] {msg}"
    print(line, file=stream, flush=True)
    with _LOG_LOCK:
        if _LOG_FILE is not None:
            _LOG_FILE.write(line + "\n")


def console_only(msg: str) -> None:
    """A line for the container's output only, never the log file: a password shown once."""
    print(f"[{now_utc_iso()}] [INFO] {msg}", file=sys.stdout, flush=True)


def log_info(msg: str) -> None:
    log("INFO", msg)


def log_warn(msg: str) -> None:
    log("WARN", msg)


def log_error(msg: str) -> None:
    log("ERROR", msg)


def env_bool(name: str, default: bool, environ: dict[str, str] | None = None) -> bool:
    env = os.environ if environ is None else environ
    raw = env.get(name)
    if raw is None or not raw.strip():
        return default
    val = raw.strip().lower()
    if val in ("1", "true", "yes", "on"):
        return True
    if val in ("0", "false", "no", "off"):
        return False
    raise ValueError(f"{name}: expected boolean (true/false/1/0), got {raw!r}")


def env_int(name: str, default: int, environ: dict[str, str] | None = None,
            minimum: int | None = None, maximum: int | None = None) -> int:
    env = os.environ if environ is None else environ
    raw = env.get(name)
    if raw is None or not raw.strip():
        val = default
    else:
        try:
            val = int(raw.strip())
        except ValueError as exc:
            raise ValueError(f"{name}: expected integer, got {raw!r}") from exc
    if minimum is not None and val < minimum:
        raise ValueError(f"{name}: value {val} is below minimum {minimum}")
    if maximum is not None and val > maximum:
        raise ValueError(f"{name}: value {val} exceeds maximum {maximum}")
    return val


def env_str(name: str, default: str = "", environ: dict[str, str] | None = None) -> str:
    env = os.environ if environ is None else environ
    raw = env.get(name)
    return default if raw is None else raw


def data_dirs(environ: dict[str, str] | None = None) -> dict[str, Path]:
    env = os.environ if environ is None else environ
    root = Path(env.get("DATA_DIR") or "/data")
    return {
        "root": root,
        "server": Path(env.get("SERVER_DIR") or (root / "server")),
        "mods": Path(env.get("MODS_DIR") or (root / "mods")),
        "config": Path(env.get("CONFIG_DIR") or (root / "config")),
        "backups": Path(env.get("BACKUP_DIR") or (root / "backups")),
        "prefix": Path(env.get("PREFIX_DIR") or (root / "prefix")),
        "state": Path(env.get("STATE_DIR") or (root / "state")),
    }


def write_bytes_atomic(path: Path, data: bytes, mode: int = 0o644) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    fd, tmp_name = tempfile.mkstemp(prefix=f".{path.name}.", suffix=".tmp", dir=str(path.parent))
    tmp_path = Path(tmp_name)
    try:
        with os.fdopen(fd, "wb") as handle:
            handle.write(data)
            handle.flush()
            os.fsync(handle.fileno())
        os.chmod(tmp_path, mode)
        os.replace(tmp_path, path)
    except Exception:
        try:
            tmp_path.unlink(missing_ok=True)
        except OSError:
            pass
        raise


def write_text_atomic(path: Path, text: str, mode: int = 0o644) -> None:
    write_bytes_atomic(path, text.encode("utf-8"), mode=mode)


def write_json_atomic(path: Path, doc: Any, mode: int = 0o644, indent: int = 2) -> None:
    payload = json.dumps(doc, indent=indent, ensure_ascii=False) + "\n"
    write_text_atomic(path, payload, mode=mode)


def read_json_optional(path: Path) -> Any | None:
    if not path.is_file():
        return None
    text = path.read_text(encoding="utf-8-sig")
    if not text.strip():
        return None
    return json.loads(text)


def sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as handle:
        while True:
            chunk = handle.read(1024 * 1024)
            if not chunk:
                break
            h.update(chunk)
    return h.hexdigest()


def safe_rel_path(rel: str) -> str:
    """Validate and normalize a relative archive/sync path using POSIX rules and Windows safety guards."""
    if not isinstance(rel, str) or not rel:
        raise ValueError("empty path")
    if "\\" in rel:
        raise ValueError(f"backslash not allowed in path: {rel!r}")
    if rel.startswith("/") or re.match(r"^[A-Za-z]:", rel):
        raise ValueError(f"absolute path not allowed: {rel!r}")
    if any(ord(ch) < 0x20 or ord(ch) == 0x7F for ch in rel):
        raise ValueError(f"control character in path: {rel!r}")
    if re.search(r'[<>:"|?*]', rel):
        raise ValueError(f"unsafe Windows character in path: {rel!r}")
    parts = rel.split("/")
    if len(parts) > 32:
        raise ValueError(f"path too deep: {rel!r}")
    for part in parts:
        if part in ("", ".", ".."):
            raise ValueError(f"path traversal or empty segment in {rel!r}")
        if part != part.rstrip(" ."):
            raise ValueError(f"trailing space or dot in {rel!r}")
        if part.split(".", 1)[0].casefold() in WINDOWS_RESERVED:
            raise ValueError(f"reserved Windows device name in {rel!r}")
    return str(PurePosixPath(*parts))


def ensure_within(base: Path, target: Path) -> Path:
    """Verify target stays strictly inside base (refuses symlink escapes)."""
    base_real = base.resolve()
    target_real = target.resolve()
    try:
        target_real.relative_to(base_real)
    except ValueError as exc:
        raise ValueError(f"path {target} escapes base directory {base}") from exc
    if target_real == base_real:
        raise ValueError(f"path {target} must be a child of {base}")
    return target_real


def refuse_symlinks_tree(root: Path, allowed_root: Path | None = None) -> None:
    """Reject any symlink in root (or symlink escaping allowed_root)."""
    base = (allowed_root or root).resolve()
    if root.is_symlink():
        raise ValueError(f"symlinks are not allowed: {root}")
    if not root.is_dir():
        return
    for dirpath, dirnames, filenames in os.walk(root, followlinks=False):
        dp = Path(dirpath)
        for name in list(dirnames) + list(filenames):
            p = dp / name
            if p.is_symlink():
                raise ValueError(f"symlinks are not allowed in synced trees: {p}")
            ensure_within(base, p)


def copy_tree_no_links(src: Path, dst: Path) -> None:
    """Safely copy a directory tree without following or copying symlinks."""
    refuse_symlinks_tree(src)
    if dst.exists() or dst.is_symlink():
        if dst.is_symlink() or dst.is_file():
            dst.unlink()
        else:
            shutil.rmtree(dst)
    dst.mkdir(parents=True, exist_ok=True)
    for dirpath, dirnames, filenames in os.walk(src, followlinks=False):
        rel = Path(dirpath).relative_to(src)
        # Skip hidden metadata files that break Kiln parity (.DS_Store, .git)
        dirnames[:] = [d for d in dirnames if not d.startswith(".")]
        target_dir = dst / rel
        target_dir.mkdir(parents=True, exist_ok=True)
        for fname in filenames:
            if fname in (".DS_Store", "Thumbs.db", "desktop.ini") or fname.startswith("._"):
                continue
            safe_rel_path((rel / fname).as_posix())
            shutil.copy2(Path(dirpath) / fname, target_dir / fname)


def parse_semver(version: str) -> tuple[tuple[int, int, int], list[tuple[int, int | str]] | None] | None:
    raw = version.strip().lstrip("v")
    m = SEMVER_RE.fullmatch(raw)
    if not m:
        return None
    core = (int(m.group("maj")), int(m.group("min")), int(m.group("pat")))
    pre_raw = m.group("pre")
    if pre_raw is None:
        return (core, None)
    pre: list[tuple[int, int | str]] = []
    for part in pre_raw.split("."):
        if part.isdigit():
            pre.append((0, int(part)))
        else:
            pre.append((1, part))
    return (core, pre)


def compare_semver(a: str, b: str) -> int:
    """Compare two SemVer strings (-1 if a < b, 0 if equal ignoring +build, +1 if a > b)."""
    pa = parse_semver(a)
    pb = parse_semver(b)
    if pa is None or pb is None:
        sa = a.split("+", 1)[0]
        sb = b.split("+", 1)[0]
        return -1 if sa < sb else (1 if sa > sb else 0)
    ca, pra = pa
    cb, prb = pb
    if ca != cb:
        return -1 if ca < cb else 1
    if pra is None and prb is None:
        return 0
    if pra is None:
        return 1
    if prb is None:
        return -1
    for xa, xb in zip(pra, prb):
        if xa != xb:
            return -1 if xa < xb else 1
    if len(pra) != len(prb):
        return -1 if len(pra) < len(prb) else 1
    return 0


def version_in_range(version: str, min_ver: str, max_ver: str) -> bool:
    return compare_semver(version, min_ver) >= 0 and compare_semver(version, max_ver) <= 0


def host_path(server_dir: Path, prefix_dir: Path, game_path: str) -> Path:
    """Translate an enshrouded_server.json directory value to a Linux host Path (matches kiln-manage)."""
    norm = game_path.replace("\\", "/")
    low = norm.lower()
    if low.startswith("z:/"):
        return Path(os.path.normpath(norm[2:]))
    if low.startswith("c:/"):
        return Path(os.path.normpath(prefix_dir / "drive_c" / norm[3:]))
    if norm.startswith("/"):
        return Path(os.path.normpath(norm))
    rel = norm[2:] if norm.startswith("./") else norm
    return Path(os.path.normpath(server_dir / rel))


class HttpDownloadError(Exception):
    def __init__(self, message: str, status: int | None = None):
        super().__init__(message)
        self.status = status


def http_get_bytes(url: str, max_bytes: int = 64 << 20, timeout: float = 30.0,
                   allow_http: bool = False, headers: dict[str, str] | None = None) -> bytes:
    if not url.startswith("https://"):
        if not (allow_http and url.startswith("http://")):
            raise ValueError(f"refusing non-HTTPS URL: {url!r}")
    req = urllib.request.Request(url, method="GET")
    req.add_header("User-Agent", USER_AGENT)
    if headers:
        for k, v in headers.items():
            req.add_header(k, v)
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            status = getattr(resp, "status", 200)
            if status != 200:
                raise HttpDownloadError(f"HTTP {status} from {url}", status=status)
            buf = bytearray()
            while True:
                chunk = resp.read(256 * 1024)
                if not chunk:
                    break
                buf.extend(chunk)
                if len(buf) > max_bytes:
                    raise HttpDownloadError(f"response from {url} exceeds {max_bytes} bytes")
            return bytes(buf)
    except urllib.error.HTTPError as exc:
        raise HttpDownloadError(f"HTTP {exc.code} from {url}", status=exc.code) from exc
    except urllib.error.URLError as exc:
        raise HttpDownloadError(f"network error fetching {url}: {exc.reason}") from exc


def http_get_json(url: str, max_bytes: int = 8 << 20, timeout: float = 20.0, allow_http: bool = False) -> Any:
    raw = http_get_bytes(url, max_bytes=max_bytes, timeout=timeout, allow_http=allow_http,
                         headers={"Accept": "application/json"})
    return json.loads(raw.decode("utf-8"))


def http_download_file(url: str, dest: Path, max_bytes: int = 1 << 30, timeout: float = 120.0,
                       expected_sha256: str | None = None, allow_http: bool = False,
                       mode: int = 0o644) -> tuple[str, int]:
    if not url.startswith("https://"):
        if not (allow_http and url.startswith("http://")):
            raise ValueError(f"refusing non-HTTPS URL: {url!r}")
    dest.parent.mkdir(parents=True, exist_ok=True)
    fd, tmp_name = tempfile.mkstemp(prefix=f".{dest.name}.", suffix=".part", dir=str(dest.parent))
    tmp_path = Path(tmp_name)
    h = hashlib.sha256()
    total = 0
    req = urllib.request.Request(url, method="GET")
    req.add_header("User-Agent", USER_AGENT)
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            with os.fdopen(fd, "wb") as out:
                while True:
                    chunk = resp.read(512 * 1024)
                    if not chunk:
                        break
                    total += len(chunk)
                    if total > max_bytes:
                        raise HttpDownloadError(f"download {url} exceeds {max_bytes} bytes")
                    h.update(chunk)
                    out.write(chunk)
                out.flush()
                os.fsync(out.fileno())
        digest = h.hexdigest()
        if expected_sha256 is not None and digest != expected_sha256.lower():
            raise HttpDownloadError(
                f"SHA-256 mismatch for {url}: expected {expected_sha256.lower()}, got {digest}"
            )
        os.chmod(tmp_path, mode)
        os.replace(tmp_path, dest)
        return digest, total
    except urllib.error.HTTPError as exc:
        raise HttpDownloadError(f"HTTP {exc.code} downloading {url}", status=exc.code) from exc
    except urllib.error.URLError as exc:
        raise HttpDownloadError(f"network error downloading {url}: {exc.reason}") from exc
    finally:
        try:
            tmp_path.unlink(missing_ok=True)
        except OSError:
            pass
