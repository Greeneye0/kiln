# SPDX-License-Identifier: MIT
"""Reads pipeline/steps.toml and pipeline/checks/*.toml into a graph of steps, and refuses what the rules forbid.

parse()  checks tables and fields; it needs only the texts.
expand() finds the files: one step per discovered file, the files each step reads, the order, cycles.
load()   does both for a commit's tree.
"""
import bisect
import dataclasses
import difflib
import re
import shlex
import tomllib

import release
from formats import KINDS, REUSED, STEP_NAME, STEPS_SCHEMA, PipeError
from shards import SPLITS

STEPS_FILE = "pipeline/steps.toml"
CHECKS = re.compile(r"pipeline/checks/[^/]+\.toml")
# not catalogue files: the list of test-like files that are no check (complete.py), and of checks whose red blocks nobody for a while (quarantine.py)
NOT_ENTRIES = ("pipeline/checks/not-a-check.toml", "pipeline/checks/quarantine.toml")
NAMES = re.compile(r"\{(version|plain|[\w./-]+\.commit)\}")   # what a stage's `files` may leave open (named)

TEXT, TEXTS, NUMBER, YES = "a text", "a list of texts", "a number above 0", "true or false"
FIELDS = {
    "run": TEXT, "why": TEXT, "kind": TEXT, "src": TEXTS, "deps": TEXTS, "out": TEXTS, "discover": TEXTS, "name": TEXT,
    "reads": TEXTS, "split": TEXT, "shards": NUMBER, "needs": TEXTS, "env": TEXTS, "private": TEXTS, "stamp": YES, "net": YES, "sha256": TEXT, "verify": TEXT,
    "cache": TEXTS, "cores": NUMBER, "ram_gb": NUMBER, "limit_s": NUMBER, "est_s": NUMBER, "tier": TEXT, "class": TEXT,
    "owner": TEXT, "protects": TEXT, "covers": TEXTS, "fix": TEXT, "fixes": TEXTS, "only": TEXTS,
}
CHOICES = {
    "kind": KINDS, "name": ("stem", "path"), "split": ("project", "class", "file", "spec", "none"),
    "tier": ("edit", "merge", "full", "touched", "release", "nightly"), "class": ("pure", "timing", "network", "device", "release"),
}
SETTINGS = {"unnamed_paths": ("fail", "off"), "stamped": TEXTS, "shared_caches": TEXTS, "unsealed_caches": TEXTS}
PLAIN_NAME = re.compile(r"[A-Za-z0-9_][A-Za-z0-9_.-]*")
ENV_NAME = re.compile(r"[A-Za-z_][A-Za-z0-9_]*")


@dataclasses.dataclass(frozen=True)
class Step:
    name: str
    entry: str            # the table it comes from: "check-glibc" for "check-glibc/linux/x.deb"
    where: str            # file of that table, for messages
    kind: str
    run: tuple            # script and arguments
    why: str
    src: tuple = ()       # repository files it reads, its script among them
    inputs: tuple = ()    # ((input name, (paths)), …)
    deps: tuple = ()      # step names
    stages: tuple = ()    # of a build beside the engine: those whose files it reads (stages.py)
    found: bool = False   # discover found it in an input folder
    takes: tuple = ()     # ((step name, (patterns)), …): of these deps it takes only the outputs the patterns name
    out: tuple = ()       # patterns
    needs: tuple = ()
    env: tuple = ()
    private: tuple = ()   # names of environment values that no key, plan or journal shows
    cache: tuple = ()
    stamp: bool = False
    net: bool = False
    sha256: str = ""
    verify: tuple = ()
    cores: int = 1
    ram_gb: float = 2
    limit_s: float = 600
    est_s: float = 10
    tier: str = ""
    cls: str = ""
    owner: str = ""
    protects: str = ""
    shard: str = ""       # with split: "2of4", or "sum" for the step that adds the shards up and starts nothing
    times: tuple = ()     # ((unit, seconds), …) as last known, for a shard: plan.with_times
    fix: tuple = ()       # script and arguments that make the generated files this check compares
    fixes: tuple = ()     # patterns of those files: repository paths
    problem: str = ""     # it can't run: BROKEN with this text

    @property
    def script(self):
        return self.run[0]

    @property
    def reused(self):
        return self.kind in REUSED

    @property
    def gate(self):
        return self.entry.startswith("gate-")


@dataclasses.dataclass
class Declared:
    entries: dict         # name -> (where, table)
    targets: dict         # name -> (why, [names])
    inputs: dict          # name -> why
    stages: dict          # name -> why
    unused: dict          # pattern -> why
    makers: dict = dataclasses.field(default_factory=dict)   # stage -> {"steps": [entries], "files": [paths]}: steps that make the input folders
    unnamed_paths: str = "fail"
    stamped: tuple = ()
    shared_caches: tuple = ()
    unsealed_caches: tuple = ()
    target_files: dict = dataclasses.field(default_factory=dict)   # name -> its file
    left_out: dict = dataclasses.field(default_factory=dict)       # name -> (where, table) of what only another kind of release has: only_for


