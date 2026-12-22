# SPDX-License-Identifier: MIT
import json
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

from test_animcook import TYPES, make_golem
from anicook import blocks as B, graphgen as G, recipe
from cook import gltf


class FlightRoles(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        (self.root / "blocks").mkdir()
        (self.root / "assets").mkdir()
        make_golem.write(self.root / "flier.gltf", as_gltf=True)
        self.animation = {"clips": "flier.gltf", "idle": "Idle", "states": {
            "Lift": "Idle", "Hover": {"clip": "Idle", "loop": True},
            "Glide": {"clip": "Idle", "loop": True}, "Land": "Idle"},
            "flightRoles": {"grounded": "Idle", "takeoff": "Lift", "hover": "Hover", "forward": "Glide", "touchdown": "Land"}}

    def save(self):
        (self.root / "blocks/body.json").write_text(json.dumps({"animations": {"flight": self.animation},
            "bodies": {"flier": {"model": "flier.gltf", "slots": {"Generic00": "head"}}}}))

    def test_attaches_the_role_map_to_both_selected_graphs(self):
        self.save()
        plan = B.plan(self.root)
        self.assertEqual(2, len(plan["graphs"]))
        for graph in plan["graphs"]:
            self.assertEqual(self.animation["flightRoles"], graph["flightRoles"])

    def test_missing_role_identifies_the_authored_field(self):
        del self.animation["flightRoles"]["touchdown"]
        self.save()
        with self.assertRaisesRegex(B.BlocksError, r"flightRoles\.touchdown.*required"):
            B.plan(self.root)

    def test_looks_of_the_mod_need_only_grounded(self):
        self.animation["flightRoles"] = {"grounded": "Idle", "looks": "mod"}
        self.save()
        for graph in B.plan(self.root)["graphs"]:
            self.assertEqual(self.animation["flightRoles"], graph["flightRoles"])
        self.animation["flightRoles"] = {"looks": "mod"}
        self.save()
        with self.assertRaisesRegex(B.BlocksError, r"flightRoles\.grounded.*required"):
            B.plan(self.root)

    def test_looks_of_the_game_still_need_every_role_and_other_choices_are_refused(self):
        del self.animation["flightRoles"]["touchdown"]
        self.animation["flightRoles"]["looks"] = "game"
        self.save()
        with self.assertRaisesRegex(B.BlocksError, r"flightRoles\.touchdown.*required"):
            B.plan(self.root)
        self.animation["flightRoles"]["looks"] = "both"
        self.save()
        with self.assertRaisesRegex(B.BlocksError, r"flightRoles\.looks.*game.*mod"):
            B.plan(self.root)

    def test_looks_of_the_mod_emit_sequences_only_for_the_roles_given(self):
        states = {"Idle": {"engine": "Idle", "clip": "idle"}, "Lift": {"clip": "lift", "loop": False}}
        roles = {"grounded": "Idle", "takeoff": "Lift", "looks": "mod"}
        path = self._manual_recipe({"op": "graph", "name": "bird", "skeleton": "flier", "states": states, "flightRoles": roles})
        run = recipe.Run(path, self._types_with_seq())
        sequences = []
        encode = run.encode

        def capture(type_name, value):
            if type_name == recipe.ACTOR_SEQUENCE:
                sequences.append(value["subSequences"][0]["name"])
                return json.dumps(value, sort_keys=True).encode()
            return encode(type_name, value)

        run.encode = capture
        self.assertTrue(run.run(update_manifest=True)["ok"])
        sidecar = json.loads((self.root / "assets/cooked/bird.graph.json").read_text())
        self.assertEqual({"grounded", "takeoff"}, set(sidecar["flightRoles"]))
        self.assertEqual(["bird.takeoff"], sequences)

    def test_flight_speed_must_be_positive_in_the_cooked_graph(self):
        for value in (0, 1e-46, 1e39, 10**350, True, "fast"):
            self.animation["idle"] = {"clip": "Idle", "speed": value}
            self.save()
            with self.subTest(value=value), self.assertRaisesRegex(B.BlocksError, "grounded.*speed"):
                B.plan(self.root)

    def test_manual_flight_roles_reject_speed_overflow_before_graph_compilation(self):
        roles = self.animation["flightRoles"]
        states = {name: {"clip": clip} for name, clip in
                  zip(roles.values(), ("idle", "lift", "hover", "glide", "land"))}
        states["Idle"]["engine"] = "Idle"
        states["Hover"]["speed"] = 10**350
        path = self._manual_recipe({"op": "graph", "name": "bird", "skeleton": "flier",
                                    "states": states, "flightRoles": roles})
        with self.assertRaisesRegex(recipe.RecipeError, "hover.*speed"):
            recipe.Run(path, TYPES).run()

    def test_wrong_case_state_and_wrong_loop_mode_report_the_role(self):
        self.animation["flightRoles"]["hover"] = "hover"
        self.save()
        with self.assertRaisesRegex(B.BlocksError, r"flightRoles\.hover.*no state"):
            B.plan(self.root)
        self.animation["flightRoles"]["hover"] = "Hover"
        self.animation["states"]["Hover"]["loop"] = False
        self.save()
        with self.assertRaisesRegex(B.BlocksError, r"flightRoles\.hover.*looping"):
            B.plan(self.root)

    def _manual_recipe(self, graph_step):
        (self.root / "kiln.mod.json").write_text('{"id":"flight-roles"}')
        path = self.root / "assets/cook.json"
        doc = {
            "format": 1,
            "tool": "animcook",
            "steps": [
                {"op": "skeleton", "name": "flier", "gltf": "../flier.gltf"},
                {"op": "clips", "skeleton": "flier", "gltf": "../flier.gltf", "clips": {
                    "idle": {"animation": "Idle", "loop": True},
                    "lift": {"animation": "Idle", "loop": False, "rootMotion": True},
                    "hover": {"animation": "Idle", "loop": True},
                    "glide": {"animation": "Idle", "loop": True},
                    "land": {"animation": "Idle", "loop": False},
                }},
                graph_step,
            ],
        }
        path.write_text(json.dumps(doc))
        return path

    def test_manual_recipe_wraps_flight_role_errors_and_rejects_raw_or_missing_reflection(self):
        states = {
            "Idle": {"engine": "Idle", "clip": "idle"},
            "Lift": {"clip": "lift", "loop": False},
            "Hover": {"clip": "hover", "loop": True},
            "Glide": {"clip": "glide", "loop": True},
            "Land": {"clip": "land", "loop": False},
        }
        roles = {"grounded": "Idle", "takeoff": "Lift", "hover": "Hover", "forward": "Glide", "touchdown": "Land"}

        bad_path = self._manual_recipe({
            "op": "graph", "name": "bad", "skeleton": "flier", "states": states,
            "flightRoles": dict(roles, hover="MissingState"),
        })
        with self.assertRaisesRegex(recipe.RecipeError, r"flightRoles\.hover.*no state"):
            recipe.Run(bad_path, TYPES).run()

        raw_path = self._manual_recipe({
            "op": "graph", "name": "raw", "skeleton": "flier", "raw": "missing.json", "flightRoles": roles,
        })
        with self.assertRaisesRegex(recipe.RecipeError, r"flightRoles require declared, cooked states"):
            recipe.Run(raw_path, TYPES).run()

        missing_refl = self._manual_recipe({
            "op": "graph", "name": "norefl", "skeleton": "flier", "states": states, "flightRoles": roles,
        })
        with self.assertRaisesRegex(recipe.RecipeError, r"game actor sequence reflection is required"):
            recipe.Run(missing_refl, TYPES).run()

        no_guid_states = dict(states, Run={"engine": "Run", "clip": "glide"})
        no_guid_path = self._manual_recipe({
            "op": "graph", "name": "noguid", "skeleton": "flier", "states": no_guid_states,
            "flightRoles": dict(roles, forward="Run"),
        })
        with self.assertRaisesRegex(recipe.RecipeError, r"flightRoles\.forward.*no GUID"):
            recipe.Run(no_guid_path, self._types_with_seq()).run()

    @staticmethod
    def _types_with_seq():
        class TypesWithSeq:
            def __init__(self, base):
                self._base = base

            def get(self, name):
                if name in (recipe.ACTOR_SEQUENCE, "keen::actor::SetAnimationEvent"):
                    return {"name": name}
                return self._base.get(name)

            def __getattr__(self, attr):
                return getattr(self._base, attr)

        return TypesWithSeq(TYPES)

    def test_flight_roles_emit_actor_sequences_and_graph_metadata(self):
        states = {
            "Idle": {"engine": "Idle", "clip": "idle"},
            "Lift": {"clip": "lift", "loop": False, "speed": 2},
            "Hover": {"clip": "hover", "loop": True},
            "Glide": {"clip": "glide", "loop": True},
            "Land": {"clip": "land", "loop": False},
        }
        roles = {"grounded": "Idle", "takeoff": "Lift", "hover": "Hover", "forward": "Glide", "touchdown": "Land"}
        path = self._manual_recipe({
            "op": "graph", "name": "bird", "skeleton": "flier", "states": states, "flightRoles": roles,
        })

        run = recipe.Run(path, self._types_with_seq())
        encoded_sequences = {}
        orig_encode = run.encode

        def encode(type_name, value):
            if type_name == recipe.ACTOR_SEQUENCE:
                encoded_sequences[value["subSequences"][0]["name"]] = value
                return json.dumps(value, sort_keys=True).encode()
            return orig_encode(type_name, value)

        run.encode = encode
        report = run.run(update_manifest=True)
        self.assertTrue(report["ok"])
        sidecar = json.loads((self.root / "assets/cooked/bird.graph.json").read_text())
        self.assertEqual(set(B.FLIGHT_ROLES), set(sidecar["flightRoles"]))
        self.assertNotIn("sequence", sidecar["flightRoles"]["grounded"])
        for role, loop in B.FLIGHT_ROLES.items():
            if role == "grounded":
                continue
            expected_seq = G.derive("flight-roles", "flight-sequence", f"bird.{role}")
            self.assertEqual(expected_seq, sidecar["flightRoles"][role]["sequence"])
            seq_doc = encoded_sequences[f"bird.{role}"]
            self.assertEqual(expected_seq, seq_doc["resourceId"])
            sub = seq_doc["subSequences"][0]
            self.assertEqual(loop, sub["loop"])
            event = sub["events"][0]["value"]
            self.assertEqual(sidecar["flightRoles"][role]["guid"], event["animationName"])
            self.assertEqual(role == "takeoff", event["usePureLveLocomotion"])
        # Lift has speed 2 on the same Idle clip as Land (speed 1), so its duration is half of Land's.
        lift_ns = encoded_sequences["bird.takeoff"]["subSequences"][0]["length"]["value"]
        land_ns = encoded_sequences["bird.touchdown"]["subSequences"][0]["length"]["value"]
        self.assertAlmostEqual(land_ns / 2, lift_ns, delta=2)


class Paperwing(unittest.TestCase):
    sample = Path(__file__).resolve().parents[3] / "mods/samples/Paperwing"

    def test_closed_panels_face_outwards_and_fit_declared_bounds(self):
        body = json.loads((self.sample / "blocks/paperwing.json").read_text())["bodies"]["paperwing-body"]
        mesh = gltf.read(self.sample / body["model"])
        self.assertEqual(4, len(mesh["primitives"]))
        for part in mesh["primitives"]:
            points = part["positions"]
            centre = [sum(axis) / len(axis) for axis in zip(*points)]
            for point in points:
                for value, lo, hi in zip(point, body["visualBounds"]["min"], body["visualBounds"]["max"]):
                    self.assertTrue(lo <= value <= hi)
            # Each primitive is convex. A CCW triangle's normal points away from its centre.
            indices = part["indices"]
            for start in range(0, len(indices), 3):
                a, b, c = [points[i] for i in indices[start:start+3]]
                u = [x-y for x, y in zip(b, a)]
                v = [x-y for x, y in zip(c, a)]
                normal = [u[i-2]*v[i-1] - u[i-1]*v[i-2] for i in range(3)]
                with self.subTest(panel=part["primitive"], triangle=start//3):
                    self.assertGreater(sum(n*(x-y) for n, x, y in zip(normal, a, centre)), 0)

    def test_wing_geometry_uses_the_animated_hinges_and_rest_bind(self):
        mesh = gltf.read(self.sample / "models/paperwing.gltf")
        skin, = mesh["skins"]
        self.assertEqual(6, len(skin["joints"]))
        for slot, node in enumerate(skin["joints"]):
            # The generated rig has translations only. Each inverse bind must undo its world transform.
            for i in range(3):
                self.assertAlmostEqual(-mesh["world"][node][i][3], skin["ibm"][slot][i][3], places=5)
        for index, joint in enumerate(("keel", "foil_l", "foil_r", "tail")):
            part = mesh["primitives"][index]
            expected = skin["joints"].index(mesh["node_names"].index(joint))
            self.assertEqual([[(expected, 1.0)]] * len(part["positions"]), part["influences"])

    def test_source_recipe_selects_both_model_and_animated_body(self):
        doc = json.loads((self.sample / "blocks/paperwing.json").read_text())
        self.assertEqual("false", doc["creatures"]["paperwing"]["ai"]["tune"]["Flying.flyAfterSpawn"])
        steps = recipe.load(self.sample / "assets/cook.json")["steps"]
        self.assertTrue(any(s["op"] == "model" and s["tool"] == "modelcook" for s in steps))
        graph = next(s for s in steps if s["op"] == "graph" and s["name"] == "paperwing-moves.paperwing-body")
        self.assertEqual("TakeOff", graph["flightRoles"]["takeoff"])

    def test_sample_uses_its_own_animated_wings_saddle_and_flight_graph(self):
        sample = self.sample
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            shutil.copyfile(sample / "make-paperwing.py", root / "make-paperwing.py")
            shutil.copytree(sample / "blocks", root / "blocks", ignore=shutil.ignore_patterns("models_*"))
            (root / "assets").mkdir()
            subprocess.run([sys.executable, "-I", str(root / "make-paperwing.py")], check=True)
            doc = json.loads((root / "models/paperwing.gltf").read_text())
            self.assertEqual(json.loads((sample / "models/paperwing.gltf").read_text()), doc)
            nodes = doc["nodes"]
            joints = {nodes[n]["name"] for n in doc["skins"][0]["joints"]}
            self.assertTrue({"foil_l", "foil_r", "saddle"} <= joints)
            clips = {clip["name"]: clip for clip in doc["animations"]}
            for key in ("takeoff", "hover", "forward", "touchdown"):
                moving = {nodes[c["target"]["node"]]["name"] for c in clips[key]["channels"]}
                self.assertTrue({"foil_l", "foil_r"} <= moving)
            self.assertTrue(any(c["target"] == {"node": 0, "path": "translation"}
                                for c in clips["takeoff"]["channels"]))
            graph = next(g for g in B.plan(root)["graphs"] if g["name"] == "paperwing-moves.paperwing-body")
            self.assertEqual("saddle", graph["slots"]["Generic00"])
            self.assertEqual("foil_l", graph["slots"]["Generic01"])
            self.assertEqual({"grounded": "Idle", "takeoff": "TakeOff", "hover": "Hover",
                              "forward": "Forward", "touchdown": "TouchDown"}, graph["flightRoles"])
