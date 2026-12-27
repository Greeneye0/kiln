# SPDX-License-Identifier: MIT
"""`pipe check` and `pipe fix`: which checks a command means, what a change touches, and generated files put back into the working tree."""
import bisect
import dataclasses
import fnmatch
import os
import re
import subprocess

import graph as graphs
import keys
import seal
from formats import PipeError, write_atomic

# what a tier runs: a later one holds the earlier ones, `release` needs a finished folder and stands alone. `touched`: too long for every full
# check, so it runs when a change touches it
TIERS = {"edit": ("edit",), "merge": ("edit", "merge"), "full": ("edit", "merge", "full"), "touched": ("edit", "merge", "full", "touched"),
         "nightly": ("edit", "merge", "full", "touched", "nightly"), "release": ("release",)}


@dataclasses.dataclass
class Asked:
    target: str      # check:full, check:changed, check:api-record …
    why: str
    names: list      # entries or steps
    # only for check:changed
    because: dict = dataclasses.field(default_factory=dict)   # step -> what touches it
    aside: dict = dataclasses.field(default_factory=dict)     # entry -> what touches it, though it does not run now
    notes: list = dataclasses.field(default_factory=list)     # lines that say what was not checked, and why
    base: tuple = ()  # the commits it compared with


def entries(graph):
    """{entry: its table} of every check, also of those whose input folder was not given."""
    return {n: e for n, (_, e) in graph.tables.items() if e["kind"] == "check"}


def asked(graph, tree, ids, tier=None, base=None, inputs=None):
    """What `pipe check` was asked for. inputs: the folders outside the repository, as graph was loaded with them."""
    if ids:
        names = [n for x in ids for n in named(graph, x)]
        return Asked("check:" + "+".join(ids), "the checks named in the command", list(dict.fromkeys(names)))
    if tier:
        names = [n for n, e in entries(graph).items() if e.get("tier") in TIERS[tier]]
        if not names:
            raise PipeError(f"no check has the tier {' or '.join(TIERS[tier])}: a run of nothing would look like a pass")
        lacks = [n for n in names if n in graph.absent and entries(graph)[n]["tier"] == "nightly"]   # a tier that a release asks for is whole, or refused
        return Asked(f"check:{tier}", f"every check of the tier {tier}", [n for n in names if n not in lacks], notes=_not_part(graph, tier) + [
            f"NOT CHECKED, without --input {folder}=DIR: {_some([n for n in lacks if graph.absent[n] == folder])}" for folder in sorted({graph.absent[n] for n in lacks})])
    c = Change(graph, tree, inputs or {}, base)
    checks = entries(graph)
    run = {s: why for s, why in c.steps.items() if checks.get(graph.steps[s].entry, {}).get("tier") in TIERS["touched"]}
    rest = {}
    for s, why in c.steps.items():
        entry = graph.steps[s].entry
        if entry in checks and s not in run:
            rest.setdefault(entry, why)
    rest.update(c.absent)
    return Asked("check:changed", f"what the {c.count} files changed since {c.since} touch", list(run), run, rest, _notes(graph, c, run, rest), c.base)


def _not_part(graph, tier):
    """The tiers above the one that was asked for, so that its green is not read as covering them."""
    out = []
    for t in [t for t in TIERS if t not in TIERS[tier] and tier != "release"]:
        names = [n for n, e in entries(graph).items() if e.get("tier") == t]
        if names:
            count = sum(len(graph.entries.get(n, "?")) for n in names)
            out.append(f"not part of this: {count} checks of the tier {t}{' (pipe check runs those that a change touches)' if t == 'touched' else ''}: "
                       f"{_some(sorted(names, key=lambda n: -len(graph.entries.get(n, ()))), 4, False)}")
    return out


