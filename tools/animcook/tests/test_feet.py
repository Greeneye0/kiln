# SPDX-License-Identifier: MIT
"""A graph's "feet": the game's own foot solver on a creature's graph (anicook/feet.py; docs/kiln/modding/animations.md). A small four-legged rig
stands in for a horse: every joint on the root (places in the body) with each leg's bones along the joints' own x axes, or hung on each other
already. No game files; `python3 -m unittest discover -s tools/animcook/tests -v`."""
import base64
import copy
import json
import math
import struct
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent
sys.path[:0] = [str(ROOT), str(ROOT / "samples"), str(ROOT.parent / "kfc"), str(ROOT.parent / "modelcook")]

from anicook import blocks as B, graphgen as G, posestack as PS, recipe as R  # noqa: E402
from anicook.gltfdoc import qinv, qmul, qrot, to_game  # noqa: E402
from kfc.animgraph import STATE_INPUT, fnv_guid  # noqa: E402
from kfc.blob import Decoder  # noqa: E402
from kfc.refl import TypeDb  # noqa: E402
from kfc.util import fnv1a32  # noqa: E402

TYPES = TypeDb.load(ROOT / "types" / "anim-types.json")
GRAPH = "keen::anim_graph::runtime_graph::AnimationGraphResource2_0"
SKELETON = "keen::ModelHierarchyResource"
SETTINGS = "keen::anim_graph::tool_graph::FeetIKSettings"
MOD = "horse-mod"

PREFIXES = ("fl", "fr", "hl", "hr")
LEGS = [[f"{p}_{k}" for k in "abcd"] for p in PREFIXES]
ALONG = {j: of for p in PREFIXES for j, of in ((f"{p}_a_001", f"{p}_a"), (f"{p}_hoof", f"{p}_d"))}
CLIPS = {"Idle": True, "Walk": True, "Jump": False, "Land": False}

S = math.sin(math.radians(45))
DOWN = (0.0, 0.0, -S, S)  # a quarter turn about z: the joint's x axis points down, along the leg (game space)
FLAT = (0.0, 0.0, 0.0, 1.0)


def joints(scale_of=None):
    """[(name, the joint it hangs on once the legs are made, place in the body, turn in the body)], `root` first, in game space."""
    out = [("root", None, (0.0, 0.0, 0.0), FLAT), ("body", "root", (0.0, 1.3, 0.0), FLAT)]
    for p, x, z in (("fl", 0.2, 0.5), ("fr", -0.2, 0.5), ("hl", 0.2, -0.5), ("hr", -0.2, -0.5)):
        out += [(f"{p}_a", "root", (x, 1.2, z), DOWN), (f"{p}_b", f"{p}_a", (x, 0.8, z), DOWN), (f"{p}_c", f"{p}_b", (x, 0.4, z), DOWN),
                (f"{p}_d", f"{p}_c", (x, 0.1, z), DOWN), (f"{p}_hoof", f"{p}_d", (x, 0.0, z), FLAT), (f"{p}_a_001", f"{p}_a", (x, 1.0, z), FLAT)]
    return out


def write_rig(path, hung=False, table=None, clips=CLIPS, names=None):
    """A .gltf of the rig. hung: the joints hang on each other as the table says; else every one on root, at its place in the body."""
    table = table or joints()
    place = {n: (t, q) for n, _, t, q in table}
    parent = {n: (p if hung else (None if p is None else "root")) for n, p, _, _ in table}
    nodes = []
    for n, _, t, q in table:
        up = parent[n]
        if up is not None:
            back = qinv(place[up][1])
            t, q = qrot(back, tuple(a - b for a, b in zip(t, place[up][0]))), qmul(back, q)
        t, q, _ = to_game(t, q, (1, 1, 1))  # the mirror is its own undoing
        node = {"name": n, "translation": list(t), "rotation": list(q)}
        kids = [i for i, (k, *_) in enumerate(table) if parent[k] == n]
        if kids:
            node["children"] = kids
        nodes.append(node)
    blob, views, accessors = bytearray(), [], []

    def add(values, typ, count, **extra):
        views.append({"buffer": 0, "byteOffset": len(blob), "byteLength": len(values) * 4})
        blob.extend(struct.pack(f"<{len(values)}f", *values))
        accessors.append(dict({"bufferView": len(views) - 1, "componentType": 5126, "count": count, "type": typ}, **extra))
        return len(accessors) - 1

    body = next(i for i, n in enumerate(nodes) if n["name"] == "body")
    anims = []
    for k, name in enumerate(clips):
        at = add([0.0, 0.5, 1.0], "SCALAR", 3, min=[0.0], max=[1.0])
        move = add([c for h in (1.3, 1.3 + 0.01 * (k + 1), 1.3) for c in (0.0, h, 0.0)], "VEC3", 3)
        anims.append({"name": name, "samplers": [{"input": at, "output": move, "interpolation": "LINEAR"}],
                      "channels": [{"sampler": 0, "target": {"node": body, "path": "translation"}}]})
    doc = {"asset": {"version": "2.0"}, "scene": 0, "scenes": [{"nodes": [0]}], "nodes": nodes, "skins": [{"joints": list(range(len(nodes)))}],
           "animations": anims, "bufferViews": views, "accessors": accessors,
           "buffers": [{"byteLength": len(blob), "uri": "data:application/octet-stream;base64," + base64.b64encode(bytes(blob)).decode()}]}
    path.write_text(json.dumps(doc))


