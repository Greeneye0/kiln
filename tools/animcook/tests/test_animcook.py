# SPDX-License-Identifier: MIT
"""animcook without game files: the sample glTF cooked with the bundled reflection, parsed back by tools/kfc, compared with what it was authored
to do. `python3 -m unittest discover -s tools/animcook/tests -v`. Nothing is written outside a temp folder."""
import copy
import json
import math
import os
import shutil
import struct
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent
sys.path[:0] = [str(ROOT), str(ROOT / "samples"), str(ROOT.parent / "kfc"), str(ROOT.parent / "modelcook")]

import make_golem  # noqa: E402
import shapes  # noqa: E402
from anicook import clips as C, graphgen as G, posestack as PS, recipe as R, skeleton as K  # noqa: E402
from anicook.gltfdoc import Channel, Doc, matrix_to_trs, qmul, qnorm  # noqa: E402
from kfc import anim, animgraph  # noqa: E402
from kfc.blob import Decoder  # noqa: E402
from kfc.refl import TypeDb  # noqa: E402

TYPES = TypeDb.load(ROOT / "types" / "anim-types.json")
GRAPH = "keen::anim_graph::runtime_graph::AnimationGraphResource2_0"


def gltf_angle_deg(q, rest_q):
    """The extra rotation about local z from a rest quaternion, in glTF's sense, for a game-space q (the mirror flips the sign)."""
    rel = qmul((-rest_q[0], -rest_q[1], -rest_q[2], rest_q[3]), tuple(q))
    return -2 * math.degrees(math.atan2(rel[2], rel[3]))


class CheckedClip(unittest.TestCase):
    def test_a_joint_that_stands_still_is_measured_when_it_or_its_source_moves(self):
        """check_clip leaves out what it measured in the frame before: the largest errors stay those of every joint in every frame."""
        def plain(clip, frames, pose_of):
            out = [0.0, 0.0, 0.0]
            for f, fr in enumerate(frames):
                pose = anim.sample_frame(clip, min(float(f), clip.frame_count - 1 + 0.999), pose_of)
                for j in range(clip.joint_count):
                    out[0] = max(out[0], C.qdeg(pose[0][j], fr[0][j]))
                    for k in (1, 2):
                        out[k] = max(out[k], max(abs(a - b) for a, b in zip(pose[k][j], fr[k][j])))
            return dict(zip(("rotationDeg", "position", "scale"), out))

        dp = ([(0.0, 0.0, 0.0, 1.0)] * 3, [(0.0, 1.0, 0.0)] * 3, [(1.0, 1.0, 1.0)] * 3)
        frames = [([list(q) for q in dp[0]], [list(p) for p in dp[1]], [list(s) for s in dp[2]]) for _ in range(90)]
        for f, fr in enumerate(frames):
            u = min(f, 40) / 40  # the first joint moves and then stands
            fr[0][0], fr[1][0] = [0.0, math.sin(u), 0.0, math.cos(u)], [0.3 * u, 1.0, 0.0]
        clip = anim.parse(anim.build(anim.encode(frames, dp, 1)))
        self.assertEqual(C.check_clip(clip, frames, dp), plain(clip, frames, dp))
        for f, k, j, value in ((70, 0, 1, [0.0, 0.0, 0.6, 0.8]), (71, 0, 1, [0.0, 0.0, -0.6, -0.8]), (60, 1, 2, [0.0, 1.0, 0.2]), (89, 2, 0, [1.0, 1.5, 1.0])):
            frames[f][k][j] = value  # one frame of the source elsewhere
            got = C.check_clip(clip, frames, dp)
            self.assertEqual(got, plain(clip, frames, dp))
        self.assertGreater(min(got.values()), 0.1)
        for k in range(3):
            with self.subTest(channel=k), self.assertRaises(IndexError):
                C.check_clip(clip, [tuple(c[:2] if i == k else c for i, c in enumerate(fr)) for fr in frames], dp)


