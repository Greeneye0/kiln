# SPDX-License-Identifier: MIT
"""A server that stays while somebody writes a scenario: `pipe lab try ID` keeps it, `pipe lab ask ID STEP` does one more thing on it.

What a kept server says is no result, and nothing makes it one: no record.json and no result.json is ever written, no verdict is worked out, both
commands end with code 5 (STOPPED) at best, a step of the engine may not use them, and what they wrote is gone when they end.

After each save the scenario is read again. The steps go on from the first one that changed: what came after it is forgotten (events, log lines, names),
things that later steps spawned are taken away, players who left come back. A changed lab mod is built and loaded again in the running server, and all steps
are played. When `[server]`, a player or a step before a restart changed, there is a new server. So the world is not what a run has: `pipe lab run` says what holds.

It ends by itself: after its minutes (when this process hangs, its keeper ends both half a minute later), when whoever called it is gone (its parent process, or its input when that is a pipe or a terminal), and when a run has
waited too long for a place on this machine. Nothing is left then; what a killed one leaves, the next run or try removes (run.py, sweep).

    <runs>/try-…/lab-N/    the server's folder          <runs>/.tries/<id>.sock    where `ask` finds it
"""
import ast
import base64
import collections
import contextlib
import json
import os
from pathlib import Path
import re
import select
import shlex
import shutil
import signal
import socket
import subprocess
import threading
import time
import tomllib

from . import expect, judge, run as runner, scenario as scenarios, server as servers, system, verbs
from .expect import Wrong, show
from .mods import Mods
from .play import Broken, Lab, Machine, NotDone, ServerGone, Stopped

MINUTES, MOST_MINUTES = 20, 60
LOOK_S = 0.25            # how often the files are looked at
WAITS_S = 120            # so long a run waits for a place on this machine before a kept server makes room for it
RELOAD_S = 60
NOT_OURS = re.compile(r"(^|/)(__pycache__|bin|obj)/|(^|/)\.|~$|\.sw.$|\.tmp$")   # what editors and builds leave
NO_RESULT = "no result: only `pipe lab run` gives one"
WORDS = {"again": "all steps once more on this server", "fresh": "a new server, and all steps on it", "facts": "what the facts are now", "stop": "ends it"}


# ---- who called ---------------------------------------------------------------------------------------------------------------

class Caller:
    """Whoever started this. `gone` says why it is not there any more. Its input, when it is a pipe or a terminal, may bring words, line by line."""

    def __init__(self, fd=0):
        self.fd, self.parent, self.rest, self.lines, self.closed = fd, os.getppid(), b"", collections.deque(), False
        with contextlib.suppress(ValueError, OSError):
            signal.signal(signal.SIGTTIN, signal.SIG_IGN)  # in the background of a terminal: it has no input then, and goes on
        self.hears = False
        with contextlib.suppress(OSError):
            self.hears = os.path.exists(f"/proc/self/fd/{fd}") and not os.path.samefile(f"/proc/self/fd/{fd}", os.devnull)
        if self.hears:
            self.read(0.2)
            self.hears, self.closed = not self.closed, False  # an input that was closed from the beginning says nothing about the caller

    def read(self, seconds=0.0):
        try:
            if not select.select([self.fd], [], [], seconds)[0]:
                return
            data = os.read(self.fd, 1 << 20)
        except OSError:
            data = b""
        self.closed = not data
        *lines, self.rest = (self.rest + data).split(b"\n")
        self.lines += [x for x in lines if x.strip()]

    def gone(self):
        if os.getppid() != self.parent:
            return "whoever called it is gone"
        if self.hears and not self.closed:
            self.read()
        return "its input was closed, so whoever called it is gone" if self.hears and self.closed else ""


@contextlib.contextmanager
def called(setup):
    """Meanwhile the labs of this run stop, as they do at Ctrl-C, when whoever called it is gone."""
    caller, over = Caller(), threading.Event()

    def look():
        while not over.wait(LOOK_S):
            if why := caller.gone():
                setup.stop.set()
                return setup.say(f"{why}: it ends")
    threading.Thread(target=look, daemon=True).start()
    try:
        yield
    finally:
        over.set()


# ---- where `ask` finds it -----------------------------------------------------------------------------------------------------

