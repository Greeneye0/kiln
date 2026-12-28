# SPDX-License-Identifier: MIT
"""Models of placed things in blocks/*.json -> model steps (cook/placed.py). Offline, no game files.

    python3 -m unittest discover -s tools/modelcook/tests -p 'test_placed.py' -v
"""
import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "kfc"))
from cook import placed as PL  # noqa: E402
from cook import recipe as R  # noqa: E402
from kfc import modjson as J  # noqa: E402


class Placed(unittest.TestCase):
    def test_model_steps_read_each_block_once_per_recipe(self):
        with tempfile.TemporaryDirectory() as t:
            d = Path(t)
            (d / "blocks").mkdir()
            for f in ("hat.glb", "table.glb"):
                (d / f).touch()
            first = d / "blocks/a.json"
            first.write_text(json.dumps({
                "wornLooks": {"hat": {"model": "hat.glb"}},
                "boneSets": {"rig": {"model": "hat.glb"}},
                "boneClips": {"move": {"gltf": "hat.glb"}},
                "props": {"table": {"visual": "oak"}},
                "bodyRegions": {"top": {"of": "head", "bone": "Head"}},
            }))
            (d / "blocks/b.json").write_text("[]")
            (d / "blocks/c.json").write_text("{")
            last = d / "blocks/d.JSON"
            last.write_text(json.dumps({"looks": {"oak": {"model": "table.glb"}}}))
            path, doc = R.looks_recipe(d)
            # The animation tool reads its own sections separately.
            with mock.patch.object(R, "_creature_blocks", lambda doc, path: doc), mock.patch.object(J, "read", wraps=J.read) as read:
                steps = R.load(path, doc)["steps"]
                self.assertEqual([s["op"] for s in steps], ["worn", "boneSet", "boneClip", "model", "region"])
                self.assertEqual(steps[3]["placed"], "table.glb")
                self.assertEqual([call.args[0] for call in read.call_args_list], J.files(d / "blocks"))
                last.write_text("{}")
                self.assertNotIn("model", [s["op"] for s in R.load(path, doc)["steps"]])

    def test_a_conflicting_look_still_fails_before_a_later_unreadable_file(self):
        with tempfile.TemporaryDirectory() as t:
            d = Path(t)
            (d / "blocks").mkdir()
            (d / "hat.glb").touch()
            for name in ("a", "b", "c"):
                (d / f"blocks/{name}.json").touch()
            def block(path):
                if path.stem == "c":
                    raise PermissionError(path)
                return {"wornLooks": {"hat": {"model": "hat.glb", "bones": path.stem}}}
            with mock.patch.object(J, "read", block):
                with self.assertRaisesRegex(R.RecipeError, "one file is cooked on one skeleton"):
                    R.load(*R.looks_recipe(d))
                (d / "blocks/b.json").unlink()
                with self.assertRaises(PermissionError):
                    R.load(*R.looks_recipe(d))

    def test_steps(self):
        with tempfile.TemporaryDirectory() as t:
            d = Path(t)
            (d / "blocks").mkdir()
            (d / "models").mkdir()
            for f in ("lamp.glb", "bench.gltf"):
                (d / "models" / f).write_bytes(b"glTF")
            (d / "blocks" / "a.json").write_text(json.dumps({
                "looks": {"bench-look": {"model": "models/bench.gltf"}},
                "props": {"lamp": {"name": "Lamp", "visual": {"model": "models/lamp.glb"}}, "lamp2": {"name": "Lamp", "visual": {"model": "models/lamp.glb"}},
                          "vase": {"name": "Vase", "visual": {"like": "Prop_Decoration_T2_Vase_Clay_01"}}, "gone": {"name": "x", "visual": {"model": "models/none.glb"}}},
                "seats": {"bench": {"name": "Bench", "visual": "bench-look"}},
            }))
            steps = PL.steps_from_blocks(d, d / "assets")
            self.assertEqual([s["placed"] for s in steps], ["models/lamp.glb", "models/bench.gltf"], "each file once; a missing one is the block loader's to name")
            self.assertEqual(steps[0]["gltf"], str(Path("../models/lamp.glb")))
            self.assertEqual((steps[0]["op"], steps[0]["mode"], steps[0]["materials"], steps[0]["name"], steps[0]["stem"]), ("model", "new", "gltf", "models/lamp", "models_lamp"))
            self.assertEqual(steps[0]["tool"], "modelcook", "mixed recipes must dispatch these steps to modelcook")

    def test_a_container_s_looks_are_cooked_too(self):
        with tempfile.TemporaryDirectory() as t:
            d = Path(t)
            for folder in ("blocks", "models"):
                (d / folder).mkdir()
            for f in ("empty.glb", "full.glb"):
                (d / "models" / f).write_bytes(b"glTF")
            (d / "blocks" / "a.json").write_text(json.dumps({"containers": {
                "shelf": {"name": "Shelf", "visual": {"model": "models/empty.glb"}, "looks": [{"model": "models/full.glb", "fullAtLeast": 0.5}, {"model": "item:Bread"}, {"model": "models/empty.glb"}, 7]},
                "crate": {"name": "Crate", "looks": "nonsense"}}}))
            self.assertEqual(PL.files_from_blocks(d), ["models/empty.glb", "models/full.glb"])

    def test_files_the_game_reads_are_read_here_too(self):
        """Kiln.Blocks takes a byte order mark (Windows editors write one) and any case of the extension: a prop in such a file must not go uncooked."""
        for name, mark in (("a.json", b"\xef\xbb\xbf"), ("A.JSON", b"")):
            with self.subTest(name=name, mark=mark), tempfile.TemporaryDirectory() as t:
                d = Path(t)
                for folder in ("blocks", "models"):
                    (d / folder).mkdir()
                (d / "models/lamp.glb").write_bytes(b"glTF")
                (d / "blocks" / name).write_bytes(mark + b'{ "props": { "lamp": { "visual": { "model": "models/lamp.glb" } } } }')
                self.assertEqual(PL.files_from_blocks(d), ["models/lamp.glb"])

    def test_malformed_sections_do_not_break_model_discovery(self):
        with tempfile.TemporaryDirectory() as t:
            d = Path(t)
            (d / "blocks").mkdir()
            for i, value in enumerate([[], 42, {"looks": []}, {"props": ["bad"]}]):
                (d / "blocks" / f"{i}.json").write_text(json.dumps(value))
            self.assertEqual(PL.files_from_blocks(d), [])

    def test_placed_models_are_cooked_even_when_the_recipe_defaults_to_soundcook(self):
        with tempfile.TemporaryDirectory() as t:
            d = Path(t)
            for folder in ("blocks", "models", "assets"):
                (d / folder).mkdir()
            (d / "models/lamp.glb").write_bytes(b"glTF")
            (d / "blocks/p.json").write_text(json.dumps({"props": {"lamp": {"visual": {"model": "models/lamp.glb"}}}}))
            p = d / "assets/cook.json"
            p.write_text(json.dumps({"format": 1, "tool": "soundcook", "steps": []}))
            self.assertEqual([st["placed"] for _, st in R.own_steps(R.load(p))], ["models/lamp.glb"])

    def test_npc_roster_preview_model_gltf_is_discovered(self):
        with tempfile.TemporaryDirectory() as t:
            d = Path(t)
            for folder in ("blocks", "models"):
                (d / folder).mkdir()
            (d / "models/baker_preview.glb").write_bytes(b"glTF")
            (d / "blocks/n.json").write_text(json.dumps({
                "npcs": {
                    "baker": {"name": "Bram", "body": "fisher", "roster": {"ownWorkshop": True, "previewModel": "models/baker_preview.glb"}},
                    "smith": {"name": "Orin", "body": "fisher", "roster": {"previewModel": "item:NPC_Townsfolk_Male_Villager_01_Blacksmith"}},
                    "guided": {"name": "Nora", "body": "fisher", "roster": {"previewModel": "12345678-1234-4123-8123-123456789abc"}},
                }
            }))
            self.assertEqual(PL.files_from_blocks(d), ["models/baker_preview.glb"])


if __name__ == "__main__":
    unittest.main()