@dataclasses.dataclass
class Graph:
    steps: dict
    entries: dict         # entry -> [step names]
    targets: dict         # target -> (why, [names])
    inputs: dict          # input folder -> why
    unnamed: list         # repository paths no step names
    unnamed_rule: str     # fail | off
    absent: dict = dataclasses.field(default_factory=dict)  # entry -> input folder that was not given
    tables: dict = dataclasses.field(default_factory=dict)  # entry -> (file, its table), the absent ones too
    shared_caches: tuple = ()   # names of caches that travel to other machines
    unsealed_caches: tuple = ()   # and of those that also do so from steps outside the build image
    left_out: tuple = ()        # entries that only another kind of release has

    def wanted(self, target):
        """The steps of a target and everything they need, dependencies first."""
        return self.ordered(self._names(target))

    def ordered(self, names):
        """These steps and everything they need, dependencies first."""
        order, state = [], {}

        def visit(name):
            stack = [(name, iter(self.steps[name].deps))]
            state[name] = 1
            while stack:
                at, deps = stack[-1]
                for d in deps:
                    if d not in state:
                        state[d] = 1
                        stack.append((d, iter(self.steps[d].deps)))
                        break
                else:
                    order.append(at)
                    stack.pop()

        for n in names:
            if n not in state:
                visit(n)
        return [self.steps[n] for n in order]

    def _names(self, target):
        if target in self.targets:
            asked = self.targets[target][1]
        elif target in self.entries or target in self.steps or target in self.absent:
            asked = [target]
        elif target.split("/")[0] in self.left_out:
            raise PipeError(f"{target}: the release that this commit is made for has no such step (`only` in its table)")
        else:
            known = [*self.targets, *self.entries, *self.absent, *self.steps]
            raise PipeError(f"no target, step or entry is called {target!r}.{_near(target, known)}\n"
                            f"targets: {', '.join(sorted(self.targets)) or 'none'}")
        names, seen, todo = [], set(), list(asked)
        while todo:
            n = todo.pop(0)
            if n in seen:
                continue
            seen.add(n)
            if n in self.absent:
                folder = self.absent[n]
                raise PipeError(f"{target} needs the folder {folder!r} ({self.inputs[folder]}): add --input {folder}=DIR")
            for s in self.entries.get(n, [n]):
                names.append(s)
                todo += self.steps[s].deps
        return names


def _near(name, known):
    near = difflib.get_close_matches(name, known, 3)
    return f" Did you mean {' or '.join(near)}?" if near else ""


# ---------------------------------------------------------------- the texts

def parse(texts):
    """{path: TOML text} -> Declared. Every fault of every file is in the one error."""
    d = Declared({}, {}, {}, {}, {})
    bad = []
    settings_seen = {}
    for path in sorted(texts, key=lambda p: (p != STEPS_FILE, p)):
        try:
            doc = tomllib.loads(texts[path])
        except tomllib.TOMLDecodeError as e:
            bad.append(f"{path}: not valid TOML: {e}")
            continue
        if doc.pop("schema", None) != STEPS_SCHEMA:
            bad.append(f"{path}: the file must begin with schema = {STEPS_SCHEMA} (this pipe knows no other)")
            continue
        main = path == STEPS_FILE
        for table, body in doc.items():
            if table in ("step", "check") and isinstance(body, dict):
                for name, entry in body.items():
                    _entry(d, bad, path, table, name, _like(bad, path, table, name, entry, body))
            elif table == "target" and isinstance(body, dict):
                for name, t in body.items():
                    _target(d, bad, path, name, t)
            elif table in ("input", "stage") and main and isinstance(body, dict):
                for name, t in body.items():
                    makes = isinstance(t, dict) and table == "stage" and {k: t[k] for k in ("steps", "files") if k in t}
                    if not PLAIN_NAME.fullmatch(name) or not isinstance(t, dict) or set(t) - set(makes or ()) != {"why"} or not _is(t["why"], TEXT):
                        bad.append(f"{path}: [{table}.{name}] needs a plain name and exactly one field, why" + (" (and steps, files, when steps make it)" if table == "stage" else ""))
                    elif makes and not (makes.get("steps") and all(_is(v, TEXTS) for v in makes.values())):
                        bad.append(f"{path}: [stage.{name}]: steps names the steps that make it, and files the paths that are known beforehand")
                    else:
                        (d.inputs if table == "input" else d.stages)[name] = t["why"]
                        if makes:
                            d.makers[name] = {"files": [], **makes}
            elif table == "unused" and main and isinstance(body, dict):
                for pattern, why in body.items():
                    if not _is(why, TEXT):
                        bad.append(f"{path}: [unused] {pattern!r} needs a reason")
                    d.unused[pattern] = why
            elif table == "settings" and main and isinstance(body, dict):
                settings_seen = body
            else:
                bad.append(f"{path}: unknown table or field {table!r}; known here: step, check, target" +
                           (", input, stage, unused, settings" if main else f" (input, stage, unused and settings live in {STEPS_FILE})"))
    if any("not valid TOML" in b or "must begin with schema" in b for b in bad):  # what the other files name may stand in it
        raise PipeError("the step files are wrong:\n  " + "\n  ".join(bad))
    for k, v in settings_seen.items():
        if k not in SETTINGS:
            bad.append(f"{STEPS_FILE}: [settings] has no {k!r}; known: {', '.join(SETTINGS)}")
        elif k == "unnamed_paths":
            if v not in SETTINGS[k]:
                bad.append(f"{STEPS_FILE}: [settings] unnamed_paths is {v!r}, must be 'fail' or 'off'")
            else:
                d.unnamed_paths = v
        elif not _is(v, TEXTS):
            bad.append(f"{STEPS_FILE}: [settings] {k} must be {TEXTS}")
        else:
            setattr(d, k, tuple(v))
    _rules(d, bad)
    if bad:
        raise PipeError("the step files are wrong:\n  " + "\n  ".join(bad))
    return d