class Base(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory()
        cls.dir = Path(cls.tmp.name)
        cls.glb = cls.dir / "golem.glb"
        make_golem.write(cls.glb)
        cls.gltf = cls.dir / "golem.gltf"
        make_golem.write(cls.gltf, as_gltf=True)

    @classmethod
    def tearDownClass(cls):
        cls.tmp.cleanup()


class Skeleton(Base):
    def test_glb_and_gltf_give_one_skeleton(self):
        a, b = K.from_gltf(self.glb), K.from_gltf(self.gltf)
        self.assertEqual(a.names, ["root", "pelvis", "spine", "head", "arm_r", "hand_r", "arm_l", "hand_l", "leg_r"])
        self.assertEqual(a.parents[0], 0xFFFF)
        self.assertEqual(a.compare(b), [])
        self.assertEqual(a.hierarchy_hash, b.hierarchy_hash)

    def test_game_space_is_mirrored_x(self):
        sk = K.from_gltf(self.glb)
        t, q, _ = sk.rest[sk.index["arm_r"]]
        self.assertAlmostEqual(t[0], -0.25)
        self.assertAlmostEqual(t[1], 0.35)
        self.assertAlmostEqual(q[2], -math.sin(math.radians(10)), places=5)  # +20 deg about z in glTF, -20 in the game

    def test_value_and_inverse_binds(self):
        sk = K.from_gltf(self.glb)
        g = "00000000-0000-0000-0000-00000000000a"
        v = sk.value(g)
        self.assertEqual(v["jointCount"], 9)
        self.assertEqual(v["defaultPose"]["alignedJointCount"], 12)
        self.assertEqual(len(v["defaultPose"]["data"]), 36)
        # each skinToJoint is the inverse of the chained rest pose: joint origin maps to zero
        glob = {}
        for i, p in enumerate(sk.parents):
            t, q, s = sk.rest[i]
            loc = animgraph._affine(t, q, s)
            glob[i] = loc if p == 0xFFFF else animgraph._mul_affine(glob[p], loc)
            m = v["skinToJointMatrices"][i]
            r = m["rot"]
            o = [glob[i][k][3] for k in range(3)]
            for k, axis in enumerate("xyz"):
                val = r["x"][axis] * o[0] + r["y"][axis] * o[1] + r["z"][axis] * o[2] + m["pos"][axis]
                self.assertAlmostEqual(val, 0.0, places=5)
        raw = R.Encoder(TYPES).encode(TYPES.get(R.HIER), v)
        dp = anim.parse_default_pose(raw)
        self.assertAlmostEqual(dp[1][4][0], -0.25, places=6)
        self.assertAlmostEqual(dp[0][4][3], sk.rest[4][1][3], places=6)

    def test_armature_node_is_baked(self):
        doc, blob = make_golem.build()
        doc["nodes"][1]["translation"] = [1.0, 2.0, 3.0]
        p = self.dir / "moved.glb"
        js = json.dumps(doc).encode()
        js += b" " * (-len(js) % 4)
        blob += b"\0" * (-len(blob) % 4)
        p.write_bytes(struct.pack("<III", 0x46546C67, 2, 28 + len(js) + len(blob)) + struct.pack("<II", len(js), 0x4E4F534A) + js + struct.pack("<II", len(blob), 0x004E4942) + blob)
        sk = K.from_gltf(p)
        self.assertEqual(sk.rest[0][0], (-1.0, 2.0, 3.0))

    def test_joint_of_node_maps_skin_joints(self):
        with tempfile.TemporaryDirectory() as d:
            path = Path(d) / "golem.glb"
            make_golem.write(path)
            sk = K.from_gltf(path)
            gltf = Doc(path)
            for i, node in enumerate(sk.nodes):
                self.assertEqual(sk.joint_of_node(node), i)
                self.assertEqual(gltf.names[node], sk.names[i])
            self.assertIsNone(sk.joint_of_node(10_000))

    def test_sidecar_round_trip(self):
        sk = K.from_gltf(self.glb)
        back = K.Skeleton.from_json(json.loads(json.dumps(sk.to_json("00000000-0000-0000-0000-00000000000a"))))
        self.assertEqual(back.compare(sk), [])
        self.assertEqual(back.hierarchy_hash, sk.hierarchy_hash)

    def test_refusals(self):
        with self.assertRaises(ValueError):
            animgraph.skeleton_value("00000000-0000-0000-0000-00000000000a", ["a"] * 2, [0xFFFF, 0], [(0, 0, 0)] * 2)
        with self.assertRaises(ValueError):
            animgraph.skeleton_value("00000000-0000-0000-0000-00000000000a", [str(i) for i in range(256)], [0xFFFF] * 256, [(0, 0, 0)] * 256)
        a = K.from_gltf(self.glb)
        b = K.Skeleton(a.names[:-1] + ["other"], a.parents, a.rest)
        self.assertTrue(a.compare(b))
        c = K.Skeleton(a.names, a.parents, [((9.0, 9.0, 9.0), r[1], r[2]) for r in a.rest])
        self.assertTrue(any("rest position" in x for x in a.compare(c)))

    def test_matrix_decomposition(self):
        q = make_golem.euler(0, 0, 20)
        t, r, s = matrix_to_trs(make_golem._trs_matrix((1, 2, 3), q))
        self.assertEqual(t, (1.0, 2.0, 3.0))
        for a, b in zip(r, q):
            self.assertAlmostEqual(a, b, places=6)
        self.assertAlmostEqual(s[0], 1.0)


class Channels(unittest.TestCase):
    def test_interpolations(self):
        lin = Channel("translation", [0.0, 1.0], [(0.0, 0.0, 0.0), (2.0, 0.0, 0.0)], "LINEAR")
        self.assertAlmostEqual(lin.eval(0.25)[0], 0.5)
        step = Channel("translation", [0.0, 1.0], [(0.0, 0.0, 0.0), (2.0, 0.0, 0.0)], "STEP")
        self.assertEqual(step.eval(0.99)[0], 0.0)
        self.assertEqual(step.eval(1.0)[0], 2.0)
        cub = Channel("translation", [0.0, 2.0], [(0.0,) * 3, (0.0,) * 3, (1.0, 0.0, 0.0), (0.0,) * 3, (4.0, 0.0, 0.0), (0.0,) * 3], "CUBICSPLINE")
        self.assertAlmostEqual(cub.eval(1.0)[0], 2.0 + 1.0 * 2 * 0.125, places=6)  # hermite midpoint: p0/2 + p1/2 + d(m0-m1)/8
        q0, q1 = make_golem.euler(0, 0, 0), make_golem.euler(0, 0, 90)
        rot = Channel("rotation", [0.0, 1.0], [tuple(q0), tuple(q1)], "LINEAR")
        q = rot.eval(0.5)
        self.assertAlmostEqual(2 * math.degrees(math.atan2(q[2], q[3])), 45.0, places=4)


class Clips(Base):
    def cook(self, name, **kw):
        doc = Doc(self.glb)
        sk = K.from_gltf(doc)
        raw, info, rm, lv = C.cook_clip(doc, name, sk, **kw)
        return sk, anim.parse(raw), raw, info, rm, lv

    def arm(self, sk, clip, f, joint="arm_r"):
        dp = sk.default_pose()
        pose = anim.sample_frame(clip, float(f), dp)
        return gltf_angle_deg(pose[0][sk.index[joint]], sk.rest[sk.index[joint]][1])

    def test_idle_follows_the_authored_sine(self):
        sk, clip, raw, info, _, _ = self.cook("Idle", loop=True)
        self.assertEqual(anim.build(clip), raw)
        self.assertEqual((clip.frame_count, clip.flags, clip.fps), (120, 1, 60))
        self.assertEqual(info["duration"], 2.0)
        self.assertEqual(len(clip.segments), 2)
        for f in range(0, 120, 7):
            self.assertAlmostEqual(self.arm(sk, clip, f), 30 * math.sin(2 * math.pi * f / 120), delta=0.2, msg=f"frame {f}")
        self.assertLess(info["errors"]["rotationDeg"], 0.2)
        self.assertEqual(clip.hierarchy_hash, sk.hierarchy_hash)

    def test_format_rules(self):
        sk, clip, *_ = self.cook("WalkF", loop=True)
        for si, s in enumerate(clip.segments):
            self.assertEqual(s.start, si * 63)
            self.assertEqual(s.end, s.start + 63)
            for ch in (s.orientation, s.position, s.scale):
                joints = [t.joint for t in ch.animated] + [j for j, _ in ch.constant] + list(ch.default)
                self.assertEqual(sorted(joints), list(range(9)), "each joint in exactly one list")
                for t in ch.animated:
                    self.assertTrue(t.mask & 1)
                    if si < len(clip.segments) - 1:
                        self.assertTrue(t.mask >> 63 & 1)
                    else:
                        self.assertEqual(s.start + max(i for i in range(64) if t.mask >> i & 1), clip.frame_count)

    def test_loop_seam_warns(self):
        *_, info, _, _ = self.cook("Slam", loop=True)
        self.assertEqual(info["warnings"], [])
        *_, info, _, _ = self.cook("Fall", loop=True)
        self.assertTrue(info["warnings"], "the Fall animation does not end where it starts")

    def test_step_and_cubic(self):
        sk, clip, *_ = self.cook("Fall")
        self.assertAlmostEqual(self.arm(sk, clip, 15), 0.0, delta=0.2)
        self.assertAlmostEqual(self.arm(sk, clip, 40), 45.0, delta=0.2)
        self.assertAlmostEqual(self.arm(sk, clip, 58), 45.0, delta=0.5)
        sk, clip, *_ = self.cook("Slam")
        self.assertAlmostEqual(self.arm(sk, clip, 45), -90.0, delta=0.2)
        # halfway along the first hermite segment with zero tangents is the midpoint, in quaternion space
        self.assertAlmostEqual(self.arm(sk, clip, 22.5), -45.0, delta=1.0)

    def test_root_motion(self):
        sk, clip, raw, info, rm, lv = self.cook("Step", root_motion={})
        self.assertEqual(rm["frameCount"], 120)
        self.assertEqual(len(rm["positions"]), 121)
        self.assertAlmostEqual(rm["positions"][-1]["z"] if isinstance(rm["positions"][-1], dict) else 0, 2.0, places=3)
        self.assertAlmostEqual(rm["startToEnd"]["z"], -2.0, places=3)
        pose = anim.sample_frame(clip, 100.0, sk.default_pose())
        self.assertLess(abs(pose[1][0][2]), 0.002, "the root stays: the motion moved to the entity")
        self.assertEqual(lv["frameCount"], 120)
        self.assertEqual(lv["trackName"], 0xFA31A0F1)
        self.assertEqual(len(lv["positionKeys"]), 121)
        for tn, v in (("keen::RootMotionAnimation", rm), ("keen::LveAnimation", lv)):
            t = TYPES.get(tn)
            b = R.Encoder(TYPES).encode(t, v)
            self.assertEqual(R.Encoder(TYPES).encode(t, Decoder(TYPES).decode(t, b)), b)

    def test_bad_input(self):
        with self.assertRaises(C.ClipError):
            self.cook("NoSuch")
        doc = Doc(self.glb)
        sk = K.from_gltf(doc)
        small = K.Skeleton([n for n in sk.names if n != "arm_r" and n != "hand_r"], [0xFFFF, 0, 1, 2, 2, 5, 1], [sk.rest[i] for i, n in enumerate(sk.names) if n not in ("arm_r", "hand_r")])
        with self.assertRaises(C.ClipError):
            C.cook_clip(doc, "Idle", small)

    def game_shaped(self):
        """The golem as a game skeleton plays it: joints j<index> with no glTF node, found in the file by the `keen_joint` extra (what
        `kiln skeleton player` and make_clips.py write), the node names left as they are so only the extra can pair them."""
        own = K.from_gltf(Doc(self.glb))
        d = json.loads(self.gltf.read_text())
        for j, node in enumerate(own.nodes):
            d["nodes"][node].setdefault("extras", {})["keen_joint"] = j
        path = self.dir / "golem_game.gltf"
        path.write_text(json.dumps(d))
        game = K.Skeleton([f"j{i}" for i in range(len(own))], own.parents, own.rest, source="game")
        return own, game, Doc(path)

    def test_game_skeleton_pose_matches_own_skeleton(self):
        """A clip cooked onto a game skeleton is the same clip as on the file's own skeleton: every joint's local transform, every frame. The
        animations leave some joints alone (Idle turns arm_r only): those stay at their rest pose, they are not pulled up to the model-space
        transform of the joints above them (the body torn into spikes in the client, dev.26)."""
        own, game, doc = self.game_shaped()
        for name in ("Idle", "WalkF", "Slam"):
            a = anim.parse(C.cook_clip(Doc(self.glb), name, own)[0])
            b = anim.parse(C.cook_clip(doc, name, game)[0])
            moved = {own.joint_of_node(n) for n in doc.animations()[name]}
            for f in range(0, a.frame_count, 9):
                pa, pb = anim.sample_frame(a, float(f), own.default_pose()), anim.sample_frame(b, float(f), game.default_pose())
                for j in range(len(own)):
                    where = f"{name} frame {f} joint {own.names[j]}"
                    self.assertLess(max(abs(x - y) for x, y in zip(pa[1][j], pb[1][j])), 0.001, where)
                    self.assertLess(C.qdeg(pa[0][j], pb[0][j]), 0.1, where)
                    if j not in moved:
                        self.assertLess(max(abs(x - y) for x, y in zip(pb[1][j], game.rest[j][0])), 0.001, f"{where}: not animated, off its rest")
                        self.assertLess(C.qdeg(pb[0][j], game.rest[j][1]), 0.1, f"{where}: not animated, off its rest")

    def test_game_skeleton_file_must_have_its_hierarchy(self):
        """A node is a joint's local transform only under its parent joint's node: a file that moved a joint elsewhere is refused."""
        own, game, doc = self.game_shaped()
        d = json.loads(doc.path.read_text())
        spine, hand, arm = own.nodes[own.index["spine"]], own.nodes[own.index["hand_r"]], own.nodes[own.index["arm_r"]]
        d["nodes"][arm]["children"].remove(hand)
        d["nodes"][spine]["children"].append(hand)
        doc.path.write_text(json.dumps(d))
        with self.assertRaisesRegex(C.ClipError, "the skeleton has it under j"):
            C.cook_clip(Doc(doc.path), "Idle", game)

    def test_events(self):
        dec = Decoder(TYPES)
        v = C.event_sequence_value(TYPES, dec, "anim_x", [{"at": 0.5, "noise": 8}, {"at": 0.1, "foot": "left"}, {"at": 0.2, "sound": "00000000-0000-0000-0000-000000000001", "slot": "Head"},
                                                          {"at": 0.3, "vfx": "00000000-0000-0000-0000-000000000002", "offset": [0, 1, 0]}], 1.0)
        t = TYPES.get("keen::SequenceResource")
        b = R.Encoder(TYPES).encode(t, v)
        back = dec.decode(t, b)
        self.assertEqual([e["$type"].split("::")[-1] for e in back["events"]], ["LeftFootPlantingEvent", "SfxNotifierEvent", "VfxNotifierEvent", "TriggerNoiseEvent"])
        self.assertEqual(back["events"][0]["value"]["time"]["value"], 100000000)
        self.assertEqual(back["events"][2]["value"]["notifierOffset"]["orientationOffset"]["w"], 1.0)
        self.assertEqual(back["length"]["value"], 1000000000)

    def test_ground_events(self):
        # the game's own "sound and effect by the ground" notify, as its flying and walking creatures' clips have it
        dec = Decoder(TYPES)
        v = C.event_sequence_value(TYPES, dec, "anim_x", [{"at": 0.2, "ground": "FlyTouchDown", "slot": "Pelvis", "rayOffsetY": 1.0, "rayLength": 3.0},
                                                          {"at": 0.4, "ground": "NPCWalk"}], 1.0, id_of=lambda i: f"00000000-0000-0000-0000-00000000000{i + 1}")
        t = TYPES.get("keen::SequenceResource")
        back = dec.decode(t, R.Encoder(TYPES).encode(t, v))
        first, second = [e["value"] for e in back["events"]]
        self.assertEqual([e["$type"].split("::")[-1] for e in back["events"]], ["EnvironmentEffectNotifierEvent"] * 2)
        self.assertEqual((first["environmentEffectType"], first["slot"], first["rayOffsetY"], first["rayLength"]), ("FlyTouchDown", "Pelvis", 1.0, 3.0))
        self.assertEqual((second["environmentEffectType"], second["slot"], second["rayOffsetY"], second["rayLength"]), ("NPCWalk", "Root", 0.5, 1.5))
        self.assertNotEqual(first["eventGuid"], second["eventGuid"])
        for bad in ("Gallop", "Count"):
            with self.assertRaisesRegex(C.ClipError, "FlyTouchDown"):
                C.event_sequence_value(TYPES, dec, "anim_x", [{"at": 0.1, "ground": bad}], 1.0)


class Graphs(Base):
    def clips(self, names, dur=1.0, **kw):
        return {n: dict({"guid": G.derive("m", "clip", n), "duration": dur, "loop": True, "rootMotion": False, "events": False}, **kw) for n in names}

    def compile(self, states, extra=None, clips=None):
        sk = K.from_gltf(self.glb)
        sk.guid = "00000000-0000-0000-0000-00000000000a"
        spec = dict({"states": states}, **(extra or {}))
        c = G.Compiler("m", "g", spec, sk, clips if clips is not None else self.clips(["a", "b", "c", "d", "e"]))
        v, info = c.compile()
        G.check_fields(TYPES, v)
        t = TYPES.get(GRAPH)
        raw = R.Encoder(TYPES).encode(t, v)
        self.assertEqual(R.Encoder(TYPES).encode(t, Decoder(TYPES, max_array=1 << 20).decode(t, raw)), raw)
        return v, info, c

    def test_a_ground_event_needs_its_slot(self):
        # the game looks from a slot only when the creature's graph sets it (joint 0 is "not set" in the game's own graphs)
        clips = self.clips(["a", "b"])
        clips["a"]["groundSlots"] = ["Head", "Root"]
        joints = K.from_gltf(self.glb).names
        states = {"i": {"engine": "Idle", "clip": "a"}}
        said = lambda slots: [w.split("slot ")[1].split(",")[0] for w in self.compile(states, {"slots": slots} if slots else {}, clips)[1]["warnings"] if "ground" in w]
        self.assertEqual(said({"Head": joints[1]}), ["Root"])
        self.assertEqual(said({"Head": joints[1], "Root": joints[0]}), ["Root"])
        self.assertEqual(said({"Head": joints[1], "Root": joints[2]}), [])
        self.assertEqual(said({"Pelvis": joints[1]}), ["Head", "Root"])
        self.assertEqual(said({}), [])
        self.assertEqual([w for w in self.compile({"i": {"engine": "Idle", "clip": "b"}}, {"slots": {"Head": joints[1]}}, clips)[1]["warnings"] if "ground" in w], [])

    def node(self, v, kind):
        return [n["value"] for n in v["nodeDefinitions"] if n["value"]["type"] == kind]

    def test_the_pose_stack_is_counted(self):
        self.assertEqual((PS.pose_bytes(164), PS.room(164), PS.room(92), PS.room(178), PS.room(255)), (7888, 16, 29, 15, 10))
        one, _, _ = self.compile({"idle": {"engine": "Idle", "clip": "a"}})
        self.assertEqual(PS.most(one), 2)  # a machine costs its deepest state and one more
        two, _, _ = self.compile({"idle": {"engine": "Idle", "clip": "a"}, "rear": {"clip": "b"}})
        self.assertEqual(PS.most(two), 2)  # however many of its changes run
        blend = {"input": "turn", "circular": False, "clips": {"0": "a", "1": "b"}}
        deep = {"input": "moveDirection", "circular": False, "clips": {"0": "a", "9": {"blend": blend}}}
        v, _, _ = self.compile({"idle": {"engine": "Idle", "clip": "a"}, "walk": {"blend": blend}})
        self.assertEqual(PS.most(v), 3)  # the blend's first clip lies there while the second is worked out
        self.assertFalse(PS.new_shapes(v))
        v, _, _ = self.compile({"idle": {"engine": "Idle", "clip": "a"}, "walk": {"blend": blend}, "run": {"blend": deep}})
        self.assertEqual(PS.most(v), 4)
        self.assertTrue(PS.new_shapes(v))
        # a change that takes no time leaves the pose it comes from lying there
        v, _, _ = self.compile({"idle": {"engine": "Idle", "clip": "a"}, "rear": {"clip": "b", "blendIn": 0}})
        self.assertEqual(PS.most(v), 3)

    def test_a_graph_that_cooks_today_is_warned_not_refused(self):
        flat, _, _ = self.compile({"idle": {"engine": "Idle", "clip": "a"}, "walk": {"blend": {"input": "turn", "circular": False,
                                                                                               "clips": {"0": "a", "1": "b"}}}})
        blend = {"input": "turn", "circular": False, "clips": {"0": "a", "1": "b"}}
        nested, _, _ = self.compile({"idle": {"engine": "Idle", "clip": "a"},
                                     "walk": {"blend": {"input": "moveDirection", "circular": False, "clips": {"0": "a", "9": {"blend": blend}}}}})
        self.assertEqual(PS.check(flat, 164), ({"most": 3, "room": 16}, None, False))
        info, said, refused = PS.check(flat, 540)  # 3 poses of 5: two to spare
        self.assertEqual(info, {"most": 3, "room": 5})
        self.assertIn("Close to the end", said)
        self.assertFalse(refused)
        info, said, refused = PS.check(flat, 1360)  # room for 2
        self.assertIn("writes past its memory", said)
        self.assertFalse(refused)  # it cooks today
        self.assertTrue(PS.check(nested, 1360)[2])  # a blend inside a blend did not cook before 33.28
        self.assertIsNone(PS.check(nested, 164)[1])
        # a raw graph could hold one before, and may leave out fields: it is told, never refused
        info, said, refused = PS.check(nested, 1360, raw=True)
        self.assertEqual((info["most"], refused), (4, False))
        self.assertIn("writes past its memory", said)
        for broken, words in [({}, "no 'nodeDefinitions'"), ({"nodeDefinitions": [{"value": 4}], "rootNode": {"value": 1}}, "not written as")]:
            info, said, refused = PS.check(broken, 164, raw=True)
            self.assertEqual((info, refused), ({"room": 16}, False))
            self.assertIn(words, said)
        # a node whose cost has not been read is named, not guessed
        self.node(flat, "SampleAnimationClip")[0]["type"] = "RotateBone"
        info, said, refused = PS.check(flat, 164)
        self.assertEqual((info, refused), ({"room": 16}, False))
        self.assertIn("a node of the kind RotateBone", said)

    def test_a_state_that_begins_in_step(self):
        states = {"idle": {"engine": "Idle", "clip": "a"}, "trot": {"clip": "b", "sync": True},
                  "jump": {"clip": "a", "then": "air", "sync": True}, "air": {"clip": "b", "sync": True}, "rear": {"clip": "b"}}
        v, _, _ = self.compile(states)
        synced = sorted(n["debugName"] for n in self.node(v, "StateMachineState") if n["syncStartTime"])
        self.assertEqual(synced, ["air", "jump", "jump", "trot"])  # the chain's own state too, which the machine above changes to
        plain = {k: {x: y for x, y in st.items() if x != "sync"} for k, st in states.items()}
        self.assertFalse(any(n["syncStartTime"] for n in self.node(self.compile(plain)[0], "StateMachineState")))

    def test_sync_between_groups_goes_by_the_group(self):
        # above 34 looks the game takes "sync" from the group a change goes into, so no group mixes states with and without it
        states = {"idle": {"engine": "Idle", "clip": "a"}}
        states.update({f"look{i}": {"clip": "b", "sync": i % 3 == 0} for i in range(40)})
        states["jump"] = {"clip": "c", "then": "air", "sync": True}
        states["air"] = {"clip": "d"}
        v, info, _ = self.compile(states, {"entry": "idle"})
        nodes = {n["value"]["id"]["value"]: n["value"] for n in v["nodeDefinitions"]}
        for name, st in states.items():
            want = states["jump"]["sync"] if name == "air" else st.get("sync", False)  # the machine above changes to the chain
            mine = {nodes[group]["syncStartTime"] for group, _, ids in self.ways(v) if int(info["states"][name]["id"], 16) in ids}
            self.assertEqual(mine, {want}, name)

    def test_flat_states(self):
        v, info, _ = self.compile({"idle": {"engine": "Idle", "clip": "a"}, "slam": {"clip": "b", "blendIn": 0.1}}, {"slots": {"HandR": "hand_r"}})
        self.assertEqual(info["states"]["idle"]["id"], "0x1490bed7")
        self.assertEqual(info["states"]["idle"]["guid"], "2e701760-3fb1-4e08-b14a-4e012cac15d0")
        g = info["states"]["slam"]["guid"]
        self.assertEqual(g, G.derive("m", "state", "slam"))
        self.assertEqual(int(info["states"]["slam"]["id"], 16), animgraph.fnv_guid(g))
        self.assertEqual(v["slotBoneIndexMapping"][8], 5)
        sm = self.node(v, "StateMachine")
        self.assertEqual(len(sm), 1)
        self.assertEqual(sm[0]["numGlobalTransitions"], 2)
        self.assertEqual(len(sm[0]["globalTransitions"]), 34)
        pos = {n["value"]["id"]["value"]: i for i, n in enumerate(v["nodeDefinitions"])}
        for n in self.node(v, "PoseResult"):
            self.assertLess(pos[n["input"]["value"]], pos[n["id"]["value"]])
        self.assertEqual(v["nodeDefinitions"][-1]["value"]["id"]["value"], v["rootNode"]["value"])

    def test_derive_matches_blockids(self):
        # the C# rule (Kiln.Blocks BlockIds.Derive): UUIDv5 of "<mod>:<kind>:<name>" under this namespace
        import uuid
        self.assertEqual(G.derive("m", "state", "slam"), str(uuid.uuid5(uuid.UUID("6f6d2a44-53c1-5c52-9d51-0a3c6e1f2b77"), "m:state:slam")))

    def ways(self, v):
        """The outer machine's ways as [(group state's node id, seconds, the state ids asked for)]."""
        nodes = {n["value"]["id"]["value"]: n["value"] for n in v["nodeDefinitions"]}
        top = [m for m in self.node(v, "StateMachine") if m["debugName"] == "g"][0]
        out = []
        for w in top["globalTransitions"][:top["numGlobalTransitions"]]:
            self.assertEqual(nodes[w["toState"]["value"]]["type"], "StateMachineState")
            out.append((w["toState"]["value"], round(w["duration"], 4), [x["value"] for x in nodes[w["conditionNode"]["value"]]["values"]]))
        return out

    def test_a_change_between_groups_keeps_its_own_fade(self):
        fades = (0.05, 0.2, 0.65)
        states = {"idle": {"engine": "Idle", "clip": "a", "blendIn": 0.35}}
        states.update({f"look{i}": {"clip": "b", "blendIn": fades[i % 3]} for i in range(40)})
        states["jump"] = {"clip": "c", "blendIn": 0.12, "then": "air"}
        states["air"] = {"clip": "d", "blendIn": 0.9}  # reached from inside the chain: the way in takes the jump's
        v, info, _ = self.compile(states, {"entry": "idle"})
        ways = self.ways(v)
        for name, st in states.items():
            want = states["jump"]["blendIn"] if name == "air" else st["blendIn"]
            mine = [seconds for _, seconds, ids in ways if int(info["states"][name]["id"], 16) in ids]
            self.assertEqual(mine, [round(want, 4)], name)
        self.assertEqual(len({s for s, _, _ in ways}), 2)  # still the two groups, in the order of the block
        self.assertEqual(len(ways), len({(s, seconds) for s, seconds, _ in ways}))  # one way for each time a group has
        self.assertLessEqual(len(ways), 34)
        self.assertEqual(info["warnings"], [])
        ids = {n["value"]["id"]["value"] for n in v["nodeDefinitions"]}
        self.assertNotIn(animgraph.fnv1a32(b"m.g.group.0"), ids)  # another shape, other names
        self.assertIn(animgraph.fnv1a32(b"m.g.fades.0"), ids)

    def test_one_fade_in_each_group_keeps_the_names(self):
        v, _, _ = self.compile({f"s{i}": {"clip": "a", "engine": "Idle"} if i == 0 else {"clip": "a"} for i in range(40)})
        ids = {n["value"]["id"]["value"] for n in v["nodeDefinitions"]}
        self.assertIn(animgraph.fnv1a32(b"m.g.group.1"), ids)
        self.assertEqual(len(self.ways(v)), 2)

    def test_a_chain_tail_alone_does_not_slow_the_way_in(self):
        states = {f"s{i}": {"clip": "a"} for i in range(40)}
        states["s0"] = {"clip": "a", "then": "s1"}
        states["s1"] = {"clip": "b", "blendIn": 0.9}
        v, info, _ = self.compile(states, {"entry": "s2"})
        self.assertEqual({seconds for _, seconds, ids in self.ways(v)}, {round(G.DEFAULT_BLEND, 4)})

    def test_a_fades_curve_goes_with_the_state_it_leads_into(self):
        states = {"idle": {"engine": "Idle", "clip": "a"}, "rear": {"clip": "b", "blendIn": 0.1, "blendCurve": "SmoothStep"},
                  "jump": {"clip": "c", "then": "air"}, "air": {"clip": "d", "blendCurve": "SineOut"}}
        v, info, _ = self.compile(states, {"entry": "idle"})
        nodes = {n["value"]["id"]["value"]: n["value"] for n in v["nodeDefinitions"]}
        machines = self.node(v, "StateMachine")
        curves = {nodes[w["toState"]["value"]]["debugName"]: w["blendCurve"] for m in machines for w in m["globalTransitions"][:m["numGlobalTransitions"]]}
        self.assertEqual({k: curves[k] for k in ("idle", "rear", "jump")}, {"idle": "Linear", "rear": "SmoothStep", "jump": "Linear"})
        then = self.node(v, "StateMachineTransition")
        self.assertEqual([t["blendCurve"] for t in then], ["SineOut"])
        with self.assertRaisesRegex(G.GraphError, "blendCurve 'smoothstep' is not one of Linear"):
            self.compile({"idle": {"engine": "Idle", "clip": "a", "blendCurve": "smoothstep"}})

    def test_between_groups_a_change_keeps_its_curve(self):
        states = {"idle": {"engine": "Idle", "clip": "a"}}
        states.update({f"look{i}": {"clip": "b", "blendCurve": "SmoothStep" if i % 2 else "Linear"} for i in range(40)})
        v, info, _ = self.compile(states, {"entry": "idle"})
        top = [m for m in self.node(v, "StateMachine") if m["debugName"] == "g"][0]
        nodes = {n["value"]["id"]["value"]: n["value"] for n in v["nodeDefinitions"]}
        for name, st in states.items():
            mine = [w["blendCurve"] for w in top["globalTransitions"][:top["numGlobalTransitions"]]
                    if int(info["states"][name]["id"], 16) in [x["value"] for x in nodes[w["conditionNode"]["value"]]["values"]]]
            self.assertEqual(mine, [st.get("blendCurve", "Linear")], name)
        self.assertEqual(info["warnings"], [])

    def test_more_fades_than_the_machine_has_ways(self):
        states = {f"s{i}": {"clip": "a", "blendIn": round(0.05 + 0.01 * i, 4)} for i in range(60)}
        v, info, _ = self.compile(states, {"entry": "s0"})
        ways = self.ways(v)
        self.assertEqual(len(ways), 34)
        for name, st in states.items():
            mine = [seconds for _, seconds, ids in ways if int(info["states"][name]["id"], 16) in ids]
            self.assertEqual(len(mine), 1, name)
            self.assertGreaterEqual(mine[0] + 1e-6, st["blendIn"], name)  # a shared time is the longer one
            self.assertLess(mine[0] - st["blendIn"], 0.05, name)
        self.assertTrue(all("34 ways between groups" in w for w in info["warnings"]))
        self.assertEqual(len(info["warnings"]), 60 - 34)

    def test_more_than_34_states_nest(self):
        states = {f"s{i}": {"clip": "a"} for i in range(40)}
        states["idle"] = {"engine": "Idle", "clip": "b"}
        v, info, _ = self.compile(states, {"entry": "idle"})
        self.assertTrue(info["nested"])
        sm = self.node(v, "StateMachine")
        self.assertEqual(len(sm), 3)
        for m in sm:
            self.assertLessEqual(m["numGlobalTransitions"], 34)
        outer = sm[-1]
        self.assertEqual(outer["debugName"], "g")
        lists = self.node(v, "IdParameterEqualsConstantList")
        self.assertEqual(len(lists), 2)
        all_ids = sorted(x["value"] for l in lists for x in l["values"])
        self.assertEqual(all_ids, sorted(int(s["id"], 16) for s in info["states"].values()))
        ids = {n["value"]["id"]["value"]: n["value"] for n in v["nodeDefinitions"]}
        self.assertTrue(any(ids[outer["entryState"]["value"]]["poseResult"] for _ in [0]))

    def test_chains_are_their_own_machine(self):
        v, info, _ = self.compile({"a": {"clip": "a", "loop": False, "then": "b"}, "b": {"clip": "b", "loop": False, "then": "c"}, "c": {"clip": "c"}, "d": {"clip": "d"}})
        sm = self.node(v, "StateMachine")
        self.assertEqual([m["debugName"] for m in sm], ["a", "g"])
        inner, outer = sm
        self.assertEqual(outer["numGlobalTransitions"], 2)
        self.assertEqual(inner["numGlobalTransitions"], 2, "the first state of a chain has no global transition: the input stays on its id")
        trs = self.node(v, "StateMachineTransition")
        self.assertEqual(len(trs), 2)
        self.assertTrue(all(t["autoTransition"] for t in trs))
        lst = self.node(v, "IdParameterEqualsConstantList")[0]
        self.assertEqual(len(lst["values"]), 3, "any of the chain's ids enters it")
        self.assertEqual(sorted(x["value"] for x in lst["values"]), sorted(int(info["states"][k]["id"], 16) for k in "abc"))

    def test_chains_count_once_when_nesting(self):
        states = {f"s{i}": {"clip": "a"} for i in range(33)}
        states["c1"] = {"clip": "a", "loop": False, "then": "c2"}
        states["c2"] = {"clip": "b"}
        v, info, _ = self.compile(states)
        self.assertFalse(info["nested"], "33 states + one chain are 34 items")
        states["one_more"] = {"clip": "a"}
        v, info, _ = self.compile(states)
        self.assertTrue(info["nested"])

    def test_two_ways_into_a_state_refused(self):
        with self.assertRaises(G.GraphError):
            self.compile({"a": {"clip": "a", "then": "c"}, "b": {"clip": "a", "then": "c"}, "c": {"clip": "b"}})

    def test_blend(self):
        v, info, _ = self.compile({"walk": {"engine": "Walk", "blend": {"input": "moveDirection", "clips": {"90": "a", "-90": "b", "0": "c"}}}})
        b = self.node(v, "BlendSpace_1D")[0]
        self.assertEqual([i["parameterValue"] for i in b["items"]], [-90.0, 0.0, 90.0])
        self.assertEqual(b["parameterHash"]["value"], 0x28BB2FF6)
        self.assertEqual(info["floatInputs"], ["0x28bb2ff6"])
        v, info, _ = self.compile({"s": {"blend": {"input": "mine", "clips": {"0": "a", "1": "b"}}}})
        self.assertEqual(int(info["floatInputs"][0], 16), animgraph.fnv_guid(G.derive("m", "input", "mine")))

    @staticmethod
    def by_speed(slow, fast, **kw):
        return dict({"input": "groundSpeed", "clips": {"5.4": slow, "9": fast}, "circular": False, "smoothing": -1}, **kw)

    def nested(self, clips, extra=None, **blend):
        b = dict({"input": "turn", "clips": clips, "circular": False, "smoothing": -1}, **blend)
        return self.compile({"run": dict({"engine": "Run", "blend": b}, **(extra or {}))})

    def target(self, v, item):
        return next(n["value"] for n in v["nodeDefinitions"] if n["value"]["id"]["value"] == item["inputId"]["value"])

    def test_nested_blend(self):
        v, info, _ = self.nested({"0": {"blend": self.by_speed("c", "d")}, "-1": {"blend": self.by_speed("a", "b")}, "1": "e"})
        pose = self.node(v, "PoseResult")[0]
        top = self.target(v, {"inputId": pose["input"]})
        self.assertEqual(top["parameterHash"]["value"], animgraph.fnv_guid(G.derive("m", "input", "turn")))
        self.assertEqual([(i["mode"], i["parameterValue"]) for i in top["items"]], [("Advanced", -1.0), ("Advanced", 0.0), ("Regular", 1.0)])
        left = self.target(v, top["items"][0])
        self.assertEqual(left["parameterHash"]["value"], 0x251EA4F4)
        self.assertEqual([(i["mode"], i["animation"]) for i in left["items"]], [("Regular", G.derive("m", "clip", "a")), ("Regular", G.derive("m", "clip", "b"))])
        # the engine's form of an item that is another blend
        item = top["items"][0]
        self.assertEqual((item["animation"], item["animationHash"]["value"], item["animationDuration"], item["hasSequences"], item["applySpeedMultiplier"]),
                         (animgraph.ZERO, 0, 0.0, False, True))
        # the numbers the graph lists: the speed's blends before the turn over them
        self.assertEqual(info["floatInputs"], ["0x251ea4f4", f"0x{top['parameterHash']['value']:08x}"])
        # a node is written before what uses it
        order = [n["value"]["id"]["value"] for n in v["nodeDefinitions"]]
        for i in top["items"][:2]:
            self.assertLess(order.index(i["inputId"]["value"]), order.index(top["id"]["value"]))

    def test_nested_blend_is_the_graph_a_script_would_write(self):
        """The same graph as taking the plain cook and putting a turn over its blend by speed by hand, node by node."""
        for sides in ({"-1": ("a", "b"), "1": ("e", "a")}, {"-1": "a", "1": "e"}):
            with self.subTest(sides=sides):
                nest = lambda s: s if isinstance(s, str) else {"blend": self.by_speed(*s)}
                mine, _, _ = self.nested({"-1": nest(sides["-1"]), "0": {"blend": self.by_speed("c", "d")}, "1": nest(sides["1"])})
                by_hand, _, _ = self.compile({"run": {"engine": "Run", "blend": self.by_speed("c", "d")}})
                nodes = by_hand["nodeDefinitions"]
                straight = next(n for n in nodes if n["value"]["type"] == "BlendSpace_1D")
                turn = animgraph.fnv_guid(G.derive("m", "input", "turn"))
                zero = animgraph.ZERO

                def item(value, clip):
                    g = G.derive("m", "clip", clip)
                    return {"mode": "Regular", "parameterValue": value, "applySpeedMultiplier": True, "animationDuration": 1.0, "animation": g,
                            "animationGenderAlternative": zero, "animationHash": {"value": animgraph.fnv_guid(g)}, "animationGenderAlternativeHash": {"value": 0},
                            "hasSequences": False, "inputId": {"value": 0}}

                def of(value, node):
                    return {"mode": "Advanced", "parameterValue": value, "applySpeedMultiplier": True, "animationDuration": 0.0, "animation": zero,
                            "animationGenderAlternative": zero, "animationHash": {"value": 0}, "animationGenderAlternativeHash": {"value": 0},
                            "hasSequences": False, "inputId": {"value": node}}

                def blend(number, items):
                    n = copy.deepcopy(straight)
                    n["value"]["id"], n["value"]["items"] = {"value": number}, items
                    return n

                new, over = [], [of(0.0, straight["value"]["id"]["value"])]
                for number, at in ((1, "-1"), (2, "1")):
                    if isinstance(sides[at], str):
                        over.append(item(float(at), sides[at]))
                        continue
                    new.append(blend(number, [item(5.4, sides[at][0]), item(9.0, sides[at][1])]))
                    over.append(of(float(at), number))
                top = blend(3, sorted(over, key=lambda i: i["parameterValue"]))
                top["value"]["parameterHash"] = {"value": turn}
                at = nodes.index(straight) + 1
                nodes[at:at] = new + [top]
                pose = next(n["value"] for n in nodes if n["value"]["type"] == "PoseResult")
                pose["input"] = {"value": 3}
                by_hand["floatParameters"]["parameterIds"].append({"value": turn})
                # the two name their new nodes differently: walk both from the pose and give mine the names of the other
                names = {}

                def walk(a, b):
                    names[a] = b
                    x, y = (self.target(g, {"inputId": {"value": i}}) for g, i in ((mine, a), (by_hand, b)))
                    for i, j in zip(x["items"], y["items"], strict=True):
                        if i["mode"] == "Advanced":
                            walk(i["inputId"]["value"], j["inputId"]["value"])

                walk(self.node(mine, "PoseResult")[0]["input"]["value"], 3)

                def renamed(x):
                    if isinstance(x, dict):
                        return {"value": names.get(x["value"], x["value"])} if set(x) == {"value"} else {k: renamed(y) for k, y in x.items()}
                    return [renamed(y) for y in x] if isinstance(x, list) else x

                by_id = lambda g: sorted(g["nodeDefinitions"], key=lambda n: n["value"]["id"]["value"])
                self.assertEqual(by_id(renamed(mine)), by_id(by_hand))
                self.assertEqual({k: x for k, x in mine.items() if k != "nodeDefinitions"}, {k: x for k, x in by_hand.items() if k != "nodeDefinitions"})

    def test_nested_blend_three_deep_and_top_speed(self):
        inner = {"blend": {"input": "lean", "clips": {"0": "a", "1": "b"}}}
        mid = {"blend": {"input": "climb", "clips": {"0": inner, "1": "c"}}}
        v, info, _ = self.nested({"0": mid, "1": "d"}, {"speed": 2.0})
        top = self.target(v, {"inputId": self.node(v, "PoseResult")[0]["input"]})
        second = self.target(v, top["items"][0])
        third = self.target(v, second["items"][0])
        self.assertEqual([i["mode"] for i in third["items"]], ["Regular", "Regular"])
        self.assertEqual(len(info["floatInputs"]), 3)
        # a state's speed plays the whole: once, on the outermost blend
        self.assertEqual([n["speedController"]["rawValueController"]["speedMultiplier"] for n in (top, second, third)], [2.0, 1.0, 1.0])
        order = [n["value"]["id"]["value"] for n in v["nodeDefinitions"]]
        self.assertLess(order.index(third["id"]["value"]), order.index(second["id"]["value"]))
        self.assertLess(order.index(second["id"]["value"]), order.index(top["id"]["value"]))

    def test_nested_blend_in_an_additive_layer(self):
        blend = {"input": "turn", "clips": {"0": {"blend": self.by_speed("c", "d")}, "1": "b"}}
        v, *_ = self.compile({"i": {"clip": "a"}}, {"layers": [{"name": "f", "overlay": "hit", "reference": "a", "blend": blend}]})
        by = {n["value"]["id"]["value"]: n["value"] for n in v["nodeDefinitions"]}
        top = next(n for n in self.node(v, "BlendSpace_1D") if n["parameterHash"]["value"] != 0x251EA4F4)
        # the clips are made additive where they are sampled, once: what blends those blends them as they come
        self.assertEqual(top["additiveType"], "None")
        self.assertEqual([i["mode"] for i in top["items"]], ["Advanced", "Advanced"])
        self.assertEqual({by[i["inputId"]["value"]]["additiveType"] for i in top["items"]}, {"Additive_LocalSpace"})

    def test_nested_blend_refusals(self):
        ok = self.by_speed("a", "b")
        for bad, words in [({"blend": {"clips": {"0": "a", "1": "b"}}}, ("state run: blend 1", "input and clips")),
                           ({"blend": {"input": "x", "clips": {}}}, ("state run: blend 1", "input and clips")),
                           ({"blend": {"input": "x", "clips": {"0": "a"}}}, ("state run: blend 1", "two clips or more")),
                           ({"blend": dict(ok, clips={"nan": "a", "1": "b"})}, ("state run: blend 1", "'nan' is not a number")),
                           ({"blend": dict(ok, clips={"1e39": "a", "1": "b"})}, ("state run: blend 1", "'1e39' is not a number")),
                           ({"blend": dict(ok, smoothing=float("nan"))}, ("state run: blend 1", "smoothing nan")),
                           ({"blend": dict(ok, smoothing=None)}, ("state run: blend 1", "smoothing None")),
                           ({"blend": dict(ok, input="0x1ffffffff")}, ("state run: blend 1", "32-bit id above 0")),
                           ({"blend": dict(ok, input="0xZZ")}, ("state run: blend 1", "32-bit id above 0")),
                           ({"blend": dict(ok, input="other-mod:")}, ("state run: blend 1", "mod-id:name")),
                           ({"blend": dict(ok, input="")}, ("state run: blend 1", "a float input is a name")),
                           ({"blend": {"input": "x"}}, ("state run: blend 1", "input and clips")),
                           ({"blend": dict(ok, clips={"5.4": "a", "9": "zz"})}, ("state run: blend 1: blend 9", "no clip 'zz'")),
                           ({"blend": dict(ok, clips={"fast": "a", "9": "b"})}, ("state run: blend 1", "'fast' is not a number")),
                           ({"clip": "a"}, ("state run: blend 1", "a clip's name or {\"blend\"")),
                           ({"blend": ok, "speed": 2}, ("state run: blend 1", "a clip's name or {\"blend\"")),
                           (7, ("state run: blend 1", "a clip's name or {\"blend\""))]:
            with self.subTest(bad=bad):
                with self.assertRaises(G.GraphError) as e:
                    self.nested({"0": "c", "1": bad})
                for word in words:
                    self.assertIn(word, str(e.exception))
        # five numbers of its own, each on a blend inside the one before: compiles and warns (4 known to work beside locomotion)
        deep = "b"
        for n in ("n4", "n3", "n2", "n1"):
            deep = {"blend": {"input": n, "clips": {"0": "a", "1": deep}}}
        v, info, _ = self.nested({"0": deep, "1": "c"})
        self.assertEqual(len(self.node(v, "BlendSpace_1D")), 5)
        self.assertTrue(any("5 float inputs of its own" in w and "leaving 4" in w for w in info["warnings"]), info["warnings"])

    def test_nested_blend_twenty_deep(self):
        """No depth of Kiln's own; the same number and the same clips at every level."""
        deep = "b"
        for _ in range(19):
            deep = {"blend": {"input": "turn", "clips": {"0": "a", "1": deep}}}
        v, info, _ = self.nested({"0": "a", "1": deep})
        self.assertEqual(len(self.node(v, "BlendSpace_1D")), 20)
        self.assertEqual((len(info["floatInputs"]), info["warnings"]), (1, []))

    def test_two_clips_at_one_value_warn(self):
        _, info, _ = self.nested({"0": {"blend": self.by_speed("a", "b")}, "1": "c", "1.0": "d"})
        self.assertEqual([w for w in info["warnings"] if "same value" in w], ["state run: '1' and '1.0' are the same value: only one of the two can be seen"])

    def test_nested_blend_lengths_warn_where_they_differ(self):
        clips = dict(self.clips(["a", "b"]), **self.clips(["c", "d"], dur=0.5))
        turn = lambda *sides: {"s": {"blend": {"input": "turn", "clips": {str(i): {"blend": self.by_speed(*x)} for i, x in enumerate(sides)}}}}
        _, info, _ = self.compile(turn(("a", "c"), ("b", "d")), clips=clips)
        self.assertEqual(sorted(w.split(": blended")[0] for w in info["warnings"]), ["state s: blend 0", "state s: blend 1"])
        _, info, _ = self.compile(turn(("a", "b"), ("c", "d")), clips=clips)
        self.assertEqual([w.split(": blended")[0] for w in info["warnings"]], ["state s"])
        self.assertIn("0.5, 1.0 s", info["warnings"][0])

    def test_input_of_another_mod(self):
        v, info, _ = self.compile({"s": {"blend": {"input": "other-mod:turn", "clips": {"0": "a", "1": "b"}}}})
        self.assertEqual(int(info["floatInputs"][0], 16), animgraph.fnv_guid(G.derive("other-mod", "input", "turn")))
        # the first colon parts the two, as in ActorAnimations.GraphInputId
        v, info, _ = self.compile({"s": {"blend": {"input": "other-mod:a:b", "clips": {"0": "a", "1": "b"}}}})
        self.assertEqual(int(info["floatInputs"][0], 16), animgraph.fnv_guid(G.derive("other-mod", "input", "a:b")))
        v, info, _ = self.compile({"s": {"blend": {"input": "m:turn", "clips": {"0": "a", "1": "b"}}}})
        self.assertEqual(int(info["floatInputs"][0], 16), animgraph.fnv_guid(G.derive("m", "input", "turn")))

    def test_a_timed_state(self):
        v, info, _ = self.compile({"i": {"clip": "a"}, "buck": {"clip": "b", "loop": False, "timed": True}})
        clips = self.node(v, "SampleAnimationClip")
        start, = self.node(v, "FloatParameter")
        state = int(info["states"]["buck"]["id"], 16)
        number = G.progress_id(state)
        self.assertEqual(start["parameterHash"]["value"], number)
        self.assertEqual([(c["progressionPin"]["value"], c["loop"], c["loopMode"]) for c in clips], [(0, True, "Auto"), (start["id"]["value"], False, "Auto")])
        self.assertEqual([p["value"] for p in v["floatParameters"]["parameterIds"]], [number], "the graph lists the number it reads")
        self.assertEqual((info["starts"], info["floatInputs"]), ({"buck": f"0x{G.start_id(state):08x}"}, []))
        ids = [n["value"]["id"]["value"] for n in v["nodeDefinitions"]]
        self.assertLess(ids.index(start["id"]["value"]), ids.index(clips[1]["id"]["value"]), "a node stands before the one that reads it")
        # without the key, or with it off, nothing changes
        plain, off = ({"i": {"clip": "a"}, "buck": dict({"clip": "b", "loop": False}, **x)} for x in ({}, {"timed": False}))
        (v1, i1, _), (v2, i2, _) = self.compile(plain), self.compile(off)
        self.assertEqual((v1, i1), (v2, i2))
        self.assertNotIn("starts", i1)
        self.assertEqual(PS.most(v), PS.most(v1), "a clip that reads a number holds as many poses as one that plays by itself")

    def test_a_timed_state_refuses(self):
        clip = {"clip": "b", "timed": True}
        moving = self.clips(["a", "b", "c", "d", "e"])
        moving["b"]["rootMotion"] = True
        for states, clips, word in [({"i": dict(clip, engine="Idle")}, None, "a state of its own"), ({"i": dict(clip, id="0x12345678")}, None, "a state of its own"),
                                    ({"i": {"timed": True, "blend": {"input": "x", "clips": {"0": "a", "1": "b"}}}}, None, "one clip"),
                                    ({"i": dict(clip, speed=2)}, None, "speed"), ({"i": dict(clip, then="j"), "j": {"clip": "a"}}, None, "then"),
                                    ({"i": clip, "j": {"clip": "a", "then": "i"}}, None, "j goes on to it"), ({"i": clip}, moving, "root motion"),
                                    ({"i": dict(clip, timed=1)}, None, "true or false")]:
            with self.subTest(word=word):
                with self.assertRaises(G.GraphError) as e:
                    self.compile(states, clips=clips)
                self.assertIn(word, str(e.exception))

    def test_a_timed_state_has_its_place(self):
        own = {f"s{i}": {"blend": {"input": f"in{i}", "clips": {"0": "a", "1": "b"}}} for i in range(3)}
        _, info_ok, _ = self.compile(dict(own, t={"clip": "a", "timed": True}))
        self.assertEqual([w for w in info_ok["warnings"] if "float inputs" in w], [])
        _, info_over, _ = self.compile(dict(own, t={"clip": "a", "timed": True}, u={"clip": "b", "timed": True}))
        self.assertTrue(any("3 float inputs of its own and 2 for its timed states" in w for w in info_over["warnings"]), info_over["warnings"])
        own.pop("s0")
        _, info_six, _ = self.compile(dict(own, **{f"t{i}": {"clip": "a", "timed": True} for i in range(6)}))
        self.assertEqual([w for w in info_six["warnings"] if "float inputs" in w], [])

    def test_layer_with_overlay_and_mask(self):
        v, info, c = self.compile({"i": {"clip": "a"}}, {"layers": [{"name": "f", "overlay": "hit", "clip": "b", "reference": "c", "weight": 0.5, "bones": ["arm_r"]}]})
        lb = self.node(v, "LayerBlend")[0]
        self.assertEqual(lb["blendOptions"]["blendMode"], "Additive")
        self.assertEqual(lb["blendOptions"]["layerWeight"], 0.5)
        self.assertEqual(lb["blendOptions"]["boneMask"], c.masks[0][1])
        self.assertEqual(c.masks[0][2]["entries"], [{"boneIndex": 4, "weight": 1.0}])
        self.assertEqual(self.node(v, "IsOverlayActive")[0]["overlay"]["value"], 0xC6B6F9D4)
        self.assertEqual(self.node(v, "SampleAnimationClip")[1]["additiveType"], "Additive_LocalSpace")
        self.assertEqual(self.node(v, "SampleAnimationClip")[1]["additiveReferenceAnimation"], G.derive("m", "clip", "c"))
        self.assertEqual(len(self.node(v, "StateMachineTransition")), 5)

    def test_override_layer(self):
        v, *_ = self.compile({"i": {"clip": "a"}}, {"layers": [{"name": "up", "mode": "override", "clip": "b", "bones": {"spine": 0.5}}]})
        self.assertEqual(self.node(v, "LayerBlend")[0]["blendOptions"]["blendMode"], "Override")

    def test_refusals(self):
        for states, extra, word in [({}, None, "no states"), ({"i": {"clip": "zz"}}, None, "no clip"), ({"i": {}}, None, "needs clip or blend"),
                                    ({"i": {"clip": "a", "blend": {}}}, None, "not both"), ({"i": {"engine": "Nope", "clip": "a"}}, None, "engine state"),
                                    ({"a": {"engine": "Idle", "clip": "a"}, "b": {"id": "0x1490bed7", "clip": "a"}}, None, "same state id"),
                                    ({"i": {"clip": "a"}}, {"entry": "x"}, "entry"), ({"i": {"clip": "a", "then": "x"}}, None, "then"),
                                    ({"i": {"clip": "a"}}, {"slots": {"Nope": "root"}}, "slot"), ({"i": {"clip": "a"}}, {"slots": {"Head": "nope"}}, "joint"),
                                    ({"i": {"clip": "a"}}, {"layers": [{"name": "x", "clip": "b"}]}, "reference"), ({"i": {"clip": "a"}}, {"layers": [{"name": "x", "mode": "override", "clip": "b", "bones": ["no"]}]}, "joint")]:
            with self.subTest(word=word):
                with self.assertRaises(G.GraphError) as e:
                    self.compile(states, extra)
                self.assertIn(word, str(e.exception))
        many = {f"s{i}": {"blend": {"input": f"in{i}", "clips": {"0": "a", "1": "b"}}} for i in range(5)}
        v_many, info_many, _ = self.compile(many)
        self.assertEqual(len(self.node(v_many, "BlendSpace_1D")), 5)
        self.assertTrue(any("5 float inputs of its own" in w and "leaving 4" in w for w in info_many["warnings"]), info_many["warnings"])
        _, info_four, _ = self.compile({f"s{i}": {"blend": {"input": f"in{i}", "clips": {"0": "a", "1": "b"}}} for i in range(4)})
        self.assertEqual([w for w in info_four["warnings"] if "float inputs" in w], [])
        self.compile({"s": {"blend": {"input": "moveDirection", "clips": {"0": "a", "1": "b"}}}})


    # ------------------------------------------------------------------------------------ a layer with states of its own

    def layered(self, states, entries, clips=None, extra=None, **layer):
        """A graph of `states` under one override layer "l" with `entries` -> (value, info, compiler)."""
        lay = dict({"name": "l", "mode": "override", "bones": ["spine"], "states": entries}, **layer)
        return self.compile(states, dict({"layers": [lay]}, **(extra or {})), clips)

    def nodes_of(self, v):
        return {n["value"]["id"]["value"]: n["value"] for n in v["nodeDefinitions"]}

    def matches(self, nodes, ref, value):
        c = nodes[ref["value"]]
        if c["type"] == "IdParameterEqualsConstant":
            return c["value"]["value"] == value
        self.assertEqual(c["type"], "IdParameterEqualsConstantList")
        return value in [x["value"] for x in c["values"]]

    def move(self, nodes, m, at, value):
        """What machine `m`, in the state `at`, does when the state input turns to `value`: (state, seconds, curve), or None when it stays.
        Fails when two ways ask for it: which of them the engine takes is not written down."""
        found = []
        for w in m["globalTransitions"][:m["numGlobalTransitions"]]:
            if self.matches(nodes, w["conditionNode"], value):
                found.append((w["toState"]["value"], round(w["duration"], 4), w["blendCurve"]))
        for t in (nodes[x["value"]] for x in m["transitions"]):
            if t["fromState"]["value"] == at and not t["autoTransition"] and self.matches(nodes, t["conditionNode"], value):
                found.append((t["toState"]["value"], round(t["duration"], 4), t["blendCurve"]))
        self.assertLessEqual(len(found), 1, f"two ways from {nodes[at]['debugName']}")
        return found[0] if found and found[0][0] != at else None

    def walk_pairs(self, states, entries, v, info):
        """Every change of the graph is a change of the layer: from each state to each other one, the layer goes to what its entry says, over
        the same time and curve as the body. Chain members are entered from outside over their chain's first state's time, as the body is."""
        nodes = self.nodes_of(v)
        machines = {m["debugName"]: (i, m) for i, m in nodes.items() if m["type"] == "StateMachine"}
        layer = machines["l"][1]
        rest = [s["value"] for s in layer["states"] if nodes[s["value"]]["debugName"] == "rest"]
        mine = {nodes[s["value"]]["debugName"]: s["value"] for s in layer["states"]}
        self.assertEqual(set(mine) - {"rest"}, set(entries))
        chain_of, heads = {}, {}
        for name, st in states.items():
            at = st
            while at.get("then"):
                chain_of.setdefault(name, name)
                chain_of.setdefault(at["then"], name)
                at = states[at["then"]]
        value = {k: int(info["states"][k]["id"], 16) for k in states}
        walked = 0
        for x in states:
            here = mine[x] if x in entries else rest[0]
            for y in states:
                if x == y:
                    continue
                head = states[chain_of.get(y, y)]
                want = (mine[y] if y in entries else rest[0], round(head.get("blendIn", 0.2), 4), head.get("blendCurve", "Linear"))
                got = self.move(nodes, layer, here, value[y])
                if want[0] == here:
                    self.assertIsNone(got, f"{x} -> {y}")
                else:
                    self.assertEqual(got, want, f"{x} -> {y}")
                    walked += 1
        return walked

    def test_a_layer_with_states_changes_as_the_body_does(self):
        states = {"idle": {"engine": "Idle", "clip": "a", "blendIn": 0.35}, "walk": {"engine": "Walk", "clip": "b", "blendIn": 0.3, "blendCurve": "SineOut"},
                  "slam": {"clip": "c", "blendIn": 0.12}, "kick": {"clip": "d", "blendIn": 0.12, "blendCurve": "CubicIn"}, "look": {"clip": "d", "blendIn": 0.12},
                  "jump": {"clip": "c", "blendIn": 0.1, "then": "air"}, "air": {"clip": "d", "blendIn": 0.9}, "fly": {"clip": "a", "blendIn": 0.5}}
        entries = {"walk": {"clip": "e"}, "slam": {"clip": "e"}, "fly": {"clip": "e"}}
        v, info, _ = self.layered(states, entries)
        self.assertGreater(self.walk_pairs(states, entries, v, info), 30)
        nodes = self.nodes_of(v)
        body, layer = ([m for m in self.node(v, "StateMachine") if m["debugName"] == n][0] for n in ("g", "l"))
        # the body's own changes, to compare with: the same time and curve for every state it has a way of its own to
        own = {w["conditionNode"]["value"]: (round(w["duration"], 4), w["blendCurve"]) for w in body["globalTransitions"][:body["numGlobalTransitions"]]}
        for name, st in states.items():
            if name in ("jump", "air"):
                continue
            mine = [(s, c) for ref, (s, c) in own.items() if self.matches(nodes, {"value": ref}, int(info["states"][name]["id"], 16))]
            self.assertEqual(mine, [(st.get("blendIn", 0.2), st.get("blendCurve", "Linear"))], name)
        self.assertEqual(nodes[layer["entryState"]["value"]]["debugName"], "rest")
        self.assertEqual(info["warnings"], [])

    def test_a_layer_with_states_starts_as_the_graph_does(self):
        v, *_ = self.layered({"idle": {"engine": "Idle", "clip": "a"}, "fly": {"clip": "b"}}, {"fly": {"clip": "c"}}, extra={"entry": "fly"})
        nodes = self.nodes_of(v)
        layer = [m for m in self.node(v, "StateMachine") if m["debugName"] == "l"][0]
        self.assertEqual(nodes[layer["entryState"]["value"]]["debugName"], "fly")

    def test_the_rest_of_a_replacing_layer_is_the_pose_below(self):
        # An empty override pose loses the layer's weight when a fade with it is broken off (measured in the game's code): the layer then jumps to
        # its full strength. A saved copy of the pose below plays the same in every whole fade and stays smooth.
        v, *_ = self.layered({"idle": {"engine": "Idle", "clip": "a"}, "fly": {"clip": "b"}}, {"fly": {"clip": "c"}})
        nodes = self.nodes_of(v)
        saved, used = self.node(v, "SaveCachedPose")[0], self.node(v, "UseCachedPose")[0]
        blend = self.node(v, "LayerBlend")[0]
        self.assertEqual(used["cachedPose"]["value"], saved["id"]["value"])
        self.assertEqual(blend["base"]["value"], saved["id"]["value"])
        body = [i for i, m in nodes.items() if m["type"] == "StateMachine" and m["debugName"] == "g"][0]
        self.assertEqual(saved["inputPose"]["value"], body)
        layer = nodes[blend["layer"]["value"]]
        self.assertEqual(layer["debugName"], "l")
        rest = [nodes[s["value"]] for s in layer["states"] if nodes[s["value"]]["debugName"] == "rest"][0]
        self.assertEqual(nodes[nodes[rest["poseResult"]["value"]]["input"]["value"]]["type"], "UseCachedPose")
        self.assertEqual(self.node(v, "EmptyOverridePose"), [])

    def test_an_adding_layer_with_states_rests_on_an_empty_pose(self):
        v, *_ = self.layered({"idle": {"engine": "Idle", "clip": "a"}, "fly": {"clip": "b"}}, {"fly": {"clip": "c"}}, mode="additive", reference="d")
        self.assertEqual(len(self.node(v, "EmptyAdditivePose")), 1)
        self.assertEqual(self.node(v, "SaveCachedPose") + self.node(v, "UseCachedPose") + self.node(v, "EmptyOverridePose"), [])
        clip = [c for c in self.node(v, "SampleAnimationClip") if c["animation"] == G.derive("m", "clip", "c")][0]
        self.assertEqual((clip["additiveType"], clip["additiveReferenceAnimation"]), ("Additive_LocalSpace", G.derive("m", "clip", "d")))
        self.assertEqual(self.node(v, "LayerBlend")[0]["blendOptions"]["blendMode"], "Additive")

    def test_a_layer_that_names_every_state_has_no_rest(self):
        v, *_ = self.layered({"idle": {"engine": "Idle", "clip": "a"}, "fly": {"clip": "b"}}, {"idle": {"clip": "c"}, "fly": {"clip": "d"}})
        layer = [m for m in self.node(v, "StateMachine") if m["debugName"] == "l"][0]
        nodes = self.nodes_of(v)
        self.assertEqual(sorted(nodes[s["value"]]["debugName"] for s in layer["states"]), ["fly", "idle"])
        self.assertEqual(self.node(v, "SaveCachedPose"), [])

    def test_a_layer_entry_takes_what_a_state_takes(self):
        states = {"idle": {"engine": "Idle", "clip": "a"}, "fly": {"clip": "b", "blendIn": 0.4}, "dive": {"clip": "b"}}
        blend = {"input": "turn", "circular": False, "smoothing": -1, "clips": {"-1": {"blend": {"input": "climb", "clips": {"0": "a", "1": "b"}}}, "1": "c"}}
        entries = {"fly": {"blend": blend, "loop": False, "speed": 1.5}, "dive": {"clip": "d", "loop": False, "sync": True}, "idle": {"clip": "e", "comment": "x"}}
        v, info, c = self.layered(states, entries)
        nodes = self.nodes_of(v)
        layer = [m for m in self.node(v, "StateMachine") if m["debugName"] == "l"][0]
        mine = {nodes[s["value"]]["debugName"]: nodes[s["value"]] for s in layer["states"]}
        source = {k: nodes[nodes[s["poseResult"]["value"]]["input"]["value"]] for k, s in mine.items()}
        self.assertEqual((source["fly"]["type"], source["fly"]["loop"], source["fly"]["interpolationSpeed"], source["fly"]["circularInputValue"]),
                         ("BlendSpace_1D", False, -1.0, False))
        self.assertEqual(nodes[source["fly"]["items"][0]["inputId"]["value"]]["type"], "BlendSpace_1D")
        self.assertEqual(source["fly"]["speedController"]["rawValueController"]["speedMultiplier"], 1.5)
        self.assertEqual((source["dive"]["type"], source["dive"]["loop"], mine["dive"]["syncStartTime"], mine["idle"]["syncStartTime"]),
                         ("SampleAnimationClip", False, True, False))
        self.assertEqual(round(mine["fly"]["retriggerBlendDuration"], 4), 0.4)
        want = [c.float_input(n, "x") for n in ("turn", "climb")]
        self.assertEqual(sorted(int(x, 16) for x in info["floatInputs"]), sorted(want))  # the sidecar lists what the layer reads
        self.assertEqual(sorted(p["value"] for p in v["floatParameters"]["parameterIds"]), sorted(want))

    def test_a_layer_may_take_its_own_time_into_a_state(self):
        states = {"idle": {"engine": "Idle", "clip": "a", "blendIn": 0.2}, "brake": {"clip": "b", "blendIn": 0.4}}
        v, info, _ = self.layered(states, {"brake": {"clip": "c", "blendIn": 1.2, "blendCurve": "SmoothStep"}})
        nodes = self.nodes_of(v)
        layer = [m for m in self.node(v, "StateMachine") if m["debugName"] == "l"][0]
        mine = {nodes[s["value"]]["debugName"]: s["value"] for s in layer["states"]}
        value = {k: int(info["states"][k]["id"], 16) for k in states}
        # into the state: the entry's time and curve; the body keeps its own, and a restart of the same state goes as the body's does
        self.assertEqual(self.move(nodes, layer, mine["rest"], value["brake"]), (mine["brake"], 1.2, "SmoothStep"))
        self.assertEqual(self.move(nodes, layer, mine["brake"], value["idle"]), (mine["rest"], 0.2, "Linear"))
        self.assertEqual(round(nodes[mine["brake"]]["retriggerBlendDuration"], 4), 0.4)
        body = [m for m in self.node(v, "StateMachine") if m["debugName"] != "l"][0]
        self.assertEqual([round(t["duration"], 4) for t in body["globalTransitions"][:body["numGlobalTransitions"]]], [0.2, 0.4])

    def test_a_layer_counts_its_own_weight_and_joints(self):
        v, _, c = self.layered({"idle": {"engine": "Idle", "clip": "a"}}, {"idle": {"clip": "b"}}, weight=0.5, bones=["arm_r"])
        lb = self.node(v, "LayerBlend")[0]
        self.assertEqual((lb["blendOptions"]["layerWeight"], lb["blendOptions"]["boneMask"]), (0.5, c.masks[0][1]))

    def test_more_changes_than_a_machine_holds(self):
        # A machine has 34 ways from anywhere. The rest of the changes are written state by state: nothing is moved or dropped.
        states = {"idle": {"engine": "Idle", "clip": "a", "blendIn": 0.3}}
        states.update({f"look{i}": {"clip": "b", "blendIn": round(0.05 + 0.01 * i, 4)} for i in range(30)})
        states.update({f"named{i}": {"clip": "c", "blendIn": 0.5 + 0.01 * (i % 3)} for i in range(18)})
        entries = {f"named{i}": {"clip": "d"} for i in range(18)}
        v, info, _ = self.layered(states, entries)
        layer = [m for m in self.node(v, "StateMachine") if m["debugName"] == "l"][0]
        self.assertEqual(layer["numGlobalTransitions"], 34)
        # 30 times of rest (idle's 0.3 s is also a look's): 16 of them are ways from anywhere, 14 are written from each of the 18 states
        self.assertEqual(len(layer["transitions"]), (18 + 30 - 34) * 18)
        self.walk_pairs(states, entries, v, info)
        self.assertEqual([w for w in info["warnings"] if w.startswith("layer")], [])

    def test_more_named_states_than_a_machine_holds(self):
        states = {"idle": {"engine": "Idle", "clip": "a"}}
        states.update({f"look{i}": {"clip": "b", "blendIn": 0.1 + 0.01 * (i % 5)} for i in range(40)})
        entries = {f"look{i}": {"clip": "d"} for i in range(40)}
        v, info, _ = self.layered(states, entries)
        self.walk_pairs(states, entries, v, info)

    def test_a_chain_is_heard_by_the_name_that_was_set(self):
        states = {"idle": {"engine": "Idle", "clip": "a"}, "jump": {"clip": "c", "then": "air"}, "air": {"clip": "d"}}
        _, info, _ = self.layered(states, {"jump": {"clip": "e"}})
        said = [w for w in info["warnings"] if w.startswith("layer l")]
        self.assertEqual(len(said), 1, info["warnings"])
        self.assertIn("air", said[0])
        self.assertIn("jump", said[0])
        for same in ({}, {"jump": {"clip": "e"}, "air": {"clip": "e"}}):
            entries = dict(same, idle={"clip": "e"})
            self.assertEqual([w for w in self.layered(states, entries)[1]["warnings"] if w.startswith("layer")], [], same)

    def test_the_poses_of_a_layer_with_states_are_counted(self):
        states = {"idle": {"engine": "Idle", "clip": "a"}, "fly": {"clip": "b"}}
        blend = {"input": "turn", "clips": {"0": {"blend": {"input": "climb", "clips": {"0": "a", "1": "b"}}}, "1": "c"}}
        v, *_ = self.layered(states, {"fly": {"blend": blend}})
        # the body (a machine over clips: 2), and over it the layer (the machine, one more for the blend's second, one for the first: 4)
        self.assertEqual(PS.most(v), 1 + 4)
        self.assertEqual(PS.most(self.layered(states, {"fly": {"clip": "c"}})[0]), 3)

    def test_what_a_layer_with_states_refuses(self):
        states = {"idle": {"engine": "Idle", "clip": "a"}, "fly": {"clip": "b"}}
        ok = {"fly": {"clip": "c"}}
        for entries, extra, words in [
                ({"flew": {"clip": "c"}}, {}, ["no state 'flew'", "idle, fly"]), ({}, {}, ["states"]), ([], {}, ["states"]),
                ({"fly": "c"}, {}, ["fly"]), ({"fly": {}}, {}, ["fly", "needs clip or blend"]), ({"fly": {"clip": "c", "blend": {}}}, {}, ["not both"]),
                ({"fly": {"clip": "zz"}}, {}, ["no clip"]), ({"fly": {"clip": "c", "blendCurve": "Bounce"}}, {}, ["blendCurve", "Bounce"]),
                ({"fly": {"clip": "c", "then": "idle"}}, {}, ["then", "graph's own"]), ({"fly": {"clip": "c", "nope": 1}}, {}, ["nope"]),
                (ok, {"clip": "c"}, ["states", "clip"]), (ok, {"blend": {"input": "t", "clips": {"0": "a", "1": "b"}}}, ["states", "blend"]),
                (ok, {"overlay": "hit"}, ["states", "overlay"]), (ok, {"loop": True}, ["loop", "entry"]), (ok, {"speed": 2}, ["speed", "entry"]),
                (ok, {"fadeIn": 0.1}, ["fadeIn"]), (ok, {"mode": "additive"}, ["reference"])]:
            with self.subTest(words=words):
                with self.assertRaises(G.GraphError) as e:
                    self.layered(states, entries, **extra)
                for word in words:
                    self.assertIn(word, str(e.exception))


class Unchanged(Base):
    """A recipe without new keys cooks to the bytes the animcook of 0.2.0-dev.33.27 wrote (shapes.py). A change here changes what a mod
    author gets from cooking the same files again."""
    GOLDEN = {
        "horse": "8f525bf0d0a40afec6bbc081f4c42bbcd1c67331dd62a8ddde0c4974a24b9d32",
        "edge": "6134281c410ebc763bf9c69ea31b6605e2b5c3895158b573eb8f50b8c8247310",
        "grouped_alike": "8dd7b7cee216f91ce77839f29b834eb8d4a9ba9f96c85bb920a40aeb26e8a0c0",
        "grouped_by_fade": "542c06f7c49108ecc1e0f45550903f609cdd3fd70f2c2ff461370dd5ab52c427",
        "layered": "1892b1b0abad06d41c38eed630f370b22b99c8f7e1fe23fe150e7d3147382c7e",
    }

    def test_shapes_keep_their_bytes(self):
        self.assertEqual(set(self.GOLDEN), set(shapes.SHAPES))
        for name, want in self.GOLDEN.items():
            with self.subTest(name):
                raw, value, info = shapes.cook(G, K, R.Encoder, TYPES, self.glb, name)
                G.check_fields(TYPES, value)
                self.assertEqual(info["nested"], name.startswith("grouped"))
                self.assertEqual(shapes.digest(raw), want)

    def test_the_edge_is_one_full_machine(self):
        value = shapes.cook(G, K, R.Encoder, TYPES, self.glb, "edge")[1]
        base = [n["value"] for n in value["nodeDefinitions"] if n["value"]["type"] == "StateMachine" and n["value"]["debugName"] == "g"]
        self.assertEqual([m["numGlobalTransitions"] for m in base], [34])

def naming(folder, root):
    """The files under `folder` whose bytes hold `root`, a folder of this computer, in either of its spellings."""
    needles = {str(root), str(Path(root).resolve())}
    needles |= {json.dumps(n)[1:-1] for n in needles}
    return sorted(f.relative_to(folder).as_posix() for f in Path(folder).rglob("*") if f.is_file() and any(n.encode() in f.read_bytes() for n in needles))


class RecipeRun(Base):
    RECIPE = {"format": 1, "tool": "animcook", "mod": "m", "steps": [
        {"op": "skeleton", "name": "g", "gltf": "golem.glb"},
        {"op": "clips", "skeleton": "g", "gltf": "golem.glb", "clips": {"idle": {"animation": "Idle", "loop": True}, "slam": {"animation": "Slam", "events": [{"at": 0.2, "noise": 5}]},
                                                                       "step": {"animation": "Step", "rootMotion": True}}},
        {"op": "graph", "name": "g", "skeleton": "g", "slots": {"HandR": "hand_r"},
         "states": {"idle": {"engine": "Idle", "clip": "idle"}, "slam": {"clip": "slam"}, "step": {"clip": "step"}}}]}

    def setUp(self):
        self.mod = Path(tempfile.mkdtemp(dir=self.dir)) / "assets"  # a recipe is in its mod's assets folder: the cook writes to assets/cooked only
        self.mod.mkdir()
        (self.mod / "golem.glb").write_bytes(self.glb.read_bytes())
        self.r = self.mod / "cook.json"
        self.r.write_text(json.dumps(self.RECIPE))

    def test_a_recipe_named_by_a_relative_path_cooks_the_same_bytes(self):
        """`animcook.py recipe assets/cook.json` in the mod's folder (docs/kiln/modding/animations.md) writes what the full path writes."""
        mod = self.mod.parent.resolve()  # as the system spells it, so a path made from the current folder is the same text
        self.addCleanup(os.chdir, os.getcwd())

        def cook(folder, recipe):
            shutil.rmtree(mod / "assets/cooked", ignore_errors=True)
            (mod / "assets/assets.json").unlink(missing_ok=True)
            os.chdir(folder)
            try:
                self.assertTrue(R.Run(recipe, TYPES).run(update_manifest=True)["ok"])
                self.assertFalse(R.needs_cook(recipe))
            finally:
                os.chdir(self.dir)  # Windows deletes no folder a process stands in
            return {f.relative_to(mod).as_posix(): f.read_bytes() for f in mod.rglob("*") if f.is_file()}

        files = cook(self.dir, mod / "assets/cook.json")
        self.assertIn("assets/cooked/cook-report.json", files)
        for folder, recipe in ((mod, "assets/cook.json"), (mod / "assets", "cook.json")):
            with self.subTest(recipe=recipe):
                again = cook(folder, recipe)
                self.assertEqual(sorted(again), sorted(files))
                self.assertEqual([f for f in files if again[f] != files[f]], [])

    def test_out_is_the_mods_cooked_folder(self):
        """A cook writes into the mod's assets/cooked folder only: another "out" is refused with what to change, and nothing is written."""
        for out in ("built", "../cooked", ".", "cooked/../src"):
            self.r.write_text(json.dumps(dict(self.RECIPE, out=out)))
            before = sorted(str(f) for f in self.mod.parent.rglob("*"))
            R.load(self.r)  # the reader takes the recipe's shape; the cook refuses where it would write
            with self.assertRaises(R.RecipeError, msg=out) as e:
                R.Run(self.r, TYPES)
            self.assertIn("outside the mod's assets/cooked folder", str(e.exception))
            self.assertIn('"out": "cooked"', str(e.exception))
            with self.assertRaises(R.RecipeError):
                R.needs_cook(self.r)
            self.assertEqual(sorted(str(f) for f in self.mod.parent.rglob("*")), before)
        # a step's name that would lead out of the folder: refused before anything is written
        rec = json.loads(json.dumps(self.RECIPE))
        rec["steps"][0]["name"] = "../../escaped"
        rec["steps"][1]["skeleton"] = rec["steps"][2]["skeleton"] = "../../escaped"
        self.r.write_text(json.dumps(rec))
        before = sorted(str(f) for f in self.mod.parent.rglob("*"))
        with self.assertRaises(R.RecipeError) as e:
            R.Run(self.r, TYPES).run(update_manifest=True)
        self.assertIn("outside the mod's assets/cooked folder", str(e.exception))
        self.assertEqual(sorted(str(f) for f in self.mod.parent.rglob("*")), before)
        self.r.write_text(json.dumps(dict(self.RECIPE, out="cooked/anim")))
        self.assertTrue(R.Run(self.r, TYPES).run(update_manifest=True)["ok"])
        self.assertTrue((self.mod / "cooked/anim/cook-report.json").exists())
        self.assertEqual(sorted(f.name for f in self.mod.iterdir()), ["assets.json", "cook.json", "cooked", "golem.glb"])
        # the report is a file of the cook like its outputs: a link in its place is refused before anything is written, and the file it
        # points to is left alone
        victim = self.mod.parent / "victim.json"
        victim.write_text("theirs")
        report = self.mod / "cooked/anim/cook-report.json"
        report.unlink()
        report.symlink_to(victim)
        before = sorted(str(f) for f in self.mod.parent.rglob("*"))
        with self.assertRaises(R.RecipeError) as e:
            R.Run(self.r, TYPES).run(update_manifest=True)
        self.assertIn("is a link", str(e.exception))
        self.assertEqual((victim.read_text(), sorted(str(f) for f in self.mod.parent.rglob("*"))), ("theirs", before))

    def test_nothing_it_writes_names_a_folder_of_this_computer(self):
        """A mod that ships its cooked files ships the report and the sidecars with them."""
        R.Run(self.r, TYPES).run(update_manifest=True)
        mod = self.mod.parent
        self.assertEqual(naming(mod, mod), [])
        self.assertEqual(naming(mod, ROOT), [])
        self.assertEqual(json.loads((self.mod / "cooked/cook-report.json").read_text())["recipe"], "assets/cook.json")

    def test_run_and_check(self):
        self.assertTrue(R.needs_cook(self.r))
        rep = R.Run(self.r, TYPES).run(update_manifest=True)
        self.assertTrue(rep["ok"], rep)
        self.assertFalse(R.needs_cook(self.r))
        man = json.loads((self.mod / "assets.json").read_text())
        kinds = sorted(e["type"].split("::")[-1] for e in man["entries"])
        self.assertEqual(kinds, sorted(["ModelHierarchyResource"] + ["JointAnimation"] * 3 + ["RootMotionAnimation", "LveAnimation", "SequenceResource", "AnimationSequenceContainer", "AnimationGraphResource2_0"]))
        for e in man["entries"]:
            self.assertTrue((self.mod / e["file"]).exists())
        # sibling resources sit under the clip's own GUID
        clip_guid = next(e["guid"] for e in man["entries"] if e["file"] == "cooked/clip_step.bin")
        self.assertEqual(sum(1 for e in man["entries"] if e["guid"] == clip_guid), 3)
        # the sidecars
        sk = K.load_sidecar(self.mod / "cooked/g.skeleton.json")
        self.assertEqual(sk.guid, G.derive("m", "skeleton", "g"))
        side = json.loads((self.mod / "cooked/g.graph.json").read_text())
        self.assertEqual(side["states"]["slam"]["guid"], G.derive("m", "state", "slam"))
        clips = json.loads((self.mod / "cooked/clips.json").read_text())
        self.assertEqual(clips["clips"]["slam"]["guid"], G.derive("m", "clip", "slam"))
        # an entry of the author's own for one of these resources stays after the cook's (the later one wins), one that differs is
        # replaced where it stands, and one that is missing goes before the author's
        own = dict(next(e for e in man["entries"] if e["file"] == "cooked/clip_step.bin"), file="own/step.bin")
        at = man["entries"].index(dict(own, file="cooked/clip_step.bin"))
        want = man["entries"][:at + 1] + [own] + man["entries"][at + 1:]
        for given in ([dict(e, mode="override") if e["file"] == "cooked/clip_step.bin" else e for e in want],
                      [e for e in want if e["file"] != "cooked/clip_step.bin"]):
            (self.mod / "assets.json").write_text(json.dumps({"format": 1, "entries": given}))
            self.assertTrue(R.Run(self.r, TYPES).run(update_manifest=True)["ok"])
            self.assertEqual(json.loads((self.mod / "assets.json").read_text())["entries"], want)
        # a changed source means a cook
        with open(self.mod / "golem.glb", "ab") as f:
            f.write(b"\0" * 4)
        self.assertTrue(R.needs_cook(self.r))

    def test_external_gltf_bin_and_corrupt_report_invalidate_needs_cook(self):
        """An external .bin buffer read by a .gltf is tracked in cook-report sources (including same-size same-mtime edits)."""
        glb = (self.mod / "golem.glb").read_bytes()
        jlen = int.from_bytes(glb[12:16], "little")
        doc = json.loads(glb[20:20 + jlen])
        doc["buffers"][0]["uri"] = "golem_ext.bin"
        bin_path = self.mod / "golem_ext.bin"
        raw_bin = glb[28 + jlen:]
        bin_path.write_bytes(raw_bin)
        (self.mod / "golem_ext.gltf").write_text(json.dumps(doc))
        rec = json.loads(json.dumps(self.RECIPE))
        rec["steps"][0]["gltf"] = "golem_ext.gltf"
        rec["steps"][1]["gltf"] = "golem_ext.gltf"
        self.r.write_text(json.dumps(rec))

        rep = R.Run(self.r, TYPES).run(update_manifest=True)
        self.assertTrue(rep["ok"], rep)
        self.assertIn("golem_ext.bin", rep["sources"])
        self.assertFalse(R.needs_cook(self.r))

        # Same-size, same-mtime edit of the external .bin buffer must trigger cook.
        st = bin_path.stat()
        mutated = bytearray(raw_bin)
        mutated[-1] ^= 0x01
        bin_path.write_bytes(bytes(mutated))
        os.utime(bin_path, ns=(st.st_atime_ns, st.st_mtime_ns))
        self.assertTrue(R.needs_cook(self.r))

        # Corrupt report must return True cleanly instead of crashing.
        (self.mod / "cooked/cook-report.json").write_text("{ corrupt")
        self.assertTrue(R.needs_cook(self.r))

    def test_clip_compression_error_warns_and_keeps_ok(self):
        rec = json.loads(json.dumps(self.RECIPE))
        rec["steps"][1]["tolerance"] = {"rotation": 1.0}
        self.r.write_text(json.dumps(rec))
        rep = R.Run(self.r, TYPES).run(update_manifest=True)
        self.assertTrue(rep["ok"], rep)
        clips_rep = next(s for s in rep["steps"] if s["op"] == "clips")
        self.assertTrue(clips_rep["ok"])
        warned = [c for c in clips_rep["clips"] if any("compression error above known-to-work bounds" in w for w in c.get("warnings", []))]
        self.assertTrue(warned, clips_rep)

    def test_a_clip_whose_error_is_not_a_number_is_refused(self):
        real = R.C.make_clip

        def broken(*a, **k):
            raw, info, rm, lv = real(*a, **k)
            info["errors"]["position"] = float("nan")
            return raw, info, rm, lv
        with mock.patch.dict(os.environ, KILN_COOK_JOBS="1"), mock.patch.object(R.C, "make_clip", broken), self.assertRaises(R.RecipeError) as e:
            R.Run(self.r, TYPES).run(update_manifest=True)
        self.assertIn("a number that is not finite", str(e.exception))

    def test_clips_must_fit_the_skeleton(self):
        doc, blob = make_golem.build()
        doc["nodes"][2 + 4]["translation"] = [5.0, 0.0, 0.0]  # arm_r moved
        p = self.mod / "other.gltf"
        import base64
        doc["buffers"][0]["uri"] = "data:application/octet-stream;base64," + base64.b64encode(blob).decode()
        p.write_text(json.dumps(doc))
        rec = json.loads(json.dumps(self.RECIPE))
        rec["steps"][1]["gltf"] = "other.gltf"
        self.r.write_text(json.dumps(rec))
        with self.assertRaises(R.RecipeError) as e:
            R.Run(self.r, TYPES).run()
        self.assertIn("does not fit", str(e.exception))

    def test_loader_refuses(self):
        bad = [dict(self.RECIPE, format=2), {"format": 1, "tool": "animcook", "steps": [{"op": "nope"}]},
               {"format": 1, "tool": "animcook", "steps": [{"op": "skeleton", "name": "g"}]},
               {"format": 1, "tool": "animcook", "steps": [{"op": "skeleton", "name": "g", "gltf": "x", "typo": 1}]},
               {"format": 1, "tool": "animcook", "steps": [{"op": "clips", "skeleton": "g", "gltf": "x", "clips": {"a": {"typo": 1}}}]}]
        for doc in bad:
            self.r.write_text(json.dumps(doc))
            with self.assertRaises(R.RecipeError):
                R.load(self.r)

    def test_cli(self):
        cli = [sys.executable, str(ROOT / "animcook.py"), "--no-game"]
        out = subprocess.run(cli + ["recipe", str(self.r), "--check"], capture_output=True, text=True)
        self.assertEqual(out.returncode, 1)
        out = subprocess.run(cli + ["recipe", str(self.r), "--update-manifest"], capture_output=True, text=True)
        self.assertEqual(out.returncode, 0, out.stderr + out.stdout)
        self.assertIn("graph g", out.stdout)
        out = subprocess.run(cli + ["recipe", str(self.r), "--check"], capture_output=True, text=True)
        self.assertEqual(out.returncode, 0)
        out = subprocess.run(cli + ["clip", str(self.mod / "cooked/clip_idle.bin")], capture_output=True, text=True)
        self.assertIn("rebuilds byte-identical: True", out.stdout)
        out = subprocess.run(cli + ["info", str(self.mod / "golem.glb")], capture_output=True, text=True)
        self.assertIn("9 joints", out.stdout)


if __name__ == "__main__":
    unittest.main()
