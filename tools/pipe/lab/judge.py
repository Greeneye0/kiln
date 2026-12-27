# SPDX-License-Identifier: MIT
"""What a run observed, the functions of `expect`, and the verdict.

A Record is everything a run saw: events, kept values, logs. The facts are expressions about it and about nothing else, so a run's
evidence can be judged again without a server (`pipe lab judge DIR`).
"""
import inspect
import json
from pathlib import Path

from . import driver as drivers, expect, seen
from .expect import NotSeen, Unseen, Wrong

RECORD_SCHEMA = 1
STEADY = 54.0  # server steps a second; below that a timing question has no answer
AGENT = "lab-agent"


class Record:
    """events: dicts as labs/EVENTS.md has them. kept: what `as` named. lives: player -> [{start, bot, entity}], one per time in the world."""

    def __init__(self, folder=None, agent=False):
        self.folder, self.agent = Path(folder) if folder else None, agent
        self.events, self.kept, self.lives, self.steps, self.pauses = [], {}, {}, [], []
        self.start, self.live, self.players = 0, None, []
        self.health, self.end = {}, dict(end="done", why="", unclean="")

    # ---- while it runs ----
    def begin_start(self, start, tail):
        self.start, self.live = start, tail

    def add(self, event):
        self.events.append(event)

    def alive(self, name, bot, entity):
        self.lives.setdefault(name, []).append(dict(start=self.start, bot=bot, entity=entity))

    # ---- what the facts read ----
    def starts(self, start=None):
        """The starts a function looks at: all of them, or the one named. Raises NotSeen when there was none."""
        if start is not None and (not isinstance(start, int) or isinstance(start, bool) or start < 1):
            raise Wrong(f"a start is a whole number from 1, not {expect.show(start)}")
        if not self.start or start is not None and start > self.start:
            raise NotSeen(f"there was no start {start or 1}" + (f", only {self.start}" if self.start else ""))
        return [start] if start else range(1, self.start + 1)

    def file(self, start, name):
        return self.folder / f"boot-{start}" / name if self.folder else Path("/nonexistent")

    def log(self, start):
        """The text of kiln.log of one start. Raises NotSeen when there is none: what nobody can read must not look like an empty log."""
        self.starts(start)
        if start == self.start and self.live is not None:
            return self.live.text
        try:
            return self.file(start, "kiln.log").read_text(encoding="utf-8", errors="replace")
        except OSError:
            raise NotSeen(f"start {start} left no kiln.log") from None

    def json(self, start, name):
        """A JSON file that a start left. Raises NotSeen when it cannot be read."""
        self.starts(start)
        try:
            return json.loads(self.file(start, name).read_text(encoding="utf-8"))
        except (OSError, ValueError):
            raise NotSeen(f"start {start} left no {name} that can be read") from None

    def names(self):
        out = {p: dict(name=p, lives=self.lives.get(p, []), **(self.lives[p][-1] if self.lives.get(p) else {})) for p in self.players}
        return {**out, **self.kept}

    def scope(self, event=None, functions=None):
        return Scope(self, event, functions or FUNCTIONS)

    # ---- kept with the evidence ----
    def save(self, path):
        data = dict(schema=RECORD_SCHEMA, agent=self.agent, start=self.start, players=self.players, lives=self.lives, kept=self.kept,
                    steps=self.steps, pauses=self.pauses, health=self.health, end=self.end, events=self.events)
        Path(path).write_text(json.dumps(data, ensure_ascii=False, indent=1, allow_nan=False) + "\n", encoding="utf-8")

    @classmethod
    def load(cls, folder):
        folder = Path(folder)
        data = json.loads((folder / "record.json").read_text(encoding="utf-8"))
        if data.get("schema") != RECORD_SCHEMA:
            raise ValueError(f"{folder}/record.json: format {data.get('schema')!r}, this lab knows {RECORD_SCHEMA}")
        out = cls(folder, data["agent"])
        for k in ("start", "players", "lives", "kept", "steps", "pauses", "health", "end", "events"):
            setattr(out, k, data[k])
        return out


