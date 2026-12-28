# SPDX-License-Identifier: MIT
"""Blocked hits, broken guards and parries reach a mod once each, and a combo follows on sooner only while a mod's rule says so.

The game's own record of a blocked hit (`block.done`, from lab-agent) is counted beside what the mod heard. A parry is made by the game of the player
who parries, and a bot has none, so the lab puts the game's ParryEvent into the server's step itself.
"""
import json
import os
import statistics

from lab import seen

MOD = "guard-combo-lab"
SIDE = [4, 0]                     # where the blows come from, and where the guard is held
BLOWS, CREATURE = 3, 3            # Kiln's blows at the guard, and a creature's
CREATURES = 4                     # so many creatures get their chance


# ---- steps ----

def _told(lab, who, line, within_s=60):
    """One command of the lab mod, and what it wrote."""
    got = lab.do("command", who.name, line=line, mod=MOD, within_s=within_s)
    return {k: v for k, v in got.items() if k.isupper()}


def _heard(lab, since):
    """What the mod heard since then, and what the game's own hits say."""
    lab.settle(6)
    text = lab.record.log(lab.record.start)[since[1]:]
    of = [e for e in lab.record.events[since[0]:] if e["event"] == "block.done"]
    lines = seen.records(text, MOD)
    return dict(blocks=[v for k, v in lines if k == "BLOCK"], parries=[v for k, v in lines if k == "PARRY"], game=of)


def guard(lab, who):
    """Everything a guard can do, with what the mod heard of each part."""
    out = {"bot": who.bot.entity}
    out["caps"] = _told(lab, who, "gcl caps").get("CAPS")
    x, y, z = who.bot.position()
    lab.ask("block", id=who.bot.id, on=True, at=[x + SIDE[0], y + 1, z + SIDE[1]])

    since = lab.mark_here()
    out["blows"] = [_told(lab, who, f"gcl blow 5 {SIDE[0]} {SIDE[1]}").get("BLOW") for _ in range(BLOWS)]
    out["front"] = _heard(lab, since)

    since = lab.mark_here()
    out["back_blow"] = _told(lab, who, f"gcl blow 5 {-SIDE[0]} {-SIDE[1]}").get("BLOW")
    out["back"] = _heard(lab, since)

    since = lab.mark_here()
    out["sent"] = _told(lab, who, "gcl parry 7").get("SENT")
    out["parry"] = _heard(lab, since)

    since = lab.mark_here()
    out["heavy_blow"] = _told(lab, who, f"gcl blow 900 {SIDE[0]} {SIDE[1]}").get("BLOW")
    out["heavy"] = _heard(lab, since)
    lab.settle(150)  # a broken guard staggers
    lab.ask("block", id=who.bot.id, on=False)
    return out


def creature(lab, who):
    """A creature strikes at the guard until three of its blows were blocked. An EMF mod's order sends it at the bot: left to itself, or
    sent by PreferTarget, it drops a bot as its target in the next step. One that does nothing makes room for another."""
    since, enemies = lab.mark_here(), []
    for _ in range(CREATURES):
        enemies.append(_told(lab, who, "gcl enemy")["ENEMY"]["entity"])
        lab.ask("block", seconds=45, id=who.bot.id, on=True, target=enemies[-1])
        lab.do("command", who.name, line=f"lab-orders.go {enemies[-1]} {who.bot.entity} 40")
        came = lab.came("block.done", where=f"bot == {who.bot.id}", within_s=12, since=since)
        if came:
            lab.came("block.done", where=f"bot == {who.bot.id}", count=CREATURE, within_s=20, since=since)
        lab.ask("block", id=who.bot.id, on=False)
        lab.do("command", who.name, line="lab-orders.cancel")
        _told(lab, who, "gcl away")
        if came:
            break
    return dict(enemies=enemies, bot=who.bot.entity, heard=_heard(lab, since))


def reload_mod(lab):
    """The mod is loaded again, as `reload` in Kiln's console does."""
    folder = lab.bench.folder / "kiln/control"
    folder.mkdir(parents=True, exist_ok=True)
    (folder / "guardcombo.new").write_text(f"reload {MOD}\n", encoding="utf-8")
    os.replace(folder / "guardcombo.new", folder / "guardcombo.cmd")
    answer = folder / "guardcombo.result.json"
    lab.until("Kiln did not answer the reload", answer.is_file, 60)
    lab.settle(90)
    return json.loads(answer.read_text(encoding="utf-8"))


def combos(lab, who, blows=9):
    """Blows one after the other: without a rule, with 0.5, and after the rule is cleared."""
    out = {}
    for name, rule in (("none", None), ("half", "0.5"), ("cleared", "clear")):
        if rule:
            out[name + "_rule"] = _told(lab, who, f"gcl rule {rule}").get("RULE")
            lab.settle(10)
        out[name] = _told(lab, who, f"gcl combo {name} {blows}", 90).get("COMBO")
        out[name + "_log"] = sum("combo hand-over active" in x for x in lab.record.log(lab.record.start).splitlines())
    return out


# ---- questions ----

def _part(got, name):
    return got.get(name) if isinstance(got, dict) else None


