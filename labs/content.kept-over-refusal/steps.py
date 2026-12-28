# SPDX-License-Identifier: MIT
"""A mod's perk and buff that a world refuses, and what a player still has of them; and copies of an attack over starts of the server."""
import json
import os

from lab import seen

MOD = "kept-content-lab"
PERK = "c10e3342-0000-4000-8000-000000000001"  # what Kiln calls a perk that code defined


def repair(lab):
    """The mistake is taken out of the mod's file and the mod is loaded again, as an author does while the server runs."""
    config = lab.bench.folder / "kiln/config" / f"{MOD}.json"
    config.write_text('{"broken": false}\n', encoding="utf-8")
    folder = lab.bench.folder / "kiln/control"
    folder.mkdir(parents=True, exist_ok=True)
    (folder / "keptcontent.new").write_text(f"reload {MOD}\n", encoding="utf-8")
    os.replace(folder / "keptcontent.new", folder / "keptcontent.cmd")
    answer = folder / "keptcontent.result.json"
    lab.until("Kiln did not answer the reload", answer.is_file, 60)
    lab.settle(120)
    return json.loads(answer.read_text(encoding="utf-8"))


def _look(got):
    return got.get("LOOK") if isinstance(got, dict) else None


def copies(record, *looks):
    """Whether the copy with an added event has one more than the attack it copies, the plain copy as many, in each start."""
    j = seen.Facts()
    for n, got in enumerate(looks, 1):
        x = _look(got)
        if not x or not x["base_events"]:
            j.fact(f"look {n}: not seen: {got}", None)
            continue
        base = x["base_events"]
        for which in ("without", "with"):
            j.fact(f"look {n}: the copy {which} the added event: {x[which]}", bool(x[which] and x[which]["state"] == "registered"))
        j.same(f"look {n}: events of the plain copy", x["without_events"], base)
        j.same(f"look {n}: events of the copy with one more", x["with_events"], base + 1)
        j.same(f"look {n}: more of the added kind", x["added"]["of_the_kind"], x["added"]["of_the_kind_in_the_base"] + 1)
        text = json.dumps(x["added"]["last"])
        j.fact(f"look {n}: the added event has its own values: {text[:300]}", "1.5" in text and "0.4" in text)
    return j


def refused(record, *looks):
    """Whether the world refused perk and buff and holds their places."""
    j = seen.Facts()
    for n, got in enumerate(looks, 1):
        x = _look(got)
        if not x:
            j.fact(f"look {n}: not seen: {got}", None)
            continue
        for what in ("perk", "buff"):
            j.fact(f"look {n}: {what}: {x[what]}", bool(x[what] and x[what]["placeholder"]))
    return j


def kept(record, *looks):
    """Whether the player has the buff, with less time each time, and the armour with a perk of its own."""
    j = seen.Facts()
    left = None
    for n, got in enumerate(looks, 1):
        x = _look(got)
        if not x:
            j.fact(f"look {n}: not seen: {got}", None)
            continue
        j.fact(f"look {n}: the buff is on the player ({x['buff_left']} s left, slot {x['buff_slot']})", x["buff_on"])
        j.fact(f"look {n}: the armour is there and has a perk of its own ({x['armour_perk']})", bool(x["armour"] and x["own_perk"]))
        if left is not None and x["buff_on"]:
            j.fact(f"look {n}: {x['buff_left']} s left, {left} s before", 0 < x["buff_left"] <= left)
        left = x["buff_left"] if x["buff_on"] else left
    return j


def works(record, *looks):
    """Whether perk and buff are the mod's own again, and the armour names the perk."""
    j = seen.Facts()
    for n, got in enumerate(looks, 1):
        x = _look(got)
        if not x:
            j.fact(f"look {n}: not seen: {got}", None)
            continue
        for what in ("perk", "buff"):
            j.fact(f"look {n}: {what}: {x[what]}", bool(x[what] and x[what]["state"] == "registered" and not x[what]["placeholder"]))
        j.fact(f"look {n}: the buff is saved again", x["buff_saved"])
        j.same(f"look {n}: the perk of the armour", x["armour_perk"], PERK)
    return j
