# SPDX-License-Identifier: MIT
"""The local store: file bytes by SHA-256, results by step and key. A folder, nothing else.

Several engines may use it at once and any of them may be killed at any moment: everything is written under a temporary
name, synced and renamed. A blob is only given out after its hash was checked; a damaged one is moved aside and is a miss.
"""
import errno
import fcntl
import hashlib
import json
import os
import shutil
import time

from formats import SHA256, STORE_SCHEMA, PipeError, bad_outputs, canonical, check_result, infra, link_leaves, write_atomic
from keys import file_hash

DAY = 86400
CAP_GB = 60
ROOM_GB, SHORT_DAY = 60, 7200   # with less room than this on the drive, what a run used keeps its blobs for two hours, not for a day
CACHE_GB, CACHE_DAYS = 40, 14
KEPT_DAMAGED = 14 * DAY
FICLONE = 0x40049409   # linux/fs.h: a file that shares the other one's blocks (btrfs, xfs)


class Store:
    def __init__(self, root, create=True):
        """create=False: only looks (pipe plan) and leaves everything as it is; a store that is not there is empty."""
        self.looks = not create
        self.root = os.path.abspath(os.path.expanduser(root))
        # What a release may take is what releases made: the results and object caches of all other runs lie beside those. The files
        # themselves are one set, since each is checked by its hash
        self.trust = os.environ.get("PIPE_TRUST", "")
        if self.trust not in ("", "release"):
            raise PipeError(f"PIPE_TRUST is {self.trust!r}, must be release or nothing")
        self.rec, self.caches = (f"{self.root}/{d}" + (f".{self.trust}" if self.trust else "") for d in ("rec", "cache"))
        self.damaged = []     # hashes whose blob was not what its name says
        self._checked = {}    # path -> stat of a blob whose hash this process has checked
        fmt = f"{self.root}/format"
        try:
            with open(fmt, encoding="utf-8") as f:
                have = f.read().strip()
        except FileNotFoundError:
            if not create:
                return
            if any(os.path.isdir(f"{self.root}/{d}") for d in ("blob", "rec")) and not os.path.exists(fmt):  # not one that is being made right now
                raise PipeError(f"{self.root} holds a store without its format file: move the folder away, or point PIPE_STORE elsewhere") from None
            os.makedirs(self.root, exist_ok=True)
            write_atomic(fmt, f"{STORE_SCHEMA}\n".encode())
            have = str(STORE_SCHEMA)
        if have != str(STORE_SCHEMA):
            raise PipeError(f"the store {self.root} has format {have!r}, this pipe knows {STORE_SCHEMA}: use the pipe that made it, "
                            f"or point PIPE_STORE at another folder")
        if create:
            for d in ("blob", "rec", "tmp", "lock", "cache", "part"):
                os.makedirs(f"{self.root}/{d}", exist_ok=True)
            os.makedirs(self.rec, exist_ok=True)

    # ------------------------------------------------------------ bytes

    def _path(self, sha):
        if not SHA256.fullmatch(sha):
            raise ValueError(f"not a SHA-256: {sha!r}")
        return f"{self.root}/blob/{sha[:2]}/{sha}"

    def tmp(self):
        """A name for a new file that becomes a blob, or goes."""
        return f"{self.root}/tmp/{os.getpid()}-{os.urandom(6).hex()}"

    def adopt(self, tmp, sha):
        """Keeps a file written under tmp(), whose hash the writer has checked while writing."""
        self._settle(tmp, self._path(sha))

    def put_bytes(self, data):
        sha = hashlib.sha256(data).hexdigest()
        path = self._path(sha)
        if self.get(sha) is None:
            tmp = self.tmp()
            try:
                with open(tmp, "xb") as f:
                    f.write(data)
                self._settle(tmp, path)
            finally:
                gone(tmp)
        return sha

    def put_file(self, path, sha=None):
        """Keeps a file nobody writes to any more. Returns (sha256, size). The file itself may become read only (it is linked)."""
        sha = sha or file_hash(path)
        size, to = os.path.getsize(path), self._path(sha)
        if self.get(sha) is None:  # also when a damaged one lies there: what was just made takes its place
            tmp = self.tmp()
            try:
                link_or_copy(path, tmp)
                self._settle(tmp, to)
            finally:
                gone(tmp)
        return sha, size

    def _settle(self, tmp, path):
        os.chmod(tmp, 0o444)
        fd = os.open(tmp, os.O_RDONLY)
        try:
            os.fsync(fd)
        finally:
            os.close(fd)
        os.makedirs(os.path.dirname(path), exist_ok=True)
        os.replace(tmp, path)
        _touch(path)

    def get(self, sha):
        """Path of the bytes, or None. Never write to it."""
        path = self._path(sha)
        try:
            seen = _stat(path)
            if self._checked.get(path) == seen:
                return path
            if file_hash(path) != sha:
                self._set_aside(sha, path)
                return None
        except FileNotFoundError:
            return None
        except OSError as e:
            if e.errno == errno.EIO:  # the disk itself gives up on this file
                self.damaged.append(sha)
                return None
            raise
        if not self.looks:
            _touch(path)
        self._checked[path] = seen
        return path

    def _set_aside(self, sha, path):
        self.damaged.append(sha)
        if self.looks:
            return
        os.makedirs(f"{self.root}/damaged", exist_ok=True)
        try:
            os.replace(path, f"{self.root}/damaged/{sha}.{int(time.time())}")
        except FileNotFoundError:
            pass

    def read(self, sha):
        path = self.get(sha)
        if path is None:
            return None
        with open(path, "rb") as f:
            return f.read()

    # ------------------------------------------------------------ results

    def put_result(self, r):
        check_result(r)
        folder = f"{self.rec}/{r['step']}"
        os.makedirs(folder, exist_ok=True)
        write_atomic(f"{folder}/{r['key']}.json", json.dumps(r, ensure_ascii=False, indent=1).encode() + b"\n")

    def result(self, step, key):
        """The record, or None: not there, damaged, or of another format. What a release made is good for everybody."""
        return self._record(f"{self.rec}/{step}/{key}.json", step) or (None if self.trust else self._record(f"{self.root}/rec.release/{step}/{key}.json", step))

    @staticmethod
    def _record(path, step):
        try:
            with open(path, "rb") as f:
                r = check_result(json.loads(f.read()))
            return r if r["step"] == step and os.path.basename(path) == f"{r['key']}.json" else None
        except (FileNotFoundError, ValueError, TypeError, KeyError, AttributeError, PipeError):
            return None

    def last(self, step, n=1, verdict=None, cls=None, among=100):
        """The newest n records of a step, newest first; those of a verdict or a machine class are looked for among the newest 100."""
        folder = f"{self.rec}/{step}"
        try:
            names = [e for e in os.scandir(folder) if e.name.endswith(".json")]
        except FileNotFoundError:
            return []
        out = []
        for e in sorted(names, key=lambda e: -_mtime(e.path))[:among]:
            r = self._record(e.path, step)
            if r and (verdict is None or r["verdict"] == verdict) and (cls is None or r["class"] == cls):
                out.append(r)
                if len(out) == n:
                    break
        return out

    def usable(self, r):
        """A PASS whose every output is still here, whole."""
        return r["verdict"] == "PASS" and all(self.get(o["sha256"]) and (o["mode"] != "link" or self._target(o)) for o in r["outputs"])

    def _target(self, o):
        """Where a link among the outputs points to, or None if that is out of them: no step of ours keeps such a link (execute.py)."""
        data = self.read(o["sha256"]) if o["size"] < 4096 else None
        target = os.fsdecode(data) if data and b"\0" not in data else ""
        return target if target and not link_leaves(o["path"], target) else None

    def lay_out(self, r, folder):
        """Puts a result's outputs into a folder, read only. False if a blob is missing or damaged: make them again."""
        if bad_outputs(r["outputs"]):   # a record is checked when it is read; this is for what came another way
            raise PipeError(f"outputs that cannot be laid out: {bad_outputs(r['outputs'])}")
        for o in r["outputs"]:
            blob, to = self.get(o["sha256"]), os.path.join(folder, o["path"])
            if blob is None:
                return False
            os.makedirs(os.path.dirname(to), exist_ok=True)
            if o["mode"] == "link":
                target = self._target(o)
                if target is None:
                    return False
                os.symlink(target, to)
            elif o["mode"] == "755":  # a link would share the blob's mode
                copy(blob, to)
                os.chmod(to, 0o555)
            else:
                link_or_copy(blob, to)
        return True

    def cache(self, name, image):
        path = f"{self.caches}/{name}/{hashlib.sha256(image.encode()).hexdigest()[:16]}"
        os.makedirs(path, exist_ok=True)
        with open(f"{path}.used", "wb"):   # when it was used last: what reads the folder changes the folder's own times
            pass
        return path

    # ------------------------------------------------------------ several engines, and room

    def try_lock(self, *what):
        """A lock that ends with this process. None if somebody else has it."""
        path = f"{self.root}/lock/{hashlib.sha256(canonical(list(what))).hexdigest()[:32]}"
        while True:
            fd = os.open(path, os.O_RDWR | os.O_CREAT, 0o644)
            try:
                fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
                if os.fstat(fd).st_ino == os.stat(path).st_ino:
                    return fd
            except BlockingIOError:
                os.close(fd)
                return None
            except FileNotFoundError:
                pass
            os.close(fd)  # trim() took the file away between the two calls: a lock on it says nothing

    def _sweep(self):
        """What killed engines left behind, old locks, and damaged blobs that nobody looked at for two weeks."""
        now = time.time()
        for folder, age in (("tmp", DAY), ("damaged", KEPT_DAMAGED)):
            for e in os.scandir(f"{self.root}/{folder}") if os.path.isdir(f"{self.root}/{folder}") else ():
                if now - _mtime(e.path) > age:
                    _remove(e.path) if e.is_dir(follow_symlinks=False) else gone(e.path)
        for kept in ("rec", "rec.release"):
            for base, _, files in os.walk(f"{self.root}/{kept}"):
                for n in files:
                    if n.endswith(".tmp") and now - _mtime(f"{base}/{n}") > DAY:
                        gone(f"{base}/{n}")
        for e in os.scandir(f"{self.root}/lock"):
            if now - _mtime(e.path) > DAY:
                fd = os.open(e.path, os.O_RDWR)
                try:
                    fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
                    gone(e.path)
                except BlockingIOError:
                    pass
                finally:
                    os.close(fd)

    def _trim_caches(self):
        """A cache goes as a whole, since what lies in it may belong together: when no step used it for two weeks, and the one unused for
        longest while all of them take more than CACHE_GB. What was used in the last day stays: a step may be at work in it."""
        caches = []
        names = [n for d in ("cache", "cache.release") if os.path.isdir(f"{self.root}/{d}") for n in os.scandir(f"{self.root}/{d}")]
        for name in names:
            for e in os.scandir(name.path) if name.is_dir() else ():
                if e.is_dir(follow_symlinks=False):
                    caches.append((_mtime(f"{e.path}.used") or e.stat().st_mtime, _size(e.path), e.path))
        total = sum(size for _, size, _ in caches)
        for used, size, path in sorted(caches):
            idle = time.time() - used
            if idle < DAY or (idle < CACHE_DAYS * DAY and total <= CACHE_GB * 1e9):
                break
            gone(f"{path}.packed")   # first, or a later cache of this name would count as filled (packs.py)
            gone(f"{path}.used")
            tmp = self.tmp()
            os.rename(path, tmp)
            _remove(tmp)
            total -= size

    def trim(self):
        """Removes what was not used for longest until the blobs are under the store's cap (GB, in the file `cap`). What was used
        in the last day stays, so a running engine loses nothing; and a blob that is gone is only a miss. On a drive that gets full it is the
        last two hours: one night of releases can use three times the cap. part/ belongs to the labs, which tidy it themselves."""
        fd = self.try_lock("trim")
        if fd is None:
            return 0
        try:
            self._sweep()
            self._trim_caches()
            try:
                with open(f"{self.root}/cap", encoding="utf-8") as f:
                    cap = float(f.read()) * 1e9
            except FileNotFoundError:
                cap = CAP_GB * 1e9
            except ValueError:
                raise PipeError(f"{self.root}/cap must hold one number, the store's size in GB") from None
            blobs = []
            for a in os.scandir(f"{self.root}/blob"):
                for e in os.scandir(a.path):
                    try:
                        s = e.stat()
                    except FileNotFoundError:  # another engine moved it aside just now
                        continue
                    blobs.append((s.st_atime, s.st_size, e.path))
            total, freed, room = sum(b[1] for b in blobs), 0, free_bytes(self.root)
            for when, size, path in sorted(blobs):
                if total - freed <= cap or time.time() - when < (DAY if room + freed >= ROOM_GB * 1e9 else SHORT_DAY):
                    break
                gone(path)
                freed += size
            return freed
        finally:
            os.close(fd)