@contextlib.contextmanager
def at_door(runs, id):
    """A path for the socket that is short enough, however deep the runs lie: (path, the folder)."""
    folder = Path(runs) / ".tries"
    folder.mkdir(mode=0o700, parents=True, exist_ok=True)
    fd = os.open(folder, os.O_PATH | os.O_DIRECTORY)
    try:
        yield f"/proc/self/fd/{fd}/{id}.sock", folder
    finally:
        os.close(fd)


class Door:
    """One socket for each scenario that is kept, for this user alone. One question at a time, in the order in which they came."""

    def __init__(self, runs, id):
        self.id, self.talks, self.asked = id, {}, collections.deque()
        with at_door(runs, id) as (path, folder):
            self.file = folder / f"{id}.sock"
            self.lock = open(folder / f"{id}.lock", "a")
            if not system.lock(self.lock):
                self.lock.close()
                raise Machine(f"there is a `pipe lab try {id}` on this machine already: pipe lab ask {id} … talks to it, pipe lab ask {id} stop ends it")
            self.file.unlink(missing_ok=True)  # of one that was killed
            self.sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
            self.sock.bind(path)
            self.sock.listen(8)
            self.sock.setblocking(False)

    def look(self):
        """The next question, (its words, how to answer), or None."""
        with contextlib.suppress(BlockingIOError):
            while True:
                talk, _ = self.sock.accept()
                talk.setblocking(False)
                self.talks[talk] = b""
        for talk in list(self.talks):
            try:
                data = talk.recv(1 << 16)
            except BlockingIOError:
                continue
            except OSError:
                data = b""
            self.talks[talk] += data
            if b"\n" in self.talks[talk]:
                with contextlib.suppress(ValueError, TypeError):
                    self.asked.append(([str(x) for x in json.loads(self.talks[talk].split(b"\n")[0])], talk))
                del self.talks[talk]
            elif not data:
                del self.talks[talk]
                talk.close()
        return self.asked.popleft() if self.asked else None

    @staticmethod
    def answer(talk, lines, code):
        talk.settimeout(5)
        with contextlib.suppress(OSError), talk:
            talk.sendall(json.dumps(dict(said=lines, code=code), ensure_ascii=False).encode() + b"\n")

    def close(self):
        for talk in [*self.talks, *(t for _, t in self.asked)]:
            self.answer(talk, ["the kept server has ended"], 5)
        self.sock.close()
        self.file.unlink(missing_ok=True)
        self.lock.close()


def ask(runs, id, words):
    """Asks a kept server. (lines to show, exit code)"""
    with at_door(runs, id) as (path, folder), socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as s:
        try:
            s.connect(path)
        except OSError:
            there = sorted(p.stem for p in folder.glob("*.sock"))
            raise Machine(f"no server is kept for {id}: start `pipe lab try {id}` first" + (f"; kept are {', '.join(there)}" if there else "")) from None
        s.sendall(json.dumps(words).encode() + b"\n")
        got = b""
        while data := s.recv(1 << 16):
            got += data
    try:
        got = json.loads(got)
        return got["said"], got["code"]
    except (ValueError, KeyError, TypeError):
        raise Machine(f"the server that was kept for {id} ended before it answered") from None


# ---- what changed -------------------------------------------------------------------------------------------------------------

class Watch:
    """The files of the scenario and of its lab mods."""

    def __init__(self, folders):
        """folders: name -> folder; "" is the scenario's own."""
        self.folders, self.looked, self.was = folders, 0.0, {}
        self.was = self.now()

    def now(self):
        out = {}
        for name, home in self.folders.items():
            for here, _, files in os.walk(home):
                for f in files:
                    full = os.path.join(here, f)
                    if NOT_OURS.search(os.path.relpath(full, home)) or name == "" and os.path.relpath(full, home).startswith("mods/"):
                        continue
                    with contextlib.suppress(OSError):
                        s = os.stat(full)
                        out[name, os.path.relpath(full, home)] = (s.st_mtime_ns, s.st_size, s.st_ino)
        return out

    def look(self):
        """What was saved, made or removed since the last look: ({name: [files]}, the time of the last save), or None."""
        if time.monotonic() - self.looked < LOOK_S:
            return None
        self.looked, now = time.monotonic(), self.now()
        if now == self.was:
            return None
        out, at = {}, 0.0
        for k in sorted(now.keys() | self.was.keys()):
            if now.get(k) != self.was.get(k):
                out.setdefault(k[0], []).append(k[1])
                at = max(at, now[k][0] / 1e9 if k in now else 0)
        self.was = now
        return out, min(at or time.time(), time.time())


