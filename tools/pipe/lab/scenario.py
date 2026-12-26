# SPDX-License-Identifier: MIT
"""A scenario file: reading it, and finding what is wrong with it before any machine is used (`pipe lab check`).

A Problem says where and what, and is "wrong" (the scenario cannot run) or a "note" (a person should know). Nothing here starts a
server or runs the scenario's script; the script is only read.
"""
import ast
from dataclasses import dataclass, field
import inspect
import json
import os
from pathlib import Path
import re
import subprocess
import tomllib

import graph

from . import expect, judge, seen, verbs
from .expect import Wrong, like
from .play import AGENT, CHANNEL_MODS, Broken, Lab

SCHEMA = 1
ID = re.compile(r"[a-z0-9]+([.-][a-z0-9]+)*")
WORD = re.compile(r"[A-Za-z_][A-Za-z_0-9]*")
LEVELS = {"server": "", "ui": "a browser check", "client": "a client lab", "clients": "a client lab"}
MOST_S = 1800

# field -> (type, must be there)
TOP = {"schema": (int, True), "id": (str, True), "about": (str, True), "level": (str, True), "touches": (list, True), "gate": (bool, False),
       "smoke": (bool, False),
       "limit_s": ((int, float), True), "needs": (list, False), "faults": (str, False), "server": (dict, True), "player": (list, False),
       "step": (list, True), "fact": (list, True), "control": (list, False)}
SERVER = {"new": (bool, False), "world": (str, False), "save": (str, False), "mods": (list, True), "rows": (list, False), "config": (dict, False),
          "kiln": (str, False), "also": (list, False)}
PLAYER = {"name": (str, True), "kind": (str, True), "group": (str, False), "join": (bool, False), "ready": (str, False)}
STEP = {"do": (str, True), "who": (str, False), "as": (str, False), "until": (dict, False)}
UNTIL = {"event": "event?", "line": "text?", "count": "whole?", "within_s": "seconds", "where": "where?"}
ASKED = {"id": (str, True), "expect": (str, True)}
TYPE_NAMES = {int: "a whole number", str: "a text", bool: "true or false", list: "a list", dict: "a table", (int, float): "a number"}
GROUPS = ("admin", "least")
KILNS = ("this", "last")  # the Kiln that is judged, and the last release
THE_LABS = ("enshrouded_server.json", "kiln/config/network.json")  # the ports of this lab stand there
ONLY_ITEMS = ("Weapon_", "Armor_", "Ammo_", "Food_", "Consumable_", "Tool_", "Shield_", "Ring_", "Backpack_")  # nothing but an item is called so


@dataclass(frozen=True)
class Problem:
    file: str
    line: int
    text: str
    level: str = "wrong"

    def __str__(self):
        return f"{self.file}:{self.line}: {'note: ' if self.level == 'note' else ''}{self.text}"


@dataclass
class Scenario:
    folder: Path
    id: str = ""
    about: str = ""
    level: str = "server"
    touches: list = field(default_factory=list)
    gate: bool = False
    smoke: bool = False    # it belongs to the few that say on a new build of the game what still works
    limit_s: float = 60
    needs: list = field(default_factory=list)
    faults: str = ""       # why faults are expected here; "" = none are
    new: bool = False
    world: str = ""        # the name of a world part
    kiln: str = "this"     # the Kiln of the first start
    also: list = field(default_factory=list)  # names of folders that `run --also NAME=FOLDER` gives it, for the server's folder
    mods: list = field(default_factory=list)
    rows: list = field(default_factory=list)
    config: dict = field(default_factory=dict)
    players: list = field(default_factory=list)
    steps: list = field(default_factory=list)
    facts: list = field(default_factory=list)
    controls: list = field(default_factory=list)

    @property
    def script(self):
        path = self.folder / "steps.py"
        return path if path.is_file() else None

    @property
    def driver(self):
        """Whether an old driver plays it (driver.py)."""
        return any(st["do"] == "old_driver" for st in self.steps)

    @property
    def files(self):
        """Its folder files/, whose files go into the server's folder as they lie there, or None."""
        path = self.folder / "files"
        return path if path.is_dir() else None

    @property
    def steady(self):
        return "steady" in self.needs

    @property
    def kilns(self):
        """The Kilns that its starts have."""
        asked = {self.kiln, *(st["fields"].get("kiln") for st in self.steps if st["do"] == "restart")}
        if self.script:
            asked |= set(re.findall(r"""kiln\s*=\s*["'](\w+)["']""", self.script.read_text(encoding="utf-8")))
        return [k for k in KILNS if k in asked]

    @property
    def hands_over(self):
        """Whether a start opens a world that another Kiln wrote. What a script starts counts as one that does."""
        now, fields = self.kiln, [st["fields"] for st in self.steps if st["do"] == "restart"]
        for f in fields:
            was, now = now, f.get("kiln", now)
            if now != was and not f.get("new"):
                return True
        return len(self.kilns) > len({self.kiln, *(f["kiln"] for f in fields if "kiln" in f)})


class Places:
    """The line of a table or key. tomllib does not tell it, so the text is looked through for the n-th [[name]]."""

    def __init__(self, text):
        self.lines, self.heads = text.splitlines(), []
        for i, line in enumerate(self.lines, 1):
            if m := re.match(r"\s*\[\[?\s*([\w.]+)\s*\]\]?", line):
                self.heads.append((m[1], i))

    def of(self, table=None, n=1, key=None):
        """n counts from 1."""
        at = [i for name, i in self.heads if name == table] if table else [0]
        begin = at[n - 1] if n <= len(at) else 0
        end = min((i for _, i in self.heads if i > begin), default=len(self.lines) + 1)
        if key:
            for i in range(begin, end - 1):
                if re.match(rf"\s*[\"']?{re.escape(key)}[\"']?\s*(=|\.)", self.lines[i]):
                    return i + 1
        return max(begin, 1)


