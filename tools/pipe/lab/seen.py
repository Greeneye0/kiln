# SPDX-License-Identifier: MIT
"""Reading what a server left behind: its log, a probe's lines, its copies of a world. For the judge and for steps.py.

These functions come from the lab kit that judged the 1.0 scenarios. `log` is the whole text of one start's kiln.log.
"""
import hashlib
import json
from pathlib import Path
import re

from .expect import Unseen, same, show

COPIES, COPY_NAME = "kiln/backups/new-build", re.compile(r"\d{8}T\d{6}Z-missing-mods(-\d+)?")
MISSING = object()


def strict(text):
    """What a line of JSON says. NaN and Infinity are no JSON and no numbers: ValueError."""
    def no(word):
        raise ValueError(f"{word} is no number")
    return json.loads(text, parse_constant=no)


class Facts:
    """Several facts that one function of steps.py answers together. Each is held, wrong (seen, and not so) or blind (not seen).

    A function gives the Facts back, and the scenario's `expect = "my_function(probe)"` is true only when something was held and
    nothing was wrong or blind. Wrong beats blind: what was seen to be wrong stays wrong, whatever else was not seen.
    """

    def __init__(self):
        self.held, self.wrong, self.blind = 0, [], []

    def fact(self, what, ok):
        """ok: True held, False contradicted, None or MISSING not seen."""
        if ok is None or ok is MISSING or isinstance(ok, Unseen):
            self.blind.append(what)
        elif ok:
            self.held += 1
        else:
            self.wrong.append(what)
            return False
        return ok is True

    def same(self, what, got, want):
        """A value that was seen (None is a value; MISSING is not seen) against the one that is meant."""
        if got is MISSING:
            return self.fact(f"{what}: not seen", None)
        return self.fact(f"{what}: {show(got, 300)}, meant {show(want, 300)}", same(got, want))

    def value(self):
        """What `expect` gets: False, an Unseen, or True."""
        if self.wrong:
            return False
        if self.blind or not self.held:
            return Unseen(self.words())
        return True

    def words(self):
        def some(texts, most):
            return "; ".join(texts[:most]) + (f"; {len(texts) - most} more" if len(texts) > most else "")
        if self.wrong:
            return "not as meant: " + some(self.wrong, 6) + (f". Also not seen: {some(self.blind, 4)}" if self.blind else "")
        if self.blind or not self.held:
            return "not seen: " + (some(self.blind, 6) or "nothing at all")
        return f"{self.held} facts held"


def records(log, mod):
    """A mod's lines "[mod:MOD] TAG: KIND {json}" or "... KIND text": [(kind, value)], value None for a line that cannot be read."""
    out = []
    for m in re.finditer(rf"\[mod:{re.escape(mod)}\] (?:[\w.-]+: )?([A-Z][A-Z_]+)(?: (.*))?$", log, re.M):
        rest = (m[2] or "").strip()
        if rest.startswith(("{", "[")):
            try:
                rest = strict(rest)
            except ValueError:
                rest = None
        out.append((m[1], rest))
    return out


def of(found, kind):
    return [v for k, v in found if k == kind]


def one(j, found, kind, what=None):
    """The single record of this kind, else None and the fact says why."""
    got = of(found, kind)
    if len(got) == 1 and got[0] is not None:
        return got[0]
    j.fact(f"{what or kind}: {len(got)} line(s) where exactly one is meant", None)
    return None


def said(log, pattern):
    """Every match of `pattern` in the log's lines, as tuples of its groups (or the whole line when it has none)."""
    return [m.groups() or (m[0],) for m in re.finditer(pattern, log, re.M)]


def lines_of(log, letter):
    """The texts of Kiln's own error lines (E) or warnings (W), without the time."""
    return [x.split("] ", 1)[-1][:300] for x in log.splitlines() if x.startswith(f"[{letter} ")]


def errors(log):
    return lines_of(log, "E")


def loaded(log):
    """(world, revision) of the one world this start loaded, else None."""
    got = said(log, r"saves: world loaded: slot \S+ \([^)]*\), ([0-9a-f-]{36}), revision (\d+)")
    return (got[0][0], int(got[0][1])) if len(got) == 1 else None


def written(log):
    return [int(n) for (n,) in said(log, r"saves: world written: revision (\d+)")]


def sha(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        while part := f.read(1 << 20):
            h.update(part)
    return h.hexdigest()


def copies_in(lab):
    """Name -> folder of every finished copy of a world that missed something."""
    home = Path(lab) / COPIES
    return {p.name: p for p in sorted(home.iterdir()) if p.is_dir() and COPY_NAME.fullmatch(p.name)} if home.is_dir() else {}


def copy_state(copy):
    """Every file of a copy with its hash, so a later start can tell whether it is still the same."""
    return {p.relative_to(copy).as_posix(): sha(p) for p in sorted(Path(copy).rglob("*")) if p.is_file()}


def copy_faults(copy, world, save):
    """What is wrong with a copy by its own list, for the world with this id, whose world file must be `save` byte for byte."""
    copy = Path(copy)
    try:
        m = json.loads((copy / "backup.json").read_text(encoding="utf-8"))
        want = {f"{e['dir']}/{e['rel']}": (e["size"], e["sha256"]) for e in m["entries"]}
        about = [w["world"].replace("-", "").lower() for w in m["missingContent"]["worlds"]]
    except (OSError, ValueError, KeyError, TypeError) as exc:
        return [f"its backup.json cannot be used ({type(exc).__name__}: {exc})"]
    have = {p.relative_to(copy).as_posix(): p for p in copy.rglob("*") if p.is_file() and p != copy / "backup.json"}
    out = [f"{f} is missing" for f in sorted(set(want) - set(have))] + [f"{f} is not in its list" for f in sorted(set(have) - set(want))]
    out += [f"{f} is not what its list says" for f in sorted(set(want) & set(have)) if (have[f].stat().st_size, sha(have[f])) != want[f]]
    if m.get("format") != 1 or m.get("id") != copy.name or m.get("files") != len(want):
        out.append("its list's head is wrong")
    if about != [world.replace("-", "")]:
        out.append(f"it is about the worlds {about}")
    if "savegame/world0.ksd" not in want:
        out.append("it has no world file")
    elif not Path(save).is_file():
        out.append("there is no save to compare it with")
    elif want["savegame/world0.ksd"][1] != sha(save):
        out.append("its world file is not the save this start loaded")
    if not any(f.startswith("kiln-worlds/" + world) for f in want):
        out.append("it has none of Kiln's records of the world")
    return out
