# SPDX-License-Identifier: MIT
"""Parts: what a lab is put together from. A folder with a name, a key and a manifest, read-only, on this machine for good.

    <store>/part/<kind>/<key>/files/...       the part itself
    <store>/part/<kind>/<key>/MANIFEST.json   every file with size, mode and SHA-256, every link, every empty folder; the same on every machine
    <store>/part/<kind>/<key>/SEEN.json       how the files looked here when they were last hashed (size, time, inode)

The builds of the game are the one kind that lies once for the whole machine and not once in every store: <games>/part/game/<build> (game.py).

Kinds: game (Steam build), wine (release tag), prefix, runtime (Kiln as it is installed), labmods, snapshot, world, tools (files
that no release has) and files (what an owner puts into the server's folder: finished mods, mods of other loaders). A lab gets hard links to a part's files, so a server that writes through one would change the part. That is
why a part is looked at before each start and after each stop. A changed part is dropped and the run is INFRA: nobody can say what
it ran on.
"""
from concurrent.futures import ThreadPoolExecutor
import contextlib
from datetime import datetime, timezone
import errno
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import stat
import time

from . import game, system
from .play import Broken, Machine

PART_SCHEMA = 1
KINDS = ("game", "wine", "prefix", "runtime", "labmods", "snapshot", "world", "tools", "files")
NAME = re.compile(r"[A-Za-z0-9_][A-Za-z0-9_.@+-]{0,120}")
WHOLE_BYTES = 1 << 30   # parts up to this size are hashed whole once in every run
FULL_DAYS = 1.0         # larger ones once a day; in between a file is hashed when its size, time or inode changed
KEPT_DAYS = 5.0         # a part that a run made by itself is dropped when none used it for so long
BROUGHT_DAYS = 30.0     # and one that takes long to bring (ready.py: the game, Wine, a prefix)
MADE_HERE = "made_here" # the fact that ready.py gives its parts
LEFT_S = 6 * 3600       # nobody makes a part for so long: its maker is dead
HASHED = re.compile(r"(?:.+@)?[0-9a-f]{24}")


class Damaged(Machine):
    """A part is not what its manifest says. It is dropped already."""


def canonical(value):
    return json.dumps(value, sort_keys=True, separators=(",", ":"), ensure_ascii=False).encode()


def digest_of(files):
    """The one hash of a part: over the sorted [path, mode, sha256 or link target or nothing (an empty folder)]."""
    return hashlib.sha256(canonical(sorted([p, f["mode"], f.get("sha256") or f.get("to", "")] for p, f in files.items()))).hexdigest()


