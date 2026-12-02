# SPDX-License-Identifier: MIT
import json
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