def blocks_once(record, got):
    """Whether each blocked blow came to the mod once, as the game has it, and a blow from behind did not."""
    j = seen.Facts()
    front, back = _part(got, "front"), _part(got, "back")
    if not front or not back or any(b is None for b in got["blows"]):
        j.fact(f"not seen: {got}", None)
        return j
    blocked = sum(b["blocked"] for b in got["blows"])
    if not blocked:
        j.fact(f"no blow was blocked: {got['blows']}", None)
        return j
    j.same("blocked blows, by the game", len(front["game"]), blocked)
    j.same("blocked blows the mod heard of", len(front["blocks"]), blocked)
    for b, g in zip(front["blocks"], front["game"]):
        j.same("who, by a player, broken", (b["blocker"], b["player"], b["broken"]), (got["bot"], True, False))
        j.same("stamina", b["stamina"], abs(g["stamina"]))
    j.same("a blow from behind", (len(back["blocks"]), len(back["game"])), (0, 0))
    j.same("steps told twice", len({b["step"] for b in front["blocks"]}), blocked)
    return j


def broken_once(record, got):
    """Whether the blow that broke the guard came once, marked as broken."""
    j = seen.Facts()
    heavy = _part(got, "heavy")
    if not heavy or not heavy["game"]:
        j.fact(f"no guard took the heavy blow: {_part(got, 'heavy_blow')}", None)
        return j
    j.same("blocked, by the game", len(heavy["game"]), 1)
    j.same("heard, broken", [b["broken"] for b in heavy["blocks"]], [True])
    return j


def parry_once(record, got):
    """Whether the parry came once, with who and how much, and no block with it."""
    j = seen.Facts()
    parry, sent = _part(got, "parry"), _part(got, "sent")
    if not parry or not sent:
        j.fact(f"not seen: {got}", None)
        return j
    j.same("heard", [(p["parrier"], p["attacker"], p["drain"], p["player"]) for p in parry["parries"]], [(sent["parrier"], sent["attacker"], sent["drain"], True)])
    j.same("blocks with it", len(parry["blocks"]), 0)
    return j


def creature_once(record, got):
    """Whether a creature's blocked blows came as often as the game counted them, each with the creature's name."""
    j = seen.Facts()
    heard = _part(got, "heard")
    if not heard or not heard["game"]:
        j.fact(f"the creature's blows were not blocked: {got}", None)
        return j
    j.same("heard", len(heard["blocks"]), len(heard["game"]))
    j.fact(f"by whom: {[b['attacker'] for b in heard['blocks']]} of {got['enemies']}", {b["attacker"] for b in heard["blocks"]} <= set(got["enemies"]))
    j.same("stamina", [b["stamina"] for b in heard["blocks"]], [abs(g["stamina"]) for g in heard["game"]])
    return j


def one_listener(record, *parts):
    """Whether all that one part heard came from one load of the mod: a listener that a reload left would have the old one's mark."""
    j = seen.Facts()
    for got in parts:
        caps = _part(got, "caps")
        loads = {e["load"] for name in ("front", "parry", "heavy") for kind in ("blocks", "parries") for e in (_part(got, name) or {}).get(kind, ())}
        j.same("loads of the mod that heard something", loads, {caps["load"]}) if caps and loads else j.fact("nothing was heard", None)
    j.fact("each part had a load of its own", len({_part(p, "caps")["load"] for p in parts}) == len(parts) if not j.blind else None)
    return j


def _pace(combo):
    """How far each blow of the row had played when the next one came: sequence -> median ms. The last of a row, before it starts anew, has none to follow."""
    by = {}
    for b in combo["blows"][1:]:
        by.setdefault((b["sequence"], b["next"]), []).append(b["ms"])
    return {k: statistics.median(v) for k, v in by.items()}


def _both(got, a, b):
    x, y = _pace(got[a]), _pace(got[b])
    return [(k[0], x[k], y[k]) for k in x if k in y]


def sooner(record, got):
    """Whether the blows follow on sooner with the rule than without one."""
    j = seen.Facts()
    if not all(_part(got, k) for k in ("none", "half")) or not (pairs := _both(got, "none", "half")):
        j.fact(f"no blows to compare: {got}", None)
        return j
    a, b = sum(p[1] for p in pairs), sum(p[2] for p in pairs)
    j.fact(f"ms from blow to blow without and with 0.5: {pairs}", b < a * 0.93)
    return j


def as_before(record, got):
    """Whether the pace after the rule is cleared is the one from before it."""
    j = seen.Facts()
    if not all(_part(got, k) for k in ("none", "cleared")) or not (pairs := _both(got, "none", "cleared")):
        j.fact(f"no blows to compare: {got}", None)
        return j
    a, b = sum(p[1] for p in pairs), sum(p[2] for p in pairs)
    j.fact(f"ms from blow to blow before the rule and after it: {pairs}", abs(b - a) <= a * 0.05)
    return j


def rule_told(record, got):
    """Whether the rule reads back as it was set, and Kiln's log says it is active only from the first rule on."""
    j = seen.Facts()
    if not all(_part(got, k) for k in ("half_rule", "cleared_rule")):
        j.fact(f"not seen: {got}", None)
        return j
    j.same("the default while the rule holds", got["half_rule"]["default"], 0.5)
    j.same("the default after it is cleared", got["cleared_rule"]["default"], 1)
    j.same("'combo hand-over active' before the rule", got["none_log"], 0)
    j.fact(f"'combo hand-over active' with the rule: {got['half_log']}", got["half_log"] >= 1)
    return j


def enough_blows(record, got):
    """Whether the bot struck as often as asked each time."""
    j = seen.Facts()
    for k in ("none", "half", "cleared"):
        c = _part(got, k)
        j.fact(f"{k}: {c and c['began']} blows", True if c and c["began"] >= 8 else None)
    return j