def _functions(path):
    """({a function of steps.py: its text}, the rest of the file's text)"""
    if not path:
        return {}, ""
    text = path.read_text(encoding="utf-8")
    tree = ast.parse(text)
    own = {f.name: ast.get_source_segment(text, f) for f in tree.body if isinstance(f, ast.FunctionDef) and not f.name.startswith("_")}
    rest = "\n".join(ast.get_source_segment(text, x) or "" for x in tree.body if not (isinstance(x, ast.FunctionDef) and x.name in own))
    return own, rest


SERVERS = ("mods", "rows", "config", "kiln", "also", "new", "world", "players", "faults")


def first_changed(old, new, was, now):
    """The number of the first step that has to be played again, one more than there are when only questions changed, or 0 for a new server.
    was, now: `_functions` of their steps.py."""
    if any(getattr(old, k) != getattr(new, k) for k in SERVERS):
        return 0
    changed = {n for n in was[0].keys() | now[0].keys() if was[0].get(n) != now[0].get(n)} if was[1] == now[1] else {*was[0], *now[0]}

    def of(step):
        return {k: v for k, v in step.items() if k != "line"}
    for i, step in enumerate(new.steps):
        if i >= len(old.steps) or of(step) != of(old.steps[i]) or step["do"] in changed:
            return i + 1
    return len(new.steps) + 1


# ---- the kept server ----------------------------------------------------------------------------------------------------------

Mark = collections.namedtuple("Mark", "start events texts kept here steps pauses lives")