def graph_step(feet, **more):
    step = {"op": "graph", "name": "horse-moves", "skeleton": "horse",
            "states": {"Idle": {"engine": "Idle", "clip": "horse.idle"}, "Walk": {"engine": "Walk", "clip": "horse.walk"},
                       "Fall": {"engine": "Fall", "clip": "horse.idle"}, "jump": {"clip": "horse.jump.once", "then": "jump_air"},
                       "jump_air": {"clip": "horse.idle"}, "land": {"clip": "horse.land.once"}}}
    if feet is not None:
        step["feet"] = feet
    return dict(step, **more)


FEET = {"legs": LEGS, "along": ALONG, "off": ["jump", "jump_air"]}


class Base(unittest.TestCase):
    def cook(self, *graphs, hung=False, table=None, skeleton=None, before=None):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        root = Path(tmp.name)
        (root / "assets").mkdir()
        (root / "models").mkdir()
        (root / "kiln.mod.json").write_text(json.dumps({"id": MOD}))
        write_rig(root / "models" / "horse.gltf", hung=hung, table=table)
        if before:
            before(root)
        clips = {"horse.idle": {"animation": "Idle", "loop": True}, "horse.walk": {"animation": "Walk", "loop": True},
                 "horse.jump.once": {"animation": "Jump", "loop": False}, "horse.land.once": {"animation": "Land", "loop": False}}
        steps = [dict({"op": "skeleton", "name": "horse", "gltf": "../models/horse.gltf"}, **(skeleton or {})),
                 {"op": "clips", "skeleton": "horse", "gltf": "../models/horse.gltf", "clips": clips}, *graphs]
        (root / "assets" / "cook.json").write_text(json.dumps({"format": 1, "tool": "animcook", "steps": steps}))
        report = R.Run(root / "assets" / "cook.json", TYPES).run(update_manifest=True)
        self.assertTrue(report["ok"], report)
        return root / "assets" / "cooked", report

    def refused(self, *graphs, **kw):
        with self.assertRaises(R.RecipeError) as caught:
            self.cook(*graphs, **kw)
        return str(caught.exception)

    def decode(self, type_name, file):
        return Decoder(TYPES, max_array=1 << 26).decode(TYPES.get(type_name), file.read_bytes())

    def graph(self, out, name="horse-moves"):
        value = self.decode(GRAPH, out / f"graph_{name}.bin")
        return value, {n["value"]["id"]["value"]: n["value"] for n in value["nodeDefinitions"]}

    def sidecar(self, out, name="horse.skeleton.json"):
        return json.loads((out / name).read_text())

    def names(self, out):
        return [j["name"] for j in self.sidecar(out)["joints"]]


