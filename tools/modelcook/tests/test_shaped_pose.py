# SPDX-License-Identifier: MIT
"""A model shaped in another pose than its skeleton's rest pose ("shapedInPose"), without game files: a made-up skeleton is bent, a mesh is shaped around the bent bones and bound there, and
the cooked model, posed by the same bend the way the game's client poses it (skindeform.py, which shares no code with the cook), has to have every vertex where it was shaped.

    python3 -m unittest discover -s tools/modelcook/tests -p test_shaped_pose.py
"""
import json
import math
import random
import struct
import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace

HERE = Path(__file__).resolve().parent
sys.path[:0] = [str(HERE), str(HERE.parent), str(HERE.parent.parent / "kfc"), str(HERE.parent.parent / "animcook")]

import skindeform as D  # noqa: E402
import test_skin as T  # noqa: E402
from anicook import skeleton as K  # noqa: E402
from cook import physics as PH, recipe, skin as S, steps  # noqa: E402
from kfc.blob import Decoder  # noqa: E402
from kfc.blobwrite import Encoder  # noqa: E402

ONE = [[1.0, 0.0, 0.0, 0.0], [0.0, 1.0, 0.0, 0.0], [0.0, 0.0, 1.0, 0.0], [0.0, 0.0, 0.0, 1.0]]
UNIT = (1.0, 1.0, 1.0)
CLOSE = 1e-4  # a tenth of a millimetre: the stored positions' steps and the file's 32-bit numbers, enlarged where a blend is undone


def turn(axis, deg):
    n = math.sqrt(sum(c * c for c in axis))
    h = math.radians(deg) / 2
    return tuple(c / n * math.sin(h) for c in axis) + (math.cos(h),)


# a body, a spine and two arms of two bones: (parent, translation, rotation) at rest, in the game's space
REST = [(0xFFFF, (0.0, 1.0, 0.0), turn((0, 1, 0), 15)), (0, (0.0, 0.4, 0.1), turn((1, 0, 0), -20)), (1, (0.3, 0.2, 0.0), turn((0, 0, 1), -70)), (2, (0.0, 0.5, 0.0), turn((1, 1, 0), 25)),
        (1, (-0.3, 0.2, 0.0), turn((0, 0, 1), 70)), (4, (0.0, 0.5, 0.0), turn((1, -1, 0), 25))]
PARENTS = [r[0] for r in REST]
# how far each joint is turned and moved from there where the model is shaped
BEND = [(turn((1, 0, 0), 40), (0.0, 0.2, 0.1)), (turn((0, 1, 1), 35), (0.0, 0.0, 0.0)), (turn((0, 0, 1), 55), (0.05, 0.0, 0.0)), (turn((1, 0, 2), -50), (0.0, 0.1, 0.0)),
        (turn((0, 0, 1), -55), (-0.05, 0.0, 0.0)), (turn((1, 0, -2), 50), (0.0, 0.1, 0.0))]


def hierarchy():
    sk = K.Skeleton([f"j{i}" for i in range(len(REST))], PARENTS, [(t, q, UNIT) for _, t, q in REST])
    return Decoder(T.ANIM_TYPES).decode("keen::ModelHierarchyResource", Encoder(T.ANIM_TYPES).encode("keen::ModelHierarchyResource", sk.value(T.SKELETON)))


def posed(bend=BEND, scale=None):
    """The world matrix of each joint in a bend, game space. scale: {joint: its scale}."""
    ls = []
    for i, (_, t, q) in enumerate(REST):
        extra, move = bend[i]
        ls.append(D.mul(D.trs(tuple(a + b for a, b in zip(t, move)), q, UNIT), D.trs((0.0, 0.0, 0.0), extra, (scale or {}).get(i, UNIT))))
    return D.chain(PARENTS, ls)


def rest():
    return posed([((0.0, 0.0, 0.0, 1.0), (0.0, 0.0, 0.0))] * len(REST))


