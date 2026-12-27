# SPDX-License-Identifier: MIT
"""Blows at one part of a creature, and what the lab mods hit-shapes-probe and step-clock wrote about its parts and about the server's steps.

A bot turns to a place and presses the button, the rest is the game's own: the blow, the arrow, the spell, whom they reach. The creature is put so
that only the wanted part is in reach. Kiln tells the part's name and factor; the probe also knows by itself which part has that entity.
"""
import json
import os
import statistics
import struct

from lab import seen
from lab.play import NotDone

PROBE, CLOCK = "hit-shapes-probe", "step-clock"
FACTORS = {"head": 2.0, "body": 1.0, "tail": 0.25}
MANY = 30                              # parts of the creature `many`
CONTENT, PART, ACK = "kiln:content", 0, 1  # managed/services/Kiln.Content/ContentSync.cs
HEAD = struct.Struct("<HIQIIHHB")      # format, state, generation, length, fields, part, parts, codec
MOST_MS = 0.5                          # what 30 parts may add to a step
STATES = (("none", None, 0), ("plain", "plain", 1), ("parts", "many", 1), ("ten_plain", "plain", 10), ("ten_parts", "many", 10))


# ---- steps ----

def has_the_mod(lab, who):
    """This player's game says that it applied what the server defines, as one with the mod does. Until then the server keeps a mod's creatures from it."""
    came = {}

    def heard(game, msg, body):
        if msg != PART:
            return
        _, state, _, _, _, part, parts, _ = HEAD.unpack_from(body)
        came.setdefault(state, set()).add(part)
        if parts and len(came[state]) == parts:
            game.send(CONTENT, ACK, struct.pack("<IB", state, 0) + bytes(5))  # applied; no counts, no text

    lab.game_of(who, CONTENT, "1", heard)


def told(lab, who, line, mod=PROBE, within_s=60):
    """One command of a lab mod and what it wrote. One that could not be set up is not seen, and the others go on."""
    try:
        got = lab.do("command", who.name, line=line, mod=mod, within_s=within_s)  # each counts from here, not from the step's beginning
    except NotDone as exc:
        return dict(failed=str(exc))
    return {k: v for k, v in got.items() if k.isupper()}


def strike(lab, who, metres, parts=("head", "body", "tail"), blows=1, tries=3, alone=False):
    """Blows at each of these parts, one at a time: part -> what each came to. A blow that hit nothing, or was a critical one, is struck again, `tries`
    in all. `alone`: the other parts are off meanwhile. A swing and a fire bolt reach more than one part, and of one blow the game counts the strongest hit."""
    out = {}
    for part in parts:
        mine = out.setdefault(part, [])
        if alone:
            told(lab, who, f"hs only {part}")
        while len(mine) < tries and sum(any(not h["crit"] for h in b.get("hurt") or ()) for b in mine) < blows:
            aim = told(lab, who, f"hs aim {part} {metres}").get("AIM")
            if not aim:
                mine.append(dict(failed="the creature was not put there"))
                break
            since = lab.mark_here()
            blow = dict(aim=aim, begun=False)
            mine.append(blow)
            try:
                lab.ask("swing", id=who.bot.id, at=aim["at"], times=1)
            except NotDone as exc:
                blow["why"] = str(exc)
                continue
            lab.came("swing.done", where=f"bot == {who.bot.id}", within_s=25, since=since)
            done = [e for e in lab.record.events[since[0]:] if e["event"] == "swing.done" and e["bot"] == who.bot.id]
            blow["begun"] = any(e["started"] for e in done)
            blow["why"] = next((e["error"] for e in done if e.get("error")), "")
            lab.settle(60)  # a shot still flies, and the next blow is again the first of its row
            blow.update(told(lab, who, "hs hits").get("HITS") or {})
    if alone:
        told(lab, who, "hs only all")
    return out


def switch(lab, who, metres):
    """The tail is switched off and struck at, the head too. Then the tail is there again, and the others are off."""
    off = told(lab, who, "hs part tail off").get("PART")
    at_tail = strike(lab, who, metres, ("tail",), 3, 3)["tail"]
    at_head = strike(lab, who, metres, ("head",))["head"]
    for part in ("head", "body"):
        told(lab, who, f"hs part {part} off")
    on = told(lab, who, "hs part tail on").get("PART")
    again = strike(lab, who, metres, ("tail",))["tail"]
    told(lab, who, "hs only all")
    return dict(off=off, at_tail=at_tail, at_head=at_head, on=on, again=again)