class Reader:
    """Reads one scenario file. What is wrong is collected, so that one look shows all of it."""

    def __init__(self, folder, repo):
        self.folder, self.repo, self.found = Path(folder), Path(repo), []
        self.name = self.folder.name  # what the id must be; "" for a scenario in the evidence of a run
        self.path = self.folder / "scenario.toml"
        self.file = _short(self.path, self.repo)
        self.places = Places("")

    def wrong(self, text, table=None, n=1, key=None, level="wrong"):
        self.found.append(Problem(self.file, self.places.of(table, n, key), text, level))

    def fields(self, got, known, table=None, n=1, more=()):
        """Checks a table against its fields; gives back those that are of the right type."""
        out = {}
        name = f"[[{table}]] {n}: " if table and table != "server" else "[server]: " if table else ""
        for k, v in got.items():
            if k not in known:
                if k not in more:
                    self.wrong(f"{name}there is no field {k!r}" + like(k, [*known, *more]), table, n, k)
                continue
            want = known[k][0]
            if not isinstance(v, want) or isinstance(v, bool) and want is not bool:
                self.wrong(f"{name}{k} must be {TYPE_NAMES[want]}", table, n, k)
            else:
                out[k] = v
        for k, (_, must) in known.items():
            if must and k not in got:
                self.wrong(f"{name}{k} is missing", table, n)
        return out

    def read(self):
        """The Scenario, or None when the file cannot be read at all."""
        try:
            text = self.path.read_text(encoding="utf-8")
            data = tomllib.loads(text)
        except OSError as exc:
            self.wrong(f"cannot be read ({exc.strerror})")
            return None
        except (tomllib.TOMLDecodeError, UnicodeDecodeError) as exc:
            line = re.search(r"at line (\d+)", str(exc))
            self.found.append(Problem(self.file, int(line[1]) if line else 1, f"is no TOML: {exc}"))
            return None
        self.places = Places(text)
        if data.get("schema") != SCHEMA:
            self.wrong(f"schema is {data.get('schema')!r}, this lab knows {SCHEMA}", key="schema")
            return None
        top = self.fields(data, TOP)
        s = Scenario(self.folder, **{k: top[k] for k in ("id", "about", "level", "touches", "gate", "smoke", "limit_s", "needs", "faults") if k in top})
        if s.level not in LEVELS:
            self.wrong(f"level {s.level!r}: it is one of {', '.join(LEVELS)}", key="level")
        elif LEVELS[s.level]:
            self.wrong(f"level {s.level!r} is {LEVELS[s.level]}, and that is not built: this runner knows level \"server\"", key="level")
        if s.id and not ID.fullmatch(s.id):
            self.wrong(f"id {s.id!r}: small letters, digits, dots and dashes only", key="id")
        elif s.id and self.name and s.id != self.name:
            self.wrong(f"id is {s.id!r} but the folder is called {self.name!r}: they must be the same", key="id")
        if not 0 < s.limit_s <= MOST_S:
            self.wrong(f"limit_s must be more than 0 and at most {MOST_S}", key="limit_s")
        for x in s.needs:
            if x != "steady":
                self.wrong(f"needs {x!r}: the only one is \"steady\" (at least {judge.STEADY:.0f} server steps a second)", key="needs")
        self.server(s, top.get("server", {}))
        for n, p in enumerate(self.tables(top, "player"), 1):
            p = self.fields(p, PLAYER, "player", n)
            s.players.append(p)
            if p.get("kind") == "client":
                self.wrong(f"[[player]] {n}: a real game client (kind = \"client\") is not built: this runner knows kind \"bot\"", "player", n, "kind")
            elif p.get("kind", "bot") != "bot":
                self.wrong(f"[[player]] {n}: kind {p['kind']!r}: it is \"bot\"", "player", n, "kind")
            if p.get("ready", "spawned") not in ("spawned", "intro_over"):
                self.wrong(f"[[player]] {n}: ready is \"spawned\" or \"intro_over\"", "player", n, "ready")
            if p.get("group", "admin") not in GROUPS:
                self.wrong(f"[[player]] {n}: group is one of {', '.join(GROUPS)}", "player", n, "group")
            if "name" in p and not WORD.fullmatch(p["name"]):
                self.wrong(f"[[player]] {n}: the name {p['name']!r} cannot stand in an expression: letters, digits and _", "player", n, "name")
        for n, st in enumerate(self.tables(top, "step"), 1):
            known = self.fields(st, STEP, "step", n, more=st)
            s.steps.append(dict(n=n, line=self.places.of("step", n), do=known.get("do", ""), who=known.get("who"), until=known.get("until"),
                                fields={k: v for k, v in st.items() if k not in STEP}, **{"as": known.get("as")}))
        s.facts, s.controls = ([dict(self.fields(x, ASKED, table, n), line=self.places.of(table, n)) for n, x in enumerate(self.tables(top, table), 1)]
                               for table in ("fact", "control"))
        if "step" in top and not s.steps:
            self.wrong("it has no [[step]]")
        if "fact" in top and not s.facts:
            self.wrong("it has no [[fact]]: it would prove nothing")
        return s

    def tables(self, top, name):
        out = []
        for n, x in enumerate(top.get(name, []), 1):
            if isinstance(x, dict):
                out.append(x)
            else:
                self.wrong(f"{name} must be written as [[{name}]]")
        return out

    def server(self, s, got):
        got = self.fields(got, SERVER, "server")
        ways = [k for k in ("new", "world", "save") if got.get(k)]
        if len(ways) != 1:
            self.wrong("[server] needs exactly one of new = true, world = \"name\" and save = \"name\"" + (f", not {' and '.join(ways)}" if ways else ""), "server")
        s.new, s.world = bool(got.get("new")), got.get("world") or got.get("save") or ""
        for k in ("mods", "rows", "also"):
            xs = got.get(k, [])
            for x in xs:
                if not isinstance(x, str):
                    self.wrong(f"[server] {k} is a list of texts", "server", key=k)
            setattr(s, k, [x for x in xs if isinstance(x, str)])
            for x in {x for x in s.__dict__[k] if s.__dict__[k].count(x) > 1}:
                self.wrong(f"[server] {k} names {x!r} twice", "server", key=k)
        s.kiln = got.get("kiln", "this")
        if s.kiln not in KILNS:
            self.wrong(f"[server] kiln {s.kiln!r}: it is {verbs.TYPES['kiln']}", "server", key="kiln")
        for p in sorted(s.files.rglob("*")) if s.files else ():
            if p.is_file() and (why := bad_file(p.relative_to(s.files).as_posix(), "", mods=True)):
                self.wrong(f"files/{p.relative_to(s.files).as_posix()} {why}", "server")
        for x in s.also:
            if not ID.fullmatch(x):
                self.wrong(f"[server] also {x!r}: small letters, digits, dots and dashes only", "server", key="also")
        s.config = got.get("config", {})
        for rel, content in s.config.items():
            if why := bad_file(rel, content):
                self.wrong(f"[server] config {rel!r}: {why}", "server", key="config")