class Legs(Base):
    def test_joints_on_the_root_are_made_into_legs_after_all_mixing(self):
        plain, _ = self.cook(graph_step(None))
        out, _ = self.cook(graph_step(FEET))
        names = self.names(out)
        hangs = {j["name"]: (None if j["parent"] is None else names[j["parent"]]) for j in self.sidecar(out)["joints"]}
        for p in PREFIXES:
            self.assertEqual([hangs[f"{p}_{k}"] for k in "abcd"], ["root", f"{p}_a", f"{p}_b", f"{p}_c"])
            self.assertEqual((hangs[f"{p}_hoof"], hangs[f"{p}_a_001"]), (f"{p}_d", f"{p}_a"))
        self.assertEqual(hangs["body"], "root")
        # the skeleton: who hangs on whom and how they stand to each other; the pose the graph mixes in and the bind matrices stay places in the body
        sk, was = self.decode(SKELETON, out / "horse.skeleton.bin"), self.decode(SKELETON, plain / "horse.skeleton.bin")
        self.assertEqual(sk["jointParentIndices"], [0xFFFF if j["parent"] is None else j["parent"] for j in self.sidecar(out)["joints"]])
        self.assertEqual(sk["defaultPose"], was["defaultPose"])
        self.assertEqual(sk["skinToJointMatrices"], was["skinToJointMatrices"])
        b = sk["defaultPoseJoints"][names.index("fl_b")]["position"]
        self.assertAlmostEqual(b["x"], 0.4, places=5)
        self.assertAlmostEqual(b["y"], 0.0, places=5)
        self.assertAlmostEqual(b["z"], 0.0, places=5)
        self.assertNotEqual(sk["defaultPoseJoints"], was["defaultPoseJoints"])
        # clips are places in the body, as before
        for f in ("clip_horse.idle.bin", "clip_horse.walk.bin"):
            self.assertEqual((out / f).read_bytes(), (plain / f).read_bytes())
        value, nodes = self.graph(out)
        last = nodes[value["rootNode"]["value"]]
        self.assertEqual(last["type"], "PoseResult")
        self.assertEqual(nodes[last["input"]["value"]]["type"], "CharacterToLocalPose", "the last thing the pose goes through")
        order = [n["value"]["id"]["value"] for n in value["nodeDefinitions"]]
        self.assertLess(order.index(last["input"]["value"]), order.index(value["rootNode"]["value"]), "an input is written before its user")

    def test_the_solver_and_its_chains(self):
        out, _ = self.cook(graph_step(FEET))
        names = self.names(out)
        value, nodes = self.graph(out)
        solver = fnv1a32(f"{MOD}.horse-moves.feet".encode())
        chains = [fnv1a32(f"{MOD}.horse-moves.feet.{p}_d".encode()) for p in PREFIXES]
        self.assertEqual(value["genericFeetIkNodeId"]["value"], solver)
        self.assertEqual(value["numGenericFeetIKCount"], 4)
        self.assertEqual(value["ikChains"], [{"hash": {"value": c}, "start": names.index(f"{p}_a"), "effector": names.index(f"{p}_d")}
                                             for c, p in zip(chains, PREFIXES)])
        post = nodes[value["postProcessRootNode"]["value"]]
        self.assertEqual(post["type"], "PoseResult")
        node = nodes[post["input"]["value"]]
        self.assertEqual((node["type"], node["id"]["value"]), ("GenericFeetIKSolver", solver))
        self.assertEqual([e["footIKChainHash"]["value"] for e in node["footIKEntries"]], chains)
        self.assertEqual(nodes[node["inputPose"]["value"]]["type"], "PostProcessInput")
        rests = nodes[node["disableIK"]["value"]]
        self.assertEqual((rests["type"], rests["parameterHash"]["value"]), ("IdParameterEqualsConstantList", STATE_INPUT))
        side = json.loads((out / "horse-moves.graph.json").read_text())
        self.assertEqual(side["feet"], {"solver": f"0x{solver:08x}", "count": 4})
        self.assertEqual([v["value"] for v in rests["values"]],
                         [int(side["states"]["jump"]["id"], 16), int(side["states"]["jump_air"]["id"], 16)])

    def test_the_settings_are_kilns_for_four_legs_unless_said(self):
        out, _ = self.cook(graph_step(FEET))
        value, _ = self.graph(out)
        entries = json.loads((out.parent / "assets.json").read_text())["entries"]
        entry = next(e for e in entries if e["type"] == SETTINGS)
        self.assertEqual(entry["guid"], value["feetIKSettingsReference"])
        self.assertEqual(entry["file"], "cooked/feet_horse-moves.bin")
        got = self.decode(SETTINGS, out / "feet_horse-moves.bin")
        self.assertAlmostEqual(got["computeSettings"]["blendInTime"], 0.3, places=6)
        self.assertAlmostEqual(got["computeSettings"]["heightDifferenceSettings"]["maxFootHeightDifferenceAllowedStand"], 1.0)
        self.assertEqual(got["raycastSettings"]["updateRate"], 1)
        self.assertAlmostEqual(got["raycastSettings"]["startOffset"], 0.7, places=6)
        self.assertAlmostEqual(got["advancedFootPositionSettings"]["maxFootAnkleAngle"], 125.0)
        mine, _ = self.cook(graph_step(dict(FEET, settings={"raycastSettings": {"startOffset": 0.5},
                                                           "computeSettings": {"heightDifferenceSettings": {"maxFootHeightDifferenceAllowedCrouch": 0.5}}})))
        other = self.decode(SETTINGS, mine / "feet_horse-moves.bin")
        self.assertAlmostEqual(other["raycastSettings"]["startOffset"], 0.5)
        self.assertAlmostEqual(other["raycastSettings"]["distanceThreshold"], 0.01, places=6)
        self.assertAlmostEqual(other["computeSettings"]["heightDifferenceSettings"]["maxFootHeightDifferenceAllowedCrouch"], 0.5)
        self.assertAlmostEqual(other["computeSettings"]["heightDifferenceSettings"]["maxFootHeightDifferenceAllowedStand"], 1.0)

    def test_a_field_the_engine_has_not_is_refused_by_name(self):
        for settings, said in (({"computeSettings": {"blendinTime": 0.1}}, "feet.settings.computeSettings.blendinTime"),
                               ({"raycast": {}}, "feet.settings.raycast"),
                               ({"raycastSettings": {"updateRate": 1.5}}, "feet.settings.raycastSettings.updateRate"),
                               ({"raycastSettings": {"updateRate": 300}}, "feet.settings.raycastSettings.updateRate"),
                               ({"computeSettings": {"blendInTime": "soon"}}, "feet.settings.computeSettings.blendInTime"),
                               ({"computeSettings": {"blendInTime": 1e39}}, "feet.settings.computeSettings.blendInTime"),
                               ({"computeSettings": 4}, "feet.settings.computeSettings")):
            self.assertIn(said, self.refused(graph_step(dict(FEET, settings=settings))), settings)

    def test_a_state_off_that_is_not_there_is_named(self):
        said = self.refused(graph_step(dict(FEET, off=["jump", "leap"])))
        self.assertIn("leap", said)
        self.assertIn("feet.off", said)

    def test_off_takes_the_blocks_names_of_the_engines_states_and_may_be_left_out(self):
        out, _ = self.cook(graph_step(dict(FEET, off=["fall"])))
        value, nodes = self.graph(out)
        solver = nodes[value["genericFeetIkNodeId"]["value"]]
        side = json.loads((out / "horse-moves.graph.json").read_text())
        self.assertEqual([v["value"] for v in nodes[solver["disableIK"]["value"]]["values"]], [int(side["states"]["Fall"]["id"], 16)])
        bare, _ = self.cook(graph_step({"legs": LEGS, "along": ALONG}))
        value, nodes = self.graph(bare)
        self.assertEqual(nodes[value["genericFeetIkNodeId"]["value"]]["disableIK"]["value"], 0)

    def test_off_a_name_that_is_no_state_is_refused_also_when_it_is_the_word_none(self):
        self.assertIn("'none'", self.refused(graph_step(dict(FEET, off=["none"]))))

    def test_off_a_state_a_then_leads_into_says_that_the_first_one_keeps_it(self):
        _, report = self.cook(graph_step(dict(FEET, off=["jump_air"])))
        warnings = next(s for s in report["steps"] if s["op"] == "graph")["warnings"]
        self.assertTrue([w for w in warnings if "jump_air" in w and "jump" in w.replace("jump_air", "")], warnings)
        _, report = self.cook(graph_step(FEET))
        self.assertEqual([w for w in next(s for s in report["steps"] if s["op"] == "graph")["warnings"] if "feet" in w], [])

    def test_a_number_of_the_mods_sets_the_solvers_strength(self):
        out, report = self.cook(graph_step(dict(FEET, strength="hooves")))
        value, nodes = self.graph(out)
        top = nodes[nodes[value["postProcessRootNode"]["value"]]["input"]["value"]]
        self.assertEqual(top["type"], "BlendSpace_1D")
        number = fnv_guid(G.derive(MOD, "input", "hooves"))
        self.assertEqual(top["parameterHash"]["value"], number)
        self.assertIn({"value": number}, value["floatParameters"]["parameterIds"])
        below, above = [nodes[i["inputId"]["value"]] for i in top["items"]]
        self.assertEqual([i["parameterValue"] for i in top["items"]], [0.0, 1.0])
        self.assertEqual((below["type"], above["type"]), ("PostProcessInput", "GenericFeetIKSolver"))
        self.assertNotEqual(below["id"], nodes[above["inputPose"]["value"]]["id"])
        # it counts among the graph's own four, and the poses it stacks are counted
        side = json.loads((out / "horse-moves.graph.json").read_text())
        self.assertEqual(side["floatInputs"], [f"0x{number:08x}"])
        self.assertEqual(side["poses"]["most"], PS.most(value))
        # five float inputs (four on states + feet.strength) now cook with a warning (4 known to work beside locomotion)
        walk = {"engine": "Walk", "blend": {"input": "a", "clips": {"0": "horse.walk", "1": "horse.idle"}}}
        step = graph_step(dict(FEET, strength="hooves"))
        step["states"]["Walk"] = walk
        step["states"].update({f"n{k}": {"blend": {"input": k, "clips": {"0": "horse.walk", "1": "horse.idle"}}} for k in "bcd"})
        _, rep_over = self.cook(step)
        self.assertTrue(rep_over["ok"])
        self.assertTrue(any("5 float inputs of its own" in w and "leaving 4" in w for w in next(s for s in rep_over["steps"] if s["op"] == "graph")["warnings"]))

    def test_the_solver_counts_one_pose_and_the_finished_one_lies_there(self):
        out, _ = self.cook(graph_step(FEET))
        value, _ = self.graph(out)
        main = copy.deepcopy(value)
        main["postProcessRootNode"] = {"value": 0}
        self.assertEqual(PS.most(value), max(PS.most(main), 3), "the pose as it came out, the solver's input and one for the solver")
        self.assertTrue(PS.new_shapes(value))
        self.assertFalse(PS.new_shapes(main | {"genericFeetIkNodeId": {"value": 0}}))


