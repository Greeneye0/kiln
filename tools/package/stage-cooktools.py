#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Stage Kiln's Python cook tools into a server runtime folder (kiln/cooktools/).

Uses the exact same include/exclude rules and length-prefixed SHA-256 tool_id fingerprint as
crates/kiln-manage/build.rs + cooktools.rs and managed/Kiln.Host/ServerCookPython.cs:
  tools/{animcook,impact,kfc,modelcook,soundcook}
without tests, labs, samples, native C sources, __pycache__, dot-files, *.pyc, *.sh or any .exe files.

  python3 -I tools/package/stage-cooktools.py <repo> <dest> [--version VER]
"""
import argparse
import hashlib
import os
import re
import shutil
import struct
import subprocess
import sys
from pathlib import Path

TOOLS = (
    ("animcook", "animcook.py"),
    ("impact", "impact.py"),
    ("kfc", "kfc/archive.py"),
    ("modelcook", "modelcook.py"),
    ("soundcook", "soundcook.py"),
)
SKIP_DIRS = {"tests", "lab", "samples", "native", "__pycache__", "node_modules"}


def collect(repo: Path) -> list[tuple[str, Path]]:
    out: list[tuple[str, Path]] = []
    tools_dir = repo / "tools"
    for tool, entry in TOOLS:
        root = tools_dir / tool
        if not root.is_dir():
            raise SystemExit(f"stage-cooktools: missing {root}")
        before = len(out)
        for cur, dirs, files in os.walk(root):
            dirs[:] = sorted(d for d in dirs if not d.startswith(".") and d not in SKIP_DIRS and not os.path.islink(os.path.join(cur, d)))
            for name in sorted(files):
                if name.startswith(".") or name.endswith((".pyc", ".sh")):
                    continue
                full = Path(cur) / name
                if full.is_symlink() or not full.is_file():
                    continue
                if name.lower().endswith(".exe"):
                    raise SystemExit(f"stage-cooktools: refuses .exe file in server cooktools: {full}")
                rel = "tools/" + full.relative_to(tools_dir).as_posix()
                out.append((rel, full))
        want = f"tools/{tool}/{entry}"
        if not any(rel == want for rel, _ in out[before:]):
            raise SystemExit(f"stage-cooktools: missing required entry {want}")
    out.sort(key=lambda item: item[0].encode("utf-8"))
    return out


def tool_id_of(files: list[tuple[str, Path]]) -> str:
    h = hashlib.sha256()
    for rel, full in files:
        nb = rel.encode("utf-8")
        data = full.read_bytes()
        h.update(struct.pack("<Q", len(nb)))
        h.update(nb)
        h.update(struct.pack("<Q", len(data)))
        h.update(data)
    return h.hexdigest()[:16]


def resolve_version(repo: Path, explicit: str | None) -> str:
    if explicit:
        return explicit.strip()
    script = repo / "tools" / "release" / "version.sh"
    if script.is_file():
        done = subprocess.run(["bash", str(script), "build"], capture_output=True, text=True)
        if done.returncode == 0 and done.stdout.strip():
            return done.stdout.strip()
    vf = repo / "VERSION"
    return vf.read_text(encoding="utf-8").strip() if vf.is_file() else "0.0.0"


def server_python(repo: Path) -> bytes | None:
    # No network or unpack here. Read once so the bytes staged are the ones verified.
    archive = repo / ".cache/python-win-x64/python.zip"
    try:
        data = archive.read_bytes()
    except FileNotFoundError:
        message = f"stage-cooktools: missing {archive}. Run tools/package/fetch-python.sh before staging."
        if os.environ.get("KILN_RELEASE_BUILD") == "1":
            raise SystemExit(message)
        print(f"{message} Test build without bundled server Python.", file=sys.stderr)
        return None
    pin = (repo / "tools/package/fetch-python.sh").read_text(encoding="utf-8")
    match = re.search(r"^SHA256=([0-9a-f]{64})$", pin, re.M)
    if not match or hashlib.sha256(data).hexdigest() != match[1]:
        raise SystemExit(f"stage-cooktools: {archive} is not the pinned Python. Run tools/package/fetch-python.sh.")
    return data


def stage(repo: Path, dest: Path, version: str | None = None) -> tuple[int, int, str]:
    files = collect(repo)
    tid = tool_id_of(files)
    ver = resolve_version(repo, version)
    # A deployment can already have a cooktools link. Never erase the tree it points at.
    if dest.is_symlink() or getattr(dest, "is_junction", lambda: False)():
        raise SystemExit(f"stage-cooktools: refusing linked destination {dest}")
    python = server_python(repo)
    if dest.exists():
        shutil.rmtree(dest)
    dest.mkdir(parents=True, exist_ok=True)
    total_bytes = 0
    for rel, full in files:
        target = dest / rel
        target.parent.mkdir(parents=True, exist_ok=True)
        data = full.read_bytes()
        target.write_bytes(data)
        os.chmod(target, 0o644)
        total_bytes += len(data)
    ver_file = dest / "VERSION"
    ver_file.write_text(f"{ver}\ntool_id={tid}\n", encoding="utf-8")
    os.chmod(ver_file, 0o644)
    count = len(files) + 1
    if python is not None:
        archive = dest / "python.zip"
        archive.write_bytes(python)
        os.chmod(archive, 0o644)
        count += 1
        total_bytes += len(python)
    return count, total_bytes + ver_file.stat().st_size, tid


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Stage Python cook tools for a dedicated server")
    ap.add_argument("repo", type=Path)
    ap.add_argument("dest", type=Path)
    ap.add_argument("--version", default=None)
    args = ap.parse_args(argv)
    count, size, tid = stage(args.repo.resolve(), args.dest.absolute(), args.version)
    print(f"cooktools: {count} files ({size} bytes, tool_id={tid}) -> {args.dest}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