def bad_file(rel, content, mods=False):
    """Why the lab writes no such file, or None. mods: it may be a mod's."""
    if not rel or rel.startswith(("/", "\\")) or ".." in Path(rel).parts or "\\" in rel or ":" in rel:
        return "is a path inside the server's folder, with /"
    if mods and rel.startswith(("mods/", "kiln/mods/")):
        return None
    if rel.endswith((".exe", ".dll", ".kfc")):
        return "is a program or the game's data, not a setting"
    if os.path.normpath(rel).lower() in THE_LABS:
        return "the lab writes this file itself: the ports of this server stand in it"
    if not isinstance(content, (str, dict)):
        return "its content is a text, or a table that is written as JSON"
    return None


def _short(path, repo):
    try:
        return Path(path).resolve().relative_to(Path(repo).resolve()).as_posix()
    except ValueError:
        return str(path)


# ---- what the repository knows -----------------------------------------------------------------------------------------------

class Known:
    """Events, items, templates, rows and mods as this repository has them. Each is read once, when it is asked for."""

    def __init__(self, repo, folders):
        self.repo, self.folders, self._kept = Path(repo), [Path(f) for f in folders], {}

    def _once(self, name, make):
        if name not in self._kept:
            self._kept[name] = make()
        return self._kept[name]

    def grep(self, *args, places):
        """What git grep finds in these folders. A step's folder is no checkout; there it reads all files."""
        loose = [] if (self.repo / ".git").exists() else ["--no-index"]
        r = subprocess.run(["git", "-C", str(self.repo), "grep", *loose, "-h", "-o", *args, "--", *(p for p in places if (self.repo / p).exists())],
                           capture_output=True, encoding="utf-8")
        if r.returncode not in (0, 1):
            raise Broken(f"git grep in {self.repo}: {r.stderr.strip()[-300:]}")
        return r.stdout.splitlines()

    @property
    def files(self):
        def read():
            if not (self.repo / ".git").exists():
                return [os.path.relpath(os.path.join(home, f), self.repo) for home, _, names in os.walk(self.repo) for f in names]
            return subprocess.run(["git", "-C", str(self.repo), "ls-files", "-z", "--cached", "--others", "--exclude-standard"], capture_output=True, encoding="utf-8",
                                  check=True).stdout.split("\0")[:-1]
        return self._once("files", read)

    @property
    def events(self):
        """name -> who tells it, from the table of labs/EVENTS.md."""
        def read():
            text = (self.repo / "labs/EVENTS.md").read_text(encoding="utf-8")
            rows = re.findall(r"^\| `([a-z_.]+)` \|(.*?)\| ([a-z, ]+) \|", text, re.M)
            return {name: dict(fields=re.findall(r"`(\w+)`", fields), told={x.strip() for x in told.split(",")}) for name, fields, told in rows}
        return self._once("events", read)

    @property
    def items(self):
        def read():
            text = (self.repo / "managed/services/Kiln.Items/Data/items.tsv").read_text(encoding="utf-8")
            rows = [x.split("\t") for x in text.splitlines() if x and not x.startswith("#")]
            return {r[1] for r in rows if len(r) > 1} | {r[0] for r in rows}
        return self._once("items", read)

    def no_item(self, text):
        """Why a text of steps.py, or of a step that it defines, must be a mistyped item, or None."""
        if not text.startswith(ONLY_ITEMS) or text in self.items or not WORD.fullmatch(text) or self.in_code([text]):
            return None
        return f"the game has no item {text!r}" + like(text, self.items)

    @property
    def bots(self):
        """What the bots' client has: class -> its methods and fields, read from tools/labbot/labbot.py."""
        def read():
            tree = ast.parse((self.repo / "tools/labbot/labbot.py").read_text(encoding="utf-8"))
            return {c.name: {x.name for x in c.body if isinstance(x, ast.FunctionDef)}
                    | {x.attr for x in ast.walk(c) if isinstance(x, ast.Attribute) and isinstance(x.ctx, ast.Store) and getattr(x.value, "id", "") == "self"}
                    for c in tree.body if isinstance(c, ast.ClassDef)}
        return self._once("bots", read)

    def in_code(self, words):
        """Those of `words` that stand somewhere in the repository between quotes or in its catalogues."""
        words = sorted(set(words))
        if not words:
            return set()
        return set(self.grep("-w", "-F", *(x for w in words for x in ("-e", w)), places=("native", "managed", "sigdb", "mods", "docs", "crates", "schema")))

    @property
    def rows(self):
        """Every quoted word with a dot in the native and managed code and the signature database: rows are named there and nowhere else."""
        def read():
            return {x.strip('"') for x in self.grep("-E", r'"[a-z][a-z0-9_]*(\.[a-z0-9_]+)+"', places=("sigdb/capabilities", "native", "managed"))}
        return self._once("rows", read)

    def mod(self, name, scenario):
        """The folder of a lab mod: the scenario's own, one that all labs share, or one of the repository's test mods."""
        for home in (scenario.folder / "mods", *(f / "mods" for f in self.folders), self.repo / "mods/tests"):
            if (home / name / "kiln.mod.json").is_file():
                return home / name
        return None

    def mods(self, scenario):
        return sorted({p.parent.name for home in (scenario.folder / "mods", *(f / "mods" for f in self.folders), self.repo / "mods/tests")
                       for p in home.glob("*/kiln.mod.json")})