class Kept:
    def __init__(self, s, setup, known, tree_of, home, ports, stop_asked, say, ends):
        self.ends = ends
        self.s, self.setup, self.known, self.tree_of, self.home, self.ports, self.stop_asked, self.say = s, setup, known, tree_of, home, ports, stop_asked, say
        self.n, self.lab, self.bench, self.record, self.marks, self.done, self.up = 0, None, None, None, {}, 0, False
        self.scripts = _functions(s.script)
        self.mods = {}

    # ---- one server ----
    @property
    def lives(self):
        return self.bench is not None

    def build(self):
        """The lab mods as they are now. The server is listened to meanwhile, else it would forget the lab."""
        wanted = {m: self.known.mod(m, self.s) for m in self.s.mods}
        self.setup.folders.update(wanted)
        if self.setup.last_source:
            self.setup.last_source.forget()

        def meanwhile():
            if self.lives:
                with contextlib.suppress(ServerGone, NotDone):
                    self.lab.turn(0)
            return self.stop_asked()
        self.mods = Mods(self.setup.repo, self.setup.parts, self.tree_of().files, self.say, meanwhile).get(wanted)

    def fresh(self):
        """A new server with a new world, and all steps on it."""
        self.build()  # a mistake in a mod is told while the old server still stands
        self.put_away()
        s, self.n = self.s, self.n + 1
        folder, seen = self.home / f"lab-{self.n}", self.home / f"seen-{self.n}"
        folder.mkdir(), seen.mkdir()
        self.record = judge.Record(seen, agent=judge.AGENT in s.mods)
        self.lab = Lab(s, self.record, None, runner.bot_client(self.setup.repo))
        self.lab.stop_asked = self.stop_asked
        self.bench = self.lab.bench = servers.Bench(s, self.record, self.setup.parted(s, self.mods), self.setup.parts, self.setup.room, folder, seen, self.ports,
                                                    self.say, self.setup.grace_s)
        self.bench.ends = self.ends
        self.marks, self.done, began = {}, 0, time.monotonic()
        self.bench.lay_out()
        self.bench.start(self.lab)
        self.lab.everybody(first=True)
        self.up = True
        self.say(f"a server is up after {time.monotonic() - began:.0f} s")
        self.play(1)

    def put_away(self):
        """Nothing of the server is left."""
        bench, self.bench, self.up = self.bench, None, False
        if bench:
            try:
                bench.close(self.lab)
            finally:
                runner._remove(bench.folder.parent)
                runner._remove(bench.evidence)

    # ---- its steps ----
    def mark(self, n):
        lab, r = self.lab, self.record
        self.marks[n] = Mark(r.start, len(r.events), {k: len(t.text) for k, t in lab.tails.items()}, json.loads(json.dumps(r.kept)), set(lab.bots), len(r.steps),
                             len(r.pauses), {k: len(v) for k, v in r.lives.items()})

    def back_to(self, n):
        """As it was before step n, as far as a server can: what came later is forgotten, spawned things go, players come back or leave."""
        lab, r, m = self.lab, self.record, self.marks[n]
        for name, thing in list(r.kept.items()):
            if name not in m.kept and isinstance(thing, dict) and thing.get("serial"):
                with contextlib.suppress(NotDone, Broken):  # it may be gone already
                    lab.destroy(name)
        for name in set(lab.bots) - m.here:
            lab.leave(lab.player(name))
        for name in m.here - set(lab.bots):
            lab.join(name)
        lab.read()
        del r.events[m.events:], r.steps[m.steps:], r.pauses[m.pauses:]
        for k, t in lab.tails.items():
            t.text = t.text[:m.texts[k]]
        r.kept.clear()
        r.kept.update(m.kept)
        for name, lives in r.lives.items():  # who joined again has another entity, which later events name
            lives[:] = lives[:m.lives.get(name, 0)] + ([lives[-1]] if len(lives) > m.lives.get(name, 0) and name in m.here else [])
        self.marks = {k: v for k, v in self.marks.items() if k < n}
        self.done = n - 1

    def play(self, n):
        """The steps from number n on, and then the facts."""
        lab, s = self.lab, self.s
        lab.end = time.monotonic() + lab.limit
        try:
            verbs_, functions = runner.script_of(s)
            for step in s.steps[n - 1:]:
                self.mark(step["n"])
                lab.step(step, verbs_.get(step["do"]) or verbs.VERBS[step["do"]].run)
                self.told(step, self.record.steps[-1])
                self.done = step["n"]
        except (NotDone, Broken, Wrong) as exc:
            self.say(f"  {lab.doing} could not be done: {exc}")
            return
        except (ServerGone, Stopped, Machine):
            raise
        except Exception as exc:  # what steps.py did not expect
            self.say(f"  {lab.doing}: {type(exc).__name__}: {exc}")
            return
        finally:
            lab.end = None
        self.facts(functions)

    def told(self, step, did):
        kept = f" {step['as']} = {show(self.record.kept[step['as']])}" if step.get("as") in self.record.kept else ""
        self.say(f"  step {step['n']} ({step['do']}): {did['outcome']} in {did.get('s', 0):.1f} s{': ' + did['why'] if did.get('why') else ''}{kept}")

    def facts(self, functions=None):
        try:
            facts, controls = judge.answers(self.s, self.record, functions or runner.script_of(self.s)[1])
        except Exception as exc:  # a fact of steps.py that ends in an error is what somebody writes here
            self.say(f"  the facts cannot be asked: {type(exc).__name__}: {exc}")
            return
        for x in [*controls, *facts]:
            self.say(f"  {'holds   ' if x['ok'] else 'does NOT' if x['ok'] is False else 'not seen'} {x['id']}: {x['found']}")

    # ---- after a save ----
    def changed(self, files):
        """files: what Watch saw. The least that shows the change."""
        s, problems = scenarios.load(self.s.folder, self.setup.repo, self.known)
        if wrong := [p for p in problems if p.level == "wrong"]:
            for p in wrong:
                self.say(f"  {p}")
            return False
        scripts = _functions(s.script)
        n = first_changed(self.s, s, self.scripts, scripts)
        old, self.s, self.scripts = self.s, s, scripts
        mods = [m for m in files if m]
        if not self.up or n == 0:
            self.fresh()
            return True
        self.lab.scenario = self.bench.scenario = s
        self.lab.limit = s.limit_s
        if mods:
            self.reload(mods)
            return True
        self.again(min(n, self.done + 1 if self.done < len(old.steps) else n))
        return True

    def again(self, n):
        """From step n on: on this server when that is possible."""
        n = min(n, len(self.s.steps) + 1)
        m = self.marks.get(n)
        if m is None and n == self.done + 1:  # nothing after what was played is to be forgotten
            self.play(n)
        elif m is None or m.start != self.record.start:
            self.say(f"  step {n} lies before a restart of the server, so there is a new one")
            self.fresh()
        else:
            self.back_to(n)
            self.play(n)

    def reload(self, mods):
        """Changed lab mods, in the running server. What they told before is forgotten."""
        self.build()
        if self.bench.parted.start_has("mods") is not self.bench.parted.mods or self.record.start != 1 or 1 not in self.marks or any(m in self.bench.out for m in mods):
            return self.fresh()
        lab = self.lab
        self.back_to(1)
        for m in mods:
            for t in lab.tails.values():
                t.text = "".join(x for x in t.text.splitlines(keepends=True) if f"[mod:{m}]" not in x)
        self.record.events[:] = [e for e in self.record.events if not e["event"].startswith(tuple(f"{m}." for m in mods))]
        lab.since = lab.mark_here()
        for m in mods:
            to = self.bench.folder / "kiln/mods" / m
            shutil.rmtree(to, ignore_errors=True)
            self.setup.parts.lay(self.mods[m], to, copy=["*"])
            if why := self.control(f"reload {m}"):
                self.say(f"  the server did not take the new {m}: {why}. So there is a new server")
                return self.fresh()
            self.say(f"  {m} is loaded again")
        self.play(1)

    def control(self, line):
        """A command for Kiln's control folder: "" when it did it, else why not."""
        folder, name = self.bench.folder / "kiln/control", f"try-{os.urandom(3).hex()}"
        folder.mkdir(parents=True, exist_ok=True)
        (folder / f"{name}.new").write_text(line + "\n", encoding="utf-8")
        os.replace(folder / f"{name}.new", folder / f"{name}.cmd")
        out, got = folder / f"{name}.result.json", {}

        def there():
            with contextlib.suppress(OSError, ValueError):
                got.update(json.loads(out.read_text(encoding="utf-8")))
            return bool(got)
        try:
            self.lab.until(f"Kiln did not answer `{line}`", there, RELOAD_S)
        except NotDone as exc:
            return str(exc)
        return "" if got.get("ok") else str(got.get("message") or got)[:400]

    # ---- what somebody asks ----
    def asked(self, words):
        """One thing more on this server. Returns the exit code."""
        first = words[0] if words else ""
        if first in WORDS and len(words) == 1:
            if first == "fresh":
                self.fresh()
            elif first == "again":
                self.again(1) if self.up else self.fresh()
            elif first == "facts":
                self.facts()
            else:
                raise Stopped("somebody asked it to end")
            return 5
        if not self.up:
            self.say("no server is up. Save a file of the scenario, or ask for `fresh`")
            return 3
        own, functions = runner.script_of(self.s)
        if first not in own and first not in verbs.VERBS:
            text = " ".join(words)
            if why := scenarios.check_question(self.s, self.known, text, self.record.kept):
                self.say(why)
                return 4
            scope = self.record.scope(functions=functions)
            got = expect.value(expect.parse(text), scope)
            self.say(f"not seen: {got.why}" if isinstance(got, expect.Unseen) else f"{text} is {show(got)}")
            for x in dict.fromkeys(scope.notes):
                self.say(f"  {x}")
            return 5
        step = step_of(words, len(self.s.steps) + 1)
        made = {k: 0 for k in self.record.kept if k != step["as"]}
        if wrong := [p for p in scenarios.check_step(self.s, self.known, step, made) if p.level == "wrong"]:
            for p in wrong:
                self.say(p.text)
            return 4
        lab, events = self.lab, len(self.record.events)
        lab.end = time.monotonic() + lab.limit
        try:
            lab.step(step, own.get(first) or verbs.VERBS[first].run)
        except (NotDone, Broken, Wrong) as exc:
            self.say(f"it could not be done: {exc}")
            return 5
        finally:
            lab.end = None
        self.told(step, self.record.steps[-1])
        lab.read()
        for name, n in collections.Counter(e["event"] for e in self.record.events[events:]).items():
            self.say(f"  {name}" + (f" ({n} times)" if n > 1 else "") + ": " + show(next({k: v for k, v in e.items() if k not in ("event", "utc", "n", "from", "start")}
                                                                                       for e in reversed(self.record.events) if e["event"] == name)))
        return 5