def _notes(graph, c, run, rest):
    """What a change touches and this run does not check. Nothing at all is said first: it must never read like a pass."""
    out = []
    if not run:
        why = f"no check of the full check is touched by the {c.count} files changed since {c.since}" if c.count else f"no file differs from {c.since}"
        out.append(f"NOTHING CHECKED: {why}. Compare with another commit (--base COMMIT), name a check, or run them all (--full)")
    groups = {}
    for entry in rest:
        tier = graph.tables[entry][1].get("tier")
        how = {"nightly": "only in the nightly tier", "release": "only on a finished release"}.get(tier, "without a tier")
        if entry in graph.absent and tier != "release":
            how = f"without --input {graph.absent[entry]}=DIR"
        there = graph.entries.get(entry, ())
        hit = [s for s in there if s in c.steps]   # three tests of four hundred: their names can go into the next command
        groups.setdefault(how, []).extend([entry] if len(hit) == len(there) else hit if len(hit) <= 3 else [f"{entry} ({len(hit)} of {len(there)})"])
    out += [f"touched too, but not run, {how}: {_some(names)}" for how, names in sorted(groups.items())]
    if c.gone:
        out.append(f"checks that are gone since {c.since}: {_some(c.gone)}")
    if c.unread:
        out.append(f"no check reads {len(c.unread)} of the changed files: {_some(c.unread)}")
    return out


def _some(names, most=12, sort=True):
    names = sorted(names) if sort else names
    return ", ".join(names[:most]) + (f" and {len(names) - most} more" if len(names) > most else "")


def again(graph, tree, target, base=None):
    """What another machine was asked for, from the target of its run, and for check:changed the commits that it compares with."""
    words = target.removeprefix("check:")
    if words == "changed":
        if not base:
            raise PipeError("check:changed depends on what one machine compares with: say it (--base COMMIT), name the checks, or a tier")
        return asked(graph, tree, [], base=base)
    return asked(graph, tree, [], words) if words in TIERS else asked(graph, tree, words.split("+"))


def named(graph, text):
    """An entry, a step, or a pattern of them: api-*"""
    checks = entries(graph)
    known = [*checks, *(s for n in checks for s in graph.entries.get(n, ()) if s != n)]
    hits = [text] if text in known else []
    if not hits and re.search(r"[*?\[]", text):
        hits = [n for n in checks if fnmatch.fnmatchcase(n, text)] or [n for n in known if fnmatch.fnmatchcase(n, text)]
    if not hits:
        raise PipeError(f"no check is called {text!r}.{graphs._near(text, known)} pipe check --plan lists them all")
    return hits


# ---------------------------------------------------------------- what a change touches

