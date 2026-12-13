# SPDX-License-Identifier: MIT
import json
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

from test_animcook import make_golem
from anicook import blocks as B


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


class Paperwing(unittest.TestCase):
    def test_sample_uses_its_own_animated_wings_saddle_and_flight_graph(self):
        sample = Path(__file__).resolve().parents[3] / "mods/samples/Paperwing"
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
