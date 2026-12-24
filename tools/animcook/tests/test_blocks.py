# SPDX-License-Identifier: MIT
"""The cook steps a mod's blocks/*.json asks for (anicook/blocks.py), with no game files: the sample golem in a temp mod, its animation and body as
blocks, the steps the recipe gains and the graph they cook to. `python3 -m unittest discover -s tools/animcook/tests -v`."""
import json
import os
import shutil
import sys
import tempfile
import unittest
import warnings
from pathlib import Path
from unittest import mock

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent
sys.path[:0] = [str(ROOT), str(ROOT / "samples"), str(ROOT.parent / "kfc"), str(ROOT.parent / "modelcook")]

import make_golem  # noqa: E402
from anicook import blocks as B, graphgen as G, posestack as PS, recipe as R, skeleton as K  # noqa: E402
from kfc.animgraph import fnv_guid  # noqa: E402
from kfc.blob import Decoder  # noqa: E402
from kfc.util import fnv1a32  # noqa: E402
from kfc.refl import TypeDb  # noqa: E402

TYPES = TypeDb.load(ROOT / "types" / "anim-types.json")
GRAPH = "keen::anim_graph::runtime_graph::AnimationGraphResource2_0"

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

    def test_a_clips_step_of_the_recipe_wins_over_the_block_s_on_windows_too(self):
        self.write({"format": 1, "animations": {"golem-moves": ANIM}})
        recipe = self.mod / "assets" / "cook.json"
        own = {"op": "clips", "skeleton": "golem", "gltf": "../models/golem.glb", "clips": {"golem.Idle": {"animation": "Idle"}}}
        here = os.path.relpath
        for sep in ("/", "\\"):  # as Windows' relpath writes it
            with self.subTest(sep=sep), mock.patch.object(os, "sep", sep), \
                    mock.patch.object(os.path, "relpath", lambda f, base: here(f, base).replace("\\", "/").replace("/", sep)):
                doc = B.add_to({"format": 1, "tool": "animcook", "steps": [own]}, recipe)
                self.assertEqual([s for s in doc["steps"] if s["op"] == "clips"], [own], "cooked once, by the recipe's step")
                self.assertEqual([s["gltf"] for s in doc["steps"] if "gltf" in s], ["../models/golem.glb"] * 2)
                self.assertEqual(doc["blocksSources"], ["../blocks/golem.json"])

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
        # Adding a brand-new block file (without touching cook.json or blocks/golem.json) must also ask for a cook.
        rep = R.Run(self.mod / "assets" / "cook.json", TYPES).run(update_manifest=True)
        self.assertTrue(rep["ok"], rep)
        self.assertFalse(R.needs_cook(self.mod / "assets" / "cook.json"))
        # modelcook, which runs after this tool, makes the material blocks of a glTF: no animation comes from them
        self.write({"format": 1, "comment": "Made by tools/modelcook from golem.glb.", "materials": {"golem.stone": {}}}, name="golem.materials.json")
        self.assertFalse(R.needs_cook(self.mod / "assets" / "cook.json"), "the first cook of a mod does not ask for a second one")
        self.write({"format": 1, "materials": {}, "animations": {"more": dict(ANIM)}}, name="own.materials.json")
        self.assertTrue(R.needs_cook(self.mod / "assets" / "cook.json"), "an author's file of that name with an animation in it")
        (self.mod / "blocks" / "own.materials.json").unlink()
        self.write({"format": 1, "animations": {"extra": dict(ANIM)}}, name="extra.json")
        self.assertTrue(R.needs_cook(self.mod / "assets" / "cook.json"), "adding a new block file asks for a cook")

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

    # ------------------------------------------------------------------------------------ a layer's "loop" and "states"

    def layered(self, *layers, **anim):
        """The animation "a" with these layers -> (its graph step, the clips step's entries)."""
        self.write({"format": 1, "animations": {"a": dict(ANIM, layers=list(layers), **anim)}})
        steps = B.steps_from_blocks(self.mod, self.mod / "assets")
        return next(s for s in steps if s["op"] == "graph"), next(s for s in steps if s["op"] == "clips")["clips"]

    def cooked(self, name="a"):
        rep = R.Run(self.mod / "assets" / "cook.json", TYPES).run(update_manifest=True)
        self.assertTrue(rep["ok"], rep)
        cooked = self.mod / "assets" / "cooked"
        graph = Decoder(TYPES, max_array=1 << 20).decode(TYPES.get(GRAPH), (cooked / f"graph_{name}.bin").read_bytes())
        return {n["value"]["id"]["value"]: n["value"] for n in graph["nodeDefinitions"]}, json.loads((cooked / f"{name}.graph.json").read_text())

    def test_a_layer_that_loops(self):
        # without "loop" a layer's clip plays once, as before: one that always plays wants it
        graph, clips = self.layered({"name": "tail", "clip": "Step", "loop": True}, {"name": "head", "clip": "Slam"})
        self.assertEqual([(x["clip"], x.get("loop")) for x in graph["layers"][1:]], [("golem.Step", True), ("golem.Slam.once", None)])
        self.assertTrue(clips["golem.Step"]["loop"] and not clips["golem.Slam.once"]["loop"])
        nodes, _ = self.cooked()
        tail = next(c for c in nodes.values() if c["type"] == "SampleAnimationClip" and c["animation"] == G.derive("golem-mod", "clip", "golem.Step")
                    and c["id"]["value"] == fnv1a32(b"golem-mod.a.clip.layer.tail"))
        self.assertTrue(tail["loop"])

    def test_a_layer_with_states_of_its_own(self):
        turn = {"input": "turn", "circular": False, "clips": {"-1": "WalkF", "1": "WalkB"}}
        hind = {"name": "hind", "mode": "override", "bones": ["spine"], "states": {
            "idle": "Step", "walk": {"blend": turn}, "slam": {"clip": "Slam", "blendIn": 1.2}, "Stagger": "Flinch", "run": {"clip": "Step", "loop": False}}}
        graph, clips = self.layered(hind)
        lay = graph["layers"][1]  # after the hit's
        self.assertEqual(sorted(lay["states"]), ["Idle", "Run", "Stagger", "Walk", "slam"], "the engine's states in any case, as the graph names them")
        self.assertEqual(set(lay), {"name", "mode", "bones", "states"})
        # each entry loops as the graph's state does, unless it says so itself
        self.assertEqual(lay["states"]["Idle"], {"clip": "golem.Step"})
        self.assertEqual(lay["states"]["Walk"]["blend"]["clips"], {"-1": "golem.WalkF", "1": "golem.WalkB"})
        self.assertTrue(all(clips[f"golem.{n}"]["loop"] for n in ("Step", "WalkF", "WalkB")))
        self.assertEqual(lay["states"]["slam"], {"clip": "golem.Slam.once", "blendIn": 1.2})
        self.assertEqual(lay["states"]["Stagger"], {"clip": "golem.Flinch.once"})
        self.assertEqual(lay["states"]["Run"], {"clip": "golem.Step.once", "loop": False})
        nodes, side = self.cooked()
        self.assertIn(f"0x{fnv_guid(G.derive('golem-mod', 'input', 'turn')):08x}", side["floatInputs"])
        self.assertEqual(sorted(n["debugName"] for n in nodes.values() if n["type"] == "StateMachineState"
                                and n["parentStateMachineId"]["value"] == fnv1a32(b"golem-mod.a.layer.hind.sm")),
                         ["Idle", "Run", "Stagger", "Walk", "rest", "slam"])

    def test_what_a_layer_with_states_refuses_in_a_block(self):
        for states, words in [({"flew": "Slam"}, ["layers[0].states", "flew", "slam", "Idle"]), ({"stagger": "Slam"}, ["stagger", "Stagger"]),
                              ({"idle": "Slam", "Idle": "Step"}, ["layers[0].states", "same state"]), ([], ["layers[0].states"]), ({}, ["layers[0].states"])]:
            with self.subTest(states=states):
                with self.assertRaises(B.BlocksError) as e:
                    self.layered({"name": "h", "states": states})
                for word in words:
                    self.assertIn(word, str(e.exception))
        for extra, word in [({"clip": "Slam"}, "states and clip"), ({"overlay": "hit"}, "states and overlay"), ({"loop": True}, "loop")]:
            with self.subTest(extra=extra):
                self.write({"format": 1, "animations": {"a": dict(ANIM, layers=[dict({"name": "h", "states": {"idle": "Slam"}}, **extra)])}})
                with self.assertRaisesRegex(G.GraphError, word):
                    graph = next(s for s in B.steps_from_blocks(self.mod, self.mod / "assets") if s["op"] == "graph")
                    sk = K.from_gltf(self.mod / "models" / "golem.glb")
                    sk.guid = "00000000-0000-0000-0000-00000000000a"
                    names = [c for st in graph["states"].values() for c in ([st["clip"]] if "clip" in st else st["blend"]["clips"].values())]
                    names += [c for x in graph["layers"] for c in [x.get("clip"), x.get("reference")] + [e["clip"] for e in x.get("states", {}).values()] if c]
                    G.Compiler("golem-mod", "a", graph, sk, {n: {"guid": G.derive("golem-mod", "clip", n), "duration": 1.0, "loop": True,
                                                              "rootMotion": False, "events": False} for n in names}).compile()

    # ------------------------------------------------------------------------------------ a clip's events belong to the clip

    STEPS = [{"at": 0.1, "foot": "left"}, {"at": 0.6, "foot": "right"}]

    def test_events_said_once_go_for_every_place_that_plays_the_clip(self):
        with_events = {"clip": "WalkF", "events": self.STEPS}
        for what, anim in {
            "a blend after it": {"walk": with_events, "run": {"blend": {"input": "t", "clips": {"0": "WalkF", "1": "Run"}}}},
            "a blend before it": {"walk": {"blend": {"input": "t", "clips": {"0": "WalkF", "1": "WalkB"}}}, "run": with_events},
            "a state without them after it": {"walk": with_events, "run": "WalkF"},
            "a state without them before it": {"walk": "WalkF", "run": with_events},
            "a layer": {"walk": with_events, "layers": [{"name": "legs", "bones": ["spine"], "states": {"walk": "WalkF", "run": "WalkF"}}]},
            "said in the layer": {"walk": "WalkF", "layers": [{"name": "legs", "bones": ["spine"], "states": {"walk": with_events}}]}}.items():
            with self.subTest(what):
                _, clips = self.layered(*anim.get("layers", []), **{k: v for k, v in anim.items() if k != "layers"})
                self.assertEqual(clips["golem.WalkF"].get("events"), self.STEPS)
        # a reference is the same clip played once
        slam = {"clip": "Slam", "events": [{"at": 0.2, "noise": 8}]}
        for states, layer in [({"slam": slam}, {"name": "l", "clip": "Step", "reference": "Slam"}), ({"slam": "Slam"}, dict(slam, name="l", reference="Slam"))]:
            _, clips = self.layered(layer, states=states)
            self.assertEqual(clips["golem.Slam.once"].get("events"), slam["events"])
        _, clips = self.layered(states={"slam": slam}, hit={"clip": "Flinch", "reference": "Slam"})
        self.assertEqual(clips["golem.Slam.once"].get("events"), slam["events"])

    def test_a_hit_clip_with_events_needs_no_stagger(self):
        hit = {"clip": "Flinch", "events": [{"at": 0.1, "noise": 4}]}
        graph, clips = self.layered(hit=hit)
        self.assertEqual(graph["states"]["Stagger"]["clip"], "golem.Flinch.once")
        self.assertEqual(clips["golem.Flinch.once"]["events"], hit["events"])

    def test_two_lists_of_events_for_one_clip_are_refused_with_both_places(self):
        other = [{"at": 0.3, "noise": 1}]
        for anim, places in [
            ({"walk": {"clip": "WalkF", "events": self.STEPS}, "run": {"clip": "WalkF", "events": other}}, ("walk", "run")),
            ({"walk": {"clip": "WalkF", "events": self.STEPS}, "run": {"blend": {"input": "t", "clips": {"0": "WalkF", "1": "Run"}}, "events": other}}, ("walk", "run")),
            ({"walk": {"clip": "WalkF", "events": self.STEPS}, "layers": [{"name": "l", "clip": "WalkF", "loop": True, "events": other}]}, ("walk", "layers[0]"))]:
            with self.subTest(places=places), self.assertRaises(B.BlocksError) as e:
                self.layered(*anim.get("layers", []), **{k: v for k, v in anim.items() if k != "layers"})
            for word in ("animation a", "clip WalkF", "different events", *places):
                self.assertIn(word, str(e.exception))

    def test_a_layer_that_is_no_object(self):
        for layers, words in [([None], ["layers[0]"]), (["Slam"], ["layers[0]", "Slam"]), ([{"name": "x", "clip": "Slam"}, 3], ["layers[1]"]), ({"name": "x", "clip": "Slam"}, ["layers", "list"])]:
            with self.subTest(layers=layers):
                self.write({"format": 1, "animations": {"a": dict(ANIM, layers=layers)}})
                with self.assertRaises(R.RecipeError) as e:
                    R.load(self.mod / "assets" / "cook.json")
                for word in ("animation a", *words):
                    self.assertIn(word, str(e.exception))

    def test_two_layers_of_one_name(self):
        for layers in ([{"name": "x", "clip": "Slam"}, {"name": "x", "clip": "Step"}], [{"name": "hit", "clip": "Slam"}]):
            with self.subTest(layers=layers):
                self.write({"format": 1, "animations": {"a": dict(ANIM, layers=layers)}})
                with self.assertRaisesRegex(R.RecipeError, f"two layers.*{layers[0]['name']}"):
                    R.Run(self.mod / "assets" / "cook.json", TYPES).run(update_manifest=True)

    # ------------------------------------------------------------------------------------ words a block does not know

    STRANGE = [
        (dict(ANIM, weigth=1), ["animation a", "weigth", "layers"]),
        (dict(ANIM, walk={"clip": "WalkF", "lop": True}), ["walk", "lop", "loop"]),
        (dict(ANIM, states={"slam": {"clip": "Slam", "reverse": True}}), ["states.slam", "reverse", "events"]),
        (dict(ANIM, run={"blend": {"input": "t", "clips": {"0": "Run", "1": {"blend": {"input": "u", "clips": {"0": "Run", "1": "Step"}, "circle": True}}}}}),
         ["run", "circle", "circular"]),
        (dict(ANIM, layers=[{"name": "x", "clip": "Slam", "weigth": 1}]), ["layers[0]", "weigth", "weight"]),
        (dict(ANIM, layers=[{"name": "x", "states": {"idle": {"clip": "Slam", "then": "walk"}}}]), ["layers[0].states.idle", "then", "speed"]),
        (dict(ANIM, retarget={"byname": True}, skeleton="golem"), ["retarget", "byname", "byName"]),
        (dict(ANIM, gaits=[{"state": "Walk", "enterAt": 0, "leaveBelow": 0, "speed": 2}]), ["gaits[0]", "speed", "enterAt"]),
        (dict(ANIM, flightRoles={"grounded": "Idle", "land": "Walk"}), ["flightRoles", "land", "touchdown"])]

    def test_a_word_the_game_does_not_know_is_an_error_in_the_authors_project(self):
        for anim, words in self.STRANGE:
            with self.subTest(word=words[1]):
                self.write({"format": 1, "animations": {"a": anim}})
                with self.assertRaises(R.RecipeError) as e:
                    R.load(self.mod / "assets" / "cook.json")
                for word in words:
                    self.assertIn(word, str(e.exception))
        self.write({"format": 1, "creatures": {"golem": {"body": BODY, "animation": dict(ANIM, weigth=1)}}})
        with self.assertRaisesRegex(R.RecipeError, "golem.animation: .*weigth"):
            R.load(self.mod / "assets" / "cook.json")

    def test_a_word_the_game_does_not_know_is_said_and_the_cook_goes_on_in_an_installed_copy(self):
        self.write({"format": 1, "animations": {"a": dict(ANIM, layers=[{"name": "x", "clip": "Slam", "weigth": 1}], wieght=2)}})
        with mock.patch.dict(os.environ, {"KILN_COOK_REPLACED": "1"}), warnings.catch_warnings(record=True) as said:
            warnings.simplefilter("always")
            doc = R.load(self.mod / "assets" / "cook.json")
        self.assertTrue(any(s["op"] == "graph" for s in doc["steps"]))
        text = " ".join(str(w.message) for w in said)
        for word in ("weigth", "wieght", "layers[0]"):
            self.assertIn(word, text)

    def test_a_server_s_copy_only_warns_by_where_it_lies(self):
        self.write({"format": 1, "animations": {"a": dict(ANIM, wieght=2)}})
        env = {k: v for k, v in os.environ.items() if k != "KILN_COOK_REPLACED"}
        with tempfile.TemporaryDirectory() as game, mock.patch.dict(os.environ, env, clear=True):
            copy = Path(game) / "kiln" / "mods" / "golem-mod"
            shutil.copytree(self.mod, copy)
            with self.assertRaisesRegex(R.RecipeError, "wieght"):
                R.load(copy / "assets" / "cook.json")  # a folder named kiln, no game beside it
            (Path(game) / "enshrouded_server.exe").write_bytes(b"")
            with warnings.catch_warnings(record=True) as said:
                warnings.simplefilter("always")
                R.load(copy / "assets" / "cook.json")
        self.assertIn("wieght", " ".join(str(w.message) for w in said))

    def test_key_is_a_word_the_game_reads(self):
        """AnimationBlock.Key is a premade's name; the game's reader takes it from a block as well, so the cook does not stop there."""
        self.write({"format": 1, "animations": {"a": dict(ANIM, key="mine")}})
        with warnings.catch_warnings():
            warnings.simplefilter("error")
            R.load(self.mod / "assets" / "cook.json")
        for word in ("comment", "$schema", "$comment", "Walk"):  # LayerStatesTests.cs: the reader refuses these
            with self.subTest(word=word), self.assertRaises(R.RecipeError) as e:
                self.write({"format": 1, "animations": {"a": dict(ANIM, **{word: "x"})}})
                R.load(self.mod / "assets" / "cook.json")
            self.assertIn(f'"{word}" is not a word here', str(e.exception))
        self.write({"format": 1, "animations": {"a": dict(ANIM, walk={"clip": "WalkF", "key": "mine"})}})
        with self.assertRaisesRegex(R.RecipeError, "walk: \"key\""):
            R.load(self.mod / "assets" / "cook.json")

    def test_the_words_are_the_schema_s(self):
        defs = json.loads((ROOT.parents[1] / "schema" / "kiln-blocks.schema.json").read_text())["$defs"]

        def props(d):
            out = set(d.get("properties", {}))
            for k in ("oneOf", "anyOf", "allOf"):
                for x in d.get(k, []):
                    out |= props(x)
            return out

        anim = defs["animation"]["properties"]
        schema = {"animation": set(anim), "clip": props(defs["animClip"]), "blend": props(defs["animBlend"]), "blendItem": props(defs["animBlendItem"]),
                  "layer": props(defs["animLayer"]), "layerState": props(defs["animLayerState"]), "retarget": set(anim["retarget"]["properties"]),
                  "retargetPose": set(anim["retarget"]["properties"]["reference"]["properties"]), "gait": props(defs["animationGait"]),
                  "flightRoles": set(anim["flightRoles"]["properties"])}
        self.assertEqual({k: set(v) for k, v in B.WORDS.items()}, schema)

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
