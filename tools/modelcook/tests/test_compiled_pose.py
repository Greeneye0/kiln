# SPDX-License-Identifier: MIT
"""Models shaped in a pose ("shapedInPose", skin._to_rest) from the compiled model maker and from Python, byte for byte. Set KILN_TEST_MODELS to a built kiln.

    python3 -m unittest discover -s tools/modelcook/tests -p test_compiled_pose.py
"""
import copy
import json
import os
import random
import shutil
import subprocess
import sys
import unittest
from dataclasses import replace
from pathlib import Path
from unittest import mock

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

import test_chains as TC  # noqa: E402
import test_cloth_model as C  # noqa: E402
import test_compiled_lines as L  # noqa: E402
import test_compiled_models as CM  # noqa: E402
import test_mesh_once as M  # noqa: E402
import test_shaped_pose as SP  # noqa: E402
from cook import cache as CA, gltf as G, recipe, skin as S, steps  # noqa: E402


def back(m):
    """An inverse bind matrix, all zeros for a bone scaled to nothing."""
    try:
        return S.kmesh._inv_affine(m)
    except ZeroDivisionError:
        return [[0.] * 4 for _ in range(3)] + [[0., 0., 0., 1.]]


class Models(CM.Both):
    def random_model(self, name, rnd, lines=(), clean=False, shapes=()):
        """A tree of joints bent in every way, meshes on it with and without a skin, and lines of its own when asked. clean: no bone is scaled."""
        rest, ends = L.tree(rnd, rnd.randint(2, 20), lines)
        n = len(rest)
        nodes = copy.deepcopy(rest)
        for node in nodes:
            if rnd.random() < .8:
                node["rotation"] = [a + rnd.uniform(-.6, .6) for a in node.get("rotation", (0, 0, 0, 1))]
                size = sum(x * x for x in node["rotation"]) ** .5
                node["rotation"] = [x / size for x in node["rotation"]]
            if rnd.random() < .3:
                node["translation"] = [x + rnd.uniform(-.1, .1) for x in node["translation"]]
            if not clean and rnd.random() < .3:
                node["scale"] = rnd.choice([(1.3, .8, 1.1), (-1, 1, 1), (.5, .5, .5), (1, 0, 1), (0, 0, 0), (1e-4, 1, 1)])
        above = dict(name="Armature", children=[0], rotation=[.5, .5, -.5, .5], scale=[rnd.choice((1, .01, 3))] * 3) if rnd.random() < .5 else dict(name="Armature", children=[0])
        files = []
        for li in range(rnd.randint(1, 3)):
            these = [*copy.deepcopy(nodes), above]
            world = G.world_matrices(these)
            meshes, binds = [], []
            for size in rnd.sample([(1, 1, 1), (2, .5, 1), (-1, 1, 1), (3, 3, 3)], 2):
                mesh = G._node_matrix(dict(translation=[.1, 0, .2], rotation=[0, .6, 0, .8], scale=size)) if size != (1, 1, 1) else S._identity()
                meshes.append([L.part(rnd, world, range(n), 50, shapes) for _ in range(rnd.randint(1, 2))])
                binds.append([G._mat_mul(back(world[j]), mesh) for j in range(n)])
                these.append(dict(name="shaped", mesh=len(meshes) - 1, skin=len(binds) - 1))
            solid = [j for j in range(n) if S._undo(world[j])]
            for _ in range(rnd.randint(0, 2) if solid else 0):
                p = L.part(rnd, world, [0], 9, shapes)
                p["joints"] = p["weights"] = None
                meshes.append([p])
                under = rnd.choice(solid)
                these[under] = dict(these[under], children=[*these[under]["children"], len(these)])
                these.append(dict(name="hung", mesh=len(meshes) - 1, translation=[0, .1, 0], scale=rnd.choice([(1, 1, 1), (1, -2, 1)])))
            path = self.root / f"{name}-{li}.gltf"
            C.write_gltf(path, meshes, these, [dict(joints=list(range(n)), ibm=b) for b in binds])
            files.append(str(path))
        kw = dict(guid=TC.NEW, mode="new", material=TC.fakegame.MATERIAL, target=self.whole(rest, name), shaped_in_pose=True, stem=name)
        if lines:
            phys = TC.physics("m.gltf", *ends, colliders=[{"type": "sphere", "x": 0., "y": 1., "z": .1, "radius": .1, "joint": "p0"}])
            phys = replace(phys, chains=tuple(replace(c, from_set=rnd.random() < .5) for c in phys.chains))
            kw.update(physics=phys, features=TC.CHAINS_ON, mod="chain-mod")
        return (files, None), kw, name

    def whole(self, nodes, name):
        """The skeleton of these joints, as a skeleton step reads one."""
        world = G.world_matrices(nodes)
        path = self.root / f"{name}-skeleton.gltf"
        quad = dict(positions=C.grid(1, 1)[0], indices=[0, 1, 2], joints=[(0, 0, 0, 0)] * 4, weights=[(1., 0, 0, 0)] * 4)
        C.write_gltf(path, [[quad]], [*nodes, dict(name="mesh", mesh=0, skin=0)], [dict(joints=list(range(len(nodes))), ibm=[S.kmesh._inv_affine(w) for w in world])])
        return S.Target.from_skeleton(TC.K.from_gltf(TC.Doc(path)), TC.SKELETON)

    def tubes(self, name, world, verts, idx, **kw):
        path = SP.write(self.root / f"{name}.glb", world, verts, idx, **kw)
        target = S.Target.from_game(SP.hierarchy(), SP.T.SKELETON)
        return ([str(path)], None), dict(guid=TC.NEW, mode="new", material=TC.fakegame.MATERIAL, target=target, shaped_in_pose=True, stem=name), name


