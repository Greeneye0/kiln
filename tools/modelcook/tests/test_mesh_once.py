# SPDX-License-Identifier: MIT
"""The looks of one mesh read, bind and build it once (cook/reuse.py, steps.mesh_id), with the same files and report as when each step starts from the
files. Made-up game (tests/fakegame.py).

    python3 -m unittest discover -s tools/modelcook/tests -p test_mesh_once.py -v
"""
import inspect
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
    def test_external_buffers_bounds_the_read_by_the_file(self):
        from cook import gltf
        path = self.root / "tiny.glb"
        path.write_bytes(b"glTF" + bytes(8) + b"\xff" * 4 + b"JSON{}")
        with path.open("rb") as source:
            reader = mock.Mock(wraps=source)
            reader.__enter__ = mock.Mock(return_value=reader)
            reader.__exit__ = mock.Mock(return_value=False)
            read = reader.read
            def bounded(n=-1):
                self.assertLessEqual(n, path.stat().st_size)
                return read(n)
            reader.read = bounded
            with mock.patch.object(gltf, "open", return_value=reader, create=True):
                self.assertEqual(gltf.external_buffers(self.root, path.name), [])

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

    def test_faces_that_point_away_are_a_warning(self):
        """Hairs with a lit back cook without a word; a model turned inside out cooks too, and each of its looks says so."""
        read = R.S.gltf.read

        def changed(how):
            def f(path, *a, **kw):
                doc = read(path, *a, **kw)
                for p in doc["primitives"]:
                    p["indices"] = how(p["indices"], [i for k in range(0, len(p["indices"]), 3) for i in (p["indices"][k], p["indices"][k + 2], p["indices"][k + 1])])
                return doc
            return mock.patch.object(R.S.gltf, "read", f)
        steps = [look("a"), look("b", guid=GUIDS[0], material="steel")]
        with changed(lambda front, back: list(front) + back):
            hairs, _ = self.cook(steps)
        with changed(lambda front, back: back):
            inside_out, _ = self.cook(steps)
        said = [[w for w in s["warnings"] if "point away from their normals" in w] for r in (hairs, inside_out) for s in r["steps"]]
        self.assertEqual([len(w) for w in said], [0, 0, 1, 1])
        self.assertTrue(said[2][0].startswith("100% of the faces"), said[2])

    def test_steps_that_look_alike_but_are_not_one_mesh(self):
        """Every input of steps.model that the vertex data, or what is checked and reported about them, follows from."""
        S = R.S

        def target(**more):
            m = [[1.0, 0.0, 0.0, 0.0], [0.0, 1.0, 0.0, 0.0], [0.0, 0.0, 1.0, 0.0]]
            return S.SK.Target(**dict(dict(guid=GUIDS[0], names=["a", "b"], bind=[m, m], source="gltf", parents=[None, 0]), **more))

        moved = [[1.0, 0.0, 0.0, 0.5], [0.0, 1.0, 0.0, 0.0], [0.0, 0.0, 1.0, 0.0]]
        cases = [dict(), dict(gltf_files=["b.glb"]), dict(gltf_files=["a.glb", "b.glb"]), dict(gltf_files=["b.glb", "a.glb"]), dict(base=GUIDS[1]), dict(base=GUIDS[2]),
                 dict(target=target()), dict(target=target(names=["b", "a"])), dict(target=target(bind=[moved, moved])), dict(target=target(parents=None)),
                 dict(target=target(guid=GUIDS[3])), dict(target=target(), attach="a"), dict(target=target(), attach="b"), dict(pixel_sizes=[0.0]), dict(pixel_sizes=[1.0]),
                 dict(bounds={"min": [0, 0, 0], "max": [1, 1, 1]}), dict(bounds={"min": [0, 0, 0], "max": [1, 1, 2]}), dict(global_scale=1.0), dict(global_scale=2.0),
                 dict(features=frozenset(["cloth"])), dict(mod="m"), dict(animated={"a": ["walk"]}), dict(target=target(), shaped_in_pose=True)]
        ids = [S.mesh_id(**dict(dict(gltf_files=["a.glb"]), **c)) for c in cases]
        for i, x in enumerate(ids):
            for j, y in enumerate(ids):
                self.assertEqual(x == y, i == j, (cases[i], cases[j]))
        self.assertEqual(ids[6], S.mesh_id(["a.glb"], target=target()))
        given = set(inspect.signature(S.model).parameters)
        known = set(inspect.signature(S.mesh_id).parameters)
        self.assertEqual(given - known, {"k", "t", "guid", "mode", "name", "material", "material_map", "own_materials", "stem", "subdir", "shared", "mesh", "sources"},
                         "a new input of steps.model: does the mesh follow from it? Then it belongs in mesh_id")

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

    def test_validate_memoizes_content_hash_and_gltf_math_matches(self):
        from cook import gltf, rendermodel as RM, skin as SK
        steps = [look("a"), look("b", guid=GUIDS[0], material="steel"), look("c", guid=GUIDS[1], material="steel")]
        with mock.patch.object(RM, "content_hash", wraps=RM.content_hash) as ch:
            rep, _ = self.cook(steps)
        self.assertTrue(rep["ok"])
        # Once in rendermodel.build for the shared mesh + once in validate.validate (reused across all 3 looks).
        self.assertEqual(ch.call_count, 2)
        a = [[1.25, -0.5, 0.75, 2.0], [0.25, 2.0, -1.5, -3.0], [-0.5, 1.0, 1.5, 4.0], [0.0, 0.0, 0.0, 1.0]]
        b = [[0.5, 1.5, -0.25, 1.0], [-1.0, 0.75, 2.0, -2.0], [1.25, -0.5, 0.5, 3.0], [0.0, 0.0, 0.0, 1.0]]
        ref_mul = [[R.S.gltf.sum(a[i][k] * b[k][j] for k in range(4)) for j in range(4)] for i in range(4)]
        self.assertEqual(gltf._mat_mul(a, b), ref_mul)
        self.assertEqual(SK._diff(a, b), max(abs(a[r][c] - b[r][c]) for r in range(4) for c in range(4)))
        nm, det = gltf._normal_matrix(a)
        self.assertAlmostEqual(det, 1.25 * (2.0 * 1.5 - (-1.5) * 1.0) - (-0.5) * (0.25 * 1.5 - (-1.5) * (-0.5)) + 0.75 * (0.25 * 1.0 - 2.0 * (-0.5)))
        prod = gltf._mat_mul([[a[i][j] for j in range(3)] + [0] for i in range(3)] + [[0, 0, 0, 1]],
                             [[nm[j][i] for j in range(3)] + [0] for i in range(3)] + [[0, 0, 0, 1]])
        self.assertLess(SK._diff(prod, SK._identity()), 1e-12)


if __name__ == "__main__":
    unittest.main()