def step_of(words, n):
    """A step from the command line: swing who=A at=dummy times=3 until='{ event = "swing.done", count = 3, within_s = 5 }'. A value is TOML, or a text
    as it stands."""
    do, *rest = words
    fields = {}
    for x in rest:
        name, sign, text = x.partition("=")
        if not sign or not scenarios.WORD.fullmatch(name):
            raise Broken(f"{x!r}: a step is a verb and its fields, as in: ask ID swing who=A at=dummy times=3")
        try:
            fields[name] = tomllib.loads(f"v = {text}")["v"]
        except tomllib.TOMLDecodeError:
            fields[name] = text
    return dict(n=n, line=1, do=do, who=fields.pop("who", None), until=fields.pop("until", None), **{"as": fields.pop("as", None)}, fields=fields)


# ---- the command --------------------------------------------------------------------------------------------------------------

def keep(s, setup, known, tree_of, minutes, out, homes=(), tell=None):
    """`pipe lab try`: until somebody or something ends it. Returns the reason. tell: for a server that is kept for another machine (`through`): its input
    brings changed files, for the folders `homes`, and questions, and tell(answer) sends their answers back."""
    said = []

    def say(text):
        for line in str(text).splitlines() or [""]:
            said.append(line)
            out(line)
    setup.say = setup.parts.say = say
    caller, door = Caller(), Door(setup.runs, s.id)
    home = setup.runs / f"try-{time.strftime('%Y%m%d-%H%M%S', time.gmtime())}-{os.urandom(3).hex()}"
    ends = time.monotonic() + minutes * 60
    looked, why = [0.0], [""]

    def stop_asked():
        """Asked all the time, also in the middle of a step."""
        if not why[0] and time.monotonic() - looked[0] > 0.2:
            looked[0] = time.monotonic()
            why[0] = ("somebody stopped it" if setup.stop.is_set() else caller.gone() or
                      (f"its {minutes:g} minutes are over" if time.monotonic() > ends else "") or
                      ("a run waits for this place on the machine" if setup.room.wanted(WAITS_S) else ""))
        return why[0]
    kept = None
    try:
        home.mkdir(parents=True)
        runner.sweep(setup.runs, home)
        with setup.room.slot(say, stop_asked, a_run=False), setup.room.ports() as ports:
            kept = Kept(s, setup, known, tree_of, home, ports, stop_asked, say, ends)

            def watch():
                return Watch({"": s.folder, **{m: known.mod(m, kept.s) for m in kept.s.mods if known.mod(m, kept.s)}})
            files = watch()

            def safely(f, *args):
                """Whatever is wrong with the server or the lab is told, and the next save may put it right."""
                try:
                    return f(*args)
                except (NotDone, Broken, Wrong) as exc:
                    say(f"  {exc}")
                except ServerGone as exc:
                    say(f"  the server is gone: {exc}. The next save starts a new one")
                    kept.put_away()
                return 4
            def answered(words):
                """(what to say, exit code)"""
                del said[:]
                try:
                    code = safely(kept.asked, words)
                except Stopped as exc:
                    why[0], code = why[0] or str(exc), 5
                    said.append("it ends")
                except Machine as exc:
                    why[0], code = why[0] or str(exc), 3
                    said.append(str(exc))
                return [*said, NO_RESULT], code
            safely(kept.fresh)
            say(f"kept for {minutes:g} minutes at most. Save {scenarios._short(s.folder, setup.repo)}/… to see a change, or: pipe lab ask {s.id} STEP. {NO_RESULT}")
            while not stop_asked():
                if kept.lives:
                    safely(kept.lab.turn, 0.05)
                else:
                    time.sleep(0.05)
                if question := door.look():
                    door.answer(question[1], *answered(question[0]))
                while caller.lines and not why[0]:
                    line = caller.lines.popleft()
                    if not tell:
                        answered(shlex.split(line.decode(errors="replace")))
                    elif "ask" in (told := json.loads(line)):
                        lines, code = answered(told["ask"])
                        tell(dict(n=told["n"], said=lines, code=code))
                    else:
                        take_file(told, homes)
                if got := files.look():
                    names, at = got
                    say("saved: " + ", ".join(f"{m + ': ' if m else ''}{f}" for m, fs in names.items() for f in fs[:5]))
                    if safely(kept.changed, names) is True:
                        say(f"seen {time.time() - at:.1f} s after the save. {NO_RESULT}")
                    if set(files.folders) != {"", *kept.s.mods}:
                        files = watch()
    except Stopped as exc:
        why[0] = why[0] or str(exc)
    finally:
        try:
            if kept:
                kept.put_away()
        finally:
            door.close()
            servers.end_all(home)
            runner._remove(home)
    return why[0]


