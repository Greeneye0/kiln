# SPDX-License-Identifier: MIT
import json
import tempfile
import unittest
from pathlib import Path

from test_animcook import make_golem
from anicook import blocks as B


class SpeedGaits(unittest.TestCase):
    def test_gait_cannot_name_a_blank_state_even_when_the_graph_declares_it(self):
        for name in ("", "   "):
            gait = {"state": name, "enterAt": 1, "leaveBelow": .5}
            with self.subTest(name=name), self.assertRaisesRegex(B.BlocksError, "state"):
                B._speed_gaits([gait], {name}, "run")

    def test_thresholds_must_remain_finite_and_ordered_as_runtime_doubles(self):
        walk = {"state": "Walk", "enterAt": 2**53, "leaveBelow": 1}
        trot = {"state": "Trot", "enterAt": 2**53 + 1, "leaveBelow": 2}
        for bad, field in ((trot, "enterAt"), (dict(trot, enterAt=10**350), "enterAt"),
                           (dict(trot, enterAt=2**54, leaveBelow=2**54 - 1), "leaveBelow")):
            with self.subTest(field=field, bad=bad), self.assertRaisesRegex(B.BlocksError, field):
                B._speed_gaits([walk, bad], {"Walk", "Trot"}, "run")

    def test_only_states_of_the_authored_graph_can_be_selected(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "blocks").mkdir()
            make_golem.write(root / "rig.glb")
            anim = {"clips": "rig.glb", "idle": "Idle", "walk": "Step", "states": {"trot": "Step"}}
            path = root / "blocks/gaits.json"

            def write(gaits):
                path.write_text(json.dumps({"animations": {"rig": dict(anim, gaits=gaits)}}))

            walk = {"state": "Walk", "enterAt": 1, "leaveBelow": .7}
            trot = {"state": "trot", "enterAt": 2.5, "leaveBelow": 2}
            write([walk, trot])
            self.assertEqual({"Walk", "trot"}, B.plan(root)["graphs"][0]["states"].keys() & {"Walk", "trot"})
            recipe = {"steps": [{"op": "graph", "name": "rig", "skeleton": "rig", "states": {"Idle": {}}}]}
            with self.assertRaisesRegex(B.BlocksError, "gaits require.*Walk"):
                B.add_to(recipe, root / "assets/cook.json")
            step = recipe["steps"][0]
            for override in (dict(step, raw="raw.json", states={"Idle": {}, "Walk": {}, "trot": {}}),
                             dict(step, states=["Idle", "Walk", "trot"])):
                with self.subTest(override=override), self.assertRaisesRegex(B.BlocksError, "gaits"):
                    B.add_to({"steps": [override]}, root / "assets/cook.json")
            for bad, field in ((dict(trot, state="misspelled"), "state"), (dict(trot, enterAt=1), "enterAt"),
                               (dict(trot, leaveBelow=.5), "leaveBelow"), (dict(trot, state="Walk"), "state")):
                write([walk, bad])
                with self.subTest(field=field, bad=bad), self.assertRaisesRegex(B.BlocksError, rf"gaits\[1\]\.{field}"):
                    B.plan(root)
