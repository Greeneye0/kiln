# SPDX-License-Identifier: MIT
"""Models with blend shapes (morph targets named as the game's) from the compiled model maker and from Python, byte for byte, alone and with lines.
Set KILN_TEST_MODELS to a built kiln.

    python3 -m unittest discover -s tools/modelcook/tests -p test_compiled_shapes.py
"""
import base64
import copy
import json
import os
import random
import struct
import sys
import unittest
from dataclasses import replace
from pathlib import Path
from unittest import mock

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

import test_cloth_model as C  # noqa: E402
import test_compiled_lines as L  # noqa: E402
import test_mesh_once as M  # noqa: E402
import test_worn as W  # noqa: E402
from cook import gltf as G  # noqa: E402

NAMES = ("Female", "Hat", "Hood", "hood_down", "Basis2")


def thin(rnd, path, width=None):
    """The file's shapes as Blender writes them: sparse accessors, some on a view of numbers they change, some on none. width: the indices' component."""
    doc = json.loads(Path(path).read_text())
    buf = doc["buffers"][0]
    data = bytearray(base64.b64decode(buf["uri"].split(",")[1]))

    def view(raw):
        data.extend(bytes(-len(data) % 4))
        doc["bufferViews"].append(dict(buffer=0, byteOffset=len(data), byteLength=len(raw)))
        data.extend(raw)
        return len(doc["bufferViews"]) - 1
    for p in (p for mesh in doc["meshes"] for p in mesh["primitives"]):
        for target in p.get("targets", ()):
            a = doc["accessors"][target["POSITION"]]
            at = doc["bufferViews"][a["bufferView"]]["byteOffset"]
            rows = [bytes(data[at + 12 * i:at + 12 * i + 12]) for i in range(a["count"])]
            changed = [i for i, row in enumerate(rows) if any(row)]
            if not changed or rnd.random() < .2:
                if not changed:
                    del a["bufferView"]  # all zeros: neither a view nor a change
                continue
            kind = width or rnd.choice((5121, 5123, 5125))
            a["sparse"] = dict(count=len(changed), indices=dict(bufferView=view(struct.pack(f"<{len(changed)}{ {5121: 'B', 5123: 'H', 5125: 'I'}[kind]}", *changed)), componentType=kind),
                               values=dict(bufferView=view(b"".join(rows[i] for i in changed))))
            if rnd.random() < .5:
                del a["bufferView"]
    buf.update(byteLength=len(data), uri="data:application/octet-stream;base64," + base64.b64encode(bytes(data)).decode())
    Path(path).write_text(json.dumps(doc))


