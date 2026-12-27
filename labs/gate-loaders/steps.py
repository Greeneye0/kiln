# SPDX-License-Identifier: MIT
"""What the loaders' own logs and files say, and Kiln's count of what is in the game's data."""
import contextlib
from datetime import datetime
import re

from lab import judge, seen
from lab.expect import NotSeen
from lab.play import NotDone


def visited(lab):
    """The visits that the example mod you.welcome has counted in the world's folder, once it wrote the first one down."""
    home, visits = lab.bench.folder / "savegame/world0-mod-data/you.welcome", []

    def written():
        texts = [f.read_text(encoding="utf-8", errors="replace") for f in home.glob("visits*")] if home.is_dir() else []
        visits[:] = [int(n) for text in texts for n in re.findall(r"^\S+ = (\d+)\s*$", text, re.M)]
        return bool(visits)
    with contextlib.suppress(NotDone):  # a fact asks for it
        lab.until("no visit", written, 45)
    return visits


def counts(record, start):
    """How many items, recipes, quests with their steps and skill nodes Kiln found in the game's data."""
    log = record.log(start)
    told = seen.of(seen.records(log, "loaders-probe"), "COUNTS")
    if not told or not told[0]:
        raise NotSeen(f"start {start}: the probe counted nothing")
    out = dict(told[0])
    for name, pattern in dict(quests=r"(\d+) quests \(\d+ steps\)", steps=r"\d+ quests \((\d+) steps\)", nodes=r"skill tree built: (\d+) nodes").items():
        if not (got := re.search(pattern, log)):
            raise NotSeen(f"start {start}: kiln.log does not tell its {name}")
        out[name] = int(got[1])
    return out


def _pace(record, start):
    """The server's steps a second while its world ran, from its first event there to its last. None when it told of fewer than two."""
    told = [e for e in record.events if e["start"] == start and e.get("step") is not None]
    told = told[next((n for n, e in enumerate(told) if e["event"] == "world.running"), len(told)):]
    if len(told) < 2:
        return None
    seconds = (datetime.fromisoformat(told[-1]["utc"]) - datetime.fromisoformat(told[0]["utc"])).total_seconds()
    return round((told[-1]["step"] - told[0]["step"]) / max(seconds, 0.001), 1)


def wrote(record, start):
    """ShroudForge's mod wrote and read back. ShroudForge does not wait for the game's scene, it only tries. A server that is behind makes one step after
    the other, and did not let it in once in half a minute at 30 and at 41 steps a second, with two releases: no answer then."""
    if judge.said(record, "gate-shroudforge: written and read back", start):
        return True
    pace = _pace(record, start)
    if pace is not None and pace < judge.STEADY and judge.said(record, "guarded service snapshot is unavailable", start):
        raise NotSeen(f"the game never let ShroudForge in at {pace:g} steps a second, and below {judge.STEADY:g} that is no fault")
    return False


def errors_of_others(record):
    """Kiln's error lines without the one about the mod that fails on purpose."""
    return [x for n in record.starts() for x in seen.errors(record.log(n)) if "[gate-shroudforge-fault] on_update failed: " not in x]


def _enshwicks_log(record, start):
    try:
        return record.file(start, "enshwick.log").read_text(encoding="utf-8", errors="replace").splitlines()
    except OSError:
        raise NotSeen(f"start {start} left no log of Enshwick") from None


def enshwick_said(record, text, start):
    """How many lines of Enshwick's own log contain this text."""
    return sum(text in x for x in _enshwicks_log(record, start))


def enshwick_faults(record, start):
    """The lines of Enshwick's own log about a fault."""
    return [x for x in _enshwicks_log(record, start) if re.search(r"^\S+Z\s+error\b|\sfault 0x|panicked|FATAL", x)]


def halved(record, recipe, start, than):
    """A recipe takes half the time in one start of what it takes in the other, and at most as much of everything."""
    a, b = (seen.of(seen.records(record.log(n), "loaders-probe"), "RECIPES") for n in (start, than))
    if not (a and b and a[0].get(recipe) and b[0].get(recipe)):
        raise NotSeen(f"{recipe} was not read in both starts")
    a, b, j = a[0][recipe], b[0][recipe], seen.Facts()
    j.same(f"{recipe}: seconds", a["seconds"], b["seconds"] / 2)
    j.fact(f"{recipe}: needs {a['needs']} of {b['needs']}", a["needs"] <= b["needs"])
    return j