def reload_mod(lab, who, metres):
    """The mod that made the creatures is loaded again, as `reload` in Kiln's console does, and the bot strikes at one that was there before."""
    keep = told(lab, who, "hs keep").get("KEEP")
    if not keep:
        return dict(failed="no creature to keep")
    folder = lab.bench.folder / "kiln/control"
    folder.mkdir(parents=True, exist_ok=True)
    (folder / "hitshapes.new").write_text(f"reload {PROBE}\n", encoding="utf-8")
    os.replace(folder / "hitshapes.new", folder / "hitshapes.cmd")
    answer = folder / "hitshapes.result.json"
    lab.until("Kiln did not answer the reload", answer.is_file, 60)
    lab.settle(90)
    back = told(lab, who, f"hs back {keep['kept']} {keep['aim']} {keep['gone']}").get("BACK")
    struck = strike(lab, who, metres, tries=4, alone=True) if back else None
    return dict(answer=json.loads(answer.read_text(encoding="utf-8")), keep=keep, back=back, struck=struck, end=told(lab, who, "hs end").get("END"))


def measure(lab, who, rounds=4, seconds=5):
    """The server's steps without a creature, with one and with ten, with parts and without, in turns, so that what else changes meanwhile falls on all."""
    out = {name: [] for name, _, _ in STATES}
    for n in range(rounds):
        for name, kind, count in STATES if n % 2 == 0 else reversed(STATES):
            put = told(lab, who, f"hs put {kind} {count}" if count else "hs away")
            if "failed" in put:
                out[name].append(dict(put))
                continue
            lab.settle(30)
            got = told(lab, who, f"clock {name} {seconds}", CLOCK)
            out[name].append(dict(got.get("CLOCK") or got, put=put.get("PUT")))
    told(lab, who, "hs away")
    return out


def measure_without(lab, who, rounds=4, seconds=5):
    """The server's steps in a start without the mod that has hit shapes."""
    return [told(lab, who, f"clock without {seconds}", CLOCK).get("CLOCK") for _ in range(rounds)]


# ---- questions ----

def _hits(blows):
    return [h for b in blows or () for h in b.get("hurt") or ()]


def right_part(record, struck):
    """Whether each hit named the part that was struck at, with the part's own factor, and Kiln's name is that of the entity that was hit."""
    j = seen.Facts()
    for part, factor in FACTORS.items():
        hits = _hits(struck.get(part) if isinstance(struck, dict) else None)
        if not hits:
            j.fact(f"{part}: no blow hit anything", None)
        for h in hits:
            j.fact(f"struck at the {part}: the event says {h['name']!r} x{h['factor']}, the entity is {h['part']!r}",
                   h["name"] == part == h["part"] and abs(h["factor"] - factor) < 0.001)
    return j


def by_the_factor(record, struck):
    """Whether head and tail took the body's damage times their factor. Critical hits are left out."""
    j = seen.Facts()
    least = {}
    for part in FACTORS:
        amounts = [h["amount"] for h in _hits(struck.get(part) if isinstance(struck, dict) else None) if h["name"] == part and not h["crit"]]
        least[part] = min(amounts) if amounts else None
    if not least["body"]:
        j.fact(f"no damage on the body to compare with: {least}", None)
        return j
    for part in ("head", "tail"):
        want = least["body"] * FACTORS[part]
        j.fact(f"{part}: {least[part]} damage, the body {least['body']}, so {want:g} is meant", None if least[part] is None else abs(least[part] - want) <= max(1.5, want * 0.05))
    return j


def once(record, struck):
    """Whether a blow that hit was told once, and took health as it was told."""
    j = seen.Facts()
    for part in FACTORS:
        for b in struck.get(part, ()) if isinstance(struck, dict) else ():
            if b.get("hurt"):
                j.same(f"{part}: hits of one blow", len(b["hurt"]), 1)
                j.same(f"{part}: damage told and taken", [(d["name"], d["amount"]) for d in b["damaged"]], [(h["name"], h["amount"]) for h in b["hurt"]])
    if not j.held and not j.wrong:
        j.fact("no blow hit", None)
    return j


def begun(record, struck):
    """Whether the bot really struck, or shot, at each part from where it should."""
    j = seen.Facts()
    for part in FACTORS:
        blows = struck.get(part) if isinstance(struck, dict) else None
        good = [b for b in blows or () if b.get("begun")]
        j.fact(f"{part}: {len(good)} blows of {len(blows or ())} began ({next((b['why'] for b in blows or () if b.get('why')), '')})", True if good else None)
    return j