def tubes(world, influences, seed=7):
    """A crooked tube of quads around every joint where `world` has it, glTF space: [(position, normal, [(joint, weight)])], indices. influences: joint, height along the tube (0 to 1),
    random numbers -> the weights."""
    rnd = random.Random(seed)
    verts, idx = [], []
    for j, m in enumerate(world):
        gm = S._mirror(m)
        first = len(verts)
        for ring in range(4):
            w = influences(j, ring / 3, rnd)
            for k in range(6):
                a = 2 * math.pi * k / 6
                r = 0.06 + 0.02 * rnd.random()
                p = D.apply(gm, (r * math.cos(a), 0.12 * ring + 0.01 * rnd.random(), -r * math.sin(a)))
                o = D.apply(gm, (0.0, 0.0, 0.0))
                n = [x - y for x, y in zip(D.apply(gm, (math.cos(a), 0.0, -math.sin(a))), o)]
                ln = math.sqrt(sum(c * c for c in n))
                verts.append((p, tuple(c / ln for c in n), w))
        for ring in range(3):
            for k in range(6):
                a, b = first + 6 * ring + k, first + 6 * ring + (k + 1) % 6
                idx += [a, b, a + 6, b, b + 6, a + 6]
    return verts, idx


def one_bone(j, height, rnd):
    return [(j, 1.0)]


def blended(j, height, rnd):
    """With the bone above and, on the arms, a third and a fourth."""
    up = PARENTS[j] if PARENTS[j] != 0xFFFF else 1
    out = [(j, 0.55 + 0.4 * height), (up, 0.45 - 0.4 * height + 0.01)]
    if j in (3, 5):
        out += [(1, 0.1 * rnd.random()), (0, 0.05)]
    total = sum(w for _, w in out)
    return [(a, w / total) for a, w in out]


def write(path, world, verts, idx, *, above=ONE, mesh=ONE, morph=None, rigid=None, ibm=True, nodes=None, flat=()):
    """A .glb of tubes bound where `world` (game space) has the joints. above: the node over the skeleton. mesh: what takes the file's vertices to the scene, so they are written the other way
    round. rigid: a joint the mesh hangs under without a skin. nodes: the pose the file's nodes show, when it isn't the one the mesh is bound in. flat: joints with a bind scaled to nothing."""
    back = S.kmesh._inv_affine
    scene = [D.mul(above, S._mirror(m)) for m in world]
    shown = [D.mul(above, S._mirror(m)) for m in nodes or world]
    lin = back(mesh)
    pos = [D.apply(lin, D.apply(above, v[0])) for v in verts]
    nrm = []
    for _, n, _ in verts:
        ns = [sum(above[r][c] * n[c] for c in range(3)) for r in range(3)]  # `above` is a turn times one scale
        nm = [sum(mesh[c][r] * ns[c] for c in range(3)) for r in range(3)]  # glTF takes a normal to the scene by the inverse transpose, so back by the transpose
        ln = math.sqrt(sum(c * c for c in nm))
        nrm.append([c / ln for c in nm])
    if S._mirrors(mesh):  # the file's own triangles are the other way round
        idx = [i for t in range(0, len(idx), 3) for i in (idx[t], idx[t + 2], idx[t + 1])]
    n = len(verts)
    blob, views, acc = bytearray(), [], []

    def add(fmt, rows, kind, ctype, **more):
        while len(blob) % 4:
            blob.append(0)
        at = len(blob)
        for r in rows:
            blob.extend(struct.pack(fmt, *r))
        views.append({"buffer": 0, "byteOffset": at, "byteLength": len(blob) - at})
        acc.append(dict({"bufferView": len(views) - 1, "componentType": ctype, "count": len(rows), "type": kind}, **more))
        return len(acc) - 1

    at = {"POSITION": add("<3f", pos, "VEC3", 5126, min=[min(p[k] for p in pos) for k in range(3)], max=[max(p[k] for p in pos) for k in range(3)]),
          "NORMAL": add("<3f", nrm, "VEC3", 5126)}
    prim = {"attributes": at, "indices": add("<H", [(i,) for i in idx], "SCALAR", 5123)}
    if rigid is None:
        full = [(v[2] + [(0, 0.0)] * 4)[:4] for v in verts]
        at["JOINTS_0"] = add("<4B", [[j for j, _ in f] for f in full], "VEC4", 5121)
        at["WEIGHTS_0"] = add("<4f", [[w for _, w in f] for f in full], "VEC4", 5126)
    out = {"name": "wing", "primitives": [prim]}
    if morph:
        moved = [D.apply(lin, D.apply(above, [a + b for a, b in zip(v[0], d)])) for v, d in zip(verts, morph)]
        prim["targets"] = [{"POSITION": add("<3f", [[a - b for a, b in zip(m, p)] for m, p in zip(moved, pos)], "VEC3", 5126)}]
        out["extras"] = {"targetNames": ["Female"]}
    column = lambda m: [m[r][c] for c in range(4) for r in range(4)]  # noqa: E731
    count = len(world)
    ns = []
    for i in range(count):
        up = above if PARENTS[i] == 0xFFFF else shown[PARENTS[i]]
        ns.append({"name": f"j{i}_Bone{i}", "matrix": column(D.mul(back(up), shown[i])), "children": [c for c in range(count) if PARENTS[c] == i]})
    ns.append({"name": "Armature", "matrix": column(above), "children": [0]})
    body = {"name": "wing", "mesh": 0}
    doc = {"asset": {"version": "2.0"}, "scene": 0, "scenes": [{"nodes": [count]}], "meshes": [out]}
    if rigid is None:
        doc["scenes"][0]["nodes"].append(count + 1)
        body["skin"] = 0
        binds = [D.mul(back(m), mesh) for m in scene]
        for j in flat:
            binds[j] = [[0.0] * 4 for _ in range(3)] + [[0.0, 0.0, 0.0, 1.0]]
        doc["skins"] = [{"joints": list(range(count))}]
        if ibm:
            doc["skins"][0]["inverseBindMatrices"] = add("<16f", [column(m) for m in binds], "MAT4", 5126)
    else:
        ns[rigid]["children"].append(count + 1)
        body["matrix"] = column(D.mul(back(shown[rigid]), mesh))
    doc["nodes"] = [{k: v for k, v in x.items() if v != []} for x in ns] + [body]
    doc["accessors"], doc["bufferViews"], doc["buffers"] = acc, views, [{"byteLength": len(blob)}]
    T.write_glb(path, doc, blob)
    return path