class LeftBehind(Base):
    def said(self, feet, **kw):
        _, report = self.cook(graph_step(feet), **kw)
        return [w for w in next(s for s in report["steps"] if s["op"] == "graph")["warnings"] if "along" in w]

    def test_a_joint_that_stands_on_a_leg_and_is_not_named_is_said(self):
        said = self.said({"legs": LEGS, "along": {j: of for j, of in ALONG.items() if j not in ("fl_hoof", "hr_a_001")}})
        self.assertEqual(len(said), 1, said)
        for part in ("'fl_hoof'", "'fl_d'", "'hr_a_001'", "'hr_a'"):
            self.assertIn(part, said[0])
        self.assertNotIn("'fr_hoof'", said[0])

    def test_a_word_that_names_them_all_says_nothing_and_neither_does_a_rig_that_hangs(self):
        self.assertEqual(self.said(FEET), [])
        self.assertEqual(self.said({"legs": LEGS}, hung=True), [], "there the hoof hangs on the foot in the model")

    def test_a_joint_at_the_hip_or_away_from_the_legs_is_not_taken_for_one(self):
        table = joints() + [("hip_l", "root", (0.2, 1.22, -0.45), FLAT), ("tail", "root", (0.0, 0.9, -0.9), FLAT), ("belly", "root", (0.0, 0.8, 0.0), FLAT)]
        self.assertEqual(self.said(FEET, table=table), [])

    def test_a_second_joint_in_the_very_place_of_the_foot_is_there_on_purpose(self):
        # it keeps the place the clip gives the foot: how far the two are apart says how far the ground moved it
        at = {n: (p, q) for n, _, p, q in joints()}
        self.assertEqual(self.said(FEET, table=joints() + [("fl_sole", "root", *at["fl_hoof"]), ("hr_sole", "root", *at["hr_d"])]), [])
        (x, y, z), q = at["fl_hoof"]
        self.assertEqual(len(self.said(FEET, table=joints() + [("fl_tip", "root", (x, y, z + 0.02), q)])), 1)
        self.assertEqual(len(self.said(FEET, table=joints() + [("fl_twist", "root", *at["fl_b"])])), 1, "a twist joint often stands in the knee")


