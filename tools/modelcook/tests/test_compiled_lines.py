# SPDX-License-Identifier: MIT
"""Models with swinging lines (cook/chains.py) from the compiled model maker and from Python, byte for byte. Set KILN_TEST_MODELS to a built kiln.

    python3 -m unittest discover -s tools/modelcook/tests -p test_compiled_lines.py
"""
import json
import math
import os
import random
import shutil
import struct
import sys
import unittest
from dataclasses import replace
from pathlib import Path
from unittest import mock, skipUnless

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

import test_boneset as TB  # noqa: E402
import test_chains as TC  # noqa: E402
import test_cloth_model as C  # noqa: E402
import test_compiled_models as CM  # noqa: E402
import test_mesh_once as M  # noqa: E402
from cook import cache as CA, chains as CH, gltf as G, recipe, shared, steps  # noqa: E402

needs_kiln = skipUnless(CM.EXE, "set KILN_TEST_MODELS to kiln")


def rotation(q):
    """Generate identical inputs across Python versions and platforms, independent of sum and pow rounding."""
    size = math.sqrt(math.fsum(x * x for x in q))
    return [x / size for x in q]


def tree(rnd, plain, lines):
    """Nodes of `plain` joints that stay and the lines [how many joints], with their first and last names."""
    nodes = [dict(name="p0", children=[], translation=[0, 1, 0])]

    def hang(name, under):
        q = [rnd.uniform(-1, 1) for _ in range(4)]
        nodes.append(dict(name=name, children=[], translation=[rnd.uniform(-.2, .2) for _ in range(3)], rotation=rotation(q)))
        nodes[under]["children"].append(len(nodes) - 1)
        return len(nodes) - 1
    order = [("plain", 0)] * (plain - 1) + [("line", n) for n in lines]
    rnd.shuffle(order)
    stay, ends = [0], []
    for kind, n in order:
        if kind == "plain":
            stay.append(hang(f"p{len(stay)}", rnd.choice(stay)))
        else:
            at = rnd.choice(stay)
            for k in range(n):
                at = hang(f"l{len(ends)}_{k}", at)
            ends.append((f"l{len(ends)}_0", f"l{len(ends)}_{n - 1}"))
    return nodes, ends


def part(rnd, world, among, count, shapes=()):
    """Triangles strewn round the joints `among`, each vertex on up to four of them, with most of the blend shapes `shapes`."""
    pos, js, ws, nrm, tan = [], [], [], [], []
    for _ in range(count):
        near = rnd.choice(among)
        pos.append(tuple(world[near][r][3] + rnd.uniform(-.1, .1) for r in range(3)))
        nrm.append(tuple(rnd.uniform(-1, 1) for _ in range(3)))
        tan.append((*(rnd.uniform(-1, 1) for _ in range(3)), rnd.choice((-1., 1.))))
        js.append((near, *(rnd.choice(among) for _ in range(3))))
        ws.append(tuple(rnd.choice((0., .25, rnd.random())) if k else .3 for k in range(4)))
    idx = [rnd.randrange(count) for _ in range(6 * count)]
    out = dict(positions=pos, indices=idx, joints=js, weights=ws, uvs=[(rnd.random(), rnd.random()) for _ in pos])
    if rnd.random() < .7:
        out["normals"] = nrm
        if rnd.random() < .5:
            out["tangents"] = tan
    out["morphs"] = {name: [tuple(rnd.uniform(-.1, .1) for _ in range(3)) if rnd.random() < .4 else (0., 0., 0.) for _ in pos] for name in shapes if rnd.random() < .7}
    return out


