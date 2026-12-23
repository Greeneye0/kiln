# SPDX-License-Identifier: MIT
"""The cook steps a mod's blocks/*.json asks for (anicook/blocks.py), with no game files: the sample golem in a temp mod, its animation and body as
blocks, the steps the recipe gains and the graph they cook to. `python3 -m unittest discover -s tools/animcook/tests -v`."""
import json
import shutil
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent
sys.path[:0] = [str(ROOT), str(ROOT / "samples"), str(ROOT.parent / "kfc"), str(ROOT.parent / "modelcook")]

import make_golem  # noqa: E402
from anicook import blocks as B, graphgen as G, posestack as PS, recipe as R  # noqa: E402
from kfc.animgraph import fnv_guid  # noqa: E402
from kfc.refl import TypeDb  # noqa: E402

TYPES = TypeDb.load(ROOT / "types" / "anim-types.json")

ANIM = {"clips": "models/golem.glb", "idle": "Idle", "walk": {"blend": {"input": "moveDirection", "clips": {"0": "WalkF", "-180": "WalkB"}}},
        "run": "Run", "dead": {"clip": "Fall"}, "hit": {"clip": "Flinch", "reference": "Ref", "bones": ["spine", "head"]},
        "states": {"slam": {"clip": "Slam", "speed": 1.2, "then": "rest"}, "rest": "Step"}}
BODY = {"model": "models/golem.glb", "slots": {"handR": "hand_r"}}


