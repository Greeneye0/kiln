# SPDX-License-Identifier: MIT
"""Atomic backups of Enshrouded savegame + Kiln sidecar data with manifests and retention pruning."""

from __future__ import annotations

import argparse
import os
import re
import subprocess
import sys
import tempfile
import time
from pathlib import Path
from typing import Any

from .common import (
    data_dirs,
    env_bool,
    env_int,
    env_str,
    host_path,
    now_utc_iso,
    now_utc_stamp,
    read_json_optional,
    safe_rel_path,
    sha256_file,
    write_json_atomic,
)
from .common import log_info, log_warn

BACKUP_NAME_RE = re.compile(
    r"^enshrouded-kiln-(\d{8}T\d{6}Z)(?:-[a-z0-9_-]+)?(?:\.(\d+))?\.tar\.(zst|gz)$"
)
BUILDID_RE = re.compile(r'"buildid"\s+"(\d+)"')


def read_steam_build_id(server_dir: Path) -> str | None:
    acf = server_dir / "steamapps" / "appmanifest_2278520.acf"
    if not acf.is_file():
        return None
    m = BUILDID_RE.search(acf.read_text(encoding="utf-8", errors="replace"))
    return m.group(1) if m else None


def read_installed_kiln_version(server_dir: Path) -> str | None:
    receipt = read_json_optional(server_dir / "kiln" / ".install.json")
    if isinstance(receipt, dict):
        rt = receipt.get("runtime")
        if isinstance(rt, dict) and isinstance(rt.get("version"), str):
            return rt["version"]
    return None


def resolve_save_dir(server_dir: Path, prefix_dir: Path) -> Path:
    cfg = read_json_optional(server_dir / "enshrouded_server.json")
    rel = "./savegame"
    if isinstance(cfg, dict) and isinstance(cfg.get("saveDirectory"), str) and cfg["saveDirectory"].strip():
        rel = cfg["saveDirectory"].strip()
    return host_path(server_dir, prefix_dir, rel)


def _sanitized_reason(reason: str) -> str:
    cleaned = re.sub(r"[^a-z0-9_-]+", "-", reason.strip().lower()).strip("-")
    return cleaned[:24] if cleaned else "manual"


def _tar_compressor_args(compression: str) -> tuple[str, list[str]]:
    comp = compression.strip().lower()
    if comp in ("zst", "zstd"):
        return "zst", ["-I", "zstd -T0 -3"]
    if comp in ("gz", "gzip"):
        return "gz", ["-z"]
    raise ValueError(f"BACKUP_COMPRESSION must be zstd or gzip, got {compression!r}")


