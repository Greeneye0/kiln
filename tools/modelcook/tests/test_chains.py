# SPDX-License-Identifier: MIT
"""Bone chains (cook/chains.py) without game files: skinned rigs with a pendant are cooked through steps.model and cook.json against the
made-up game of tests/fakegame.py and decoded with tools/kfc. 2- and 8-joint chains round-trip, 9 is refused, the packing's signed codes, the
palette (sorted ordinary joints and anchors, then reserved slots in chain order, never slot 0), the GUID rule, extents, fixed tuning, every
refusal (docs/kiln/modding/models.md#physics, docs/re/models.md section 9), and the canonical frame checked against a port of the research's evidence/chain_semantics.py.

    python3 -m unittest discover -s tools/modelcook/tests -p test_chains.py
"""
import hashlib
import json
import math
import struct
import sys
import tempfile
import unittest
from unittest import mock
from pathlib import Path

HERE = Path(__file__).resolve().parent
TOOLS = HERE.parent.parent
sys.path[:0] = [str(HERE), str(HERE.parent), str(TOOLS / "kfc"), str(TOOLS / "kfc" / "tests"), str(TOOLS / "animcook")]

import fakegame  # noqa: E402
from heldrows import held  # noqa: E402
from anicook import skeleton as K  # noqa: E402
from anicook.gltfdoc import Doc  # noqa: E402
from anicook.graphgen import derive  # noqa: E402
from cook import chains as CH, physics as PH, recipe, rendermodel as RM, skin as S, steps  # noqa: E402
from kfc.blob import Decoder  # noqa: E402
from kfc.refl import TypeDb  # noqa: E402
from test_cloth_model import write_gltf  # noqa: E402

NEW = "77777777-0000-4000-8000-000000000007"
SKELETON = "aaaaaaaa-0000-4000-8000-000000000002"
CHAINS_ON = frozenset({"modelcook.chains2"})
# spec hashes of chains with the optional fields, the same in managed/tests/Kiln.Blocks.Tests/ModelPhysicsTests.cs
TUNED = "7f7e0d38227865caa6a39a07dd65e6086d6d0b8fcb07410c9193024c1b247e06"
WINDY = "869d53a7e4559ac9dc3cac89456fe220cf80edcd6a418baf36a9f7e7180a5f0e"
TUNED_WINDY = "4ab8eb3af9fdd2c8b5b2a292fec3eb7b374b76ab52bfb68ae86ce22904e68ac6"
TUNED_ONE_WITH_A_SPHERE = "ae42f3043bf4574a76b77db09ad8c3a90f49c199d9cfd3f29fa5ecf76a2a82e8"
# what tests/test_chains.py's recorded rig cooked to before the four chain fields of 0.2.0-dev.33.34
RECORDED = {"cooked/recorded.bin": "c9bdfbcdaca754eec8ed2052305a87a8fa9619ca74ddb3748e34559a1cb4188d",
            "cooked/recorded.blob": "3c5b2eed6205004fd971c9bba485f2b348be8fb1dc4d81ffb795d668f0442ed2",
            "cooked/recorded.model.json": "901d45c6a50825e8052b1609ae4554be12401d8d115a13c8ffd8e9a051bc7e04"}
RECORDED_SPEC = "e37f40adce45aa99d1e6e517d409cb9f9f0002ce85a7fc04c5425dc158a80b57"


def quat(axis, deg):
    s = math.sin(math.radians(deg) / 2)
    n = math.sqrt(sum(a * a for a in axis))
    return [axis[0] / n * s, axis[1] / n * s, axis[2] / n * s, math.cos(math.radians(deg) / 2)]


def rig(path, links=3, extra=(), scale=None, side_child=False, second=None, morph=False, link=None, cape=False):
    """A skinned glTF: root -> spine (y 1.5) -> p0 .. p<links-1> hanging down and turning, plus `extra` joints under spine (name list), and with
    second=n a second pendant q0..q<n-1> under spine declared before the first in the file (its joints get lower skeleton indices). Every joint
    carries the vertices of a small quad at its place; vertices of spine and root too. -> (joint names in skin order)."""
    nodes = [{"name": "root", "children": [1]}, {"name": "spine", "translation": [0, 1.5, 0], "rotation": quat((0, 1, 0), 20), "children": []}]
    names = ["root", "spine"]

    def hang(prefix, n, under, first_offset, turn):
        idx = []
        parent = under
        for i in range(n):
            ni = len(nodes)
            step = (link(i) if link else None) or [0.03 * i, -0.25, 0.02 * i]
            node = {"name": f"{prefix}{i}", "translation": first_offset if i == 0 else step, "rotation": quat(turn, 12 + 7 * i), "children": []}
            if scale and i == 1:
                node["scale"] = scale
            nodes.append(node)
            nodes[parent]["children"].append(ni)
            names.append(node["name"])
            idx.append(ni)
            parent = ni
        return idx

    if second:
        hang("q", second, 1, [-0.2, -0.1, 0.05], (0, 0, 1))
    hang("p", links, 1, [0.15, -0.1, 0.1], (1, 0, 0.3))
    for e in extra:
        ni = len(nodes)
        nodes.append({"name": e, "translation": [0, 0.2, 0], "children": []})
        nodes[1]["children"].append(ni)
        names.append(e)
    if side_child:
        ni = len(nodes)
        nodes.append({"name": "side", "translation": [0.1, 0, 0], "children": []})
        nodes[names.index("p1")]["children"].append(ni)
        names.append("side")
    write_rig(path, nodes, morph=morph, cape=cape)
    return names