def follows(record, got):
    """Whether the parts lie where the game itself has their joints. Things that the game holds on the same joints say where these are."""
    j = seen.Facts()
    f = got.get("FOLLOW") if isinstance(got, dict) else None
    if not f or f["steps"] < 100:
        j.fact(f"not seen: {got}", None)
        return j
    for x in f["joints"]:
        gap = min(g for g in (x["gap"], x["gap_part_earlier"], x["gap_part_later"]) if g is not None)
        j.fact(f"{x['joint']}: at most {gap} m from the joint ({x['gap']} m in the same step, {x['in_a_step']} m is the farthest it goes in a step)", gap <= 0.05)
    return j


def moved(record, got, about, way):
    """Whether the joints moved about the body, and the body through the world, or following them would mean nothing."""
    j = seen.Facts()
    f = got.get("FOLLOW") if isinstance(got, dict) else None
    if not f:
        j.fact(f"not seen: {got}", None)
        return j
    if about:
        most = max(x["about_the_body"] for x in f["joints"])
        j.fact(f"a joint went {most} m about the body", True if most >= about else None)
    if way:
        j.fact(f"the creature went {f['way']} m, {f['refused']} orders refused", True if f["way"] >= way else None)
    return j


def switched_off(record, got):
    """Whether the part that is off is not hit while the bot strikes at it, and both ways to read it say so."""
    j = seen.Facts()
    off = got.get("off") if isinstance(got, dict) else None
    if not off:
        j.fact(f"not seen: {got}", None)
        return j
    j.same("parts that were switched", off["matched"], 1)
    j.same("IsEnabled", off["is_enabled"], False)
    j.same("Get: which parts are on", {p["name"]: (p["enabled"], p["active"]) for p in off["parts"]}, {"head": (True, True), "body": (True, True), "tail": (False, False)})
    tried = [b for b in got["at_tail"] if b.get("begun") and "hurt" in b]
    j.fact(f"{len(tried)} blows at the tail began", True if len(tried) >= 2 else None)
    j.fact(f"hits at the tail: {[h['name'] for h in _hits(tried)]}", all(h["name"] != "tail" != h["part"] for h in _hits(tried)))
    # the creature moves between the aim and the blow: any part that is on will do, as long as it is the one the game says
    others = [(h["name"], h["part"]) for h in _hits(tried) + _hits(got["at_head"])]
    j.fact(f"parts that are on are hit meanwhile: {others}", None if not others else all(name == part and name in ("head", "body") for name, part in others))
    return j


def switched_on(record, got):
    """Whether the part is there again after it was switched on."""
    j = seen.Facts()
    on = got.get("on") if isinstance(got, dict) else None
    if not on:
        j.fact(f"not seen: {got}", None)
        return j
    j.same("IsEnabled", on["is_enabled"], True)
    j.same("Get: which parts are on", [p["name"] for p in on["parts"] if p["enabled"] and p["active"]], ["tail"])
    j.same("the first hit at the tail", [(h["name"], h["factor"]) for h in _hits(got["again"])][:1], [("tail", 0.25)])
    return j


def nothing_left(record, got):
    """Whether no part is left of four creatures, and there are as many things as before."""
    j = seen.Facts()
    x = got.get("LEAVE") if isinstance(got, dict) else None
    if not x:
        j.fact(f"not seen: {got}", None)
        return j
    before, during, after, end = x["before"], x["during"], x["after"], x["at_the_end"]
    j.fact(f"{x['parts']} parts, and {during['strikable'] - before['strikable']} more things that can be struck", True if x["parts"] == 4 * MANY <= during["strikable"] - before["strikable"] else None)
    j.same(f"parts left ({x['how']})", (x["parts_left"], x["told_left"]), (0, 0))
    j.fact(f"things that can be struck: {before['strikable']} before, {during['strikable']} with them, {after['strikable']} then, {end['strikable']} at the end",
           end["strikable"] <= before["strikable"] and after["strikable"] <= before["strikable"] + x["creatures"])
    j.fact(f"all things: {before['entities']} before, {during['entities']} with them, {end['entities']} at the end", end["entities"] - before["entities"] <= 8)  # loot lies about
    return j