def _is(v, what):
    if what == TEXT:
        return isinstance(v, str) and bool(v.strip())
    if what == TEXTS:
        return isinstance(v, list) and all(isinstance(x, str) and x.strip() for x in v)
    if what == NUMBER:
        return type(v) in (int, float) and v > 0
    return type(v) is bool


def _entry(d, bad, path, table, name, body):
    at = f"{path}: [{table}.{name}]"
    if not STEP_NAME.fullmatch(name) or "/" in name:
        bad.append(f"{at}: a name has letters, digits and _ . - @ + only")
        return
    if not isinstance(body, dict):
        bad.append(f"{at}: not a table")
        return
    if name in d.entries:
        bad.append(f"{at}: the name is taken by {d.entries[name][0]}")
        return
    e = dict(body)
    for k, v in body.items():
        if k not in FIELDS:
            bad.append(f"{at}: unknown field {k!r}.{_near(k, FIELDS)}")
            del e[k]
            continue
        if k in ("discover", "reads") and isinstance(v, str):
            e[k] = v = [v] if k == "discover" else v
        if k == "reads" and _is(v, TEXT):
            continue
        if not _is(v, FIELDS[k]):
            bad.append(f"{at}: {k} must be {FIELDS[k]}, is {v!r}")
            del e[k]
        elif k in CHOICES and v not in CHOICES[k]:
            bad.append(f"{at}: {k} is {v!r}, must be one of {', '.join(CHOICES[k])}")
            del e[k]
    if table == "check":
        e.setdefault("kind", "check")
    for k in ("run", "why", "kind"):
        if k not in e and k not in body:
            bad.append(f"{at}: {k} is missing")
    d.entries[name] = (path, e)


def _like(bad, path, table, name, entry, beside):
    """`like = "OTHER"`: the fields of another entry of the same table and file, but for those that this one names itself."""
    if not isinstance(entry, dict) or "like" not in entry:
        return entry
    other = beside.get(entry["like"]) if isinstance(entry["like"], str) else None
    if not isinstance(other, dict) or "like" in other:
        bad.append(f"{path}: [{table}.{name}]: like names {entry['like']!r}, " + ("which is like another one itself: name that" if other else
                   f"which is no [{table}.…] of this file.{_near(str(entry['like']), beside)}"))
        other = {}
    return {k: v for k, v in {**other, **entry}.items() if k != "like"}


def _target(d, bad, path, name, t):
    at = f"{path}: [target.{name}]"
    if not isinstance(t, dict) or set(t) != {"why", "steps"} or not _is(t["why"], TEXT) or not _is(t["steps"], TEXTS) or not t["steps"]:
        bad.append(f"{at}: needs exactly why (a text) and steps (a list of names)")
    elif name in d.targets:
        bad.append(f"{at}: the name is taken by {d.target_files[name]}")
    else:
        d.targets[name], d.target_files[name] = (t["why"], t["steps"]), path


def _inside(path):
    return bool(path) and not {"", ".."} & set(path.split("/"))