class Posed(Models, M.Base):
    @L.needs_kiln
    def test_same_joint_twice_and_weights_that_round_to_zero(self):
        from test_worn import QUAD, TRIS, target_with
        path = self.root / "ties.gltf"
        rows = [(1., 0., 0., 0.), (.25,) * 4, (.5, .5, 1e-20, 0.), (0., 0., .5, .5)]
        part = dict(positions=QUAD, indices=TRIS, joints=[(0, 1, 2, 3)] * 4, weights=rows,
                    morphs={"Hat": [(-0., 2**-25, 3 * 2**-25), (1 + 2**-11, -0., 0.), (65504., 0., 0.), (0., 0., 0.)]})
        nodes = [dict(name=n) for n in ("j0", "j0", "j1", "j2")] + [dict(mesh=0, skin=0)]
        ibm = [S._identity() for _ in range(4)]
        ibm[1][0][3] = 2.  # first used slot for j0 wins
        ibm[2][0][0] = -1.
        C.write_gltf(path, [[part]], nodes, [dict(joints=list(range(4)), ibm=ibm)])
        kw = dict(guid=TC.NEW, material=TC.fakegame.MATERIAL, target=target_with(), shaped_in_pose=True)
        self.compare([(([str(path)], None), kw, "ties")])

    @L.needs_kiln
    def test_random_models(self):
        rnd = random.Random(1812)
        jobs = [self.random_model(f"r{i}", rnd) for i in range(40)]
        kept = []
        for job in jobs:  # a model may have a part whose bones are all flat, which neither way makes
            with CM.python_only():
                try:
                    self.make([job])
                except S.SkinError as e:
                    self.refused(job, "there is no pose to undo")
                    self.assertIn("scaled to nothing", str(e))
                    continue
            kept.append(job)
        self.assertGreater(len(kept), 25)
        said = " ".join(report for _, _, report in self.compare(kept))
        for words in ("scaled to nothing in the pose", "presses them flat", "from their bones ("):
            self.assertIn(words, said)

    @L.needs_kiln
    def test_a_line_and_a_pose_together(self):
        rnd = random.Random(21)
        self.compare([self.random_model(f"l{i}", rnd, [rnd.randint(2, 8) for _ in range(rnd.randint(1, 4))], clean=True) for i in range(10)])

    @L.needs_kiln
    def test_the_poses_of_the_other_tests(self):
        world = SP.posed()
        verts, idx = SP.tubes(world, SP.blended)
        trs = SP.D.trs
        turned = trs((3.0, -1.0, 2.0), SP.turn((1, 0, 0), -90), SP.UNIT)
        jobs = [self.tubes("plain", world, verts, idx), self.tubes("turned", world, verts, idx, above=turned, mesh=turned), self.tubes("rest", SP.rest(), *SP.tubes(SP.rest(), SP.blended)),
                self.tubes("nodes", world, verts, idx, nodes=SP.rest()), self.tubes("flat", world, verts, idx, flat=(5,)), self.tubes("under", world, verts, idx, rigid=3),
                self.tubes("cm", world, verts, idx, above=trs((0., 0., 0.), SP.turn((1, 0, 0), -90), (.01,) * 3)),
                self.tubes("scaled", (big := SP.posed(scale={2: (1.3, .8, 1.1)})), *SP.tubes(big, SP.blended))]
        for i, size in enumerate(((-1., 1., 1.), (2., .5, 1.), (1., 1., 1.00001), (1., 1.0001, 1.))):
            jobs.append(self.tubes(f"mesh{i}", world, verts, idx, mesh=trs((.1, .2, .3), SP.turn((0, 1, 0), 30), size)))
        for degrees in (90, 150, 165, 170, 175, 179.9, 180):
            jobs.append(self.tubes(f"fold{degrees}", *SP.Said.fold(self, degrees)))
        said = [json.loads(report)["warnings"] for _, _, report in self.compare(jobs)]
        self.assertTrue(any("presses them flat" in w for w in said[-1]))
        self.assertTrue(any("j5_Bone5: scaled to nothing" in w for w in said[4]))
        self.assertFalse(said[0])

    @L.needs_kiln
    def test_refusals_read_the_same(self):
        world = SP.posed()
        verts, idx = SP.tubes(world, SP.blended)
        self.refused(self.tubes("all-flat", world, verts, idx, flat=range(6)), "there is no pose to undo")
        self.refused(self.tubes("no-pose", world, verts, idx, ibm=False), "no inverse bind matrices")
        self.refused(self.tubes("no-weight", world, [*verts[:-1], (*verts[-1][:2], [])], idx), "has no weight")
        args, kw, mesh = self.tubes("asked", world, verts, idx)
        self.refused((args, dict(kw, attach="j2"), mesh), "shapedInPose")
        self.refused((args, dict(kw, target=None), mesh), "shapedInPose")
        self.refused((args, dict(kw, target=S.Target(SP.T.SKELETON, ["a"], [SP.ONE], "test")), mesh), "is not in the skeleton")

    @L.needs_kiln
    def test_a_changed_pose_and_a_changed_file_miss_the_cache(self):
        world = SP.posed()
        verts, idx = SP.tubes(world, SP.blended)
        job = self.tubes("kept", world, verts, idx)
        cache = CA.ModelCache(self.root / "kept-poses")

        def made(job):
            with CM.compiled_only():
                got = self.make([job], cache=cache)
            return cache.last_hits, got
        hits, first = made(job)
        self.assertEqual((hits, made(job)), (0, (1, first)))
        with CM.python_only():
            self.assertEqual(self.make([job], cache=cache), first)
        self.assertEqual(made((job[0], dict(job[1], shaped_in_pose=False), "other"))[0], 0)
        bent = SP.posed([(SP.turn((1, 0, 0), 10), (0., 0., 0.))] * 6)
        hits, got = made(self.tubes("kept", bent, *SP.tubes(bent, SP.blended)))
        self.assertEqual(hits, 0)
        self.assertNotEqual(got, first)

    @L.needs_kiln
    def test_a_server_says_the_same(self):
        rnd = random.Random(8)
        for i, lines in enumerate(((), (3, 2))):
            (files, _), kw, name = job = self.random_model(f"served{i}", rnd, lines, clean=True)
            client = json.loads(self.compare([job])[0][0][f"cooked/{name}.model.json"])
            with mock.patch("subprocess.Popen", side_effect=AssertionError):
                server = json.loads(steps.server_side(self.k, self.t, files, TC.NEW, Path(files[0]).stem, kw["target"], physics=kw.get("physics"), shaped_in_pose=True))
            self.assertTrue(server.pop("skipped"))
            self.assertEqual(json.dumps(server), json.dumps({k: client[k] for k in server}))

    @L.needs_kiln
    def test_a_server_in_its_closed_room(self):
        """A whole mod, by the command and the environment of a server's cook (ServerCookPool.cs), which opens no file outside the mod's copy."""
        (files, _), kw, name = self.random_model("room", random.Random(4), (3, 2), clean=True)
        files = [Path(f) for f in files]
        ask = [{"tool": "animcook", "op": "skeleton", "name": "figure", "gltf": f"src/{name}-skeleton.gltf"},
               {"op": "model", "gltf": f"src/{files[0].name}", "lods": [f"src/{f.name}" for f in files[1:]], "skeleton": "figure", "shapedInPose": True, "base": "model",
                "mode": "new", "name": name}]
        physics = {"format": 1, "models": {f"assets/src/{files[0].name}": {"chains": [c.to_json() for c in kw["physics"].chains]}}}
        room = self.root / "closed"

        def mod(at):
            path = M.F.write_mod(at, dict(M.F.RECIPE, steps=ask))
            for f in [*files, self.root / f"{name}-skeleton.gltf"]:
                shutil.copy(f, path.parent / "src")
            (path.parent / "physics.json").write_text(json.dumps(physics))
            return path

        def cook(path, game, out, **env):
            """`modelcook.py recipe`, which hands the skeleton step to animcook."""
            keep = {k: v for k, v in os.environ.items() if not k.startswith("KILN_")}
            tool = Path(recipe.__file__).resolve().parents[1] / "modelcook.py"
            p = subprocess.run([sys.executable, "-B", "-I", "-X", "utf8", str(tool), "--game", str(game), "recipe", str(path), "--update-manifest"], capture_output=True, text=True,
                               encoding="utf-8", timeout=120, env=dict(keep, KILN_COOK_JOBS="1", KILN_COOK_PLAY="1", KILN_MODEL_CACHE="0", KILN_OUT=str(out), PYTHONUTF8="1", **env))
            self.assertEqual(p.returncode, 0, p.stdout + p.stderr)
            self.assertNotIn("falling back", p.stderr)
        path = mod(self.root / "open")
        cook(path, self.root / "client", self.root / "out", KILN_COOK_MODELS=CM.EXE, KILN_COOK_PLACES=str(self.root / "places"))
        there = mod(room / "work")
        M.F.build(room / "game", "server", self.t, kiln_out=room / "out").close()
        (room / "receipts").mkdir()
        cook(there, room / "game", room / "out", KILN_SERVER_COOK="1", KILN_SERVER_GAME=str(room / "game"), KILN_SERVER_WORK=str(room / "work"), KILN_SERVER_MOD=str(room / "mod"),
             KILN_SERVER_RECEIPTS=str(room / "receipts"), KILN_COOK_RECEIPT="1", KILN_COOK_REPLACED=str(room / "replaced"), KILN_COOK_PLACES=str(room / "places"))
        client, server = (json.loads((x.parent / f"cooked/{name}.model.json").read_text()) for x in (path, there))
        self.assertTrue(server.pop("skipped"))
        self.assertEqual(server["physics"]["chains"], 2)
        self.assertEqual(server, {k: client[k] for k in server})
        self.assertEqual((path.parent / "assets.json").read_bytes(), (there.parent / "assets.json").read_bytes())


if __name__ == "__main__":
    unittest.main()