def create_backup(
    server_dir: Path,
    prefix_dir: Path,
    backup_dir: Path,
    reason: str = "manual",
    compression: str = "zstd",
    keep: int = 20,
    retry_delay_s: float = 2.0,
) -> dict[str, Any] | None:
    """Create a compressed tar archive of savegame/ and kiln/data/ plus JSON manifest, then prune."""
    save_dir = resolve_save_dir(server_dir, prefix_dir)
    kiln_data_dir = server_dir / "kiln" / "data"

    sources: list[tuple[Path, str, str]] = []
    included_labels: list[str] = []
    if save_dir.is_dir():
        sources.append((save_dir.parent, save_dir.name, "savegame"))
        included_labels.append("savegame")
    if kiln_data_dir.is_dir():
        sources.append((server_dir, "kiln/data", "kiln/data"))
        included_labels.append("kiln/data")

    if not sources:
        log_warn(f"Skipping backup ({reason}): neither {save_dir} nor {kiln_data_dir} exists yet")
        return None

    ext, comp_flags = _tar_compressor_args(compression)
    backup_dir.mkdir(parents=True, exist_ok=True)
    stamp = now_utc_stamp()
    reason_tag = _sanitized_reason(reason)

    archive_path = backup_dir / f"enshrouded-kiln-{stamp}-{reason_tag}.tar.{ext}"
    counter = 1
    while archive_path.exists():
        archive_path = backup_dir / f"enshrouded-kiln-{stamp}-{reason_tag}.{counter}.tar.{ext}"
        counter += 1

    fd, tmp_name = tempfile.mkstemp(prefix=f".{archive_path.name}.", suffix=".tmp", dir=str(backup_dir))
    os.close(fd)
    tmp_path = Path(tmp_name)

    tar_cmd: list[str] = ["tar", *comp_flags, "-cf", str(tmp_path), "--exclude=*.tmp-*"]
    for parent, rel_target, _ in sources:
        tar_cmd.extend(["-C", str(parent), rel_target])

    success = False
    try:
        for attempt in range(1, 4):
            res = subprocess.run(tar_cmd, capture_output=True, text=True)
            if res.returncode == 0:
                success = True
                break
            # GNU tar returns 1 if a file changed on disk while reading
            if res.returncode == 1 and attempt < 3:
                log_warn(f"Save files changed while archiving (attempt {attempt}/3); retrying...")
                time.sleep(retry_delay_s)
                continue
            raise RuntimeError(
                f"tar backup failed (exit {res.returncode}): {(res.stderr or res.stdout).strip()}"
            )
        if not success:
            raise RuntimeError("tar backup failed after retries")

        os.chmod(tmp_path, 0o644)
        os.replace(tmp_path, archive_path)
    except Exception:
        try:
            tmp_path.unlink(missing_ok=True)
        except OSError:
            pass
        raise

    exe_path = server_dir / "enshrouded_server.exe"
    exe_sha = sha256_file(exe_path) if exe_path.is_file() else None
    manifest = {
        "format": 1,
        "timestamp": now_utc_iso(),
        "reason": reason_tag,
        "archive": archive_path.name,
        "sizeBytes": archive_path.stat().st_size,
        "sha256": sha256_file(archive_path),
        "gameBuild": read_steam_build_id(server_dir),
        "exeSha256": exe_sha,
        "kilnVersion": read_installed_kiln_version(server_dir),
        "paths": included_labels,
    }
    manifest_path = Path(f"{archive_path}.manifest.json")
    write_json_atomic(manifest_path, manifest, mode=0o644)
    log_info(
        f"Created backup {archive_path.name} ({manifest['sizeBytes']} bytes, {', '.join(included_labels)})"
    )

    pruned = prune_backups(backup_dir, keep=keep)
    manifest["pruned"] = [p.name for p in pruned]
    return manifest


def list_managed_backups(backup_dir: Path) -> list[Path]:
    """Return managed backup archives sorted newest-first."""
    if not backup_dir.is_dir():
        return []
    matched: list[tuple[str, int, str, Path]] = []
    for entry in backup_dir.iterdir():
        if not entry.is_file():
            continue
        m = BACKUP_NAME_RE.fullmatch(entry.name)
        if not m:
            continue
        stamp = m.group(1)
        seq = int(m.group(2) or 0)
        matched.append((stamp, seq, entry.name, entry))
    matched.sort(key=lambda item: (item[0], item[1], item[2]), reverse=True)
    return [item[3] for item in matched]


def prune_backups(backup_dir: Path, keep: int) -> list[Path]:
    """Keep the newest `keep` managed backups; never touch unrelated files."""
    if keep <= 0:
        return []
    archives = list_managed_backups(backup_dir)
    to_remove = archives[keep:]
    removed: list[Path] = []
    for archive in to_remove:
        archive.unlink(missing_ok=True)
        manifest = Path(f"{archive}.manifest.json")
        manifest.unlink(missing_ok=True)
        removed.append(archive)
        log_info(f"Pruned old backup {archive.name}")
    return removed


