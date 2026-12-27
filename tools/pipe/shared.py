# SPDX-License-Identifier: MIT
"""The store that several machines share: an S3 bucket behind the door (post.py).

This side never has a key. It asks the door for addresses that are signed for one object and a short time: to read a named
blob, or to write under incoming/<run>/. What was written there counts only after the door has checked its hash and copied it
into place. A blob's hash is checked here on every read; a wrong one is a miss, and the door is told.
Without the door, or without the bucket, everything goes on with the store of this machine.
"""
import concurrent.futures
import hashlib
import http.client
import os
import queue
import ssl
import threading
import time
import urllib.parse

import formats
import store as stores
from formats import PipeError
from post import Away

AT_ONCE = 16             # transfers side by side
MANY = 200               # files of one step: from here on they go beside the others, not before them
MANY_AT_ONCE = 64
TRIES = 3
BLOCK = 1 << 20
QUIET_S = 30             # a connection that brings nothing for so long is given up
NOTED = 1 << 30          # a log or a key's inputs may have so many bytes at most


def shareable(step, image):
    """May its result be taken on another machine? A fetch is held by the SHA-256 it names; a build only by its image."""
    return step.kind == "fetch" or (step.reused and not image.startswith("unsealed"))


class Refused(OSError):
    """The bucket answered, and said no."""


class Wire:
    """HTTP connections that stay open, one for each thread and host."""

    def __init__(self):
        self._mine = threading.local()
        self._tls = ssl.create_default_context()

    def ask(self, method, url, body=None, headers=()):
        """Sends one request and returns the response, whose body the caller reads to its end (or calls drop)."""
        u = urllib.parse.urlsplit(url)
        have = self._mine.__dict__.setdefault("open", {})
        for fresh in (False, True):
            c = have.get((u.scheme, u.netloc))
            if c is None:
                fresh = True
                more = {"context": self._tls} if u.scheme == "https" else {}
                c = (http.client.HTTPSConnection if more else http.client.HTTPConnection)(u.netloc, timeout=QUIET_S, blocksize=BLOCK, **more)
                have[u.scheme, u.netloc] = c
            try:
                if hasattr(body, "seek"):
                    body.seek(0)
                c.request(method, u.path + (f"?{u.query}" if u.query else ""), body=body, headers=dict(headers))
                return c.getresponse()
            except (OSError, http.client.HTTPException):
                self.drop(url)
                if fresh:
                    raise   # an old connection may simply have been closed by the other side: once more with a new one

    def drop(self, url):
        u = urllib.parse.urlsplit(url)
        c = self._mine.__dict__.setdefault("open", {}).pop((u.scheme, u.netloc), None)
        if c:
            c.close()


