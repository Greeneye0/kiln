# SPDX-License-Identifier: MIT
"""What offer-lab saw. A line is WATCHED { label, steps, near: [state], far: [state], bot: [{ step, at }] }: only changes are in it."""
import math

from lab import seen

FEW = 15  # server steps until the game has noticed
MOMENTS = ("standing", "away", "back")


def _watched(record, label):
    got = [x for x in seen.of(seen.records(record.log(1), "offer-lab"), "WATCHED") if isinstance(x, dict) and x.get("label") == label]
    return got[0] if len(got) == 1 and all(got[0].get(k) for k in ("near", "far", "bot")) else None


def _metres(a, b):
    """The distance between two places as the game measures it: cut to whole metres first."""
    return math.dist([math.floor(x) for x in a], [math.floor(x) for x in b])


def prompt(record, label, on):
    """Whether the near thing's prompt went on (or off) within a few steps, and stayed so."""
    j, w = seen.Facts(), _watched(record, label)
    if not w:
        j.fact(f"no watch {label!r}", None)
        return j

    def so(s):
        # isOffered keeps its last value: the game looks at it only while a player is in range
        return s.get("inRange") is True and s.get("isOffered") is True if on else s.get("inRange") is False
    step = next((s["step"] for s in w["near"] if so(s)), None)
    j.fact(f"it is {'on' if on else 'off'} from step {step}, meant within {FEW}", step is not None and step <= FEW)
    j.fact(f"at the end it is {'still so' if so(w['near'][-1]) else 'not so any more'}", so(w["near"][-1]))
    return j


def far_is_dark(record):
    """Whether the far thing's prompt never came on, wherever the player stood out of its reach."""
    j = seen.Facts()
    for label in MOMENTS:
        w = _watched(record, label)
        if not w or not w["far"][-1].get("at"):
            j.fact(f"{label}: not seen", None)
            continue
        apart = min(_metres(p["at"], w["far"][-1]["at"]) for p in w["bot"])
        dark = all(s.get("inRange") is False for s in w["far"])
        j.fact(f"{label}: {'dark' if dark else 'lit'}, the player {apart:.1f} m away", dark if apart > 4.01 else None)
    return j


def ranges(record):
    """Whether the two things carry the range numbers for prompts of 4 m and 2 m."""
    j = seen.Facts()
    for label in MOMENTS:
        w = _watched(record, label)
        for name, want in (("near", 8), ("far", 6)):
            j.same(f"{label}, {name}", w[name][-1].get("range", seen.MISSING) if w else seen.MISSING, want)
    return j


def nothing_before(record):
    """Whether neither thing had a range or a prompt before the probe gave it one."""
    j, got = seen.Facts(), seen.of(seen.records(record.log(1), "offer-lab"), "PLACED")
    before = got[0]["before"] if len(got) == 1 and isinstance(got[0], dict) else {}
    j.fact(f"before: {before or 'not seen'}", True if before and all(
        before[n]["range"] is None and before[n]["isOffered"] is None and before[n]["inRange"] is False for n in ("near", "far")) else None)
    return j


def stood(record, label):
    """Whether the player was where this moment needs it: standing still 3 m away, more than 10 m away, or back within 4.5 m."""
    j, w = seen.Facts(), _watched(record, label)
    if not w or not w["near"][-1].get("at"):
        j.fact(f"{label}: positions not seen", None)
        return j
    away = [_metres(p["at"], w["near"][-1]["at"]) for p in w["bot"]]
    if label == "standing":  # 2 m or less would light the prompt in any case
        ok = all(abs(d - 3) < 0.01 for d in away) and len({tuple(map(math.floor, p["at"])) for p in w["bot"]}) == 1
    else:
        ok = away[-1] > 10 if label == "away" else away[-1] <= 4.5
    j.fact(f"{label}: {away[-1]:.1f} m away, in {len(w['bot'])} place(s)", True if ok else None)
    return j