class Blocks(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.mod = Path(self.tmp.name)
        (self.mod / "models").mkdir()
        (self.mod / "blocks").mkdir()
        (self.mod / "assets").mkdir()
        make_golem.write(self.mod / "models" / "golem.glb")
        (self.mod / "kiln.mod.json").write_text(json.dumps({"id": "golem-mod"}))
        (self.mod / "assets" / "cook.json").write_text(json.dumps({"format": 1, "tool": "animcook", "steps": []}))

    def tearDown(self):
        self.tmp.cleanup()

    def write(self, doc, name="golem.json"):
        (self.mod / "blocks" / name).write_text("// a comment, as the block loader allows\n" + json.dumps(doc, indent=1).replace("\n}", ",\n}"))

    def test_steps(self):
        self.write({"format": 1, "animations": {"golem-moves": ANIM}, "bodies": {"golem-body": BODY}})
        steps = B.steps_from_blocks(self.mod, self.mod / "assets")
        ops = [(s["tool"], s["op"], s.get("name")) for s in steps]
        self.assertIn(("animcook", "skeleton", "golem"), ops)
        self.assertIn(("animcook", "graph", "golem-moves"), ops)
        self.assertIn(("animcook", "graph", "golem-moves.golem-body"), ops, "a body with slots gets a graph of its own")
        self.assertIn(("modelcook", "model", "models/golem"), ops)
        graph = next(s for s in steps if s.get("name") == "golem-moves.golem-body")
        self.assertEqual(graph["slots"], {"HandR": "hand_r"}, "slots as the graph names them, however JSON cased them")
        self.assertEqual(set(graph["states"]), {"Idle", "Walk", "Run", "Dead", "slam", "rest", "IdleCombat", "Fall", "Stagger", "Stun"},
                         "IdleCombat and Fall stand as in Idle; Stagger and Stun play the hit clip")
        self.assertEqual(graph["states"]["IdleCombat"]["clip"], graph["states"]["Idle"]["clip"])
        self.assertEqual(graph["states"]["Stagger"]["clip"], "golem.Flinch.once", "a hit reaction plays the hit clip over the whole body")
        self.assertEqual(graph["states"]["Stun"]["engine"], "Stun")
        clips = next(s for s in steps if s["op"] == "clips")["clips"]
        self.assertTrue(clips["golem.Idle"]["loop"] and not clips["golem.Slam.once"]["loop"], "the engine's moving states loop, your own play once")
        self.assertEqual(steps[0]["gltf"], "../models/golem.glb", "paths are the recipe's")

    def test_timed_states(self):
        self.write({"format": 1, "animations": {"golem-moves": dict(ANIM, states={"slam": {"clip": "Slam", "timed": True}, "rest": "Step"})}})
        states = next(s for s in B.steps_from_blocks(self.mod, self.mod / "assets") if s.get("name") == "golem-moves")["states"]
        self.assertEqual(states["slam"], {"clip": "golem.Slam.once", "timed": True})
        self.assertNotIn("timed", states["rest"])
        for field in ("stagger", "idle"):
            with self.subTest(field=field):
                self.write({"format": 1, "animations": {"golem-moves": dict(ANIM, **{field: {"clip": "Slam", "timed": True}})}})
                with self.assertRaises(B.BlocksError) as e:
                    B.steps_from_blocks(self.mod, self.mod / "assets")
                self.assertIn("timed", str(e.exception))

    def test_reaction_defaults(self):
        self.write({"format": 1, "animations": {"plain": {"clips": "models/golem.glb", "idle": "Idle", "walk": "WalkF", "run": "Run"}}})
        states = next(s for s in B.steps_from_blocks(self.mod, self.mod / "assets") if s.get("name") == "plain")["states"]
        self.assertEqual(states["Dead"], {"engine": "Dead", "clip": "golem.Idle", "loop": False}, "with no death clip it stands as in Idle and holds")
        self.assertEqual(states["Stagger"]["clip"], "golem.Idle")

    def test_cook(self):
        self.write({"format": 1, "creatures": {"golem": {"body": BODY, "animation": ANIM}}})
        doc = R.load(self.mod / "assets" / "cook.json")
        self.assertIn("../blocks/golem.json", doc["blocksSources"], "a change in the blocks means a new cook")
        rep = R.Run(self.mod / "assets" / "cook.json", TYPES).run(update_manifest=True)
        self.assertTrue(rep["ok"], rep)
        side = json.loads((self.mod / "assets" / "cooked" / "golem.animation.golem.body.graph.json").read_text())
        slam = side["states"]["slam"]
        self.assertEqual(slam["guid"], G.derive("golem-mod", "state", "slam"), "a state's id is what C# derives for new AnimState(\"slam\")")
        self.assertEqual(side["states"]["Idle"]["id"], "0x1490bed7")
        self.assertEqual(side["skeleton"], G.derive("golem-mod", "skeleton", "golem"))
        self.assertIn("HandR", side["slots"])
        self.assertFalse(R.needs_cook(self.mod / "assets" / "cook.json"))
        self.write({"format": 1, "creatures": {"golem": {"body": BODY, "animation": dict(ANIM, run="Slam")}}})
        self.assertTrue(R.needs_cook(self.mod / "assets" / "cook.json"), "editing a block asks for a cook")

    def test_a_blend_inside_a_blend(self):
        by_speed = lambda slow, fast: {"blend": {"input": "moveDirection", "circular": False, "clips": {"2": slow, "5": fast}}}
        run = {"blend": {"input": "turn", "circular": False, "clips": {"-1": by_speed("WalkF", "Step"), "0": by_speed("Run", "WalkB"), "1": "Slam"}}}
        self.write({"format": 1, "animations": {"a": dict(ANIM, run=run)}})
        steps = B.steps_from_blocks(self.mod, self.mod / "assets")
        clips = next(s for s in steps if s["op"] == "clips")["clips"]
        self.assertTrue(all(clips[f"golem.{n}"]["loop"] for n in ("WalkF", "Step", "Run", "WalkB", "Slam")), "every clip under a moving state loops")
        blend = next(s for s in steps if s["op"] == "graph")["states"]["Run"]["blend"]
        self.assertEqual(blend["clips"]["-1"], {"blend": {"input": "moveDirection", "clips": {"2": "golem.WalkF", "5": "golem.Step"}, "circular": False}})
        self.assertEqual(blend["clips"]["1"], "golem.Slam")
        rep = R.Run(self.mod / "assets" / "cook.json", TYPES).run(update_manifest=True)
        self.assertTrue(rep["ok"], rep)
        side = json.loads((self.mod / "assets" / "cooked" / "a.graph.json").read_text())
        self.assertIn(f"0x{fnv_guid(G.derive('golem-mod', 'input', 'turn')):08x}", side["floatInputs"])
        for bad, words in [({"blend": {"clips": {"0": "Run"}}}, "states.x: blend 1: a blend inside a blend needs input and clips"),
                           ({"blend": {"input": "t", "clips": {}}}, "states.x: blend 1: a blend inside a blend needs input and clips"),
                           ({"clip": "Run"}, "states.x: blend 1: an animation's name or {\"blend\""),
                           ({"blend": {"input": "t", "clips": {"5": "Run", "9": 4}}}, "states.x: blend 1: blend 9: an animation's name or {\"blend\""),
                           ({"blend": {"input": "t", "clips": {"5": "Run"}}}, "states.x: blend 1: a blend mixes two animations or more"),
                           ({"blend": {"input": "t", "clips": {"5": "Run", "1e39": "Run"}}}, "states.x: blend 1: '1e39' must be a finite blend position"),
                           ({"blend": {"input": "t", "clips": {"5": "Run", "1_0": "Run"}}}, "states.x: blend 1: '1_0' must be a finite blend position"),
                           ({"blend": {"input": "t", "clips": {"5": "Run", "9": "Run"}, "smoothing": -2}}, "states.x: blend 1: smoothing -2"),
                           ({"blend": {"input": "t", "clips": {"5": "Run", "9": "Run"}, "smoothing": 1e39}}, "states.x: blend 1: smoothing 1e+39")]:
            with self.subTest(bad=bad):
                self.write({"format": 1, "animations": {"a": dict(ANIM, states={"x": {"blend": {"input": "turn", "clips": {"0": "Run", "1": bad}}}})}})
                with self.assertRaises(R.RecipeError) as e:
                    R.load(self.mod / "assets" / "cook.json")
                self.assertIn(words, str(e.exception))
        # Kiln.Blocks refuses a blend of one animation when the mod loads: so does the cook
        self.write({"format": 1, "animations": {"a": dict(ANIM, states={"x": {"blend": {"input": "turn", "clips": {"0": "Run"}}}})}})
        with self.assertRaises(R.RecipeError) as e:
            R.load(self.mod / "assets" / "cook.json")
        self.assertIn("states.x: a blend mixes two animations or more", str(e.exception))
        # null is "not said", as Kiln.Blocks reads it
        said = {"blend": {"input": "turn", "circular": None, "smoothing": None, "clips": {"0": "Run", "1": "Slam"}}}
        self.write({"format": 1, "animations": {"a": dict(ANIM, states={"x": said})}})
        states = next(s for s in B.steps_from_blocks(self.mod, self.mod / "assets") if s["op"] == "graph")["states"]
        self.assertEqual(set(states["x"]["blend"]), {"input", "clips"})
        quiet = {"clip": "Run", "loop": None, "speed": None, "blendIn": None, "blendCurve": None, "sync": None}
        self.write({"format": 1, "animations": {"a": dict(ANIM, sprint=quiet, states={"x": quiet, "y": "Run"})}})
        states = next(s for s in B.steps_from_blocks(self.mod, self.mod / "assets") if s["op"] == "graph")["states"]
        self.assertEqual(states["x"], states["y"])
        self.assertEqual(states["Sprint"]["clip"], "golem.Run", "a moving state loops unless it says not to")

    def test_a_raw_graph_that_cooked_before_still_cooks(self):
        """A graph written node by node: with a blend inside a blend that stacks more poses than fit, and with a node the count cannot read."""
        blend = lambda depth: {"input": "turn", "circular": False, "clips": {"0": "Run", "1": {"blend": blend(depth - 1)} if depth else "WalkF"}}
        self.write({"format": 1, "animations": {"a": dict(ANIM, states={"x": {"blend": blend(3)}})}})
        value = {}
        real = R.Run.encode
        def keep(run, kind, v):
            if kind == R.GRAPH:
                value["graph"] = v
            return real(run, kind, v)
        with mock.patch.object(R.Run, "encode", keep):
            self.assertTrue(R.Run(self.mod / "assets" / "cook.json", TYPES).run(update_manifest=True)["ok"])
        (self.mod / "assets" / "mine.json").write_text(json.dumps(value["graph"]))
        self.write({"format": 1})
        (self.mod / "assets" / "cook.json").write_text(json.dumps({"format": 1, "tool": "animcook", "steps": [
            {"op": "skeleton", "name": "golem", "gltf": "../models/golem.glb"}, {"op": "graph", "name": "mine", "skeleton": "golem", "raw": "mine.json"}]}))
        with mock.patch.object(PS, "ROOM_BYTES", 5 * PS.pose_bytes(4)):
            rep = R.Run(self.mod / "assets" / "cook.json", TYPES).run(update_manifest=True)
        self.assertTrue(rep["ok"], rep)
        step = next(s for s in rep["steps"] if s["op"] == "graph")
        self.assertIn("writes past its memory", " ".join(step["warnings"]))

    def test_a_comma_before_a_bracket_in_quotes_stays(self):
        self.write({"format": 1, "animations": {"golem-moves": dict(ANIM, idle="Idle (low,] calm)")}})
        clips = next(s for s in B.steps_from_blocks(self.mod, self.mod / "assets") if s["op"] == "clips")["clips"]
        self.assertEqual(clips["golem.Idle (low,] calm)"]["animation"], "Idle (low,] calm)")

    def test_files_the_game_reads_are_read_here_too(self):
        """Kiln.Blocks takes a byte order mark (Windows editors write one) and any case of the extension: the cook must not pass such a body over."""
        text = json.dumps({"format": 1, "creatures": {"golem": {"body": BODY, "animation": ANIM}}}).encode()
        manifest = (self.mod / "kiln.mod.json").read_bytes()
        for name, mark in (("golem.json", b"\xef\xbb\xbf"), ("Golem.JSON", b"")):
            with self.subTest(name=name, mark=mark):
                (self.mod / "kiln.mod.json").write_bytes(mark + manifest)
                (self.mod / "blocks" / name).write_bytes(mark + text)
                doc = R.load(self.mod / "assets" / "cook.json")
                self.assertIn("golem", [s.get("name") for s in doc["steps"]])
                self.assertEqual(doc["blocksSources"], [f"../blocks/{name}"])
                self.assertEqual(R.mod_id(doc, self.mod / "assets" / "cook.json"), "golem-mod")
                (self.mod / "blocks" / name).unlink()

    def test_mistakes(self):
        self.write({"format": 1, "animations": {"a": dict(ANIM, idle=None)}})
        with self.assertRaises(R.RecipeError) as e:
            R.load(self.mod / "assets" / "cook.json")
        self.assertIn("idle", str(e.exception))
        self.write({"format": 1, "animations": {"a": dict(ANIM, states={"Idle": "Idle"})}})
        with self.assertRaises(R.RecipeError) as e:
            R.load(self.mod / "assets" / "cook.json")
        self.assertIn("states.Idle", str(e.exception))

    def test_a_layer_by_your_own_number(self):
        """A head that turns: an additive layer with a bone mask, its pose a blend on the mod's own input, over whatever the states play."""
        look = {"name": "look", "reference": "Ref", "bones": ["head"],
                "blend": {"input": "watchYaw", "circular": False, "clips": {"-1": "Slam", "0": "Ref", "1": "Flinch"}}}
        self.write({"format": 1, "animations": {"a": dict(ANIM, layers=[look])}})
        graph = next(s for s in B.steps_from_blocks(self.mod, self.mod / "assets") if s["op"] == "graph")
        layer = next(x for x in graph["layers"] if x["name"] == "look")
        self.assertEqual((layer["mode"], layer["bones"], layer["blend"]["input"]), ("additive", ["head"], "watchYaw"))
        self.assertNotIn("overlay", layer, "it plays all the time")
        rep = R.Run(self.mod / "assets" / "cook.json", TYPES).run(update_manifest=True)
        self.assertTrue(rep["ok"], rep)
        cooked = self.mod / "assets" / "cooked"
        side = json.loads((cooked / "a.graph.json").read_text())
        self.assertIn(f"0x{fnv_guid(G.derive('golem-mod', 'input', 'watchYaw')):08x}", side["floatInputs"])
        self.assertTrue((cooked / "mask_a.look.bin").exists(), "the layer moves only the joints it names")

    def write_rig(self):
        """The golem's animations on a rig of other joint names (models/rig.gltf), as an animation pack from another tool would be."""
        import base64
        doc, blob = make_golem.build()
        for n in doc["nodes"][2:]:
            n["name"] = "rig:" + n["name"]
        doc["buffers"][0]["uri"] = "data:application/octet-stream;base64," + base64.b64encode(blob).decode()
        (self.mod / "models" / "rig.gltf").write_text(json.dumps(doc))
        return {f"rig:{n}": n for n in ("root", "pelvis", "spine", "head", "arm_r", "hand_r", "arm_l", "hand_l", "leg_r")}

    def test_retargeted_animation_plays_on_the_body_skeleton(self):
        rig = self.write_rig()
        moves = {"clips": "models/rig.gltf", "skeleton": "golem", "retarget": {"map": rig}, "idle": "Idle", "walk": "WalkF", "states": {"slam": "Slam"}}
        self.write({"format": 1, "animations": {"rig-moves": moves}, "bodies": {"golem-body": BODY}})
        steps = B.steps_from_blocks(self.mod, self.mod / "assets")
        sks = [s for s in steps if s["op"] == "skeleton"]
        self.assertEqual([(s["name"], s["gltf"]) for s in sks], [("golem", "../models/golem.glb")], "the skeleton stays the body's")
        clips = next(s for s in steps if s["op"] == "clips")
        self.assertEqual(clips["gltf"], "../models/rig.gltf")
        self.assertEqual(clips["retarget"], {"map": rig})
        rep = R.Run(self.mod / "assets" / "cook.json", TYPES).run(update_manifest=True)
        self.assertTrue(rep["ok"], rep)
        st = next(x for x in rep["steps"] if x["op"] == "clips")
        self.assertEqual(st["retarget"]["paired"], 9)
        side = json.loads((self.mod / "assets" / "cooked" / "rig-moves.golem-body.graph.json").read_text())
        self.assertEqual(side["skeleton"], G.derive("golem-mod", "skeleton", "golem"), "the graph poses the body's model")

    def test_retarget_mistakes(self):
        rig = self.write_rig()
        moves = {"clips": "models/rig.gltf", "retarget": {"map": rig}, "idle": "Idle"}
        for anim, msg in [(moves, "say which skeleton"), (dict(moves, skeleton="nope"), "makes skeleton 'nope'")]:
            self.write({"format": 1, "animations": {"m": anim}, "bodies": {"golem-body": BODY}})
            with self.assertRaises(R.RecipeError) as e:
                R.load(self.mod / "assets" / "cook.json")
            self.assertIn(msg, str(e.exception))
        # two files giving one skeleton an animation of the same name
        self.write({"format": 1, "animations": {"m": dict(moves, skeleton="golem"), "n": dict(ANIM, skeleton="golem", clips="models/golem.glb")},
                    "bodies": {"golem-body": BODY}})
        with self.assertRaises(R.RecipeError) as e:
            R.load(self.mod / "assets" / "cook.json")
        self.assertIn("rename one", str(e.exception))

    def test_no_blocks(self):
        doc = R.load(self.mod / "assets" / "cook.json")
        self.assertEqual(doc["steps"], [], "a mod without blocks keeps its recipe as it is")

    def test_body_template_cooks_before_its_first_build_writes_a_manifest(self):
        template = ROOT.parents[1] / "templates" / "kiln-body"
        target = self.mod / "fresh-body"
        shutil.copytree(template, target)
        (self.mod / "kiln.mod.json").unlink()
        path = target / "assets" / "cook.json"
        self.assertEqual(R.mod_id(R.load(path), path), "kiln-mod-id")
        rep = R.Run(path, TYPES).run(update_manifest=True)
        self.assertTrue(rep["ok"], rep)
        self.assertEqual(rep["mod"], "kiln-mod-id")
        self.assertTrue(any(step["op"] == "skeleton" for step in rep["steps"]))


if __name__ == "__main__":
    unittest.main()
