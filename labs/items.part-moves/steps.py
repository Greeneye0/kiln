# SPDX-License-Identifier: MIT
"""What part-moves wrote down. A cell is [page, index, item, count, item entity]; { bot: [cell], chest: [cell] } is what both hold."""
from collections import Counter

from lab import seen

PROBE = "part-moves"
A, B, C, D, W, F, SWORD = ("Material_T1_Wood_Logs", "Material_T1_Twigs", "Material_T1_Charcoal", "Material_T1_Metal_Scraps",
                           "Material_T1_String", "Material_T1_Resin", "Weapon_T1_1H_Sword_01")
# name, item, status, moved, asked, the item's stacks after it: the bot's, the chest's. A stack holds 1000 at most
MOVES = [
    ("empty chest slot", A, "Done", 300, 300, [300], [300]),
    ("onto 100 in the chest", B, "Done", 300, 300, [300], [400]),
    ("within the backpack", C, "Done", 300, 300, [300, 300], []),
    ("does not fit, checked", D, "NoRoom", 0, 300, [600], [950]),
    ("does not fit, plain", D, "Done", 300, 300, [300], [250, 1000]),
    ("below 128", F, "Done", 40, 40, [60], [40]),
    ("the whole rest", F, "Done", 60, 60, [], [100]),
    ("within, below 128", W, "Done", 100, 100, [100, 550, 900], []),
    ("within, does not fit", W, "Partial", 100, 300, [100, 450, 1000], []),
    ("back to the player", B, "Done", 300, 300, [600], [100]),
    ("gear", SWORD, "Done", 1, 1, [], [1]),
]
GIVEN = {"bot": {A: [600], B: [600], C: [600], D: [600], W: [550, 1000], F: [100], SWORD: [1]}, "chest": {B: [100], D: [950]}}


def _lines(record, kind, start=1):
    return seen.of(seen.records(record.log(start), PROBE), kind)


def _both(x):
    """What both hold when the record has both, else None."""
    def good(cells):
        return isinstance(cells, list) and all(isinstance(c, list) and len(c) == 5 for c in cells)
    return x if isinstance(x, dict) and good(x.get("bot")) and good(x.get("chest")) else None


def _stacks(cells):
    """Item -> its stacks, smallest first."""
    out = {}
    for _, _, item, count, _ in cells:
        out.setdefault(item, []).append(count)
    return {k: sorted(x) for k, x in out.items()}


def _places(cells):
    """Every filled cell without the item entity's number, which is new after a restart."""
    return sorted(c[:4] for c in cells)


def _total(x):
    n = Counter()
    for c in x["bot"] + x["chest"]:
        n[c[2]] += c[3]
    return dict(n)


def _given(record):
    got = [_both(x) for x in _lines(record, "GIVEN")]
    return got[0] if len(got) == 1 else None


def given(record):
    """Whether the bot and the chest began with the planned stacks: the ground of all that follows, not what is judged."""
    j, got = seen.Facts(), _given(record)
    have = got and {k: _stacks(got[k]) for k in GIVEN}
    j.fact(f"they have {have}", True if have == GIVEN else None)
    return j


def moves(record):
    """Whether each of the eleven moves gave the right answer, moved exactly that, and changed nothing else."""
    j, now, steps = seen.Facts(), _given(record), [x if isinstance(x, dict) else {} for x in _lines(record, "STEP")]
    j.fact(f"{len(steps)} moves in the planned order", True if now and [s.get("name") for s in steps] == [m[0] for m in MOVES] else None)
    for s, want in zip(steps, MOVES):
        if now:
            now = _move(j, s, want, now)
    return j


def _move(j, s, want, had):
    name, item, status, moved, asked, bot, chest = want
    before, right, later = _both(s.get("before")), _both(s.get("right_after")), _both(s.get("later"))
    if before is None or right is None or later is None:  # a move that threw says something about Kiln only when it began as planned
        j.fact(f"{name}: {s.get('error') or 'its three reads'}", None)
        return later or had
    j.fact(f"{name}: it begins with what the last one left", all(_places(before[k]) == _places(had[k]) for k in ("bot", "chest")))
    fields = ("status", "done", "requested", "changes")
    j.same(f"{name}: status, moved, asked, in the ledger", [s[k] for k in fields] if all(k in s for k in fields) else seen.MISSING, [status, moved, asked, moved])
    j.same(f"{name}: the sum of every item right after it", _total(right), _total(before))
    for who, meant in (("bot", bot), ("chest", chest)):
        def others(x):
            return _places([c for c in x[who] if c[2] != item])
        j.same(f"{name}: the {who}'s stacks of it", _stacks(right[who]).get(item, []), meant)
        j.same(f"{name}: the {who}'s other cells", others(right), others(before))
        was, now = ({(c[0], c[1]) for c in x[who] if c[2] == item} for x in (before, right))
        j.fact(f"{name}: the {who}'s stacks keep their cells", len(was & now) == min(len(was), len(now)))
    j.same(f"{name}: half a second later", {k: sorted(later[k]) for k in ("bot", "chest")}, {k: sorted(right[k]) for k in ("bot", "chest")})
    if item == SWORD:
        is_, was = ([c[4] for k in ("bot", "chest") for c in x[k] if c[2] == SWORD] for x in (right, before))
        j.fact(f"{name}: the same item entity {was}, {is_}", len(was) == 1 and was[0] != 0 and was == is_)
    return later


def looks_the_same(record):
    """Whether every look after the save shows what the last move left, and the sums are those of the beginning."""
    j, looks = seen.Facts(), [_both(x) for x in _lines(record, "LOOK")]
    last = next((_both(x.get("later")) for x in reversed(_lines(record, "STEP")) if isinstance(x, dict)), None)
    if not looks or None in looks or last is None:
        j.fact(f"{len(looks)} looks and the last move", None)
        return j
    for n, look in enumerate(looks, 1):
        for who in ("bot", "chest"):
            j.same(f"look {n}: the {who}", _places(look[who]), _places(last[who]))
    begun = _given(record)
    j.same("every item's sum", _total(looks[-1]), _total(begun) if begun else None)
    return j


def chest_after_restart(record):
    """Whether the one look after the restart shows the chest as the last look before it did."""
    j, was, now = seen.Facts(), [_both(x) for x in _lines(record, "LOOK")], [_both(x) for x in _lines(record, "LOOK", 2)]
    if not was or was[-1] is None or len(now) != 1 or now[0] is None:
        j.fact(f"the looks before ({len(was)}) and after ({len(now)})", None)
        return j
    j.same("the chest", _places(now[0]["chest"]), _places(was[-1]["chest"]))
    return j


def item_errors(record):
    """How many of Kiln's error lines of the first start are about items."""
    return len([x for x in seen.errors(record.log(1)) if "item" in x.lower() or PROBE in x])
