# SPDX-License-Identifier: MIT
"""Quarantine: a check that is known to be red now and then without a fault of Kiln. It still runs and its red is still shown, but blocks nobody,
until a date that is at most 14 days away. From the day after, it counts again, and the check of the checks is red until somebody
mends the test. The rows are in pipeline/checks/quarantine.toml, which says what is in them. The 14 days are counted from the first row that
the file's history has for a step: a new date in it, or the row taken out and put in again, brings no more of them."""
import dataclasses
import datetime
import tomllib

import graph as graphs
from formats import STEPS_SCHEMA, PipeError

FILE = graphs.NOT_ENTRIES[1]
DAYS, MOST = 14, 10
NEEDED = {"step": str, "owner": str, "reason": str, "since": datetime.date, "until": datetime.date}


@dataclasses.dataclass(frozen=True)
class Row:
    step: str                # exactly one step, no pattern
    owner: str
    reason: str
    since: datetime.date
    until: datetime.date     # the last day
    test: str = ""           # as the step's report names it. Without one all of the step is meant
    first: datetime.date = None   # of(): since when it is in quarantine, if that is longer than this row says

    @property
    def what(self):
        return f"{self.step}  {self.test}".strip()

    def ended(self):
        return f"since {self.until}" + (f" (it was in quarantine from {self.first} on, and {DAYS} days is all there is, whatever the row says)" if self.first else "")


def today():
    return datetime.datetime.now(datetime.timezone.utc).date()


def parse(text):
    """The rows. A fault in the file is an error: it must not switch anything off by accident."""
    try:
        doc = tomllib.loads(text)
    except tomllib.TOMLDecodeError as e:
        raise PipeError(f"{FILE}: not valid TOML: {e}") from None
    if doc.get("schema") != STEPS_SCHEMA or set(doc) - {"schema", "quarantine"} or not isinstance(doc.get("quarantine", []), list):
        raise PipeError(f"{FILE}: must hold schema = {STEPS_SCHEMA} and [[quarantine]] rows, nothing else")
    rows, bad = [], []
    for n, r in enumerate(doc.get("quarantine", []), 1):
        at = f"row {n} ({r.get('step', 'no step')})"
        wrong = [k for k, t in NEEDED.items() if type(r.get(k)) is not t or not r[k]] + [k for k in r if k not in {*NEEDED, "test"}]
        if "test" in r and (not isinstance(r["test"], str) or not r["test"]):
            wrong.append("test")
        if wrong:
            bad.append(f"{at}: {', '.join(wrong)}: a row has step, owner, reason (texts), since, until (dates: 2026-12-31), and test if only one test of the step is meant")
            continue
        row = Row(**r)
        if len(row.reason.split()) < 3:
            bad.append(f"{at}: needs a reason that somebody else understands")
        if not 0 <= (row.until - row.since).days <= DAYS:
            bad.append(f"{at}: until is at most {DAYS} days after since, not {(row.until - row.since).days}")
        if any((x.step, x.test) == (row.step, row.test) for x in rows):
            bad.append(f"{at}: is there twice")
        rows.append(row)
    if len(rows) > MOST:
        bad.append(f"{len(rows)} rows, more than {MOST}: mend some of the tests first")
    if bad:
        raise PipeError(f"{FILE} is wrong:\n  " + "\n  ".join(bad))
    return rows


def of(tree, graph):
    """The rows of a repository (keys.Tree and its graph.Graph)."""
    rows, bad = parse(tree.read(FILE).decode("utf-8", "replace")) if FILE in tree.files else [], []
    for r in rows:
        entry = r.step.partition("/")[0]
        table = graph.tables.get(entry, ("", {}))[1]
        if table.get("kind") != "check" or r.step not in graph.steps and entry not in graph.absent:
            bad.append(f"{r.step!r} is no step of a check: remove the row, or name one step")
        elif table.get("tier") == "release":
            bad.append(f"{r.step}: a check of the finished release has no quarantine; an exception for one release is an [[accept]] line in its data file")
    if bad:
        raise PipeError(f"{FILE} is wrong:\n  " + "\n  ".join(bad))
    return whole_time(rows, before(tree)) if rows else rows


def before(tree):
    """The rows of all earlier versions of the file. A checkout without its history (GitHub's) has none."""
    out = []
    for commit in tree.git("log", "--full-history", "--max-count=500", "--format=%H", tree.commit, "--", FILE).split():
        try:
            out += parse(tree.git("show", f"{commit}:{FILE}"))
        except PipeError:
            continue   # it was not there then, or wrong, and a wrong one excuses nothing
    return out


def whole_time(rows, old):
    """The rows, each with the days that are left of its 14 since the first row for the same thing. A new quarantine begins only when the last one
    has been over for as long as one may take."""
    out = []
    for r in rows:
        same, first = [o for o in old if o.step == r.step and (o.test == r.test or not o.test or not r.test)], r.since
        while earlier := [o.since for o in same if o.since < first and (first - o.until).days <= DAYS]:
            first = min(earlier)
        out.append(r if first == r.since else dataclasses.replace(r, first=first, until=min(r.until, first + datetime.timedelta(DAYS))))
    return out


def over(rows, day=None):
    """What the check of the checks says about rows that do not hold today."""
    day = day or today()
    return [f"{r.what}: since is {r.since}, a day that is still to come" for r in rows if r.since > day] + \
        [f"{r.what}: its quarantine ended on {r.until} ({r.owner}: {r.reason}). It counts again: mend the test and remove the row, or decide anew"
         for r in rows if r.until < day]


def excuse(rows, day=None):
    """The engine's question about a red or unsure step (execute.Engine). Every test that was red needs its row, unless one means the whole step."""
    def ask(result, _findings):
        now = day or today()
        mine = {r.test: r for r in rows if r.step == result["step"] and r.since <= now <= r.until}
        if "" in mine:
            used = [mine[""]]
        else:
            # what the report names, in every try. A crash names no test, and a step that was ended has no exit that is its own
            red = {f["test"] for f in result["findings"] if f.get("test")}
            if not red or not red <= set(mine) or result["verdict"] == "FAIL" and not 0 < (result["exit"] or 0) < 128:
                return None
            used = [mine[t] for t in sorted(red)]
        return {"reason": f"in quarantine until {min(r.until for r in used)}: " + "; ".join(dict.fromkeys(r.reason for r in used)),
                "by": ", ".join(dict.fromkeys(r.owner for r in used))}
    return ask


def notes(rows, steps, day=None):
    """What a run of these steps says about them at its end, also when they were green."""
    now = day or today()
    return [f"in quarantine until {r.until}, so its red blocks nobody: {r.what} ({r.owner}: {r.reason})" if r.since <= now <= r.until else
            f"not in quarantine any more {r.ended()}, it counts: {r.what} ({r.owner}: {r.reason})" for r in rows if r.step in steps]
