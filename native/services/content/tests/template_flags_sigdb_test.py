#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Verify RegisterTemplateInfo's template replication-flag offsets (farCulling, omitTransformReplication, alwaysRelevant)
on supplied, read-only game images."""

import argparse
import copy
import json
import sys
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools/sigport"))

from peimg import Image  # noqa: E402
from sigdb_check import Resolver  # noqa: E402
import sides  # noqa: E402

FEATURE = "gamedata.template_flags"

NEW_PROBES = [
    "@gamedata/RegisterTemplateInfo.flags",
]

NEW_CONSTANTS = [
    "gamedata/tinfo.always_relevant",
    "gamedata/tinfo.far_culling",
    "gamedata/tinfo.omit_transform",
    "gamedata/tmplres.far_culling",
    "gamedata/tmplres.omit_transform",
]

OLDER_CONSTANTS = [
    "gamedata/tmpl.array",
    "gamedata/tarr.cap",
    "gamedata/tarr.count",
    "gamedata/tinfo.size",
]


def layout_holds(c):
    """The layout invariants template_flags::Layout::valid enforces."""
    assert c["gamedata/tinfo.size"] == 0xA8, c
    assert c["gamedata/tinfo.always_relevant"] == 0xA4, c
    assert c["gamedata/tinfo.far_culling"] == 0xA5, c
    assert c["gamedata/tinfo.omit_transform"] == 0xA7, c
    assert c["gamedata/tmplres.far_culling"] == 0x0A, c
    assert c["gamedata/tmplres.omit_transform"] == 0x0B, c


def resolve(image, doc):
    symbols, constants, _ = Resolver(image, doc).run()
    assert FEATURE in doc["features"], f"missing feature {FEATURE}"
    feature = doc["features"][FEATURE]
    missing = [n for n in feature["symbols"] if not symbols.get(n, {}).get("ok")]
    missing += [n for n in feature["constants"] if n != "world.storage" and not constants.get(n, {}).get("ok")]
    return symbols, constants, missing


def check(path, side, doc):
    image = Image(path)
    symbols, constants, missing = resolve(image, doc)
    assert not missing, (path.name, missing, {n: constants.get(n, symbols.get(n)) for n in missing})
    c = {name: row["value"] for name, row in constants.items() if row.get("ok")}
    layout_holds(c)

    merged = sides.merged(ROOT / f"sigdb/symbols/{side}.json")
    assert "world.storage" in merged["constants"], side
    for name in NEW_PROBES + NEW_CONSTANTS:
        users = {f for f, d in merged["features"].items() if name in d.get("symbols", []) + d.get("constants", [])}
        assert users == {FEATURE}, (side, name, users)

    for probe in NEW_PROBES:
        cut = copy.deepcopy(doc)
        del cut["symbols"][probe]
        cut_symbols, cut_constants, cut_missing = resolve(image, cut)
        assert cut_missing, (side, probe)
        assert cut_symbols["gamedata/RegisterTemplateInfo"]["ok"], (side, probe)
        assert all(cut_constants[k]["ok"] for k in OLDER_CONSTANTS), (side, probe)

    print(
        f"{path.parent.name}: side={side} always={c['gamedata/tinfo.always_relevant']:#x} "
        f"far={c['gamedata/tinfo.far_culling']:#x} omit={c['gamedata/tinfo.omit_transform']:#x} "
        f"res_far={c['gamedata/tmplres.far_culling']:#x} res_omit={c['gamedata/tmplres.omit_transform']:#x}"
    )


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--client", type=Path, action="append", default=[])
    parser.add_argument("--server", type=Path, action="append", default=[])
    args = parser.parse_args()
    if not args.client and not args.server:
        parser.error("supply at least one --client or --server image")
    client_doc = json.loads((ROOT / "sigdb/symbols/client.d/gamedata.json").read_text())
    server_doc = json.loads((ROOT / "sigdb/symbols/server.d/gamedata.json").read_text())
    for p in args.client:
        check(p, "client", client_doc)
    for p in args.server:
        check(p, "server", server_doc)


if __name__ == "__main__":
    main()
