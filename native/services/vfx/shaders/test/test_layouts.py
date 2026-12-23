# SPDX-License-Identifier: MIT
"""Kiln's starter modules on the CPU harness for every binding layout of cook/bindings.json, and for a made-up layout that
moves slots: the modules kiln-vfxcook builds for a layout (`modules --layout`) run with the harness's buffers at that
layout's numbers and give the same particles and lights as the committed modules on the layout they were built for.

    KILN_VFXCOOK=<kiln-vfxcook> python3 native/services/vfx/shaders/test/test_layouts.py -v
    (native/services/vfx/tests/bindings_test.sh builds the tool and runs this)

What this cannot show: GPU behaviour, or the game's own pipeline creation on such a layout.
"""
import contextlib
import json
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[4]
sys.path.insert(0, str(HERE))
sys.path.insert(0, str(ROOT / "tools/kfc"))

import harness  # noqa: E402
from harness import LIGHTS, P, Entry, World, decal_block, emitter_block, light_block, sprite_block  # noqa: E402
from spvsim import Sim  # noqa: E402

DATA_FILE = ROOT / "native/services/vfx/cook/bindings.json"
DATA = json.loads(DATA_FILE.read_text())
BUILD = HERE.parent / "build"
COMMITTED = {n: (BUILD / f"{n}.spv").read_bytes() for n in ("kiln_emitter", "kiln_sprite", "kiln_light", "kiln_decal", "kiln_decal_grass")}
TOOL = os.environ.get("KILN_VFXCOOK")

# The harness's (set, binding) constants by the game's name of the binding: (module attribute, key in a dict attribute or None)
HARNESS = {
    "g_counterBuffer": ("COUNTERS", None),
    "g_update": ("UPDATE", None),
    "g_transparentInstanceUnlitUnshadedList": ("TRANSPARENT", 1),
    "g_transparentInstanceLitUnshadedList": ("TRANSPARENT", 2),
    "g_transparentInstanceLitShadedList": ("TRANSPARENT", 3),
    "g_transparentInstanceSortData": ("SORT", None),
    "g_pointLightList": ("LIGHTS", None),
    "g_pointLightSortData": ("LIGHT_SORT", None),
    "g_decalUnsortedList": ("DECALS", None),
    "g_decalSortData": ("DECAL_SORT", None),
    "g_detailScatterDecalList": ("GRASS", None),
    "g_detailScatterDecalSortData": ("GRASS_SORT", None),
    "g_emitterStates": ("EMITTERS", None),
    "g_vfxMeshes": ("MESHES", None),
    "g_chunkUpdate": ("CHUNKS", None),
    "g_instanceParameters": ("INSTANCES", None),
    "g_resourceDataBuffer": ("RESOURCE", None),
    "g_chunkStateDataBuffer": ("STATE", None),
}


def layout(data, h):
    return next(L for L in data["layouts"] if L["hash"] == h)


def slots(L):
    return {b["name"]: (s["set"], b["binding"]) for s in L["sets"] for b in s["bindings"]}


@contextlib.contextmanager
def harness_at(L):
    """The harness's buffers at layout L's numbers for the duration."""
    saved = {a: getattr(harness, a) for a, _ in HARNESS.values()}
    saved["TRANSPARENT"] = dict(harness.TRANSPARENT)
    try:
        for name, (attr, key) in HARNESS.items():
            sb = slots(L)[name]
            if key is None:
                setattr(harness, attr, sb)
            else:
                harness.TRANSPARENT[key] = sb
        yield
    finally:
        for a, v in saved.items():
            setattr(harness, a, v)


def built(h, data_file=None):
    """kiln-vfxcook's starter modules for layout h."""
    with tempfile.TemporaryDirectory() as d:
        args = [TOOL, "modules", "--layout", h, "--out", d] + (["--bindings", str(data_file)] if data_file else [])
        p = subprocess.run(args, capture_output=True, text=True)
        if p.returncode:
            raise AssertionError(f"kiln-vfxcook modules --layout {h}: {p.returncode}\n{p.stdout}\n{p.stderr}")
        rows = {r["name"]: r for r in json.loads(p.stdout)}
        return {n: (Path(d) / f"{n}.spv").read_bytes() for n in COMMITTED}, rows


