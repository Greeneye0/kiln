#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Read-only sigdb check for world.travel_rules, world.travel_rules.glide, world.travel_casts and world.teleport_wait
(server & client exes).

Verifies that sigdb/symbols/server.d/world-travel.json (read by the client too) resolves on each supplied executable,
that the gate is the instruction after the player system's call of players/TravelRefusal and reads the answer byte at
world/travel.mask, that the state test follows a call of combat/ActorStateTest, that the casts' three places are the
request's compare, the started action and the end of a player's pass, in that order around the gate, and that damaging a
place turns its feature off (fail-closed). A build whose world/PlayerSystem does not resolve keeps the first three off.

The landing wait: the hold is in the game's teleport apply step, on the ground-search flag's test; the target is read from
the frame slots the two conversions read, and the step's own "next traveller" call is where a held one goes. All three lie
in that order in world/GuardedTeleportUpdate.

Static input files only; never launches or modifies an executable.
"""
import argparse
import copy
import json
import re
import struct
from pathlib import Path
import sys

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools/sigport"))
from peimg import Image  # noqa: E402
from sigdb_check import Resolver  # noqa: E402
import sides  # noqa: E402

TRAVEL = "world.travel_rules"
GLIDE = "world.travel_rules.glide"
CASTS = "world.travel_casts"
WAIT = "world.teleport_wait"
FEATURES = (TRAVEL, GLIDE, CASTS, WAIT)
NEWEST = ("27410447", "27410843")  # where all must be on


def closure(doc: dict) -> dict:
    """The part of the symbol database the features rest on."""
    want = {s for f in FEATURES for s in doc["features"][f]["symbols"]}
    consts = {c for f in FEATURES for c in doc["features"][f]["constants"]}
    text = {k: json.dumps(v) for k, v in doc["symbols"].items()}
    while True:
        more = set(want)
        for k, t in text.items():
            # a name's own anchors, the places a constant is captured at, and the places a wanted function's call is
            if any(k.startswith(f"@{w}.") or "{%s:rel32}" % w in t for w in want) or any("{%s:" % c in t for c in consts):
                more.add(k)
        for k in want & text.keys():
            more |= {n for n in re.findall(r"\{([\w./@]+):rel32\}", text[k]) if n in text}
            more |= {n for n in re.findall(r'"([\w./@]+)"', text[k]) if n in text}
        if more == want:
            break
        want = more
    return {"format": 1, "side": doc["side"],
            "symbols": {k: v for k, v in doc["symbols"].items() if k in want},
            "constants": {k: v for k, v in doc.get("constants", {}).items() if k in consts},
            "features": {f: doc["features"][f] for f in FEATURES}}


def resolve(image: Image, doc: dict):
    symbols, constants, _ = Resolver(image, doc).run()
    off = {}
    for f, feat in doc["features"].items():
        missing = [n for n in feat["symbols"] if not symbols.get(n, {}).get("ok")]
        missing += [n for n in feat["constants"] if not constants.get(n, {}).get("ok")]
        if missing:
            off[f] = missing
    return symbols, constants, off


def call_target(img: bytes, at: int):
    """The target of the 5-byte call that ends at rva `at`."""
    if img[at - 5] != 0xE8:
        return None
    return at + struct.unpack_from("<i", img, at - 4)[0]


def check_wait(side: str, name: str, image, sub: dict, symbols: dict, constants: dict) -> None:
    img = image.img
    apply = symbols["world/GuardedTeleportUpdate"]["rva"]
    hold = symbols["world/TeleportApplyHold"]["rva"]
    target = symbols["world/TeleportApplyTarget"]["rva"]
    nxt = symbols["world/TeleportApplyNext"]["rva"]
    component = constants["world/teleport_wait.component"]["value"]
    x, z = constants["world/teleport_wait.x"]["value"], constants["world/teleport_wait.z"]["value"]
    # the hold comes after the target is used (the destination is loading by then) and before the next traveller
    assert apply < target < hold < nxt < apply + 0x2000, (side, name, hex(apply), hex(target), hex(hold), hex(nxt))
    assert img[hold:hold + 3] == b"\x48\x8b\x85" and struct.unpack_from("<i", img, hold + 3)[0] == component, (side, name)
    assert img[hold + 7:hold + 11] == bytes.fromhex("80784900"), (side, name)         # cmp byte [rax+0x49], 0
    assert img[nxt:nxt + 6] == bytes.fromhex("41b8b0010000"), (side, name)            # mov r8d, 0x1b0 (the entity's next)
    assert z == x + 16, (side, name, x, z)  # three 32.32 fixed values, 8 bytes each

    for victim in ("world/TeleportApplyHold", "world/TeleportApplyTarget", "world/TeleportApplyNext"):
        cut = copy.deepcopy(sub)
        cut["symbols"][victim] = {"find": [{"pattern": "CC CC CC CC CC CC CC CC CC CC CC CC CC CC CC CC"}]}
        _, _, off = resolve(image, cut)
        assert WAIT in off, (side, name, victim, off)
    print(f"ok  {side:6s} {name}: wait hold={hold:#x} target={target:#x} next={nxt:#x} x={x:#x} z={z:#x}")


def check_exe(side: str, path: Path) -> None:
    sub = closure(sides.merged(ROOT / f"sigdb/symbols/{side}.json"))
    image = Image(path)
    symbols, constants, off = resolve(image, sub)
    name = path.parent.name
    if WAIT in off:
        assert not any(b in name for b in NEWEST), (side, name, off[WAIT])
        print(f"ok  {side:6s} {name}: the landing wait is off here")
    else:
        check_wait(side, name, image, sub, symbols, constants)
    if not symbols.get("world/PlayerSystem", {}).get("ok"):
        assert not any(b in name for b in NEWEST), (side, name, "world/PlayerSystem")
        assert TRAVEL in off and CASTS in off, (side, name)
        print(f"ok  {side:6s} {name}: off, world/PlayerSystem does not resolve here")
        return
    assert not set(off) - {WAIT}, (side, name, off)

    img = image.img
    system = symbols["world/PlayerSystem"]["rva"]
    check = symbols["players/TravelRefusal"]["rva"]
    state_test = symbols["combat/ActorStateTest"]["rva"]
    gate = symbols["world/TravelGateRet"]["rva"]
    start = symbols["world/TravelStateTest"]["rva"]
    mask = constants["world/travel.mask"]["value"]
    actor = constants["world/travel.actor"]["value"]

    # the gate: right after the player system's call of the check, comparing the answer byte with 0
    assert 0 < gate - system < 0x2000, (side, name, hex(gate), hex(system))
    assert call_target(img, gate) == check, (side, name, hex(gate))
    assert img[gate:gate + 2] == b"\x80\xbd" and img[gate + 6] == 0, (side, name, img[gate:gate + 7].hex())
    assert struct.unpack_from("<i", img, gate + 2)[0] == mask, (side, name, hex(mask))
    # the state test: test al, al after actorStateTest(actor, 11) with the actor from its frame slot
    assert 0 < start - system < 0x2000 and start < gate, (side, name, hex(start))
    assert call_target(img, start) == state_test, (side, name, hex(start))
    assert img[start:start + 2] == b"\x84\xc0", (side, name, img[start:start + 2].hex())
    assert img[start - 17:start - 14] == b"\x48\x8b\x85", (side, name)
    assert struct.unpack_from("<i", img, start - 14)[0] == actor, (side, name, hex(actor))
    assert img[start - 10:start - 8] == b"\xb2\x0b", (side, name)

    # the casts: the request is compared before the gate, the action starts after it, and every pass ends after both
    ask = symbols["world/TravelAsk"]["rva"]
    started = symbols["world/TravelStarted"]["rva"]
    done = symbols["world/TravelPassEnd"]["rva"]
    ctx = constants["world/travel.ctx"]["value"]
    assert system < ask < gate < started < done < system + 0x2000, (side, name, hex(ask), hex(started), hex(done))
    assert img[ask:ask + 6] == bytes.fromhex("39877c010000"), (side, name, img[ask:ask + 6].hex())  # cmp [rdi+0x17c], eax
    assert img[ask - 4:ask] == bytes.fromhex("418b4554"), (side, name)                                # mov eax, [r13+0x54]
    assert img[started:started + 7] == bytes.fromhex("0fb68f78010000"), (side, name)                  # movzx ecx, [rdi+0x178]
    assert img[done:done + 3] == b"\x48\x8b\x9d" and struct.unpack_from("<i", img, done + 3)[0] == ctx, (side, name)

    # fail-closed: each damaged place turns off what rests on it, and only that
    # (world/travel.ctx has three captures, so losing one of them turns nothing off)
    for victim, gone, stays in (("world/TravelGateRet", TRAVEL, GLIDE),
                                ("world/TravelStateTest", GLIDE, TRAVEL), ("world/TravelAsk", CASTS, TRAVEL),
                                ("world/TravelStarted", CASTS, TRAVEL), ("world/TravelPassEnd", CASTS, TRAVEL)):
        cut = copy.deepcopy(sub)
        cut["symbols"][victim] = {"find": [{"pattern": "CC CC CC CC CC CC CC CC CC CC CC CC CC CC CC CC"}]}
        _, _, coff = resolve(image, cut)
        assert gone in coff and stays not in coff, (side, name, victim, coff)

    print(f"ok  {side:6s} {name}: gate={gate:#x} start={start:#x} mask={mask:#x} actor={actor:#x} ctx={ctx:#x} "
          f"ask={ask:#x} started={started:#x} end={done:#x}")


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--server", type=Path, action="append", default=[])
    ap.add_argument("--client", type=Path, action="append", default=[])
    args = ap.parse_args()
    if not args.server and not args.client:
        print("SKIP world.travel sigdb check: supply --server and/or --client static exe copies")
        return 0
    for p in args.server:
        check_exe("server", p)
    for p in args.client:
        check_exe("client", p)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