def write_rig(path, nodes, morph=False, cape=False):
    """`nodes` (all of them joints) as a skinned glTF: a small quad on every joint, rigid on it."""
    # world matrices (rows) to place vertices and inverse binds
    import cook.gltf as G
    world = G.world_matrices(nodes)
    joints = list(range(len(nodes)))
    pos, idx, js, ws = [], [], [], []
    for j in joints:
        w = world[j]
        c = (w[0][3], w[1][3], w[2][3])
        base = len(pos)
        for dx, dy in ((-0.04, -0.04), (0.04, -0.04), (-0.04, 0.04), (0.04, 0.04)):
            pos.append((c[0] + dx, c[1] + dy, c[2]))
            js.append((j, 0, 0, 0))
            ws.append((1.0, 0, 0, 0))
        idx += [base, base + 1, base + 2, base + 2, base + 1, base + 3]
    ibm = []
    for w in world:
        r = [[w[i][k] for k in range(3)] for i in range(3)]
        t = [w[i][3] for i in range(3)]
        # inverse of an affine with possible scale: invert the 3x3
        det = (r[0][0] * (r[1][1] * r[2][2] - r[1][2] * r[2][1]) - r[0][1] * (r[1][0] * r[2][2] - r[1][2] * r[2][0]) + r[0][2] * (r[1][0] * r[2][1] - r[1][1] * r[2][0]))
        ri = [[(r[(j + 1) % 3][(i + 1) % 3] * r[(j + 2) % 3][(i + 2) % 3] - r[(j + 1) % 3][(i + 2) % 3] * r[(j + 2) % 3][(i + 1) % 3]) / det for j in range(3)] for i in range(3)]
        ti = [-sum(ri[i][k] * t[k] for k in range(3)) for i in range(3)]
        ibm.append([ri[0] + [ti[0]], ri[1] + [ti[1]], ri[2] + [ti[2]], [0, 0, 0, 1]])
    nodes.append({"name": "body", "mesh": 0, "skin": 0})
    prim = {"positions": pos, "indices": idx, "joints": js, "weights": ws}
    if morph:
        prim["morphs"] = {"Female": [(0, 0.001, 0)] * len(pos)}
    prims = [prim]
    if cape:  # a second primitive: a 2 x 1 cape on the spine, its top row on the spine, its bottom on root
        sp = world[1]
        cpos = [(sp[0][3] + x * 0.2, sp[1][3] - y * 0.3, sp[2][3] - 0.1) for y in range(2) for x in range(3)]
        prims.append({"positions": cpos, "indices": [0, 3, 1, 1, 3, 4, 1, 4, 2, 2, 4, 5], "joints": [(1, 0, 0, 0)] * 3 + [(0, 0, 0, 0)] * 3,
                      "weights": [(1.0, 0, 0, 0)] * 6})
    write_gltf(path, [prims], nodes, skins=[{"joints": joints, "ibm": ibm}])


def horse(path):
    """The joints the mane and tail example of docs/kiln/modding/models.md names, roughly where a horse has them (glTF: y up, +z forward).
    -> joint names in skin order."""
    tree = [("root", None, (0, 0, 0)), ("pelvis", "root", (0, 1.15, -0.45)), ("spine", "pelvis", (0, 0.05, 0.55)), ("neck_1", "spine", (0, 0.2, 0.35)),
            ("neck_2", "neck_1", (0, 0.22, 0.17)), ("mane_0", "neck_2", (0, 0.14, -0.1)), ("mane_1", "mane_0", (0, -0.15, -0.08)),
            ("mane_2", "mane_1", (0, -0.15, -0.08)), ("tail_0", "pelvis", (0, 0.1, -0.28)), ("tail_1", "tail_0", (0, -0.2, -0.1)),
            ("tail_2", "tail_1", (0, -0.22, -0.06)), ("tail_3", "tail_2", (0, -0.22, -0.02))]
    names = [n for n, _, _ in tree]
    nodes = [{"name": n, "translation": list(t), "children": []} for n, _, t in tree]
    for i, (_, parent, _) in enumerate(tree):
        if parent is not None:
            nodes[names.index(parent)]["children"].append(i)
    write_rig(path, nodes)
    return names


def physics(model, *chains, **kw):
    return PH.parse({"format": 1, "models": {model: {"chains": [dict(rootJoint=r, tipJoint=t, **kw) for r, t in chains]}}}).get(model)


class Game:
    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory()
        cls.dir = Path(cls.tmp.name)
        cls.types = fakegame.types()
        cls.k = fakegame.build(cls.dir / "game", "client", cls.types)

    @classmethod
    def tearDownClass(cls):
        cls.k.close()
        cls.tmp.cleanup()

    def cook(self, path, phys, features=CHAINS_ON, mod="chain-mod", target=None, types=None, **kw):
        target = target or S.Target.from_skeleton(K.from_gltf(Doc(path)), SKELETON)
        files, entries, report = steps.model(self.k, types or self.types, [str(path)], None, guid=NEW, mode="new", material=fakegame.MATERIAL,
                                             target=target, physics=phys, features=features, mod=mod, **kw)
        data, blob = files[report["bin"]], files[report["blob"]]
        return Decoder(self.types).decode("keen::RenderModel", data), data, blob, report, target


# ---- a port of the research's evidence/chain_semantics.py (global anchor, shortest arc): independent of cook/chains.py's math ----

def _R(m):
    return [[m["rot"][c][r] for c in "xyz"] for r in "xyz"]


def _mv(a, v):
    return [sum(a[i][j] * v[j] for j in range(3)) for i in range(3)]


def _mm(a, b):
    return [[sum(a[i][k] * b[k][j] for k in range(3)) for j in range(3)] for i in range(3)]


def _tr(a):
    return [list(x) for x in zip(*a)]


def _rot_dir(v):
    a = [0, -1.0, 0]
    n = math.sqrt(sum(x * x for x in v))
    b = [x / n for x in v]
    c = sum(x * y for x, y in zip(a, b))
    if c < -0.999999:
        return [[-1.0, 0, 0], [0, -1.0, 0], [0, 0, 1.0]]
    w = [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]]
    K_ = [[0, -w[2], w[1]], [w[2], 0, -w[0]], [-w[1], w[0], 0]]
    K2 = _mm(K_, K_)
    I_ = [[1.0, 0, 0], [0, 1.0, 0], [0, 0, 1.0]]
    return [[I_[i][j] + K_[i][j] + K2[i][j] / (1 + c) for j in range(3)] for i in range(3)]


def semantics_positions(c, i):
    """chain_semantics.py's global-shortest candidate for chain i of decoded ChainData c."""
    ch = c["chains2"][i]
    a = c["anchorDefaultPose"][i]
    r, p = _R(a), [a["pos"][k] for k in "xyz"]
    pts = []
    for m in c["modelMatrices"][ch["jointBeginIndex"]:ch["jointEndIndex"]]:
        p = [x + y for x, y in zip(p, _mv(r, [m["pos"][k] for k in "xyz"]))]
        r = _mm(r, _R(m))
        pts.append(p)
    canonical = _rot_dir([x - y for x, y in zip(pts[1], pts[0])])
    return [_mv(_tr(canonical), [x - y for x, y in zip(v, pts[0])]) for v in pts[1:]]


def semantics_codes(v, extent):
    q = extent / 511000.0
    return [max(-512, min(511, math.floor(x / q + .5) if x >= 0 else math.ceil(x / q - .5))) for x in v]


class Packing(unittest.TestCase):
    def test_codes_and_bits(self):
        self.assertEqual(CH.pack((0.0, 0.0, 0.0), 100), 0)
        self.assertEqual(CH.codes(CH.pack((0.1, -0.1, 0.0), 100)), (511, -511, 0))
        # saturation: beyond the extent the code stays at -512 / 511, never wraps
        self.assertEqual(CH.codes(CH.pack((1.0, -1.0, 0.0), 100)), (511, -512, 0))
        w = CH.pack((-1.0, 0.0, 1.0), 100)
        self.assertEqual(w & 0x3FF, 0x200)  # -512, two's complement in 10 bits
        self.assertEqual((w >> 20) & 0x3FF, 0x1FF)
        self.assertEqual(CH.unpack(w, 100), (-512 * 100 / 511000, 0.0, 511 * 100 / 511000))
        # round half away from zero
        half = 0.5 * 100 / 511000
        self.assertEqual(CH.codes(CH.pack((half, -half, 0.0), 100))[:2], (1, -1))

    def test_shortest_arc(self):
        for d in [(0, -1, 0), (1, 0, 0), (0, 0, 1), (0.3, -0.8, 0.2), (0, 1, 0), (1e-9, 1, 0)]:
            n = math.sqrt(sum(x * x for x in d))
            d = tuple(x / n for x in d)
            r = CH.quat_matrix(CH.shortest_arc(d))
            got = [sum(r[i][k] * (0, -1, 0)[k] for k in range(3)) for i in range(3)]
            for a, b in zip(got, d):
                self.assertAlmostEqual(a, b, places=6)
        self.assertEqual(CH.shortest_arc((0.0, 1.0, 0.0)), (0.0, 0.0, -1.0, 0.0))  # the client's axis for the half turn