def manifest(folder):
    """A mod's kiln.mod.json; it may hold // comments and a last comma. Raises ValueError."""
    text = (folder / "kiln.mod.json").read_text(encoding="utf-8")
    text = re.sub(r",(\s*[}\]])", r"\1", re.sub(r"^\s*//.*$", "", text, flags=re.M))
    got = json.loads(text)
    if not isinstance(got, dict) or not isinstance(got.get("id"), str):
        raise ValueError("it has no id")
    return got


# ---- the checks that need the repository --------------------------------------------------------------------------------------

class Checker:
    def __init__(self, reader, scenario, known):
        self.r, self.s, self.known = reader, scenario, known
        self.verbs, self.functions = {}, {}   # those of steps.py: name -> (must, may) and name -> (fewest, most)
        self.made = {}                        # name -> number of the step that makes it
        self.starts = 1 + sum(st["do"] == "restart" for st in scenario.steps)  # None when steps.py makes some too

    def all(self):
        s = self.s
        self.touches()
        self.script()
        self.mods()
        self.rows()
        names = [p.get("name") for p in s.players]
        for n, x in enumerate(names, 1):
            if x and names.index(x) != n - 1:
                self.r.wrong(f"[[player]] {n}: there is a player {x!r} already", "player", n, "name")
        if s.players and not set(s.mods) & set(CHANNEL_MODS):
            self.r.wrong(f"players need a mod that opens the control channel: {' or '.join(CHANNEL_MODS)} in [server] mods", "server", key="mods")
        if s.steady and AGENT not in s.mods:
            self.r.wrong(f"needs = [\"steady\"]: only the mod {AGENT} counts server steps, and it is not in [server] mods", key="needs")
        templates = {}
        for st in s.steps:
            self.step(st, templates)
        self.templates(templates)
        self.asked()
        self.time()

    def step_wrong(self, st, text, key=None, level="wrong"):
        self.r.wrong(f"step {st['n']} ({st['do'] or '?'}): {text}", "step", st["n"], key, level)

    # ---- steps ----
    def step(self, st, templates):
        do = st["do"]
        if not do:
            return
        own = self.verbs.get(do)
        verb = None if own else verbs.VERBS.get(do)
        if not own and not verb:
            self.step_wrong(st, f"there is no verb {do!r}" + like(do, [*verbs.VERBS, *self.verbs]), "do")
            return
        names = [p.get("name") for p in self.s.players]
        if st["who"] and st["who"] not in names:
            self.step_wrong(st, f"there is no [[player]] {st['who']!r}" + like(st["who"], names), "who")
        if own:
            self.own_verb(st, own)
        else:
            if verb.who == "must" and not st["who"]:
                self.step_wrong(st, "who does it? It needs who = \"a player's name\"")
            if verb.who is None and st["who"]:
                self.step_wrong(st, "no player does this: leave out who", "who")
            if verb.agent and AGENT not in self.s.mods:
                self.step_wrong(st, f"only the mod {AGENT} can do this, and it is not in [server] mods", "do")
            for k in st["fields"]:
                if k not in verb.fields:
                    self.step_wrong(st, f"it has no field {k!r}" + like(k, [*verb.fields, *STEP]), k)
            for k, t in verb.must.items():
                if k not in st["fields"]:
                    self.step_wrong(st, f"{k} is missing: {verbs.TYPES[t]}")
            for k, t in verb.fields.items():
                if k in st["fields"] and (why := self.bad(t, st["fields"][k], st, templates)):
                    self.step_wrong(st, f"{k}: {why}", k)
            if do == "wait":
                self.waited(st, st["fields"])
            if do == "pause":
                self.step_wrong(st, f"it waits {st['fields'].get('seconds', '?')} s without an event, because: {st['fields'].get('why', '?')}", level="note")
            if do == "old_driver":
                self.step_wrong(st, f"it runs a program of its own, {' '.join(map(str, st['fields'].get('run') or ['?']))[:80]}: what an old driver is for. A new lab has steps", level="note")
                if self.s.players:
                    self.step_wrong(st, "a driver brings its own players: leave out [[player]]", "do")
                if other := next((x["do"] for x in self.s.steps if x["do"] != "old_driver"), None):
                    self.step_wrong(st, f"nobody knows whether a server runs when a driver is done, and the step {other} needs one: old_driver is the only verb of its scenario", "do")
            there = [*self.s.mods, *self.s.also, *(["files"] if self.s.files else [])]
            if do == "restart" and (none := [m for m in st["fields"].get("without") or [] if isinstance(m, str) and m not in there]):
                self.step_wrong(st, f"without {none[0]!r}: it is no mod of [server] mods and none of its files" + like(none[0], there), "without")
            if do == "restart" and st["fields"].get("over") and "kiln" not in st["fields"]:
                self.step_wrong(st, "over goes with kiln = \"this\" or \"last\": which files are unzipped?", "over")
            if do == "restart" and st["fields"].get("new") and "back_to" in st["fields"]:
                self.step_wrong(st, "the world is either new or that of an earlier start: new or back_to", "new")
        if st["until"] is not None:
            for k in st["until"]:
                if k not in UNTIL:
                    self.step_wrong(st, f"until has no field {k!r}" + like(k, UNTIL), "until")
            for k, t in UNTIL.items():
                if k in st["until"] and (why := self.bad(t.rstrip("?"), st["until"][k], st, templates)):
                    self.step_wrong(st, f"until {k}: {why}", "until")
            if "within_s" not in st["until"]:
                self.step_wrong(st, "until needs within_s: how long at most", "until")
            self.waited(st, st["until"])
        if name := st["as"]:
            if not WORD.fullmatch(name) or name in expect.WORDS:
                self.step_wrong(st, f"as = {name!r} cannot stand in an expression: letters, digits and _", "as")
            elif name in names or name in self.made:
                self.step_wrong(st, f"as = {name!r}: that name is taken" + (f" by step {self.made[name]}" if name in self.made else " by a player"), "as")
            else:
                self.made[name] = st["n"]

    def waited(self, st, got):
        if ("event" in got) == ("line" in got):
            self.step_wrong(st, "it waits for either an event or a line of kiln.log: exactly one of the two")
        if "where" in got and "event" not in got:
            self.step_wrong(st, "where is about an event's fields, and no event is named", "where")
        if isinstance(got.get("event"), str) and not self.told(got["event"]):
            self.step_wrong(st, f"only the mod {AGENT} tells {got['event']}, and it is not in [server] mods")

    def own_verb(self, st, own):
        must, may = own
        for k in st["fields"]:
            if k not in must and k not in may and may != "any":
                self.step_wrong(st, f"the function {st['do']} in steps.py has no parameter {k!r}" + like(k, [*must, *may]), k)
        for text in _texts(st["fields"]):
            if why := self.known.no_item(text):
                self.step_wrong(st, why)
        for k in must:
            if k != "who" and k not in st["fields"]:
                self.step_wrong(st, f"the function {st['do']} in steps.py needs {k}")
        if ("who" in must) != bool(st["who"]):
            self.step_wrong(st, f"the function {st['do']} in steps.py " + ("needs who" if "who" in must else "takes no who"), "who")

    def told(self, event):
        """Whether somebody on this server tells this event."""
        known = self.known.events.get(event)
        return not known or AGENT in self.s.mods or known["told"] - {"agent"}

    def event(self, name):
        """Why a scenario cannot wait for this event, or None."""
        if name in self.known.events or any(name.startswith(m + ".") for m in self.s.mods):
            return None
        return f"there is no event {name!r}" + (like(name, self.known.events) or "; labs/EVENTS.md lists them") + ". A mod's own events begin with its id"

    def thing(self, x, st):
        if not isinstance(x, str):
            return "must be " + verbs.TYPES["thing"]
        if x in [p.get("name") for p in self.s.players] or x in self.made:
            return None
        later = next((o["n"] for o in self.s.steps if o["as"] == x), None)
        return f"{x!r} is made by step {later}, which comes later" if later else f"nothing is called {x!r}" + like(x, [*self.made, *(p.get("name") for p in self.s.players)])

    def bad(self, t, v, st, templates):
        """Why a value is not of this type, or None."""
        number = _number(v)
        if t == "place":
            if isinstance(v, dict):
                if set(v) - {"near", "by"} or "near" not in v or not _three(v.get("by", [0, 0, 0])):
                    return "must be " + verbs.TYPES["place"]
                return self.thing(v["near"], st)
            return None if _three(v) else "must be " + verbs.TYPES["place"]
        if t == "thing":
            return self.thing(v, st)
        ok = {"number": number, "whole": number and isinstance(v, int) and v >= 1, "seconds": number and 0 < v <= MOST_S, "start": number and isinstance(v, int), "yes": isinstance(v, bool), "axis": number and -1 <= v <= 1,
              "mods": isinstance(v, list) and all(isinstance(x, str) for x in v), "words": isinstance(v, list) and v and all(isinstance(x, str) and x for x in v), "values": isinstance(v, dict) and v, "files": isinstance(v, dict)}
        if not ok.get(t, isinstance(v, str) and bool(v)):
            return "must be " + verbs.TYPES[t]
        if t == "item" and v not in self.known.items:
            return f"the game has no item {v!r}" + like(v, self.known.items)
        if t == "template":
            templates.setdefault(v, st)
        if t == "event":
            return self.event(v)
        if t == "where":
            return self.where(v, (st["until"] or st["fields"]).get("event"))
        if t == "mod" and v not in self.s.mods:
            return f"no mod {v!r} is in [server] mods" + like(v, self.s.mods)
        if t == "start":
            now = 1 + sum(o["do"] == "restart" for o in self.s.steps[:st["n"] - 1])
            return None if 1 <= v <= now else f"there was no start {v} yet: this step ends start {now}"
        if t == "end" and v not in ("stop", "kill") or t == "kiln" and v not in KILNS or t == "blow" and v not in ("light", "heavy", "special"):
            return "must be " + verbs.TYPES[t]
        if t == "files":
            return next((f"{rel!r}: {why}" for rel, content in v.items() if (why := bad_file(rel, content))), None)
        if t == "values":
            for name, text in v.items():
                if not WORD.fullmatch(name):
                    return f"{name!r} is no name: letters, digits and _"
                if why := self.expression(text):
                    return f"{name}: {why}"
        return None

    # ---- expressions ----
    def expression(self, text, more=()):
        """Why an expression is wrong, or None."""
        names = {*(p.get("name") for p in self.s.players), *self.made, *more}
        try:
            tree = expect.parse(text)
            found = expect.problems(tree, names, self.functions, judge.PLAIN)
            for n in expect.walk(tree):
                found += self.call(n)
        except Wrong as exc:
            return f"{text!r}: {exc}" + (f" (at character {exc.at + 1})" if exc.at else "")
        return f"{text!r}: " + "; ".join(why for _, why in sorted(found, key=lambda x: x[0])) if found else None

    def call(self, n):
        """What only a look at a call's arguments shows: events and rows that do not exist, mods that are not there, starts that never were."""
        if n.kind != "call":
            return []
        out, takes = [], list(inspect.signature(judge.FUNCTIONS[n.value]).parameters)[1:] if n.value in judge.FUNCTIONS else []
        given = {name: k.value for name, k in zip(takes, n.kids) if k.kind == "value"}
        if "start" in given and self.starts and (expect.kind_of(given["start"]) != "number" or given["start"] not in range(1, self.starts + 1)):
            out.append((n.at, f"{n.value}(): there is no start {expect.show(given['start'])}: the server of this scenario starts {self.starts} times"))
        if n.value == "item_count" and isinstance(given.get("item"), str) and given["item"] not in self.known.items:
            out.append((n.at, f"the game has no item {given['item']!r}" + like(given["item"], self.known.items)))
        return out + self.first_word(n)

    def first_word(self, n):
        if not n.kids or n.kids[0].kind != "value" or not isinstance(n.kids[0].value, str):
            return []
        first, out = n.kids[0].value, []
        if n.value == "count":
            out.append(self.event(first) or (None if self.told(first) else f"only the mod {AGENT} tells {first}, and it is not in [server] mods"))
            if len(n.kids) > 1 and n.kids[1].kind == "value":
                out.append(self.where(n.kids[1].value, first))
        if n.value == "row" and first not in self.known.rows:
            out.append(f"there is no capability row {first!r}" + like(first, self.known.rows))
        if n.value == "lines" and first not in self.s.mods:
            out.append(f"no mod {first!r} is in [server] mods" + like(first, self.s.mods))
        return [(n.at, why) for why in out if why]

    def where(self, text, event):
        """An expression about one event. The fields of a mod's own events are not known here."""
        if event in self.known.events:
            return self.expression(text, {*self.known.events[event]["fields"], "step", "utc", "start", "who", "n"})
        try:
            return expect.parse(text) and None
        except Wrong as exc:
            return f"{text!r}: {exc}"

    def asked(self):
        ids = {}
        for table, xs in (("fact", self.s.facts), ("control", self.s.controls)):
            for n, x in enumerate(xs, 1):
                if x.get("id") == judge.FAULTS:
                    self.r.wrong(f"[[{table}]] {n}: {x['id']!r} is a fact that the lab adds to every scenario by itself", table, n, "id")
                if x.get("id") in ids:
                    self.r.wrong(f"[[{table}]] {n}: the id {x['id']!r} is taken by [[{ids[x['id']]}]]", table, n, "id")
                elif "id" in x:
                    ids[x["id"]] = f"{table}"
                if "expect" in x and (why := self.expression(x["expect"]) or judge.always(expect.parse(x["expect"]))):
                    self.r.wrong(f"[[{table}]] {n}: {why}", table, n, "expect")
        if self.s.gate and not self.s.controls:
            self.r.wrong("it guards a release and has no [[control]]: nothing would show that its facts mean anything", key="gate")

        if self.s.smoke and (self.s.kilns != ["this"] or self.s.also):
            self.r.wrong("smoke = true: that set runs on any machine and any build of the game, so without the last release and without files that somebody has "
                         "to bring", key="smoke")

    # ---- the rest ----
    def touches(self):
        files = self.known.files
        for x in self.s.touches:
            if not isinstance(x, str) or not any(map(graph.pattern(x).fullmatch, files)):
                self.r.wrong(f"touches {x!r} is no file of this repository", key="touches")
        if not self.s.touches and not any(p.text.startswith("touches") for p in self.r.found):
            self.r.wrong("touches is empty: which files should make this lab run?", key="touches")

    def mods(self):
        s = self.s
        for m in s.mods:
            folder = self.known.mod(m, s)
            if folder is None:
                self.r.wrong(f"[server] mods: there is no mod {m!r} in {_short(s.folder, self.r.repo)}/mods, labs/mods or mods/tests"
                             + like(m, self.known.mods(s)), "server", key="mods")
                continue
            at = _short(folder, self.r.repo)
            try:
                got = manifest(folder)
            except (OSError, ValueError) as exc:
                self.r.wrong(f"{at}/kiln.mod.json cannot be used: {exc}", "server", key="mods")
                continue
            if got["id"] != m:
                self.r.wrong(f"{at} is the mod {got['id']!r}: name it so in [server] mods, and its folder too", "server", key="mods")
            projects = sorted(folder.glob("*.csproj"))
            if got.get("entryAssembly") and len(projects) != 1:
                self.r.wrong(f"{at} has {len(projects)} .csproj files, it needs one", "server", key="mods")
            for p in projects:
                for ref in re.findall(r"<ProjectReference\s+Include=\"([^\"]+)\"", p.read_text(encoding="utf-8")):
                    if "$(" not in ref and not (folder / ref.replace("\\", "/")).is_file():
                        self.r.wrong(f"{at}/{p.name} refers to {ref}, which is not there", "server", key="mods")
            wants = got.get("dependencies") or {}
            for dep in wants if isinstance(wants, dict) else [d.get("id") for d in wants if isinstance(d, dict) and not d.get("optional")]:
                if dep not in s.mods and not str(dep).startswith("kiln"):
                    self.r.wrong(f"{at} needs the mod {dep!r}, and it is not in [server] mods", "server", key="mods")
        if set(CHANNEL_MODS) <= set(s.mods):
            self.r.wrong(f"{' and '.join(CHANNEL_MODS)} open the same channel: take one of them", "server", key="mods")

    def rows(self):
        for x in self.s.rows:
            if x not in self.known.rows:
                self.r.wrong(f"[server] rows: there is no capability row {x!r}" + like(x, self.known.rows), "server", key="rows")

    def templates(self, asked):
        have = self.known.in_code(asked)
        for x, st in asked.items():
            if x not in have:
                self.step_wrong(st, f"the template {x!r} stands nowhere in this repository, so its name is not checked; a wrong one shows when the "
                                    "server is asked for it", "template", "note")

    def time(self):
        """Waits that together are longer than the scenario may take can never all be used."""
        s, whole = self.s, 0.0
        for st in s.steps:
            for x in (st["fields"].get("within_s"), (st["until"] or {}).get("within_s"),
                      st["fields"].get("seconds") if st["do"] == "pause" else 0):
                whole += x if isinstance(x, (int, float)) and not isinstance(x, bool) else 0
        if whole > s.limit_s:
            self.r.wrong(f"its waits and pauses may take {whole:g} s together, and limit_s is {s.limit_s:g}", key="limit_s", level="note")

    # ---- steps.py ----
    def script(self):
        """The functions of steps.py: with `lab` first they are verbs, with `record` first functions of `expect`. It is only read, never run."""
        self.functions = {name: judge.arity(f) for name, f in judge.FUNCTIONS.items()}
        path = self.s.script
        if not path:
            return
        file = _short(path, self.r.repo)

        def wrong(text, node, level="wrong"):
            self.r.found.append(Problem(file, getattr(node, "lineno", 1), text, level))

        try:
            text = path.read_text(encoding="utf-8")
            tree = ast.parse(text, str(path))
            self.starts = None if re.search(r"""\.restart\(|["']restart["']""", text) else self.starts
        except (SyntaxError, UnicodeDecodeError, ValueError) as exc:
            self.r.found.append(Problem(file, getattr(exc, "lineno", None) or 1, f"is no Python: {getattr(exc, 'msg', exc)}"))
            return
        used = {st["do"] for st in self.s.steps}
        for f in tree.body:
            if not isinstance(f, ast.FunctionDef) or f.name.startswith("_"):
                continue
            a = f.args
            names, plain = [x.arg for x in a.posonlyargs + a.args], len(a.args) + len(a.posonlyargs) - len(a.defaults)
            must = names[:plain] + [x.arg for x, d in zip(a.kwonlyargs, a.kw_defaults) if d is None]
            may = names[plain:] + [x.arg for x, d in zip(a.kwonlyargs, a.kw_defaults) if d is not None]
            if names[:1] == ["lab"]:
                self.verbs[f.name] = (must[1:], "any" if a.kwarg else may)
                if f.name in verbs.VERBS:
                    wrong(f"{f.name} is a verb of the lab already", f)
                elif f.name not in used:
                    wrong(f"no step uses {f.name}", f, "note")
            elif names[:1] == ["record"]:
                if f.name in judge.FUNCTIONS:
                    wrong(f"{f.name} is a function of the lab already", f)
                self.functions[f.name] = (len(must) - 1, 99 if a.vararg else len(names) - 1)
            else:
                wrong(f"{f.name}: a step's function begins with the parameter `lab`, one for `expect` with `record`, a helper's name with _", f)
        Script(tree, wrong, self).look()


