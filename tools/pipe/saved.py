# SPDX-License-Identifier: MIT
"""The build image on a machine that does not have it: from the shared store in a minute, else built here in five.

It lies there as one file, `docker save | zstd`, and is asked for like the packs of an object cache with the name NAME, for the digest of the
image's contents. The file's SHA-256 is checked before Docker sees a byte of it (shared.py); then pipeline/image/image.py reads the image that
Docker has whole and compares it with built.toml, and builds it here if it is another one. The image is private: it goes into no other store."""
import os
import shutil
import subprocess
import sys
import threading

import seal
import store as stores
from formats import infra
from post import Away

NAME = "build-image"
LONGEST_S = 1800
ROOM = 12e9              # so much is asked for beside what always stays free, before the image is saved


class Saved:
    def __init__(self, shared, store, say=print):
        self.shared, self.store, self.say = shared, store, say

    def bring(self):
        """Before the first sealed step. Afterwards the image is here, or the reason why not is raised."""
        images, contents = seal.images(), seal.digest()
        there = self._there(contents)
        if not self._here(images):
            if not shutil.which("docker"):
                raise infra("no Docker on this machine, and this step runs in the build image: ask for a machine with Docker (tools/run pipe run TARGET --need docker)")
            if there:
                self._load(there[-1])
            r = subprocess.run([sys.executable, f"{images.HERE}/image.py", "build"], stdin=subprocess.DEVNULL)   # looks first, whatever was loaded
            if r.returncode:
                raise infra(f"the build image is not on this machine and could not be made (exit {r.returncode}): its last lines are above, in the engine's own output")
        if there == []:
            self.shared.busy(1)
            threading.Thread(target=self._keep, args=(images.tag(contents), contents), daemon=True, name="save image").start()

    @staticmethod
    def _here(images):
        try:
            images.ready()
            return True
        except images.ImageError:   # not here, or another one: image.py says which
            return False

    def _there(self, contents):
        """What the shared store has of it, None if nobody answers."""
        try:
            return self.shared.line.ask("packs", name=NAME, image=contents)["packs"]
        except Away:
            return None

    def _load(self, p):
        try:
            if not self.shared.fetch({p["sha256"]: p["size"]}):
                return self.say("the build image did not come from the shared store: it is built here")
            path = self.store.get(p["sha256"])
            with open(path, "rb") as f:
                ok, said = _pipe(["zstd", "-dc"], ["docker", "load"], f, subprocess.PIPE)
            stores.gone(path)
            self.say(f"the build image came from the shared store, {p['size'] >> 20} MB" if ok else f"docker did not load the saved build image: {said}")
        except (OSError, subprocess.TimeoutExpired) as e:
            self.say(f"the saved build image was not loaded: {type(e).__name__}: {e}")

    def _keep(self, tag, contents):
        """For the next machine, while the run goes on."""
        tmp = self.store.tmp()
        try:
            if not shutil.which("zstd") or stores.free_bytes(self.store.root) < stores.least_free(self.store.root) + ROOM:
                return self.say("the build image was not saved: no zstd here, or too little room")
            with open(tmp, "xb") as f:
                ok, said = _pipe(["nice", "docker", "save", tag], ["nice", "zstd", "-T0", "-3", "-q"], subprocess.DEVNULL, f)
            if not ok:
                return self.say(f"the build image was not saved: {said}")
            sha, size = stores.file_hash(tmp), os.path.getsize(tmp)
            self.store.adopt(tmp, sha)
            if not self.shared.give({sha: size}, pack={"name": NAME, "image": contents, "sha256": sha, "size": size}):
                self.say(f"the build image is in the shared store, {size >> 20} MB")
            stores.gone(self.store.get(sha) or tmp)
        except Away:
            pass   # the next machine that has it tries again
        except Exception as e:  # noqa: BLE001 - it only saves time
            self.say(f"the build image was not saved: {type(e).__name__}: {e}")
        finally:
            stores.gone(tmp)
            self.shared.busy(-1)


def _pipe(first, second, source, sink):
    """first | second. (did both end well, what they said)"""
    a = subprocess.Popen(first, stdin=source, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    b = subprocess.Popen(second, stdin=a.stdout, stdout=sink, stderr=subprocess.PIPE)
    a.stdout.close()   # so that the first one hears when the second one ends
    said = b""
    try:
        said = b.communicate(timeout=LONGEST_S)[1]
        a.wait(60)
    finally:
        for p in (a, b):
            if p.poll() is None:
                p.kill()
                p.wait()
        words = (a.stderr.read() + (said if b.returncode else b"")).decode(errors="replace").strip()[-300:]
        a.stderr.close()
    return a.returncode == 0 and b.returncode == 0, words or f"exit {a.returncode} and {b.returncode}"