def file_hash(path):
    with open(path, "rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest()


def _look(path):
    s = os.lstat(path)
    return [s.st_size, s.st_mtime_ns, s.st_ino]


def _walk(root):
    """Every file, link and empty folder below root, as relative paths with /. A socket or device is a mistake. Empty folders count:
    without those of a Wine prefix (Temp, AppData/LocalLow) the game ends while it starts."""
    root = str(root)
    for here, folders, names in os.walk(root):
        if not folders and not names and here != root:
            yield os.path.relpath(here, root).replace(os.sep, "/"), here
        for n in [*names, *(d for d in folders if os.path.islink(os.path.join(here, d)))]:
            full = os.path.join(here, n)
            mode = os.lstat(full).st_mode
            if not (stat.S_ISREG(mode) or stat.S_ISLNK(mode)):
                raise Broken(f"{full} is neither a file nor a link")
            yield os.path.relpath(full, root).replace(os.sep, "/"), full


class Part:
    def __init__(self, home, manifest):
        self.home, self.files, self.manifest = home, home / "files", manifest
        self.kind, self.key, self.digest, self.facts = manifest["kind"], manifest["key"], manifest["digest"], manifest["facts"]

    @property
    def name(self):
        return f"{self.kind}/{self.key}"

    def __truediv__(self, rel):
        return self.files / rel


class Parts:
    def __init__(self, store, say=lambda text: None, games=None):
        self.root, self.say, self._whole = Path(store).expanduser() / "part", say, set()
        self.games = Path(games or game.place()).expanduser() / "part"

    def root_of(self, kind):
        return self.games if kind == "game" else self.root

    def _home(self, kind, key):
        if kind not in KINDS:
            raise Broken(f"there is no kind of part called {kind!r}; there are {', '.join(KINDS)}")
        if not NAME.fullmatch(key):
            raise Broken(f"{key!r} is no key of a part: letters, digits and . _ @ + - only")
        return self.root_of(kind) / kind / key

    @contextlib.contextmanager
    def lock(self, kind, key, shared=False, heed=lambda: None):
        """One process at a time makes a part; everybody else who needs it waits here and then finds it. heed: raises when the waiting is to end."""
        self._home(kind, key)
        locks, told = self.root_of(kind) / ".lock", False
        locks.mkdir(parents=True, exist_ok=True)
        with open(locks / f"{kind}~{key}", "a") as f:
            while True:
                if system.lock(f, shared):
                    break
                if not told:
                    self.say(f"part {kind}/{key}: another lab makes it or has it in use, waiting for it")
                    told = True
                heed()
                time.sleep(0.1)
            yield

    # ---- making ----
    def add(self, kind, key, source, facts=None, take=False):
        """Puts the files of a folder into the store under this name. The part appears whole or not at all. take: the folder is ours, move it."""
        with self.lock(kind, key):
            have = self.get(kind, key)
            if have and not take and (digest_of(self.table(Path(source))) != have.digest or {**have.facts, **(facts or {})} != have.facts):
                raise Broken(f"there is a part {kind}/{key} already, with other files or facts. A key stands for one content: take another key, or drop "
                             f"the old part first (pipe lab part drop {kind}/{key})")
            return have or self._add(kind, key, Path(source), facts or {}, take)

    @staticmethod
    def table(source, called=None):
        """What a manifest says about each file of a folder."""
        if not source.is_dir():
            raise Broken(f"{source} is no folder")
        found = sorted(_walk(source))
        if not found:
            raise Broken(f"{called or source} holds no file: that is no part")
        return {rel: dict(mode="link", size=0, to=os.readlink(full)) if os.path.islink(full) else dict(mode="folder", size=0) if sha is None else
                dict(mode="555" if os.stat(full).st_mode & 0o100 else "444", size=os.path.getsize(full), sha256=sha)
                for (rel, full), sha in zip(found, _hashes([full for _, full in found]))}

    def made(self, kind, key, make, facts=None):
        """The part, or the one that make(folder) leaves in an empty folder. Two labs that need it make it once."""
        have = self.get(kind, key)
        if have:
            return have
        with self.lock(kind, key):
            have = self.get(kind, key)
            if have:
                return have
            with self.folder(kind) as tmp:
                more = make(tmp)
                return self._add(kind, key, tmp, {**(facts or {}), **(more or {})}, True)

    @contextlib.contextmanager
    def folder(self, kind=""):
        """An empty folder where the parts of this kind lie, for the time of the `with`."""
        tmp = self.root_of(kind) / ".tmp" / f"{os.getpid()}-{os.urandom(5).hex()}"
        its = Path(f"{tmp}.held")  # locked before the folder is there: a folder whose file nobody locks has no maker any more
        try:
            tmp.parent.mkdir(parents=True, exist_ok=True)
            with open(its, "w") as f:
                system.lock(f)
                tmp.mkdir()
                self.left(kind)
                yield tmp
        except OSError as exc:
            if exc.errno in (errno.ENOSPC, errno.EDQUOT):
                raise Machine(f"the disk of {tmp.parent.parent} is full: make room (pipe lab part list, pipe lab part drop), then start again") from None
            raise
        finally:
            _remove(tmp)
            its.unlink(missing_ok=True)

    def left(self, kind=""):
        """Removes what makers that were killed left where the parts of this kind lie: a fetch of the game that was cut off is up to 8 GB."""
        home = self.root_of(kind) / ".tmp"
        for old in home.glob("*"):
            its, aged = home / f"{old.name}.held", time.time() - LEFT_S
            with contextlib.suppress(OSError):
                if its.exists():
                    with open(its, "a") as f:
                        if time.time() - its.stat().st_mtime < 1 or not system.lock(f):  # as new as that: its maker is just about to lock it
                            continue
                        _remove(old)
                    its.unlink()
                elif old.is_dir():  # one that mods.py made, or that was dropped. Not by its age alone: what comes out of an archive is as old as the archive
                    if old.stat().st_mtime < aged and not os.path.exists(f"/proc/{old.name.partition('-')[0]}"):
                        _remove(old)
                elif old.suffix == ".held" and not old.with_suffix("").exists() and old.stat().st_mtime < aged:  # else its folder is about to come
                    old.unlink()

    def _add(self, kind, key, source, facts, take):
        if not source.is_dir():
            raise Broken(f"{source} is no folder")
        home, began = self._home(kind, key), time.monotonic()
        with self.folder(kind) as tmp:
            if take:
                os.rename(source, tmp / "files")
            else:
                shutil.copytree(source, tmp / "files", symlinks=True)
            files = self.table(tmp / "files", source)
            for rel, f in files.items():
                if "sha256" in f:
                    os.chmod(tmp / "files" / rel, int(f["mode"], 8))
            manifest = dict(schema=PART_SCHEMA, kind=kind, key=key, digest=digest_of(files), size=sum(f["size"] for f in files.values()),
                            made=datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"), facts=facts, files=files)
            _write(tmp / "MANIFEST.json", manifest)
            _write(tmp / "SEEN.json", dict(at=time.time(), files={rel: _look(tmp / "files" / rel) for rel in files}))
            home.parent.mkdir(parents=True, exist_ok=True)
            if home.exists():  # a part that cannot be read (get said so): the new one takes its place
                _remove(home)
            os.rename(tmp, home)
            tmp.mkdir()  # what `folder` removes
        self._whole.add(str(home))
        self.say(f"part {kind}/{key}: {len(files)} files, {manifest['size'] / 1e6:.0f} MB, made in {time.monotonic() - began:.1f} s")
        return Part(home, manifest)

    # ---- finding ----
    def get(self, kind, key):
        """The part, or None. Only its manifest is read; `check` looks at the files."""
        home = self._home(kind, key)
        try:
            m = json.loads((home / "MANIFEST.json").read_text(encoding="utf-8"))
        except (OSError, ValueError):
            return None
        if m.get("schema") != PART_SCHEMA:
            raise Machine(f"part {kind}/{key} has format {m.get('schema')!r}, this lab knows {PART_SCHEMA}: drop it (pipe lab part drop {kind}/{key}) and make it again")
        return Part(home, m) if m.get("digest") == digest_of(m["files"]) else None

    def need(self, kind, key, how):
        got = self.get(kind, key)
        if not got:
            raise Machine(f"this machine has no part {kind}/{key}. {how}")
        return got

    def all(self):
        for kind in KINDS:
            root = self.root_of(kind) / kind
            for home in sorted(root.iterdir()) if root.is_dir() else ():
                got = self.get(kind, home.name) if NAME.fullmatch(home.name) else None
                if got:
                    yield got

    def tidy(self, used=()):
        """Drops what lab runs made by themselves and no run used for some days. What a person named stays. used: this run's own parts.
        Builds of the game go by a rule of their own (game.py)."""
        used = {p.name for p in used}
        for p in list(self.all()):
            days = KEPT_DAYS if p.kind in ("runtime", "tools", "labmods", "files") and HASHED.fullmatch(p.key) else BROUGHT_DAYS if MADE_HERE in p.facts else None
            with contextlib.suppress(OSError):
                if p.name in used:
                    os.utime(p.home / "SEEN.json")
                elif days and p.kind != "game" and time.time() - (p.home / "SEEN.json").stat().st_mtime > days * 86400:
                    self.drop(p)
                    self.say(f"part {p.name}: not used for {days:g} days, dropped")

    # ---- looking whether it is whole ----
    def check(self, part, when="", whole=None):
        """Raises Damaged, with the file's name, when the part is not what its manifest says; the part is dropped then.

        Every file is compared by size, time and inode with how it was when it was hashed. What differs is hashed. A small part is
        hashed whole once in every run, a large one once a day (or whole = True). A mode that somebody changed is put back: a server must
        not be able to write into a part."""
        want, seen, bad = part.manifest["files"], self._seen(part), []
        now = self.get(part.kind, part.key)
        if now and now.manifest["made"] != part.manifest["made"]:
            raise Machine(f"part {part.name} was dropped and made anew while this lab used it{' ' + when if when else ''}: nobody can say what it ran on")
        try:
            have = dict(_walk(part.files))
        except OSError as exc:
            raise self._damaged(part, [f"cannot be read ({exc.strerror})"], when) from None
        bad += [f"{rel} is gone" for rel in want if rel not in have] + [f"{rel} is new in it" for rel in have if rel not in want]
        old = time.time() - seen["at"] > FULL_DAYS * 86400
        first = str(part.home) not in self._whole
        whole = whole if whole is not None else first and (old or part.manifest["size"] <= WHOLE_BYTES)
        look = {rel: _look(have[rel]) for rel in want if rel in have}
        ask = [rel for rel in look if whole or look[rel] != seen["files"].get(rel)]
        for rel, sha in zip(ask, _hashes([have[rel] for rel in ask])):
            f = want[rel]
            was, now = ("file" if "sha256" in f else f["mode"]), "file" if sha else "link" if os.path.islink(have[rel]) else "folder"
            if was != now:
                bad.append(f"{rel} was a {was} and is a {now}")
            elif now == "link" and os.readlink(have[rel]) != f["to"]:
                bad.append(f"{rel} is another link")
            elif sha != f.get("sha256"):
                bad.append(f"{rel} has changed (it had {f['size']} bytes and hash {f['sha256'][:12]}, it has {look[rel][0]} bytes and hash {sha[:12]})")
        if bad:
            raise self._damaged(part, bad, when)
        loose = [rel for rel in look if "sha256" in want[rel] and (os.lstat(have[rel]).st_mode ^ int(want[rel]["mode"], 8)) & (0o222 if system.WINDOWS else 0o7777)]
        for rel in loose:
            os.chmod(have[rel], int(want[rel]["mode"], 8))
        if loose:
            self.say(f"part {part.name}: somebody made {len(loose)} files writable, {loose[0]} first; their bytes are right, and they are read-only again")
        self._whole.add(str(part.home))
        if whole or ask:
            _write(part.home / "SEEN.json", dict(at=time.time() if whole else seen["at"], files=look))
        return dict(files=len(want), hashed=len(ask))

    @staticmethod
    def _seen(part):
        try:
            got = json.loads((part.home / "SEEN.json").read_text(encoding="utf-8"))
            return got if isinstance(got["at"], (int, float)) and isinstance(got["files"], dict) else dict(at=0, files={})
        except (OSError, ValueError, KeyError, TypeError):
            return dict(at=0, files={})

    def _damaged(self, part, bad, when):
        self.drop(part)
        more = f" and {len(bad) - 3} more" if len(bad) > 3 else ""
        return Damaged(f"part {part.name} is damaged{' ' + when if when else ''}: {'; '.join(bad[:3])}{more}. It is dropped; the next run brings it again")

    def drop(self, part):
        """The part is gone at once for everybody who looks for it. Labs that hold links to its files keep those."""
        aside = self.root_of(part.kind) / ".tmp" / f"dropped-{part.kind}-{os.getpid()}-{os.urandom(4).hex()}"
        aside.parent.mkdir(parents=True, exist_ok=True)
        with contextlib.suppress(FileNotFoundError):
            os.rename(part.home, aside)
        self._whole.discard(str(part.home))
        _remove(aside)

    # ---- putting it into a lab ----
    def lay(self, part, to, copy=(), only=None):
        """The part's files in the folder `to`: hard links, and real copies of what matches `copy` (the server writes to those): patterns, or a
        function of path and size."""
        import fnmatch
        to, made = Path(to), set()
        copied = copy if callable(copy) else lambda rel, size: any(fnmatch.fnmatch(rel, p) for p in copy)
        for rel, f in part.manifest["files"].items():
            if only is not None and not any(fnmatch.fnmatch(rel, p) for p in only):
                continue
            src, dst = part.files / rel, to / rel
            if dst.parent not in made:
                dst.parent.mkdir(parents=True, exist_ok=True)
                made.add(dst.parent)
            try:
                if f["mode"] == "link":
                    os.symlink(f["to"], dst)
                elif f["mode"] == "folder":
                    dst.mkdir(exist_ok=True)
                elif copied(rel, f["size"]):
                    if os.path.lexists(dst):  # a copy would go through a link into the other part
                        raise FileExistsError(rel)
                    shutil.copyfile(src, dst)
                    os.chmod(dst, 0o755 if f["mode"] == "555" else 0o644)
                else:
                    os.link(src, dst)
            except FileExistsError:
                raise Broken(f"{rel} comes from part {part.name} and from another part of the same lab") from None
            except FileNotFoundError:
                raise self._damaged(part, [f"{rel} is gone"], "while a lab was put together") from None
            except OSError as exc:
                if exc.errno == errno.EXDEV:
                    raise Machine(f"part {part.name} ({part.home}) and the runs ({to}) are on two file systems, so files cannot be linked: set PIPE_STORE, "
                                  "KILN_LAB_GAMES and PIPE_RUNS to the same one") from None
                if exc.errno in (errno.ENOSPC, errno.EDQUOT):
                    raise Machine(f"the disk of {to} is full") from None
                raise


def _hashes(paths):
    """SHA-256 of each file, None for a link or a folder. Several at once: hashing lets other threads run."""
    with ThreadPoolExecutor(4) as pool:
        yield from pool.map(lambda p: None if os.path.islink(p) or os.path.isdir(p) else file_hash(p), paths)


def _write(path, value):
    tmp = f"{path}.{os.getpid()}.{os.urandom(3).hex()}"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(value, f, ensure_ascii=False)
    os.replace(tmp, path)


_remove = system.remove