class Change:
    """What differs between a working tree, its uncommitted and new files too, and where its branch left the main line. Both graphs are
    worked out and compared step by step: so a file that went, a pattern that finds less and a check that is gone are seen like any other change."""

    def __init__(self, graph, tree, inputs, base=None):
        self.graph, self.tree = graph, tree
        ref, commits = _left(tree, base)
        self.base = tuple(commits)
        self.since = f"{commits[0][:9]} ({ref})" if ref else commits[0][:9]
        self.steps = {}    # step -> why, for every check and what checks depend on
        self.absent = {}   # entry -> why, for checks whose input folder was not given: they have no steps
        self.gone = set()  # checks that were there then
        paths, read = set(), set()
        for commit in commits:   # two when main was merged in crosswise: a file may differ from only one of them
            old = keys.Tree.at(tree.repo, commit, f"{tree.scratch}/then-{commit[:12]}")
            differ = {p for p in tree.files.keys() | old.files.keys()
                      if tree.files.get(p) != old.files.get(p) or tree.converted.get(p) != old.converted.get(p)}
            try:
                was = graphs.load(old, inputs) if differ else graph
            except PipeError:   # it had no step files yet, or ones that this pipe refuses: then all of it counts as new
                was = None
            read |= self._compare(was, differ)
            paths |= {p for p in differ if keys.PIN not in (tree.files.get(p, "?")[0], old.files.get(p, "?")[0])}
        self.count = len(paths)
        self.unread = sorted(p for p in paths - read if p != graphs.STEPS_FILE and not graphs.CHECKS.fullmatch(p))

    def _compare(self, was, paths):
        """Adds what these changed paths touch. -> those of them that a check, or what it depends on, reads"""
        graph, read, known = self.graph, set(), {}
        image = "pipeline/image/built.toml" in paths

        def among(src):
            """The changed paths in one src tuple, which is sorted: hundreds of steps have ten thousand files each, and few of them changed."""
            if len(paths) * 30 > len(src):
                return paths.intersection(src)
            return {p for p in paths if src[(i := bisect.bisect_left(src, p)):i + 1] == (p,)}

        def differs(now, then):
            """The first changed or missing file of a step's src now and then; "" if there is none."""
            key = id(now), id(then)
            if key not in known:
                hits = among(now)
                if then and now != then:
                    hits |= among(then) | (set(now) ^ set(then))
                read.update(hits)
                known[key] = next((h if h in self.tree.files else f"{h} is gone" for h in sorted(hits)), "")
            return known[key]

        changed = {n: "a new entry" if was is None or n not in was.tables else "its entry changed"
                   for n, (_, t) in graph.tables.items() if was is None or n not in was.tables or _norm(was.tables[n][1]) != _norm(t)}
        for s in graph.ordered(n for n, s in graph.steps.items() if s.kind == "check"):
            then = was.steps.get(s.name) if was else None
            hit = differs(s.src, then.src if then else ())
            why = changed.get(s.entry) or hit or ("it is new" if then is None else "") or \
                next((f"{d} is {'new' if d in s.deps else 'gone'}" for d in sorted({*then.deps} ^ {*s.deps})), "") or \
                ("the build image changed" if image and seal.sealed(s) else "") or \
                next((f"{d}: {self.steps[d]}" for d in s.deps if d in self.steps), "")
            if why:
                self.steps.setdefault(s.name, why)
        for name in graph.absent:
            table = graph.tables[name][1]
            if table["kind"] != "check":
                continue
            lists = [table[k] for k in ("discover", "src", "reads") if isinstance(table.get(k), list)]
            rules = [_loose(p) for p in [table["run"].split()[0], *(p for x in lists for p in x)] if ":" not in p and not p.startswith("!")]
            hits = {p for p in paths if any(r.fullmatch(p) for r in rules)}
            read |= hits
            if name in changed or hits:
                self.absent.setdefault(name, changed.get(name) or min(hits))
        if was:
            for s in was.steps.values():
                if s.kind == "check" and s.name not in graph.steps and s.entry not in graph.absent:
                    self.gone.add(s.name if s.entry in graph.tables else s.entry)
                    read |= paths.intersection(s.src)
        return read


def _left(tree, base):
    """(the name of the main line, the commits where this branch left it). base: another commit than the main line's, or several of them"""
    base = [base] if isinstance(base, str) else base
    for refs in [base] if base else [["origin/main"], ["main"]]:
        lost = [r for r in refs if not _git(tree, "rev-parse", "--verify", "-q", f"{r}^{{commit}}")]
        if not lost:
            commits = []
            for ref in refs:
                found = _git(tree, "merge-base", "--all", ref, "HEAD").split()
                if not found:
                    raise PipeError(f"{ref} and this branch have no commit in common (a clone without its history?): "
                                    f"name the commit to compare with: --base COMMIT")
                commits += [c for c in found if c not in commits]
            return "" if commits[0].startswith(refs[0]) else refs[0], commits
    raise PipeError((f"there is no commit {lost[0]!r}" if base else "there is neither origin/main nor main to compare with") +
                    ": name one with --base COMMIT, or run everything with --full")


def _git(tree, *args):
    r = subprocess.run(["git", "-C", tree.repo, *args], capture_output=True, text=True, env=tree.env)
    return r.stdout.strip() if r.returncode == 0 else ""


def _norm(table):
    return {k: [v] if k == "discover" and isinstance(v, str) else v for k, v in table.items()}


def _loose(text):
    """A src pattern whose {name}, {path} and {dir} stand for anything."""
    return re.compile(".*".join(graphs.pattern(x).pattern if x else "" for x in re.split(r"\{[^{}]*\}", text)))


# ---------------------------------------------------------------- pipe fix

def fixers(graph, ids):
    """For every named check with `fix`: a step that makes its generated files. It is a build step, so nothing of it runs in the
    working tree: put_back copies what it made."""
    out = {}
    can = sorted(n for n, e in entries(graph).items() if "fix" in e)
    for x in ids:
        for n in named(graph, x):
            for name in graph.entries.get(n, [n]):
                s = graph.steps.get(name)
                if s is None or not s.fix:
                    raise PipeError(f"{name} has no generated files that pipe could make: mend what it names by hand. "
                                    f"pipe fix can do: {', '.join(can) or 'nothing yet'}")
                out[f"{name}.fix"] = dataclasses.replace(
                    s, name=f"{name}.fix", kind="build", run=s.fix, src=tuple(sorted({*s.src, s.fix[0]})), out=s.fixes,
                    limit_s=max(s.limit_s, 600), why=f"the generated files of {name}")
    return out