class Chains(Game, unittest.TestCase):
    def test_a_three_joint_pendant(self):
        path = self.dir / "pendant.gltf"
        names = rig(path, links=3)
        phys = physics("models/pendant.gltf", ("p0", "p2"), particleMassKg=0.5, stiffness=20000, bendStiffness=7, damping=0.05, particleRadius=0.0125)
        d, data, blob, r, target = self.cook(path, phys)
        self.assertTrue(r["ok"], json.dumps({k: v for k, v in r["checks"].items() if not v}))
        for k in ("chain_lists_agree", "chain_rest_within_a_code_step", "joint_map_consistent", "every_map_entry_carries_weight"):
            self.assertIs(r["checks"][k], True, k)
        c = d["chain"]
        ch = c["chains2"][0]
        cfg = ch["config"]
        # palette: root and spine carry weight and spine anchors (sorted), then p0 p1 p2's reserved slots holding 0
        spine, p0, p1, p2 = (names.index(n) for n in ("spine", "p0", "p1", "p2"))
        self.assertEqual(d["skinningMap"], [0, spine, 0, 0, 0])
        self.assertEqual(d["jointCount"], 5)
        self.assertEqual(list(c["joints"]), [2, 3, 4])
        self.assertEqual(c["anchorHierarchyJoints"], [spine])
        self.assertEqual((ch["jointBeginIndex"], ch["jointEndIndex"], cfg["count"], len(cfg["restPosition"])), (0, 3, 3, 2))
        # the render skin: a vertex on p1 points at p1's reserved slot, one on spine at spine's sorted slot
        st = d["skinningData"]["start"]
        self.assertEqual(blob[st + 8 * 4 * p1], 3)
        self.assertEqual(blob[st + 8 * 4 * spine], 1)
        # tuning: asked for, and fixed
        self.assertEqual((cfg["stiffness"], cfg["bendStiffness"], cfg["inverseMass"], cfg["damping"], cfg["particleRadius"]), (20000.0, 7.0, 2.0, struct.unpack("<f", struct.pack("<f", 0.05))[0], 13))
        self.assertEqual((cfg["stretchLimit"], cfg["compressionLimit"], cfg["linearInertiaHorizontal"], cfg["linearInertiaVertical"], cfg["bendStiffnessTipScale"], cfg["gravityScale"]),
                         (1.0, struct.unpack("<f", struct.pack("<f", 0.7))[0], 6554, 6554, 255, 100))
        self.assertEqual(cfg["angleLimitCos"], [0] * 7)
        self.assertEqual(cfg["motionRadius"], [1.0, 2.0, 3.0, 3.0, 3.0, 3.0, 3.0])
        self.assertTrue(ch["propagateRotation"])
        self.assertEqual((ch["colliderIndex"], len(c["chainColliders"])), (0, 1))
        self.assertEqual(c["chainColliders"][0], {"hasSkinning": False, "spheres": [], "capsules": []})
        for k in ("chains", "configs", "anchorRestPosition", "restPosition", "constraintJoints", "constraints"):
            self.assertEqual(c[k], [], k)
        # GUID: the mod's namespace, model-chain:, the canonical JSON of [model, root, tip]
        self.assertEqual(ch["guid"], derive("chain-mod", "model-chain", '["models/pendant.gltf","p0","p2"]'))
        # extents: ceil(1000 E) of the canonical rest shape, ceil(2000 L) of the links
        b = [target.bind[j] for j in (p0, p1, p2)]
        reach = sum(math.dist(CH.pos(b[i]), CH.pos(b[i - 1])) for i in (1, 2))
        self.assertEqual(cfg["extentMaxAllowedDist"], math.ceil(2000 * reach))
        exp = semantics_positions(c, 0)
        self.assertEqual(cfg["extentRestPosition"], math.ceil(1000 * max(abs(x) for v in exp for x in v)))
        # the frame: the research's own reconstruction of the stored matrices gives the packed codes, code for code
        self.assertEqual([CH.codes(w) for w in cfg["restPosition"]], [tuple(semantics_codes(v, cfg["extentRestPosition"])) for v in exp])
        # and the stored local matrices rebuild the bind pose of the skeleton (float32)
        rebuilt = CH.matrix_of(c["anchorDefaultPose"][0])
        for k, j in enumerate((p0, p1, p2)):
            rebuilt = CH.mul(rebuilt, CH.matrix_of(c["modelMatrices"][k]))
            for row in range(3):
                for col in range(4):
                    self.assertAlmostEqual(rebuilt[row][col], target.bind[j][row][col], places=5)
            inv = CH.matrix_of(c["skinToJointMatrix"][k])
            ident = CH.mul(inv, target.bind[j])
            for row in range(3):
                for col in range(4):
                    self.assertAlmostEqual(ident[row][col], 1.0 if row == col else 0.0, places=5)
        self.assertEqual(r["chains"][0]["slots"], [2, 3, 4])

    def test_a_chain_with_spheres(self):
        path = self.dir / "mane.gltf"
        names = rig(path, links=3)
        ball = {"type": "sphere", "x": 0.2, "y": 1.4, "z": 0.1, "radius": 0.12, "joint": "spine"}
        def ask(colliders):
            return PH.parse({"format": 1, "models": {"models/mane.gltf": {"chains": [{"rootJoint": "p0", "tipJoint": "p2", "colliders": colliders}]}}}).get("models/mane.gltf")
        d, _, _, r, _ = self.cook(path, ask([ball] * 4))
        self.assertTrue(r["ok"], json.dumps({k: v for k, v in r["checks"].items() if not v}))
        col = d["chain"]["chainColliders"][0]
        self.assertEqual((col["hasSkinning"], len(col["spheres"]), col["capsules"], r["chains"][0]["colliders"]), (True, 4, [], 4))
        # as a cloth's sphere: the bind pose in the game's space (x mirrored once), the skeleton's joint with all its weight
        one = col["spheres"][0]
        for got, want in zip((one["center"]["x"], one["center"]["y"], one["center"]["z"], one["radius"]), (-0.2, 1.4, 0.1, 0.12)):
            self.assertAlmostEqual(got, want, places=5)
        self.assertEqual((list(one["skinningData"]["jointIndices"]), list(one["skinningData"]["jointWeights"])),
                         ([names.index("spine"), 0, 0, 0], [255, 0, 0, 0]))
        self.assertEqual([w for w in r["warnings"] if "spheres" in w], [])
        d, _, _, r, _ = self.cook(path, ask([ball] * 5))  # the game uses none of the five: said, not refused
        self.assertTrue(r["ok"], json.dumps({k: v for k, v in r["checks"].items() if not v}))
        self.assertEqual(len(d["chain"]["chainColliders"][0]["spheres"]), 5)
        self.assertEqual(len([w for w in r["warnings"] if "chains[0].colliders: 5 spheres" in w]), 1)
        with self.assertRaisesRegex(PH.PhysicsError, r"colliders\[0\]\.type: a chain collides with spheres only"):
            ask([{"type": "capsule", "a": {}, "b": {}}])
        for joint, message in ((None, r"colliders\[0\]\.joint: the model is skinned"), ("wing", r"'wing' is not a joint of skeleton")):
            with self.assertRaisesRegex(steps.StepError, message):
                self.cook(path, ask([dict(ball, joint=joint)]))
        # a sphere on a swinging joint cooks and warns (the game moves it by the animated pose, not the swing)
        d, _, _, r, _ = self.cook(path, ask([dict(ball, joint="p1")]))
        self.assertTrue(r["ok"], json.dumps({k: v for k, v in r["checks"].items() if not v}))
        self.assertEqual(len(d["chain"]["chainColliders"][0]["spheres"]), 1)
        self.assertTrue(any("joint 'p1' swings in" in w and "animated pose" in w for w in r["warnings"]), r["warnings"])

    def test_the_docs_mane_and_tail_cooks(self):
        page = (TOOLS.parent / "docs" / "kiln" / "modding" / "models.md").read_text(encoding="utf-8")
        example = page.split("### A mane and a tail", 1)[1].split("```json", 1)[1].split("```", 1)[0]
        path = self.dir / "horse.gltf"
        horse(path)
        d, _, _, r, _ = self.cook(path, PH.loads(example).get("models/horse.gltf"))
        self.assertTrue(r["ok"], json.dumps({k: v for k, v in r["checks"].items() if not v}))
        self.assertEqual([(c["root"], c["tip"], c["joints"], c["anchor"], c["colliders"]) for c in r["chains"]],
                         [("mane_0", "mane_2", 3, "neck_2", 2), ("tail_0", "tail_3", 4, "pelvis", 2)])
        self.assertEqual([len(x["spheres"]) for x in d["chain"]["chainColliders"]], [2, 2])

    def test_a_chain_without_spheres_is_written_and_hashed_as_before(self):
        plain = physics("models/pendant.gltf", ("p0", "p2"))
        self.assertNotIn("colliders", plain.to_json()["chains"][0])
        self.assertEqual(PH.spec_bytes(plain).count(b"l7["), 1)
        with_one = PH.parse({"format": 1, "models": {"models/pendant.gltf": {"chains": [
            {"rootJoint": "p0", "tipJoint": "p2", "colliders": [{"type": "sphere", "x": 0, "y": 1, "z": 0, "radius": 0.1, "joint": "spine"}]}]}}}).get("models/pendant.gltf")
        self.assertIn(b"l8[", PH.spec_bytes(with_one))
        self.assertNotEqual(PH.spec_hash(plain), PH.spec_hash(with_one))

    def test_chains_that_ask_for_nothing_new_cook_to_the_recorded_bytes(self):
        """Recorded before gravityScale, angleLimit, reach and inertia came (0.2.0-dev.33.34): a mod that gives none of them cooks, and is
        hashed, as it always was."""
        path = self.dir / "recorded.gltf"
        rig(path, links=3, extra=("tail",))
        phys = PH.parse({"format": 1, "models": {"models/recorded.gltf": {"chains": [{"rootJoint": "p0", "tipJoint": "p2", "bendStiffness": 60, "colliders": [
            {"type": "sphere", "x": 0.2, "y": 1.4, "z": 0.1, "radius": 0.12, "joint": "spine"}]}]}}}).get("models/recorded.gltf")
        files, _, _ = steps.model(self.k, self.types, [str(path)], None, guid=NEW, mode="new", material=fakegame.MATERIAL,
                                  target=S.Target.from_skeleton(K.from_gltf(Doc(path)), SKELETON), physics=phys, features=CHAINS_ON, mod="chain-mod")
        self.assertEqual(({name: hashlib.sha256(b).hexdigest() for name, b in files.items()}, PH.spec_hash(phys)), (RECORDED, RECORDED_SPEC))

    def test_the_four_fields_a_chain_may_give_are_stored_as_the_games_numbers(self):
        path = self.dir / "tune.gltf"
        rig(path, links=3)

        def ask(**kw):
            return PH.parse_model("tune.gltf", {"chains": [dict({"rootJoint": "p0", "tipJoint": "p2"}, **kw)]}, "x")

        def config(**kw):
            d, _, _, r, _ = self.cook(path, ask(**kw))
            self.assertTrue(r["ok"], json.dumps({k: v for k, v in r["checks"].items() if not v}))
            c = d["chain"]["chains2"][0]["config"]
            return (c["gravityScale"], list(c["angleLimitCos"]), [round(v, 4) for v in c["motionRadius"]],
                    c["linearInertiaHorizontal"], c["linearInertiaVertical"])

        usual = [1, 2, 3, 3, 3, 3, 3]
        self.assertEqual(config(gravityScale=0.2, angleLimit=40, reach=[0.1, 0.25], inertia=0.5), (20, [57869] * 7, [0.1] + [0.25] * 6, 16384, 16384))
        self.assertEqual(config(gravityScale=2.55, angleLimit=0, reach=0.5, inertia=2), (255, [65535] * 7, [0.5] * 7, 65535, 65535))
        self.assertEqual(config(gravityScale=0, angleLimit=180, inertia=0), (0, [0] * 7, usual, 0, 0))
        self.assertEqual(config(), (100, [0] * 7, usual, 6554, 6554))
        for kw, message in (({"gravityScale": 2.6}, r"gravityScale: 2.6 is outside \[0, 2.55\]"), ({"gravityScale": -0.1}, r"gravityScale: -0.1"),
                            ({"angleLimit": 181}, r"angleLimit: 181 is outside \[0, 180\]"), ({"inertia": 2.1}, r"inertia: 2.1 is outside \[0, 2\]"),
                            ({"reach": []}, r"reach: 0 values"), ({"reach": [1] * 8}, r"reach: 8 values"), ({"reach": [1, -1]}, r"reach\[1\]: -1.0 must be 0 or more"),
                            ({"reach": "far"}, r"reach: 'far' is not a number")):
            with self.assertRaisesRegex(PH.PhysicsError, message):
                ask(**kw)

    def test_the_four_fields_are_part_of_the_request(self):
        """tests/ModelPhysicsTests.cs of Kiln.Blocks hashes the same requests to the same values."""
        def of(**kw):
            return PH.parse_model("m.gltf", {"chains": [dict({"rootJoint": "a", "tipJoint": "b"}, **kw)]}, "x")

        ball = {"type": "sphere", "x": 0.2, "y": 1.4, "z": 0.1, "radius": 0.12, "joint": "spine"}
        self.assertIn(b"l7[", PH.spec_bytes(of()))
        all_four = of(gravityScale=0.2, angleLimit=40, reach=[0.1, 0.25], inertia=0.5)
        self.assertIn(b"l9[", PH.spec_bytes(all_four))
        self.assertIn(b"l0[]l4[l2[s12:gravityScale;", PH.spec_bytes(all_four))
        self.assertEqual((PH.spec_hash(all_four), PH.spec_hash(of(reach=0.5, colliders=[ball]))), (TUNED, TUNED_ONE_WITH_A_SPHERE))

    def test_wind_is_the_games_own_air_resistance_and_a_mark(self):
        """`wind` becomes the line's dragCoefficient, times the mass so that it doesn't change the lean, and three bytes the game reads nothing from,
        by which Kiln knows the line (native/services/visuals/line_wind_core.h). 0 and no `wind` are the same bytes and the same request."""
        path = self.dir / "wind.gltf"
        rig(path, links=3, second=2)

        def ask(**kw):
            return PH.parse_model("wind.gltf", {"chains": [dict({"rootJoint": "p0", "tipJoint": "p2"}, **kw), {"rootJoint": "q0", "tipJoint": "q1"}]}, "x")

        def cooked(**kw):
            d, data, _, r, _ = self.cook(path, ask(**kw))
            self.assertTrue(r["ok"], json.dumps({k: v for k, v in r["checks"].items() if not v}))
            return [c["config"]["dragCoefficient"] for c in d["chain"]["chains2"]], CH.wind_marks(data), data, r

        drag, marks, plain, r = cooked()
        self.assertEqual((drag, marks), ([0, 0], [False, False]))
        self.assertNotIn("wind", r["chains"][0])
        drag, marks, none, _ = cooked(wind=0)
        self.assertEqual((drag, marks, none), ([0, 0], [False, False], plain))
        self.assertEqual(PH.spec_hash(ask(wind=0)), PH.spec_hash(ask()))
        self.assertNotIn("wind", ask(wind=0).to_json()["chains"][0])
        drag, marks, windy, r = cooked(wind=1)
        self.assertEqual((drag[1], marks), (0, [True, False]))
        self.assertAlmostEqual(drag[0], CH.WIND_PER_SECOND, places=6)
        self.assertEqual((r["chains"][0]["wind"], "wind" in r["chains"][1]), (1.0, False))
        self.assertEqual(len(windy), len(plain))
        self.assertIn(sum(a != b for a, b in zip(plain, windy)), range(4, 8))  # the mark, and the bytes of the number that aren't 0
        self.assertAlmostEqual(cooked(wind=2, particleMassKg=0.25)[0][0], CH.WIND_PER_SECOND * 0.5, places=6)
        self.assertTrue(cooked(wind=1e-30)[1][0])
        self.assertEqual((CH.without_marks(windy) != windy, CH.without_marks(plain)), (True, plain))
        at = CH._chain2_offsets(windy)[0]
        broken = windy[:at + 1] + b"KW2" + windy[at + 4:]
        self.assertEqual(CH.without_marks(broken), broken)  # only Kiln's own mark is let through by the cook's last check

    def test_a_wind_no_number_can_break(self):
        """A step mixes in min(1, inverseMass * drag * h) of the air: past WIND_MOST nothing changes any more, and the product stays a number."""
        def config(**kw):
            c = PH.parse_model("m.gltf", {"chains": [dict({"rootJoint": "a", "tipJoint": "b"}, **kw)]}, "x").chains[0]
            cfg = dict(CH.CONFIG, inverseMass=1.0 / c.particle_mass_kg)
            CH._tune(cfg, c)
            return CH.f32(cfg["inverseMass"]) * CH.f32(cfg["dragCoefficient"])

        for wind in (3.4e38, 1e30, 1e7):
            for mass in (1e-37, 0.001, 1, 100, 3e38):
                self.assertLessEqual(config(wind=wind, particleMassKg=mass), CH.WIND_MOST * 1.001, (wind, mass))
        self.assertAlmostEqual(config(wind=1e30), CH.WIND_MOST)
        for wind, message in ((-0.1, r"wind: -0.1 must be 0 or more"), (float("nan"), r"wind: nan does not fit"), (1e39, r"wind: 1e\+39 does not fit"),
                              ("strong", r"wind: 'strong' is not a number"), (True, r"wind: True is not a number")):
            with self.assertRaisesRegex(PH.PhysicsError, message):
                config(wind=wind)

        def said(wind):
            return [w for w in PH.warnings(PH.parse_model("m.gltf", {"chains": [{"rootJoint": "a", "tipJoint": "b", "wind": wind}]}, "x")) if "wind" in w]

        self.assertEqual((said(1), said(10)), ([], []))
        self.assertRegex(said(10.5)[0], r"wind: 10.5 is outside \[0, 10\]")

    def test_wind_is_part_of_the_request(self):
        """tests/ModelPhysicsTests.cs of Kiln.Blocks hashes the same requests to the same values."""
        def of(**kw):
            return PH.parse_model("m.gltf", {"chains": [dict({"rootJoint": "a", "tipJoint": "b"}, **kw)]}, "x")

        self.assertIn(b"l9[", PH.spec_bytes(of(wind=1)))
        self.assertIn(b"l0[]l1[l2[s4:wind;", PH.spec_bytes(of(wind=1)))
        self.assertEqual((PH.spec_hash(of(wind=1)), PH.spec_hash(of(gravityScale=0.2, angleLimit=40, reach=[0.1, 0.25], inertia=0.5, wind=1.5))), (WINDY, TUNED_WINDY))

    def test_two_and_eight_joints_and_nine_refused(self):
        for links in (2, 8):
            with self.subTest(links=links):
                path = self.dir / f"p{links}.gltf"
                rig(path, links=links)
                d, _, _, r, _ = self.cook(path, physics(f"m{links}.gltf", ("p0", f"p{links - 1}")))
                self.assertTrue(r["ok"], json.dumps({k: v for k, v in r["checks"].items() if not v}))
                cfg = d["chain"]["chains2"][0]["config"]
                self.assertEqual((cfg["count"], len(cfg["restPosition"]), len(d["chain"]["joints"])), (links, links - 1, links))

    def test_nine_joints_overrun_the_engine_and_are_refused(self):
        path = self.dir / "p9.gltf"
        rig(path, links=9)
        with self.assertRaisesRegex(steps.StepError, r"chains\[0\]: 'p0' to 'p8' is 9 joints: a chain has at most 8 .*overrun"):
            self.cook(path, physics("m9.gltf", ("p0", "p8")))
        rig(path, links=12)
        with self.assertRaisesRegex(steps.StepError, r"'p0' to 'p11' is 12 joints"):
            self.cook(path, physics("m9.gltf", ("p0", "p11")))

    def test_the_palette_is_not_coalesced_and_slot_0_never_swings(self):
        """Two chains: q (lower skeleton indices, declared second) and p (declared first). Reserved slots follow the declaration, not the skeleton."""
        path = self.dir / "two.gltf"
        names = rig(path, links=3, second=2)
        d, _, _, r, _ = self.cook(path, physics("two.gltf", ("p0", "p2"), ("q0", "q1")))
        self.assertTrue(r["ok"], json.dumps({k: v for k, v in r["checks"].items() if not v}))
        ordinary = [names.index("root"), names.index("spine")]
        self.assertEqual(d["skinningMap"], ordinary + [0] * 5)
        self.assertEqual(list(d["chain"]["joints"]), [2, 3, 4, 5, 6])  # p0 p1 p2, then q0 q1
        self.assertEqual([(c["jointBeginIndex"], c["jointEndIndex"]) for c in d["chain"]["chains2"]], [(0, 3), (3, 5)])
        self.assertEqual([c["colliderIndex"] for c in d["chain"]["chains2"]], [0, 1])  # one (empty) collider per chain, as the game's
        self.assertEqual(len(d["chain"]["chainColliders"]), 2)
        self.assertNotIn(0, d["chain"]["joints"])
        self.assertLess(names.index("q0"), names.index("p0"))

    def test_an_unweighted_anchor_is_in_the_palette(self):
        path = self.dir / "anchor.gltf"
        rig(path, links=2)
        doc = json.loads(path.read_text())
        # take the spine's vertices onto the root: spine anchors the chain and carries no weight
        import base64
        raw = bytearray(base64.b64decode(doc["buffers"][0]["uri"].split(",", 1)[1]))
        jacc = doc["accessors"][doc["meshes"][0]["primitives"][0]["attributes"]["JOINTS_0"]]
        at = doc["bufferViews"][jacc["bufferView"]]["byteOffset"]
        for v in range(4, 8):
            raw[at + 4 * v] = 0
        doc["buffers"][0]["uri"] = "data:application/octet-stream;base64," + base64.b64encode(bytes(raw)).decode()
        path.write_text(json.dumps(doc))
        d, _, _, r, _ = self.cook(path, physics("anchor.gltf", ("p0", "p1")))
        self.assertTrue(r["ok"], json.dumps({k: v for k, v in r["checks"].items() if not v}))
        self.assertEqual(d["skinningMap"], [0, 1, 0, 0])

    def test_lods_share_the_palette(self):
        path = self.dir / "lod0.gltf"
        rig(path, links=3)
        target = S.Target.from_skeleton(K.from_gltf(Doc(path)), SKELETON)
        files, _, r = steps.model(self.k, self.types, [str(path), str(path)], None, guid=NEW, mode="new", material=fakegame.MATERIAL, target=target,
                                  physics=physics("lod.gltf", ("p0", "p2")), features=CHAINS_ON, mod="m", pixel_sizes=[0, 0.05])
        self.assertTrue(r["ok"], json.dumps({k: v for k, v in r["checks"].items() if not v}))
        d = Decoder(self.types).decode("keen::RenderModel", files[r["bin"]])
        self.assertEqual(len(d["lods"]), 2)