def _rules(d, bad):
    for name, (path, e) in d.entries.items():
        at, kind = f"{path}: [{name}]", e.get("kind")
        if name in d.targets:
            bad.append(f"{at}: a target has the same name")
        if name == "stage":
            bad.append(f"{at}: stage: in deps means a stage of the build, so no step can have that name")
        if e.get("net") and kind != "fetch":
            bad.append(f"{at}: net = true is only for kind = \"fetch\"; bring the file in with a fetch step and name that in deps")
        if kind == "fetch" and not re.fullmatch(r"[0-9a-f]{64}", e.get("sha256", "")):
            bad.append(f"{at}: a fetch step names the SHA-256 of what it brings (sha256 = 64 hex digits)")
        if "sha256" in e and kind != "fetch":
            bad.append(f"{at}: sha256 is only for kind = \"fetch\"")
        if "pc" in e.get("needs", []) and kind != "effect":
            bad.append(f"{at}: needs = [\"pc\"] is only for kind = \"effect\"")
        if kind == "effect" and "verify" not in e:
            bad.append(f"{at}: an effect needs verify, a command that reads the outside world back")
        if "verify" in e and kind != "effect":
            bad.append(f"{at}: verify is only for kind = \"effect\"")
        if e.get("stamp") and not any(pattern(p).fullmatch(name) for p in d.stamped):
            bad.append(f"{at}: stamp = true, but [settings] stamped does not name it: a step that sees the version is built again for every release")
        if any(not ENV_NAME.fullmatch(x) or x.startswith("PIPE_") for x in e.get("env", [])):
            bad.append(f"{at}: env lists plain names of environment values, none that begins with PIPE_")
        if any(not ENV_NAME.fullmatch(x) or x.startswith("PIPE_") or x in e.get("env", []) for x in e.get("private", [])):
            bad.append(f"{at}: private lists plain names of environment values, none that begins with PIPE_ or is in env too")
        if e.get("private") and kind in REUSED:
            bad.append(f"{at}: private is only for kinds that always run: what a {kind} step depends on must be in its key (env)")
        if any(not PLAIN_NAME.fullmatch(x) for x in e.get("cache", [])):
            bad.append(f"{at}: a cache has a plain name")
        if ("fix" in e) != ("fixes" in e) or ("fix" in e and kind != "check"):
            bad.append(f"{at}: fix (the command that makes the files) and fixes (which files) go together, on a check")
        if "only" in e and (not e["only"] or set(e["only"]) - set(release.CHANNELS)):
            bad.append(f"{at}: only lists the kinds of release that have this step, out of {', '.join(release.CHANNELS)}")
        for k in ("name", "reads", "split"):
            if k in e and "discover" not in e:
                bad.append(f"{at}: {k} goes with discover")
        if e.get("split") in SPLITS:
            if type(e.get("shards")) is not int or e["shards"] < 2:
                bad.append(f"{at}: split = \"{e['split']}\" needs shards, a whole number above 1")
            if "{shard}" not in str(e.get("run")):
                bad.append(f"{at}: split = \"{e['split']}\" needs {{shard}} in run, or every shard runs everything")
            if kind != "check" or "out" in e:
                bad.append(f"{at}: split = \"{e['split']}\" is for checks without outputs: only tests can be added up")
        elif "shards" in e:
            bad.append(f"{at}: shards goes with split = {' or '.join(SPLITS)}")
        if "cores" in e and type(e["cores"]) is not int:
            bad.append(f"{at}: cores is a whole number")
        for k in ("run", "verify", "fix"):
            try:
                if k in e and not shlex.split(e[k]):
                    bad.append(f"{at}: {k} is empty")
            except ValueError as err:
                bad.append(f"{at}: {k}: {err}")
        for k in ("src", "discover", "out", "covers", "fixes") + (("reads",) if isinstance(e.get("reads"), list) else ()):
            for p in e.get(k, []):
                folder, _, rest = p.removeprefix("!").rpartition(":")
                if folder and (folder not in d.inputs or k in ("out", "covers", "fixes")):
                    bad.append(f"{at}: {k} names the input folder {folder!r}, which {STEPS_FILE} does not have")
                if not _inside(rest):
                    bad.append(f"{at}: {k}: {p!r} is not a path inside the folder")
        for word in re.findall(r"\{([^{}]*:[^{}]*)\}", e.get("why", "")):
            folder, _, rest = word.partition(":")
            if folder not in d.inputs or rest.count("*") != 1 or re.search(r"[?\[]", rest):
                bad.append(f"{at}: why: {{{word}}} must be an input folder of {STEPS_FILE}, a colon and a path with exactly one *")
        for x in e.get("deps", []):
            dep, colon, what = x.partition(":")
            if colon and dep == "stage":
                if what not in d.stages:
                    bad.append(f"{at}: deps names {x!r}, and {STEPS_FILE} has no such [stage.NAME].{_near(what, d.stages)}")
                continue
            if dep not in d.entries and dep.split("/")[0] not in d.entries:
                bad.append(f"{at}: deps names {dep!r}, which is no step.{_near(dep, d.entries)}")
            if colon and not _inside(what):
                bad.append(f"{at}: deps: {what!r} is not a path among the outputs of {dep}")
    flat = {}
    for name in d.targets:
        flat[name] = _flat(d, name, (name,), bad)
    for name, (why, _) in d.targets.items():
        d.targets[name] = why, flat[name]
        for x in flat[name]:
            if x not in d.entries and x.split("/")[0] not in d.entries:
                bad.append(f"{d.target_files[name]}: [target.{name}] names {x!r}, which is no step.{_near(x, [*d.entries, *d.targets])}")
    if d.makers and set(d.makers) != set(d.stages):
        bad.append(f"{STEPS_FILE}: [stage.{min(set(d.stages) - set(d.makers))}] names no steps, and other stages do: a folder is made by steps or by a build beside them")
    for stage, m in d.makers.items():
        for x in m["steps"]:
            if not any(p.split("/")[0] in d.inputs and "/" in p for p in d.entries.get(x, ("", {}))[1].get("out", [])):
                bad.append(f"{STEPS_FILE}: [stage.{stage}] names {x!r}, " + ("whose out puts nothing below an input folder's name (release/…)" if x in d.entries
                           else f"which is no step.{_near(x, d.entries)}"))
        for p in m["files"]:
            some = NAMES.sub("x", p)
            if some.split("/")[0] not in d.inputs or not _inside(some) or re.search(r"[*?\[{}]", some):
                bad.append(f"{STEPS_FILE}: [stage.{stage}] files: {p!r} is not the path of one file below an input folder's name; only {{version}}, {{plain}} and "
                           "{SUBMODULE.commit} are filled in")
            elif not any(pattern(o).fullmatch(some) for x in m["steps"] for o in d.entries.get(x, ("", {}))[1].get("out", []) if _is(o, TEXT)):
                bad.append(f"{STEPS_FILE}: [stage.{stage}] files: {p!r} is in the out of none of its steps")