class SaidOnly(Base):
    """What cooks and will not do what it looks like: a warning, not an error."""

    def said(self, feet):
        _, report = self.cook(graph_step(feet))
        return [w for w in next(s for s in report["steps"] if s["op"] == "graph")["warnings"] if "feet" in w]

    def test_a_leg_without_a_knee(self):
        said = self.said(dict(FEET, legs=[LEGS[0], LEGS[1], LEGS[2], ["hr_a", "hr_b"]], along={**ALONG, "hr_c": "hr_b", "hr_d": "hr_c"}))
        self.assertEqual(len(said), 1, said)
        self.assertIn("feet.legs[3]", said[0])
        self.assertIn("'hr_b'", said[0])

    def test_a_share_of_the_way_that_throws_the_legs_about(self):
        for value, count in ((0.4, 0), (1.5, 0), (2, 1), (10.0, 1)):
            said = self.said(dict(FEET, settings={"computeSettings": {"blendPlaneVelocity": value}}))
            self.assertEqual(len(said), count, (value, said))
            self.assertTrue(all("blendPlaneVelocity" in w for w in said))


class HungAlready(Base):
    def test_a_rig_whose_legs_hang_on_each_other_keeps_its_skeleton_and_clips(self):
        plain, _ = self.cook(graph_step(None), hung=True)
        out, _ = self.cook(graph_step({"legs": LEGS}), hung=True)
        for f in ("horse.skeleton.bin", "horse.skeleton.json", "clip_horse.walk.bin"):
            self.assertEqual((out / f).read_bytes(), (plain / f).read_bytes(), f)
        value, nodes = self.graph(out)
        self.assertNotIn("CharacterToLocalPose", [n["type"] for n in nodes.values()])
        self.assertEqual(value["numGenericFeetIKCount"], 4)

    def test_a_graph_without_the_word_is_as_it_was(self):
        out, report = self.cook(graph_step(None))
        value, nodes = self.graph(out)
        self.assertEqual(value["postProcessRootNode"]["value"], 0)
        self.assertEqual(value["ikChains"], [])
        self.assertEqual(value["numGenericFeetIKCount"], 0)
        self.assertEqual(set(j["parent"] for j in self.sidecar(out)["joints"][1:]), {0})
        self.assertNotIn("feet", json.loads((out / "horse-moves.graph.json").read_text()))
        self.assertEqual(list(out.glob("feet_*")), [])


