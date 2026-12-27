# SPDX-License-Identifier: MIT
"""pipe get: a target's results in a folder of the caller's, as files that are the caller's own. What else lies in that folder stays."""
import errno
import json
import os
import time

import store as stores
from formats import PipeError, write_atomic

NOTE = ".pipe-get.json"     # in the folder: what pipe get put there, so that the next one can take it away again
TMP = ".pipe-get.tmp"
SCHEMA = 1


def rows(results):
    """{path: output} of these results together."""
    out = {}
    for r in results:
        for o in r["outputs"]:
            other = out.setdefault(o["path"], (o, r["step"]))
            if (other[0]["sha256"], other[0]["mode"]) != (o["sha256"], o["mode"]):
                raise PipeError(f"{other[1]} and {r['step']} both make {o['path']}, and not the same: they cannot lie in one folder")
    return {p: o for p, (o, _) in sorted(out.items())}


def note(to):
    """What an earlier pipe get says about this folder, or None."""
    try:
        with open(f"{to}/{NOTE}", encoding="utf-8") as f:
            said = json.load(f)
    except FileNotFoundError:
        return None
    except ValueError:
        said = {}
    if said.get("schema") != SCHEMA:
        raise PipeError(f"{to}/{NOTE} cannot be read, so nobody knows which files there came from pipe get: give another folder, or empty this one")
    return said


def lay(store, results, to, about):
    """Puts the outputs into the folder `to`, and takes away what an earlier get put there and this one does not. A file of somebody else's is
    never written over: that is refused before anything changes. Returns (files, bytes)."""
    to = os.path.abspath(to)
    want = rows(results)
    os.makedirs(to, exist_ok=True)
    while (lock := store.try_lock("get", os.path.realpath(to))) is None:
        time.sleep(0.2)
    try:
        before = set((note(to) or {}).get("files", []))
        for p in want:
            _free(to, p, before)
        _note(to, sorted(before | set(want)), about, done=False)  # so a get that is ended half way leaves nothing that nobody knows
        for p in sorted(before - set(want)):
            _take_away(to, p)
        size = 0
        for p, o in want.items():
            size += _put(store, o, f"{to}/{p}", f"{to}/{TMP}")
        _note(to, list(want), about, done=True)
        return len(want), size
    except OSError as e:
        if e.errno in (errno.ENOSPC, errno.EDQUOT):
            raise stores.disk_full(e, to) from e
        raise
    finally:
        os.close(lock)


def _free(to, path, before):
    folder = to
    for part in path.split("/")[:-1]:
        folder += f"/{part}"
        if os.path.lexists(folder) and (os.path.islink(folder) or not os.path.isdir(folder)):
            raise PipeError(f"{folder} is in the way: it is no folder, and {path} belongs into one. Give another folder, or take it away")
    full = f"{to}/{path}"
    if os.path.lexists(full) and (path not in before or (os.path.isdir(full) and not os.path.islink(full))):
        raise PipeError(f"{full} is in the way: pipe get did not put it there, so it does not write over it. Give an empty folder, or take it away")


def _put(store, o, path, tmp):
    """A new file each time, never into the old one: that may be a link which others share."""
    blob = store.get(o["sha256"])
    if blob is None:
        raise PipeError(f"{o['path']} is gone from the store or damaged: start the same command again and it is made anew", "INFRA")
    if os.path.lexists(tmp):
        os.unlink(tmp)
    if o["mode"] == "link":
        with open(blob, "rb") as f:
            os.symlink(os.fsdecode(f.read()), tmp)
    else:
        stores.copy(blob, tmp)
        os.chmod(tmp, 0o755 if o["mode"] == "755" else 0o644)
    os.makedirs(os.path.dirname(path), exist_ok=True)
    os.replace(tmp, path)
    return os.lstat(path).st_size


def _take_away(to, path):
    try:
        os.unlink(f"{to}/{path}")
    except (FileNotFoundError, NotADirectoryError):
        return
    folder = os.path.dirname(path)
    while folder:
        try:
            os.rmdir(f"{to}/{folder}")
        except OSError:
            return  # something else is in it
        folder = os.path.dirname(folder)


def _note(to, files, about, done):
    write_atomic(f"{to}/{NOTE}", json.dumps({"schema": SCHEMA, **about, "done": done, "files": files}, ensure_ascii=False, indent=1).encode() + b"\n")