NO_SLEEP = "no sleep in a lab: wait for an event (lab.wait), for server steps (lab.settle), or say why (lab.pause)"


class Script(ast.NodeVisitor):
    """What the nine Python errors of two days in the old labs were: sleeps, names that do not exist, calls that the bot client has not."""

    def __init__(self, tree, wrong, checker):
        self.tree, self.wrong, self.checker, self.bots = tree, wrong, checker, checker.known.bots
        self.lab = {n for n in dir(Lab) if not n.startswith("_")} | {"record", "kept", "players", "labbot", "scenario", "agent", "bench"}

    def look(self):
        import builtins
        import symtable
        known = set(dir(builtins)) | {"__file__", "__name__"}
        for n in ast.walk(self.tree):
            if isinstance(n, (ast.Import, ast.ImportFrom)):
                known |= {(a.asname or a.name).split(".")[0] for a in n.names}
                for a in n.names:
                    self.imported(n, a.name if isinstance(n, ast.Import) else f"{n.module or ''}.{a.name}")
            elif isinstance(n, (ast.FunctionDef, ast.ClassDef)):
                known.add(n.name)
            elif isinstance(n, ast.Name) and not isinstance(n.ctx, ast.Load):
                known.add(n.id)
            elif isinstance(n, ast.arg):
                known.add(n.arg)
            elif isinstance(n, ast.ExceptHandler) and n.name:
                known.add(n.name)
            elif isinstance(n, (ast.MatchAs, ast.MatchStar)) and n.name:
                known.add(n.name)
        for n in ast.walk(self.tree):
            if isinstance(n, ast.Name) and isinstance(n.ctx, ast.Load) and n.id not in known:
                self.wrong(f"nothing is called {n.id!r}" + like(n.id, known), n)
            if isinstance(n, ast.Attribute) and isinstance(n.value, ast.Name):
                if n.value.id == "lab" and n.attr not in self.lab:
                    self.wrong(f"lab has no {n.attr!r}" + like(n.attr, self.lab), n)
                if n.value.id == "seen" and not hasattr(seen, n.attr):
                    self.wrong(f"seen has no {n.attr!r}" + like(n.attr, dir(seen)), n)
                if n.attr == "sleep":
                    self.wrong(NO_SLEEP, n)
                if n.value.id == "os" and n.attr.startswith(("system", "popen", "spawn", "exec", "fork", "posix_spawn", "kill")):
                    self.wrong(f"os.{n.attr}: a lab's script talks to its server through `lab` and starts or ends nothing by itself", n)
            if isinstance(n, ast.Attribute) and isinstance(n.value, ast.Attribute):  # who.bot.x, lab.labbot.x
                of = {"bot": "Bot", "labbot": "Lab"}.get(n.value.attr)
                if of and n.attr not in self.bots.get(of, ()):
                    self.wrong(f"{n.value.attr} has no {n.attr!r}" + like(n.attr, self.bots.get(of, ())) + " (tools/labbot/labbot.py)", n)
                elif of == "Bot" and n.attr == "stay":
                    self.wrong(NO_SLEEP, n)
            if isinstance(n, ast.Constant) and isinstance(n.value, str) and (why := self.checker.known.no_item(n.value)):
                self.wrong(why, n)
            if isinstance(n, ast.FunctionDef) and any(a.arg == "lab" for a in n.args.args):
                for loop in (x for x in ast.walk(n) if isinstance(x, ast.While)):
                    if not any(isinstance(x, ast.Name) and x.id == "lab" for x in ast.walk(loop)):
                        self.wrong("this loop never asks `lab` for anything: nobody answers the server in it, and it does not end when the server does", loop)
            if isinstance(n, ast.Call) and isinstance(n.func, ast.Name) and n.func.id in ("sleep", "eval", "exec", "__import__"):
                self.wrong(f"no {n.func.id}() in a lab", n)
            if isinstance(n, ast.Call) and isinstance(n.func, ast.Attribute) and isinstance(n.func.value, ast.Name) and n.func.value.id == "lab":
                self.called(n)

    def imported(self, node, name):
        if name == "time.sleep":
            self.wrong(NO_SLEEP, node)
        if name.split(".")[0] in ("subprocess", "socket", "threading", "multiprocessing", "asyncio", "concurrent", "importlib", "ctypes", "signal"):
            self.wrong(f"imports {name}: a lab's script talks to its server through `lab` and starts nothing of its own", node)

    def called(self, n):
        """lab.f(...) with the arguments that f takes, and the verb or event that stands there as a word."""
        f, given = getattr(Lab, n.func.attr, None), {k.arg: k.value for k in n.keywords if k.arg}
        word = n.args[0] if n.args else given.get({"do": "name", "wait": "event", "came": "event"}.get(n.func.attr))
        word = word.value if isinstance(word, ast.Constant) and isinstance(word.value, str) else None
        if n.func.attr == "pause":
            self.wrong("it waits without an event (lab.pause)", n, "note")
        if word and n.func.attr in ("wait", "came") and (why := self.checker.event(word)):
            self.wrong(why, n)
        if word and n.func.attr == "do":
            verb = verbs.VERBS.get(word)
            if not verb:
                self.wrong(f"there is no verb {word!r}" + like(word, verbs.VERBS), n)
            elif len(given) == len(n.keywords):
                for k in given:
                    if k not in verb.fields and k != "who":
                        self.wrong(f"{word} has no field {k!r}" + like(k, verb.fields), n)
                for k in verb.must:
                    if k not in given:
                        self.wrong(f"{word}: {k} is missing", n)
                if verb.who == "must" and len(n.args) < 2 and "who" not in given:
                    self.wrong(f"{word}: who does it? lab.do({word!r}, \"a player's name\", ...)", n)
        if not inspect.isfunction(f) or any(isinstance(a, ast.Starred) for a in n.args) or any(k.arg is None for k in n.keywords):
            return
        try:
            inspect.signature(f).bind(None, *n.args, **{k.arg: k for k in n.keywords})
        except TypeError as exc:
            self.wrong(f"lab.{n.func.attr}: {exc}", n)