class Shapes(L.Models, M.Base):
    def random_model(self, name, rnd, lines=(), shapes=()):
        """Meshes that their nodes move, turn, mirror and stretch, on a skin and hung under a joint, with lines of its own or a bone set's when asked."""
        nodes, ends = L.tree(rnd, rnd.randint(2, 20), lines)
        world = G.world_matrices(nodes)
        n = len(nodes)
        files = []
        for li in range(rnd.randint(1, 3)):
            these = copy.deepcopy(nodes)
            meshes, binds = [], []
            for size in rnd.sample([(1, 1, 1), (2, .5, 1), (-1, 1, 1), (3, 3, 3)], 2):
                mesh = G._node_matrix(dict(translation=[.1, 0, .2], rotation=[0, .6, 0, .8], scale=size))
                meshes.append([L.part(rnd, world, range(n), 50, shapes) for _ in range(rnd.randint(1, 2))])
                binds.append([G._mat_mul(L.TC.S.kmesh._inv_affine(w), mesh) for w in world])
                these.append(dict(name="skinned", mesh=len(meshes) - 1, skin=len(binds) - 1))
            for _ in range(rnd.randint(0, 2)):
                p = L.part(rnd, world, [0], 9, shapes)
                p["joints"] = p["weights"] = None
                meshes.append([p])
                these[rnd.randrange(n)]["children"].append(len(these))
                these.append(dict(name="hung", mesh=len(meshes) - 1, translation=[0, .1, 0], scale=rnd.choice([(1, 1, 1), (1, -2, 1)])))
            path = self.root / f"{name}-{li}.gltf"
            C.write_gltf(path, meshes, these, [dict(joints=list(range(n)), ibm=b) for b in binds])
            files.append(str(path))
        above = {c: i for i, node in enumerate(nodes) for c in node["children"]}
        kw = dict(guid=L.TC.NEW, mode="new", material=L.TC.fakegame.MATERIAL, stem=name,
                  target=L.TC.S.Target(L.TC.SKELETON, [node["name"] for node in nodes], world, "test", [above.get(i) for i in range(n)]))
        if lines:
            phys = L.TC.physics("m.gltf", *ends)
            kw.update(physics=replace(phys, chains=tuple(replace(c, from_set=rnd.random() < .5) for c in phys.chains)), features=L.TC.CHAINS_ON, mod="chain-mod")
        return (files, None), kw, name

    @L.needs_kiln
    def test_random_models(self):
        rnd = random.Random(66)
        jobs = []
        for i in range(24):
            names = rnd.sample(NAMES, rnd.randint(1, 5))
            lines = [rnd.randint(2, 6) for _ in range(rnd.randint(1, 3))]
            job = self.model(f"m{i}", rnd, 5, lines, parts=3, shapes=names) if i % 2 else self.random_model(f"m{i}", rnd, lines if i % 4 else (), names)
            if i % 3:
                for path in job[0][0]:
                    thin(rnd, path)
            jobs.append(job)
        reports = [json.loads(report) for _, _, report in self.compare(jobs)]
        self.assertGreater(sum(bool(r["morphs"]["shapes"]) for r in reports if "morphs" in r), 15)
        self.assertTrue(any("Basis2" in w for r in reports for w in r["warnings"]))

    def small(self, name, **kw):
        path = self.root / f"{name}.gltf"
        W.write_gltf(path, {"Hat": W.QUAD, "Hood": [(0., -0., 0.)] * 4}, node=dict(mesh=0, translation=[.1, .2, .3], scale=[-1, 2, .5]))
        return ([str(path)], None), dict(guid=L.TC.NEW, mode="new", material=L.TC.fakegame.MATERIAL, **kw), name

    def test_budget_includes_zero_filled_levels(self):
        from cook import native
        (files, _), kw, mesh = self.small("both", target=W.target_with(), attach="j2")
        files.append(str(W.write_gltf(self.root / "neither.gltf", {})))
        with mock.patch.object(native, "MAX_DELTAS", 15), self.assertRaises(ValueError):
            native.Request(self.k, self.t, mesh, files, kw)
        with mock.patch.object(native, "MAX_DELTAS", 16):
            self.assertEqual(native.Request(self.k, self.t, mesh, files, kw).deltas, 16)

    def test_oversized_implicit_positions_fail_before_expansion(self):
        job = self.small("large")
        path = Path(job[0][0][0])
        doc = json.loads(path.read_text())
        doc["accessors"][0].pop("bufferView")
        doc["accessors"][0]["count"] = 2**32 - 1
        path.write_text(json.dumps(doc))
        with L.CM.python_only(), mock.patch.object(W.gltf, "_accessor", side_effect=AssertionError("expanded before checking")), \
                self.assertRaisesRegex(W.RM.CookError, "primitive with 4294967295 vertices: split it"):
            self.make([job])

    def test_a_changed_file_is_not_cached_under_the_old_contents(self):
        from cook import cache, native
        job = self.small("changing", target=W.target_with(), attach="j2")
        path = Path(job[0][0][0])
        original = path.read_bytes()
        models = cache.ModelCache(self.root / "cache-changing")
        start = native.start

        def replace(*args):
            # The recipe has taken its keys but has not read the model into a batch yet.
            W.write_gltf(path, {"Hood": W.QUAD})
            return start(*args)

        with L.CM.python_only():
            reference = self.make([job])
            with mock.patch.object(native, "start", replace):
                self.assertNotEqual(self.make([job], cache=models), reference)
            path.write_bytes(original)
            restored = self.make([job], cache=models)
            self.assertEqual(models.last_hits, 0)
            self.assertEqual(restored, reference)

    @L.needs_kiln
    def test_ignored_targets_still_have_to_be_readable(self):
        for name, kw in (("Hat", {}), ("unknown", dict(target=W.target_with(), attach="j2"))):
            with self.subTest(name=name):
                job = self.small("ignored", **kw)
                path = Path(job[0][0][0])
                W.write_gltf(path, {name: W.QUAD}, sparse={name: [1, 3]})
                doc = json.loads(path.read_text())
                spec = doc["accessors"][-1]["sparse"]
                data = bytearray(base64.b64decode(doc["buffers"][0]["uri"].split(",")[1]))
                at = doc["bufferViews"][spec["indices"]["bufferView"]]["byteOffset"]
                struct.pack_into("<HH", data, at, 3, 1)
                doc["buffers"][0]["uri"] = "data:;base64," + base64.b64encode(data).decode()
                path.write_text(json.dumps(doc))
                self.compare([job])  # out of order, as the reference reader allows
                struct.pack_into("<H", data, at, 4)
                doc["buffers"][0]["uri"] = "data:;base64," + base64.b64encode(data).decode()
                path.write_text(json.dumps(doc))
                self.refused(job, "out of range")

    @L.needs_kiln
    def test_sparse_without_indices_is_not_a_dense_target(self):
        job = self.small("missing", target=W.target_with(), attach="j2")
        path = Path(job[0][0][0])
        doc = json.loads(path.read_text())
        doc["accessors"][-1]["sparse"] = {}
        path.write_text(json.dumps(doc))
        self.refused(job, "indices")

    def test_repeated_name_does_not_hide_an_unreadable_target(self):
        path = W.write_gltf(self.root / "twice.gltf", {"Hat": W.QUAD, "other": W.QUAD})
        doc = json.loads(path.read_text())
        doc["meshes"][0]["extras"]["targetNames"] = ["Hat", "Hat"]
        doc["meshes"][0]["primitives"][0]["targets"][0]["POSITION"] = 999
        path.write_text(json.dumps(doc))
        with self.assertRaises(IndexError):
            W.gltf.read(path)

    @L.needs_kiln
    def test_check_reads_the_stored_shapes_and_names(self):
        job = self.small("readback", target=W.target_with(), attach="j2")
        build = W.RM.build
        for damage in ("names", "data", "weights", "indices"):
            def changed(*args, **kwargs):
                desc, blob = build(*args, **kwargs)
                if damage == "names":
                    desc["blendShapes"].reverse()
                else:
                    offset = desc[{"data": "blendShapeData", "weights": "skinningData", "indices": "indexData"}[damage]]["start"]
                    raw = bytearray(blob)
                    if damage == "weights":
                        raw[offset + 4] -= 1
                        raw[offset + 5] = 1  # still adds to 255
                    else:
                        raw[offset:offset + 2] = struct.pack("<e", 3.) if damage == "data" else struct.pack("<H", 1)
                    blob = bytes(raw)
                    h = W.RM.content_hash(blob)
                    desc["renderData"]["hash"].update(zip(("size", "hash0", "hash1", "hash2"), h))
                return desc, blob
            with self.subTest(damage=damage), L.CM.compiled_only(), mock.patch.object(W.RM, "build", changed):
                report = json.loads(self.make([job])[0][0][2])
                self.assertFalse(report["ok"])
                self.assertTrue(report["checks"]["content_hash_matches_blob"])
                self.assertTrue(report["problems"])

    def test_a_model_without_a_skeleton_leaves_them_out(self):
        with L.CM.python_only():
            ((_, _, report),), _ = self.make([self.small("alone")])
        report = json.loads(report)
        self.assertTrue(report["ok"], report["problems"])
        self.assertTrue(any("left out" in w for w in report["warnings"]))

    @L.needs_kiln
    def test_empty_primitive_goes_to_python(self):
        job = self.small("empty", target=W.target_with(), attach="j2")
        path = Path(job[0][0][0])
        doc = json.loads(path.read_text())
        for a in doc["accessors"]:
            a["count"] = 0
        path.write_text(json.dumps(doc))
        self.refused(job, "empty")

    @L.needs_kiln
    def test_shapes_beside_an_attached_and_a_rigid_model(self):
        """What hangs on one joint keeps its shapes; a model without a skeleton leaves them out."""
        worn, still = (json.loads(report) for _, _, report in self.compare([self.small("worn", target=W.target_with(), attach="j2"), self.small("still")]))
        self.assertEqual(worn["morphs"]["shapes"], ["Hat", "Hood"])
        self.assertTrue(still["ok"])

    @L.needs_kiln
    def test_answers_that_are_cut_short_or_about_other_shapes(self):
        """With lines and two shapes: everything an answer counts."""
        rnd = random.Random(9)
        job = self.random_model("doubt", rnd, (3, 4), ("Hood", "Female"))
        with L.CM.python_only():
            reference = self.make([job])

        def at(x):  # where the shapes and the slots of the first primitive are counted
            i = 5 * 24 + 8
            for _ in range(2):
                i += 4 + 2 * struct.unpack_from("<I", x, i)[0]
            return i, i + 4 + 4 * struct.unpack_from("<I", x, i)[0] + 32

        def put(which, value, past=0):
            def f(x):
                struct.pack_into("<I", x, at(x)[which] + past, value)
                return x
            return f

        def cut(part):
            return lambda x: x[:int(len(x) * part)]
        changes = [put(which, value) for which in range(2) for value in (2**32 - 1, 2**31, 60000)]
        changes += [put(0, 0), put(0, 1), put(0, 9, 4), put(0, 0, 8)] + [cut(rnd.random()) for _ in range(12)]
        self.doubted(job, reference, changes)

    @L.needs_kiln
    def test_refusals_read_the_same(self):
        rnd = random.Random(6)
        job = self.model("huge", rnd, 3, (3,), lods=1, parts=1, shapes=("Hat",) * 9)
        path = Path(job[0][0][0])
        good = path.read_text()
        thin(rnd, path, 5123)
        doc = json.loads(path.read_text())
        a = doc["accessors"][doc["meshes"][0]["primitives"][0]["targets"][0]["POSITION"]]
        data = bytearray(base64.b64decode(doc["buffers"][0]["uri"].split(",")[1]))
        self.assertIn("sparse", a)

        def broken(at, fmt, value, said):
            raw = bytearray(data)
            struct.pack_into(fmt, raw, doc["bufferViews"][at]["byteOffset"], value)
            path.write_text(json.dumps(dict(doc, buffers=[dict(doc["buffers"][0], uri="data:application/octet-stream;base64," + base64.b64encode(bytes(raw)).decode())])))
            self.refused(job, said)
        broken(a["sparse"]["values"]["bufferView"], "<f", 1e6, "does not fit a 16-bit float")
        broken(a["sparse"]["indices"]["bufferView"], "<H", 60000, "out of range")
        path.write_text(good.replace('"targetNames": ["Hat"]', '"targetNames": ["Hat", "Hood"]'))
        self.compare([job])

    @L.needs_kiln
    def test_damaged_files(self):
        """Counts, offsets, sizes and numbers nobody meant, in a model with a line and shapes: whatever Python says of the file, the cook says."""
        rnd = random.Random(1234)
        job = self.random_model("bent", rnd, (3,), ("Hat", "Hood"))
        path = Path(job[0][0][0])
        thin(rnd, path)
        good = json.loads(path.read_text())
        raw = base64.b64decode(good["buffers"][0]["uri"].split(",")[1])

        def numbers(doc):  # (holder, key) of every number of the parts that say where the data is, and of the bones' places
            found, todo = [], [doc["accessors"], doc["bufferViews"], doc["meshes"], doc["skins"], doc["nodes"]]
            while todo:
                x = todo.pop()
                for key, v in x.items() if isinstance(x, dict) else enumerate(x):
                    if isinstance(v, (dict, list)):
                        if key != "children":  # the tree is read by the same code either way
                            todo.append(v)
                    elif isinstance(v, (int, float)):
                        found.append((x, key))
            return found

        def outcome(way):
            with way:
                try:
                    return self.make([job])
                except Exception as e:
                    return type(e), str(e)
        made = refused = 0
        for i in range(90):
            doc, data = copy.deepcopy(good), bytearray(raw)
            if i % 2:
                holder, key = rnd.choice(numbers(doc))
                holder[key] = rnd.choice((-1, 0, 1, holder[key] + 1, holder[key] - 1, 5121, 5126, 70000, .5, 1e30, None, "1", True))
            else:
                view = rnd.choice(doc["bufferViews"])
                for _ in range(rnd.choice((1, 1, 20))):
                    struct.pack_into("<I", data, view["byteOffset"] + 4 * rnd.randrange(view["byteLength"] // 4),
                                     rnd.choice((0x7fc00000, 0x7f800000, 0xff800000, 0x7f7fffff, 0, 1, 0xffffffff, rnd.getrandbits(32))))
            doc["buffers"][0]["uri"] = "data:application/octet-stream;base64," + base64.b64encode(bytes(data)).decode()
            path.write_text(json.dumps(doc))
            with self.subTest(i):
                python = outcome(L.CM.python_only())
                self.assertEqual(outcome(mock.patch.dict(os.environ, KILN_COOK_MODELS=L.CM.EXE)), python)
                refused += isinstance(python[0], type)
                made += not isinstance(python[0], type)
        self.assertGreater(min(made, refused), 10)


if __name__ == "__main__":
    unittest.main()
