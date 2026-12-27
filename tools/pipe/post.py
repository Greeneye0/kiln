# SPDX-License-Identifier: MIT
"""The post box of a run that was started from another machine (below: the door), and the program that empties it.

The run and the door never talk directly: the connection between them may end at any time, and the run goes on without it.
So a message is a file, and it stays until the other side has it.

    FOLDER/out/<n>.json   from here to the door; stays until the door has said that it has it
    FOLDER/in/<n>.json    from the door; taken away when read
    FOLDER/door           its time is when the door was last heard
    FOLDER/lock           held by the engine (or helper) that works with this post box
    FOLDER/pipe           the program that works with this post box: `pipe talk` is started from there
    FOLDER/run            the folder of the engine's run, once it has one
    FOLDER/end.json       {"exit": 1, "error": "..."}: the engine ended by itself, and how

`pipe talk FOLDER` is what the door starts over its connection. README.md lists the messages.
"""
import codecs
import fcntl
import json
import os
import queue
import select
import sys
import threading
import time

from formats import POST_SCHEMA, write_atomic

SILENT_S = float(os.environ.get("PIPE_DOOR_SILENT_S", 20))   # so long without a word, and the door counts as away
FIRST_S = float(os.environ.get("PIPE_DOOR_FIRST_S", 30))     # so long an engine waits for its first word
BEAT_S = 4.0
LOG_TAIL = 200_000       # bytes of a red step's log that go to the door


class Away(Exception):
    """Nobody answers at the other end. Never an error of the run: it goes on with what it has here."""


class Post:
    def __init__(self, folder):
        self.folder = os.path.abspath(os.path.expanduser(folder))
        for d in ("in", "out"):
            os.makedirs(f"{self.folder}/{d}", exist_ok=True)
        self._last = 0
        self._mx = threading.Lock()

    def _put(self, where, message):
        with self._mx:  # numbers follow the clock, so they go on where an earlier process stopped
            self._last = max(self._last + 1, time.time_ns())
            n = self._last
        write_atomic(f"{self.folder}/{where}/{n}.json", json.dumps({"schema": POST_SCHEMA, **message}, ensure_ascii=False).encode())
        return n

    def send(self, **message):
        return self._put("out", message)

    def deliver(self, message):
        """The door's side: into the hands of the run."""
        return self._put("in", message)

    def _names(self, where):
        return sorted((n for n in os.listdir(f"{self.folder}/{where}") if n.endswith(".json") and n[:-5].isdigit()), key=lambda n: int(n[:-5]))

    def take(self):
        """What came from the door since the last look, oldest first."""
        out = []
        for name in self._names("in"):
            path = f"{self.folder}/in/{name}"
            try:
                with open(path, "rb") as f:
                    m = json.loads(f.read())
                os.unlink(path)
            except (FileNotFoundError, ValueError):
                continue
            if m.get("schema") == POST_SCHEMA:
                out.append(m)
        return out

    def waiting(self, but=()):
        """[(number, message)] that the door does not have yet, without the numbers in `but`."""
        out = []
        for name in self._names("out"):
            if int(name[:-5]) in but:
                continue
            try:
                with open(f"{self.folder}/out/{name}", "rb") as f:
                    out.append((int(name[:-5]), json.loads(f.read())))
            except (FileNotFoundError, ValueError):
                continue
        return out

    def has_it(self, n):
        try:
            os.unlink(f"{self.folder}/out/{int(n)}.json")
        except FileNotFoundError:
            pass

    def heard(self):
        with open(f"{self.folder}/door", "ab"):
            os.utime(f"{self.folder}/door")

    def there(self):
        """Was the door heard lately?"""
        try:
            return time.time() - os.stat(f"{self.folder}/door").st_mtime < SILENT_S
        except FileNotFoundError:
            return False

    # ------------------------------------------------------------ the engine that works with it

    def hold(self):
        """Says that an engine is at work here, until this process ends. False if there is one already."""
        fd = os.open(f"{self.folder}/lock", os.O_RDWR | os.O_CREAT, 0o644)
        try:
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            os.close(fd)
            return False
        self._held = fd
        write_atomic(f"{self.folder}/pipe", f"{os.path.dirname(os.path.abspath(__file__))}/pipe".encode() + b"\n")
        try:
            os.unlink(f"{self.folder}/end.json")
        except FileNotFoundError:
            pass
        return True

    def held(self):
        try:
            fd = os.open(f"{self.folder}/lock", os.O_RDONLY)
        except FileNotFoundError:
            return False
        try:
            fcntl.flock(fd, fcntl.LOCK_SH | fcntl.LOCK_NB)
            return False
        except BlockingIOError:
            return True
        finally:
            os.close(fd)

    def says_run(self, path):
        write_atomic(f"{self.folder}/run", path.encode() + b"\n")

    def run(self):
        try:
            with open(f"{self.folder}/run", encoding="utf-8") as f:
                return f.read().strip()
        except FileNotFoundError:
            return ""

    def says_end(self, code, error=""):
        write_atomic(f"{self.folder}/end.json", json.dumps({"exit": code, "error": error}).encode() + b"\n")

    def end(self):
        try:
            with open(f"{self.folder}/end.json", "rb") as f:
                return json.loads(f.read())
        except (FileNotFoundError, ValueError):
            return None


