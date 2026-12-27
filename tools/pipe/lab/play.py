# SPDX-License-Identifier: MIT
"""Playing a scenario on a server that runs: its steps, its players, and what is waited for.

One thread does everything: while something is waited for, `Lab.turn` answers the server's pings, reads what is new in its logs and
in the agent's events, and sees whether the server still lives. So nothing here sleeps on a guess.
"""
import contextlib
import json
from pathlib import Path
import re
import socket
import time

from . import expect, seen


class Broken(Exception):
    """The scenario, its script or its lab mod is wrong: BROKEN."""


class NotDone(Exception):
    """A step did not get what it needs, so the rest would say nothing: UNSURE."""


class ServerGone(Exception):
    """The server ended, does not answer, or never came up: the reference start has to say whose fault it is."""


class Machine(Exception):
    """The machine, a part or the lab's own machinery: INFRA."""


class Stopped(Exception):
    """Somebody stopped the run: STOPPED."""


INTRO_S = 20.0       # a new character's first-time spawn scene takes 17.7 s of game time; only used where no agent tells its end
KEEP_ALIVE_S = 20.0  # Kiln forgets a lab script that it heard nothing from for 60 s
JOIN_S = 90.0
ANSWER_S = 30.0      # a question to the server that has no answer by then: it hangs
AGENT, OLD_AGENT = "lab-agent", "labbot-test"
CHANNEL_MODS = (AGENT, OLD_AGENT)
WATCHING = ("wait", "probe", "settle", "pause", "mark", "note", "position", "inventory")  # steps that do nothing: a wait after them still counts from the step before

# what the logs say by themselves: (file, pattern, event, fields)
SAID = [
    ("game", re.compile(r"LoadEcsScene to Run"), "world.running", lambda m: {}),
    ("kiln", re.compile(r"control channel (labbot:control) v(\d+) open"), "channel.open", lambda m: dict(channel=m[1], version=m[2])),
    ("kiln", re.compile(r"\] mods: (\d+) loaded, (\d+) failed, (\d+) skipped"), "mods.done",
     lambda m: dict(loaded=int(m[1]), failed=int(m[2]), skipped=int(m[3]))),
    ("kiln", re.compile(r"saves: world written: revision (\d+)"), "world.saved", lambda m: dict(revision=int(m[1]))),
    ("kiln", re.compile(r"^(?=.*faulted \(0x)\[\w [^\]]*\] \[([^\]]*)\] (.*)"), "fault", lambda m: dict(mod=m[1], text=m[2][:300])),
    ("kiln", re.compile(r"^\[E [^\]]*\] \[[^\]]*\] mod (\S+) ((?:threw|fault) in .*)"), "fault", lambda m: dict(mod=m[1], text=m[2][:300])),
]


def utc():
    t = time.time()
    return time.strftime("%Y-%m-%dT%H:%M:%S", time.gmtime(t)) + f".{int(t % 1 * 1000):03d}Z"


class Tail:
    """A text file that another process writes: whole lines, as they come."""

    def __init__(self, path):
        self.path, self.at, self.rest, self.text = Path(path), 0, b"", ""

    def new(self):
        try:
            with open(self.path, "rb") as f:
                f.seek(0, 2)
                if f.tell() < self.at:  # begun anew: read it from its beginning
                    self.at, self.rest, self.text = 0, b"", ""
                f.seek(self.at)
                data = f.read()
        except OSError:
            return []
        self.at += len(data)
        *lines, self.rest = (self.rest + data).split(b"\n")
        out = [x.decode("utf-8", "replace").rstrip("\r") for x in lines]
        self.text += "".join(x + "\n" for x in out)
        return out


class Player:
    """One [[player]] of the scenario. `bot` is the labbot.Bot while the player is in the world."""

    def __init__(self, spec):
        self.name, self.group = spec["name"], spec.get("group", "admin")
        self.joins, self.ready = spec.get("join", True), spec.get("ready", "spawned")
        self._bot, self.here = None, False

    @property
    def bot(self):
        if self._bot is None:
            raise Broken(f"player {self.name} is not in the world at this step")
        return self._bot

    def seen(self):
        return dict(name=self.name, **({} if self._bot is None else dict(bot=self._bot.id, entity=self._bot.entity)))


