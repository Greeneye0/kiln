# SPDX-License-Identifier: MIT
"""Blows and arrows at one of the game's own creatures and at its weak spot, on this Kiln and on the last release, as the lab mod weak-spot wrote them down.

What `strike` keeps is { spot: [BLOW], body: [BLOW] }. BLOW is { aim, begun, why, hurt, damaged }.
"""
from lab import seen
from lab.play import NotDone

MOD = "weak-spot"
UPS = (0.3, 0.15, 0.45, 0, 0.6, -0.15)  # metres above the weak spot's own place: a shot has to reach it before it reaches the body


def _told(lab, who, line):
    try:
        return lab.do("command", who.name, line=line, mod=MOD, within_s=60)  # each counts from here, not from the step's beginning
    except NotDone as exc:
        return dict(failed=str(exc))


def level(lab, who, to):
    """The weapon in hand gets this level. One that is handed out has a rolled one, and then two servers would differ by the dice."""
    return _told(lab, who, f"ws level {to}")


def strike(lab, who, metres, parts=("spot", "body"), blows=2, tries=8):
    """Blows at the weak spot and at the body, one at a time. One that did not reach what it was aimed at is struck again, `tries` in all."""
    out = {}
    for part in parts:
        mine, ups, missed = out.setdefault(part, []), UPS if part == "spot" else (0,), 0
        while len(mine) < tries and len(_at(part, mine)) < blows:
            aim = _told(lab, who, f"ws aim {part} {metres} {ups[missed % len(ups)]}")
            if "AIM" not in aim:
                mine.append(dict(failed=aim.get("failed", "")))
                break
            since = lab.mark_here()
            blow = dict(aim=aim["AIM"], begun=False, why="")
            mine.append(blow)
            try:
                lab.ask("swing", id=who.bot.id, at=blow["aim"]["at"], times=1)
            except NotDone as exc:
                blow["why"] = str(exc)
                continue
            lab.came("swing.done", where=f"bot == {who.bot.id}", within_s=25, since=since)
            done = [e for e in lab.record.events[since[0]:] if e["event"] == "swing.done" and e["bot"] == who.bot.id]
            blow.update(begun=any(e["started"] for e in done), why=next((e["error"] for e in done if e.get("error")), ""))
            lab.settle(60)  # a shot still flies, and the next blow is again the first of its row
            blow.update(_told(lab, who, "ws hits").get("HITS") or {})
            missed += not _at(part, [blow])
    _told(lab, who, "ws away")
    return out


# ---- questions ----

def _at(part, blows):
    """The blows that reached what they were aimed at, by the game's own mark or by name, and were no critical ones: those are as hard each time."""
    return [b for b in blows or () if len(b.get("hurt") or ()) == 1 and (b["hurt"][0]["flag"] or b["hurt"][0]["is_spot"]) == (part == "spot") and not b["hurt"][0]["crit"]]


def _what(blow):
    h = blow["hurt"][0]
    return dict(weak_spot=h["flag"], damage=h["amount"], health=[(d["of"], d["is_spot"], d["amount"]) for d in blow["damaged"]])


def as_before(record, now, last, part):
    """Whether a hit there is the same on both Kilns: the game's own mark, the damage, and whose health it took. Until 0.2.0-dev.33.36 an event named
    the whole creature as the part that was struck, so the part is not compared: see names_it."""
    j = seen.Facts()
    a, b = (_at(part, x.get(part)) if isinstance(x, dict) else [] for x in (now, last))
    if not a or not b:
        j.fact(f"{part}: {len(a)} good hits on this Kiln, {len(b)} on the last release", None)
        return j
    want = _what(min(b, key=lambda x: x["hurt"][0]["amount"]))
    j.same(f"{part}: this Kiln, beside the last release", _what(min(a, key=lambda x: x["hurt"][0]["amount"])), want)
    return j


def no_shape(record, *struck):
    """Whether no hit on the game's own creature names a hit shape."""
    j = seen.Facts()
    hits = [h for s in struck if isinstance(s, dict) for blows in s.values() for b in blows for h in b.get("hurt") or ()]
    if not hits:
        j.fact("no hit", None)
    for h in hits:
        j.same(f"a hit on {h['part']}", h["shape"], None)
    return j


def names_it(record, struck):
    """Whether the event of a hit on the weak spot names the weak spot, and that of an arrow in the body the creature."""
    j = seen.Facts()
    for part in ("spot", "body"):
        hits = [b["hurt"][0] for b in _at(part, struck.get(part))] if isinstance(struck, dict) else []
        if not hits:
            j.fact(f"no good hit on the {part}", None)
        for h in hits:
            j.fact(f"{part}: the event names {h['part']}", h["is_spot"] == (part == "spot"))
    return j


def is_weak(record, struck):
    """Whether an arrow at the weak spot takes more than one in the body."""
    j = seen.Facts()
    spot, body = (_at(x, struck.get(x)) if isinstance(struck, dict) else [] for x in ("spot", "body"))
    if not spot or not body:
        j.fact(f"{len(spot)} good hits on the weak spot, {len(body)} on the body", None)
        return j
    a, b = _what(spot[0]), _what(body[0])
    j.fact(f"weak spot {a}, body {b}", True if a["damage"] > b["damage"] else None)
    return j


def same_weapon(record, now, last):
    """Whether both had the same weapon in hand, of the same level."""
    j = seen.Facts()
    a, b = ((x.get("LEVEL") or {}) if isinstance(x, dict) else {} for x in (now, last))
    j.fact(f"this Kiln {a}, the last release {b}", True if a.get("after") and (a["item"], a["after"]) == (b.get("item"), b.get("after")) else None)
    return j


def same_creature(record, now, last):
    """Whether both Kilns had the same creature there: as much health, and its weak spot too."""
    j = seen.Facts()
    a, b = ([(x["aim"]["name"], x["aim"]["health"], x["aim"]["spot_health"]) for blows in s.values() for x in blows if "aim" in x][:1] if isinstance(s, dict) else [] for s in (now, last))
    j.fact(f"this Kiln {a}, the last release {b}", True if a and a == b else None)
    return j
