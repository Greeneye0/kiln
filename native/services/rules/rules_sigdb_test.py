#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Check rules signatures and failure cases against explicit, read-only game executable copies.

    python native/services/rules/rules_sigdb_test.py [--server <server.exe>] [--client <client.exe>]

Requires Capstone. No executable is launched or modified; failure cases change an in-memory image only. Each exe is
checked against its build record (sigdb/builds/<side>/<sha256>.json): a feature the record lists off must be off and is
not exercised; with no record, every rules feature must resolve.
"""
import argparse
import copy
import hashlib
import json
from pathlib import Path
import re
import sys

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "tools" / "sigport"))

from capstone import Cs, CS_ARCH_X86, CS_MODE_64  # noqa: E402
from defs import Tree  # noqa: E402
from peimg import Image  # noqa: E402
from sigdb_check import HOLE, Resolver, WIDTH, parse  # noqa: E402


def check(ok, message):
    if not ok:
        raise AssertionError(message)
    print("PASS " + message, flush=True)


def build_record(side, path):
    """The exe's build record (sigdb/builds/<side>/<sha256>.json), or None when sigdb has none. Its features and symbols
    are the offline resolve on that exe, kept as data: a feature it lists off is expected off here, a symbol it lists is
    expected at its address. With no record, every rules feature must resolve."""
    sha = hashlib.sha256(Path(path).read_bytes()).hexdigest()
    record = ROOT / "sigdb" / "builds" / side / (sha + ".json")
    return json.loads(record.read_text()) if record.is_file() else None


def needs(side, off, *features):
    """False (and says so) when the build record lists one of `features` off: a check of that feature has nothing to
    check on this build. run() has already asserted that the resolve turns it off too."""
    held = [f for f in features if f in off]
    if held:
        print(f"SKIP {side}: {', '.join(held)} off on this build, as its build record says", flush=True)
    return not held


def expected_missing(doc, off, symbols, name):
    """True (and says so) when `name` did not resolve and a feature the build record lists off reads it."""
    if symbols.get(name, {}).get("ok"):
        return False
    held = sorted(f for f in off if name in doc["features"].get(f, {}).get("symbols", []))
    if held:
        print(f"SKIP {name}: missing on this build, as its build record says ({', '.join(held)} off)", flush=True)
    return bool(held)


def scans(image, symbols, definition):
    """Every strategy of a definition, scanned the way sigdb_check.Resolver.resolve scans it: in its scope (a strategy
    whose scope did not resolve is skipped, as the resolver skips it), overlapping matches, at most two.
    -> [(spec, lo, hi, hits)]"""
    text_lo, text_hi = image.text_va, image.text_va + len(image.text)
    out = []
    for spec in definition["find"]:
        lo, hi = text_lo, text_hi
        if "scope" in spec:
            scope = symbols.get(spec["scope"]["symbol"], {})
            if not scope.get("ok") or not text_lo <= scope.get("rva", -1) < text_hi:
                continue
            lo = scope["rva"]
            hi = min(text_hi, lo + spec["scope"]["size"])
        out.append((spec, lo, hi, Resolver(image, {}).scan(parse(spec["pattern"])[0], lo, hi)))
    return out


def strategy(image, doc, symbols, name):
    """-> (spec, at, holes) of the strategy the resolver takes for `name`, checked against the resolve.
    A symbol: the first strategy with exactly one match, at the resolved address; every other strategy with one match
    names the same address (the agreement rule, Resolver.disagreeing). A probe (@name): every strategy has one match
    (the resolver's rule for probes); the first is returned."""
    check(symbols.get(name, {}).get("ok"), name + " resolves")
    once = [(spec, hits[0]) for spec, _, _, hits in scans(image, symbols, doc["symbols"][name]) if len(hits) == 1]
    if name.startswith("@"):
        check(len(once) == len(doc["symbols"][name]["find"]), name + ": every strategy has one match in its scope")
    else:
        rva = symbols[name]["rva"]
        check(bool(once) and once[0][1] + once[0][0].get("offset", 0) == rva,
              f"{name}: the strategy the resolver takes has one match in its scope, at {rva:#x}")
        check(all(at + spec.get("offset", 0) == rva for spec, at in once),
              name + ": every strategy with one match names the same address")
    spec, at = once[0]
    return spec, at, parse(spec["pattern"])[1]


def first_literal(pattern):
    """Offset of a pattern's first literal byte: changing a wildcard or a hole takes no match away."""
    n = 0
    for token in re.findall(r"\{[^}]+\}|\?\?|\?|[0-9A-Fa-f]{2}", pattern):
        hole = HOLE.fullmatch(token)
        if hole:
            n += WIDTH[hole.group(2)]
        elif token.startswith("?"):
            n += 1
        else:
            return n
    raise AssertionError("pattern has no literal byte: " + pattern)


def single(image, doc, symbols, name):
    """[(spec, lo, hi, at)] of the strategies of `name` a mutation must break: a symbol resolves from any strategy with
    one match, so all of them; a probe needs every strategy, so its first."""
    found = [(spec, lo, hi, hits[0]) for spec, lo, hi, hits in scans(image, symbols, doc["symbols"][name]) if len(hits) == 1]
    return found[:1] if name.startswith("@") else found


def missing(image, doc, symbols, name):
    """Edits that take the match away from each strategy of `name` that has one (single()), as a game update that
    changed that code would: the first literal byte of the match changes. A strategy with no match or two already gives
    the resolver nothing."""
    edits = []
    for spec, _, _, at in single(image, doc, symbols, name):
        at += first_literal(spec["pattern"])
        edits.append((at, b"\xcc" if image.img[at] == 0x90 else b"\x90"))
    check(bool(edits), name + " has a match to take away")
    return edits


def ambiguous(image, doc, symbols, name):
    """Edits that give each strategy of `name` with one match (single()) a second one in its scope: a copy of the
    matched bytes at the end of the scope (of .text for a strategy with no scope), copies back to back, none over a
    match or another copy."""
    found = [(spec, lo, hi, at, parse(spec["pattern"])[2]) for spec, lo, hi, at in single(image, doc, symbols, name)]
    edits, ends, taken = [], {}, [(at, at + size) for _, _, _, at, size in found]
    for _, lo, hi, at, size in found:
        copy_at = ends.get(hi, hi) - size
        ends[hi] = copy_at
        check(copy_at >= lo and all(copy_at + size <= a or b <= copy_at for a, b in taken),
              name + " mutation does not overlap its original pattern")
        taken.append((copy_at, copy_at + size))
        edits.append((copy_at, image.img[at:at + size]))
    check(bool(edits), name + " has a match to duplicate")
    return edits


def changed(image, edits):
    raw = bytearray(image.img)
    for offset, data in edits:
        raw[offset:offset + len(data)] = data
    out = copy.copy(image)
    out.img = bytes(raw)
    return out


def guard_document(doc):
    # Guard patterns have no dependencies on the other services. Keep failure checks focused and fast.
    return {
        "symbols": {k: v for k, v in doc["symbols"].items() if k.startswith(("rules/client.", "@rules/client."))},
        "constants": {k: v for k, v in doc["constants"].items() if k.startswith("rules/client.")},
        "features": {k: v for k, v in doc["features"].items() if k in ("rules.healthbar_guard", "rules.camera_check")},
    }


def check_boundaries(side, image, doc, symbols, off):
    decoder = Cs(CS_ARCH_X86, CS_MODE_64)
    names = ["rules/FlyGate", "rules/ZoneFlag", "rules/CursorFlagsStored", "rules/CursorFlagsOccupied", "rules/CursorReported",
             "rules/ShroudDrain", "rules/GlideGravity", "rules/GlideStamina", "rules/LocoStateWrite", "rules/FlightGravity",
             "rules/FlightPoseState", "rules/FlightPoseMode", "rules/FlightRangedGate"]
    if side == "client":
        names += ["rules/client.HealthbarRay", "rules/client.CameraInput"]
    for name in names:
        if expected_missing(doc, off, symbols, name):
            continue
        site = symbols[name]["rva"]
        _, start, _ = strategy(image, doc, symbols, name)
        found = next((i for i in decoder.disasm(image.img[start:site + 16], start) if i.address == site), None)
        check(found is not None, f"{side} {name}: mid hook is on an instruction boundary ({site:#x})")
        print(f"     {found.mnemonic} {found.op_str}")
        if name == "rules/ShroudDrain":
            check(found.mnemonic == "movzx" and found.op_str == "ecx, bl", f"{side} Shroud hook precedes the fog dispatch")
        if name == "rules/client.HealthbarRay":
            check(found.mnemonic == "call", "health-bar ray hook precedes the line-of-sight call")


def check_guard_failures(image, doc, symbols, constants):
    guards = guard_document(doc)
    for field, feature, unaffected in [
        ("rules/client.hb.player_z", "rules.healthbar_guard", "rules.camera_check"),
        ("rules/client.cam.pivot", "rules.camera_check", "rules.healthbar_guard"),
    ]:
        edits = []
        for definition in guards["symbols"].values():
            # every strategy that captures the field (one match: what the resolver captures from)
            for spec, _, _, hits in scans(image, symbols, definition):
                if len(hits) != 1:
                    continue
                for name, kind, offset in parse(spec["pattern"])[1]:
                    if name == field:
                        edits.append((hits[0] + offset, (constants[field]["value"] + 4).to_bytes(WIDTH[kind], "little")))
        check(bool(edits), field + " has captured layout fields to mutate")
        syms, consts, features = Resolver(changed(image, edits), guards).run()
        check(all(syms[n]["ok"] for n in guards["features"][feature]["symbols"]), field + " mismatch preserves pattern matches")
        check(not consts[field]["ok"] and not features[feature], field + " fingerprint mismatch disables only its guard")
        check(features[unaffected], unaffected + " still resolves after the other guard's layout changed")

    for name, feature, unaffected in [
        ("rules/client.HealthbarRay", "rules.healthbar_guard", "rules.camera_check"),
        ("@rules/client.LineOfSight.check", "rules.healthbar_guard", "rules.camera_check"),
        ("rules/client.CameraInput", "rules.camera_check", "rules.healthbar_guard"),
    ]:
        syms, _, features = Resolver(changed(image, missing(image, guards, symbols, name)), guards).run()
        check(not syms[name]["ok"] and not features[feature], name + " missing pattern disables its guard")
        check(features[unaffected], unaffected + " remains available with the other guard's pattern missing")


def check_glide_stick(side, image, doc, symbols, constants, baseline):
    # The boosted glider's pitch stick: PlayerInput.fromClient.movementStick. rules/InputStickRead (the player control
    # program, one strategy per build shape) pins its x and y loads literally; @rules/Loco.input (locomotion) and
    # @rules/Input.stick (the x load at that site) capture its offset, and the two captures must agree.
    check(constants["rules/input.stick"]["ok"] and constants["rules/input.stick"]["value"] == 0x2C0,
          side + " movement stick resolves to PlayerInput+0x2c0 from both captures")
    check(symbols["@rules/Input.stick"]["ok"], side + " the control program's stick capture resolves (any build shape)")
    _, at, holes = strategy(image, doc, symbols, "@rules/Input.stick")
    _, loco_at, loco_holes = strategy(image, doc, symbols, "@rules/Loco.input")
    for site, captures in [(at, holes), (loco_at, loco_holes)]:
        offset = next(offset for name, kind, offset in captures if name == "rules/input.stick" and kind == "d32")
        check(int.from_bytes(image.img[site + offset:site + offset + 4], "little") == 0x2C0,
              side + " each independent movement-stick capture is PlayerInput+0x2c0")

    # Do not trust a wildcarded second movss: reading another field into local +z would no longer prove stick.y
    # is forward. A changed forward field must disable this optional feature while preserving every other feature.
    decoder = Cs(CS_ARCH_X86, CS_MODE_64)
    site = symbols["rules/InputStickRead"]["rva"]
    loads = [i for i in decoder.disasm(image.img[site:site + 48], site) if i.mnemonic == "movss" and "ptr [" in i.op_str]
    check(len(loads) >= 2 and loads[0].address + loads[0].size - 4 == at + next(o for n, k, o in holes if n == "rules/input.stick"),
          side + " the stick capture is the control program's x load")
    forward = loads[1]
    forward_offset = forward.address + forward.size - 4
    check(int.from_bytes(image.img[forward_offset:forward_offset + 4], "little") == 0x2C4,
          side + " local forward input comes from movementStick.y at +0x2c4")
    # The Movement hold (kiln.players) hooks right after these two loads and pins them too, so that it never zeroes
    # registers that hold something else: a moved field takes the hold with the stick, and nothing further.
    check(symbols["playerHolds/Movement"]["rva"] == forward.address + forward.size,
          side + " the Movement hold hooks right after the forward-axis load")
    shared = {"rules.glide_stick", "players.action_hold_movement"}
    if baseline.get("rules.glide_turn"):
        shared.add("rules.glide_turn")

    def stick_and_hold_off(features):
        return not any(features[n] for n in shared) and all(features[n] == ok for n, ok in baseline.items() if n not in shared)

    _, _, features = Resolver(changed(image, [(forward_offset, (0x2C8).to_bytes(4, "little"))]), doc).run()
    check(stick_and_hold_off(features),
          side + " a changed forward-axis load disables only rules.glide_stick, players.action_hold_movement, and (where present) rules.glide_turn")
    edits = []
    for site_at, captures in [(at, holes), (loco_at, loco_holes)]:
        offset = next(offset for name, kind, offset in captures if name == "rules/input.stick")
        edits.append((site_at + offset, (0x2C8).to_bytes(4, "little")))
    _, consts, features = Resolver(changed(image, edits), doc).run()
    check(consts["rules/input.stick"]["ok"] and stick_and_hold_off(features),
          side + " agreeing base captures cannot drift away from the pinned forward-axis field")
    _, _, features = Resolver(changed(image, missing(image, doc, symbols, "rules/InputStickRead")), doc).run()
    check(not features["rules.glide_stick"] and not features.get("rules.glide_turn") and features["rules.glide"] and features["rules.glide_view"],
          side + " without the stick pattern rules.glide_stick and rules.glide_turn are off (the camera pitch stands)")
    hole = next((offset, kind) for name, kind, offset in loco_holes if name == "rules/input.stick")
    _, consts, features = Resolver(changed(image, [(loco_at + hole[0], (0x2C8).to_bytes(WIDTH[hole[1]], "little"))]), doc).run()
    check(not consts["rules/input.stick"]["ok"] and not features["rules.glide_stick"] and not features.get("rules.glide_turn") and
          features["rules.glide"] and features["rules.glide_view"],
          side + " a locomotion stick offset that disagrees with the control program's turns rules.glide_stick and rules.glide_turn off")


def check_glide_steer(side, image, doc, symbols, constants, baseline):
    # The glider's real pitch (actor_rotation's glider branch): a mid hook on the roll-rate load changes xmm6, this
    # step's bounded pitch change. The patterns' literal bytes pin the register roles; a changed one must turn the
    # optional rules.glide_steer off and leave every other feature as it was.
    feature = "rules.glide_steer"
    check(baseline.get(feature) is True, side + " " + feature + " resolves")
    decoder = Cs(CS_ARCH_X86, CS_MODE_64)
    site = symbols["rules/GlideSteer"]["rva"]
    _, at, _ = strategy(image, doc, symbols, "rules/GlideSteer")
    code = list(decoder.disasm(image.img[at:site + 16], at))
    hooked = next((i for i in code if i.address == site), None)
    check(hooked is not None and hooked.mnemonic == "movss" and hooked.op_str.startswith("xmm2, dword ptr [rdi + "),
          f"{side} glider pitch hook is on the roll-rate load, an instruction boundary ({site:#x})")
    text = [(i.mnemonic, i.op_str) for i in code if i.address < site]
    check(("subss", "xmm6, xmm14") in text and ("comiss", "xmm0, xmm2") in text and ("mulss", "xmm6, xmm2") in text,
          side + " before the hook xmm6 = target - pitch (xmm14), bounded by xmm2 (the game's max step)")
    # after the hook the program adds the step to the pitch it measured, with neither register written in between
    after = decoder.disasm(image.img[site:site + 0x200], site)
    use = None
    for i in after:
        if i.mnemonic == "addss" and i.op_str == "xmm6, xmm14":
            use = i
            break
        dst = i.op_str.split(",")[0]
        check(dst not in ("xmm6", "xmm14") or i.mnemonic in ("comiss", "ucomiss"),
              f"{side} nothing writes xmm6 or xmm14 between the hook and their use ({i.address:#x} {i.mnemonic} {i.op_str})")
    check(use is not None, side + " the rebuilt orientation takes pitch + xmm6 (addss xmm6, xmm14)")

    expected = {"rules/rot.actor_input": 0xD8, "rules/rot.player_input": 0x10, "rules/rot.move_z": 0x194,
                "rules/input.stick_mode": 0x2C8, "rules/rot.ctx": 0x1670}
    for name, value in expected.items():
        check(constants[name]["ok"] and constants[name]["value"] == value, f"{side} {name} = {value:#x}")
    # The glider's three rates move with GliderSettings between builds (the build record pins each one, run() compares
    # it); here only their order: yaw, pitch and roll, one float each.
    yaw, pitch, roll = (constants["rules/glider." + n + "_speed"] for n in ("yaw", "pitch", "roll"))
    check(yaw["ok"] and pitch["ok"] and roll["ok"] and pitch["value"] == yaw["value"] + 4 and roll["value"] == pitch["value"] + 4,
          f"{side} the glider's yaw, pitch and roll rates are three floats in a row (+{yaw['value']:#x})")
    check(constants["rules/input.stick_mode"]["value"] == constants["rules/input.stick"]["value"] + 8,
          side + " the stick's input mode follows movementStick (PlayerInput.fromClient)")
    check(symbols["rules/GlideSteerEntityId"]["ok"] and
          symbols["rules/GlideSteerEntityId"]["rva"] == symbols["rules/CurrentEntityId"]["rva"],
          side + " the rotation program passes its context slot to CurrentEntityId")

    # the turn factor builds on steering (its place is found inside GlideSteerInput's function, and it reads steering's
    # context slot), so what takes one of steering's places away takes it too
    def only_steer_off(edits, why, turn=True):
        _, _, features = Resolver(changed(image, edits), doc).run()
        gone = {feature, "rules.glide_turn"} if turn else {feature}
        check(not any(features[n] for n in gone) and all(features[n] == ok for n, ok in baseline.items() if n not in gone),
              side + " " + why + " turns only " + " and ".join(sorted(gone)) + " off")

    # a register byte of the site pattern: subss xmm6, xmm14 -> subss xmm6, xmm13
    sub = next(i for i in code if i.mnemonic == "subss" and i.op_str == "xmm6, xmm14")
    only_steer_off([(sub.address + len(sub.bytes) - 1, bytes([sub.bytes[-1] - 1]))], "a changed pitch register at the site")
    # a register byte of the mode-0 target: addss xmm8, xmm14 -> addss xmm8, xmm13
    target, tat, _ = strategy(image, doc, symbols, "rules/GlideSteerInput")
    tcode = list(decoder.disasm(image.img[tat:tat + parse(target["pattern"])[2]], tat))
    add = next(i for i in tcode if i.mnemonic == "addss" and i.op_str == "xmm8, xmm14")
    only_steer_off([(add.address + len(add.bytes) - 1, bytes([add.bytes[-1] - 1]))], "a changed pitch register in the target")
    # the pitch rate read by the target and the step disagree
    mov = next(i for i in code if i.mnemonic == "movss" and i.op_str.startswith(f"xmm2, dword ptr [rdi + {pitch['value']:#x}]"))
    only_steer_off([(mov.address + 4, yaw["value"].to_bytes(4, "little"))], "a disagreeing pitch-rate offset", turn=False)
    # the context slot's call goes elsewhere: the resolver cannot compare two symbols, kiln.rules' install does
    # (steer.cpp: rules/GlideSteerEntityId must be rules/CurrentEntityId, or the hook stays off)
    _, cat, choles = strategy(image, doc, symbols, "@rules/GlideSteer.ctx")
    rel = next(offset for name, kind, offset in choles if kind == "rel32")
    old = int.from_bytes(image.img[cat + rel:cat + rel + 4], "little", signed=True)
    syms, _, features = Resolver(changed(image, [(cat + rel, (old + 16).to_bytes(4, "little", signed=True))]), doc).run()
    usable = features[feature] and syms["rules/GlideSteerEntityId"]["rva"] == syms["rules/CurrentEntityId"]["rva"]
    check(not usable and all(features[n] == ok for n, ok in baseline.items() if n != feature),
          side + " a context slot passed to another function is refused by the install check only")
    for name in ["rules/GlideSteerInput", "rules/GlideSteer", "@rules/GlideSteer.ctx"]:
        only_steer_off(missing(image, doc, symbols, name), "a missing " + name)
        if not any("scope" in s for s in doc["symbols"][name]["find"]):
            only_steer_off(ambiguous(image, doc, symbols, name), "an ambiguous " + name)


def disp(v):
    return str(v) if v < 10 else hex(v)  # capstone's text of a displacement


def check_falls(side, image, doc, symbols, constants, baseline):
    # NoGlider and FallSpeed (falls.cpp; docs/re/rules.md 7.2 and 7.3): two mid hooks at join points of
    # player_can_trigger_glider and gravity_apply_velocity_actor. Each feature is optional: a changed pattern turns only it
    # off, and every other feature stays as it was.
    decoder = Cs(CS_ARCH_X86, CS_MODE_64)
    for feature in ("rules.no_glider", "rules.fall_speed"):
        check(baseline.get(feature) is True, side + " " + feature + " resolves")

    site = symbols["rules/GliderAllowed"]["rva"]
    code = list(decoder.disasm(image.img[site - 2:site + 0x18], site - 2))
    check(code[0].mnemonic == "xor" and code[0].op_str == "cl, cl" and code[1].address == site,
          f"{side} the glider check's 'no' path (xor cl, cl) runs into the hook site ({site:#x})")
    text = [(i.mnemonic, i.op_str) for i in code[1:]]
    check(("shr", "eax, 6") in text and ("and", "al, 1") in text and ("cmp", "al, cl") in text,
          side + " at the site cl (the answer) is compared with PlayerState's CanTriggerGlider bit, so cl is read after the hook")
    joins = [a for a in range(site - 0x100, site - 1)
             if (image.img[a] == 0xEB or 0x70 <= image.img[a] <= 0x7F) and a + 2 + int.from_bytes(image.img[a + 1:a + 2], "little", signed=True) == site
             or image.img[a] == 0xE9 and a + 5 + int.from_bytes(image.img[a + 1:a + 5], "little", signed=True) == site]
    check(bool(joins), side + " the site is a join: a branch from the 'yes' path lands on it")

    gravity, limit = symbols["rules/GlideGravity"]["rva"], symbols["rules/FallLimit"]["rva"]
    check(0 < limit - gravity < 0x200, f"{side} the top-speed site follows the gravity site in the same program ({gravity:#x}, {limit:#x})")
    between = list(decoder.disasm(image.img[gravity:limit + 0x10], gravity))
    check(any(i.address == limit for i in between), side + " the top-speed site is an instruction boundary from the gravity site")
    check(all(not i.op_str.startswith("rbp") for i in between if i.address < limit),
          side + " nothing writes rbp between the two sites: the Actor and Velocity slots are the same frame's")
    velocity = constants["rules/grav.velocity"]["value"]
    actor = constants["rules/grav.actor"]["value"]
    check(constants["rules/grav.velocity"]["ok"] and constants["rules/velocity.y"]["ok"] and velocity >= 0x80 and actor >= 0x80,
          side + " the frame slots are below rbp (int8 displacements)")
    at = next(i for i in between if i.address == limit)
    rest = [i for i in between if i.address >= limit]
    check(at.mnemonic == "mov" and at.op_str == f"rax, qword ptr [rbp - {disp(0x100 - velocity)}]",
          f"{side} at the site rax takes the Velocity from rbp - {0x100 - velocity:#x}")
    check(("xorps", "xmm6, xmm9") in [(i.mnemonic, i.op_str) for i in rest] and
          ("maxss", f"xmm6, dword ptr [rax + {disp(constants['rules/velocity.y']['value'])}]") in [(i.mnemonic, i.op_str) for i in rest],
          side + " after the site xmm6 (the top falling speed, positive) is negated and holds the velocity's y")
    feed = [i for i in between if i.address < limit and i.op_str.startswith("xmm6")]
    check(feed and feed[-1].mnemonic == "movaps", side + " the last write of xmm6 before the site is the top speed the game read")
    check(any(i.op_str == f"rcx, qword ptr [rbp - {disp(0x100 - actor)}]" for i in between if i.address < limit),
          side + " the top speed is read for the Actor at the grav.actor slot")

    def only_off(feature, edits, why, shared=()):
        _, _, features = Resolver(changed(image, edits), doc).run()
        gone = {feature, *shared}
        check(not any(features[n] for n in gone) and all(features[n] == ok for n, ok in baseline.items() if n not in gone),
              side + " " + why + " turns only " + " and ".join([feature, *shared]) + " off")

    # The glider hold (kiln.players) hooks NoGlider's instruction: its longer pattern holds the same bytes. Each
    # handler only ever turns cl into "no" (falls_hook_test.cpp, input_callbacks_test.cpp).
    check(symbols["playerHolds/GliderHint"]["rva"] == symbols["rules/GliderAllowed"]["rva"],
          side + " the glider hold and NoGlider hook one instruction")
    for name, feature, shared in (("rules/GliderAllowed", "rules.no_glider", ("players.action_hold_glider",)),
                                  ("rules/FallLimit", "rules.fall_speed", ())):
        strategy(image, doc, symbols, name)
        only_off(feature, missing(image, doc, symbols, name), "a missing " + name, shared)
        only_off(feature, ambiguous(image, doc, symbols, name), "an ambiguous " + name)


def check_glide_input(side, image, doc, symbols, baseline):
    # GlideTurn's turn factors (plain and while Back is held) and held-forward dive (glide_input.cpp; docs/re/rules.md 7.7):
    # one mid hook each. A changed site turns only its own feature off, but for the turn step's first byte: the pitch
    # step's pattern (rules/GlideSteer) starts at that very instruction, 83 bytes before its own hook.
    check(symbols["rules/GlideSteer"]["rva"] - symbols["rules/GlideTurnStep"]["rva"] == 83,
          side + " the turn step and the pitch step are hooked 83 bytes apart in one run of code")
    check("rules.glide_stick" in doc["features"]["rules.glide_turn"].get("requires", []),
          side + " rules.glide_turn requires rules.glide_stick (for PlayerInput.movementStick.y)")
    check({"rules/input.stick", "rules/input.stick_mode"} <= set(doc["features"]["rules.glide_turn"].get("constants", [])),
          side + " rules.glide_turn names rules/input.stick and rules/input.stick_mode")
    for name, feature, missing_too in (("rules/GlideTurnStep", "rules.glide_turn", ("rules.glide_steer",)),
                                       ("rules/GlideDiveArm", "rules.glide_dive", ())):
        check(baseline.get(feature) is True, side + " " + feature + " resolves")
        strategy(image, doc, symbols, name)
        for edits, why, too in ((missing(image, doc, symbols, name), "a missing ", missing_too),
                                (ambiguous(image, doc, symbols, name), "an ambiguous ", ())):
            _, _, features = Resolver(changed(image, edits), doc).run()
            gone = {feature, *too}
            check(not any(features[n] for n in gone) and all(features[n] == ok for n, ok in baseline.items() if n not in gone),
                  side + " " + why + name + " turns only " + " and ".join([feature, *too]) + " off")


def check_air_jumps(side, image, doc, symbols, constants, baseline):
    # AirJumps and AirJumpSpeed (air.cpp; rules-air.json): five mid hooks on the game's double jump and glider press. The offsets are
    # DynamicLocomotion's on both builds; a changed pattern or an anchor that moved turns only rules.air_jumps off.
    feature = "rules.air_jumps"
    check(baseline.get(feature) is True, side + " " + feature + " resolves")
    expected = {"players/motion.jumpCount": 0x155, "players/motion.jumpType": 0x154, "players/motion.airJumpFrom": 0xB0,
                "players/motion.jumpTime": 0xB8, "players/motion.state": 0x59}
    for name, value in expected.items():
        check(constants[name]["ok"] and constants[name]["value"] == value, f"{side} {name} = {value:#x}")
    impulse = constants["players/jump.impulseY"]
    check(impulse["ok"] and 0 < impulse["value"] < 0x80, f"{side} the jump impulse's upward part is on the stack")

    decoder = Cs(CS_ARCH_X86, CS_MODE_64)
    wanted = {"rules/AirJumpOffer": ("mov", "qword ptr [rsp + 0x20], rax"), "rules/AirJumpGlideOffer": ("cmp", "byte ptr [rdi + 0x155], 0"),
              "rules/AirJumpSkill": ("test", "al, al"), "rules/AirJumpCommit": ("inc", "byte ptr [rdi + 0x155]"),
              "rules/AirJumpGlidePress": ("test", "al, al")}
    for name, (mnemonic, operands) in wanted.items():
        site = symbols[name]["rva"]
        _, start, _ = strategy(image, doc, symbols, name)
        found = next((i for i in decoder.disasm(image.img[start:site + 16], start) if i.address == site), None)
        check(found is not None and found.mnemonic == mnemonic and (operands is None or found.op_str == operands),
              f"{side} {name}: the hook is on '{mnemonic}' at an instruction boundary ({site:#x})")
    # The offer is the last argument's store, right before the call to players/JumpStep: its arguments are set up
    call = symbols["rules/AirJumpOffer"]["rva"] + 5
    target = call + 5 + int.from_bytes(image.img[call + 1:call + 5], "little", signed=True)
    check(image.img[call] == 0xE8 and target == symbols["players/JumpStep"]["rva"],
          side + " the offer site is right before the call to players/JumpStep")
    # The glider press: after the glider's button and its ability test, before the step reads whether the glider may open.
    # The step's updraft branch, in the same function, names the frame slot the hook reads the motion from.
    press, button = symbols["rules/AirJumpGlidePress"]["rva"], symbols["world/PlayerSystem.GlidePressedCall"]["rva"]
    system, slot = symbols["world/PlayerSystem"]["rva"], constants["rules/action.motion"]
    ability = press + int.from_bytes(image.img[press - 4:press], "little", signed=True)
    check(button < press < button + 128 and image.img[button - 5:button] == bytes.fromhex("b225498bcd") and
          ability == symbols["abilities/AbilityTest"]["rva"], side + " the press site follows the glider button's test (in r13) and its ability test")
    check(slot["ok"] and slot["value"] == 0x228 and 0 < symbols["rules/AirJumpActionMotion"]["rva"] - system < 17466 and
          0 < press - system < 17466, side + " the motion's frame slot is the same step's")

    def only_off(edits, why):
        _, _, features = Resolver(changed(image, edits), doc).run()
        check(not features[feature] and all(features[n] == ok for n, ok in baseline.items() if n != feature),
              side + " " + why + " turns only " + feature + " off")

    for name in ("rules/AirJumpOffer", "rules/AirJumpGlideOffer", "rules/AirJumpSkill", "rules/AirJumpCommit",
                 "rules/AirJumpImpulse", "rules/AirJumpTime", "rules/AirJumpStamp", "rules/AirJumpState",
                 "rules/AirJumpGlidePress", "rules/AirJumpActionMotion"):
        only_off(missing(image, doc, symbols, name), "a missing " + name)


def check_updrafts(side, image, doc, symbols, constants, baseline):
    # UpdraftsPerFlight (updraft.cpp; rules-updraft.json): two mid hooks in the player's action step, on the test of
    # IsUpdraftDepleted and right before the updraft's StartSequence call. A changed pattern turns only rules.updrafts off.
    feature = "rules.updrafts"
    check(baseline.get(feature) is True, side + " " + feature + " resolves")
    check(constants["players/motion.flags"]["ok"] and constants["players/motion.flags"]["value"] == 0xF8,
          side + " players/motion.flags = 0xf8")
    decoder = Cs(CS_ARCH_X86, CS_MODE_64)
    wanted = {"rules/UpdraftSpent": ("test", "byte ptr [rax + 0xf8], 0x40"),
              "rules/UpdraftStart": ("movaps", "xmmword ptr [rsp + 0x60], xmm6")}
    for name, (mnemonic, operands) in wanted.items():
        site = symbols[name]["rva"]
        _, start, _ = strategy(image, doc, symbols, name)
        found = next((i for i in decoder.disasm(image.img[start:site + 16], start) if i.address == site), None)
        check(found is not None and found.mnemonic == mnemonic and found.op_str == operands,
              f"{side} {name}: the hook is on '{mnemonic}' at an instruction boundary ({site:#x})")
    # the start site is five bytes before the last store and the call: the call is StartSequence
    site = symbols["rules/UpdraftStart"]["rva"] + 9
    target = site + 5 + int.from_bytes(image.img[site + 1:site + 5], "little", signed=True)
    check(image.img[site] == 0xE8 and target == symbols["abilities/StartSequence"]["rva"],
          side + " the start site is right before the call to abilities/StartSequence")

    def only_off(edits, why):
        _, _, features = Resolver(changed(image, edits), doc).run()
        check(not features[feature] and all(features[n] == ok for n, ok in baseline.items() if n != feature),
              side + " " + why + " turns only " + feature + " off")

    for name in wanted:
        only_off(missing(image, doc, symbols, name), "a missing " + name)


def check_landing_roll(side, image, doc, symbols, baseline):
    # NoLandingRoll (roll.cpp; rules-roll.json): two mid hooks in the player's action step, each right before one of the
    # two calls of TriggerSequence that start the roll of a glide's landing. A changed pattern turns only
    # rules.landing_roll off.
    feature = "rules.landing_roll"
    check(baseline.get(feature) is True, side + " " + feature + " resolves")
    decoder = Cs(CS_ARCH_X86, CS_MODE_64)
    wanted = ("rules/LandingRoll", "rules/LandingRollOther")
    for name in wanted:
        site = symbols[name]["rva"]
        _, start, _ = strategy(image, doc, symbols, name)
        found = next((i for i in decoder.disasm(image.img[start:site + 16], start) if i.address == site), None)
        check(found is not None and found.mnemonic == "mov" and found.op_str == "word ptr [rsp + 0x20], 0x18",
              f"{side} {name}: the hook is on the trigger's store at an instruction boundary ({site:#x})")
        # 7 bytes of the store, then the 5 of the call the hook steps over
        call = site + 7
        target = call + 5 + int.from_bytes(image.img[call + 1:call + 5], "little", signed=True)
        check(image.img[call] == 0xE8 and target == symbols["abilities/TriggerSequence"]["rva"],
              f"{side} {name}: the call right after it is abilities/TriggerSequence")
    check(symbols[wanted[0]]["rva"] != symbols[wanted[1]]["rva"], side + " the two branches are two places")

    def only_off(edits, why):
        _, _, features = Resolver(changed(image, edits), doc).run()
        check(not features[feature] and all(features[n] == ok for n, ok in baseline.items() if n != feature),
              side + " " + why + " turns only " + feature + " off")

    for name in wanted:
        only_off(missing(image, doc, symbols, name), "a missing " + name)


def check_tuning(side, image, doc, symbols, constants, baseline):
    # Tool tuning (tuning.cpp; docs/re/rules.md 4.1, since 0.2.0-dev.32.16): rules.tool_radius links on gameplay/TerraformImpact
    # and reads the Terraforming native's argument places (static constants); rules.mine_any rides rules.dig's TerrainDamage
    # hook. Neither has a capture of its own: each turns off with exactly what it reads, and nothing else follows it.
    check(baseline.get("rules.mine_any") is True, side + " rules.mine_any resolves")
    # the reach check reads the base list kiln.tools' build area reads: the radius resolves wherever that list does
    check(baseline.get("rules.tool_radius") is (baseline.get("tools.build_area") is True),
          side + " rules.tool_radius resolves exactly where the base list (tools.build_area's names) does")
    radius = doc["features"]["rules.tool_radius"]
    names = ("root", "type", "damage", "range", "range_flatten", "transform")
    check(set(radius["symbols"]) == {"gameplay/TerraformImpact", "@gameplay/TerraformImpact.args"} and
          set(radius["constants"]) == {"gameplay/impact.arg_offset", "gameplay/impact.arg_base", "gameplay/impact.arg_stride"} |
          {"rules/terraform.arg_" + n for n in names} |
          {"tools/area.access_zones", "tools/area.bases", "tools/area.count", "tools/area.shape", "build/zone.stride"},
          side + " rules.tool_radius reads the impact's argument table, the six argument places and the base list (reach check) only")
    places = {n: constants["rules/terraform.arg_" + n]["value"] for n in names}
    check(places == {"root": 0, "type": 2, "damage": 3, "range": 5, "range_flatten": 7, "transform": 1},
          side + " the argument places are the Terraforming native's (root 0, transform 1, type 2, damage 3, range 5, rangeFlatten 7)")
    check(doc["features"]["rules.mine_any"].get("requires") == ["rules.dig"] and
          doc["features"]["rules.mine_any"]["symbols"] == ["rules/TerrainDamage"],
          side + " rules.mine_any needs rules.dig and its terrain damage site only")
    readers = sorted(n for n, f in doc["features"].items() if "rules/TerrainDamage" in f.get("symbols", ()))
    check(readers == ["rules.dig", "rules.mine_any"], side + " only rules.dig and rules.mine_any read rules/TerrainDamage")

    strategy(image, doc, symbols, "rules/TerrainDamage")
    for edits, why in ((missing(image, doc, symbols, "rules/TerrainDamage"), "a missing"),
                       (ambiguous(image, doc, symbols, "rules/TerrainDamage"), "an ambiguous")):
        _, _, features = Resolver(changed(image, edits), doc).run()
        check(not features["rules.dig"] and not features["rules.mine_any"] and features["rules.tool_radius"] == baseline["rules.tool_radius"] and
              all(features[n] == ok for n, ok in baseline.items() if n not in ("rules.dig", "rules.mine_any")),
              side + " " + why + " rules/TerrainDamage turns off rules.dig and rules.mine_any only (rules.tool_radius stays)")


def check_storage(side, image, doc, symbols, constants):
    # Storage's dependencies are isolated so a failed optional hook cannot suppress building/crafting elsewhere.
    name = "rules/UpgradeStoragePaid"
    subset = {
        "symbols": {k: doc["symbols"][k] for k in (name, "rules/ApplyMaterials")},
        "constants": {"items/tx.operator": {"value": constants["items/tx.operator"]["value"]}},
        "features": {"rules.storage": doc["features"]["rules.storage"],
                     "rules.costs": {"symbols": ["rules/ApplyMaterials"]}},
    }
    strategy(image, doc, symbols, name)
    ret = symbols[name]["rva"]
    call = next(Cs(CS_ARCH_X86, CS_MODE_64).disasm(image.img[ret - 5:ret], ret - 5))
    check(call.mnemonic == "call" and int(call.op_str, 16) == symbols["rules/InventoryPay"]["rva"],
          side + " storage return address follows the resolved inventory payment call")
    _, _, base = Resolver(image, subset).run()
    check(base["rules.storage"] and base["rules.costs"], side + " isolated storage baseline resolves")
    _, _, gone = Resolver(changed(image, missing(image, doc, symbols, name)), subset).run()
    check(not gone["rules.storage"] and gone["rules.costs"], side + " missing storage pattern disables only storage")
    _, _, twice = Resolver(changed(image, ambiguous(image, doc, symbols, name)), subset).run()
    check(not twice["rules.storage"] and twice["rules.costs"], side + " ambiguous storage pattern disables only storage")
    no_operator = copy.deepcopy(subset)
    no_operator["constants"]["items/tx.operator"] = {"min_votes": 1}
    _, _, absent = Resolver(image, no_operator).run()
    check(not absent["rules.storage"] and absent["rules.costs"], side + " missing transaction operator disables only storage")


def check_time_scale(side, image, doc, symbols):
    time = {
        "symbols": {k: v for k, v in doc["symbols"].items() if k.startswith(("time/", "@time."))},
        "constants": {k: v for k, v in doc["constants"].items() if k.startswith("time/")},
        "features": {k: v for k, v in doc["features"].items() if k.startswith("time.")},
    }
    name = "time/SetTimeScale"
    strategy(image, time, symbols, name)
    _, _, base = Resolver(image, time).run()
    check(base["time.scale"] and base["time.read"] and base["time.set"], side + " clock read/set/scale baseline resolves")
    for edits, reason in [(missing(image, time, symbols, name), "missing"),
                          (ambiguous(image, time, symbols, name), "ambiguous")]:
        _, _, features = Resolver(changed(image, edits), time).run()
        check(not features["time.scale"] and features["time.read"] and features["time.set"],
              side + " " + reason + " scale hook preserves the existing time API")


def check_creative(side, image, doc, symbols, off):
    names = ["rules.storage", "rules.craft", "rules.consume", "rules.consume_buff", "items.pide_options"]
    if side == "client":
        names += ["rules.map_reveal", "rules.craft_ui"]
    names = [n for n in names if needs(side, off, n)]
    selected = set()
    for name in names:
        selected.update(doc["features"][name].get("symbols", []))
    # Follow scoped definitions; captured-only targets (InventoryPay, RecipePayAlt, level indices) have no definition.
    pending = list(selected)
    while pending:
        for spec in doc["symbols"].get(pending.pop(), {}).get("find", []):
            dep = spec.get("scope", {}).get("symbol")
            if dep and dep not in selected:
                selected.add(dep)
                pending.append(dep)
    subset = {"symbols": {n: doc["symbols"][n] for n in selected if n in doc["symbols"]},
              "constants": {n: doc["constants"][n] for name in names
                            for n in doc["features"][name].get("constants", [])},
              "features": {n: doc["features"][n] for n in names}}
    _, _, baseline = Resolver(image, subset).run()
    check(all(baseline.values()), side + " creative hooks and gear options resolve independently")

    calls = [("rules/RecipePaid", "rules/InventoryPay", 0, "rules.craft"),
             ("rules/RecipePaid", "rules/RecipePayAlt", 7, "rules.craft"),
             ("rules/AmmoConsumed", "items/InventoryRemoveItems", 0, "rules.consume"),
             ("rules/CostConsumed", "items/InventoryRemoveItems", 0, "rules.consume"),
             ("rules/BuffConsumed", "items/InventoryRemoveItems", 0, "rules.consume_buff")]
    decoder = Cs(CS_ARCH_X86, CS_MODE_64)
    for name, target, delta, feature in calls:
        if feature not in names:
            continue
        ret = symbols[name]["rva"] + delta
        instruction = next(decoder.disasm(image.img[ret - 5:ret], ret - 5))
        check(instruction.mnemonic == "call" and int(instruction.op_str, 16) == symbols[target]["rva"],
              side + " " + name + f"+{delta}: direct call returns from the expected target")
    if "items.pide_options" in names:
        spawn = symbols["items/PideSpawn"]["rva"]
        start = symbols["items/CreatePide"]["rva"]
        check(any(i.address == spawn for i in decoder.disasm(image.img[start:spawn + 16], start)),
              side + " gear options mid hook is on an instruction boundary inside createPide")
        current = int.from_bytes(image.img[symbols["items/PideLevelIndex"]["rva"]:][:4], "little")
        maximum = int.from_bytes(image.img[symbols["items/PideLevelMaxIndex"]["rva"]:][:4], "little")
        check({current, maximum} == {0, 1}, side + " the Level override has distinct in-bounds current and max indices")

    cases = [("rules/UpgradeStoragePaid", "rules.storage"), ("rules/RecipePaid", "rules.craft"),
             ("rules/AmmoConsumed", "rules.consume"), ("rules/CostConsumed", "rules.consume"),
             ("rules/BuffConsumed", "rules.consume_buff"),
             ("items/PideSpawn", "items.pide_options"), ("@items/CreatePide.fields", "items.pide_options")]
    if side == "client":
        cases += [("@rules/client.FogDiscover.body", "rules.map_reveal"),
                  ("@rules/client.FogDiscover.caller", "rules.map_reveal"),
                  ("rules/client.CraftableAmount", "rules.craft_ui")]
    for name, feature in cases:
        if feature not in names:
            continue
        strategy(image, subset, symbols, name)
        for edits, reason in [(missing(image, subset, symbols, name), "missing"),
                              (ambiguous(image, subset, symbols, name), "ambiguous")]:
            _, _, features = Resolver(changed(image, edits), subset).run()
            check(not features[feature] and all(ok for n, ok in features.items() if n != feature),
                  side + " " + reason + " " + name + " disables only " + feature)


def check_character_flight(side, image, doc, symbols, off):
    names = [n for n in ("rules.flight", "rules.consume_buff", "rules.costs") if n == "rules.flight" or needs(side, off, n)]
    selected = {s for n in names for s in doc["features"][n].get("symbols", [])}
    selected.add("@rules/FlyGate.entity")  # supplies the shared CurrentEntityId capture
    pending = list(selected)
    while pending:
        for spec in doc["symbols"].get(pending.pop(), {}).get("find", []):
            dep = spec.get("scope", {}).get("symbol")
            if dep and dep not in selected:
                selected.add(dep)
                pending.append(dep)
    subset = {"symbols": {n: doc["symbols"][n] for n in selected if n in doc["symbols"]},
              "constants": {n: doc["constants"][n] for name in names for n in doc["features"][name].get("constants", [])},
              "features": {n: doc["features"][n] for n in names}}
    # Building's unrelated program-table constants are resolved outside this focused pattern-mutation test.
    if "rules.costs" in subset["features"]:
        subset["features"]["rules.costs"] = {"symbols": ["rules/ApplyMaterials"]}
    _, _, baseline = Resolver(image, subset).run()
    check(all(baseline.values()), side + " isolated flight, consume and building patterns resolve")
    for name in ["rules/LocoStateWrite", "rules/FlightGravity", "rules/FlightMover", "@rules/FlightGravity.actor",
                 "@rules/FlightMover.dynloco", "@rules/FlightMover.actor", "@rules/FlightMover.locomotion",
                 "@rules/FlightMover.rows"]:
        strategy(image, subset, symbols, name)
        for edits, reason in [(missing(image, subset, symbols, name), "missing"),
                              (ambiguous(image, subset, symbols, name), "ambiguous")]:
            _, _, features = Resolver(changed(image, edits), subset).run()
            check(not features["rules.flight"] and all(features[n] for n in names if n != "rules.flight"),
                  side + " " + reason + " " + name + " disables flight while keeping consumption and building")


def check_flight_rows(side, image, symbols, constants):
    """flight.cpp hands the BuildingFlying mover a private copy of the Locomotion rows for the length of the call: the
    mover must read the iterator's Locomotion slot once, use it for the spring-acceleration row only, and pick the row
    as slot + spring_rows + 16 x (InSneakMode + 2 x Strafing)."""
    check(constants["rules/flight.locomotion"]["value"] == 0x10 and constants["rules/flight.spring_rows"]["value"] == 4,
          side + " the mover's Locomotion slot is +0x10 and its rows start at +4 (velocityDefault)")
    mover = symbols["rules/FlightMover"]["rva"]
    decoder = Cs(CS_ARCH_X86, CS_MODE_64)
    decoder.detail = True
    body = []
    for ins in decoder.disasm(image.img[mover:mover + 0x400], mover):
        body.append(ins)
        if ins.mnemonic == "ret":
            break
    check(body and body[-1].mnemonic == "ret", side + " the mover's body ends in one ret")
    slot = constants["rules/flight.locomotion"]["value"]
    reads = [i for i in body if i.op_str.endswith("[rsi + %#x]" % slot)]
    check(len(reads) == 1 and reads[0].mnemonic == "mov" and reads[0].op_str.startswith("rbp,"),
          side + " the mover reads the Locomotion slot once, into rbp")
    uses = [i for i in body if "rbp" in i.op_str and i.address > reads[0].address]
    restores = [i for i in uses if i.op_str.startswith("rbp, qword ptr [r11")]
    check([i.mnemonic + " " + i.op_str for i in uses if i not in restores] == ["add r8, rbp"] and len(restores) == 1,
          side + " rbp (the Locomotion slot) is used for the row only, then restored")
    text = [i.mnemonic + " " + i.op_str for i in body]
    rows = text.index("add r8, rbp")
    before = text[rows - 6:rows]
    check(all(x in before for x in ("lea r8, [rcx + rbx*2]", "shl r8, 4", "add r8, %s" % (lambda v: str(v) if v < 10 else hex(v))(constants["rules/flight.spring_rows"]["value"]))),
          side + " the row is Locomotion + 4 + 16 x (InSneakMode + 2 x Strafing)")
    hands = [i for i in body if i.mnemonic in ("mov", "lea") and
             i.op_str.split(",")[0] in ("rcx", "rdx", "r8", "r9") and i.op_str.split(",", 1)[1].strip() in ("rsi", "[rsi]")]
    check(not hands, side + " the mover hands the iterator itself to no callee")


def check_noclip(side, image, doc, symbols, constants):
    names = ["rules.noclip", "rules.flight"]
    selected = {s for n in names for s in doc["features"][n].get("symbols", [])}
    selected.add("@rules/FlyGate.entity")  # supplies the shared CurrentEntityId capture
    pending = list(selected)
    while pending:
        for spec in doc["symbols"].get(pending.pop(), {}).get("find", []):
            dep = spec.get("scope", {}).get("symbol")
            if dep and dep not in selected:
                selected.add(dep)
                pending.append(dep)
    subset = {"symbols": {n: doc["symbols"][n] for n in selected if n in doc["symbols"]},
              "constants": {n: doc["constants"][n] for name in names for n in doc["features"][name].get("constants", [])},
              "features": {n: doc["features"][n] for n in names}}
    _, _, baseline = Resolver(image, subset).run()
    check(all(baseline.values()), side + " isolated NoClip and flight patterns resolve")
    step = symbols["rules/ResolveActorCollider"]["rva"]
    off = symbols["rules/ResolveActorColliderOff"]["rva"]
    check(constants["rules/resolve.collider"]["value"] == 0xC0 and constants["rules/resolve.dynloco"]["value"] == 0x90 and
          constants["rules/collider.enabled"]["value"] == 5 and constants["rules/collider.results_set"]["value"] == 0x50,
          side + " collision step: the MovementCollider record at +0xc0, DynamicLocomotion's at +0x90, isEnabled at +5, results.m_isSet at +0x50")
    # The step's own code, as the hook relies on it: rsi is the 6th argument, r15 the MovementCollider, and a 0 in
    # isEnabled branches to the exit that only clears the results.
    md = Cs(CS_ARCH_X86, CS_MODE_64)
    head = list(md.disasm(image.img[step:step + 0x90], step))
    text = [f"{i.mnemonic} {i.op_str}" for i in head]
    check("lea rbp, [rsp - 0x5c8]" in text and "mov rsi, qword ptr [rbp + 0x638]" in text,
          side + " collision step: rsi is loaded from the 6th argument's stack slot (0x5c8 + 8 pushes + 0x30)")
    at = text.index("cmp byte ptr [r15 + 5], 0")
    check("mov r15, qword ptr [rdi]" in text[:at] and "lea rdi, [rsi + 0xc0]" in text[:at],
          side + " collision step: the tested byte is in the MovementCollider record's data")
    branch = next(i for i in head[at + 1:at + 4] if i.mnemonic == "je")
    # the compare's flags reach the branch: only moves in between
    check(all(i.mnemonic == "mov" for i in head[at + 1:head.index(branch)]) and int(branch.op_str, 16) == off and off > step,
          side + " collision step: isEnabled 0 branches to the captured exit, before anything is traced")
    # the exit itself: unset the results (marking the component written when a tracker is there), then the epilogue
    tail = list(md.disasm(image.img[off:off + 59], off))
    exit_text = [f"{i.mnemonic} {i.op_str}" for i in tail]
    check(exit_text[0] == "cmp byte ptr [r15 + 0x50], 0" and exit_text[-2] == "mov byte ptr [rax + 0x50], 0" and
          exit_text[-3] == "mov rax, qword ptr [rdi]" and sum(t.startswith("call ") for t in exit_text) == 1 and
          not any(t.startswith(("movups", "movaps", "movsd", "movss")) for t in exit_text),
          side + " the exit only unsets the collision results (one call: mark written); it writes no position")
    epilogue = int(tail[1].op_str, 16)
    check(tail[1].mnemonic == "je" and tail[-1].mnemonic == "jmp" and int(tail[-1].op_str, 16) == epilogue and epilogue < off,
          side + " both of the exit's ways out go to one place")
    end = [f"{i.mnemonic} {i.op_str}" for i in md.disasm(image.img[epilogue:off], epilogue)]
    check(end[0] == "add rsp, 0x6c8" and end[-1].strip() == "ret" and all(t.startswith("pop ") for t in end[1:-1]) and len(end) == 10,
          side + " and that place is the function's epilogue: the frame released, eight pops, ret")
    for name in ["rules/ResolveActorCollider", "@rules/ResolveActorCollider.dynloco"]:
        strategy(image, subset, symbols, name)
        for edits, reason in [(missing(image, subset, symbols, name), "missing"),
                              (ambiguous(image, subset, symbols, name), "ambiguous")]:
            _, _, features = Resolver(changed(image, edits), subset).run()
            check(not features["rules.noclip"] and features["rules.flight"],
                  side + " " + reason + " " + name + " disables NoClip while keeping character flight")

    def only_noclip_off(edits, why):
        _, _, features = Resolver(changed(image, edits), subset).run()
        check(not features["rules.noclip"] and features["rules.flight"], side + " " + why + " disables NoClip alone")

    # A changed frame (another argument order or stack size) must not resolve: the 6th argument is part of the pattern.
    frame = step + bytes(image.img[step:step + 0x60]).index(bytes.fromhex("488bb538060000")) + 3
    only_noclip_off([(frame, b"\x40")], "a collision step that loads rsi from another argument slot")
    # The branch must lead to the results-clearing exit: one that goes elsewhere keeps the prefix but not the feature.
    rel = branch.address + 2
    only_noclip_off([(rel, (0).to_bytes(4, "little"))], "an isEnabled branch that falls through to the next instruction")
    elsewhere = (epilogue - (branch.address + 6)) & 0xFFFFFFFF
    only_noclip_off([(rel, elsewhere.to_bytes(4, "little"))], "an isEnabled branch straight to the epilogue (results left set)")
    # ... and the exit must be the one fingerprinted: its write and both of its jumps
    clear = off + bytes(image.img[off:off + 59]).index(bytes.fromhex("c6405000"))
    only_noclip_off([(clear + 3, b"\x01")], "an exit that sets the results instead of unsetting them")
    only_noclip_off([(clear + 2, b"\x51")], "an exit that writes another byte of the component")
    only_noclip_off([(off + 5, b"\x75")], "an exit whose first test is inverted")
    only_noclip_off([(off + 57, b"\xeb\x00")], "an exit that falls out of the function instead of returning")


def flight_subset(doc, names):
    selected = {sym for n in names for sym in doc["features"][n].get("symbols", [])}
    selected.add("@rules/FlyGate.entity")  # supplies the shared CurrentEntityId capture
    pending = list(selected)
    while pending:
        for spec in doc["symbols"].get(pending.pop(), {}).get("find", []):
            dep = spec.get("scope", {}).get("symbol")
            if dep and dep not in selected:
                selected.add(dep)
                pending.append(dep)
    return {"symbols": {n: doc["symbols"][n] for n in selected if n in doc["symbols"]},
            "constants": {n: doc["constants"][n] for name in names for n in doc["features"][name].get("constants", [])},
            "features": {n: doc["features"][n] for n in names}}


def check_flight_levitate(side, image, doc, symbols, constants):
    """The existing pose taps may select the airborne loop only with all five additional observations."""
    name = "@rules/FlightPoseState.levitate"
    feature = "rules.flight_levitate"
    subset = flight_subset(doc, ["rules.flight", "rules.flight_pose", feature])
    strategy(image, subset, symbols, name)
    probes = scans(image, symbols, subset["symbols"][name])
    check(len(probes) == 5 and subset["features"][feature]["requires"] == ["rules.flight_pose"],
          side + " Levitate requires the base hooks, action guard, airborne state, set writer, id setter and per-frame clear")
    expected = {"action": 0xd24, "levitate": 0x6afd7104, "ids": 0x158}
    check(all(constants["rules/anim." + k]["value"] == v for k, v in expected.items()),
          side + " Levitate uses the measured actor guard, non-aim airborne state and id inputs")

    def u32(at):
        return int.from_bytes(image.img[at:at + 4], "little")

    md = Cs(CS_ARCH_X86, CS_MODE_64)
    # The nine r8d loads just before the graph setter (sets 1..8 then the default, 0).
    writer = probes[2][3][0]
    loads = md.disasm(image.img[writer - 72:writer + 11], writer - 72)
    sets = [u32(i.address + i.size + int(m.group(1), 16)) for i in loads
            if (m := re.search(r"\[rip \+ (0x[0-9a-f]+)\]", i.op_str))]
    check(sets == [0xf60ba591, 0x2e3f7ee8, 0xb36ce9c0, 0xb9dc0386, 0xeb419a54, 0xe2f54165,
                   0x2ab91c30, 0x5d873232, 0x72b9b21e],
          side + " the presentation selector has the nine known sets including wand and unarmed")
    mode = symbols["rules/FlightPoseMode"]["rva"]
    fn = int(next(md.disasm(image.img[mode:mode + 5], mode)).op_str, 16)
    table = u32(fn + 0x16)
    flying = u32(table + 3 * 4)
    check(u32(flying + 6 + u32(flying + 2)) == 0x0e6339e4,
          side + " Flying (3) selects the airborne graph mode without feet IK")

    # Keep both signatures intact but move the setter by one slot. Its offset must agree with the per-pass clear.
    setter, _, _, hits = probes[3]
    setter_ids = hits[0] + next(off for key, _, off in parse(setter["pattern"])[1] if key == "rules/anim.ids")
    moved = changed(image, [(setter_ids, (u32(setter_ids) - 8).to_bytes(4, "little"))])
    _, moved_constants, features = Resolver(moved, subset).run()
    check(not moved_constants["rules/anim.ids"]["ok"] and not features[feature] and features["rules.flight_pose"] and
          features["rules.flight"], side + " a setter disagreeing with the clear disables only Levitate")

    for label, (spec, _, _, hits) in zip(("action", "idle", "set writer", "id setter", "clear"), probes):
        at = hits[0] + first_literal(spec["pattern"])
        _, _, features = Resolver(changed(image, [(at, b"\x90")]), subset).run()
        check(not features[feature] and features["rules.flight_pose"] and features["rules.flight"],
              f"{side} missing {label} turns off Levitate alone")


def check_flight_pose(side, image, doc, symbols, constants):
    """Character flight's look and ranged weapon (flight_pose.cpp, since 0.2.0-dev.32.37; docs/re/rules.md 10), as the
    hooks rely on the code: locomotion_animation's switch has no case for BuildingFlying (the cause of the freeze) and
    one for each state Kiln shows instead; the mode site's call maps the state to the locomotion-mode id; the ranged
    site follows the readiness test's Grounded test. A missing or doubled pattern turns its feature off and leaves
    character flight on (character flight off takes both with it in flight_pose.cpp's install: flight_pose_hook_test)."""
    md = Cs(CS_ARCH_X86, CS_MODE_64)
    check(constants["rules/anim.dynloco"]["value"] == 0x60 and constants["rules/anim.actor"]["value"] == 0 and
          constants["rules/ranged.dynloco"]["value"] == 0x20,
          side + " locomotion_animation: DynamicLocomotion at [rbp + 0x60], the Actor at [rbp + 0]; the ranged iterator's DynamicLocomotion at +0x20")
    state = symbols["rules/FlightPoseState"]["rva"]
    head = list(md.disasm(image.img[state - 4:state + 0x140], state - 4))
    text = [f"{i.mnemonic} {i.op_str}" for i in head]
    check(text[0] == "movzx esi, byte ptr [rax + 0x59]" and text[1] == "cmp sil, 1",
          side + " the look's site follows the state read into esi (sil) and precedes its first use")
    at = text.index("cmp sil, 0xa")
    check(head[at + 1].mnemonic == "ja" and all("esi" not in t and "sil" not in t for t in text[2:at] if not t.startswith(("cmp sil", "xor sil", "cmove esi"))),
          side + " sil reaches the switch with only the game's own small adjustments (Sliding, Falling, Flying shown as Walking)")
    default = int(head[at + 1].op_str, 16)
    lea = head[at + 2]
    load = next(i for i in head[at + 2:at + 6] if i.mnemonic == "mov" and "*4" in i.op_str)
    check(lea.mnemonic == "lea" and lea.op_str.startswith("rdx, [rip"), side + " the switch reads a jump table of rva offsets")
    table = int(re.search(r"\+ (0x[0-9a-f]+)\]", load.op_str).group(1), 16)
    cases = [int.from_bytes(image.img[table + 4 * k:table + 4 * k + 4], "little") for k in range(11)]
    check(cases[8] == default and len({cases[k] for k in (0, 2, 9, 10)} | {default}) == 5,
          side + " the switch covers 0..10: BuildingFlying (11) falls to the default with the ladder (8); Walking, "
          "Falling, Swimming and Diving have branches of their own")
    mode = symbols["rules/FlightPoseMode"]["rva"]
    ins = list(md.disasm(image.img[mode - 4:mode + 16], mode - 4))
    check(f"{ins[0].mnemonic} {ins[0].op_str}" == "movzx ecx, byte ptr [rcx + 0x59]" and ins[1].mnemonic == "call" and
          f"{ins[2].mnemonic} {ins[2].op_str}" == "mov r8d, eax" and f"{ins[3].mnemonic} {ins[3].op_str}" == "mov edx, 0xd0094953",
          side + " the mode site precedes the call that turns the state (cl) into the locomotion-mode id 0xd0094953")
    fn = int(ins[1].op_str, 16)
    body = list(md.disasm(image.img[fn:fn + 0x20], fn))
    check(any(f"{i.mnemonic} {i.op_str}" == "cmp cl, 0xb" for i in body[:3]),
          side + " the mode function switches over the state itself (0..11): a shown Diving or Swimming gives their mode")
    gate = symbols["rules/FlightRangedGate"]["rva"]
    ins = list(md.disasm(image.img[gate - 7:gate + 0x40], gate - 7))
    text = [f"{i.mnemonic} {i.op_str}" for i in ins]
    check(text[0] == "xor edx, edx" and text[1].startswith("call ") and text[2] == "test al, al" and ins[3].mnemonic == "jne",
          side + " the ranged site follows the readiness test's Grounded test (state flag 0) and precedes its test of al")
    ready = int(ins[3].op_str, 16)
    tail = list(md.disasm(image.img[ready:ready + 8], ready))
    check(f"{tail[0].mnemonic} {tail[0].op_str}" == "mov al, 1", side + " a Grounded answer of 1 makes the test answer ready (mov al, 1)")
    names = ["rules.flight", "rules.flight_pose", "rules.flight_ranged"]
    subset = flight_subset(doc, names)
    _, _, baseline = Resolver(image, subset).run()
    check(all(baseline.values()), side + " isolated flight, look and ranged patterns resolve")
    for name, feature in [("rules/FlightPoseState", "rules.flight_pose"), ("@rules/FlightPoseState.actor", "rules.flight_pose"),
                          ("rules/FlightPoseMode", "rules.flight_pose"), ("rules/FlightRangedGate", "rules.flight_ranged")]:
        strategy(image, subset, symbols, name)
        for edits, reason in [(missing(image, subset, symbols, name), "missing"), (ambiguous(image, subset, symbols, name), "ambiguous")]:
            _, _, features = Resolver(changed(image, edits), subset).run()
            check(not features[feature] and all(features[n] for n in names if n != feature),
                  f"{side} {reason} {name} turns {feature} off and keeps character flight (and the other)")


def check_landing(side, path, image, doc, symbols, constants, baseline):
    # ProtectedTeleport's readiness read (landing.cpp, since 0.2.0-dev.32.17): the byte the collision step tests second,
    # MovementCollider.isWorldColliderReady. Not 0 runs the sweep; 0 copies the last position back over the current one,
    # so a player whose voxels are not loaded stays where it was. kiln.rules only reads it.
    check(baseline.get("rules.landing") is True, side + " rules.landing resolves")
    check(constants["rules/collider.ready"]["ok"] and constants["rules/collider.ready"]["value"] == 4,
          side + " collision step: isWorldColliderReady at MovementCollider +4")
    step = symbols["rules/ResolveActorCollider"]["rva"]
    _, at, _ = strategy(image, doc, symbols, "@rules/ResolveActorCollider.ready")
    md = Cs(CS_ARCH_X86, CS_MODE_64)
    code = list(md.disasm(image.img[step:at + 0x60], step))
    text = [f"{i.mnemonic} {i.op_str}" for i in code]
    test = text.index("cmp byte ptr [r15 + 4], 0")
    load = text.index("mov r15, qword ptr [rdi]")
    check(load < text.index("cmp byte ptr [r15 + 5], 0") < test and
          not any(i.op_str.startswith(("r15,", "r15d,")) for i in code[load + 1:test]),
          side + " the ready byte is read from the same MovementCollider data as isEnabled (r15 not written in between)")
    branch = next(i for i in code[test + 1:test + 4] if i.mnemonic == "jne")
    check(all(i.mnemonic == "movaps" for i in code[test + 1:code.index(branch)]) and int(branch.op_str, 16) > branch.address,
          side + " the ready test's flags reach a forward jne (only register saves in between)")
    held = code[code.index(branch) + 1:code.index(branch) + 4]
    check(f"{held[0].mnemonic} {held[0].op_str}" == "mov rdx, qword ptr [rsi + 0x30]" and
          f"{held[1].mnemonic} {held[1].op_str}" == "lea rcx, [rsi + 0x60]",
          side + " not ready: the step copies the iterator's last position (+0x30) towards the current one (+0x60)")

    def only_landing_off(edits, why):
        _, _, features = Resolver(changed(image, edits), doc).run()
        check(not features["rules.landing"] and all(features[n] == ok for n, ok in baseline.items() if n != "rules.landing"),
              side + " " + why + " turns only rules.landing off")

    only_landing_off(missing(image, doc, symbols, "@rules/ResolveActorCollider.ready"), "a missing @rules/ResolveActorCollider.ready")
    only_landing_off(ambiguous(image, doc, symbols, "@rules/ResolveActorCollider.ready"), "an ambiguous @rules/ResolveActorCollider.ready")

    # The teleport count a game reads is the client world's (landing.cpp "Worlds"): the game's usage rule, pinned by
    # rules/ComponentUsage and its two probes, gives a type the registry's replication bit when a server program writes
    # it (usage 0x10) and a client-world program reads it (usage 1); a tracked write of such a type queues the entity for
    # the client channel. This build's program record (sigdb/programs, read from the same exe) says which programs do.
    for name in ("rules/ComponentUsage", "@rules/ComponentUsage.bits", "@rules/ComponentUsage.replicated"):
        check(symbols[name]["ok"], side + " " + name + " resolves")
    check(constants["rules/usage.byte"]["ok"] and constants["rules/usage.byte"]["value"] == 0xB0,
          side + " the usage byte is the descriptor's +0xb0 (kiln.repl's kDescUsage) in all four places")
    mask = constants.get("world/registry.replicated", {})
    check(constants["rules/usage.replicated"]["ok"] and mask.get("ok") and
          constants["rules/usage.replicated"]["value"] == mask["value"],
          side + " the bit the rule sets is the registry's replication mask (world/registry.replicated)")
    sha = hashlib.sha256(Path(path).read_bytes()).hexdigest()
    record = json.loads((ROOT / "sigdb" / "programs" / side / (sha + ".json")).read_text())
    reads = ("read", "read_opt", "with", "other_read")
    writes = ("write", "write_opt", "other_write", "other_write_unser")
    usage, who = 0, []
    for program in record["programs"]:
        lists, client = program.get("lists", {}), program.get("flags", 0) & 1
        named = lambda keys: any(t.split("::")[-1] == "TeleportCount" for k in keys for t in lists.get(k, []))  # noqa: E731
        bits = (1 if client else 8) * named(reads) | (2 if client else 0x10) * named(writes)
        if bits:
            usage |= bits
            who.append(f"{program['name']} 0x{bits:x}")
    check(usage & 1 and usage & 0x10, side + f" TeleportCount on {sha[:8]}: usage 0x{usage:x} ({', '.join(who)}): "
          "the replication bit, so the client world's copy follows the server's")

    _, at, _ = strategy(image, doc, symbols, "@rules/ComponentUsage.replicated")
    test = image.img.index(b"\xa8\x10", at)
    check(test - at == 0xF, side + " the replication rule tests usage 0x10 first")
    only_landing_off([(test + 1, b"\x20")], "a replication rule that no longer asks for a server program's write")
    _, at, _ = strategy(image, doc, symbols, "@rules/ComponentUsage.bits")
    read = image.img.index(b"\xb8\x08\x00\x00\x00", at)
    only_landing_off([(read + 1, b"\x01")], "a usage pass that no longer tells a server program's read")


# Building Tools 0.34.0 (github.com/AleksanderWojtal-CC/Enshrouded-BuildingTools, src/main.cpp SIG_CURSOR_FLAGS and
# SIG_MISSING_CALL) finds rules/CursorFlags by its first 42 bytes, once, 4 s after it loads, then redirects the game's
# calls to it (four on the client, two on the server); its MissingCall signature is the material check's call and the
# store after it, up to the waivers' site (entry + 0xe2 .. + 0xfa on 26430253; read from the code below on each build).
# Kiln's cursor waivers hook below both (cursor.cpp), so the two work in either load order.
BT_ENTRY = 42


def kiln_patch(image, site):
    """What kiln.hooks writes at `site`: a 5-byte jump, the rest of the instructions it moves filled with nop."""
    decoder = Cs(CS_ARCH_X86, CS_MODE_64)
    moved = 0
    for i in decoder.disasm(image.img[site:site + 32], site):
        moved += i.size
        if moved >= 5:
            break
    return changed(image, [(site, b"\xe9\x11\x11\x11\x11" + b"\x90" * (moved - 5))]), moved


def calls_to(image, target):
    raw, lo, hi = image.img, image.text_va, image.text_va + len(image.text)
    n, i = 0, raw.find(b"\xe8", lo, hi)
    while i != -1:
        if i + 5 <= hi and i + 5 + int.from_bytes(raw[i + 1:i + 5], "little", signed=True) == target:
            n += 1
        i = raw.find(b"\xe8", i + 1, hi)
    return n


def check_cursor(side, image, doc, symbols):
    entry, site = symbols["rules/CursorFlags"]["rva"], symbols["rules/CursorFlagsStored"]["rva"]
    occ = symbols["rules/CursorFlagsOccupied"]["rva"]
    check(entry < site < occ, f"{side} the cursor waivers' site is inside rules/CursorFlags (+{site - entry:#x}), before the "
          f"AreaOccupied waiver's (+{occ - entry:#x})")
    decoder = Cs(CS_ARCH_X86, CS_MODE_64)
    # the function up to its first ret (+0x29b on 26430253, +0x2b4 on 27094742)
    body = list(decoder.disasm(image.img[entry:occ + 0x100], entry))
    ret = next(i for i in body if i.mnemonic == "ret")
    body = body[:body.index(ret) + 1]
    before = [i for i in body if i.address < site]
    after = [i for i in body if site <= i.address <= ret.address]
    text = lambda i: f"{i.mnemonic} {i.op_str}"
    check(text(before[-1]) == "mov dword ptr [rbx], edx", f"{side} the site follows the store of the final flags")
    check(after[0].mnemonic == "cmp" and after[0].size == 4 and after[0].op_str.startswith("byte ptr [rdi + ") and
          after[0].op_str.endswith("], r15b") and after[1].mnemonic == "jne" and after[1].size == 6,
          f"{side} the site's instructions: cmp (4 bytes) and jne rel32 (moved by safetyhook)")
    regs = ("rbx", "ebx", "bx", "bl", "rsi", "esi", "si", "sil")
    writes = [text(i) for i in before if i.op_str.split(",")[0] in regs and i.mnemonic not in ("cmp", "test", "push", "bt")]
    check(writes == ["mov rsi, rdx", "mov rbx, rcx"], f"{side} rbx (the flags) and rsi (the cursor context) are set once at the entry")
    call = next(i for i in reversed(before) if i.mnemonic == "call")
    check(call.op_str.startswith("0x") and text(before[before.index(call) - 1]) == "mov rcx, rsi",
          f"{side} the material check (a direct call) takes rsi as the cursor context, right before the store")
    # Building Tools' MissingCall: that call up to the site
    bt_missing = (call.address - entry, site - entry)
    over = [text(i) for i in before if i.mnemonic.startswith("j") and i.op_str.startswith("0x") and int(i.op_str, 16) > site]
    check(not over, f"{side} no branch before the site jumps over it: every path passes it")
    stores = [text(i) for i in after if i.op_str.startswith("dword ptr [rbx]") and i.mnemonic not in ("cmp", "test", "bt")]
    check(stores == ["or dword ptr [rbx], 0x100"], f"{side} after the site the game only sets bit 8 (AreaOccupied, the collider query)")
    check(not any(i.mnemonic == "ret" for i in before), f"{side} the function does not return before the site")

    # EMBER #12 (0.2.0-dev.32.2): that bit 8 is waived right after its OR, at rules/CursorFlagsOccupied (entry + 0x252
    # on 26430253), where the OR and the path without it meet; rbx and rsi are still the flags and the cursor context there.
    upto = [i for i in body if i.address < occ]
    check(text(upto[-1]) == "or dword ptr [rbx], 0x100" and upto[-2].mnemonic == "je" and int(upto[-2].op_str, 16) == occ,
          f"{side} the occupied site follows the collider's `or [rbx], 0x100`, and the je that skips the OR lands on it too")
    moved = [i for i in body if occ <= i.address < occ + 7]
    check([text(i) for i in moved] == ["xor r8d, r8d", "lea rcx, [rbp - 0x60]"],
          f"{side} the occupied site's 7 moved bytes are xor r8d, r8d and lea rcx, [rbp - 0x60] (no rip-relative operand)")
    targets = [int(i.op_str, 16) for i in body if i.mnemonic.startswith("j") and i.op_str.startswith("0x")]
    check(not any(occ < t < occ + 7 for t in targets), f"{side} no branch lands inside the occupied site's moved bytes")
    check(not [text(i) for i in upto if i.op_str.split(",")[0] in regs and i.mnemonic not in ("cmp", "test", "push", "bt")][2:],
          f"{side} rbx and rsi are not written between the entry and the occupied site")
    late = [text(i) for i in body if occ <= i.address <= ret.address and i.op_str.startswith("dword ptr [rbx]")]
    check(not late, f"{side} after the occupied site the game writes no flag")
    collider_or = upto[-1].address
    skip = [i for i in upto if i.mnemonic.startswith("j") and i.op_str.startswith("0x") and int(i.op_str, 16) > occ]
    check(bool(skip) and all(site <= i.address < collider_or for i in skip),
          f"{side} the paths that skip the occupied site leave after the first waiver and before the collider's OR")
    patched, moved_n = kiln_patch(image, occ)
    check(moved_n == 7, f"{side} Kiln's patch covers 7 bytes at the occupied site")
    bt_sig, bt_bytes = bytes(image.img[entry:entry + BT_ENTRY]), bytes(image.img[entry + bt_missing[0]:entry + bt_missing[1]])
    lo, hi = image.text_va, image.text_va + len(image.text)
    check(patched.img.find(bt_sig, lo, hi) == entry and bytes(patched.img[entry + bt_missing[0]:entry + bt_missing[1]]) == bt_bytes,
          f"{side} with the occupied hook in, Building Tools still finds CursorFlags and its MissingCall bytes")
    signature = bytes(image.img[entry:entry + BT_ENTRY])
    missing_call = bytes(image.img[entry + bt_missing[0]:entry + bt_missing[1]])
    raw, lo, hi = image.img, image.text_va, image.text_va + len(image.text)
    check(raw.find(signature, lo, hi) == entry and raw.find(signature, entry + 1, hi) == -1,
          f"{side} Building Tools' 42-byte entry signature has one match, at the entry")
    calls = calls_to(image, entry)
    want = {"server": 2, "client": 4}[side]  # the server cursor's primary and secondary; the client's cursor too
    check(calls == want, f"{side} the game calls rules/CursorFlags from {want} places (what Building Tools redirects)")
    patched, moved = kiln_patch(image, site)
    check(moved == 10, f"{side} Kiln's patch covers 10 bytes at the site")
    raw = patched.img
    check(raw.find(signature, lo, hi) == entry and raw.find(signature, entry + 1, hi) == -1 and
          bytes(raw[entry + bt_missing[0]:entry + bt_missing[1]]) == missing_call and calls_to(patched, entry) == calls,
          f"{side} with Kiln's hook in, Building Tools still finds CursorFlags, the calls to it and its MissingCall bytes")
    # Until 0.2.0-dev.31.13 the hook was at the entry: the signature then misses, as XHL saw (overlap objects off).
    old, _ = kiln_patch(image, entry)
    check(old.img.find(signature, lo, hi) == -1, f"{side} (an entry hook, as before 0.2.0-dev.31.13, hides that signature)")


def check_cursor_reported(side, image, doc, symbols, constants):
    # EMBER #12 (0.2.0-dev.32.2): the server world's cursor program ORs bits 0, 10 (InvalidSurfaceNormal), 15 and 8
    # (AreaOccupied) of the player's game's ClientCursorInput into ServerCursor's flags after rules/CursorFlags; the
    # reported-flags waiver is on the instruction after the last OR, rax the ServerCursor, rbp + cctx the cursor context.
    entry, site = symbols["rules/CursorFlags"]["rva"], symbols["rules/CursorReported"]["rva"]
    for name, value in {"rules/cursor.primary": 0xC, "rules/cursor.secondary": 0x10}.items():
        check(constants[name]["ok"] and constants[name]["value"] == value, f"{side} {name} = {value:#x}")
    # the cursor context's frame slot moves between builds (0x520 on 26430253, 0x570 on 27054986): the build record pins it
    check(constants["rules/cursor.cctx"]["ok"], f"{side} rules/cursor.cctx resolves ({constants['rules/cursor.cctx'].get('value', 0):#x})")
    _, at, _ = strategy(image, doc, symbols, "rules/CursorReported")
    decoder = Cs(CS_ARCH_X86, CS_MODE_64)
    code = list(decoder.disasm(image.img[at:site + 7], at))
    text = lambda i: f"{i.mnemonic} {i.op_str}"
    check(code[-1].address == site and code[-1].size == 7 and code[-1].op_str.startswith("rcx, qword ptr [rbp + "),
          f"{side} the reported site is one 7-byte mov rcx, [rbp + ...] (moved whole by safetyhook)")
    calls = [i for i in code if i.mnemonic == "call"]
    check(int(calls[0].op_str, 16) == entry and text(code[0]) == f"lea rdx, [rbp + {constants['rules/cursor.cctx']['value']:#x}]",
          f"{side} the pattern starts at the second rules/CursorFlags call, its cursor context rbp + cctx")
    # The reported bits are 0, 10, 15, 8 on 26430253 and 0, 10, 16, 8 from 27054986 (CursorFlag renumbered); each
    # strategy pins its build's bits literally. Here: each OR sets the bit the program just tested in ebx (the client's
    # flags: test bl, 1, then bt ebx, n), the same four into both flags.
    tested = [1 if i.mnemonic == "test" else 1 << int(i.op_str.split(",")[1], 0) for i in code
              if (i.mnemonic, i.op_str) == ("test", "bl, 1") or i.mnemonic == "bt" and i.op_str.startswith("ebx, ")]
    ors = [text(i) for i in code if i.mnemonic == "or"]
    want = [f"or dword ptr [rax + {o:#x}], {disp(b)}" for o, group in ((0xC, tested[:4]), (0x10, tested[4:])) for b in group]
    check(len(tested) == 8 and tested[:4] == tested[4:] and len(set(tested[:4])) == 4 and 1 << 8 in tested[:4] and ors == want,
          f"{side} between that call and the site the game ORs the reported bits "
          f"{', '.join(str(b.bit_length() - 1) for b in tested[:4])} into both flags")
    loads = [text(i) for i in code if i.op_str.startswith("rax,")]
    check(len(loads) == 2 and all(l.startswith("mov rax, qword ptr [rbp + ") for l in loads) and loads[0] == loads[1],
          f"{side} rax is the ServerCursor (one frame slot) at each OR group, and nothing else writes it")
    jumps = [int(i.op_str, 16) for i in code if i.mnemonic.startswith("j") and i.op_str.startswith("0x")]
    check(site in jumps and not any(site < t < site + 7 for t in jumps), f"{side} the last OR's jae lands on the site, none inside it")
    after = list(decoder.disasm(image.img[site:site + 0x200], site))
    end = next((k for k, i in enumerate(after) if i.mnemonic == "ret"), len(after))
    later = [text(i) for i in after[:end] if i.mnemonic == "or" and i.op_str.startswith(("dword ptr [rax + 0xc]", "dword ptr [rax + 0x10]"))]
    check(not later, f"{side} after the site the program sets no more refusal bits in ServerCursor's flags (only clears)")
    _, moved = kiln_patch(image, site)
    check(moved == 7, f"{side} Kiln's patch covers 7 bytes at the reported site")



def check_cursor_failures(side, image, doc, symbols, baseline):
    # Review #12: a changed/ambiguous late site must switch off only its own feature, not the original waiver or its peer.
    # Other features whose own names the mutation changes go off with it, and are not the failure this check looks for:
    # those that need the mutated site (rules.active_altar_placement needs rules/CursorReported), one whose site an
    # ambiguous copy lands on (rules/AltarPlacementFinal ends the scope rules/CursorFlagsOccupied's copy goes to), and one
    # whose probe the copied bytes hold a second time (client.cursor_verdict's @client/HostedCursorMerge, on clients).
    pair = {"rules/CursorFlagsOccupied": "rules.cursor_occupied", "rules/CursorReported": "rules.cursor_reported"}
    for name, feature in pair.items():
        kept = {"rules.cursor"} | (set(pair.values()) - {feature})   # the waiver and the peer never go off
        strategy(image, doc, symbols, name)
        for edits, reason in [(missing(image, doc, symbols, name), "missing"),
                              (ambiguous(image, doc, symbols, name), "ambiguous")]:
            resolved, _, features = Resolver(changed(image, edits), doc).run()
            hit = {name} | {n for n, r in symbols.items() if r.get("ok") != resolved.get(n, {}).get("ok")}
            needs = {n for n, f in doc["features"].items()
                     if n != feature and n not in kept and hit & set(f.get("symbols", []))}
            check(not features[feature] and all(features[n] == ok for n, ok in baseline.items()
                                                if n != feature and n not in needs),
                  side + " " + reason + " " + name + " disables only " + feature
                  + (" (and what needs a name it changed: " + ", ".join(sorted(needs)) + ")" if needs else ""))


# (site, feature, the instruction at the site); the addresses are each build's record's (26430625: hooks 0xbe3915,
# 0xb6d763, 0x2bb577, 0x2bb7be)
VIEW_SITES = [
    ("rules/client.PlayerCompassDistance", "rules.player_compass", "xor", "ebx, ebx"),
    ("rules/client.PlayerNameplateDistance", "rules.player_nameplate", "mulss", "xmm6, xmm6"),
    ("rules/client.PlayerNearDistance", "rules.player_near", "comiss", "xmm0, xmm6"),
    ("rules/client.PlayerNearDistanceExtra", "rules.player_near_extra", "comiss", "xmm0, xmm6"),
]


def recorded(record, name, rva):
    """True when the build record lists symbol `name` at `rva` (or there is no record to compare with)."""
    return record is None or record["symbols"].get(name) == hex(rva)


# The float each view hook reads and view_ranges.cpp checks (literal_value) before it places the hook. The targets are
# captured, not fixed (they move with every build), so a changed target resolves and is refused by this value.
VIEW_LITERALS = {
    "rules.player_compass": [("rules/client.CompassLiteral", 40000.0)],
    "rules.player_nameplate": [("rules/client.NameplateBaseLiteral", 50.0), ("rules/client.NameplateExtraLiteral", 20.0)],
    "rules.player_near": [("rules/client.NearLiteral", 2500.0)],
    "rules.player_near_extra": [("rules/client.NearExtraLiteral", 2500.0)],
}


def view_refused(image, doc, edits):
    """The view hooks that stay out on the edited image: off at resolve, or their literal is not the number expected."""
    import struct
    patched = changed(image, edits)
    syms, _, features = Resolver(patched, doc).run()
    return {f for f, ok in features.items()
            if not ok or any(struct.unpack_from("<f", patched.img, syms[name]["rva"])[0] != value
                             for name, value in VIEW_LITERALS[f])}


def view_document(doc):
    features = {f: doc["features"][f] for _, f, *_ in VIEW_SITES}
    selected = {s for f in features.values() for s in f.get("symbols", [])}
    pending = list(selected)
    while pending:
        for spec in doc["symbols"].get(pending.pop(), {}).get("find", []):
            dep = spec.get("scope", {}).get("symbol")
            if dep and dep not in selected:
                selected.add(dep)
                pending.append(dep)
    return {"symbols": {s: doc["symbols"][s] for s in selected if s in doc["symbols"]},
            "constants": {c: doc["constants"][c] for f in features.values() for c in f.get("constants", [])},
            "features": features}


def check_view_ranges(side, path, image, record, off):
    # Apply the client definitions to BOTH exes. Scan all executable sections, not only the pinned function's scope.
    import struct
    client = Tree(ROOT / "sigdb" / "symbols" / "client.json").doc
    subset = view_document(client)
    syms, _, baseline = Resolver(image, subset).run()
    check(all(ok == (side == "client" and f not in off) for f, ok in baseline.items()),
          side + " client-only view-distance features all resolve (but those the build record lists off) / all stay off")
    raw = path.read_bytes()
    pe = struct.unpack_from("<I", raw, 0x3C)[0]
    count = struct.unpack_from("<H", raw, pe + 6)[0]
    header = pe + 24 + struct.unpack_from("<H", raw, pe + 20)[0]
    executable = []
    for n in range(count):
        at = header + n * 40
        if struct.unpack_from("<I", raw, at + 36)[0] & 0x20000000:
            size, rva = struct.unpack_from("<II", raw, at + 8)
            executable.append((rva, rva + size))
    decoder = Cs(CS_ARCH_X86, CS_MODE_64)
    patched = image

    def everywhere(spec):
        rx = parse(spec["pattern"])[0]
        return [hit for lo, hi in executable for hit in Resolver(image, {}).scan(rx, lo, hi)]

    for name, feature, mnemonic, operands in VIEW_SITES:
        if side != "client":
            check(not any(everywhere(spec) for spec in client["symbols"][name]["find"]),
                  side + " " + name + ": zero server executable-section matches")
            continue
        if feature in off:
            print(f"SKIP {name}: {feature} off on this build, as its build record says", flush=True)
            continue
        spec, at, _ = strategy(image, subset, syms, name)
        size = parse(spec["pattern"])[2]
        check(everywhere(spec) == [at], side + " " + name + ": one client executable-section match")
        site, scope = syms[name]["rva"], spec["scope"]["symbol"]
        entry = syms[scope]["rva"]
        check(recorded(record, name, site) and recorded(record, scope, entry),
              f"client {name}: hook {site:#x} in {scope} {entry:#x}, as the build record says")
        ins = next(decoder.disasm(image.img[site:site + 16], site))
        check(ins.mnemonic == mnemonic and ins.op_str == operands, name + ": intended instruction and register")
        check(any(i.address == site for i in decoder.disasm(image.img[at:site + 16], at)), name + ": instruction boundary")
        outside = image.text_va + len(image.text) - size
        for edits, why in [(missing(image, subset, syms, name), "missing"),
                           (ambiguous(image, subset, syms, name), "ambiguous in its function"),
                           (missing(image, subset, syms, name) + [(outside, image.img[at:at + size])], "only outside its function")]:
            _, _, features = Resolver(changed(image, edits), subset).run()
            check(not features[feature] and all(ok for f, ok in features.items() if f != feature),
                  name + ": " + why + " refuses only this hook")
        # The RIP literal or direct-call target must still be the pinned one, not merely any matching wildcard.
        field = at + (4 if "Compass" in name else 1)
        old = int.from_bytes(image.img[field:field + 4], "little", signed=True)
        check(view_refused(image, subset, [(field, (old + 16).to_bytes(4, "little", signed=True))]) == {feature},
              name + ": changed helper/literal target refuses only this hook")
        patched, _ = kiln_patch(patched, site)
    if side != "client" or any(f in off for _, f, *_ in VIEW_SITES):
        return
    check(not view_refused(image, subset, []), "every view hook's literals hold the numbers checked at install")
    for symbol, value in [pair for pairs in VIEW_LITERALS.values() for pair in pairs]:
        name = symbol.removeprefix("rules/client.")
        at = syms[symbol]["rva"]
        check(recorded(record, symbol, at) and struct.unpack_from("<f", image.img, at)[0] == value,
              f"{name}: target {at:#x} (the build record's) contains {value} (also checked at hook install)")
        check(patched.img[at:at + 4] == image.img[at:at + 4], name + ": four mid-hook patches leave the literal untouched")
    near = syms["rules/client.NearSquared"]["rva"]
    check(syms["rules/client.NearExtraSquared"]["rva"] == near, f"both near distances read one getter ({near:#x})")
    for helper, affected in [(syms["rules/client.NameplateBase"]["rva"], {"rules.player_nameplate"}),
                             (near, {"rules.player_near", "rules.player_near_extra"})]:
        check(patched.img[helper:helper + 9] == image.img[helper:helper + 9],
              f"shared getter {helper:#x} untouched (inventory transfer and fade preserved)")
        for edits in [[(helper, b"\x90")], [(helper + 4, b"\x00\x00\x00\x00")]]:
            check(view_refused(image, subset, edits) == affected,
                  f"getter {helper:#x}: changed fingerprint / literal target refuses exactly its consumers")
    # The nameplate site's pattern begins 62 bytes before its square: pin the entire intervening sequence too
    # (mulss xmm6, xmm6 -> mulss xmm6, xmm5: its ModRM byte, the instruction's last).
    site = syms["rules/client.PlayerNameplateDistance"]["rva"]
    square = site + next(decoder.disasm(image.img[site:site + 16], site)).size - 1
    _, _, features = Resolver(changed(image, [(square, bytes([image.img[square] - 1]))]), subset).run()
    check(not features["rules.player_nameplate"] and all(ok for f, ok in features.items() if f != "rules.player_nameplate"),
          "changed nameplate square register refuses only the nameplate hook")


def check_air_current(side, record, symbols):
    for name in ("players/InputApplied", "gameplay/ProgramTime", "rules/StepDelta", "combat/ActorStateTest"):
        check(symbols[name]["ok"] and symbols[name]["rva"] == int(record["symbols"][name], 16),
              f"{side} air current {name} agrees with the build record")
    file = record["sha256"] + ".json"
    programs = json.loads((ROOT / "sigdb" / "programs" / side / file).read_text())["programs"]
    stage = next(p for p in programs if p["name"] == "resolve_actor_collider")
    slots = stage["lists"]
    check(stage["flags"] == 0 and stage["update"] and "Actor" in slots["read"] and
          "InteractionAttachmentGuest" in slots["read_opt"] and "CurrentTransform" in slots["write"],
          side + " movement stage runs in prediction with the three required slots")
    info = json.loads((ROOT / "sigdb" / "types" / side / file).read_text())
    types = {t["qualifiedName"]: t for t in info["types"]}

    def offset(name, path, size):
        at = 0
        for part in path.split("."):
            field = next(f for f in types[name]["fields"] if f["name"] == part)
            name = field["type"]
            at += field["offset"]
        assert types[name]["size"] == size
        return at

    check([offset("keen::ecs::CurrentTransform", "transform.position." + axis, 8) for axis in "xyz"] == [0, 8, 16],
          side + " fixed-point position starts the current transform")
    check([offset("keen::ecs::InteractionAttachmentGuest", field + ".id", 4) for field in
           ("lastHostEntityId", "lastHostRootEntityId")] == [0, 4], side + " attachment host and root")
    flags = {v["name"]: v["value"] for v in types["keen::actor::StateFlag"]["values"]}
    check(flags["HangGliding"] == 37 and flags["Dead"] == 7 and 0 <= flags["Sitting"] < 64,
          side + " gliding, dead and sitting states")


def run(side, path):
    tree = Tree(ROOT / "sigdb" / "symbols" / (side + ".json"))
    check(not tree.problems, side + " definition tree has no duplicate entries")
    image = Image(path)
    symbols, constants, features = Resolver(image, tree.doc).run()
    record = build_record(side, path)
    if record is not None and record.get("steam_build") in (27410843, 27410447):
        check_air_current(side, record, symbols)
    if record is None:
        print(f"NOTE {side}: sigdb has no build record of this exe; every rules feature must resolve", flush=True)
    off = {name for name, ok in (record or {"features": {}})["features"].items() if not ok}
    rules = {name: ok for name, ok in features.items() if name.startswith("rules.")}
    required = {"rules." + name for name in ("fly", "zone", "cursor", "cursor_occupied", "cursor_reported", "shroud", "glide",
                                             "glide_view", "glide_stick", "glide_steer", "costs", "dig", "flight", "noclip",
                                             "no_glider", "fall_speed", "tool_radius", "mine_any", "landing",
                                             "flight_pose", "flight_levitate", "flight_ranged")}
    if side == "client":
        required |= {"rules.healthbar_guard", "rules.camera_check", "rules.player_compass", "rules.player_nameplate",
                     "rules.player_near", "rules.player_near_extra"}
    check(required.issubset(rules), side + " defines every expected rules feature")
    for name, ok in rules.items():
        if name not in off:
            check(ok, side + " " + name + " resolves")
            continue
        need = [n for n in tree.doc["features"][name].get("symbols", []) if not symbols.get(n, {}).get("ok")]
        need += [n for n in tree.doc["features"][name].get("constants", []) if not constants.get(n, {}).get("ok")]
        check(not ok, f"{side} {name} is off, as the build record says (needs {', '.join(need) or '?'})")
    if record is not None:
        # The record is this build's offline resolve, kept as data: the rules names must still resolve to it. This is
        # what pins each build's addresses and layout values (the checks below compare code with code).
        for name in sorted(n for n in set(tree.doc["symbols"]) | set(symbols) if n.startswith("rules/")):
            r = symbols.get(name, {})
            check(record["symbols"].get(name) == (hex(r["rva"]) if r.get("ok") else None),
                  f"{side} {name} resolves as its build record says ({record['symbols'].get(name, 'missing')})")
        for name in sorted(n for n in set(tree.doc.get("constants", {})) | set(constants) if n.startswith("rules/")):
            r = constants.get(name, {})
            check(record["constants"].get(name) == (hex(r["value"]) if r.get("ok") else None),
                  f"{side} {name} resolves as its build record says ({record['constants'].get(name, 'missing')})")
        check(all(features.get(name) == ok for name, ok in record["features"].items() if name.startswith("rules.")),
              f"{side} every rules feature is on or off as its build record says")
    check(symbols["@rules/ShroudDrain.delta"]["ok"] and symbols["rules/StepDelta"]["ok"],
          side + " Shroud duration capture agrees with the glider's StepDelta")
    if needs(side, off, "rules.storage", "rules.costs"):
        check_storage(side, image, tree.doc, symbols, constants)
    check_time_scale(side, image, tree.doc, symbols)
    check_creative(side, image, tree.doc, symbols, off)
    if needs(side, off, "rules.flight"):
        check_character_flight(side, image, tree.doc, symbols, off)
        check_flight_rows(side, image, symbols, constants)
    if needs(side, off, "rules.noclip", "rules.flight"):
        check_noclip(side, image, tree.doc, symbols, constants)
    if needs(side, off, "rules.flight", "rules.flight_pose", "rules.flight_ranged"):
        check_flight_pose(side, image, tree.doc, symbols, constants)
    if needs(side, off, "rules.flight", "rules.flight_pose", "rules.flight_levitate"):
        check_flight_levitate(side, image, tree.doc, symbols, constants)
    if needs(side, off, "rules.landing"):
        check_landing(side, path, image, tree.doc, symbols, constants, features)
    check_boundaries(side, image, tree.doc, symbols, off)
    if needs(side, off, "rules.cursor", "rules.cursor_occupied"):
        check_cursor(side, image, tree.doc, symbols)
    if needs(side, off, "rules.cursor_reported"):
        check_cursor_reported(side, image, tree.doc, symbols, constants)
    if needs(side, off, "rules.cursor_occupied", "rules.cursor_reported"):
        check_cursor_failures(side, image, tree.doc, symbols, features)
    if needs(side, off, "rules.glide_stick", "rules.glide", "rules.glide_view"):
        check_glide_stick(side, image, tree.doc, symbols, constants, features)
    if needs(side, off, "rules.glide_steer"):
        check_glide_steer(side, image, tree.doc, symbols, constants, features)
    if needs(side, off, "rules.glide_turn", "rules.glide_dive"):
        check_glide_input(side, image, tree.doc, symbols, features)
    if needs(side, off, "rules.no_glider", "rules.fall_speed"):
        check_falls(side, image, tree.doc, symbols, constants, features)
    if needs(side, off, "rules.air_jumps"):
        check_air_jumps(side, image, tree.doc, symbols, constants, features)
    if needs(side, off, "rules.updrafts"):
        check_updrafts(side, image, tree.doc, symbols, constants, features)
        check_landing_roll(side, image, tree.doc, symbols, features)
    if needs(side, off, "rules.mine_any", "rules.dig"):
        check_tuning(side, image, tree.doc, symbols, constants, features)
    check_view_ranges(side, path, image, record, off)
    if side == "client" and needs(side, off, "rules.healthbar_guard", "rules.camera_check"):
        check_guard_failures(image, tree.doc, symbols, constants)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server", type=Path)
    parser.add_argument("--client", type=Path)
    args = parser.parse_args()
    if not args.server and not args.client:
        parser.error("give --server, --client or both")
    if args.server:
        run("server", args.server)
    if args.client:
        run("client", args.client)
    print("rules signatures: all checks passed")


if __name__ == "__main__":
    main()
