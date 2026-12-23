# SPDX-License-Identifier: MIT
"""The looks of one mesh read, bind and build it once (cook/reuse.py, steps.mesh_id), with the same files and report as when each step starts from the
files. Made-up game (tests/fakegame.py).

    python3 -m unittest discover -s tools/modelcook/tests -p test_mesh_once.py -v
"""
import json
import shutil
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
sys.path.insert(0, str(HERE.parent))

import fakegame as F  # noqa: E402
from cook import recipe as R  # noqa: E402

GUIDS = [f"{n:08x}-0000-4000-8000-{n:012x}" for n in range(0xa0, 0xb0)]
SWORD, CUBES, GOLEM = "src/sword.gltf", "src/cubes.gltf", "src/golem.glb"
BLOCKS = {"format": 1, "materials": {"steel": {}, "brass": {"kind": "cloth"}}}


def look(stem, gltf=SWORD, guid=None, **more):
    st = {"op": "model", "gltf": gltf, "base": "model", "stem": stem}
    st.update({"guid": guid} if guid else {"guid": "@model", "mode": "override"})
    st.update(more)
    return st


def golem(stem, **more):
    return {"op": "model", "gltf": GOLEM, "skeleton": "golem", "material": F.MATERIAL, "name": stem, "stem": stem, **more}


# three looks of the sword, a mesh of its own, two looks of a skinned golem, and a step that makes no model between them
STEPS = [look("a"), look("b", guid=GUIDS[0], material="steel"), golem("g1"), {"op": "visual", "base": "visual", "model": F.NEW_MODEL, "guid": F.NEW_VISUAL, "stem": "v"},
         look("c", guid=GUIDS[1], material="brass"), look("d", CUBES, GUIDS[2]), golem("g2", material="steel"),
         {"tool": "animcook", "op": "skeleton", "name": "golem", "gltf": GOLEM}]
MODELS, MESHES = 6, 3


def snapshot(mod):
    """Every file a cook writes, by its path in the mod."""
    return {f.relative_to(mod).as_posix(): f.read_bytes() for top in ("assets", "blocks") for f in sorted((mod / top).rglob("*")) if f.is_file()}


class Base(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory()
        cls.root = Path(cls.tmp.name)
        cls.t = F.types()
        cls.k = F.build(cls.root / "client", "client", cls.t, kiln_out=cls.root / "out")

    @classmethod
    def tearDownClass(cls):
        cls.k.close()
        cls.tmp.cleanup()

    def mod(self, steps=STEPS):
        """The same mod folder each time, made anew: a report says where its recipe is."""
        d = self.root / "mod"
        shutil.rmtree(d, ignore_errors=True)
        r = F.write_mod(d, dict(F.RECIPE, steps=steps))
        F.cube_sword.write(r.parent / CUBES, "cubes")
        (d / "blocks").mkdir()
        (d / "blocks" / "m.json").write_text(json.dumps(BLOCKS))
        return r, d

    def cook(self, steps=STEPS, **kw):
        r, mod = self.mod(steps)
        report = R.run(r, self.k, self.t, update_manifest=True, **kw)
        self.assertTrue(report["ok"], json.dumps(report, indent=1)[:3000])
        return report, snapshot(mod)

class OneMeshOnce(Base):
    def reads(self):
        return mock.patch.object(R.S.gltf, "read", wraps=R.S.gltf.read)

    def test_looks_of_one_mesh_read_and_build_it_once(self):
        with self.reads() as read, mock.patch.object(R.S.RM, "build", wraps=R.S.RM.build) as build:
            shared = self.cook()
        self.assertEqual((read.call_count, build.call_count), (MESHES, MESHES))
        with self.reads() as read, mock.patch.object(R.S, "mesh_id", side_effect=lambda *a, **kw: object()):
            each = self.cook()
        self.assertEqual(read.call_count, MODELS)
        self.assertEqual(shared[1], each[1])
        self.assertEqual(shared[0], each[0])

    def test_what_differs_between_looks_is_their_own(self):
        report, _ = self.cook()
        by = {s["bin"]: s for s in report["steps"] if s["op"] == "model"}
        self.assertEqual(len({by[f"cooked/{x}.bin"]["materials"][0]["material"] for x in "abc"}), 3)
        self.assertEqual(by["cooked/a.bin"]["content_hash"], by["cooked/c.bin"]["content_hash"])

    def test_a_mesh_is_let_go_after_its_last_look(self):
        kept = []
        used = R.RU.Shared.used

        def note(shared, mesh):
            used(shared, mesh)
            kept.append(len(shared.meshes))

        with mock.patch.object(R.RU.Shared, "used", note):
            self.cook()
        self.assertEqual(kept[-1], 0)
        self.assertLessEqual(max(kept), 2)


if __name__ == "__main__":
    unittest.main()
