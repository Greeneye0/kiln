#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Read-only sigdb check for world.relevance_range (server & client exes).

Verifies that sigdb/symbols/server.d/world-relevance.json (inherited by client) resolves
world/RelevanceScalar, world/RelevanceAvx2, world/ObserverList, and every layout constant
uniquely on each supplied server and client executable, and that damaging any required
anchor or symbol turns world.relevance_range off cleanly (fail-closed) without disturbing
world/ObserverList itself.

Static input files only; never launches or modifies an executable.
"""
import argparse
import copy
from pathlib import Path
import sys

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools/sigport"))
from peimg import Image  # noqa: E402
from sigdb_check import Resolver  # noqa: E402
import sides  # noqa: E402

FEATURE = "world.relevance_range"
REQUIRED_SYMBOLS = ("world/ObserverList", "world/RelevanceScalar", "world/RelevanceAvx2")
REQUIRED_CONSTANTS = (
    "world/track.flags",
    "world/relmasks.pred_inv",
    "world/observers.count",
    "world/observers.entries",
    "world/observer.slot",
    "world/observer.pos_z",
    "world/observer.hot_x",
    "world/observer.hot_z",
    "world/observer.stride",
    "world/observer.normal_radius",
)


def resolve_feature(image: Image, doc: dict):
    symbols, constants, _ = Resolver(image, doc).run()
    assert FEATURE in doc["features"], f"missing feature {FEATURE}"
    feat = doc["features"][FEATURE]
    missing = [n for n in feat["symbols"] if not symbols.get(n, {}).get("ok")]
    missing += [n for n in feat["constants"] if not constants.get(n, {}).get("ok")]
    return symbols, constants, missing


def check_exe(side: str, path: Path) -> None:
    doc = sides.merged(ROOT / f"sigdb/symbols/{side}.json")
    # Build a small sub-doc with just world/ObserverList + world-relevance entries so fail-closed
    # checks run quickly without resolving unrelated symbols four times per exe.
    sub = {"format": 1, "side": side, "symbols": {}, "constants": {}, "features": {FEATURE: doc["features"][FEATURE]}}
    for k in (
        "world/ObserverList",
        "world/RelevanceScalar",
        "@world/RelevanceScalar.body",
        "@world/RelevanceScalar.entry",
        "@world/RelevanceScalar.stride",
        "world/RelevanceAvx2",
        "@world/ObserverList.radii",
    ):
        assert k in doc["symbols"], f"{side}: missing symbol def {k}"
        sub["symbols"][k] = doc["symbols"][k]
    for k in REQUIRED_CONSTANTS:
        assert k in doc["constants"], f"{side}: missing constant def {k}"
        sub["constants"][k] = doc["constants"][k]

    image = Image(path)
    symbols, constants, missing = resolve_feature(image, sub)
    assert not missing, (
        side,
        path.parent.name,
        missing,
        {n: constants.get(n, symbols.get(n)) for n in missing},
    )

    c = {k: constants[k]["value"] for k in REQUIRED_CONSTANTS}
    s = {k: symbols[k]["rva"] for k in REQUIRED_SYMBOLS}

    # Layout invariants checked by relevance_layout_ok().
    assert c["world/observer.stride"] >= 0x20, (side, c)
    assert 0 < c["world/observer.pos_z"] < c["world/observer.stride"], (side, c)
    assert 0 < c["world/observer.hot_x"] < c["world/observer.stride"], (side, c)
    assert c["world/observer.hot_x"] < c["world/observer.hot_z"] < c["world/observer.stride"], (side, c)
    assert c["world/observer.slot"] < c["world/observer.stride"], (side, c)
    assert c["world/observer.normal_radius"] + 4 <= c["world/observer.stride"], (side, c)
    assert c["world/observers.entries"] >= 4, (side, c)
    assert c["world/observers.count"] >= c["world/observers.entries"] + 16 * c["world/observer.stride"], (side, c)
    assert c["world/relmasks.pred_inv"] >= 2, (side, c)

    # Fail-closed checks: damaging RelevanceScalar, RelevanceAvx2, or ObserverList.radii turns FEATURE off
    # while leaving world/ObserverList intact.
    for victim in ("world/RelevanceScalar", "world/RelevanceAvx2", "@world/ObserverList.radii"):
        cut = copy.deepcopy(sub)
        cut["symbols"][victim] = {"find": [{"pattern": "CC CC CC CC CC CC CC CC CC CC CC CC CC CC CC CC"}]}
        csyms, _, cmissing = resolve_feature(image, cut)
        assert cmissing, (side, path.parent.name, victim, "feature stayed on when victim failed")
        assert csyms["world/ObserverList"]["ok"], (side, path.parent.name, victim, "broke world/ObserverList")

    print(
        f"ok  {side:6s} {path.parent.name}: scalar={s['world/RelevanceScalar']:#x} "
        f"avx2={s['world/RelevanceAvx2']:#x} obs={s['world/ObserverList']:#x} "
        f"flags={c['world/track.flags']:#x} stride={c['world/observer.stride']:#x} "
        f"normal_r={c['world/observer.normal_radius']:#x}"
    )


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--server", type=Path, action="append", default=[])
    ap.add_argument("--client", type=Path, action="append", default=[])
    args = ap.parse_args()
    if not args.server and not args.client:
        print("SKIP world.relevance_range sigdb check: supply --server and/or --client static exe copies")
        return 0
    for p in args.server:
        check_exe("server", p)
    for p in args.client:
        check_exe("client", p)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
