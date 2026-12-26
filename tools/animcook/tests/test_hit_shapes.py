# SPDX-License-Identifier: MIT
import json
import tempfile
import unittest
from pathlib import Path

from test_animcook import R, TYPES, make_golem
from anicook import blocks as B


class HitShapesCook(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        (self.root / "blocks").mkdir()
        (self.root / "assets").mkdir()
        (self.root / "kiln.mod.json").write_text('{"id":"hit-shapes-cook"}')
        self.recipe = self.root / "assets/cook.json"
        self.recipe.write_text('{"format":1,"steps":[]}')
        make_golem.write(self.root / "golem.gltf", as_gltf=True)

    def write_blocks(self, body):
        doc = {
            "bodies": {"golem": body},
            "animations": {"golem": {"clips": "golem.gltf", "idle": "Idle"}},
        }
        (self.root / "blocks/bodies.json").write_text(json.dumps(doc))

    def test_cook_emits_joints_and_joint_rest_with_zero_slots_needed(self):
        # 26 shapes across joints (multiple shapes per joint, boxes + capsules + spheres), 0 attachment slots!
        shapes = [
            {"joint": "head", "shape": "box", "center": [0, 0.1, 0], "halfSize": [0.25, 0.25, 0.25], "name": "head", "damageFactor": 2.0},
            {"joint": "head", "shape": "sphere", "center": [0, 0.3, 0], "radius": 0.15, "name": "crest", "damageFactor": 1.5},
            {"joint": "hand_r", "shape": "capsule", "radius": 0.12, "halfLength": 0.3, "name": "claw_R", "damageFactor": 0.0, "enabled": False},
        ] + [
            {"joint": "root", "shape": "box", "center": [0, i * 0.05, 0], "halfSize": [0.2, 0.1, 0.2], "name": "shell", "damageFactor": 0.25}
            for i in range(23)
        ]
        self.write_blocks({"model": "golem.gltf", "hitShapes": shapes})
        self.assertTrue(R.Run(self.recipe, TYPES).run(update_manifest=True)["ok"])
        cooked = json.loads((self.root / "assets/cooked/golem.graph.json").read_text())
        self.assertEqual(cooked["slots"], {})
        self.assertIn("head", cooked["joints"])
        self.assertIn("hand_r", cooked["joints"])
        self.assertEqual(len(cooked["joints"]), cooked["jointCount"])
        self.assertEqual(len(cooked["jointRest"]), cooked["jointCount"])
        for pos, rot in cooked["jointRest"]:
            self.assertEqual(len(pos), 3)
            self.assertEqual(len(rot), 4)

    def test_bad_hit_shapes_rejected_before_cook_writes(self):
        cases = [
            ([{"joint": "no_such_joint", "shape": "box", "halfSize": [0.2, 0.2, 0.2]}], "absent from the model skeleton"),
            ([{"joint": "head", "shape": "pyramid", "halfSize": [0.2, 0.2, 0.2]}], "expected 'box', 'capsule' or 'sphere'"),
            ([{"joint": "head", "shape": "box"}], "halfSize"),
            ([{"joint": "head", "shape": "box", "halfSize": [0.2, 0, 0.2]}], "positive half-extents"),
            ([{"joint": "head", "shape": "capsule", "radius": 0.2, "halfLength": -0.1}], "non-negative half-length"),
            ([{"joint": "head", "shape": "sphere", "radius": 0.2, "halfLength": 0.1}], "only for capsule"),
            ([{"joint": "head", "shape": "box", "halfSize": [0.2, 0.2, 0.2], "orientation": [0, 0, 0, 0]}], "non-zero quaternion"),
            ([{"joint": "head", "shape": "box", "halfSize": [0.2, 0.2, 0.2], "damageFactor": -1}], "non-negative"),
            ([{"joint": "head", "shape": "box", "halfSize": [0.2, 0.2, 0.2], "damageFactor": None}], "non-negative"),
            ([{"joint": "head", "shape": "box", "halfSize": [0.2, 0.2, 0.2], "damageFactor": "2"}], "non-negative"),
            ([{"joint": "head", "shape": "box", "halfSize": [0.2, 0.2, 0.2], "name": "a" * 64}], "up to 63 bytes"),
            ([{"joint": "head", "shape": "box", "halfSize": [0.2, 0.2, 0.2], "enabled": "yes"}], "boolean"),
            ([{"joint": "head", "shape": "box", "halfSize": [0.2, 0.2, 0.2], "enabled": None}], "boolean"),
        ]
        for shapes, msg in cases:
            with self.subTest(msg=msg):
                self.write_blocks({"model": "golem.gltf", "hitShapes": shapes})
                with self.assertRaisesRegex((B.BlocksError, R.RecipeError), msg):
                    R.Run(self.recipe, TYPES).run(update_manifest=True)
                self.assertFalse((self.root / "assets/cooked").exists())