class WithALayerOfStates(Base):
    """A layer with states of its own over leg joints, in a graph with the solver: the layer is mixed in first, then the legs are made, then solved."""
    LAYER = {"name": "lame", "mode": "override", "bones": LEGS[0], 
             "states": {"Walk": {"clip": "horse.idle"}, "jump": {"clip": "horse.jump.once"}, "jump_air": {"clip": "horse.jump.once"}}}

    def order(self, value, nodes):
        """The kinds from the graph's root down to its first layer, and from the solver's root down to its input."""
        def down(i, *through):
            out, field = [], dict(PoseResult="input", CharacterToLocalPose="inputPoseCS", GenericFeetIKSolver="inputPose")
            while i in nodes:
                out.append(nodes[i]["type"])
                if out[-1] not in field:
                    break
                i = nodes[i][field[out[-1]]]["value"]
            return out
        return down(value["rootNode"]["value"]), down(value["postProcessRootNode"]["value"])

    def test_the_layer_is_mixed_before_the_legs_are_made_and_solved(self):
        for hung in (False, True):
            feet = FEET if not hung else {"legs": LEGS, "off": ["jump"]}
            plain, _ = self.cook(graph_step(None, layers=[self.LAYER]), hung=hung)
            out, report = self.cook(graph_step(feet, layers=[self.LAYER]), hung=hung)
            value, nodes = self.graph(out)
            before, after = self.order(value, nodes)
            self.assertEqual(before, ["PoseResult", "LayerBlend"] if hung else ["PoseResult", "CharacterToLocalPose", "LayerBlend"], hung)
            self.assertEqual(after, ["PoseResult", "GenericFeetIKSolver", "PostProcessInput"], hung)
            kinds = [n["type"] for n in nodes.values()]
            self.assertEqual((kinds.count("SaveCachedPose"), kinds.count("UseCachedPose")), (1, 1), "the layer rests on a copy of the pose below")
            # the legs' word changes nothing of the layer and the states: the same nodes as without it
            old = self.graph(plain)[1]
            mine = {k: n for k, n in nodes.items() if n["type"] not in ("PoseResult", "CharacterToLocalPose", "GenericFeetIKSolver", "PostProcessInput",
                                                                        "IdParameterEqualsConstantList")}
            for k, n in mine.items():
                self.assertEqual(n, old[k], hung)
            self.assertEqual([w for w in next(s for s in report["steps"] if s["op"] == "graph")["warnings"] if "feet" in w or "layer" in w], [], hung)

    def test_its_poses_are_counted(self):
        layered, _ = self.cook(graph_step(None, layers=[self.LAYER]))
        for feet, most in ((FEET, 3), (dict(FEET, strength="hooves"), 4)):
            out, _ = self.cook(graph_step(feet, layers=[self.LAYER]))
            value, _ = self.graph(out)
            side = json.loads((out / "horse-moves.graph.json").read_text())
            self.assertEqual(side["poses"]["most"], PS.most(value))
            # the solver works on the finished pose, when the layer's are off the stack: the larger of the two counts, not both together
            self.assertEqual((PS.most(self.graph(layered)[0]), PS.most(value)), (3, most))


