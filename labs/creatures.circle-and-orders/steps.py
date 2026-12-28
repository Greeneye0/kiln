# SPDX-License-Identifier: MIT
"""Orders to creatures: a Young Dragon that circles, keeps to a player, perches and is let go, and a wolf that an EMF mod sends at a closed door."""
from lab import seen

MOD = "circle-orders-lab"
ORDER_S = 12


def _col(lab, who, line, within_s=60):
    got = lab.do("command", who.name, line=f"col {line}", mod=MOD, within_s=within_s)
    return {k: v for k, v in got.items() if k.isupper()}


def circles(lab, who):
    """The dragon in the air circles to the left and to the right, perches, and its order ends; one on the ground takes off."""
    out = dict(dragon=_col(lab, who, "dragon air").get("DRAGON"))
    out["left"] = _col(lab, who, "circle left 40", 90)
    out["right"] = _col(lab, who, "circle right 40", 90)
    out["perch"] = _col(lab, who, "perch", 120).get("PERCH")
    out["stop"] = _col(lab, who, "stop 25", 60).get("STOP")
    out["ground"] = _col(lab, who, "dragon ground").get("DRAGON")
    out["from_ground"] = _col(lab, who, "circle left 30", 90)
    return out


def keeps_to(lab, who, other):
    """The circle goes with the other player, and stays where they were once they are gone."""
    out = dict(order=_col(lab, who, f"around {other}").get("AROUND"))
    lab.do("drive", other, y=1, sprint=True)
    out["with"] = _col(lab, who, "follow 6").get("FOLLOW")
    lab.do("drive", other)
    lab.do("leave", other)
    lab.settle(30)
    out["gone"] = _col(lab, who, "follow 3").get("FOLLOW")
    _col(lab, who, "away")
    return out


def _order(lab, who, line):
    return lab.do("command", who.name, line=f"lab-orders.{line}")


def door(lab, who, cancel=False, player=False):
    """The wolf is sent at the door for 12 s. `cancel`: the order is taken back after 5 s. `player`: it is sent at the player, who stands farther off."""
    made = _col(lab, who, "door").get("DOOR")
    since = lab.mark_here()
    lab.do("command", who.name, line=f"col watch {ORDER_S + 13}{' me' if player else ''}")
    _order(lab, who, f"go {made['wolf']} {who.bot.entity if player else made['door']} {ORDER_S}")
    if cancel:
        lab.pause(5, "the order is to be taken back in its middle")
        _order(lab, who, "cancel")
    lab.probe(MOD, 60, since=since)
    text = lab.record.log(lab.record.start)[since[1]:]
    watch = [v for k, v in seen.records(text, MOD) if k == "WATCH"]
    told = [x.split("lab-orders: ", 1)[1] for x in text.splitlines() if "[emf:lab-orders] lab-orders: " in x]
    return dict(made=made, told=told, watch=watch[-1] if watch else None, ends=5 if cancel else ORDER_S)


# ---- questions ----

def _get(got, *names):
    for n in names:
        got = got.get(n) if isinstance(got, dict) else None
    return got


def circled(record, got):
    """Whether it went round the centre at the width and height of the order, one way with Left and the other with Right."""
    j = seen.Facts()
    turned = {}
    for way in ("left", "right"):
        c = _get(got, way, "CIRCLE")
        if not c or not c["samples"]:
            j.fact(f"{way}: it never circled: {_get(got, way)}", False if c else None)
            continue
        turned[way] = c["turned_degrees"]
        j.fact(f"{way}: ordered {_get(got, way, 'ORDER')}", _get(got, way, "ORDER", "ok"))
        j.fact(f"{way}: turned {c['turned_degrees']} degrees", abs(c["turned_degrees"]) >= 180)
        j.fact(f"{way}: metres from the centre {c['radius']}, meant 30", abs(c["radius"][1] - 30) <= 8)
        j.fact(f"{way}: metres up {c['height']}, meant 25", abs(c["height"][1] - 25) <= 8)
        j.fact(f"{way}: {c['last']}", bool(c["last"]["mine"] and c["last"]["now"] and c["last"]["held"]))
    if len(turned) == 2:
        j.fact(f"the two ways are not the same: {turned}", turned["left"] * turned["right"] < 0)
    return j


def perched(record, got):
    """Whether it came to the place that it was sent to and stayed there."""
    j = seen.Facts()
    p = _get(got, "perch")
    if not p:
        j.fact(f"not seen: {got}", None)
        return j
    j.fact(f"nearest {p['nearest']} m, at the end within {p['farthest_at_the_end']} m; {p['last']}", p["ok"] and p["nearest"] <= 3 and p["farthest_at_the_end"] <= 5)
    return j