def copy(src, to):
    """The same bytes in a file of its own. Where the file system can share blocks between files it costs nothing."""
    with open(src, "rb") as a, open(to, "wb") as b:
        try:
            fcntl.ioctl(b.fileno(), FICLONE, a.fileno())
            return
        except OSError:
            pass
    shutil.copyfile(src, to)


def link_or_copy(src, to):
    try:
        os.link(src, to)
    except OSError as e:
        if e.errno not in (errno.EXDEV, errno.EPERM, errno.EMLINK, errno.EOPNOTSUPP):
            raise
        copy(src, to)
        shutil.copystat(src, to)


def free_bytes(path):
    s = os.statvfs(path)
    return s.f_bavail * s.f_frsize


def least_free(path):
    """So many bytes stay free on every disk that pipe writes to."""
    s = os.statvfs(path)
    return min(0.05 * s.f_blocks * s.f_frsize, 20e9)


def disk_full(e, where):
    return infra(f"the disk of {where} is full ({e.strerror}): make room, then start the same command again; what is done stays done")


def _stat(path):
    s = os.stat(path)
    return s.st_ino, s.st_size, s.st_mtime_ns


def _touch(path):
    """Notes the use in the access time. The time of change stays: a step's inputs are links to these files and are compared by it."""
    try:
        os.utime(path, ns=(time.time_ns(), os.stat(path).st_mtime_ns))
    except (FileNotFoundError, PermissionError):
        pass


def _size(folder):
    """What the files in it take on the disk."""
    total = 0
    for base, _, files in os.walk(folder):
        for n in files:
            try:
                total += os.lstat(f"{base}/{n}").st_blocks * 512
            except FileNotFoundError:
                continue
    return total


def open_walk(folder):
    """os.walk that also gets into folders which a step closed, by opening them."""
    os.chmod(folder, 0o755)
    for base, dirs, files in os.walk(folder):
        for d in dirs:
            if not os.path.islink(f"{base}/{d}"):
                try:
                    os.chmod(f"{base}/{d}", 0o755)
                except (FileNotFoundError, PermissionError):
                    pass
        yield base, dirs, files


def _remove(folder):
    for _ in open_walk(folder):
        pass
    shutil.rmtree(folder, ignore_errors=True)


def _mtime(path):
    try:
        return os.stat(path).st_mtime
    except FileNotFoundError:
        return 0.0


def gone(path):
    try:
        os.unlink(path)
    except FileNotFoundError:
        pass