class Refusals(Game, unittest.TestCase):
    def refused(self, pattern, path, phys, **kw):
        with self.assertRaisesRegex(steps.StepError, pattern):
            self.cook(path, phys, **kw)

    def test_the_skeleton_rules(self):
        path = self.dir / "r.gltf"
        rig(path, links=3, extra=("tail",))
        self.refused(r"chains\[0\]\.rootJoint: 'nope' is not a joint", path, physics("r.gltf", ("nope", "p2")))
        self.refused(r"chains\[0\]\.tipJoint: 'tail' is not below 'p0'", path, physics("r.gltf", ("p0", "tail")))
        self.refused(r"chains\[0\]\.rootJoint: 'root' is the skeleton's root", path, physics("r.gltf", ("root", "spine")))
        self.refused(r"chains\[1\]: joint 'p1' already swings in .*chains\[0\]", path, physics("r.gltf", ("p0", "p2"), ("p1", "p2")))
        # children hanging below a swinging joint cook and warn (they follow the animated pose, not the swing)
        for pair, child_name in ((("p0", "p1"), "p2"), (("spine", "p2"), "tail")):
            d, _, _, r, _ = self.cook(path, physics("r.gltf", pair))
            self.assertTrue(r["ok"], json.dumps({k: v for k, v in r["checks"].items() if not v}))
            self.assertTrue(any(f"has '{child_name}' below it outside the chain" in w for w in r["warnings"]), r["warnings"])
        rig(path, links=3, side_child=True)
        d, _, _, r, _ = self.cook(path, physics("r.gltf", ("p0", "p2")))
        self.assertTrue(r["ok"], json.dumps({k: v for k, v in r["checks"].items() if not v}))
        self.assertTrue(any("joint 'p1' of the chain has 'side' below it" in w for w in r["warnings"]), r["warnings"])

    def test_an_anchor_does_not_swing(self):
        path = self.dir / "a.gltf"
        rig(path, links=4)
        self.refused(r"chains\[1\]: its anchor 'p1' swings in .*chains\[0\]", path, physics("a.gltf", ("p0", "p1"), ("p2", "p3")))

    def test_rigid_bones(self):
        path = self.dir / "s.gltf"
        rig(path, links=3, scale=[1.5, 1.5, 1.5])
        self.refused(r"joint 'p1''s bind pose is not rigid: its axis x has length 1.5", path, physics("s.gltf", ("p0", "p2")))

    def test_reach_and_zero_links(self):
        path = self.dir / "z.gltf"
        rig(path, links=3, link=lambda i: [0, 0, 0] if i == 1 else None)
        self.refused(r"joints 'p0' and 'p1' are at one place", path, physics("z.gltf", ("p0", "p2")))
        # >32.7675 m cooks with extentMaxAllowedDist capped at 65535 mm (u16) and a warning
        rig(path, links=3, link=lambda i: [0, -40, 0] if i == 1 else None)
        d, _, _, r, _ = self.cook(path, physics("z.gltf", ("p0", "p2")))
        self.assertTrue(r["ok"], json.dumps({k: v for k, v in r["checks"].items() if not v}))
        self.assertEqual(d["chain"]["chains2"][0]["config"]["extentMaxAllowedDist"], 65535)
        self.assertTrue(any("known to work up to 32.7675 m" in w and "65.535 m" in w for w in r["warnings"]), r["warnings"])
        # >65.535 m rest span cannot fit u16 extentRestPosition
        rig(path, links=3, link=lambda i: [0, -70, 0] if i == 1 else None)
        self.refused(r"extent has to be 1 to 65535 mm", path, physics("z.gltf", ("p0", "p2")))

    def test_a_failed_chain_read_back_writes_nothing(self):
        path = self.dir / "rb.gltf"
        rig(path, links=3)
        real = steps.validate

        def broken(*a, **kw):
            r = real(*a, **kw)
            r["checks"]["chain_rest_within_a_code_step"] = False
            r["ok"] = False
            return r
        with mock.patch.object(steps, "validate", broken):
            self.refused(r"chain_rest_within_a_code_step", path, physics("rb.gltf", ("p0", "p2")))

    def test_what_a_chain_needs_of_its_model(self):
        path = self.dir / "n.gltf"
        rig(path, links=3)
        phys = physics("n.gltf", ("p0", "p2"))
        with held("modelcook.chains2"):
            self.refused(r"\.chains: needs cook feature modelcook.chains2, which is off \(game test pending: 16e-cc16e\)", path, phys, features=frozenset())
        game = S.Target(SKELETON, ["root", "spine", "p0", "p1", "p2"], S.Target.from_skeleton(K.from_gltf(Doc(path)), SKELETON).bind, "game")
        self.refused(r"\.chains: skeleton .* is the game's", path, phys, target=game)
        flat = write_gltf(self.dir / "flat.gltf", [[{"positions": [(0, 0, 0), (1, 0, 0), (0, 1, 0)], "indices": [0, 1, 2]}]], [{"mesh": 0}])
        self.refused(r"\.chains: the model is attached to one joint", flat, phys, attach="j1", target=S.Target.from_skeleton(K.from_gltf(Doc(path)), SKELETON))
        # globalScale != 1 and animated swinging joint warn and cook
        d_gs, _, _, r_gs, _ = self.cook(path, phys, global_scale=2.0)
        self.assertTrue(r_gs["ok"], json.dumps({k: v for k, v in r_gs["checks"].items() if not v}))
        self.assertEqual(d_gs["globalScale"], 2.0)
        self.assertTrue(any("globalScale is 2: chains are known to work at scale 1" in w for w in r_gs["warnings"]), r_gs["warnings"])
        d_an, _, _, r_an, _ = self.cook(path, phys, animated={"p1": ["clip 'wave' of src/pendant.gltf"]})
        self.assertTrue(r_an["ok"], json.dumps({k: v for k, v in r_an["checks"].items() if not v}))
        self.assertEqual(len(d_an["chain"]["chains2"]), 1)
        self.assertTrue(any("joint 'p1' swings in this chain and clip 'wave' of src/pendant.gltf animates it" in w for w in r_an["warnings"]), r_an["warnings"])
        with self.assertRaisesRegex(steps.StepError, r"\.chains: bone chains swing joints of the model's skeleton: the model is not skinned"):
            steps.model(self.k, self.types, [str(flat)], None, guid=NEW, mode="new", material=fakegame.MATERIAL, physics=phys, features=CHAINS_ON, mod="m")
        with self.assertRaisesRegex(steps.StepError, "mod's id"):
            self.cook(path, phys, mod=None)

    def test_cloth_on_a_swinging_joint_warns_and_cooks(self):
        """Cloth and chains on one model: a cloth vertex weighted to a swinging joint warns and cooks as asked (its simulation skin follows
        the joint's animated pose, not the swing); cloth weighted elsewhere cooks cleanly without that warning."""
        path = self.dir / "both.gltf"
        rig(path, links=3, cape=True)
        both = PH.parse({"format": 1, "models": {"both.gltf": {
            "cloth": [{"mesh": 0, "primitive": 0, "pin": [1.0, 1.0, 0.0, 0.0] * 5}],
            "chains": [{"rootJoint": "p0", "tipJoint": "p2"}]}}}).get("both.gltf")
        d0, _, _, r0, _ = self.cook(path, both, features=frozenset({"modelcook.cloth", "modelcook.chains2"}))
        self.assertTrue(r0["ok"], json.dumps({k: v for k, v in r0["checks"].items() if not v}))
        self.assertEqual(len(d0["cloth"]["meshes"]), 1)
        self.assertEqual(len(d0["chain"]["chains2"]), 1)
        self.assertTrue(any("weighted to joint 'p0', which swings in" in w for w in r0["warnings"]), r0["warnings"])
        fine = PH.parse({"format": 1, "models": {"both.gltf": {
            "cloth": [{"mesh": 0, "primitive": 1, "pin": [1, 1, 1, 0, 0, 0]}],
            "chains": [{"rootJoint": "p0", "tipJoint": "p2"}]}}}).get("both.gltf")
        d, _, _, r, _ = self.cook(path, fine, features=frozenset({"modelcook.cloth", "modelcook.chains2"}))
        self.assertTrue(r["ok"], json.dumps({k: v for k, v in r["checks"].items() if not v}))
        self.assertEqual([m["clothMeshIndex"] for m in d["meshes"]], [0, 1])
        self.assertEqual(len(d["chain"]["chains2"]), 1)
        self.assertEqual([w for w in r["warnings"] if "weighted to joint" in w], [])

    def test_layout_guard(self):
        import copy
        path = self.dir / "g.gltf"
        rig(path, links=3)
        dump = copy.deepcopy(self.types.dump)
        cfg = next(t for t in dump["types"] if t["name"] == "keen::RenderModelChainConfig2")
        next(f for f in cfg["fields"] if f["name"] == "count")["offset"] = 0x68
        moved = TypeDb(dump)
        self.assertEqual(RM.layout_problems(moved, "chains2"), ["keen::RenderModelChainConfig2.count is keen::uint16 at +0x68, the cook writes keen::uint16 at +0x6a"])
        self.refused(r"\.chains: this game's chain types differ .*count", path, physics("g.gltf", ("p0", "p2")), types=moved)