class Shaped(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.path = Path(self.tmp.name) / "wing.glb"
        self.h = hierarchy()
        self.target = S.Target.from_game(self.h, T.SKELETON)

    def back(self, world, verts, idx, pose=None, shapes=None, **kw):
        """Cooks the file and poses the model again. -> (the largest distance to where it was shaped, warnings, the bound primitive, the largest move of a vertex from the rest pose)"""
        write(self.path, world, verts, idx, **kw)
        docs, _, data, blob, _, warnings = T.cook([self.path], target=self.target, shaped=True)
        d = Decoder(T.TYPES).decode("keen::RenderModel", data)
        got = D.cooked_posed(d, blob, self.h, pose or world, shapes=shapes)
        want = [v[0] for v in verts]
        if shapes:
            want = [tuple(a + b for a, b in zip(v[0], m)) for v, m in zip(verts, kw["morph"])]
        moved = D.max_distance(D.mirrored(D.cooked_posed(d, blob, self.h, D.rest_pose(self.h))), [want])
        return D.max_distance(D.mirrored(got), [want]), warnings, docs[0]["primitives"][0], moved


class BackInPlace(Shaped):
    def check(self, world, influences, **kw):
        verts, idx = tubes(world, influences)
        off, warnings, prim, moved = self.back(world, verts, idx, **kw)
        self.assertLess(off, CLOSE, "the largest distance, in metres, from where it was shaped")
        self.assertEqual(warnings, [])
        self.assertGreater(moved, 0.3, "the two poses are too alike to prove anything")
        self.facing(world, verts, prim)
        return off, prim

    def facing(self, world, verts, prim):
        """The normals too, turned as the game turns them, and the triangles face the way they point."""
        skin = [D.mul(w, D._matrix43(m)) for w, m in zip(world, self.h["skinToJointMatrices"])]
        for (_, want, _), n, inf in zip(verts, prim["normals"], prim["influences"]):
            m = [[sum(w / 255 * S._mirror(skin[j])[r][c] for j, w in inf) for c in range(3)] for r in range(3)]
            got = [sum(m[r][c] * n[c] for c in range(3)) for r in range(3)]
            ln = math.sqrt(sum(c * c for c in got))
            self.assertGreater(sum(a * b for a, b in zip(got, want)) / ln, 0.99999)
        idx, pos = prim["indices"], prim["positions"]
        good = 0
        for t in range(0, len(idx), 3):
            a, b, c = (pos[i] for i in idx[t:t + 3])
            u, v = [y - x for x, y in zip(a, b)], [y - x for x, y in zip(a, c)]
            cross = (u[1] * v[2] - u[2] * v[1], u[2] * v[0] - u[0] * v[2], u[0] * v[1] - u[1] * v[0])
            good += sum(x * y for x, y in zip(cross, prim["normals"][idx[t]])) > 0
        self.assertGreater(good, 0.9 * (len(idx) // 3))  # a blend may shear a small one

    def test_one_bone_a_vertex(self):
        self.check(posed(), one_bone)

    def test_several_bones_a_vertex(self):
        _, prim = self.check(posed(), blended)
        self.assertEqual(max(len(i) for i in prim["influences"]), 4)

    def test_a_scaled_joint(self):
        """With what hangs below it, and scaled by another number each way."""
        world = posed(scale={2: (1.3, 0.8, 1.1)})
        self.check(world, one_bone)
        self.check(world, blended)

    def test_an_armature_that_is_turned_and_moved(self):
        """The file's scene stands elsewhere: the pose is what counts, not where the armature is. The mesh is written in the armature's space and in the scene's."""
        above = D.trs((3.0, -1.0, 2.0), turn((1, 0, 0), -90), UNIT)
        for mesh in (above, ONE):
            self.check(posed(), blended, above=above, mesh=mesh)

    def test_an_armature_in_centimetres(self):
        """0.01 on the node above the bones, whose own numbers are a hundred times larger."""
        above = D.trs((0.0, 0.0, 0.0), turn((1, 0, 0), -90), (0.01, 0.01, 0.01))
        world = posed()
        verts, idx = tubes(world, blended)
        # bones a hundred times as far apart under a hundredth of the size
        cm = [[[x * 100 if c == 3 and r < 3 else x for c, x in enumerate(row)] for r, row in enumerate(m)] for m in world]
        far = [(tuple(100 * c for c in p), n, w) for p, n, w in verts]
        write(self.path, cm, far, idx, above=above, mesh=above)
        docs, _, data, blob, _, warnings = T.cook([self.path], target=self.target, shaped=True)
        d = Decoder(T.TYPES).decode("keen::RenderModel", data)
        got = D.mirrored(D.cooked_posed(d, blob, self.h, world))
        self.assertLess(D.max_distance(got, [[v[0] for v in verts]]), CLOSE)
        self.assertEqual(warnings, [])

    def test_a_mirrored_and_a_stretched_mesh(self):
        """The mesh's own numbers are not the scene's: mirrored (its triangles turn round) or stretched (its normals are not turned as its vertices are)."""
        for size in ((-1.0, 1.0, 1.0), (2.0, 0.5, 1.0)):
            self.check(posed(), blended, mesh=D.trs((0.1, 0.2, 0.3), turn((0, 1, 0), 30), size))

    def test_the_nodes_show_another_pose(self):
        """An exporter may write the bones at rest and only the bind of the skin in the pose: the bind says it."""
        self.check(posed(), blended, nodes=rest())

    def test_a_mesh_that_hangs_under_a_bone(self):
        world = posed()
        verts, idx = tubes(world, lambda j, height, rnd: [(3, 1.0)])
        off, warnings, prim, _ = self.back(world, verts, idx, rigid=3)
        self.assertLess(off, CLOSE)
        self.assertEqual((warnings, {tuple(i) for i in prim["influences"]}), ([], {((3, 255),)}))

    def test_morph_targets_go_with_it(self):
        world = posed()
        verts, idx = tubes(world, blended)
        rnd = random.Random(3)
        morph = [tuple(0.1 * (rnd.random() - 0.5) for _ in range(3)) for _ in verts]
        write(self.path, world, verts, idx, morph=morph)
        docs = [S.gltf.read(self.path)]
        S.bind(docs[0], self.target, True)
        lods = [[dict(T.RM.prepare(p), material_slot=0) for p in docs[0]["primitives"]]]
        names, _ = S.morph_names(lods)
        self.assertEqual(names, ["Female"])
        desc, blob = T.RM.build(lods, [T.MATERIAL], T.BASE, "wing", None, skin={"hierarchy": T.SKELETON, "hierarchyJointCount": len(self.target), "globalScale": 1.0}, morphs=names)
        d = Decoder(T.TYPES).decode("keen::RenderModel", T.RM.encode(T.TYPES, desc))
        for raised in (0.0, 1.0):
            got = D.mirrored(D.cooked_posed(d, blob, self.h, world, shapes={"Female": raised}))
            want = [tuple(a + raised * b for a, b in zip(v[0], m)) for v, m in zip(verts, morph)]
            self.assertLess(D.max_distance(got, [want]), 3 * CLOSE)  # a delta is stored in 16 bits


class Said(Shaped):
    def test_a_model_bound_at_rest_is_as_without_it_and_nothing_is_said(self):
        verts, idx = tubes(rest(), blended)
        write(self.path, rest(), verts, idx)
        plain, shaped = (T.cook([self.path], target=self.target, shaped=on) for on in (False, True))
        self.assertEqual((plain[-1], shaped[-1]), ([], []))
        a, b = plain[0][0]["primitives"][0], shaped[0][0]["primitives"][0]
        self.assertLess(D.max_distance([a["positions"], a["normals"]], [b["positions"], b["normals"]]), 1e-5)
        self.assertEqual((a["indices"], a["influences"]), (b["indices"], b["influences"]))

    def test_without_it_the_messages_name_it(self):
        verts, idx = tubes(posed(), blended)
        write(self.path, posed(), verts, idx)
        *_, warnings = T.cook([self.path], target=self.target)
        self.assertEqual(len(warnings), 1)
        self.assertRegex(warnings[0], r'joints are not where skeleton.*kiln skeleton glider.*"shapedInPose": true')
        write(self.path, posed(), verts, idx, nodes=rest())
        with self.assertRaisesRegex(S.SkinError, r'don\'t agree on the bind pose.*"shapedInPose": true'):
            T.cook([self.path], target=self.target)

    def fold(self, degrees):
        """The last bone of an arm turned by so many degrees against the one before it, and a tube that hangs on both alike."""
        bend = [((0.0, 0.0, 0.0, 1.0), (0.0, 0.0, 0.0))] * len(REST)
        bend[3] = turn((1, 0, 0), degrees), (0.0, 0.0, 0.0)
        world = posed(bend)
        return (world, *tubes(world, lambda j, height, rnd: [(j, 1.0)] if j != 3 else [(3, 128 / 255), (2, 127 / 255)]))

    def test_a_blend_that_is_pressed_flat_takes_the_heaviest_bone(self):
        """Half a turn, half and half: no vertex comes back from that. It cooks, with numbers, and the message names the bones."""
        _, warnings, prim, _ = self.back(*self.fold(180))
        self.assertLess(max(abs(c) for p in prim["positions"] for c in p), 10)  # no infinity and no "not a number" either
        self.assertEqual(len(warnings), 1, warnings)
        self.assertRegex(warnings[0], r"24 vertices hang between bones .*\(j2_Bone2, j3_Bone3\)")

    def test_a_vertex_stored_far_from_its_bones_is_said(self):
        """Nearly half a turn: a vertex comes back to where it was shaped, from metres away."""
        off, warnings, _, _ = self.back(*self.fold(170))
        self.assertLess(off, 1e-3)
        self.assertEqual(len(warnings), 1, warnings)
        self.assertRegex(warnings[0], r"stored up to \d\.\d m from their bones \(j2_Bone2, j3_Bone3\)")

    def test_a_bone_scaled_to_nothing(self):
        verts, idx = tubes(posed(), blended)
        _, warnings, prim, _ = self.back(posed(), verts, idx, flat=(5,))
        self.assertRegex(warnings[0], "j5_Bone5: scaled to nothing")
        self.assertTrue(all(math.isfinite(c) for p in prim["positions"] for c in p))

    def test_a_skin_that_does_not_say_its_pose(self):
        verts, idx = tubes(posed(), blended)
        write(self.path, posed(), verts, idx, ibm=False)
        with self.assertRaisesRegex(S.SkinError, "no inverse bind matrices"):
            T.cook([self.path], target=self.target, shaped=True)


class Beside(Shaped):
    def test_a_cloths_colliders_go_with_their_bones(self):
        """physics.json is written in the file's axes, so a ball beside a bent arm has to be beside it at rest."""
        world = posed()
        verts, idx = tubes(world, one_bone)
        for above in (ONE, D.trs((3.0, -1.0, 2.0), turn((1, 0, 0), -90), UNIT)):
            write(self.path, world, verts, idx, above=above, mesh=above)
            moves = S.rest_moves(S.gltf.read(self.path), self.target)
            beside = (0.1, 0.2, -0.05)
            in_file = D.apply(D.mul(above, S._mirror(world[3])), beside)
            want = D.apply(S._mirror(rest()[3]), beside)
            ball = PH.Sphere(*in_file, 0.1, "j3")
            said = []
            made = steps._colliders(SimpleNamespace(cloth=[SimpleNamespace(colliders=[ball], where="cloth[0]")], colliders=lambda ball=ball: [ball]), self.target, moves=moves, said=said)
            c = made["spheres"][0]["center"]
            self.assertLess(math.dist((-c["x"], c["y"], c["z"]), want), 1e-5)
            self.assertEqual(said, [])
        del moves[3]
        self.assertEqual(steps._with_its_joint(moves, self.target, "j3", in_file, "x", said), in_file)
        self.assertRegex(said[0], "'j3' is not in the model's file")


class InARecipe(T.RecipeBase):
    """Through cook.json, on a skeleton step."""

    STEP = {"op": "model", "gltf": "src/posed.glb", "skeleton": "figure", "material": "@mat", "name": "wing", "stem": "wing"}

    def cooked(self, name, **more):
        p = self.mod(name, [self.SKEL, dict(self.STEP, **more)])
        self.pose(p.parent / "src" / "posed.glb", p.parent / "src" / "figure.glb")
        r = recipe.run(p, self.kfc, T.TYPES, update_manifest=True)
        self.assertTrue(r["ok"], json.dumps(r["steps"], indent=1)[:1500])
        d = Decoder(T.TYPES).decode("keen::RenderModel", (p.parent / "cooked/wing.bin").read_bytes())
        return r, d, json.loads((p.parent / "cooked/wing.model.json").read_text()), (p.parent / "cooked/wing.blob").read_bytes()

    def pose(self, out, source):
        """The sample's figure with an arm raised and its mesh bound there, as it would be shaped on a posed skeleton."""
        doc, blob = T.glb_parts(source)
        arm = next(n for n in doc["nodes"] if n["name"] == "arm_l")
        arm["rotation"] = list(turn((0, 0, 1), 100))
        world = S.gltf.world_matrices(doc["nodes"])
        skin = doc["skins"][0]
        a = doc["accessors"][skin["inverseBindMatrices"]]
        at = doc["bufferViews"][a["bufferView"]].get("byteOffset", 0) + a.get("byteOffset", 0)
        for i, j in enumerate(skin["joints"]):
            m = S.kmesh._inv_affine(world[j])
            struct.pack_into("<16f", blob, at + 64 * i, *[m[r][c] for c in range(4) for r in range(4)])
        T.write_glb(out, doc, blob)

    def test_worn_pose_is_a_setting_of_the_file(self):
        step = {"op": "worn", "model": "assets/src/posed.glb", "skeleton": "figure", "materials": {"*": "@mat"}}
        shaped = dict(step, shapedInPose=True, globalScale=1.25)

        def cook(name, *steps):
            p = self.mod(name, [self.SKEL, *steps])
            self.pose(p.parent / "src/posed.glb", p.parent / "src/figure.glb")
            report = recipe.run(p, self.kfc, T.TYPES, update_manifest=True)
            self.assertTrue(report["ok"])
            return {f.name: f.read_bytes() for f in (p.parent / "cooked").iterdir() if "report" not in f.name}

        # A look cannot select a pose. Only the last step writes the model that will be shown.
        off = dict(shaped, shapedInPose=False)
        self.assertNotEqual(cook("off", off), cook("on", shaped))
        self.assertEqual(cook("off-on", off, shaped), cook("on-alone", shaped))
        self.assertEqual(cook("on-off", shaped, off), cook("off-alone", off))
        # A different material mapping selects a model. It keeps the file's pose and scale when omitted.
        made = cook("other", dict(step, materials={"*": self.material}), shaped)
        (extra,) = json.loads(made["looks.v1.json"])["entries"]
        self.assertEqual(extra["patch"][0]["blob"], "cooked/assets_src_posed.blob")
        side = json.loads(made[Path(extra["file"]).stem + ".model.json"])
        self.assertEqual(side["globalScale"], 1.25)
        self.assertEqual(side["boundingBox"], json.loads(made["assets_src_posed.model.json"])["boundingBox"])

    def test_the_setting(self):
        plain_report, plain, _, plain_blob = self.cooked("shape-plain")
        self.assertTrue(any("shapedInPose" in w for w in plain_report["steps"][0]["warnings"]))
        _, off, _, off_blob = self.cooked("shape-off", shapedInPose=False)
        self.assertEqual((off["boundingBox"], off_blob), (plain["boundingBox"], plain_blob))
        report, d, side, blob = self.cooked("shape-on", shapedInPose=True)
        self.assertEqual(report["steps"][0]["warnings"], [])
        self.assertNotEqual(blob, plain_blob)
        # the box and what the side file says are the stored model's, not the shaped one's
        for end in ("min", "max"):
            for a in "xyz":  # the side file's numbers have more digits
                self.assertAlmostEqual(side["boundingBox"][end][a], d["boundingBox"][end][a], places=6)
        self.assertNotEqual(d["boundingBox"], plain["boundingBox"])
        report, wide, wide_side, wide_blob = self.cooked("shape-wide", shapedInPose=True, bounds={"min": [-9, 0, 0], "max": [0, 1, 0]})
        self.assertEqual((wide_blob, wide_side["boundingBox"]), (blob, side["boundingBox"]))
        self.assertAlmostEqual(wide["boundingBox"]["max"]["x"], 9, places=4)  # the file's -x is the game's x

    def test_a_server_says_the_same_box(self):
        _, _, side, _ = self.cooked("shape-client", shapedInPose=True)
        p = Path(self.tmp.name) / "shape-client" / "assets"
        target = S.Target.from_skeleton(K.from_gltf(T.Doc(p / "src/figure.glb")), side["skeleton"])
        said = json.loads(steps.server_side(None, T.TYPES, [str(p / "src/posed.glb")], side["guid"], "wing", target, shaped_in_pose=True))
        for end in ("min", "max"):
            for a in "xyz":
                self.assertAlmostEqual(said["boundingBox"][end][a], side["boundingBox"][end][a], places=6)

    def test_what_it_needs(self):
        for i, (more, why) in enumerate((({"shapedInPose": "flying"}, "shapedInPose 'flying'"), ({"shapedInPose": 1}, "shapedInPose 1"),
                                         ({"shapedInPose": True, "attach": "j2"}, "leave \"attach\" out"), ({"shapedInPose": True, "skeleton": None}, "name the skeleton"))):
            with self.assertRaisesRegex(recipe.RecipeError, why):
                recipe.load(self.mod(f"shape-bad{i}", [self.SKEL, dict(self.STEP, **more)]))
        with self.assertRaisesRegex(recipe.RecipeError, r"step 0 \(worn\).*leave \"attach\" out"):
            recipe.load(self.mod("shape-worn-bad", [{"op": "worn", "model": "assets/src/figure.glb", "attach": "Head", "shapedInPose": True}]))
        from cook import worn
        self.assertIs(worn.as_model_step({"op": "worn", "model": "assets/src/figure.glb", "shapedInPose": True, "materials": {"*": "m"}}, "/m/assets", "/m")["shapedInPose"], True)


if __name__ == "__main__":
    unittest.main()