def restore_backup(
    archive_path: Path,
    server_dir: Path,
    prefix_dir: Path,
    server_running_check: Any = None,
) -> None:
    """Restore a backup archive safely into server_dir (refuses while server is running)."""
    if not archive_path.is_file():
        raise FileNotFoundError(f"backup archive not found: {archive_path}")
    if server_running_check and server_running_check():
        raise RuntimeError("refusing restore while server is running; stop the server first")

    manifest_path = Path(f"{archive_path}.manifest.json")
    manifest = read_json_optional(manifest_path)
    if isinstance(manifest, dict) and manifest.get("sha256"):
        actual_sha = sha256_file(archive_path)
        if actual_sha != manifest["sha256"]:
            raise ValueError(
                f"backup archive SHA-256 mismatch: expected {manifest['sha256']}, got {actual_sha}"
            )

    # Validate archive member paths before extracting
    list_flags = ["-I", "zstd -dc"] if archive_path.name.endswith(".tar.zst") else ["-z"]
    list_res = subprocess.run(["tar", *list_flags, "-tf", str(archive_path)], capture_output=True, text=True)
    if list_res.returncode != 0:
        raise RuntimeError(f"failed to inspect backup archive: {list_res.stderr.strip()}")
    for raw_member in list_res.stdout.splitlines():
        member = raw_member.rstrip("/")
        if not member:
            continue
        safe_rel_path(member)

    save_dir = resolve_save_dir(server_dir, prefix_dir)
    if save_dir.parent == server_dir:
        extract_flags = ["-I", "zstd -dc"] if archive_path.name.endswith(".tar.zst") else ["-z"]
        res = subprocess.run(
            ["tar", *extract_flags, "-xf", str(archive_path), "-C", str(server_dir)],
            capture_output=True,
            text=True,
        )
        if res.returncode != 0:
            raise RuntimeError(f"failed to extract backup archive: {res.stderr.strip()}")
    else:
        with tempfile.TemporaryDirectory(prefix="kiln-restore-") as td:
            extract_flags = ["-I", "zstd -dc"] if archive_path.name.endswith(".tar.zst") else ["-z"]
            res = subprocess.run(
                ["tar", *extract_flags, "-xf", str(archive_path), "-C", td],
                capture_output=True,
                text=True,
            )
            if res.returncode != 0:
                raise RuntimeError(f"failed to extract backup archive: {res.stderr.strip()}")
            extracted_save = Path(td) / save_dir.name
            if extracted_save.is_dir():
                save_dir.mkdir(parents=True, exist_ok=True)
                subprocess.run(["cp", "-a", str(extracted_save) + "/.", str(save_dir)], check=True)
            extracted_kiln_data = Path(td) / "kiln" / "data"
            if extracted_kiln_data.is_dir():
                dst_data = server_dir / "kiln" / "data"
                dst_data.mkdir(parents=True, exist_ok=True)
                subprocess.run(["cp", "-a", str(extracted_kiln_data) + "/.", str(dst_data)], check=True)

    log_info(f"Restored backup {archive_path.name} into {server_dir}")


def _is_server_running_via_kilnctl() -> bool:
    from .config_sync import get_instance_name
    dirs = data_dirs()
    staged = dirs["state"] / "kiln" / "bin" / "kilnctl"
    try:
        use_staged = staged.is_file() and staged.stat().st_size > 0 and os.access(staged, os.X_OK)
    except OSError:
        use_staged = False
    kilnctl = str(staged) if use_staged else "kilnctl"
    inst = get_instance_name()
    res = subprocess.run([kilnctl, "status", inst], capture_output=True, text=True)
    return res.returncode == 0


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(prog="kiln-backup", description="Manage Enshrouded + Kiln backups")
    sub = parser.add_subparsers(dest="cmd")

    c = sub.add_parser("create", help="Create an immediate backup")
    c.add_argument("--reason", dest="reason_flag", default=None, help="Backup reason label")
    c.add_argument("reason", nargs="?", default="manual")

    sub.add_parser("list", help="List backups")

    r = sub.add_parser("restore", help="Restore a backup archive (server must be stopped)")
    r.add_argument("archive")

    args = parser.parse_args(argv)
    cmd = args.cmd or "create"
    dirs = data_dirs()

    if cmd == "create":
        if not env_bool("BACKUP_ENABLED", True):
            log_info("BACKUP_ENABLED=false; running manual backup anyway")
        keep_raw = env_int("BACKUP_KEEP", env_int("BACKUP_MAX_COUNT", 20), minimum=0)
        comp = env_str("BACKUP_COMPRESSION", "zstd")
        manifest = create_backup(
            dirs["server"],
            dirs["prefix"],
            dirs["backups"],
            reason=getattr(args, "reason_flag", None) or getattr(args, "reason", "manual"),
            compression=comp,
            keep=keep_raw,
        )
        return 0 if manifest is not None else 1

    if cmd == "list":
        archives = list_managed_backups(dirs["backups"])
        if not archives:
            print(f"No backups in {dirs['backups']}")
            return 0
        for a in archives:
            mf = read_json_optional(Path(f"{a}.manifest.json")) or {}
            sz = a.stat().st_size
            print(
                f"{a.name}\t{sz} bytes\tbuild={mf.get('gameBuild', '?')}\t"
                f"kiln={mf.get('kilnVersion', '?')}\treason={mf.get('reason', '?')}"
            )
        return 0

    if cmd == "restore":
        target = Path(args.archive)
        if not target.is_absolute():
            target = dirs["backups"] / target
        restore_backup(
            target,
            dirs["server"],
            dirs["prefix"],
            server_running_check=_is_server_running_via_kilnctl,
        )
        return 0

    return 2


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
