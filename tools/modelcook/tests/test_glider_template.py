# SPDX-License-Identifier: MIT
"""The glTF `kiln skeleton glider` writes, without game files: a made-up skeleton, clips and graphs built as the game's are, and a made-up wing. What the file shows is compared with the same
clips evaluated by skindeform.py, which shares no code with the command, and a wing shaped on the file is cooked with "shapedInPose" and has to come back to where the file had it.

    python3 -m unittest discover -s tools/modelcook/tests -p test_glider_template.py
"""
import math
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

HERE = Path(__file__).resolve().parent
sys.path[:0] = [str(HERE), str(HERE.parent), str(HERE.parent.parent / "kfc"), str(HERE.parent.parent / "animcook")]

import fakegame  # noqa: E402
import skindeform as D  # noqa: E402
import test_shaped_pose as P  # noqa: E402
import test_skin as T  # noqa: E402
from cook import glider as G, skin as S, steps  # noqa: E402
from kfc import anim, animgraph as AG, mesh as M  # noqa: E402
from kfc.archive import ResourceKey  # noqa: E402
from kfc.blob import Decoder  # noqa: E402
from kfc.blobwrite import Encoder  # noqa: E402

FPS = 60
FRAMES = 20
COUNT = len(P.REST)
HANDS = {"HandR": 3, "HandL": 5}


def guid(n):
    return f"0000000{n}-7777-4000-8000-00000000000{n}"


MODEL, GRAPH, START, LOOP, HANGING, HANGING_F, DIVE, CLIMB, RIGHT = (guid(n) for n in range(1, 10))
LEFT = "0000000a-7777-4000-8000-00000000000a"


class Files:
    """Resources and contents by key, read as a kfc.archive.Kfc is."""

    def __init__(self, t):
        self.t, self.res, self.contents = t, {}, {}

    def put(self, at, kind, raw):
        self.res[ResourceKey(at, self.t.get(kind)["hash"], 0)] = raw

    def has(self, key):
        return key in self.res

    def read(self, key):
        return self.res[key]

    def read_content(self, h):
        return self.contents[tuple(h)]


def flying(f, root=(0.0, 0.0, 0.0, 1.0)):
    """The joints in a frame of a flight, each from its parent: the bend of the other tests, swaying a little and back to its start."""
    s = math.sin(2 * math.pi * f / FRAMES)
    out = []
    for i, ((_, t, q), (extra, move)) in enumerate(zip(P.REST, P.BEND)):
        q = G.qmul(G.qmul(q, extra), P.turn((1, i, 1), 6 * s))
        out.append((tuple(a + b + 0.01 * s for a, b in zip(t, move)), G.qmul(root, q) if i == 0 else q))
    return out


def clip(frames, rest):
    return anim.build(anim.encode([([q for _, q in f], [p for p, _ in f], [P.UNIT] * COUNT) for f in frames], rest, 1, fps=FPS, loop=True))


def added(turn):
    """A clip of two frames that is laid on another and turns the first joint: every other joint is left out of it."""
    none = [G.UNCHANGED] * COUNT, [(0.0,) * 3] * COUNT, [(0.0,) * 3] * COUNT
    frame = [turn, *none[0][1:]], none[1], none[2]
    return anim.build(anim.encode([frame, frame, frame], none, 1, fps=FPS))


def wing_graph(t):
    """A start that goes over into the loop by itself, and on top of it how steep and how far to a side."""
    n = AG.Nodes("wing")
    states = [n.state(f"s{i}", what, n.pose(f"p{i}", n.clip(f"c{i}", c, 0.33, loop=i == 1)), "sm") for i, (what, c) in enumerate((("Start", START), ("Loop", LOOP)))]
    top = n.machine("sm", "SM", states, states[0], transitions=[n.transition("t", states[0], states[1], 0.2, auto=True)])
    for name, number, low, high in (("pitch", G.PITCH, CLIMB, DIVE), ("lean", G.LEAN, LEFT, RIGHT)):
        more = n.blend(name, number, [(-60, low, 0.03, False), (0, AG.ZERO, 0.0, False), (60, high, 0.03, False)], additive=LOOP)
        n.nodes[-1]["value"]["animationContentAdditive"] = True
        top = n.layer(name + ".on", top, more)
    slots = [v["name"] for v in t.get("keen::AttachmentSlot")["values"]]
    return AG.graph_value(n, T.SKELETON, n.pose("root", top), {slots.index(s): j for s, j in HANDS.items()})


