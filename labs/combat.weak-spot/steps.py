# SPDX-License-Identifier: MIT
"""Blows and arrows at one of the game's own creatures and at its weak spot, on this Kiln and on the last release, as the lab mod weak-spot wrote them down.

What `strike` keeps is { spot: [BLOW], body: [BLOW] }. BLOW is { aim, begun, why, hurt, damaged }.
"""
from lab import seen
from lab.play import NotDone

MOD = "weak-spot"


def _told(lab, who, line):
    try:
        return lab.command(who, line, MOD, 60)
    except NotDone as exc:
        return dict(failed=str(exc))


def strike(lab, who, metres, parts=("spot", "body"), blows=2, tries=4):
    """Blows at the weak spot and at the body, one at a time. One that did not reach what it was aimed at is struck again, `tries` in all."""
    out = {}
    for part in parts:
        mine = out.setdefault(part, [])
        while len(mine) < tries and len(_at(part, mine)) < blows:
            aim = _told(lab, who, f"ws aim {part} {metres}")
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
    _told(lab, who, "ws away")
    return out


# ---- questions ----

def _at(part, blows):
    """The blows that reached what they were aimed at and were no critical ones: those are as hard each time."""
    return [b for b in blows or () if len(b.get("hurt") or ()) == 1 and b["hurt"][0]["is_spot"] == (part == "spot") and not b["hurt"][0]["crit"]]


def _what(blow):
    h = blow["hurt"][0]
    return dict(part=h["part"], weak_spot=h["flag"], damage=h["amount"], health=[(d["of"], d["is_spot"], d["amount"]) for d in blow["damaged"]])


def as_before(record, now, last, part):
    """Whether a hit there says and takes the same on both Kilns: the part's name, the game's own mark, the damage, and whose health it took."""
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


def is_weak(record, struck):
    """Whether the weak spot is one: a thing of its own that the game marks, and an arrow there takes more than on the body."""
    j = seen.Facts()
    spot, body = (_at(x, struck.get(x)) if isinstance(struck, dict) else [] for x in ("spot", "body"))
    if not spot or not body:
        j.fact(f"{len(spot)} good hits on the weak spot, {len(body)} on the body", None)
        return j
    a, b = _what(spot[0]), _what(body[0])
    j.fact(f"weak spot {a}, body {b}", True if "Weakspot" in a["part"] and a["part"] != b["part"] and a["damage"] > b["damage"] else None)
    return j


def same_creature(record, now, last):
    """Whether both Kilns had the same creature there: as much health, and its weak spot too."""
    j = seen.Facts()
    a, b = ([(x["aim"]["name"], x["aim"]["health"], x["aim"]["spot_health"]) for blows in s.values() for x in blows if "aim" in x][:1] if isinstance(s, dict) else [] for s in (now, last))
    j.fact(f"this Kiln {a}, the last release {b}", True if a and a == b else None)
    return j