class Recipes(Game, unittest.TestCase):
    """Chains through cook.json: physics.json or a body block, and the clips of the same skeleton."""

    def mod(self, name, clips_anim=None, body=False, experimental=("modelcook.chains2",)):
        rec = {"format": 1, "tool": "modelcook", "inputs": {}, "steps": [
            {"tool": "animcook", "op": "skeleton", "name": "pendant", "gltf": "src/pendant.gltf"},
            {"op": "model", "gltf": "src/pendant.gltf", "skeleton": "pendant", "material": fakegame.MATERIAL, "name": "pendant", "stem": "pendant"}]}
        if clips_anim:
            rec["steps"].append({"tool": "animcook", "op": "clips", "skeleton": "pendant", "gltf": "src/pendant.gltf", "clips": {"wave": {"animation": clips_anim, "loop": True}}})
        if experimental is not None:
            rec["experimental"] = list(experimental)
        rp = fakegame.write_mod(self.dir / name, rec)
        rig(rp.parent / "src" / "pendant.gltf", links=3)
        if not body:
            (rp.parent / "physics.json").write_text(json.dumps({"format": 1, "models": {"assets/src/pendant.gltf": {"chains": [{"rootJoint": "p0", "tipJoint": "p2"}]}}}))
        return rp

    def add_animation(self, path, node_name, name="Wave"):
        doc = json.loads(path.read_text())
        import base64
        raw = bytearray(base64.b64decode(doc["buffers"][0]["uri"].split(",", 1)[1]))
        t_at = len(raw)
        raw += struct.pack("<2f", 0.0, 1.0)
        r_at = len(raw)
        raw += struct.pack("<8f", 0, 0, 0, 1, 0.1, 0, 0, 0.995)
        doc["bufferViews"] += [{"buffer": 0, "byteOffset": t_at, "byteLength": 8}, {"buffer": 0, "byteOffset": r_at, "byteLength": 32}]
        nv = len(doc["bufferViews"])
        doc["accessors"] += [{"bufferView": nv - 2, "componentType": 5126, "count": 2, "type": "SCALAR", "min": [0], "max": [1]},
                             {"bufferView": nv - 1, "componentType": 5126, "count": 2, "type": "VEC4"}]
        na = len(doc["accessors"])
        node = next(i for i, n in enumerate(doc["nodes"]) if n.get("name") == node_name)
        doc["animations"] = [{"name": name, "samplers": [{"input": na - 2, "output": na - 1}], "channels": [{"sampler": 0, "target": {"node": node, "path": "rotation"}}]}]
        doc["buffers"][0] = {"byteLength": len(raw), "uri": "data:application/octet-stream;base64," + base64.b64encode(bytes(raw)).decode()}
        path.write_text(json.dumps(doc))

    def test_cooks_from_physics_json(self):
        rp = self.mod("chains-on")
        r = recipe.run(rp, self.k, self.types, update_manifest=True)
        self.assertTrue(r["ok"], json.dumps(r["steps"])[:2000])
        d = Decoder(self.types).decode("keen::RenderModel", (rp.parent / "cooked" / "pendant.bin").read_bytes())
        self.assertEqual(d["chain"]["chains2"][0]["guid"], derive("fake-game-mod", "model-chain", '["assets/src/pendant.gltf","p0","p2"]'))
        side = json.loads((rp.parent / "cooked" / "pendant.model.json").read_text())
        self.assertEqual(side["physics"]["chains"], 1)
        self.assertEqual(side["joints"], d["skinningMap"])

    def test_a_changed_wind_makes_the_model_again_and_nothing_else_does(self):
        """`wind` is in the model cache's key (cook/cache.py) and in what a mesh is known by (steps.mesh_id), through the request's hash."""
        made, real = [], steps.model

        def cook(**wind):
            rp = self.mod("chains-wind")
            (rp.parent / "physics.json").write_text(json.dumps({"format": 1, "models": {"assets/src/pendant.gltf": {"chains": [
                dict({"rootJoint": "p0", "tipJoint": "p2"}, **wind)]}}}))
            made.clear()
            with mock.patch.object(recipe.S, "model", side_effect=lambda *a, **kw: made.append(1) or real(*a, **kw)):
                r = recipe.run(rp, self.k, self.types, update_manifest=True, cache=self.dir / "chains-wind-cache")
            self.assertTrue(r["ok"], json.dumps(r["steps"])[:2000])
            files = {f.name: f.read_bytes() for f in (rp.parent / "cooked").iterdir() if f.name.startswith("pendant.")}
            return len(made), files, CH.wind_marks(files["pendant.bin"])

        n, still, marks = cook()
        self.assertEqual((n, marks), (1, [False]))
        self.assertEqual(cook(wind=0), (0, still, [False]))  # no wind: the model that is there, byte for byte
        n, one, marks = cook(wind=1)
        self.assertEqual((n, marks, one["pendant.bin"] != still["pendant.bin"]), (1, [True], True))
        self.assertEqual(one["pendant.blob"], still["pendant.blob"])  # the mesh has nothing of it
        self.assertEqual(cook(wind=1), (0, one, [True]))
        n, two, _ = cook(wind=2)
        self.assertEqual((n, two["pendant.bin"] != one["pendant.bin"]), (1, True))
        self.assertEqual(cook(), (0, still, [False]))
        ids = [steps.mesh_id(["pendant.gltf"], physics=physics("pendant.gltf", ("p0", "p2"), **wind)) for wind in ({}, {"wind": 0}, {"wind": 1}, {"wind": 2})]
        self.assertEqual((ids[0] == ids[1], len(set(ids))), (True, 3))

    def test_a_server_says_the_same_of_the_chains_as_a_client(self):
        """A creature block asks for the chains its model was cooked with, on a dedicated server too, which cooks no model."""
        server = fakegame.build(self.dir / "chains-server-game", "server", self.types)
        self.addCleanup(server.close)
        sides = []
        for name, k in (("chains-on-client", self.k), ("chains-on-server", server)):
            rp = self.mod(name)
            self.assertTrue(recipe.run(rp, k, self.types, update_manifest=True)["ok"], name)
            sides.append(json.loads((rp.parent / "cooked" / "pendant.model.json").read_text()))
        client, there = sides
        self.assertEqual(there["physics"]["chains"], 1)
        self.assertEqual({k: v for k, v in there.items() if k != "skipped"}, {k: client[k] for k in there if k != "skipped"})

    def test_an_animated_swinging_joint_warns_and_cooks(self):
        rp = self.mod("chains-anim", clips_anim="Wave")
        self.add_animation(rp.parent / "src" / "pendant.gltf", "p1")
        r = recipe.run(rp, self.k, self.types, update_manifest=True)
        self.assertTrue(r["ok"], json.dumps(r["steps"])[:2000])
        self.assertTrue(any("joint 'p1' swings in this chain and clip 'Wave' of src/pendant.gltf animates it" in w for w in r["steps"][0]["warnings"]), r["steps"][0]["warnings"])
        # the same clip moving the anchor produces no swinging-joint warning
        rp2 = self.mod("chains-anim-ok", clips_anim="Wave")
        self.add_animation(rp2.parent / "src" / "pendant.gltf", "spine")
        r2 = recipe.run(rp2, self.k, self.types, update_manifest=True)
        self.assertTrue(r2["ok"])
        self.assertEqual([w for w in r2["steps"][0]["warnings"] if "swings in this chain" in w], [])

    def test_without_the_key(self):
        rp = self.mod("chains-off", experimental=None)
        with held("modelcook.chains2"), self.assertRaisesRegex(recipe.RecipeError, r'models\["assets/src/pendant.gltf"\]\.chains: needs cook feature modelcook.chains2'):
            recipe.run(rp, self.k, self.types, update_manifest=True)
        r = recipe.run(rp, self.k, self.types, update_manifest=True)  # on since 0.2.0-dev.31
        self.assertTrue(r["ok"], json.dumps(r["steps"])[:2000])
        self.assertNotIn("features", r)  # no key: no feature named in the report


if __name__ == "__main__":
    unittest.main()