class Refusals(Base):
    def test_a_bone_that_does_not_lie_along_x_warns_and_cooks(self):
        table = [(n, p, t, FLAT if n == "fr_b" else q) for n, p, t, q in joints()]
        out, rep = self.cook(graph_step(FEET), table=table)
        value, _ = self.graph(out)
        self.assertTrue(rep["ok"])
        self.assertEqual(value["numGenericFeetIKCount"], 4)
        said = " ".join(rep["steps"][-1]["warnings"])
        for part in ("fr_b", "fr_c", "x axis", "-x", "model", "Blender", "Edit Mode", "not connected", "Foot solvers", "animations.md"):
            self.assertIn(part, said)

    def test_what_the_legs_say_is_checked_by_name(self):
        cases = [
            ({"legs": []}, "feet.legs"),
            ({"legs": [["fl_a"]]}, "feet.legs[0]"),
            ({"legs": [["fl_a", "fl_b", "nose"]]}, "nose"),
            ({"legs": [["fl_a", "fl_b"], ["fl_b", "fl_c"]]}, "fl_b"),
            ({"legs": LEGS, "along": {"fl_b": "fl_a"}}, "fl_b"),
            ({"legs": LEGS, "along": {"body": "nose"}}, "nose"),
            ({"legs": LEGS, "along": {"fl_a_001": "body"}}, "body"),
            ({"legs": LEGS, "off": "jump"}, "feet.off"),
            ({"legs": LEGS, "toes": 4}, "feet.toes"),
            ({"along": ALONG}, "feet.legs"),
            ({"legs": LEGS, "strength": 1}, "feet.strength"),
        ]
        for feet, said in cases:
            self.assertIn(said, self.refused(graph_step(feet)), feet)

    def test_the_legs_together_have_no_more_joints_than_the_game_holds(self):
        # legs may share their top, so a small skeleton is enough: 85 legs of three and one of two are 257, and the game ends itself over 256
        legs = [["body", f"a{i}", f"b{i}"] for i in range(85)]
        said = self.refused(graph_step({"legs": legs + [["body", "c"]]}))
        for part in ("feet.legs", "257", "256"):
            self.assertIn(part, said)
        self.assertIn("the skeleton has no joint", self.refused(graph_step({"legs": legs})), "255 are none too many")
        # and it counts the legs in a byte
        self.assertIn("byte", self.refused(graph_step({"legs": [["body", f"a{i}"] for i in range(256)]})))

    def test_a_scale_in_a_leg_warns_and_cooks_where_the_legs_hang_in_the_model(self):
        # the solver does not know of scale: cooked as asked with a warning on an already-hung skeleton
        def scaled(joint):
            def write(root):
                path = root / "models" / "horse.gltf"
                doc = json.loads(path.read_text())
                next(n for n in doc["nodes"] if n["name"] == joint)["scale"] = [1.3, 1.3, 1.3]
                path.write_text(json.dumps(doc))
            return write
        for joint in ["root", *LEGS[0]]:
            out, rep = self.cook(graph_step({"legs": LEGS}), hung=True, before=scaled(joint))
            value, _ = self.graph(out)
            self.assertTrue(rep["ok"])
            self.assertEqual(value["numGenericFeetIKCount"], 4)
            said = " ".join(rep["steps"][-1]["warnings"])
            self.assertIn(joint, said)
            self.assertIn("scale", said)
        _, rep_hoof = self.cook(graph_step({"legs": LEGS}), hung=True, before=scaled("fl_hoof"))  # below the foot the solver changes nothing
        self.assertEqual([w for w in rep_hoof["steps"][-1]["warnings"] if "scale" in w], [])

    def test_a_skeleton_that_is_neither_way_is_refused(self):
        # one leg hung, the rest on the root
        table = joints()
        mixed = [(n, p, t, q) for n, p, t, q in table]

        def half(root):
            write_rig(root / "models" / "horse.gltf", table=mixed)
            doc = json.loads((root / "models" / "horse.gltf").read_text())
            by = {n["name"]: i for i, n in enumerate(doc["nodes"])}
            doc["nodes"][0]["children"].remove(by["fl_b"])
            doc["nodes"][by["fl_a"]].setdefault("children", []).append(by["fl_b"])
            (root / "models" / "horse.gltf").write_text(json.dumps(doc))

        self.assertIn("fl_b", self.refused(graph_step(FEET), before=half))

    def test_legs_on_the_root_need_every_joint_there(self):
        table = [(n, p, t, q) for n, p, t, q in joints()]

        def neck(root):
            doc = json.loads((root / "models" / "horse.gltf").read_text())
            by = {n["name"]: i for i, n in enumerate(doc["nodes"])}
            doc["nodes"].append({"name": "head", "translation": [0.0, 0.2, 0.3]})
            doc["nodes"][by["body"]]["children"] = [len(doc["nodes"]) - 1]
            doc["skins"][0]["joints"].append(len(doc["nodes"]) - 1)
            (root / "models" / "horse.gltf").write_text(json.dumps(doc))

        said = self.refused(graph_step(FEET), table=table, before=neck)
        self.assertIn("head", said)
        self.assertIn("root", said)

    def test_a_joint_comes_after_the_one_it_hangs_on(self):
        table = joints()
        i, j = [k for k, (n, *_) in enumerate(table) if n in ("fl_b", "fl_c")]
        table[i], table[j] = table[j], table[i]
        said = self.refused(graph_step(FEET), table=table)
        self.assertIn("fl_c", said)
        self.assertIn("after", said)

    def test_two_graphs_of_a_skeleton_that_is_hung_share_the_legs(self):
        second = graph_step(None, name="horse-other")
        said = self.refused(graph_step(FEET), second)
        self.assertIn("horse-other", said)
        # a lid takes no "feet" (furniture.py), so it is not told to add them
        lid = {"op": "graph", "name": "lid", "skeleton": "horse", "furniture": {"kind": "lid", "closed": "horse.idle", "lid": {
            "open": "horse.jump.once", "opened": "horse.idle", "close": "horse.land.once"}}}
        self.assertIn("a lid or a door takes none, give it a skeleton of its own", self.refused(graph_step(FEET), lid))
        self.cook(graph_step({"legs": LEGS}), lid, hung=True)  # legs that hang in the model are everyone's
        out, _ = self.cook(graph_step(FEET), graph_step(dict(FEET, off=["jump"]), name="horse-other"))
        self.assertEqual(self.graph(out, "horse-other")[0]["numGenericFeetIKCount"], 4)

    def test_two_graphs_of_one_solver_name_share_one_settings_resource(self):
        out, _ = self.cook(graph_step(dict(FEET, solver="horse-moves")), graph_step(dict(FEET, solver="horse-moves"), name="horse-moves.body"))
        entries = json.loads((out.parent / "assets.json").read_text())["entries"]
        self.assertEqual(len([e for e in entries if e["type"] == SETTINGS]), 1)
        self.assertEqual(self.graph(out, "horse-moves.body")[0]["genericFeetIkNodeId"], self.graph(out)[0]["genericFeetIkNodeId"])
        self.assertEqual(self.graph(out, "horse-moves.body")[0]["ikChains"], self.graph(out)[0]["ikChains"])
        said = self.refused(graph_step(dict(FEET, solver="horse-moves")),
                            graph_step(dict(FEET, solver="horse-moves", settings={"raycastSettings": {"updateRate": 2}}), name="horse-moves.body"))
        self.assertIn("horse-moves", said)