def let_go(record, got):
    """Whether nothing of the order is left when it ended: the circle is the dragon's own again."""
    j = seen.Facts()
    s = _get(got, "stop")
    if not s or not s["own"] or not s["at_once"] or not s["after"]:
        j.fact(f"not seen: {got}", None)
        return j
    j.same("there was an order", s["had_one"], True)
    j.same("phase, mine, held", (s["after"]["phase"], s["after"]["mine"], s["after"]["held"]), ("None", False, False))
    # read before the game's own mind runs again: a fight sets a circle of its own at once
    j.same("radius, height, direction", [s["at_once"][k] for k in ("radius", "height", "direction")], [s["own"][k] for k in ("radius", "height", "direction")])
    return j


def took_off(record, got):
    """Whether a dragon that stood on the ground flew and circled."""
    j = seen.Facts()
    g, c = _get(got, "ground"), _get(got, "from_ground", "CIRCLE")
    if not g or not c:
        j.fact(f"not seen: {got}", None)
        return j
    j.fact(f"it stood on the ground: {g['now']}, {g['above']} m up", True if g["now"] and not g["now"]["flying"] else None)
    j.fact(f"circling after {c['began_after_s']} s; {c['last']}, {c['above']} m up", c["began_after_s"] is not None and bool(c["last"]["flying"]))
    return j


def followed(record, got):
    """Whether the centre stayed on the player, and where they were last when they had gone."""
    j = seen.Facts()
    w, g = _get(got, "with"), _get(got, "gone")
    if not w or not g:
        j.fact(f"not seen: {got}", None)
        return j
    j.fact(f"the player went {w['way']} m", True if w["way"] >= 5 else None)
    j.fact(f"the centre was at most {w['gap']} m from them; {w['last']}", w["gap"] <= 1.5 and not w["last"]["lost"])
    j.fact(f"when they are gone: {g['last']}", bool(g["last"]["lost"] and g["last"]["mine"]))
    gone, was = g["last"]["center"], w["last"]["center"]
    j.fact(f"the centre stays there: {was}, then {gone}", max(abs(p - q) for p, q in zip(gone, was)) <= 12)
    return j


def _at_door(got):
    w = _get(got, "watch")
    return [x[0] for x in w["swings"] if x[1]] if w else None


def attacks(record, got):
    """Whether the wolf went to the door and struck at it for as long as the order held."""
    j = seen.Facts()
    swings = _at_door(got)
    if swings is None:
        j.fact(f"not seen: {got}", None)
        return j
    w, end = got["watch"], got["ends"]
    during = [t for t in swings if t <= end + 1]
    j.fact(f"attacks on the door while the order held ({end} s): {during}", len(during) >= (3 if end >= 10 else 1))
    j.fact(f"metres from the door each second: {w['metres_each_second'][:end]}", min(w["metres_each_second"][:end]) <= 4)
    if end >= 10 and len(during) >= 2:
        j.fact(f"it did not leave off: the last one at {during[-1]} s", during[-1] >= end - 4)
    out = [(t, s) for t, s in w["changes"] if 3 < t < end and not s.startswith(("Combat", "ControlledByAttack"))]
    j.fact(f"out of the fight while the order held: {out[:6]}", len(out) <= 2)
    return j


def stays_at(record, got):
    """Whether the wolf went to the player, struck, and never let them go while the order held."""
    j = seen.Facts()
    swings = _at_door(got)
    if swings is None:
        j.fact(f"not seen: {got}", None)
        return j
    w, end = got["watch"], got["ends"]
    j.fact(f"attacks on the player: {swings}", len(swings) >= 1)
    j.fact(f"metres from the player each second: {w['metres_each_second']}", min(w["metres_each_second"]) <= 4)
    lost = [(t, s) for t, s in w["changes"] if 1 < t < end and not s.endswith("aim")]
    j.fact(f"steps without them as its target while the order held: {lost[:6]}", not lost)
    return j


def leaves_off(record, got):
    """Whether the wolf let the door be soon after the order ended."""
    j = seen.Facts()
    swings = _at_door(got)
    if swings is None:
        j.fact(f"not seen: {got}", None)
        return j
    late = [t for t in swings if t > got["ends"] + 4]
    j.fact(f"attacks on the door more than 4 s after the end: {late}; at last {got['watch']['last']!r}", not late and not got["watch"]["last"].endswith("aim"))
    return j


def set_up(record, *all_of):
    """Whether wolf and door were there, the door closed and the order taken."""
    j = seen.Facts()
    for got in all_of:
        m, told = _get(got, "made"), " ".join(_get(got, "told") or [])
        j.fact(f"{m}, {told[:200]}", True if m and 4 <= m["apart"] <= 9 and "taken" in told else None)
    return j
