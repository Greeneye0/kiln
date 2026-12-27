# SPDX-License-Identifier: MIT
"""What names-probe's answers must be. A line is ASK { when, item, before, state, name, nameDe, desc, descDe }."""
from lab import seen

LANCE, LAMP, JAR, LOGS = "names-probe:lance", "names-pack:lamp", "Kiln_Lab_Names_Jar", "Material_T1_Wood_Logs"
MOMENTS = ("first", "world", "reloaded", "reloaded-later", "removed", "removed-later")
FIELDS = ("name", "nameDe", "desc", "descDe")
# name, German name, description, German description. The items add form has no translation, so its German is not asked for (None)
TEXTS = {LANCE: ("Probe Lance", "Probelanze", "A lance of the probe.", "Eine Lanze zur Probe."),
         LAMP: ("Pack Lamp", "Packlampe", "A lamp from a data pack.", "Eine Lampe aus einem Paket."),
         JAR: ("Pack Jar", None, "A jar from a data pack.", None)}
# a registry add takes part in the game's start only and keeps its texts through a reload; an items add takes the new ones
RENAMED = {**TEXTS, JAR: ("Renamed Jar", None, "A jar from a data pack.", None)}


def _asks(record, when, item):
    return [x for x in _lines(record) if x.get("when") == when and x.get("item") == item]


def _lines(record):
    return [x for x in seen.of(seen.records(record.log(1), "names-probe"), "ASK") if isinstance(x, dict)]


def texts(record, when):
    """Whether each added item answered once at this moment, with the texts it has then."""
    j = seen.Facts()
    for item, want in (TEXTS if when in ("first", "world") else RENAMED).items():
        got = _asks(record, when, item)
        if len(got) != 1:
            j.fact(f"{len(got)} asks of {item} where one is meant", None)
            continue
        for field, value in zip(FIELDS, want):
            if value is not None:
                j.same(f"{item}: {field}", got[0].get(field, seen.MISSING), value)
        if item == JAR and when.startswith("removed"):
            j.same(f"{item}: state", got[0].get("state", seen.MISSING), "orphaned")
    return j


def same_item(record):
    """Whether the game's own item answered the same at every moment."""
    j, got = seen.Facts(), [_asks(record, when, LOGS) for when in MOMENTS]
    if any(len(x) != 1 for x in got):
        j.fact(f"it was asked {[len(x) for x in got]} times, once each is meant", None)
        return j
    answers = {tuple(str(x[0].get(f)) for f in FIELDS) for x in got}
    j.fact(f"{len(answers)} different answers: {sorted(answers)[:2]}", len(answers) == 1)
    return j


def asked_early(record):
    """Whether the first ask of every added item came before the world ran."""
    j = seen.Facts()
    for item in TEXTS:
        got = _asks(record, "first", item)
        j.fact(f"{item} was asked before the world ran", True if len(got) == 1 and got[0].get("before") is True else None)
    return j