class Line:
    """A post box in use. One thread reads it: ask() waits for the answer to a question, everything else is in `mail`."""

    def __init__(self, post):
        self.post = post
        self.mail = queue.SimpleQueue()
        self._open = {}
        self._mx = threading.Lock()
        self._over = threading.Event()
        threading.Thread(target=self._read, daemon=True, name="post").start()

    def _read(self):
        while not self._over.wait(0.05):
            for m in self.post.take():
                if "re" in m:
                    with self._mx:
                        waits = self._open.pop(m["re"], None)
                    if waits:
                        waits.put(m)
                else:
                    self.mail.put(m)

    def ask(self, what, patience_s=120.0, **fields):
        """Asks the door and returns its answer. Raises Away when it is not there, or says nothing for patience_s."""
        if not self.post.there():
            raise Away("the door is not there")
        number, answer = os.urandom(8).hex(), queue.SimpleQueue()
        with self._mx:
            self._open[number] = answer
        self.post.send(ask=what, id=number, **fields)
        until = time.monotonic() + patience_s
        while True:
            try:
                m = answer.get(timeout=0.5)
                break
            except queue.Empty:
                if self._over.is_set() or not self.post.there() or time.monotonic() > until:
                    with self._mx:
                        self._open.pop(number, None)
                    raise Away(f"no answer to {what!r}") from None
        if m.get("no"):
            raise Away(str(m["no"]))
        return m

    def news(self):
        out = []
        while True:
            try:
                out.append(self.mail.get_nowait())
            except queue.Empty:
                return out

    def close(self):
        self._over.set()


# ---------------------------------------------------------------- pipe talk

def talk(folder, place, begin=0, stdin=None, stdout=None):
    """Between the post box and this program's own stdin and stdout, one JSON object a line, until stdin ends.

    To the door:   {"mail": n, "message": {…}}   {"plan": {…}}   {"journal": <bytes of it so far>, "text": "…"}
                   {"result": {…}, "log": "the end of a red step's log" or null}   {"engine": "works" | "none", "end": {…} or null}
                   {"beat": 1} every few seconds
    From the door: {"ack": n}   {"beat": 1}   {"message": {…}}
    begin: how many bytes of the journal the door has already. place: the store with the logs."""
    import runs
    import store as stores
    post, store = Post(folder), None
    source, sink = stdin or sys.stdin.buffer, stdout or sys.stdout.buffer
    fd = source.fileno()
    os.set_blocking(fd, False)
    sent, last, at, planned, rest, beat = set(), None, begin, False, b"", 0.0

    def say(**line):
        sink.write(json.dumps(line, ensure_ascii=False).encode() + b"\n")
        sink.flush()

    while True:
        ready = select.select([fd], [], [], 0.05)[0]
        if ready:
            data = os.read(fd, 1 << 20)
            if not data:
                return 0
            *lines, rest = (rest + data).split(b"\n")
            for raw in lines:
                try:
                    m = json.loads(raw)
                except ValueError:
                    continue
                post.heard()
                if "ack" in m:
                    post.has_it(m["ack"])
                    sent.discard(m["ack"])
                elif "message" in m:
                    post.deliver(m["message"])
        # The state first, then what is there: nothing that was written before the engine ended is missed.
        state = ("works" if post.held() else "none", post.end())
        for n, m in post.waiting(sent):
            sent.add(n)
            say(mail=n, message=m)
        path = post.run()
        if path:
            run = runs.Run(path)
            if store is None or path != folder_of_it:   # a cold run has a store of its own
                store, folder_of_it = stores.Store(f"{path}/store" if os.path.isdir(f"{path}/store") else place, create=False), path
            if not planned and os.path.exists(f"{path}/plan.json"):
                say(plan=run.plan(), folder=path)
                planned = True
            while planned and at != (at := _journal(run, store, at, say)):
                pass   # all of it: an engine that has ended is only said to have when the door has its last line
        if state != last:
            last = state
            say(engine=state[0], end=state[1])
        if time.monotonic() - beat > BEAT_S:
            beat = time.monotonic()
            say(beat=1)


def _same_length(e):
    """In the place of bytes that are no text, as many bytes: both sides count them."""
    return "?" * (e.end - e.start), e.end


codecs.register_error("same-length", _same_length)


def _journal(run, store, at, say):
    """Whole lines that are new, and the results they speak of."""
    try:
        with open(run.journal_path, "rb") as f:
            f.seek(at)
            data = f.read(1 << 20)
            data += b"" if data.endswith(b"\n") else f.readline()
    except FileNotFoundError:
        return at
    data = data[:data.rfind(b"\n") + 1]
    if not data:
        return at
    for raw in data.splitlines():
        try:
            e = json.loads(raw)
        except ValueError:
            continue
        if e.get("ev") != "end":
            continue
        r = run.result(e["step"])
        if r:
            text = store.read(r["log"].removeprefix("sha256:")) if r["log"] and r["verdict"] != "PASS" else None
            say(result=r, log=text[-LOG_TAIL:].decode(errors="replace") if text is not None else None)
    say(journal=at + len(data), text=data.decode(errors="same-length"))
    return at + len(data)