class Lab:
    """What a verb and a function in steps.py get. Everything that waits does it through `turn`."""

    def __init__(self, scenario, record, bench, botlib, limit_s=None):
        self.scenario, self.record, self.bench, self.lib = scenario, record, bench, botlib
        self.players = {p["name"]: Player(p) for p in scenario.players}
        self.kept, self.labbot, self.games = record.kept, None, []
        self.agent, self.counted = AGENT in scenario.mods, None
        self.end, self.limit = None, limit_s or scenario.limit_s
        self.since = (0, 0)  # the last step that did something began here: what `wait` and `until` count
        self.tails, self.names, self.stop_asked = {}, {}, lambda: False
        self.told, self.agent_spoke = set(), 0  # what this start's logs have said; how many events the agent wrote
        self.agent_last = None  # how many it says it wrote
        self.doing, self.repo, self.folder = "the server came up", None, None
        self.aside = None  # what else is looked after while something is waited for
        record.players = list(self.players)

    # ---- one server start ----
    def attach(self, folder, start):
        """A new server start: its logs are read from their beginning."""
        folder = Path(folder)
        self.folder = folder
        self.tails = dict(game=Tail(folder / "logs/enshrouded_server.log"), kiln=Tail(folder / "kiln/logs/kiln.log"),
                          agent=Tail(folder / f"kiln/data/{AGENT}/events.jsonl"))
        self.record.begin_start(start, self.tails["kiln"])
        self.since, self.names, self.told, self.agent_spoke, self.agent_last = self.mark_here(), {}, set(), 0, None

    def settled(self, seconds):
        """The server is up."""
        self.record.health["starts"][-1]["up_s"] = round(seconds, 1)

    def detach(self):
        """The server is about to end: the channel is closed, players are gone."""
        for c in (self.labbot, *self.games):
            if c:
                c.close()
        self.labbot, self.games = None, []
        for p in self.players.values():
            p._bot = None

    def _handshake_props(self, extra=None):
        base = self.lib.server_handshake_props(self.folder) if self.folder and hasattr(self.lib, "server_handshake_props") else {}
        return {**base, **(extra or {})} if extra else base

    def connect(self, port):
        there = self.there

        class Watched(self.lib.Lab):
            """The bots' client, which stops waiting for an answer as soon as the server is gone."""

            def _connect(self):
                peer = super()._connect()
                pump = peer.pump

                def look(seconds):
                    pump(seconds)
                    there()
                peer.pump = look
                return peer
        self.client = Watched
        try:
            self.labbot = Watched(port, name="lab", timeout=ANSWER_S, props=self._handshake_props())
        except self.lib.NoAnswer as exc:
            self.there()
            raise ServerGone(f"the control channel does not answer: {exc}") from None
        except self.lib.LabBotError as exc:
            raise Broken(f"the control channel refused the lab: {exc}") from None

    def game_of(self, who, channel, version, heard, props=None):
        """The player's own game on the wire, a labbot.Lab: what the server sends to this player on this channel comes to `heard(game, msg, body)`
        while the lab waits for anything, and `game.send(channel, msg, body)` is the player's. `props`: what this game says of itself when it
        connects, as {"kiln.rides.ease": "1"}. Gone when the server ends; a player who comes back gets a new one."""
        got = self.call(self.client, self.labbot.port, name="game", timeout=ANSWER_S, channels=[(channel, version)], props=self._handshake_props(props))
        got.peer.s.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 4 << 20)
        self.games.append(got)
        got.heard = lambda: [heard(got, msg, body) for msg, body in got.drain(channel)]
        self.call(got.stand_in, who.bot)
        return got

    # ---- what happens ----
    def event(self, event, source="runner", /, **fields):
        e = dict(event=event, utc=fields.pop("utc", None) or utc(), start=self.record.start, n=len(self.record.events) + 1, **fields)
        e["from"] = source
        if "bot" in e and "who" not in e:
            e["who"] = self.names.get(e["bot"])
        self.record.add(e)
        return e

    def read(self):
        """What the logs and the agent say that is new."""
        for name in ("game", "kiln"):
            for line in self.tails[name].new() if name in self.tails else ():
                for where, pattern, event, fields in SAID:
                    if where == name and (m := pattern.search(line)):
                        self.told.add(event)
                        if not self.agent or event == "fault":  # the agent tells the rest itself, with its server step. It never sees faults in native code
                            self.event(event, "log", **fields(m))
        for line in self.tails["agent"].new() if "agent" in self.tails else ():
            try:
                e = seen.strict(line)
                name = e.pop("event")
            except (ValueError, KeyError, TypeError, AttributeError):
                raise Broken(f"{AGENT} wrote a line that is no event: {line[:200]!r}") from None
            self.agent_spoke += 1
            self.event(name, "agent", **{k: v for k, v in e.items() if k not in ("from", "n", "start")})

    def turn(self, seconds=0.05):
        """One round of listening. Raises when the server is gone, the time is up or somebody stopped the run."""
        if self.labbot:
            self.labbot.peer.pump(seconds)
            for g in self.games:
                g.heard()
            for c in (self.labbot, *self.games):
                if time.time() - c.peer.sent > KEEP_ALIVE_S:
                    self.call(c.status)
        else:
            time.sleep(seconds)
        self.read()
        if self.aside:
            self.aside()
        self.heed()
        self.there()
        if self.end is not None and time.monotonic() > self.end:
            raise NotDone(f"the scenario ran longer than its {self.limit:g} s (limit_s), while {self.doing}")

    def heed(self):
        if self.stop_asked():
            raise Stopped(f"stopped while {self.doing}")

    def there(self):
        """Raises when the server is gone."""
        if not self.bench.alive():
            self.read()
            raise ServerGone(f"the server ended by itself (code {self.bench.keeper.ended()['ended']}) while {self.doing}{self.last_words()}")

    def last_words(self):
        """What the server said at its end: the game's own error ([X ...], after which it ends with code 41), else its log's last line."""
        t = self.tails["game"]
        log = [x for x in [*t.text.splitlines(), t.rest.decode("utf-8", "replace")] if x.strip()]  # the last line may lack its end
        try:
            out = (Path(self.bench.evidence) / "server-output.txt").read_text("utf-8", "replace").splitlines()
        except OSError:
            out = []
        for lines in (log, out):
            if error := next((x for x in reversed(lines) if x.lstrip().startswith("[X")), None):
                return f"; the game's error: {error.strip()[:300]}"
        return f"; the last line of its log: {log[-1].strip()[:200]}" if log else ""

    def call(self, f, *args, **kw):
        """A question to the server; its refusals sorted into the scenario's mistakes and the rest."""
        try:
            return f(*args, **kw)
        except self.lib.NoAnswer as exc:
            self.there()
            raise ServerGone(f"the server does not answer any more while {self.doing}: {exc}") from None
        except self.lib.LabBotError as exc:
            if "unknown op" in str(exc):
                raise Broken(f"the lab's mods cannot do this: {exc}") from None
            raise NotDone(str(exc)) from None

    def ask(self, op, seconds=None, **fields):
        """One operation of the control channel."""
        rep = self.call(self.labbot.call, op, timeout=seconds or ANSWER_S, **fields)
        return {k: v for k, v in rep.items() if k not in ("seq", "ok")}

    # ---- waiting ----
    def mark_here(self):
        return len(self.record.events), len(self.tails["kiln"].text) if self.tails else 0

    def matching(self, event, line, where, since):
        if line is not None:
            return self.tails["kiln"].text.count(line, since[1])
        tree = expect.parse(where) if where else None
        return sum(1 for e in self.record.events[since[0]:] if e["event"] == event and (tree is None or self.fits(tree, e)))

    def fits(self, tree, event):
        return expect.value(tree, self.record.scope(event)) is True

    def came(self, event=None, line=None, count=1, within_s=10, where=None, since=None):
        """How many came within the time, at most `count` waited for."""
        since, end = since or self.since, time.monotonic() + within_s
        while True:
            self.read()
            n = self.matching(event, line, where, since)
            if n >= count or time.monotonic() > end:
                return n
            self.turn()

    def wait(self, event=None, line=None, count=1, within_s=10, where=None):
        """Something that came since the last step that did something. Raises NotDone when it does not come in time."""
        n = self.came(event, line, count, within_s, where)
        if n < count:
            what = f"the event {event}" if event else f"the text {line!r} in kiln.log"
            raise NotDone(f"{what} came {n} times and not {count} within {within_s:g} s")
        return dict(count=n)

    def until(self, what, done, within_s):
        """Goes on once done() is true. Raises NotDone with `what` when it does not get there in time."""
        end = time.monotonic() + within_s
        while not done():
            if time.monotonic() > end:
                raise NotDone(f"{what}: not within {within_s:g} s")
            self.turn()

    def ends(self, mod, since=None):
        """What a probe mod wrote as its end so far: [("DONE" or "FAILED", why)]."""
        self.read()
        return re.findall(rf"\[mod:{re.escape(mod)}\] (?:[\w.-]+: )?(DONE|FAILED)\b ?(.*)", self.tails["kiln"].text[(since or self.since)[1]:])

    def probe(self, mod, within_s, times=1, since=None):
        """A probe mod's own end: "... DONE" goes on, "... FAILED" ends the scenario with what it said."""
        since, end = since or self.since, time.monotonic() + within_s
        while True:
            got = self.ends(mod, since)
            if failed := [why for word, why in got if word == "FAILED"]:
                raise NotDone(f"the probe {mod} could not do its work: {failed[0][:400] or 'it does not say why'}")
            if len(got) >= times:
                return dict(count=len(got))
            if time.monotonic() > end:
                raise NotDone(f"the probe {mod} did not end within {within_s:g} s")
            self.turn()

    def settle(self, steps):
        return self.ask("settle", seconds=ANSWER_S + steps / 5, steps=steps)

    def pause(self, seconds, why):
        self.record.pauses.append(dict(seconds=seconds, why=why))
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            self.turn()

    # ---- helpers of the verbs, and for steps.py ----
    @property
    def bots(self):
        """name -> labbot.Bot of the players who are in the world."""
        return {n: p._bot for n, p in self.players.items() if p._bot is not None}

    def do(self, name, who=None, **fields):
        """Any verb, from steps.py: lab.do("swing", "A", at="dummy"). A wait after it counts from here."""
        from . import verbs
        if name not in verbs.VERBS:
            raise Broken(f"there is no verb {name!r}" + expect.like(name, verbs.VERBS))
        if name not in WATCHING:
            self.since = self.mark_here()
        return self.call(verbs.VERBS[name].run, self, *([self.player(who)] if who is not None else []), **fields)

    def player(self, name):
        if name not in self.players:
            raise Broken(f"there is no player {name!r}" + expect.like(name, self.players))
        return self.players[name]

    def entity(self, name):
        if name in self.players:
            return self.players[name].bot.entity
        made = self.kept.get(name)
        if not isinstance(made, dict) or "entity" not in made:
            raise Broken(f"{name!r} is no player and nothing that a step made with as = {name!r}")
        return self.lib.Fixture(made["entity"], made["serial"]) if made.get("serial") else made["entity"]

    def place(self, at):
        if isinstance(at, dict):
            name, by = at["near"], at.get("by", [0, 0, 0])
            made = self.kept.get(name)
            here = self.call(self.players[name].bot.position) if name in self.players else made.get("at") if isinstance(made, dict) else None
            if not here:
                raise Broken(f"{name!r} is no player and nothing with a place")
            return [round(a + b, 3) for a, b in zip(here, by)]
        return list(at)

    def spawn(self, template, at, yaw=0):
        made = self.labbot.spawn_fixture(template, *at, yaw=yaw)
        return dict(entity=made.entity, serial=made.serial, start=self.record.start, template=template, at=at)

    def destroy(self, what):
        return dict(destroyed=self.labbot.destroy(self.entity(what)))

    def command(self, who, line, mod=None, within_s=30):
        who = self.player(who) if isinstance(who, str) else who
        rep = self.call(who.bot.command, line)
        if rep.get("found") is False:
            raise Broken(f"no mod of this lab has the command /{line.split()[0]}")
        if rep.get("denied"):
            raise Broken(f"{who.name} may not run /{line}: its group is {who.group!r}")
        got = {k: rep.get(k) for k in ("done", "error", "output")}
        if mod:
            if got["error"]:
                raise NotDone(f"/{line}: {got['error']}")
            self.probe(mod, within_s)
            got.update({k: v for k, v in seen.records(self.tails["kiln"].text[self.since[1]:], mod) if k != "DONE"})
        return got

    def mark(self, name):
        if self.agent:
            return self.ask("mark", name=name)  # the agent writes the event, with its server step
        self.event("mark", name=name)
        return None

    def note(self, values):
        scope, out = self.record.scope(), {}
        for name, text in values.items():
            v = expect.value(expect.parse(text), scope)
            if not isinstance(v, expect.Unseen):
                out[name] = v
        return out

    def clock(self):
        """(the agent's answer, monotonic time), or None where no agent can tell."""
        return (self.ask("clock"), time.monotonic()) if self.agent and self.labbot else None

    def all_told(self):
        """Raises when an event that the agent counted did not arrive: a fact that counts events would be wrong either way."""
        if self.agent_last is not None and self.agent_spoke < self.agent_last:
            raise Machine(f"the mod {AGENT} told {self.agent_last} events in start {self.record.start}, and only {self.agent_spoke} are in its file")

    # ---- players come and go ----
    def join(self, who):
        """The player comes into the world, and is ready when this returns (as the scenario's `ready` says)."""
        who = self.player(who) if isinstance(who, str) else who
        since = self.mark_here()
        self.enter(who)
        self.get_ready(who, since)
        return who.seen()

    def enter(self, who):
        if who._bot is not None:
            raise Broken(f"player {who.name} is in the world already")
        bot = self.call(self.labbot.join, f"Lab {who.name}", who.group)
        self.names[bot.id] = who.name
        end = time.monotonic() + JOIN_S
        while True:
            info = self.call(bot.info)
            if info["phase"] == "InGame":
                break
            if info["phase"] in ("Left", "Failed", "Free"):
                raise NotDone(f"player {who.name} could not join: {info['phase']}: {info['reason']}")
            if time.monotonic() > end:
                raise NotDone(f"player {who.name} did not get into the world within {JOIN_S:g} s: {info['phase']}: {info['reason']}")
            self.turn(0.1)
        who._bot, who.here, who.spawned_at = bot, True, time.monotonic()
        self.record.alive(who.name, bot.id, bot.entity)
        if not self.agent:
            self.event("bot.spawned", bot=bot.id, entity=bot.entity)
        self.call(bot.ready)  # the first-time scene begins now, while other things are made ready

    def get_ready(self, who, since):
        if who.ready != "intro_over":
            return
        if self.agent:
            if not self.came("bot.intro_over", where=f"bot == {who.bot.id}", within_s=45, since=since):
                raise NotDone(f"player {who.name}'s first-time scene did not end within 45 s")
            return
        while time.monotonic() < who.spawned_at + INTRO_S:
            self.turn()
        self.event("bot.intro_over", bot=who.bot.id, guess=True)

    def leave(self, who, drop=False):
        bot = who.bot
        info = self.call(bot.leave, drop=drop)
        who._bot, who.here = None, False
        if not self.agent:
            self.event("bot.left", bot=bot.id, who=who.name, reason=info.get("reason", ""))
        return dict(phase=info["phase"], reason=info.get("reason", ""))

    def everybody(self, first):
        """The players who belong in the world at a start: side by side, so that several intros take the time of one."""
        coming = [p for p in self.players.values() if (p.joins if first else p.here)]
        since = self.mark_here()
        for p in coming:
            self.enter(p)
        for p in coming:
            self.get_ready(p, since)
        self.counted = self.clock()

    def count_steps(self):
        """How many steps a second the server made since its players were ready; only where the agent can tell."""
        with contextlib.suppress(NotDone, Broken, ServerGone, TypeError):
            b, t1 = self.clock()
            self.agent_last = b.get("last")
            a, t0 = self.counted
            if t1 - t0 >= 5:
                self.record.health["starts"][-1]["steps_per_s"] = round((b["step"] - a["step"]) / (t1 - t0), 1)

    def restart(self, end="stop", without=(), config=None, back_to=None, kiln=None, over=False, new=False, anyway=False):
        return self.bench.restart(self, end, without, config, back_to, kiln, over, new, anyway)

    # ---- the steps ----
    def run(self, extra):
        """All steps in order. extra: the functions of steps.py. Raises where the scenario cannot go on."""
        from . import verbs
        self.end = time.monotonic() + self.limit
        try:
            for step in self.scenario.steps:
                self.step(step, extra.get(step["do"]) or verbs.VERBS[step["do"]].run)
        except (NotDone, Broken, ServerGone, Stopped, Machine) as exc:
            self.record.steps[-1].update(outcome="failed", why=str(exc))
            raise
        except expect.Wrong as exc:
            self.record.steps[-1].update(outcome="failed", why=str(exc))
            raise Broken(f"{self.doing}: {exc}") from None
        finally:
            self.end = None

    def step(self, step, f):
        self.doing = f"step {step['n']} ({step['do']})"
        if step["do"] not in WATCHING:
            self.since = self.mark_here()
        since = self.since
        told, began = dict(n=step["n"], do=step["do"], who=step["who"], line=step["line"], start=self.record.start), time.monotonic()
        self.record.steps.append(told)
        got = self.call(f, self, *([self.player(step["who"])] if step["who"] else []), **step["fields"])
        if self.record.start == told["start"]:  # a step of steps.py may have moved it; a restart began a new log
            self.since = since
        if step["as"]:
            self.keep(step["as"], got)
        told["outcome"] = "done"
        if until := step["until"]:
            want = until.get("count", 1)
            if (n := self.came(**until)) < want:  # no verdict by itself: the facts say what it means
                told.update(outcome="late", why=f"{until.get('event') or until.get('line')} came {n} times and not {want} within {until['within_s']:g} s")
        told["s"] = round(time.monotonic() - began, 2)

    def keep(self, name, got):
        try:
            self.kept[name] = json.loads(json.dumps(got, allow_nan=False))
        except (TypeError, ValueError):
            raise Broken(f"what the step gave for as = {name!r} is no plain value: {type(got).__name__}") from None
