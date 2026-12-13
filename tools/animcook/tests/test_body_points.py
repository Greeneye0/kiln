# SPDX-License-Identifier: MIT
import copy
import json
import tempfile
import unittest
import warnings
from pathlib import Path

from test_animcook import R, TYPES, make_golem
from anicook import blocks as B


class BodyPoints(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        (self.root / "blocks").mkdir()
        (self.root / "assets").mkdir()
        (self.root / "kiln.mod.json").write_text('{"id":"body-points"}')
        self.recipe = self.root / "assets/cook.json"
        self.recipe.write_text('{"format":1,"steps":[]}')
        make_golem.write(self.root / "first.gltf", as_gltf=True)
        make_golem.write(self.root / "second.gltf", as_gltf=True)
        second = self.root / "second.gltf"
        source = json.loads(second.read_text())
        next(node for node in source["nodes"] if node.get("name") == "head")["name"] = "crest"
        second.write_text(json.dumps(source))
        self.body = {"model": "first.gltf", "slots": {"Generic00": "head"},
                     "attachmentPoints": [{"name": "badge", "slot": "generic00", "offset": [0, 0, .2]}]}

    def blocks(self, body, second=None):
        doc = {"bodies": {"first": body}, "animations": {"first": {"clips": "first.gltf", "idle": "Idle"}}}
        if second is not None:
            doc["bodies"]["second"] = second
            doc["animations"]["second"] = {"clips": "second.gltf", "idle": "Idle"}
        (self.root / "blocks/bodies.json").write_text(json.dumps(doc))

    def test_two_source_rigs_cook_distinct_graph_identities_and_joint_mappings(self):
        second = dict(self.body, model="second.gltf", slots={"Generic01": "crest"},
                      attachmentPoints=[{"name": "badge", "slot": "Generic01"}])
        self.blocks(self.body, second)
        self.assertTrue(R.Run(self.recipe, TYPES).run(update_manifest=True)["ok"])
        cooked = self.root / "assets/cooked"
        first = json.loads((cooked / "first.first.graph.json").read_text())
        second = json.loads((cooked / "second.second.graph.json").read_text())
        self.assertNotEqual(first["skeleton"], second["skeleton"])
        self.assertEqual(first["slotJoints"], {"Generic00": "head"})
        self.assertGreater(first["jointCount"], first["slots"]["Generic00"])
        self.assertEqual(second["slotJoints"], {"Generic01": "crest"})

    def test_bad_point_data_is_rejected_before_the_cook_writes(self):
        for field, value, diagnostic in (
            ("slots", {"Generic00": "absent"}, "absent"),
            ("slots", {"Generic00": "head", "generic00": "crest"}, "duplicate slot"),
            ("slots", [], "at most 36 slot-to-joint"),
            ("slots", {}, "not declared in slots"),
            ("attachmentPoints", [{"name": "badge", "slot": "Generic20"}], "known attachment slot"),
            ("attachmentPoints", [{"name": "badge", "slot": "Generic00"}] * 2, "duplicate name"),
            ("attachmentPoints", [{"name": f"badge{i}", "slot": "Generic00"} for i in range(37)], "at most 36"),
            ("attachmentPoints", [{"name": "badge", "slot": "Generic00", "seat": {"radius": 1e-46, "height": 1}}], "positive radius"),
        ):
            with self.subTest(field=field, diagnostic=diagnostic):
                self.blocks(dict(self.body, **{field: value}))
                with self.assertRaisesRegex((B.BlocksError, R.RecipeError), diagnostic):
                    R.Run(self.recipe, TYPES).run(update_manifest=True)
                self.assertFalse((self.root / "assets/cooked").exists())

    def test_point_graph_cannot_be_shadowed_by_an_animation_with_the_same_name(self):
        self.blocks(self.body)
        path = self.root / "blocks/bodies.json"
        doc = json.loads(path.read_text())
        doc["animations"]["first.first"] = doc["animations"]["first"]
        path.write_text(json.dumps(doc))
        with self.assertRaisesRegex(B.BlocksError, r"first\.first.*attachmentPoints"):
            B.plan(self.root)
        self.assertFalse((self.root / "assets/cooked").exists())

    def test_raw_graph_cannot_claim_a_slot_the_cooker_will_ignore(self):
        self.blocks(self.body)
        step = {"op": "graph", "name": "first.first", "skeleton": "first", "slots": self.body["slots"]}
        for override in (dict(step, raw="raw.json"), dict(step, slots=["Generic00"])):
            with self.subTest(override=override), self.assertRaisesRegex(B.BlocksError, "attachmentPoints"):
                B.add_to({"steps": [override]}, self.recipe)

    def test_seat_clearance_includes_the_rounded_ends_of_the_capsule(self):
        body = {"model": "first.gltf", "slots": {"Root": "root"},
                "colliders": [{"shape": "capsule", "radius": .5, "height": 2}]}
        # Same radius, height and radial distance. Only the middle seat fits inside the rounded envelope.
        body["attachmentPoints"] = [
            {"name": name, "slot": "Root", "offset": [.25, y, 0], "seat": {"radius": .125, "height": 1}}
            for name, y in (("low", 0), ("middle", .5), ("high", 1))]
        self.blocks(body)
        with warnings.catch_warnings(record=True) as captured:
            warnings.simplefilter("always")
            B.plan(self.root)
        outside = [str(w.message) for w in captured if "outside the body" in str(w.message)]
        self.assertEqual(2, len(outside))
        self.assertIn("(low)", outside[0])
        self.assertIn("(high)", outside[1])

    def test_seat_warnings_use_rest_pose_and_authored_movement_collider(self):
        body = copy.deepcopy(self.body)
        body["slots"] = {"Root": "root"}
        body["colliders"] = [{"shape": "sphere", "radius": .5}, {"shape": "capsule", "radius": .5, "height": 2}]
        rider = {"radius": .2, "height": 1}
        body["attachmentPoints"] = [{"name": "inside", "slot": "Root", "offset": [0, 1, 0], "seat": rider},
                                    {"name": "outside", "slot": "Root", "offset": [0, 3, 0], "seat": rider}]
        self.blocks(body)
        with self.assertWarnsRegex(UserWarning, "inside.*intersects"):
            B.plan(self.root)
        body["attachmentPoints"].pop(0)
        self.blocks(body)
        with self.assertWarnsRegex(UserWarning, "outside.*outside the body"):
            B.plan(self.root)