def reloaded(record, got):
    """Whether the creatures that stay have their parts once after the mod was loaded again, and the other is gone with all of its own."""
    j = seen.Facts()
    keep, back, end = (got.get(x) if isinstance(got, dict) else None for x in ("keep", "back", "end"))
    if not keep or not back or not end:
        j.fact(f"not seen: {got}", None)
        return j
    if got["answer"].get("ok") is not True:
        j.fact(f"Kiln did not load the mod again: {got['answer']}", None)
        return j
    j.fact("the creatures that outlive their mod are there", back["kept"])
    j.fact("the other one is gone", back["gone"])
    j.same("its parts: told, in the world, active", (back["parts"], back["there"], back["active"]), (MANY, MANY, MANY - 1))
    before, kept, every, after = keep["before"], keep["with_kept"], keep["with_all"], back["with_kept"]
    # a creature that was struck dead leaves things of the game, and wild ones come and go: what counts is whose the things are
    more = {k: n - before["of"].get(k, 0) for k, n in end["of"].items() if n > before["of"].get(k, 0)}
    ours = {k: n for k, n in end["of"].items() if k.startswith(PROBE)}
    j.fact(f"things that can be struck: {before['strikable']} before, {kept['strikable']} with those that stay, {every['strikable']} with all, {after['strikable']} after the reload, "
           f"{end['strikable']} at the end; more than before: {more or 'none'}", every["strikable"] - kept["strikable"] >= MANY and after["strikable"] == kept["strikable"])
    j.fact(f"things of the mod at the end: {ours or 'none'}", not ours)
    j.fact(f"all things: {before['entities']} before, {end['entities']} at the end", end["entities"] - before["entities"] <= 8)
    return j


def _told(x):
    return [(h["name"], h["factor"]) for h in x["hurt"]]


def still_hit(record, got):
    """Whether a creature that was there before the mod was loaded again is hit as before: the right part, its factor, one hit for a blow."""
    j = seen.Facts()
    struck = got.get("struck") if isinstance(got, dict) else None
    if not struck:
        j.fact(f"not seen: {got}", None)
        return j
    for ask in (right_part, by_the_factor, once):
        x = ask(record, struck)
        j.held, j.wrong, j.blind = j.held + x.held, [*j.wrong, *x.wrong], [*j.blind, *x.blind]
    return j


CRITICAL = 1.5  # what a critical blow of the lab's players takes, against one that is none


def _lost(blast):
    """What a blast took, as if it had been no critical blow: whether it is one is the game's dice, for each blast anew."""
    return blast["lost"] / (CRITICAL if any(h["crit"] for h in blast["hurt"]) else 1)


def blast(record, got):
    """Whether a blast that reaches all parts is one hit, on the part that counts most, in every event about it; and only the parts that are on count."""
    j = seen.Facts()
    b = got.get("BLASTS") if isinstance(got, dict) else None
    if not b or not all(b[x]["exploded"] for x in ("plain", "all", "all_forced", "shell", "none_on", "claw_r")) or not b["plain"]["hurt"]:
        j.fact(f"not seen: {got}", None)
        return j
    base = _lost(b["plain"])
    j.same("a creature without parts", [(h["name"], h["factor"], h["part"]) for h in b["plain"]["hurt"]], [(None, 1.0, "(the creature)")])
    j.same("all parts: one hit", [(h["name"], h["factor"], h["part"]) for h in b["all"]["hurt"]], [("head", 2.0, "head")])
    j.same("all parts: the push", sorted({(h["name"], h["factor"]) for h in b["all"]["pushed"]}), [("head", 2.0)])
    j.same("all parts: the damage", [(d["name"], d["factor"]) for d in b["all"]["damaged"]], [("head", 2.0)])
    j.fact(f"all parts: {_lost(b['all'])} lost, a creature without parts {base} (critical blows taken out)", abs(_lost(b["all"]) - 2 * base) <= 2)
    j.same("a mod changes the damage", [(d["name"], d["amount"]) for d in b["all_forced"]["damaged"]], [("head", 123)])
    j.same("only the shell is on", _told(b["shell"]), [("shell", 0.25)])
    j.fact(f"only the shell is on: {_lost(b['shell'])} lost of {base}", abs(_lost(b["shell"]) - base / 4) <= 2)
    j.same("nothing is on", (b["none_on"]["hurt"], b["none_on"]["damaged"], b["none_on"]["lost"]), ([], [], 0))
    j.same("the one that began switched off", (b["off_at_first"], _told(b["claw_r"])), (["claw_r"], [("claw_r", 0.0)]))
    j.same("parts among a mod's own things and among the creatures near", (b["tracked"], b["near"], b["parts_of_plain"]), (0, 0, 0))
    return j


