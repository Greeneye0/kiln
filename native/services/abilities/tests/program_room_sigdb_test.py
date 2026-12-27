#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Verify the effect program map the program room grows, on supplied, read-only game images.

Resolves the new feature with the perk map's two (whose game functions Kiln calls for this map), checks the offsets
against the ones getProgram reads, that both registries' create and destroy are the same code, and that losing a new
pattern takes down the new feature alone. Only the names these features need are resolved, one process per image.
"""

import argparse
import copy
import sys
from concurrent.futures import ProcessPoolExecutor
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools/sigport"))

from peimg import Image  # noqa: E402
from sigdb_check import Resolver  # noqa: E402
import sides  # noqa: E402

FEATURE = "abilities.program_map_layout"
OTHERS = ["gamedata.perk_map_layout", "gamedata.perk_map_free", "abilities.programs"]
NEW_PROBES = [
    "@abilities/ProgramRegistryLoad.create",
    "@abilities/ProgramMapCreate.entry",
    "@abilities/ProgramMapCreate.arrays",
    "@abilities/ProgramMapDestroy.body",
]
NEW_NAMES = NEW_PROBES + ["abilities/ProgramMapCreate", "abilities/ProgramMapDestroy", "abilities/progreg.map"]


def trimmed(doc):
    """The doc with the four features only: their symbols, what those are captured by or scoped to, their constants."""
    keep, todo = set(), []
    for f in [FEATURE] + OTHERS:
        todo += doc["features"][f]["symbols"] + doc["features"][f]["constants"]
    while todo:
        n = todo.pop()
        if n in keep:
            continue
        keep.add(n)
        for name, d in doc["symbols"].items():
            if "{%s:" % n in str(d):
                todo.append(name)
        for how in doc["symbols"].get(n, {}).get("find", []):
            if "scope" in how:
                todo.append(how["scope"]["symbol"])
    out = {k: v for k, v in doc.items() if k not in ("symbols", "constants", "features")}
    out["symbols"] = {n: d for n, d in doc["symbols"].items() if n in keep}
    held = {c for c in doc["constants"] if any("{%s:" % c in str(d) for d in out["symbols"].values())}
    out["constants"] = {n: d for n, d in doc["constants"].items() if n in keep or n in held}
    out["features"] = {f: doc["features"][f] for f in [FEATURE] + OTHERS}
    return out


def same_code(image, a, b, size):
    """The two bodies byte for byte, call targets aside (a relative call names its own registry's copy)."""
    x, y = bytearray(image.img[a:a + size]), bytearray(image.img[b:b + size])
    i = 0
    while i < size:
        if x[i] == y[i] == 0xE8 and i + 5 <= size:
            x[i + 1:i + 5] = y[i + 1:i + 5] = b"\0\0\0\0"
            i += 5
        else:
            i += 1
    return x == y


def check(path, side):
    doc = trimmed(sides.merged(ROOT / f"sigdb/symbols/{side}.json"))
    image = Image(path)
    symbols, constants, features = Resolver(image, copy.deepcopy(doc)).run()
    wanted = doc["features"][FEATURE]
    missing = [n for n in wanted["symbols"] if not symbols.get(n, {}).get("ok")]
    missing += [n for n in wanted["constants"] if not constants.get(n, {}).get("ok")]
    assert features[FEATURE] and not missing, (path, missing, {n: constants.get(n, symbols.get(n)) for n in missing})
    assert all(features[f] for f in OTHERS), (path, {f: features[f] for f in OTHERS})
    c = {n: d["value"] for n, d in constants.items() if d.get("ok")}
    at = c["abilities/progreg.map"]
    # the header the create writes is the one getProgram reads: bits, slots after them, keys, values, the count last
    assert [c[f"gamedata/perkmap.{f}"] for f in ("bits", "keys", "values", "limit")] == [0x08, 0x28, 0x40, 0x50], (path, c)
    assert [c[f"abilities/programs.{f}"] - at for f in ("bits", "cap", "keys", "values", "count")] == [0x08, 0x10, 0x28, 0x40, 0x54], (path, c)
    rva = {n: symbols[n]["rva"] for n in ("abilities/ProgramMapCreate", "abilities/ProgramMapDestroy", "gamedata/PerkMapCreate", "gamedata/PerkMapDestroy")}
    assert same_code(image, rva["abilities/ProgramMapCreate"], rva["gamedata/PerkMapCreate"], 0x20B), (path, "create")
    assert same_code(image, rva["abilities/ProgramMapDestroy"], rva["gamedata/PerkMapDestroy"], 0x90), (path, "destroy")
    for probe in NEW_PROBES:
        cut = copy.deepcopy(doc)
        del cut["symbols"][probe]
        after = Resolver(image, cut).run()[2]
        assert not after[FEATURE] and all(after[f] for f in OTHERS), (path, probe, after)
    # If the program map changes, only its own growth may go off. Exercise a changed operand
    # in the image in memory, with the original perk map and all other signatures untouched.
    destroy = rva["abilities/ProgramMapDestroy"]
    keys = image.img.index(bytes.fromhex("48 8B 53 28"), destroy, destroy + 0x90) + 3
    shifted = copy.copy(image)
    shifted.img = image.img[:keys] + b"\x30" + image.img[keys + 1:]
    after = Resolver(shifted, copy.deepcopy(doc)).run()[2]
    assert not after[FEATURE] and all(after[f] for f in OTHERS), (path, "program keys moved", after)
    return (f"{Path(path).parent.name}: side={side} progreg.map={at:#x} create={rva['abilities/ProgramMapCreate']:#x} "
            f"(perk {rva['gamedata/PerkMapCreate']:#x}) destroy={rva['abilities/ProgramMapDestroy']:#x} (perk {rva['gamedata/PerkMapDestroy']:#x})")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--client", type=Path, action="append", default=[])
    parser.add_argument("--server", type=Path, action="append", default=[])
    parser.add_argument("--jobs", type=int, default=4)
    args = parser.parse_args()
    if not args.client and not args.server:
        parser.error("supply at least one --client or --server image")
    for side in ("client", "server"):
        doc = sides.merged(ROOT / f"sigdb/symbols/{side}.json")
        users = {n: {f for f, d in doc["features"].items() if n in d.get("symbols", []) + d.get("constants", [])} for n in NEW_NAMES}
        assert all(u == {FEATURE} for u in users.values()), (side, users)
    with ProcessPoolExecutor(args.jobs) as pool:
        for line in [pool.submit(check, p, s) for s, ps in (("client", args.client), ("server", args.server)) for p in ps]:
            print(line.result(), flush=True)


if __name__ == "__main__":
    main()