def _number(v):
    """TOML has inf and nan too, and those are no numbers here."""
    return isinstance(v, (int, float)) and not isinstance(v, bool) and abs(v) < 1e12


def _three(v):
    return isinstance(v, list) and len(v) == 3 and all(map(_number, v))


def _texts(v):
    """Every text in a step's fields, however deep."""
    if isinstance(v, str):
        yield v
    for x in v.values() if isinstance(v, dict) else v if isinstance(v, list) else ():
        yield from _texts(x)


def folders(labs):
    """The scenario folders below the given folders of labs."""
    return [p.parent for home in labs for p in sorted(Path(home).glob("*/scenario.toml"))]


def questions(folder, repo):
    """(Scenario or None, [Problem]) of a scenario whose run is over: only what its questions need is looked at. Its mods and files may be gone."""
    reader = Reader(folder, repo)
    reader.name = "" if reader.folder.name == "scenario" else reader.name
    s = reader.read()
    if s is not None:
        checker = Checker(reader, s, Known(repo, []))
        checker.made = {st["as"]: st["n"] for st in s.steps if st["as"]}
        checker.script()
        checker.asked()
    return s, [p for p in reader.found if p.level == "wrong"]


def _afterwards(scenario, known, made):
    """A Checker for what is asked of a server that has played the scenario's steps. made: the names that are there."""
    c = Checker(Reader(scenario.folder, known.repo), scenario, known)
    c.script()
    c.made, c.r.found, c.starts = dict(made), [], None
    return c


def check_step(scenario, known, step, made):
    """[Problem] of one more step (`pipe lab ask`)."""
    c, templates = _afterwards(scenario, known, made), {}
    c.step(step, templates)
    c.templates(templates)
    return c.r.found


def check_question(scenario, known, text, made):
    """Why an expression is wrong, or None."""
    return _afterwards(scenario, known, made).expression(text) if text else None


def load(folder, repo, known=None):
    """(Scenario or None, [Problem]) of one folder, with every check that needs no machine."""
    reader = Reader(folder, repo)
    s = reader.read()
    if s is not None:
        Checker(reader, s, known or Known(repo, [Path(folder).parent])).all()
    return s, sorted(set(reader.found), key=lambda p: (p.file, p.line, p.text))