def named(path, version, tree):
    """A name in the `files` of a stage, for this release of this commit."""
    def value(m):
        if m[1] in ("version", "plain"):
            return version if m[1] == "version" else version.partition("-beta.")[0]
        if tree.files.get(m[1], ("",))[0] != "pin":   # keys.PIN
            raise PipeError(f"{STEPS_FILE}: files of a stage: {path!r} names {m[1]}, and this commit has no submodule {m[1].removesuffix('.commit')}")
        return tree.files[m[1]][1][:12]
    return NAMES.sub(value, path)


def only_for(d, version):
    """Declared as the release `version` has it: without the entries whose `only` does not name its kind, as if nobody had written them."""
    kind = release.kind(version)
    gone = {n: x for n, x in d.entries.items() if kind not in x[1].get("only", (kind,))}
    if not gone:
        return d

    def left(names):
        return [x for x in names if x.partition(":")[0].split("/")[0] not in gone]
    entries = {n: (path, {**e, "deps": left(e["deps"])} if "deps" in e else e) for n, (path, e) in d.entries.items() if n not in gone}
    makers = {}
    for stage, m in d.makers.items():
        steps = left(m["steps"])
        made = [pattern(p) for x in steps for p in entries[x][1].get("out", [])]
        makers[stage] = {"steps": steps, "files": [f for f in m["files"] if any(p.fullmatch(NAMES.sub("x", f)) for p in made)]}
    empty = [f"[stage.{n}]" for n, m in makers.items() if not m["steps"]] + [f"[target.{n}]" for n, (_, x) in d.targets.items() if not left(x)]
    if empty:
        raise PipeError(f"{version} is a release of the kind {kind}, and {empty[0]} has no step for it: `only` takes them all out")
    return dataclasses.replace(d, entries=entries, makers=makers, targets={n: (why, left(x)) for n, (why, x) in d.targets.items()}, left_out=gone)


def _flat(d, name, above, bad):
    """The steps of a target, those of the targets that it names in their place."""
    out = []
    for x in d.targets[name][1]:
        if x in above:
            bad.append(f"{d.target_files[name]}: these targets name each other: {' -> '.join([*above, x])}")
        else:
            out += _flat(d, x, (*above, x), bad) if x in d.targets and x not in d.entries else [x]
    return list(dict.fromkeys(out))


def makes(d, target):
    """What the steps of this target make of the input folders: {stage: {"steps", "files"}}, or {} when somebody has to give the folders."""
    asked = set(d.targets[target][1]) if target in d.targets else set()
    makers = {x for m in d.makers.values() for x in m["steps"]}
    if not asked & makers:
        return {}
    if makers - asked:
        raise PipeError(f"the target {target} has {min(asked & makers)}, which makes a part of a folder that steps read, but not {min(makers - asked)}, which makes "
                        "another part: name all of them or none")
    return d.makers


# ---------------------------------------------------------------- the files