class FromBlocks(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.mod = Path(self.tmp.name)
        for d in ("assets", "blocks", "models"):
            (self.mod / d).mkdir()
        write_rig(self.mod / "models" / "horse.gltf")
        (self.mod / "kiln.mod.json").write_text(json.dumps({"id": MOD}))
        (self.mod / "assets" / "cook.json").write_text(json.dumps({"format": 1, "tool": "animcook", "steps": []}))
        self.animation = {"clips": "models/horse.gltf", "idle": "Idle", "walk": "Walk", "fall": "Idle",
                          "states": {"jump": {"clip": "Jump"}}, "feet": {"legs": LEGS, "along": ALONG, "off": ["jump", "fall"]}}
        self.body = {"model": "models/horse.gltf", "slots": {"FootL": "fl_hoof"}}

    def write(self, animation=None):
        (self.mod / "blocks" / "horse.json").write_text(json.dumps({"format": 1, "animations": {"horse-moves": animation or self.animation},
                                                                    "bodies": {"horse-body": self.body}}))

    def test_the_bodies_graph_has_the_same_solver(self):
        self.write()
        steps = B.steps_from_blocks(self.mod, self.mod / "assets")
        graphs = {s["name"]: s["feet"] for s in steps if s["op"] == "graph"}
        self.assertEqual(set(graphs), {"horse-moves", "horse-moves.horse-body"})
        for feet in graphs.values():
            self.assertEqual(feet["solver"], "horse-moves")
            self.assertEqual(feet["legs"], LEGS)
        report = R.Run(self.mod / "assets" / "cook.json", TYPES).run(update_manifest=True)
        cooked = self.mod / "assets" / "cooked"
        self.assertTrue(report["ok"], report)
        a, b = (Decoder(TYPES, max_array=1 << 26).decode(TYPES.get(GRAPH), (cooked / f"graph_{n}.bin").read_bytes())
                for n in ("horse-moves", "horse-moves.horse-body"))
        for field in ("genericFeetIkNodeId", "ikChains", "feetIKSettingsReference", "numGenericFeetIKCount"):
            self.assertEqual(a[field], b[field], field)

    def test_a_layer_with_states_and_feet_in_one_block(self):
        layer = {"name": "lame", "mode": "override", "bones": LEGS[0], "states": {"walk": "Idle", "jump": {"clip": "Jump", "blendIn": 0.4}}}
        self.write(dict(self.animation, layers=[layer]))
        self.assertTrue(R.Run(self.mod / "assets" / "cook.json", TYPES).run(update_manifest=True)["ok"])
        for name in ("horse-moves", "horse-moves.horse-body"):
            side = json.loads((self.mod / "assets" / "cooked" / f"{name}.graph.json").read_text())
            value = Decoder(TYPES, max_array=1 << 26).decode(TYPES.get(GRAPH), (self.mod / "assets" / "cooked" / f"graph_{name}.bin").read_bytes())
            kinds = [n["value"]["type"] for n in value["nodeDefinitions"]]
            self.assertEqual((side["feet"]["count"], kinds.count("GenericFeetIKSolver"), kinds.count("LayerBlend"), kinds.count("CharacterToLocalPose")),
                             (4, 1, 1, 1), name)

    def test_blocks_words_the_cook_refuses(self):
        self.write(dict(self.animation, feet={"legs": LEGS, "off": ["swim"]}))
        with self.assertRaises(R.RecipeError) as caught:
            R.Run(self.mod / "assets" / "cook.json", TYPES).run(update_manifest=True)
        self.assertIn("swim", str(caught.exception))
        for bad in ({"like": "vukah", "feet": self.animation["feet"]}, {"template": "Enemy_Vukah_Melee", "feet": self.animation["feet"]}):
            self.write(bad)
            with self.assertRaises(B.BlocksError) as caught:
                B.plan(self.mod)
            self.assertIn("feet", str(caught.exception))
        self.write(dict(self.animation, feet=[1]))
        with self.assertRaises(B.BlocksError):
            B.plan(self.mod)

    def test_a_recipes_own_graph_step_keeps_the_feet(self):
        self.write()
        graph = next(s for s in B.steps_from_blocks(self.mod, self.mod / "assets") if s.get("name") == "horse-moves")
        dropped = {k: v for k, v in graph.items() if k != "feet"}
        (self.mod / "assets" / "cook.json").write_text(json.dumps({"format": 1, "tool": "animcook", "steps": [dropped]}))
        with self.assertRaises(R.RecipeError) as caught:
            R.load(self.mod / "assets" / "cook.json")
        self.assertIn("feet", str(caught.exception))


if __name__ == "__main__":
    unittest.main()
