# SPDX-License-Identifier: MIT
"""A part from one machine to another, through any pipe: a tar with the part's manifest first and then its files. Whoever takes it holds every file against the
manifest, so nothing half or changed becomes a part. This is how an old build of the game, which Steam no longer has, reaches a new machine."""
import hashlib
import json
import os
import tarfile

from .parts import MADE_HERE
from .play import Machine

MANIFEST_MB = 64     # a manifest is a few MB; more is none
AGAIN = "send it again"


def give(parts, part, out, heed=lambda: None):
    """Writes the part into the pipe `out`."""
    parts.check(part, "before it was given away")
    with tarfile.open(fileobj=out, mode="w|", bufsize=1 << 20) as tar:
        tar.add(part.home / "MANIFEST.json", "MANIFEST.json")
        for rel in part.manifest["files"]:
            heed()
            tar.add(part.files / rel, f"files/{rel}", recursive=False)


def take(parts, source, games, heed=lambda: None):
    """Reads a part from the pipe `source` and gives it back. games: the game.Games of this machine."""
    try:
        with tarfile.open(fileobj=source, mode="r|", bufsize=1 << 20) as tar:
            first = tar.next()
            if first is None or first.name != "MANIFEST.json" or not first.isreg() or first.size > MANIFEST_MB << 20:
                raise Machine("that is no part of a lab: it has to come from `pipe lab part give KIND/KEY`")
            told = json.loads(tar.extractfile(first).read())
            if have := parts.get(told["kind"], told["key"]):  # raises when there is no such kind or the key is none
                if have.digest != told["digest"]:
                    raise Machine(f"this machine has a part {have.name} with other files. A key stands for one content, so one of the two is not what it says: "
                                  "compare `pipe lab part list` on both")
                return have
            if told["kind"] == "game":
                games.make_room(sum(f["size"] for f in told["files"].values()) / 1e9)
            with parts.folder(told["kind"]) as tmp:
                _unpack(tar, told["files"], tmp / "files", heed)
                # one that goes by the machine's own rules when nobody needs it, for the machine it came from has it
                got = parts.add(told["kind"], told["key"], tmp / "files", told["facts"] if told["kind"] == "world" else {**told["facts"], MADE_HERE: "yes"}, take=True)
            if got.kind == "game" and not games.current:
                games.point(got)
            return got
    except (tarfile.TarError, EOFError, ValueError, KeyError, TypeError, AttributeError) as exc:
        raise Machine(f"the part did not come whole ({type(exc).__name__}: {exc}): {AGAIN}") from None


def _unpack(tar, files, to, heed):
    to.mkdir()
    left, root = dict(files), to.resolve()
    while x := tar.next():  # a loop over `tar` would begin with the manifest again
        heed()
        rel = x.name.removeprefix("files/")
        want = left.pop(rel, None) if x.name != rel else None
        if want is None:
            raise Machine(f"the part brings {x.name!r}, which its manifest does not name")
        path = to / rel
        if not path.parent.resolve().is_relative_to(root) or ".." in path.parts:
            raise Machine(f"the part brings {x.name!r}, which lies outside its folder")
        path.parent.mkdir(parents=True, exist_ok=True)
        if "sha256" in want:
            if not x.isreg():
                raise Machine(f"{rel} is no file")
            h, size = hashlib.sha256(), 0
            with tar.extractfile(x) as f, open(path, "xb") as g:
                while block := f.read(1 << 20):
                    size += len(block)
                    h.update(block)
                    g.write(block)
            if h.hexdigest() != want["sha256"]:
                raise Machine(f"{rel} came with {size} bytes and hash {h.hexdigest()[:12]}, and the manifest names {want['size']} and {want['sha256'][:12]}: {AGAIN}")
            os.chmod(path, 0o755 if want["mode"] == "555" else 0o644)
        elif want["mode"] == "folder":
            path.mkdir(exist_ok=True)
        elif x.issym() and x.linkname == want.get("to"):
            os.symlink(x.linkname, path)
        else:
            raise Machine(f"{rel} is another link than the manifest names: {AGAIN}")
    if left:
        raise Machine(f"{len(left)} files of the part did not come, {next(iter(left))} first: {AGAIN}")