def take_file(told, homes):
    """A changed file from the machine where somebody writes the scenario: { home: which folder, file, data: base64, or null when it is gone }."""
    home = Path(homes[told["home"]]).resolve()
    path = (home / told["file"]).resolve()
    if not path.is_relative_to(home):
        raise Broken(f"{told['file']!r} lies outside the folders of labs")
    if told["data"] is None:
        path.unlink(missing_ok=True)
        return
    data = base64.b64decode(told["data"])
    if path.is_file() and path.read_bytes() == data:  # every file comes once at the beginning
        return
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_name(f".{path.name}.{os.getpid()}.tmp")
    tmp.write_bytes(data)
    os.replace(tmp, path)


def through(command, s, known, homes, runs, minutes, out):
    """`pipe lab try ID --through COMMAND`: the server is kept on another machine. COMMAND starts `pipe lab try ID --fed` there, in a copy of this repository,
    and passes its input and output on (ssh does). Every save here goes there; when this ends, its input ends, and so does the server. Returns (the reason, exit code)."""
    caller, door, asked, n = Caller(), Door(runs, s.id), {}, 0
    folders = {"": s.folder, **{m: known.mod(m, s) for m in s.mods}}

    def send(told):
        with contextlib.suppress(BrokenPipeError):
            p.stdin.write(json.dumps(told).encode() + b"\n")

    def send_file(folder, file):
        path = (Path(folder) / file).resolve()
        at = next((i for i, h in enumerate(homes) if path.is_relative_to(h.resolve())), None)
        if at is None:
            raise Broken(f"{path} lies in no folder of labs or test mods, so it cannot be sent")
        send(dict(home=at, file=path.relative_to(homes[at].resolve()).as_posix(), data=base64.b64encode(path.read_bytes()).decode() if path.is_file() else None))
    p = subprocess.Popen(shlex.split(command), stdin=subprocess.PIPE, stdout=subprocess.PIPE, bufsize=0)
    os.set_blocking(p.stdout.fileno(), False)
    try:
        files, rest, ends, why = Watch(folders), b"", time.monotonic() + minutes * 60 + 900, ""
        for name, file in files.was:
            send_file(folders[name], file)
        while not why:
            data = p.stdout.read() if select.select([p.stdout], [], [], 0.05)[0] else None
            if data == b"":
                return "the kept server ended", p.wait(30) or 5
            *lines, rest = (rest + (data or b"")).split(b"\n")
            for line in lines:
                try:
                    told = json.loads(line)
                    out(told["say"]) if "say" in told else door.answer(asked.pop(told["n"]), told["said"], told["code"])
                except (ValueError, KeyError, TypeError):
                    out(line.decode(errors="replace"))  # what ssh or a login says
            if question := door.look():
                n += 1
                asked[n] = question[1]
                send(dict(ask=question[0], n=n))
            while caller.lines:
                send(dict(ask=shlex.split(caller.lines.popleft().decode(errors="replace")), n=0))
            if got := files.look():
                for name, names in got[0].items():
                    for file in names:
                        send_file(folders[name], file)
            why = caller.gone() or ("its time is over" if time.monotonic() > ends else "")
        return why, 5
    finally:
        with contextlib.suppress(OSError):
            p.stdin.close()
        try:
            p.wait(60)
        except subprocess.TimeoutExpired:
            p.kill()
            p.wait()
        p.stdout.close()
        for talk in asked.values():
            door.answer(talk, ["the kept server has ended"], 5)
        door.close()