class Scope:
    """What an expression sees: the names, and the functions with the record in front."""

    def __init__(self, record, event, functions):
        self.record, self.functions, self.notes = record, functions, []
        self.names = {**record.names(), **{k: v for k, v in (event or {}).items()}}

    def call(self, name, args):
        f = self.functions.get(name)
        if f is None:
            raise Wrong(f"there is no function {name}()" + expect.like(name, self.functions))
        if name != "seen":
            for a in args:
                if isinstance(a, Unseen):
                    return a
        try:
            got = f(self.record, *args)
        except NotSeen as exc:
            return Unseen(str(exc))
        if isinstance(got, seen.Facts):
            self.notes.append(got.words())
            got = got.value()
        return got


# ---- the functions ------------------------------------------------------------------------------------------------------------

FUNCTIONS = {}


def function(f):
    """A function of `expect`. Its first parameter is the record; its docstring is its line in labs/README.md."""
    FUNCTIONS[f.__name__.rstrip("_")] = f
    return f


def arity(f):
    """(fewest, most) arguments, without the record."""
    ps = list(inspect.signature(f).parameters.values())[1:]
    most = 99 if any(p.kind is p.VAR_POSITIONAL for p in ps) else len(ps)
    return sum(p.default is p.empty and p.kind is not p.VAR_POSITIONAL for p in ps), most


def _is(thing, event, field):
    """Whether an event's field (bot, by, target) means this player or thing."""
    if not isinstance(thing, dict):
        raise Wrong(f"needs a player or something a step made, not {expect.show(thing)}")
    if "lives" in thing:
        return any(event.get("start") == x["start"] and event.get(field) == (x["bot"] if field == "bot" else x["entity"]) for x in thing["lives"])
    if "entity" not in thing:
        raise Wrong(f"needs a player or something a step made, not {expect.show(thing)}")
    return event.get(field) == thing["entity"] and thing.get("start") in (None, event.get("start"))


def _counted(record, name, thing, test):
    """The events of a kind that only the agent tells. Raises NotSeen when no agent was there to tell, in a start this thing was in."""
    if not record.agent:
        raise NotSeen(f"nobody tells {name}: it needs the mod {AGENT} on the server")
    test({})  # says so when `thing` is nothing that can be counted for
    there = [x["start"] for x in thing["lives"]] if "lives" in thing else [thing["start"]] if thing.get("start") else record.starts()
    if not there:
        raise NotSeen(f"the player {thing['name']} was never in the world")
    told = {e["start"] for e in record.events if e.get("from") == "agent"}
    if silent := [n for n in there if n not in told]:
        raise NotSeen(f"nobody told {name} in start {silent[0]}: the mod {AGENT} was not there")
    return [e for e in record.events if e["event"] == name and test(e)]


def _hits(record, target, by):
    return _counted(record, "hit.done", target, lambda e: _is(target, e, "target") & (by is None or _is(by, e, "by")))


@function
def hits(record, target, by=None):
    """How many hits the server took for this target, all or only those of one attacker."""
    return len(_hits(record, target, by))


@function
def damage(record, target, by=None):
    """The sum of the damage of those hits."""
    return sum(e["damage"] for e in _hits(record, target, by))


@function
def swings(record, who):
    """How many blows this player made, whether they hit or not. One that the game never began does not count."""
    return len(_counted(record, "swing.done", who, lambda e: _is(who, e, "bot") and e.get("started") is not False))


@function
def count(record, event, where=None):
    """How many events of this name came: count("bot.left") or count("hit.done", "damage > 20")."""
    tree = expect.parse(where) if where else None
    return sum(1 for e in record.events if e["event"] == event and (tree is None or expect.value(tree, record.scope(e)) is True))


@function
def lines(record, mod, kind, start=None):
    """What a mod wrote as "KIND {json}", or KIND and a text, as a list. A word and a colon may stand before KIND."""
    logs = [record.log(n) for n in record.starts(start)]
    if not any(f"[mod:{mod}]" in x for x in logs):  # an empty list would say that it looked and found nothing
        raise NotSeen(f"the mod {mod} wrote nothing at all")
    out = [x for log in logs for x in seen.of(seen.records(log, mod), kind)]
    if any(x is None for x in out):
        raise NotSeen(f"a line {mod}: {kind} cannot be read")
    return out


@function
def said(record, text, start=None):
    """How many lines of kiln.log contain this text."""
    return sum(text in line for n in record.starts(start) for line in record.log(n).splitlines())


