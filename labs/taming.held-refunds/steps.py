# SPDX-License-Identifier: MIT
"""The probe hold-taming names its players by their characters: WHO { by, character } tells which bot has which."""
from lab import seen

PROBE, MEAT, DOG = "hold-taming", "Food_T1_raw_bad_meat_LeanMeat", "Animal_Wildlife_Dog_05_white_AG2"


def pay_one(lab, who):
    """The player gets two meals and pays one into the taming of a dog beside it: { given, left }."""
    who.bot.give(MEAT, 2)
    given = who.bot.count(MEAT)
    lab.spawn(DOG, lab.place({"near": who.name, "by": [1.5, 0, 0]}))
    lab.pause(2, "the dog comes to stand; no event tells it")
    lab.command(who, "hold begin")
    lab.wait(line=f"{PROBE}: BEGUN", within_s=30)
    lab.command(who, "hold feed")
    lab.wait(line=f"{PROBE}: FED", within_s=30)
    return {"given": given, "left": who.bot.count(MEAT)}


def _lines(record, kind, start):
    return [x for x in seen.of(seen.records(record.log(start), PROBE), kind) if isinstance(x, dict)]


def _names(record):
    """character -> which bot it is, from start 1."""
    return {x.get("character"): x.get("by", "").split()[-1] for x in _lines(record, "WHO", 1)}


def two_characters(record):
    """Whether Ada and Bea are two characters, and each the same one in every start."""
    j, names = seen.Facts(), _names(record)
    j.fact(f"the characters of start 1: {names}", True if sorted(names.values()) == ["Ada", "Bea"] and not any(str(k).startswith("00000000-") for k in names) else None)
    for x in _lines(record, "WHO", 2):
        j.fact(f"{x.get('by')} is {names.get(x.get('character'), 'somebody new')} in start 2", True if names.get(x.get("character")) == x.get("by", "").split()[-1] else None)
    return j


def held(record):
    """Whether both attempts failed because the owner left, with one meal paid and that one held."""
    j, names, got = seen.Facts(), _names(record), _lines(record, "FAILED_ATTEMPT", 1)
    j.same("whose attempts failed", sorted(names.get(x.get("character"), "somebody else") for x in got), ["Ada", "Bea"])
    for x in got:
        j.same("why, what was paid, what is held", [x.get("cause"), x.get("paid"), x.get("held")], ["OwnerLeft", [1], [True]])
    return j


def returned(record):
    """Whether start 2 gave back two refunds of one meal each, first Bea's, then Ada's, with Bea's mark between them."""
    j, names = seen.Facts(), _names(record)
    order = [(k, x) for k, x in seen.records(record.log(2), PROBE) if k in ("RETURNED", "MARK") and isinstance(x, dict)]
    if not order:
        j.fact("start 2 has no line about a refund and no mark", None)
        return j
    j.same("in this order", [k if k == "MARK" else names.get(x.get("character"), "somebody else") for k, x in order], ["Bea", "MARK", "Ada"])
    for k, x in order:
        if k == "RETURNED":
            j.same("what it gave", x.get("refunds"), [{"taken": 1, "committed": True, "uncertain": False}])
    return j