class Shared:
    def __init__(self, store, line, say=print):
        self.store, self.line, self.say = store, line, say
        self.kept = set()        # hashes that are in the shared store for certain
        self.down = self.up = 0  # bytes
        self.stop = threading.Event()    # ends every transfer
        self.enough = threading.Event()  # ends those that bring something: no new step will need it
        self._wire = Wire()
        self._pool = concurrent.futures.ThreadPoolExecutor(AT_ONCE, thread_name_prefix="blob")
        self._many = concurrent.futures.ThreadPoolExecutor(MANY_AT_ONCE, thread_name_prefix="blobs")
        self._offers = queue.Queue()
        self._offered, self._reported = set(), set()
        self._left = 0
        self._mx = threading.Condition()
        for _ in range(3):
            threading.Thread(target=self._send_offers, daemon=True, name="offer").start()

    def _each(self, do, blobs):
        """do(blob) for all of them side by side. The thousands of small files of one step (the docs) have threads of their own: every other
        transfer would wait behind them, until the machines gave each other up."""
        return list((self._many if len(blobs) > MANY else self._pool).map(do, blobs))

    # ------------------------------------------------------------ from the shared store

    def look(self, step, key):
        """The record alone, or None."""
        try:
            return self._record(self.line.ask("find", step=step, key=key).get("record"), step, key)
        except Away:
            return None

    @staticmethod
    def _record(r, step, key):
        try:
            return r if r and formats.check_result(r) and (r["step"], r["key"], r["verdict"]) == (step, key, "PASS") else None
        except PipeError:
            return None

    def find(self, step, key):
        """Brings a result with all its blobs into the store of this machine. False: it is not there, or not whole."""
        r = self.look(step, key)
        if r is None:
            return False
        needed = {o["sha256"]: o["size"] for o in r["outputs"]}
        if not self.fetch(needed):
            return False
        self.kept.update(needed)
        if not r["image"].startswith("unsealed+"):   # a check's are not sent (blobs_of)
            self.fetch({x: None for x in (r["key"], (r["log"] or "").removeprefix("sha256:")) if x})   # for pipe why and pipe log only
        self.store.put_result(r)
        return True

    def fetch(self, blobs):
        """{hash: size or None} into the store of this machine. False if one of them cannot be had."""
        todo = [s for s in blobs if self.store.get(s) is None]
        if not todo:
            return True
        size = sum(blobs[s] or 0 for s in todo)
        if size > stores.free_bytes(self.store.root) - stores.least_free(self.store.root):
            self.say(f"{size >> 20} MB of the shared store do not fit on the disk of {self.store.root}")
            return False
        try:
            addresses = self.line.ask("get", blobs=todo)["get"]
        except Away:
            return False
        if not all(addresses.get(s) for s in todo):
            return False
        return all(self._each(lambda s: self._bring(s, addresses[s], blobs[s]), sorted(todo, key=lambda s: -(blobs[s] or 0))))

    def _bring(self, sha, url, size=None):
        """size: what it must have. None for a log or a key's inputs, whose size nobody noted."""
        for n in range(TRIES):
            if self.enough.is_set():
                return False
            tmp = self.store.tmp()
            try:
                r = self._wire.ask("GET", url)
                if r.status != 200:
                    r.read()
                    if r.status == 404:
                        return False
                    raise Refused(f"HTTP {r.status}")
                hash_, got, whole, most = hashlib.sha256(), 0, r.length, NOTED if size is None else size
                with open(tmp, "xb") as f:
                    while data := r.read(BLOCK):
                        hash_.update(data)
                        f.write(data)
                        got += len(data)
                        if self.enough.is_set() or got > most:
                            self._wire.drop(url)
                            if got > most:
                                self.say(f"the blob {sha} in the shared store is bigger than the {most} bytes it was said to have; it counts as not stored")
                                self._report(sha)
                            return False
                if whole is not None and got != whole:
                    raise OSError(f"the connection ended after {got} of {whole} bytes")
                if hash_.hexdigest() != sha:
                    self.store.damaged.append(sha)
                    self._report(sha)
                    self.say(f"ALARM: the blob {sha} in the shared store is not what its name says; it counts as not stored")
                    return False
                self.store.adopt(tmp, sha)
                self.down += got
                return True
            except (OSError, http.client.HTTPException) as e:
                if isinstance(e, OSError) and e.errno in (28, 122):   # the disk of this machine is full: not the network's fault
                    raise
                self._wire.drop(url)
                time.sleep(0.2 * 4 ** n)
            finally:
                try:
                    os.unlink(tmp)
                except FileNotFoundError:
                    pass
        return False

    def _report(self, sha):
        """Tells the door of a damaged blob, once."""
        with self._mx:
            if sha in self._reported:
                return
            self._reported.add(sha)
        self.line.post.send(damaged=sha)

    # ------------------------------------------------------------ into the shared store

    def blobs_of(self, r):
        """{hash: size} of everything a result speaks of that is here. Of a check only what it made: a thousand logs and keys would take longer
        to send than the checks to run, and who takes a check works its key out."""
        out = {o["sha256"]: o["size"] for o in r["outputs"]}
        for sha in () if r["image"].startswith("unsealed+") else (r["key"], (r["log"] or "").removeprefix("sha256:")):
            path = self.store.get(sha) if sha else None
            if path:
                out[sha] = os.path.getsize(path)
        return out

    def offer(self, r, record):
        """Sends a result's blobs, and the record too if others may take it, while the run goes on."""
        with self._mx:
            if (r["step"], r["key"], record) in self._offered:
                return
            self._offered.add((r["step"], r["key"], record))
            self._left += 1
        self._offers.put((r, record))

    def _send_offers(self):
        while True:
            r, record = self._offers.get()
            try:
                self.give(self.blobs_of(r), r if record else None)
            except Away:
                with self._mx:   # asked for again, it may be tried again
                    self._offered.discard((r["step"], r["key"], record))
            except Exception as e:  # never the run's fault: the shared store only saves time
                self.say(f"the result of {r['step']} was not put into the shared store: {type(e).__name__}: {e}")
            finally:
                with self._mx:
                    self._left -= 1
                    self._mx.notify_all()

    def has(self, r):
        """Are all outputs of this result in the shared store?"""
        return all(o["sha256"] in self.kept for o in r["outputs"])

    def give(self, blobs, record=None, pack=None):
        """Sends these blobs {hash: size}. Raises Away without the door; returns those that were not taken. pack: what the blob
        is for a cache (packs.py)."""
        new = {s: n for s, n in blobs.items() if s not in self.kept}
        if not new and record is None and pack is None:
            return []
        addresses = self.line.ask("put", blobs=[[s, n] for s, n in new.items()])["put"] if new else {}
        send = [s for s in new if addresses.get(s)]
        bad = [s for s, ok in zip(send, self._each(lambda s: self._send(s, addresses[s]), send)) if not ok]
        if bad:
            record = pack = None
        answer = self.line.ask("keep", patience_s=900, blobs=[[s, n] for s, n in new.items() if s not in bad], record=record, pack=pack)
        self.kept.update(answer.get("kept", ()))
        for sha, why in answer.get("refused", {}).items():
            if sha == "the result" and record and record["image"].startswith("unsealed+"):
                continue   # a door that takes no checks yet: nothing is lost but the taking
            self.say(f"the shared store did not take {sha[:12]}: {why}")
        return [s for s in new if s not in self.kept]

    def _send(self, sha, to):
        path = self.store.get(sha)
        for n in range(TRIES if path else 0):
            if self.stop.is_set():
                return False
            try:
                with open(path, "rb") as f:
                    size = os.path.getsize(path)
                    r = self._wire.ask("PUT", to["url"], body=f if size else b"", headers={**to.get("headers", {}), "Content-Length": str(size)})
                    r.read()
                if r.status not in (200, 201, 204):
                    raise Refused(f"HTTP {r.status}")
                self.up += size
                return True
            except (OSError, http.client.HTTPException):
                self._wire.drop(to["url"])
                time.sleep(0.2 * 4 ** n)
        return False

    def busy(self, n):
        """Counts work that wait() waits for."""
        with self._mx:
            self._left += n
            self._mx.notify_all()

    def wait(self, longest_s):
        """Until everything offered is sent. False if some is left after that time, or the door has gone."""
        until = time.monotonic() + longest_s
        with self._mx:
            while self._left:
                if time.monotonic() > until or not self.line.post.there():
                    return False
                self._mx.wait(0.2)
        return True

    def close(self):
        self.stop.set()
        self.enough.set()
        for pool in (self._pool, self._many):
            pool.shutdown(wait=False, cancel_futures=True)