@function
def errors(record, start=None):
    """Kiln's error lines, as a list of texts."""
    return [x for n in record.starts(start) for x in seen.lines_of(record.log(n), "E")]


@function
def warnings(record, start=None):
    """Kiln's warnings, as a list of texts."""
    return [x for n in record.starts(start) for x in seen.lines_of(record.log(n), "W")]


@function
def row(record, name, start=None):
    """The state of a capability row: "available" or why not. Without a start, the newest one."""
    got = record.json(record.start if start is None else start, "capabilities.json")
    return next((c["state"] for c in got["capabilities"] if c["name"] == name), "absent")


@function
def world(record, start=None):
    """The world a start loaded: { id, revision }. Without a start, the newest one."""
    got = seen.loaded(record.log(record.start if start is None else start))
    return dict(id=got[0], revision=got[1]) if got else Unseen("this start did not load exactly one world")


@function
def saved(record, start=None):
    """The revisions of the world that were written, as a list."""
    return [r for n in record.starts(start) for r in seen.written(record.log(n))]


@function
def item_count(record, slots, item):
    """How many of an item are in a list that `inventory` or `chest` kept."""
    if not isinstance(slots, list) or not all(isinstance(s, dict) and "count" in s for s in slots):
        raise Wrong("needs what inventory or chest gave")
    return sum(s["count"] for s in slots if item in (s.get("name"), s.get("item")))


@function
def seen_(record, value):
    """Whether the value was observed at all: the one question that an unobserved value answers."""
    return not isinstance(value, Unseen)


def _numbers(xs):
    if len(xs) == 1 and isinstance(xs[0], list):
        xs = xs[0]
    if not all(isinstance(x, (int, float)) and not isinstance(x, bool) for x in xs):
        raise Wrong("needs numbers")
    return xs


@function
def len_(record, x):
    """How many entries a list, a record or a text has."""
    if not isinstance(x, (list, dict, str)):
        raise Wrong(f"needs a list, a record or a text, not {expect.show(x)}")
    return len(x)


@function
def sum_(record, *xs):
    """The sum of a list of numbers, or of its arguments."""
    return sum(_numbers(xs))


@function
def min_(record, *xs):
    """The smallest number."""
    xs = _numbers(xs)
    return min(xs) if xs else Unseen("the smallest of nothing")


@function
def max_(record, *xs):
    """The largest number."""
    xs = _numbers(xs)
    return max(xs) if xs else Unseen("the largest of nothing")


@function
def abs_(record, x):
    """A number without its sign."""
    return abs(_numbers([x])[0])


@function
def round_(record, x, digits=0):
    """A number with so many digits behind the point."""
    out = round(_numbers([x])[0], int(digits))
    return int(out) if digits == 0 else out


@function
def near(record, a, b, within):
    """Whether two numbers, or two places, are at most this far apart."""
    if isinstance(a, list) and isinstance(b, list) and len(a) == len(b):
        return sum((x - y) ** 2 for x, y in zip(_numbers(a), _numbers(b))) ** 0.5 <= within
    _numbers([a, b, within])
    return abs(a - b) <= within


@function
def first(record, xs):
    """The first entry of a list."""
    return xs[0] if xs else Unseen("the first of nothing")


@function
def last(record, xs):
    """The last entry of a list."""
    return xs[-1] if xs else Unseen("the last of nothing")


@function
def driver(record):
    """What the program of the step `old_driver` printed as PASS and FAIL: true when it named something, nothing failed and it ended with 0."""
    return drivers.facts(record)


PLAIN = ("item_count", "seen", "len", "sum", "min", "max", "abs", "round", "near", "first", "last")  # these look at their arguments only
NEVER_BELOW_0 = ("hits", "damage", "swings", "count", "said", "item_count", "len", "abs")


def always(tree):
    """Why an expression holds whatever happens, or None. A fact that cannot fail proves nothing."""
    for n in expect.walk(tree):
        if n.kind == "or" and any(k.kind == "value" and k.value is True for k in n.kids):
            return "`or true` always holds"
        for sign, a, b in zip(n.value, n.kids, n.kids[1:]) if n.kind == "compare" else ():
            if sign in ("<", "<="):
                sign, a, b = {"<": ">", "<=": ">="}[sign], b, a
            low = -1 if b.kind == "neg" else b.value if b.kind == "value" and expect.kind_of(b.value) == "number" else 1
            if a.kind == "call" and a.value in NEVER_BELOW_0 and (sign == ">=" and low <= 0 or sign == ">" and low < 0):
                return f"{a.words} is never below 0, so this holds whatever happens"
    return None