def pattern(text):
    """`*` and `?` stay inside a folder, `**` crosses folders, `[ab]` as in a shell."""
    out, parts = "", text.split("/")
    for i, part in enumerate(parts):
        last = i == len(parts) - 1
        if part == "**":
            out += ".+" if last else "(?:[^/]+/)*"
            continue
        j = 0
        while j < len(part):
            c, end = part[j], part.find("]", j + 2)
            if c == "*":
                out += "[^/]*"
            elif c == "?":
                out += "[^/]"
            elif c == "[" and end > 0:
                inner = part[j + 1:end].replace("\\", "\\\\").replace("[", "\\[")
                out += "[" + ("^" + inner[1:] if inner[0] == "!" else inner) + "]"
                j = end
            else:
                out += re.escape(c)
            j += 1
        out += "" if last else "/"
    return re.compile(out)


def quoted(text):
    """A found path, safe inside a pattern."""
    return re.sub(r"([*?\[])", r"[\1]", text)


class Files:
    """A sorted list of paths that answers patterns quickly: hundreds of steps ask about the same 17,000 files."""

    def __init__(self, paths):
        self.paths = sorted(paths)
        self.known = set(self.paths)
        self.cache = {}

    def match(self, p):
        if p not in self.cache:
            head = re.split(r"[*?\[]", p, maxsplit=1)[0]
            if head == p:
                found = (p,) if p in self.known else ()
            else:
                lo = bisect.bisect_left(self.paths, head)
                hi = bisect.bisect_left(self.paths, head + "\U0010ffff")
                rx = pattern(p)
                found = tuple(x for x in self.paths[lo:hi] if rx.fullmatch(x))
            self.cache[p] = found
        return self.cache[p]


def expand(d, tree, inputs, read=None):
    """Declared + the repository's files {path: mode} + {input folder: [paths]} -> Graph.

    read(path) gives a repository file's text; it is only asked for the files that `reads` names."""
    repo = Files(tree)
    given = {k: Files(v) for k, v in inputs.items()}
    check_inputs(d, inputs)
    bad, steps, entries, absent, named, asked = [], {}, {}, {}, set(), {}

    def files(patterns, at):
        """(repository files, {input folder: files}, problem with an input folder). The hundreds of steps of one entry mostly ask for the
        same: it is worked out, and sorted, once."""
        key = (at, *patterns)
        if key not in asked:
            in_repo, in_folder, problem = asked[key] = _files(patterns, at)
            named.update(in_repo)
        return asked[key]

    def _files(patterns, at):
        found, taken, problem = {"": set()}, {}, ""
        split = [(p.startswith("!"), *p.removeprefix("!").rpartition(":")[::2]) for p in patterns]
        for minus, folder, rest in split:
            if minus:
                taken.setdefault(folder, set()).update((given[folder] if folder else repo).match(rest))
        for minus, folder, rest in split:
            if minus:
                continue
            hits = (given[folder] if folder else repo).match(rest)
            left = set(hits) - taken.get(folder, set())
            if not left:  # what reads nothing proves nothing
                if folder:
                    problem = problem or f"the folder given as {folder!r} has no file {rest}" + (" that no ! pattern takes out again" if hits else "")
                else:
                    bad.append(f"{at}: " + (f"every file of {rest!r} is taken out again by a ! pattern" if hits else f"no file matches {rest!r}" + _submodule(rest)))
            found.setdefault(folder, set()).update(left)
        return tuple(sorted(found.pop(""))), {k: tuple(sorted(v)) for k, v in found.items()}, problem

    def _submodule(rest):
        """A pattern below a submodule finds nothing: the repository only holds the submodule's commit."""
        inside = next((p for p, mode in tree.items() if str(mode) == "160000" and rest.startswith(p + "/")), "")
        return f": {inside} is a submodule. Name {inside!r} itself, that brings all of it at its commit, or {inside + '.commit'!r}, that is only its commit" if inside else ""

    for name, (path, e) in d.entries.items():
        at = f"{path}: [{name}]"
        script = shlex.split(e["run"])[0]
        for s in {script, *(shlex.split(e[k])[0] for k in ("verify", "fix") if k in e)}:
            if s not in tree:
                bad.append(f"{at}: {s} is not in the repository")
            elif not str(tree[s]).endswith("755"):
                bad.append(f"{at}: {s} is not executable: chmod +x, and git update-index --chmod=+x")
            named.add(s)
        patterns = [*e.get("src", []), *(e["reads"] if isinstance(e.get("reads"), list) else [])]
        folders = {p.removeprefix("!").rpartition(":")[0] for p in patterns + e.get("discover", [])} - {""}
        gone = sorted(f for f in folders if f not in given)
        if gone:
            absent[name] = gone[0]
            for p in patterns:  # what it reads in the repository counts as named all the same
                if ":" not in p and "{" not in p and not p.startswith("!"):
                    named.update(repo.match(p))
            continue
        if "discover" in e:
            in_repo, in_folder, problem = files(e["discover"], at)
            hits = [("", p) for p in in_repo] + [(f, p) for f in sorted(in_folder) for p in in_folder[f]]
            if problem or not hits:  # a pattern without a file in the folder is a step of its own that says so
                hits.append(("", None))
                if not problem:
                    bad.append(f"{at}: discover finds no file")
        else:
            hits, problem = [("", None)], ""
        entries[name] = []
        for folder, hit in hits:
            step = _step(name, path, e, folder, hit, files, given, repo, read, bad, "" if hit else problem)
            if step.name in steps:
                bad.append(f"{at}: two files give the step {step.name}; set name = \"path\"")
            named.update(step.run[:1], step.verify[:1])
            for one in _shards(step, e):
                steps[one.name] = one
                entries[name].append(one.name)

    for path, e in d.left_out.values():   # their files count as named all the same
        named.update(shlex.split(e["run"])[:1], *(repo.match(p) for p in e.get("src", []) if ":" not in p and "{" not in p and not p.startswith("!")))
    for n, s in steps.items():
        deps = {}  # step -> the patterns of its outputs; an empty list stands for all of them
        for x in s.deps:
            dep, _, what = x.partition(":")
            if dep not in entries and dep not in steps and dep.split("/")[0] not in absent:
                bad.append(f"{s.where}: [{s.entry}]: deps names {dep!r}, which is no step.{_near(dep, steps)}")
                continue
            for y in entries.get(dep, [dep]):
                before = deps.get(y)
                deps[y] = [] if not what or before == [] else [*(before or []), what]
        steps[n] = dataclasses.replace(s, deps=tuple(deps), takes=tuple((k, tuple(v)) for k, v in deps.items() if v))
    for name, (_, asked) in d.targets.items():
        for x in asked:
            if x not in entries and x not in steps and x.split("/")[0] not in absent:
                bad.append(f"{d.target_files[name]}: [target.{name}] names {x!r}, which is no step.{_near(x, steps)}")
    cycle = _cycle(steps)
    if cycle:
        bad.append(f"these steps wait for each other: {' -> '.join(cycle)}")
    for p in d.unused:
        hits = repo.match(p)
        if not hits:
            bad.append(f"{STEPS_FILE}: [unused] {p!r} matches no file any more: remove the line")
        named.update(hits)
    if bad:
        raise PipeError("the step files are wrong:\n  " + "\n  ".join(dict.fromkeys(bad)))
    unnamed = [p for p in repo.paths if p not in named and p != STEPS_FILE and not CHECKS.fullmatch(p) and tree[p] != "pin"]
    return Graph(steps, entries, dict(d.targets), dict(d.inputs), unnamed, d.unnamed_paths, absent, dict(d.entries), d.shared_caches, d.unsealed_caches, tuple(d.left_out))