def burst(mods, transparent_list=3):
    """A one-shot burst of sprites and a light, a few ticks: what each tick draws."""
    e, s, li = (Sim(mods[n]) for n in ("kiln_emitter", "kiln_sprite", "kiln_light"))
    w = World([Entry(e, depth=0, child=1, state_size=P["KE_STATE_SIZE"], params=emitter_block(duration=0.001, burst=12)),
               Entry(s, depth=1, parent=0, max_count=64, state_size=P["KS_STATE_SIZE"], params=sprite_block(life=(0.1, 0.1)))])
    out = []
    for _ in range(8):
        w.tick()
        w.check()
        out.append(w.draws(binding=transparent_list))
    lw = World([Entry(li, depth=0, state_size=P["KL_STATE_SIZE"], params=light_block(radius=5.0, brightness=3.0))], position=(1.0, 2.0, 3.0))
    lw.tick()
    out.append(bytes(lw.buf[harness.LIGHTS].data[:52]))
    dw = World([Entry(Sim(mods["kiln_decal"]), depth=0, state_size=P["KD_STATE_SIZE"], params=decal_block())], position=(1.0, 2.0, 3.0))
    dw.tick()
    out.append(bytes(dw.buf[harness.DECALS].data[:112]) + bytes(dw.buf[harness.DECAL_SORT].data[:8]))
    gw = World([Entry(Sim(mods["kiln_decal_grass"]), depth=0, state_size=P["KD_STATE_SIZE"], params=decal_block(flatten=0.5))], position=(1.0, 2.0, 3.0))
    gw.tick()
    out.append(bytes(gw.buf[harness.GRASS].data[:112]) + bytes(gw.buf[harness.GRASS_SORT].data[:8]))
    assert any(out[-1]), "the grass module wrote its record"
    return out


@unittest.skipUnless(TOOL, "KILN_VFXCOOK names a built kiln-vfxcook (tests/bindings_test.sh)")
class Layouts(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.made_for = layout(DATA, DATA["madeFor"])
        with harness_at(cls.made_for):
            cls.baseline = burst(COMMITTED)
        assert len(cls.baseline[0]) == 12, "the burst draws"

    def test_the_harness_is_the_layout_the_modules_were_built_for(self):
        self.assertEqual(LIGHTS, slots(self.made_for)["g_pointLightList"])
        for name, (attr, key) in HARNESS.items():
            v = getattr(harness, attr)
            self.assertEqual(v[key] if key is not None else v, slots(self.made_for)[name], name)

    def test_every_known_layout(self):
        # e69e178e (client 26430625) and f4783aed (27054636, 27063612): the committed modules, unchanged, run the same
        self.assertGreaterEqual(len(DATA["layouts"]), 2)
        for L in DATA["layouts"]:
            mods, rows = built(L["hash"])
            self.assertEqual(mods, COMMITTED, L["hash"])
            self.assertTrue(all(r["check"] == "ok" and r["moved"] == 0 for r in rows.values()), rows)
            with harness_at(L):
                self.assertEqual(burst(mods), self.baseline, L["hash"])

    def test_a_layout_that_moves_slots(self):
        # made up: one binding more at 5, so every slot from 9 on is one higher
        data = json.loads(DATA_FILE.read_text())
        moved = {"hash": "0badc0de", "count": data["layouts"][-1]["count"] + 1, "seen": "made up",
                 "sets": json.loads(json.dumps(self.made_for["sets"]))}
        for s in moved["sets"]:
            if s["set"] == 1:
                for b in s["bindings"]:
                    b["binding"] += 1 if b["binding"] >= 5 else 0
        data["layouts"].append(moved)
        with tempfile.TemporaryDirectory() as d:
            f = Path(d) / "bindings.json"
            f.write_text(json.dumps(data))
            mods, rows = built("0badc0de", f)
        for n in COMMITTED:
            self.assertNotEqual(mods[n], COMMITTED[n], n)
            self.assertEqual(len(mods[n]), len(COMMITTED[n]), n)
            self.assertEqual(rows[n]["check"], "ok")
            self.assertGreater(rows[n]["moved"], 0, n)
        with harness_at(moved):
            self.assertEqual(burst(mods), self.baseline, "the rebuilt modules on the moved layout")
            try:
                wrong = burst(COMMITTED)
            except Exception:  # noqa: BLE001: a fault is as good a proof as wrong output
                wrong = None
            self.assertNotEqual(wrong, self.baseline, "the committed modules would not work there")


if __name__ == "__main__":
    unittest.main()