# ---- the verdict --------------------------------------------------------------------------------------------------------------

def answer(asked, record, functions=None):
    """One [[fact]] or [[control]]: { id, expect, ok, found }. ok is true, false, or null when it was not observed.
    Raises Wrong when the expression does not fit what it looks at: the scenario is wrong then."""
    scope = record.scope(functions=functions)
    try:
        ok, found = expect.judge(expect.parse(asked["expect"]), scope)
    except Wrong as exc:
        raise Wrong(f"{asked['id']!r}: {asked['expect']!r}: {exc}") from None
    except RecursionError:
        raise Wrong(f"{asked['id']!r}: too deep") from None
    notes = "; ".join(dict.fromkeys(scope.notes))
    return dict(id=asked["id"], expect=asked["expect"], ok=None if isinstance(ok, Unseen) else ok,
                found=notes if notes and (ok is not True or not found) else found)


FAULTS = "Kiln caught no fault"


def answers(scenario, record, functions=None):
    """(facts, controls) of a run. That nothing faulted is a fact of every scenario."""
    n = sum(e["event"] == "fault" for e in record.events)
    texts = list(dict.fromkeys(f"{e.get('mod')}: {e.get('text')}" for e in record.events if e["event"] == "fault"))
    facts = [answer(f, record, functions) for f in scenario.facts]
    if not scenario.faults:
        facts.append(dict(id=FAULTS, expect='count("fault") == 0', ok=n == 0, found="; ".join(texts[:3]) or 'count("fault") is 0'))
    return facts, [answer(c, record, functions) for c in scenario.controls]


def _some(asked):
    return "; ".join(f"{a['id']}: {a['found']}" for a in asked[:4]) + (f"; {len(asked) - 4} more" if len(asked) > 4 else "")


def decide(end, why, facts, controls, unclean="", steady=None, needs_steady=False, late="", last=None):
    """(verdict, message). The order is the point: whatever could make the facts worthless is asked first.

    end: how the run ended.
        done       every step was played
        stopped    somebody stopped it
        broken     the scenario, its script or its mods are wrong
        machine    the machine, a part or the lab's machinery failed
        gone       the server did not come up, ended by itself or stopped answering
        early      a step did not get what it needs
    unclean: how the server ended when it was asked to stop, if that was not well.
    steady: server steps a second, or None when nobody counted.
    late: the step whose `until` waited in vain. The lab went on, so a fact may have caught up, or may be about something else.
    last: what the last release did with the same scenario on the same machine (`blame`), or None: nobody asked. Only a red asks.
    """
    if end == "stopped":
        return "STOPPED", why
    if end == "broken":
        return "BROKEN", why
    if end == "machine":
        return "INFRA", why
    wrong, blind = [f for f in facts if f["ok"] is False], [f for f in facts if f["ok"] is None]
    off = [c for c in controls if c["ok"] is not True]
    if end == "gone":
        why += f". Already seen to be wrong: {_some(wrong)}" if wrong and not off else ""
        return blame_end(why, last)
    if end == "early":
        return "UNSURE", why + (f". Already seen to be wrong: {_some(wrong)}" if wrong and not off else "")
    if off:
        return "UNSURE", f"a control does not hold, so the facts say nothing: {_some(off)}"
    if needs_steady and not (steady is not None and steady >= STEADY):
        return "UNSURE", (f"the server made {steady:.0f} steps a second and the scenario needs {STEADY:.0f}" if steady is not None
                          else "nobody counted the server's steps, and the scenario needs a steady server") + \
            (f". Seen to be wrong meanwhile: {_some(wrong)}" if wrong else "")
    if wrong:
        return blame_facts(wrong, _some(wrong) + (f". Also not seen: {_some(blind)}" if blind else "") + (f". Before that {late}" if late else ""), last)
    if blind:
        return "UNSURE", f"not seen: {_some(blind)}" + (f". Before that {late}" if late else "")
    if late:
        return "UNSURE", f"the facts hold, but {late}"
    if unclean:
        return "UNSURE", f"the facts hold, but {unclean}"
    return "PASS", f"{len(facts)} facts hold" + (f", {len(controls)} controls too" if controls else "")