def _with(paths, more):
    """A sorted tuple of paths with a few more in it."""
    out = None
    for p in more:
        i = bisect.bisect_left(out or paths, p)
        if (out or paths)[i:i + 1] not in ((p,), [p]):
            out = out or list(paths)
            out.insert(i, p)
    return paths if out is None else tuple(out)


def _starred(word, given):
    """What the * of NAME:pattern stands for in the one file of that input folder that it finds; None if there is not exactly one."""
    folder, _, p = word.partition(":")
    hits = given[folder].match(p) if folder in given else ()
    before, _, after = p.partition("*")
    return hits[0][len(before):len(hits[0]) - len(after)] if len(hits) == 1 else None


def _step(name, path, e, folder, hit, files, given, repo, read, bad, problem):
    at = f"{path}: [{name}]"
    words, step_name = {}, name
    if hit is not None:
        stem = hit.rsplit("/", 1)[-1]
        stem = stem.rsplit(".", 1)[0] or stem
        part = re.sub(r"[^A-Za-z0-9_.@+/-]", "_", stem if e.get("name", "stem") == "stem" else hit)
        part = "/".join(x if re.match(r"[A-Za-z0-9_]", x) else "_" + x for x in part.split("/"))
        step_name = f"{name}/{part}"
        words = {"name": part, "path": hit, "dir": hit.rpartition("/")[0] or ".",
                 "shard": "{shard}" if e.get("split") in SPLITS else "all"}  # _shards puts the number in

    def fill(text, safe=lambda x: x, starred=False):
        def one(m):
            if starred and ":" in m[1]:
                return _starred(m[1], given) or m[0]
            if problem:  # no file, so no words for it: the step only carries the problem
                return m[0]
            if m[1] not in words:
                bad.append(f"{at}: {{{m[1]}}} is unknown; with discover there are {{name}} {{path}} {{dir}} {{shard}}")
                return m[0]
            return safe(words[m[1]])
        return re.sub(r"\{([^{}]*)\}", one, text)

    patterns, deps = [] if problem else [fill(p, quoted) for p in e.get("src", [])], list(e.get("deps", []))
    if hit is not None:
        if folder:
            patterns.insert(0, folder + ":" + quoted(hit))
        reads = e.get("reads", [])
        if isinstance(reads, str):
            beside = (words["dir"] + "/" if words["dir"] != "." else "") + reads
            reads, more = _beside(beside, read(beside), bad) if beside in repo.known and read else ([], [])
            deps += more
            if beside in repo.known:
                patterns.append(quoted(beside))
        patterns += [fill(p, quoted) for p in reads]
    src, inputs, lacks = files(patterns, at)
    own = {hit} if hit is not None and not folder else set()  # after the ! patterns: they may leave out the others of its kind
    run = tuple(fill(w) for w in shlex.split(e["run"]))
    verify = tuple(fill(w) for w in shlex.split(e.get("verify", "")))
    own.update(run[:1], verify[:1])
    kind = e["kind"]
    return Step(
        name=step_name, entry=name, where=path, kind=kind, run=run, why=fill(e["why"], starred=True), src=_with(src, own),
        inputs=tuple(sorted(inputs.items())), found=bool(folder),
        deps=tuple(fill(x, quoted) for x in deps if not x.startswith("stage:")), stages=tuple(x[6:] for x in deps if x.startswith("stage:")),
        out=tuple(e.get("out", ())), needs=tuple(e.get("needs", ())), env=tuple(sorted(e.get("env", ()))),
        private=tuple(sorted(e.get("private", ()))),
        cache=tuple(e.get("cache", ())), stamp=e.get("stamp", False), net=e.get("net", False), sha256=e.get("sha256", ""),
        verify=verify, cores=e.get("cores", 1), ram_gb=e.get("ram_gb", 2),
        limit_s=e.get("limit_s", 3600 if kind in REUSED else 600), est_s=e.get("est_s", 10), tier=e.get("tier", ""),
        cls=e.get("class", ""), owner=e.get("owner", ""), protects=e.get("protects", ""),
        fix=tuple(fill(w) for w in shlex.split(e.get("fix", ""))), fixes=tuple(fill(p, quoted) for p in e.get("fixes", ())),
        problem=problem or lacks)


