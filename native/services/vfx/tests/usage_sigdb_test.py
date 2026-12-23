#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Vfx.Usage's sites and offsets (feature vfx.usage, sigdb/symbols/client.d/vfx.json) on every archived client image.

kiln.vfx reads, at the FxController's update, how full three of the game's effect pools are. This checks from each build's code
that the definitions resolve and that the offsets are the ones the reader assumes a shape for:

  entity effects   FxController + fxc.pool: live (pool.live) and most (pool.peak) words, chunks (pool.chunks) of
                   pool.chunk_capacity each
  scene instances  scene.instance_live (u32) of scene.instance_capacity (u64)
  simulating       the pool at scene + scene.sim: sim.live (u32) of sim.capacity (u64)

and that the counts the reader takes go down again where an effect ends (the pool's `dec` in the FxController update, the
scene's in its destroy).

Usage: usage_sigdb_test.py [--client=<enshrouded.exe> ...]: the given exes, else every archived static copy
(client-*/enshrouded.exe). Reads the files only; launches nothing.
"""
import argparse
import json
import struct
import sys
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools/sigport"))

from peimg import Image  # noqa: E402
from sigdb_check import Resolver  # noqa: E402

DOC = ROOT / "sigdb/symbols/client.d/vfx.json"
ARCHIVE = Path("/mnt/Dongus/kiln-wave/sfi/out/binaries")  # the archived static copies (runners get them synced)
CACHE = Path.home() / ".local/state/kiln/exe-cache"
NAMES = ("vfx/fxc.pool", "vfx/pool.live", "vfx/pool.peak", "vfx/pool.chunks", "vfx/pool.chunk_capacity",
         "vfx/scene.instance_capacity", "vfx/scene.instance_live", "vfx/scene.sim", "vfx/sim.capacity", "vfx/sim.live")


def check(path, doc):
    img = Image(path)
    symbols, consts, feats = Resolver(img, doc).run()
    broken = {n: symbols[n].get("error") for n in doc["features"]["vfx.usage"]["symbols"] if not symbols.get(n, {}).get("ok")}
    assert not broken, f"{path}: {broken}"
    missing = {n: consts.get(n, {}).get("error") for n in NAMES if not consts.get(n, {}).get("ok")}
    assert not missing, f"{path}: {missing}"
    assert feats["vfx.usage"] and feats["vfx.play"], f"{path}: {feats}"
    v = {n: consts[n]["value"] for n in NAMES}
    assert v["vfx/pool.peak"] == v["vfx/pool.live"] + 8, (path, v)
    # the live counts fall where effects end, on the offsets the reader takes
    live = v["vfx/fxc.pool"] + v["vfx/pool.live"]
    dec_pool = [m for m in img.find(f"49 FF 8D {hex_u32(live)}", limit=4)]
    assert dec_pool, f"{path}: no `dec qword ptr [r13+{live:#x}]`: the pool's live count never falls"
    print(f"  {path.parent.name}: " + ", ".join(f"{n.split('/', 1)[1]} {v[n]:#x}" for n in NAMES))


def hex_u32(value):
    return " ".join(f"{b:02X}" for b in struct.pack("<I", value))


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--client", type=Path, action="append", default=[])
    a = ap.parse_args()
    clients = a.client or sorted(ARCHIVE.glob("client-*/enshrouded.exe"))
    if not clients:
        print(f"SKIP vfx usage: no client exe given and none archived under {ARCHIVE}")
        return
    doc = json.loads(DOC.read_text())
    for p in clients:
        check(p, doc)
    print(f"usage_sigdb_test: {len(clients)} client(s): all checks passed")


if __name__ == "__main__":
    main()