def factor_none(record, got):
    """Whether a part with the factor 0 takes nothing, and a mod that listens hears of the hit and can still make it count."""
    j = seen.Facts()
    b = got.get("BLASTS") if isinstance(got, dict) else None
    if not b or not (b["guard_unheard"]["exploded"] and b["guard_forced"]["exploded"]):
        j.fact(f"not seen: {got}", None)
        return j
    j.same("nobody listens: health lost", (b["guard_unheard"]["lost"], b["guard_unheard"]["damaged"]), (0, []))
    j.same("a mod listens", [(h["name"], h["factor"], h["amount"]) for h in b["guard_forced"]["hurt"]], [("guard", 0.0, 0)])
    j.same("it makes 17 of it", [(d["name"], d["amount"]) for d in b["guard_forced"]["damaged"]], [("guard", 17)])
    return j


def goes_with_the_creature(record, got):
    """Whether size, side and place of the creature are those of its parts too."""
    j = seen.Facts()
    b = got.get("BLASTS") if isinstance(got, dict) else None
    if not b or not (b["bigger"]["exploded"] and b["tamed"]["exploded"] and b["elsewhere"]["exploded"]) or b["higher"] is None:
        j.fact(f"not seen: {got}", None)
        return j
    j.fact(f"1.5 to 2.5: the head is {b['higher']} times as high, the part's own size {b['part_scale']}", abs(b["higher"] - 2.5 / 1.5) <= 0.1 and abs(b["part_scale"] - 2.5) < 0.05)
    j.same("switched off in the step of the change", b["claw_r_on"], False)
    j.same("the bigger head is hit", _told(b["bigger"]), [("head", 2.0)])
    j.same("a player's own side: hits by a player", (b["tamed"]["hurt"], b["tamed"]["lost"]), ([], 0))
    j.fact(f"put {b['went']} m away: the head is {b['head_off_after_the_way']} m from where it belongs", None if b["went"] < 10 else b["head_off_after_the_way"] <= 0.2)
    j.same("the head is hit there", _told(b["elsewhere"]), [("head", 2.0)])
    return j


def _typical(rounds, key):
    got = [r[key] for r in rounds or () if isinstance(r, dict) and r.get(key) is not None]
    return statistics.median(got) if got else None


def _step(rounds):
    """Milliseconds of a typical step: Kiln's own part before the mods' turn (from a constant that all rounds of one start share), and the rest."""
    lead, step = _typical(rounds, "lead"), _typical(rounds, "step")
    return None if lead is None or step is None else lead + step


def cheap(record, got):
    """What 30 parts add to a step of the server, for one creature and for each of ten."""
    j = seen.Facts()
    ms = {name: _step(got.get(name)) for name, _, _ in STATES} if isinstance(got, dict) else {}
    if not ms or None in ms.values():
        j.fact(f"not measured: {ms}", None)
        return j
    base = f"a step without a creature {_typical(got['none'], 'step'):.2f} ms, one creature adds {ms['plain'] - ms['none']:.2f} ms"
    for parts, plain, count in (("parts", "plain", 1), ("ten_parts", "ten_plain", 10)):
        more = (ms[parts] - ms[plain]) / count
        j.fact(f"{MANY} parts on each of {count}: {more:.3f} ms a step more for each creature ({base})", more <= MOST_MS)
    return j


def no_worse_without(record, got, without):
    """Whether a server that has the mod and no creature of it steps as fast as one that never had the mod. The two are different starts of the
    server on a machine with other work: where their rounds overlap, a difference says nothing."""
    j = seen.Facts()
    mine = got.get("none") if isinstance(got, dict) else None
    a, b = _typical(mine, "step"), _typical(without, "step")
    if a is None or b is None or a - b <= MOST_MS:
        good = None if a is None or b is None else True
    else:
        good = False if min(r["step"] for r in mine) > max(r["step"] for r in without) else None
    j.fact(f"a step without a creature: {a} ms with the mod, {b} ms without it", good)
    return j


def measured_well(record, got, without):
    """Whether each measurement had enough steps, three players close by and the creatures that it names."""
    j = seen.Facts()
    for name, rounds in [*(got.items() if isinstance(got, dict) else ()), ("without", without or [])]:
        ok = [r for r in rounds if isinstance(r, dict) and r.get("steps", 0) >= 60 and r["players"] == 3 and r["apart"] < 40]
        j.fact(f"{name}: the clock was counted on", True if len({r["breaks"] for r in ok}) == 1 else None)
        j.fact(f"{name}: {len(ok)} of {len(rounds)} measurements are good", True if len(ok) >= 3 else None)
    for name, kind, count in STATES if isinstance(got, dict) else ():
        for r in got[name] if count else ():
            put = r.get("put") or {}
            want = (count, count * (MANY - 1) if kind == "many" else 0)
            j.fact(f"{name}: {put}", True if (put.get("creatures"), put.get("parts")) == want else None)
    return j
