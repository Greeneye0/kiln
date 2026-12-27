# SPDX-License-Identifier: MIT
"""Object caches for machines that are new: what one machine compiled comes to the next one as packs in the shared store.

Only the caches that `[settings] shared_caches` names travel. Their files must be written once, under a name that says what is in them
(ccache, sccache). Steps outside the build image run with whatever a machine has, so theirs stay there, but for those that `unsealed_caches` names:
their files' names hold the compiler and every header too, and another machine finds only what it would have made itself. In a release's lane
(PIPE_TRUST) the door gives only packs that releases and their checks made, and hides nobody else's among them. Nothing of such a cache is in
what a release ships: that is made in the image. A pack is a tar of the files that no pack had yet. Hidden files, `tmp`, `stats`, `*.lock` and `*.conf` stay here.
A cache only saves time: whatever goes wrong here is said and forgotten.
"""
import hashlib
import os
import shutil
import tarfile
import threading

import formats
import store as stores
from post import Away

CAP = 2 << 30            # bytes in one pack at most; the newest files go first
SMALL = 1 << 20          # less than this is not worth a pack


class Packs:
    def __init__(self, shared, store, names, say=print, unsealed=()):
        self.shared, self.store, self.names, self.say, self.unsealed = shared, store, set(names), say, set(unsealed)
        self._full = {}      # (name, image) -> lock, held while it is being filled
        self._mx = threading.Lock()
        self._filled = set()

    def _from(self, name, image):
        """The image that this cache's packs belong to, or None: it does not travel. Outside the image it is no machine's in particular."""
        if image.startswith("unsealed"):
            return "unsealed" if name in self.unsealed else None
        return image if name in self.names else None

    @staticmethod
    def _known(folder):
        """The files that are in some pack: a list beside the folder."""
        try:
            with open(f"{folder}.packed", encoding="utf-8", errors="surrogateescape") as f:
                return set(f.read().split("\n")) - {""}
        except FileNotFoundError:
            return set()

    def _note(self, folder, names):
        with open(f"{folder}.packed", "a", encoding="utf-8", errors="surrogateescape") as f:
            f.write("".join(f"{n}\n" for n in names))

    def _lock(self, name, image):
        with self._mx:
            return self._full.setdefault((name, image), threading.Lock())

    def fill(self, name, image, folder):
        """Before a step that uses the cache: brings the packs this machine does not have."""
        if not self._from(name, image):
            return
        with self._lock(name, image):
            if (name, image) in self._filled:
                return
            try:
                packs = self.shared.line.ask("packs", name=name, image=self._from(name, image))["packs"]
                known = self._known(folder)
                todo = {p["sha256"]: p["size"] for p in packs if f"pack:{p['sha256']}" not in known}
                if todo and not self.shared.fetch(todo):
                    self.say(f"the cache {name} did not come whole: some of it is compiled again")
                for sha in todo:
                    path = self.store.get(sha)
                    if path:
                        self._note(folder, [*self._unpack(path, folder), f"pack:{sha}"])
                        stores.gone(path)   # its files are in the cache now
                if todo:
                    self.say(f"the cache {name} got {len(todo)} packs, {sum(todo.values()) >> 20} MB")
                self._filled.add((name, image))
            except Away:
                pass
            except Exception as e:  # noqa: BLE001
                self._filled.add((name, image))
                self.say(f"the cache {name} was not filled: {type(e).__name__}: {e}")

    @staticmethod
    def _unpack(path, folder):
        names = []
        with tarfile.open(path, "r:") as t:
            for m in t:
                to = os.path.join(folder, m.name)
                if not m.isreg() or m.issparse() or not _belongs(m.name):
                    continue
                names.append(m.name)
                if os.path.exists(to):
                    continue
                os.makedirs(os.path.dirname(to), exist_ok=True)
                tmp = f"{folder}/.{os.urandom(8).hex()}.tmp"
                with open(tmp, "xb") as f:
                    shutil.copyfileobj(t.extractfile(m), f, 1 << 20)
                os.chmod(tmp, m.mode & 0o755)
                os.utime(tmp, (m.mtime, m.mtime))
                os.replace(tmp, to)
        return names

    def keep(self, name, image, folder):
        """After a step that used the cache and passed: what is new in it becomes a pack, while the run goes on."""
        if self._from(name, image) and self.shared.line.post.there():
            threading.Thread(target=self._keep, args=(name, image, folder), daemon=True, name=f"pack {name}").start()

    def _keep(self, name, image, folder):
        self.shared.busy(1)
        tmp = self.store.tmp()
        try:
            with self._lock(name, image):
                known, new, size = self._known(folder), [], 0
                for path, s in sorted(self._files(folder), key=lambda x: -x[1].st_mtime_ns):
                    if path not in known and size + s.st_size <= CAP:
                        new.append(path)
                        size += s.st_size
                if size < SMALL:
                    return
                hash_ = hashlib.sha256()
                with open(tmp, "xb") as f, tarfile.open(fileobj=_Hashed(f, hash_), mode="w|") as t:
                    for path in new:
                        try:
                            t.add(f"{folder}/{path}", path, recursive=False)
                        except FileNotFoundError:
                            continue   # the compiler tidied it away
                sha, size = hash_.hexdigest(), os.path.getsize(tmp)
                self.store.adopt(tmp, sha)
                if not self.shared.give({sha: size}, pack={"name": name, "image": self._from(name, image), "sha256": sha, "size": size}):
                    self._note(folder, [*new, f"pack:{sha}"])
                    self.say(f"the cache {name} gave a pack of {len(new)} files, {size >> 20} MB")
                stores.gone(self.store.get(sha) or tmp)
        except Away:
            pass   # the next step that uses it tries again
        except Exception as e:  # noqa: BLE001
            self.say(f"the cache {name} was not packed: {type(e).__name__}: {e}")
        finally:
            stores.gone(tmp)
            self.shared.busy(-1)

    @staticmethod
    def _files(folder):
        for base, dirs, files in os.walk(folder):
            dirs[:] = [d for d in dirs if d != "tmp" and not d.startswith(".")]
            for n in files:
                full = os.path.join(base, n)
                path = os.path.relpath(full, folder)
                try:
                    if _belongs(path) and not os.path.islink(full):
                        yield path, os.stat(full)
                except FileNotFoundError:
                    continue


def _belongs(path):
    """Is this a file of the cache that may travel? Not its settings and counters: another machine must not set them here."""
    *folders, name = path.split("/")
    return formats.inside(path) and "\n" not in path and not any(d == "tmp" or d.startswith(".") for d in folders) and \
        not name.startswith(".") and name != "stats" and not name.endswith((".lock", ".tmp", ".conf"))


class _Hashed:
    def __init__(self, f, hash_):
        self._f, self._hash = f, hash_

    def write(self, data):
        self._hash.update(data)
        return self._f.write(data)
