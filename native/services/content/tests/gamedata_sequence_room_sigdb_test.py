#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Verify the action sequence map the sequence room grows, on supplied, read-only game images.

The whole side's definitions are resolved, as the core does: the new feature, its offsets against the perk map's (the
same constants vote), and that losing a new pattern takes down the new feature alone.
"""

import argparse
import copy
import sys
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools/sigport"))

from peimg import Image  # noqa: E402
from sigdb_check import Resolver  # noqa: E402
import sides  # noqa: E402

FEATURE = "gamedata.sequence_map_layout"
PERKS = ["gamedata.perk_map_layout", "gamedata.perk_map_free"]
NEW_PROBES = [
    "@gamedata/SequenceRegistryLoad.create",
    "@gamedata/SequenceMapCreate.entry",
    "@gamedata/SequenceMapCreate.arrays",
    "@gamedata/SequenceMapDestroy.body",
]
NEW_NAMES = NEW_PROBES + ["gamedata/SequenceMapCreate", "gamedata/SequenceMapDestroy", "gamedata/seqreg.map"]


def resolve(image, doc):
    symbols, constants, features = Resolver(image, copy.deepcopy(doc)).run()
    return symbols, constants, features


def check(path, side, doc):
    image = Image(path)
    symbols, constants, features = resolve(image, doc)
    wanted = doc["features"][FEATURE]
    missing = [n for n in wanted["symbols"] if not symbols.get(n, {}).get("ok")]
    missing += [n for n in wanted["constants"] if not constants.get(n, {}).get("ok")]
    assert features[FEATURE] and not missing, (path, missing, {n: constants.get(n, symbols.get(n)) for n in missing})
    assert all(features[p] for p in PERKS), (path, {p: features[p] for p in PERKS})
    c = {n: constants[n]["value"] for n in wanted["constants"]}
    # the header Kiln reads (content/hmap.*): bits, keys, values, then the limit right before the count
    assert [c[f"gamedata/perkmap.{f}"] for f in ("bits", "keys", "values", "limit")] == [0x08, 0x28, 0x40, 0x50], (path, c)
    at = c["gamedata/seqreg.map"]
    assert at > 0 and at % 8 == 0, (path, at)
    rvas = {n: symbols[n]["rva"] for n in ("gamedata/SequenceMapCreate", "gamedata/SequenceMapDestroy",
                                           "gamedata/PerkMapCreate", "gamedata/PerkMapDestroy")}

    for probe in NEW_PROBES:
        cut = copy.deepcopy(doc)
        del cut["symbols"][probe]
        _, _, after = resolve(image, cut)
        assert not after[FEATURE] and all(after[p] for p in PERKS), (path, probe, after[FEATURE])

    print(
        f"{path.parent.name}: side={side} seqreg.map={at:#x} "
        f"create={rvas['gamedata/SequenceMapCreate']:#x} (perk {rvas['gamedata/PerkMapCreate']:#x}) "
        f"destroy={rvas['gamedata/SequenceMapDestroy']:#x} (perk {rvas['gamedata/PerkMapDestroy']:#x})"
    )


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--client", type=Path, action="append", default=[])
    parser.add_argument("--server", type=Path, action="append", default=[])
    args = parser.parse_args()
    if not args.client and not args.server:
        parser.error("supply at least one --client or --server image")
    for side, paths in (("client", args.client), ("server", args.server)):
        if not paths:
            continue
        doc = sides.merged(ROOT / f"sigdb/symbols/{side}.json")
        users = {n: {f for f, d in doc["features"].items() if n in d.get("symbols", []) + d.get("constants", [])} for n in NEW_NAMES}
        assert all(u == {FEATURE} for u in users.values()), (side, users)
        for p in paths:
            check(p, side, doc)


if __name__ == "__main__":
    main()