class Models(CM.Both):
    def model(self, name, rnd, plain=6, lines=(3,), own=None, lods=2, parts=2, on=None, attach=None, shapes=(), wind=None):
        """A step for a made-up model. own: whether its lines are its own (or a bone set's); on: the names of the joints it has weight on."""
        nodes, ends = tree(rnd, plain, lines)
        world = G.world_matrices(nodes)
        n = len(nodes)
        among = [i for i in range(n) if on is None or nodes[i]["name"] in on]
        files = []
        for li in range(lods):
            path = self.root / f"{name}-{li}.gltf"
            if attach is None:
                prims = [part(rnd, world, among, 60 // (li + 1), shapes) for _ in range(parts)]
                C.write_gltf(path, [prims], [*nodes, dict(name="mesh", mesh=0, skin=0)], [dict(joints=list(range(n)), ibm=[TC.S.kmesh._inv_affine(w) for w in world])])
            else:
                p, idx, uv = C.grid(3, 3, size=.1)
                C.write_gltf(path, [[dict(positions=p, indices=idx, uvs=uv)]], [*nodes, dict(name="mesh", mesh=0)])
            files.append(str(path))
        ball = {"type": "sphere", "x": 0., "y": 1., "z": .1, "radius": .1, "joint": "p0"}
        phys = TC.physics("m.gltf", *ends, colliders=[ball])
        phys = replace(phys, chains=tuple(replace(c, from_set=not (rnd.random() < .5 if own is None else own), wind=wind) for c in phys.chains))
        above = {c: i for i, node in enumerate(nodes) for c in node["children"]}
        target = TC.S.Target(TC.SKELETON, [node["name"] for node in nodes], world, "test", [above.get(i) for i in range(n)])
        kw = dict(guid=TC.NEW, mode="new", material=TC.fakegame.MATERIAL, target=target, physics=phys, features=TC.CHAINS_ON, mod="chain-mod", stem=name)
        if attach is not None:
            kw["attach"] = attach = f"j{target.index[attach]}"
        return (files, None), kw, steps.mesh_id(files, target=target, attach=attach, physics=phys, features=TC.CHAINS_ON, mod="chain-mod")


class Lines(Models, M.Base):
    def test_unreachable_parent_cycle_ends_the_world_walk(self):
        class Parents(list):
            reads = 0

            def __getitem__(self, i):
                self.reads += 1
                if self.reads > 10:
                    raise AssertionError("cycle did not stop")
                return super().__getitem__(i)
        nodes = [{}, {"children": [2]}, {"children": [1]}]
        with mock.patch.object(G, "node_parents", return_value=Parents(G.node_parents(nodes))), self.assertRaisesRegex(G.GltfError, "cycle"):
            G.world_matrices(nodes)

    def test_replacing_a_file_with_a_null_transform_misses_the_memo(self):
        (files, _), _, _ = self.model("replace", random.Random(9), lods=1)
        path = Path(files[0])
        worlds = {}
        G.read(path, layouts=[], worlds=worlds)
        doc = json.loads(path.read_text())
        doc["nodes"][0]["matrix"] = None
        path.write_text(json.dumps(doc))
        with self.assertRaises(TypeError):
            G.read(path, layouts=[], worlds=worlds)

    def test_check_inverse_bind_count_before_expanding_it(self):
        doc = dict(skins=[dict(joints=[0], inverseBindMatrices=0)], accessors=[dict(type="MAT4", componentType=5126, count=2**32 - 1)])
        with mock.patch.object(G, "_accessor", side_effect=AssertionError("expanded before checking")), \
                self.assertRaisesRegex(G.GltfError, "4294967295 inverse bind matrices for 1 joints"):
            G._skins(doc, [])

    @needs_kiln
    def test_random_models(self):
        rnd = random.Random(77)
        jobs = [self.model(f"r{i}", rnd, rnd.randint(1, 30), [rnd.randint(2, 8) for _ in range(rnd.randint(1, 9))], lods=1 + i % 3, parts=1 + i % 4,
                           wind=(None, .5)[i % 2]) for i in range(24)]
        for i, (files, _, report) in enumerate(self.compare(jobs)):
            self.assertTrue(json.loads(report)["ok"])
            model = next(data for path, data in files.items() if str(path).endswith(".bin"))
            self.assertEqual(set(TC.CH.wind_marks(model)), {i % 2 == 1}, f"model {i}")

    @needs_kiln
    def test_a_set_gives_a_model_the_lines_it_has_weight_on(self):
        rnd = random.Random(5)
        jobs = [self.model(f"s{i}", rnd, 3, (3, 3, 3), own=own, on=on)
                for i, (own, on) in enumerate(((False, ("p0", "l1_2")), (False, ("p0", "p2")), (True, ("p0",)), (False, ("l0_0", "l2_1")), (True, ("l0_2", "p1"))))]
        jobs.append(self.model("held", rnd, 3, (3, 2), own=False, attach="p1"))
        jobs.append(self.model("hung", rnd, 3, (3, 2), own=False, attach="l0_1"))
        chains = [len(json.loads(report).get("chains") or ()) for _, _, report in self.compare(jobs)]
        self.assertEqual(chains, [1, 0, 3, 2, 3, 0, 1])

    @needs_kiln
    def test_files_of_nearly_one_skeleton(self):
        """What files of one skeleton share (native.Batches.rigs) is not taken for a file whose bones stand or are called otherwise."""
        (files, _), kw, _ = self.model("rig", random.Random(12), 4, (3, 3), own=True, lods=1)
        jobs = []

        def add(name, change):
            doc = json.loads(Path(files[0]).read_text())
            nodes = {n["name"]: n for n in doc["nodes"]}
            nodes["p0"]["translation"] = [0., 1., 0.]
            change(nodes)
            path = self.root / f"rig-{name}.gltf"
            path.write_text(json.dumps(doc))
            jobs.append((([str(path)], None), kw, steps.mesh_id([str(path)], target=kw["target"], physics=kw["physics"], features=kw["features"], mod=kw["mod"])))
        add("first", lambda nodes: None)
        add("renamed", lambda nodes: (nodes["p1"].update(name="p2"), nodes["p2"].update(name="p1")))
        add("moved", lambda nodes: nodes["p0"].update(translation=[0., 1.5, 0.]))
        add("minus", lambda nodes: nodes["p0"].update(translation=[-0., 1., -0.]))
        add("nudged", lambda nodes: nodes["l0_2"]["translation"].__setitem__(0, nodes["l0_2"]["translation"][0] + 5e-5))
        add("again", lambda nodes: None)
        reference = self.compare(jobs)
        self.assertEqual(json.loads(reference[0][2])["skin"], json.loads(reference[5][2])["skin"])
        with CM.compiled_only(), mock.patch.object(G, "world_matrices", wraps=G.world_matrices) as worked_out:
            self.assertEqual(self.make(jobs, 4)[0], reference)
        self.assertEqual(worked_out.call_count, 4)

    @needs_kiln
    def test_lines_in_the_wind_beside_cloth_with_shapes(self):
        rnd = random.Random(21)
        jobs = []
        for i, own in enumerate((True, False)):
            files, kw, _ = self.model(f"windy{i}", rnd, 5, (4, 3), own=own)
            first, *rest = kw["physics"].chains
            kw["physics"] = replace(kw["physics"], chains=(replace(first, wind=2.5), *rest))
            jobs.append((files, kw, steps.mesh_id(files[0], target=kw["target"], physics=kw["physics"], features=kw["features"], mod=kw["mod"])))
        for made, _, _ in self.compare(jobs):
            self.assertEqual([CH.wind_marks(data) for name, data in made.items() if name.endswith(".bin")], [[True, False]])
        cape = self.root / "cape.gltf"
        C.skinned_cape(cape, body=["Female"])
        kw = dict(guid=TC.NEW, mode="new", material=TC.fakegame.MATERIAL, stem="cape", target=TC.S.Target.from_skeleton(C.K.from_gltf(C.Doc(cape)), TC.SKELETON),
                  physics=C.physics(cape.name, [dict(mesh=0, primitive=0, pin=[1, 1, 1, 0, 0, 0, 0, 0, 0])]))
        jobs.insert(1, (([str(cape)], None), kw, "cape"))
        with CM.python_only():
            reference = self.make(jobs)
        with mock.patch.dict(os.environ, KILN_COOK_MODELS=CM.EXE), mock.patch.object(steps, "_bound", wraps=steps._bound) as python:
            self.assertEqual(self.make(jobs), reference)
        self.assertEqual(python.call_count, 1)  # the cloth

    @needs_kiln
    def test_a_palette_of_256_and_one_more(self):
        rnd = random.Random(9)
        lines = (8,) * 8
        full = self.model("full", rnd, 192, lines, own=True, lods=1, parts=30)
        d = json.loads(self.compare([full])[0][2])
        self.assertEqual(d["skin"]["joints"], 256)
        self.refused(self.model("over", rnd, 200, (8,) * 9, own=True, lods=1, parts=60), r"a model addresses 256")

    @needs_kiln
    def test_refusals_read_the_same(self):
        rnd = random.Random(2)
        files, kw, mesh = self.model("wrong", rnd, 3, (3,), own=True)
        for change, said in (({"attach": "j0"}, 'leave out "attach"'), ({"target": None}, "skeleton"), ({"mod": None}, "mod's id"),
                             ({"physics": TC.physics("m.gltf", ("p0", "l0_1"))}, "skeleton's root"), ({"physics": TC.physics("m.gltf", ("nothing", "l0_1"))}, "not a joint")):
            self.refused((files, dict(kw, **change), mesh), said)

    @needs_kiln
    def test_a_changed_line_and_a_changed_file_miss_the_cache(self):
        rnd = random.Random(3)
        files, kw, _ = self.model("kept", rnd, 4, (4,), own=False)
        cache = CA.ModelCache(self.root / "kept-models")

        def made(kw):
            with CM.compiled_only():
                got = self.make([(files, kw, "one")], cache=cache)
            return cache.last_hits, got
        hits, first = made(kw)
        self.assertEqual((hits, made(kw)), (0, (1, first)))
        with CM.python_only():
            self.assertEqual(self.make([(files, kw, "one")], cache=cache), first)
        chain, = kw["physics"].chains
        for change in (dict(damping=.5), dict(tip_joint="l0_2"), dict(from_set=False, where="physics.json: chains[0]")):
            hits, got = made(dict(kw, physics=replace(kw["physics"], chains=(replace(chain, **change),))))
            self.assertEqual(hits, 0, change)
            if "from_set" not in change:  # with weight on the line, whose it is changes nothing
                self.assertNotEqual(got, first)
        path = Path(files[0][1])
        path.write_text(path.read_text().replace('"material": 0', '"material": 0, "extras": {}', 1))
        self.assertEqual(made(kw)[0], 0)

    @needs_kiln
    def test_answers_that_are_cut_short_or_about_other_joints(self):
        """What the maker says is checked against chains.py's own palette, and Python makes a model whose answer doesn't fit."""
        rnd = random.Random(4)
        job = self.model("doubt", rnd, 4, (3, 4), own=True)
        with CM.python_only():
            reference = self.make([job])

        def swap(at):  # two entries of a list of joints
            def f(x):
                x[at:at + 4] = x[at + 2:at + 4] + x[at:at + 2]
                return x
            return f

        def put(at, value):
            def f(x):
                struct.pack_into("<I", x, at, value)
                return x
            return f
        n = 5 * 24 + 8  # where the joints with weight are counted
        changes = [lambda x: x[:-1], lambda x: x + b"\0", lambda x: x[:n], lambda x: x[:len(x) // 2], put(n, 0), put(n, 2**32 - 1), put(n, 1), swap(n + 4)]

        def palette(x):
            count, = struct.unpack_from("<I", x, n)
            return swap(n + 8 + 2 * count)(x)
        self.doubted(job, reference, [*changes, palette])


class Sets(TB.Player):
    """Whole mods with bone sets, as a cook makes them."""

    def cooked(self):
        """One file on two sets with the same bones and other lines, twice on the first. -> (report, every file, {model: the blob its entry names})"""
        root = self.dir / "one"  # the same one each time: a report says where its recipe is
        shutil.rmtree(root, ignore_errors=True)
        own = [*TB.LINE, ("c0", "j15_Chest", (0, .1, -.1)), ("c1", "c0", (0, -.1, 0))]
        other = dict(TB.CHAIN, rootJoint="c0", tipJoint="c1")
        steps_ = [{"op": "boneSet", "name": name, "model": "models/set.gltf", "swing": swing}
                  for name, swing in (("tufts", [TB.CHAIN, other]), ("short", [dict(TB.CHAIN, tipJoint="a1"), other]))]
        for i, (stem, bones) in enumerate((("plume", "tufts"), ("again", "tufts"), ("cut", "short"))):
            steps_.append({"op": "model", "gltf": "src/plume.gltf", "bones": bones, "guid": M.GUIDS[i], "mode": "new", "material": TB.fakegame.MATERIAL, "name": "plume", "stem": stem})
        steps_.append({"op": "model", "gltf": "src/cap.gltf", "bones": "tufts", "guid": M.GUIDS[3], "mode": "new", "material": TB.fakegame.MATERIAL, "name": "cap", "stem": "cap"})
        TB.rig(root / "models/set.gltf", own=own, weigh=())
        TB.rig(root / "assets/src/plume.gltf", own=own, weigh=("j17_Head", "a0", "a1", "a2"))
        TB.rig(root / "assets/src/cap.gltf", own=own, weigh=("j17_Head",))
        (root / "kiln.mod.json").write_text(json.dumps({"id": TB.MOD, "version": "1.0.0", "side": "both", "clients": "mod"}))
        path = root / "assets/cook.json"
        path.write_text(json.dumps({"format": 1, "tool": "modelcook", "inputs": {}, "steps": steps_}))
        report = recipe.run(path, self.k, self.types, update_manifest=True)
        self.assertTrue(report["ok"], json.dumps(report)[:2000])
        entries = json.loads((root / "assets/assets.json").read_text())["entries"]
        return json.dumps(report), {f.relative_to(root).as_posix(): f.read_bytes() for f in sorted(root.rglob("*")) if f.is_file()}, \
            {Path(e["file"]).stem: e["patch"][0]["blob"] for e in entries if e.get("patch")}

    def test_steps_with_other_lines_have_a_blob_each(self):
        """What a server compares (shared.mesh_key), which makes no mesh, tells them apart too."""
        with CM.python_only():
            _, files, blobs = self.cooked()
        self.assertEqual(blobs, {"plume": "cooked/plume.blob", "again": "cooked/plume.blob", "cut": "cooked/cut.blob", "cap": "cooked/cap.blob"})
        self.assertNotEqual(files["assets/cooked/plume.blob"], files["assets/cooked/cut.blob"])
        keys = [shared.mesh_key(self.dir, {"gltf": "src/plume.gltf", "bones": bones}) for bones in ("tufts", "tufts", "short")]
        self.assertEqual(keys[0], keys[1])
        self.assertNotEqual(keys[0], keys[2])

    @needs_kiln
    def test_a_mod_with_two_sets(self):
        with CM.python_only():
            reference = self.cooked()
        with CM.compiled_only():
            self.assertEqual(self.cooked(), reference)

    @needs_kiln
    def test_a_server_makes_the_same_sets_and_manifest(self):
        with CM.compiled_only():
            _, client, _ = self.cooked()
        game = TB.fakegame.build(self.folder() / "server", "server", self.types, extra=[(TB.PLAYER, TB.HIERARCHY, TB.player_value())])
        self.addCleanup(game.close)
        with mock.patch.object(self, "k", game), mock.patch.dict(os.environ, KILN_COOK_MODELS=CM.EXE), \
                mock.patch("subprocess.Popen", side_effect=AssertionError("a server starts nothing")):
            _, server, _ = self.cooked()
        for name in ("assets/assets.json", "assets/cooked/tufts.kbones", "assets/cooked/short.kbones"):
            self.assertEqual(server[name], client[name], name)
        self.assertFalse([name for name in server if name.endswith((".blob", ".bin"))])


if __name__ == "__main__":
    unittest.main()