def player_graph():
    n = AG.Nodes("player")
    hang = n.clip("hang", HANGING, 0.33)
    n.nodes[-1]["value"]["animationGenderAlternative"] = HANGING_F
    glide = n.machine("glide", "SM_Gliding", [n.state("g", "Loop", n.pose("gp", hang), "glide")], n.nid("g"))
    walk = n.clip("walk", START, 0.33)
    top = n.machine("sm", "SM_Alive", [n.state("w", "Walk", n.pose("wp", walk), "sm"), n.state("f", "Glide", n.pose("fp", glide), "sm")], n.nid("w"))
    return AG.graph_value(n, T.SKELETON, n.pose("root", top))


class Template(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory()
        cls.addClassCleanup(cls.tmp.cleanup)
        cls.dir = Path(cls.tmp.name)
        cls.t = fakegame.types()
        cls.k = k = Files(cls.t)
        cls.h = P.hierarchy()
        enc = Encoder(cls.t)
        raw = enc.encode("keen::ModelHierarchyResource", cls.h)
        cls.rest = anim.parse_default_pose(raw)
        k.put(T.SKELETON, "keen::ModelHierarchyResource", raw)
        # a wing at rest on the skeleton, as a modder's is stored
        verts, idx = P.tubes(P.rest(), lambda j, height, rnd: P.one_bone(j, height, rnd) if j == COUNT - 1 else P.blended(j, height, rnd))
        src = P.write(cls.dir / "wing.glb", P.rest(), verts, idx)
        _, desc, data, cls.blob, _, _ = T.cook([src], target=S.Target.from_game(cls.h, T.SKELETON))
        cls.model = Decoder(T.TYPES).decode("keen::RenderModel", data)
        k.put(MODEL, "keen::RenderModel", data)
        k.contents[tuple(M.ContentHash(cls.model["renderData"]["hash"]))] = cls.blob
        frames = [flying(f) for f in range(FRAMES + 1)]
        half = P.turn((0, 1, 0), 180)
        for at, made in ((START, clip([flying(3)] * 3, cls.rest)), (LOOP, clip(frames, cls.rest)), (HANGING, clip([flying(0, half)] * 3, cls.rest)),
                         (HANGING_F, clip([flying(5, half)] * 3, cls.rest)), (DIVE, added(P.turn((1, 0, 0), 30))), (CLIMB, added(P.turn((1, 0, 0), -30))),
                         (RIGHT, added(P.turn((0, 0, 1), 20))), (LEFT, added(P.turn((0, 0, 1), -20)))):
            k.put(at, "keen::JointAnimation", made)
        k.put(GRAPH, G.S.GRAPH_TYPE, enc.encode(G.S.GRAPH_TYPE, wing_graph(cls.t)))
        k.put(G.PLAYER_GRAPH, G.S.GRAPH_TYPE, enc.encode(G.S.GRAPH_TYPE, player_graph()))

    def write(self, name="t.glb", body="male"):
        out = self.dir / name
        parts = [M.triangles(M.load_render_model(self.k, self.t, MODEL), 0)]
        with mock.patch.object(G, "find", return_value={"name": "Kite", "model": MODEL, "graph": GRAPH}), mock.patch.object(steps, "body_parts", return_value=parts):
            return out, G.reference(self.k, self.t, out, "kite", body)

    def frame(self, at, f):
        """The joints in a frame of a clip, the way skindeform.py poses them."""
        c = anim.parse(self.k.read(ResourceKey(at, self.t.get("keen::JointAnimation")["hash"], 0)))
        return anim.sample_frame(c, min(f, c.frame_count - 1 + 0.999), self.rest)

    def drawn(self, world):
        return D.mirrored(D.cooked_posed(self.model, self.blob, self.h, world))

    def joints_of(self, path):
        """The joints' matrices as the file's nodes have them, in the game's space."""
        doc = D.Doc(path)
        world = D._gltf_world(doc, {})
        return doc, [S._mirror(world[j]) for j in doc.doc["skins"][0]["joints"]]

    def test_the_joints_stand_in_the_middle_of_the_loop(self):
        path, said = self.write()
        doc, joints = self.joints_of(path)
        worlds = [D.pose_of_clip(self.h, self.frame(LOOP, f)) for f in range(FRAMES)]
        for j, m in enumerate(joints):
            want = [sum(w[j][r][3] for w in worlds) / FRAMES for r in range(3)]
            self.assertLess(math.dist([m[r][3] for r in range(3)], want), 1e-5)
            for r in range(3):  # stiff: a bone at rest in an editor holds no size
                self.assertAlmostEqual(math.sqrt(sum(m[i][r] ** 2 for i in range(3))), 1.0, places=5)
        far = max(math.dist([w[j][r][3] for r in range(3)], [joints[j][r][3] for r in range(3)]) for w in worlds for j in range(COUNT))
        self.assertAlmostEqual(said["loop_moves_joints_up_to_m"], far, places=2)
        self.assertEqual([doc.nodes[j]["name"] for j in doc.doc["skins"][0]["joints"]], ["j0", "j1", "j2", "j3_HandR", "j4", "j5_HandL"])
        self.assertEqual((said["glider"], said["joints"], said["loop_frames"], said["named"]), ("Kite", COUNT, FRAMES, {"j3_HandR": "HandR", "j5_HandL": "HandL"}))

    def test_the_wing_and_the_flyer_stand_as_the_game_draws_them(self):
        path, _ = self.write()
        doc, joints = self.joints_of(path)
        wing, body = D.gltf_posed(path)
        self.assertLess(D.max_distance([wing], self.drawn(joints)), 1e-4)
        # the flyer hangs in the space of their first joint, where the game puts the wing
        hang = D.pose_of_clip(self.h, self.frame(HANGING, 0))
        back = M._inv_affine(hang[0])
        self.assertLess(D.max_distance([body], self.drawn([D.mul(back, m) for m in hang])), 1e-4)
        still = next(n for n in doc.nodes if n.get("name") == "reference_body")
        self.assertNotIn("skin", still)

    def test_which_body(self):
        male, female, none = (self.write(f"{b}.glb", b if b != "none" else None) for b in ("male", "female", "none"))
        hang = D.pose_of_clip(self.h, self.frame(HANGING_F, 0))
        back = M._inv_affine(hang[0])
        her = D.gltf_posed(female[0])[1]
        self.assertLess(D.max_distance([her], self.drawn([D.mul(back, m) for m in hang])), 1e-4)
        self.assertGreater(D.max_distance([her], [D.gltf_posed(male[0])[1]]), 1e-3)
        self.assertEqual((len(D.gltf_posed(none[0])), none[1]["body_parts"]), (1, 0))

    def test_the_flight_the_dive_and_the_leans(self):
        path, said = self.write()
        self.assertEqual(set(said["animations"]), {"reference_fly", "reference_dive", "reference_climb", "reference_lean_right", "reference_lean_left"})
        for name, extra in (("reference_fly", None), ("reference_dive", P.turn((1, 0, 0), 30)), ("reference_climb", P.turn((1, 0, 0), -30)),
                            ("reference_lean_right", P.turn((0, 0, 1), 20)), ("reference_lean_left", P.turn((0, 0, 1), -20))):
            for f in (0, 7, 13):
                rot, pos, size = self.frame(LOOP, f)
                if extra:
                    rot = [G.qmul(extra, rot[0]), *rot[1:]]
                want = D.pose_of_clip(self.h, (rot, pos, size))
                doc = D.Doc(path)
                over = {node: {part: c.eval(f / FPS) for part, c in chans.items()} for node, chans in doc.animations()[name].items()}
                there = D._gltf_world(doc, over)
                for j, w in zip(doc.doc["skins"][0]["joints"], want):
                    self.assertLess(D.max_distance([S._mirror(there[j])[:3]], [w[:3]]), 1e-4, (name, f, j))
                # a vertex of one bone goes where the game has it. One between bones goes nearly there: the file is bound in the middle of the loop and the game at rest, and a blend of
                # turns depends on the bind. The tube of the last joint is the one of one bone
                shown, game = D.gltf_posed(path, name, f / FPS)[0], self.drawn(want)[0]
                self.assertLess(D.max_distance([shown[-24:]], [game[-24:]]), 1e-4, (name, f))
                self.assertLess(D.max_distance([shown], [game]), 0.03, (name, f))

    def test_a_wing_shaped_on_it_comes_back(self):
        """From the command to the finished model: the file's own wing under another name, cooked with the setting and posed as the game poses it."""
        path, _ = self.write()
        _, joints = self.joints_of(path)
        shaped = D.gltf_posed(path)[0]
        doc, blob = T.glb_parts(path)
        next(n for n in doc["nodes"] if n.get("name") == "reference_wing")["name"] = "my_wing"
        T.write_glb(path, doc, blob)
        docs, _, data, made, _, warnings = T.cook([path], target=S.Target.from_game(self.h, T.SKELETON), shaped=True)
        self.assertEqual((len(docs[0]["primitives"]), warnings), (1, []))
        got = D.mirrored(D.cooked_posed(Decoder(T.TYPES).decode("keen::RenderModel", data), made, self.h, joints))
        self.assertLess(D.max_distance(got, [shaped]), P.CLOSE)


class Walk(unittest.TestCase):
    """The way through a graph to the clip of level flight."""

    def graph(self, nodes, root=1):
        return {"rootNode": {"value": root}, "nodeDefinitions": [{"value": dict(v, id={"value": i})} for i, v in nodes.items()]}

    def test_through_an_offset(self):
        sample = {"type": "SampleAnimationClip", "animation": LOOP, "animationGenderAlternative": AG.ZERO}
        self.assertEqual(G.flight(self.graph({1: {"type": "OffsetBone", "inputPose": {"value": 2}}, 2: sample})), (LOOP, []))
        self.assertEqual(G.flight(self.graph({1: sample}), female=True)[0], LOOP)  # no clip of her own

    def test_what_is_not_known_is_named(self):
        for nodes, machine, why in (({1: {"type": "Ragdoll"}}, None, "has a Ragdoll where a clip is expected"), ({}, None, "leads nowhere"),
                                    ({1: {"type": "OffsetBone", "inputPose": {"value": 1}}}, None, "leads nowhere"), ({1: {"type": "Ragdoll"}}, "SM_Gliding", "has no SM_Gliding")):
            with self.assertRaisesRegex(steps.StepError, why):
                G.flight(self.graph(nodes), machine)

    def test_the_middle_of_a_sway(self):
        """Evenly to both sides of a pose is that pose, whichever sign a frame's quaternion has."""
        level = P.turn((1, 2, 3), 70)
        frames = [[((s, 1.0, 0.0), tuple(sign * c for c in G.qmul(level, P.turn((0, 1, 0), 10 * s))))] for s, sign in ((1, 1), (0, -1), (-1, 1), (0, 1), (1, -1))]
        (place, turn), = G.middle(frames)
        self.assertLess(math.dist(place, (0.0, 1.0, 0.0)), 1e-9)
        self.assertGreater(abs(sum(a * b for a, b in zip(turn, level))), 1 - 1e-12)


class Find(unittest.TestCase):
    """The glider by its item. The items' types are not in the tests' reflection, so here a file's bytes are its value."""

    ITEMS = {guid(1): {"debugName": "Tool_Glider_T1", "equipment": {"slot": "Glider", "placedEntity": guid(4)}},
             guid(2): {"debugName": "Tool_Glider_T4", "equipment": {"slot": "Glider", "placedEntity": guid(5)}},
             guid(3): {"debugName": "Some_Sword", "equipment": {"slot": "Hand", "placedEntity": guid(4)}}}
    WINGS = {guid(4): {"components": [{"$type": "keen::ecs::ModelResource", "value": {"model": "m1"}}, {"$type": "keen::ecs::AnimationGraphResourceComponent2", "value": {"animationGraph": "g1"}}]},
             guid(5): {"components": [{"$type": "keen::ecs::ModelResource", "value": {"model": "m4"}}]}}

    def find(self, want=None):
        k = mock.Mock()
        have = {**self.ITEMS, **self.WINGS}
        k.resources_of_type = lambda h: [ResourceKey(g, 1, 0) for g in self.ITEMS]
        k.has = lambda key: key.guid in have
        k.read = lambda key: have[key.guid]
        t = mock.Mock(get=lambda name: {"hash": 1})
        with mock.patch.object(G, "Decoder", return_value=mock.Mock(decode=lambda ty, raw: raw)):
            return G.find(k, t, want)

    def test_by_name_by_guid_and_without(self):
        want = {"name": "Tool_Glider_T1", "model": "m1", "graph": "g1"}
        for said in (None, "tool_glider_t1", guid(1)):
            self.assertEqual(self.find(said), want)

    def test_another_name_lists_them(self):
        with self.assertRaisesRegex(steps.StepError, "no glider of that name; it has Tool_Glider_T1, Tool_Glider_T4$"):
            self.find("Some_Sword")

    def test_a_wing_without_a_graph_is_named(self):
        with self.assertRaisesRegex(steps.StepError, "Tool_Glider_T4's wing .* has no AnimationGraphResourceComponent2"):
            self.find("Tool_Glider_T4")


if __name__ == "__main__":
    unittest.main()