def _shards(step, e):
    """The step itself, or with split its shards and then the step that adds them up under the step's own name."""
    if e.get("split") not in SPLITS or step.problem:
        return [step]
    shards = [dataclasses.replace(step, name=f"{step.name}@{i}of{e['shards']}", shard=f"{i}of{e['shards']}",
                                  run=tuple(w.replace("{shard}", f"{i}of{e['shards']}") for w in step.run)) for i in range(1, e["shards"] + 1)]
    return [*shards, dataclasses.replace(step, shard="sum", deps=tuple(s.name for s in shards), needs=(), est_s=0, cls="")]


def _beside(path, text, bad):
    """(reads, deps) of the file beside a hit."""
    try:
        doc = tomllib.loads(text)
    except tomllib.TOMLDecodeError as err:
        bad.append(f"{path}: not valid TOML: {err}")
        return [], []
    reads, deps = doc.get("reads", []), doc.get("deps", [])
    if doc.get("schema") != STEPS_SCHEMA or set(doc) - {"schema", "reads", "deps"} or not _is(reads, TEXTS) or not _is(deps, TEXTS):
        bad.append(f"{path}: must hold schema = {STEPS_SCHEMA}, reads = [patterns] and deps = [steps], nothing else")
        return [], []
    if any(x.startswith("stage:") for x in deps):
        bad.append(f"{path}: a stage of the build belongs into the deps of the step's own table")
        return [], []
    return reads, deps


def _cycle(steps):
    done, on = set(), []

    def visit(n):
        if n in done or n not in steps:
            return None
        if n in on:
            return on[on.index(n):] + [n]
        on.append(n)
        for x in steps[n].deps:
            found = visit(x)
            if found:
                return found
        on.pop()
        done.add(n)
        return None

    for n in steps:
        found = visit(n)
        if found:
            return found
    return None


def declared(tree):
    """The step files of a keys.Tree, before any file is looked for."""
    texts = {p: tree.read(p).decode("utf-8", "replace") for p in tree.files
             if p == STEPS_FILE or (CHECKS.fullmatch(p) and p not in NOT_ENTRIES)}
    if STEPS_FILE not in texts:
        raise PipeError(f"{tree.repo} has no {STEPS_FILE}: this is not a repository pipe knows")
    version = release.newest(tree.files) or tree.version()   # before the first data file VERSION says what is worked on: 0.2.0-dev, 1.0.0
    return only_for(parse(texts), version) if version else parse(texts)


def check_inputs(d, names):
    for k in names:
        if k not in d.inputs:
            raise PipeError(f"--input {k}: no such input folder.{_near(k, d.inputs)} Known: {', '.join(d.inputs) or 'none'}")


def load(tree, inputs, d=None):
    """tree: keys.Tree; inputs: {name: keys.Folder}"""
    return expand(d or declared(tree), {p: m for p, (m, _) in tree.files.items()}, {k: sorted({*f.files, *getattr(f, "expected", ())}) for k, f in inputs.items()},
                  lambda p: tree.read(p).decode("utf-8", "replace"))