# Whose fault a red is, says the last released Kiln: it plays the same scenario on the same machine. Red there too: then it is the machine, the lab
# or something as old as the last release, and nothing against this Kiln. That is INFRA, so another machine goes on, and it never becomes green
# by itself. The facts are compared, not the verdicts: an old fault in one fact must not hide a new one in another.
# last: { name, end, why, facts, controls, bare, bare_why }; bare: for a server that is gone in both, whether the game without Kiln starts here, or
# None and in bare_why the reason.

ELSEWHERE = "So it is not new in this Kiln, or it is this machine: another one has to say"


def played(last):
    """Why the last release gave no answer, or ""."""
    if last["end"] not in ("done", "gone"):  # early: what it did not get to is no fact that does not hold
        return last["why"]
    off = [c for c in last["controls"] if c["ok"] is not True] if last["end"] == "done" else []
    return f"a control does not hold there: {_some(off)}" if off else ""


def blame_end(why, last):
    """For a server that did not come up, ended by itself or stopped answering."""
    if last is None:
        return "UNSURE", f"{why}. Nobody asked whether the last release does it too: name it with --last"
    if last["bare"] is False:
        return "INFRA", f"{why}. Not even the game without Kiln starts here"
    if last["end"] == "gone":
        return "INFRA", f"{why}. The last release ({last['name']}) does not last here either: {last['why']}. " + \
            ("The game without Kiln starts here, so look at both Kilns if another machine says the same" if last["bare"]
             else f"The game without Kiln gave no answer: {last['bare_why']}. {ELSEWHERE}")
    if last["end"] in ("done", "early"):  # whatever its facts say: its server came up and lasted
        return "FAIL", f"{why}. The last release ({last['name']}) lasts here"
    return "UNSURE", f"{why}. The last release ({last['name']}) gave no answer: {last['why']}"


def blame_facts(wrong, text, last):
    """For facts that do not hold though every control does."""
    if last is None:
        return "FAIL", text
    if last["end"] == "gone":
        return "INFRA", f"{text}. The last release ({last['name']}) does not even last here: {last['why']}. {ELSEWHERE}"
    if none := played(last):
        return "FAIL", f"{text}. The last release ({last['name']}) gave no answer: {none}"
    there = {f["id"]: f["ok"] for f in last["facts"]}
    new = [f["id"] for f in wrong if there.get(f["id"]) is True]
    if new:
        return "FAIL", f"{text}. With the last release ({last['name']}) this holds here: {', '.join(new)}"
    if all(there.get(f["id"]) is False for f in wrong):
        return "INFRA", f"{text}. With the last release ({last['name']}) the same does not hold here. {ELSEWHERE}"
    return "FAIL", f"{text}. The last release ({last['name']}) gave no answer to that"


def asks_last(verdict, end):
    """Whether this outcome needs to know what the last release does."""
    return end == "gone" or verdict == "FAIL"


def again(verdict):
    """Whether this verdict gets a second try, and of what kind."""
    return {"FAIL": "alone", "INFRA": "elsewhere"}.get(verdict)


def combine(results):
    """The runs of one scenario, oldest first, as one result: the one that answers, with the others in `tries`. The engine's rule
    (tools/pipe/README.md): red and then green is UNSURE, with both. Red and then no answer (UNSURE, INFRA) stays red."""
    out, last = results[-1], results[-1]
    red = next((r for r in results[:-1] if r["verdict"] == "FAIL"), None)
    message = last.get("message", "")
    if red and last["verdict"] == "PASS":
        out = dict(last, verdict="UNSURE")
        message = f"red, then green with the same inputs. First: {red.get('message', '')}"
    elif red and last["verdict"] in ("UNSURE", "INFRA"):
        out, message = red, f"{red.get('message', '')} (its second try gave no answer: {message})"
    others = [r for r in results if r is not (red if out is red else last)]
    return dict(out, message=message, tries=[dict(verdict=r["verdict"], exit=r["exit"], began=r["began"], wall_s=r["wall_s"], message=r.get("message", ""),
                                                  evidence=r.get("evidence")) for r in others])