def put_back(tree, store, step, outputs, keep, patch=None):
    """Copies the files a fixer made into the working tree, and removes generated ones it no longer makes. -> [(what, path, was it changed
    and not committed)]. All of it is looked at before the first file is written. A file with changes that nobody committed goes to the folder
    `keep` first. With `patch` the working tree stays as it is and a patch for `git apply` is written there."""
    rules = [graphs.pattern(p) for p in step.out]
    made = {o["path"]: o for o in outputs}
    stale = [p for p in tree.files if p not in made and any(r.fullmatch(p) for r in rules)]
    todo = []
    for path, o in made.items():
        if o["mode"] == "link":
            raise PipeError(f"{step.name} made a link, {path}: a generated file must be a file. Nothing was written")
        data = store.read(o["sha256"])
        if data is None:
            raise PipeError(f"{path} is gone from the store or damaged: start the same command again", "INFRA")
        if path not in tree.files or tree.read(path) != data:
            todo.append((path, o, data))
    write, own = [p for p, _, _ in todo], set()
    if tree.dirty and write + stale:
        own = {*tree.git("diff-tree", "-r", "--name-only", "--no-renames", "-z", tree.commit, tree.tree).split("\0")}.intersection(write + stale)
    if patch is None:
        _still(tree, write + stale)
        for path in sorted(own.intersection(tree.files)):
            os.makedirs(os.path.dirname(f"{keep}/{path}"), exist_ok=True)
            write_atomic(f"{keep}/{path}", tree.read(path))
        for path, o, data in todo:
            full = f"{tree.repo}/{path}"
            os.makedirs(os.path.dirname(full), exist_ok=True)
            write_atomic(full, data, 0o755 if tree.files.get(path, (o["mode"],))[0].endswith("755") else 0o644)
        for path in stale:
            os.unlink(f"{tree.repo}/{path}")
    else:
        tree.git("read-tree", tree.tree)
        for path, o, data in todo:
            blob = tree.git("hash-object", "-w", "--stdin", data=data).strip()
            mode = tree.files[path][0] if path in tree.files else "100" + o["mode"]
            tree.git("update-index", "--add", "--cacheinfo", f"{mode},{blob},{path}")
        for path in stale:
            tree.git("update-index", "--force-remove", "--", path)
        after = tree.git("write-tree").strip()
        write_atomic(patch, tree.git("diff-tree", "-p", "--binary", "--no-renames", tree.tree, after, raw=True))
    return [("new" if p not in tree.files else "changed", p, p in own) for p in write] + [("removed", p, p in own) for p in stale]


def _still(tree, paths):
    """Raises if one of these is no longer the file that pipe read when it started, or lies behind a link: nothing is written then."""
    top, there = os.path.realpath(tree.repo), []
    for path in paths:
        full = f"{tree.repo}/{path}"
        if os.path.islink(full) or os.path.isdir(full):
            raise PipeError(f"{full} is a link or a folder, not the generated file it should be: look at it, then remove it. Nothing was written")
        if os.path.realpath(os.path.dirname(full)) != os.path.normpath(f"{top}/{os.path.dirname(path)}"):
            raise PipeError(f"{os.path.dirname(full)} leads through a link to another folder: look at it, then remove the link. Nothing was written")
        if os.path.exists(full) != (path in tree.files):
            raise PipeError(f"{full} " + ("is gone since pipe started" if path in tree.files else "is there, but git ignores it or it is newer than this run")
                            + ": look at it, then start again. Nothing was written")
        if path in tree.files:
            there.append(path)
    now = tree.git("hash-object", "--stdin-paths", data="".join(f"{p}\n" for p in there).encode("utf-8", "surrogateescape")).split() if there else []
    for path, blob in zip(there, now, strict=True):
        if blob != tree.files[path][1]:
            raise PipeError(f"{tree.repo}/{path} was changed while pipe worked: start again, so that the change is seen. Nothing was written")
