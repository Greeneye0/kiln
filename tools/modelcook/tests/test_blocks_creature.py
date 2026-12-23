"""`modelcook.py looks` for a mod whose blocks/*.json hold a body or an animation with files and that has no recipe to cook them:
it writes the recipe (or says why it cannot), so one `kiln cook` cooks a creature. No game: the animation cook is a stand-in."""
import contextlib
import io
import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))
import modelcook  # noqa: E402

ANIMATION = {"format": 1, "animations": {"golem-moves": {"clips": "models/golem.glb", "idle": "Idle"}}}


class Creature(unittest.TestCase):
    def mod(self, recipe=None, blocks=ANIMATION):
        root = Path(tempfile.mkdtemp())
        self.addCleanup(__import__("shutil").rmtree, root, True)
        (root / "blocks").mkdir()
        (root / "models").mkdir()
        (root / "models" / "golem.glb").write_bytes(b"glTF")  # the blocks count a file that is there
        (root / "kiln.mod.json").write_text('{ "id": "golem-mod" }')
        (root / "blocks" / "golem.json").write_text(json.dumps(blocks))
        if recipe is not None:
            (root / "assets").mkdir()
            (root / "assets" / "cook.json").write_text(json.dumps(recipe))
        return root

    def looks(self, root, *more):
        ran, out = [], io.StringIO()
        with mock.patch("subprocess.run", lambda cmd, **k: ran.append(cmd) or mock.Mock(returncode=0)), contextlib.redirect_stdout(out):
            code = modelcook.main(["--game", str(root), "looks", str(root), *more])
        return code, out.getvalue(), ran

    def written(self, root):
        return json.loads((root / "assets" / "cook.json").read_text())

    def test_the_cook_names_a_file_the_blocks_name_and_the_mod_lacks(self):
        root = self.mod(blocks={"format": 1, "animations": {"golem-moves": {"clips": "models/gone.glb", "idle": "Idle"}},
                                "bodies": {"golem-body": {"model": "models/lost.glb"}}})
        with self.assertWarns(UserWarning) as said:
            modelcook.B.plan(root)
        self.assertEqual(sorted(str(w.message).split(" is not a file")[0].split(": ", 2)[-1] for w in said.warnings), ["models/gone.glb", "models/lost.glb"])

    def test_check_says_a_cook_is_needed_and_writes_nothing(self):
        root = self.mod()
        code, said, ran = self.looks(root, "--check")
        self.assertEqual((code, ran), (1, []), said)
        self.assertIn("cook needed", said)
        self.assertFalse((root / "assets" / "cook.json").exists())

    def test_a_cook_writes_the_recipe_and_cooks_it(self):
        root = self.mod()
        code, said, ran = self.looks(root, "--update-manifest")
        self.assertEqual(code, 0, said)
        self.assertEqual(self.written(root), {"format": 1, "tool": "animcook", "out": "cooked", "steps": []})
        (cmd,) = ran
        self.assertTrue(cmd[1].endswith("animcook.py") or cmd[2].endswith("animcook.py"), cmd)
        self.assertEqual(cmd[-3:], ["recipe", str(root / "assets" / "cook.json"), "--update-manifest"])
        self.assertIn("written", said)

    def test_a_players_or_servers_copy_gets_no_recipe(self):
        """The mod's own files are its identity: written on one side only, the server and its players would have different mods."""
        project = self.mod()
        game = Path(tempfile.mkdtemp())
        self.addCleanup(__import__("shutil").rmtree, game, True)
        (game / "enshrouded_server.exe").write_bytes(b"")
        copies = {"a server's folder": game / "kiln/mods/golem-mod", "a package": game / "elsewhere/golem-mod/.kiln-content/0a1b"}
        for what, copy in copies.items():
            __import__("shutil").copytree(project, copy)
            with self.subTest(what):
                code, said, ran = self.looks(copy, "--update-manifest")
                self.assertEqual((code, ran), (0, []), said)
                self.assertIn("only its author can add one", said)
                self.assertFalse((copy / "assets/cook.json").exists())
        with self.subTest("the launcher's cook"), mock.patch.dict("os.environ", {"KILN_COOK_REPLACED": str(game)}):
            code, said, ran = self.looks(project, "--update-manifest")
            self.assertEqual((code, ran), (0, []), said)
            self.assertFalse((project / "assets/cook.json").exists())

    def test_a_recipe_that_does_not_read_stops_nothing_here(self):
        root = self.mod()
        (root / "impact").mkdir()
        (root / "impact" / "cook.json").write_text('{ "tool": "impact", // mine\n }')
        code, said, ran = self.looks(root)
        self.assertEqual((code, len(ran)), (0, 1), said)

    def test_no_recipe_is_written_through_a_link(self):
        root = self.mod()  # a link out of the mod is no case: the cook finds no mod above where it leads, and nothing is written either
        elsewhere = root / "art"
        elsewhere.mkdir()
        (root / "assets").symlink_to(elsewhere)
        with contextlib.redirect_stderr(io.StringIO()) as why:
            code, _, ran = self.looks(root)
        self.assertEqual((code, ran, list(elsewhere.iterdir())), (2, [], []))
        self.assertIn("is a link", why.getvalue())

    def test_the_sound_blocks_recipe_becomes_the_creatures_too(self):
        cue = {"op": "cue", "name": "neigh"}
        root = self.mod({"format": 1, "tool": "soundcook", "out": "cooked", "guidNamespace": "n", "blockSounds": ["cue:neigh"], "steps": [cue]})
        code, said, ran = self.looks(root)
        self.assertEqual((code, len(ran)), (0, 1), said)
        self.assertEqual(self.written(root), {"format": 1, "tool": "animcook", "out": "cooked", "guidNamespace": "n",
                                              "blockSounds": ["cue:neigh"], "steps": [{"tool": "soundcook", **cue}]})

    def test_a_recipe_of_the_modders_own_is_left_and_the_cook_says_why(self):
        theirs = {"format": 1, "tool": "soundcook", "out": "cooked", "guidNamespace": "n", "steps": [{"op": "cue", "name": "own"}]}
        root = self.mod(theirs)
        code, said, ran = self.looks(root)
        self.assertEqual((code, ran), (1, []), said)
        self.assertIn('"tool": "animcook"', said)
        self.assertEqual(self.written(root), theirs)

    def test_a_recipe_that_already_runs_the_animation_cook_is_left(self):
        theirs = {"format": 1, "tool": "animcook", "steps": []}
        root = self.mod(theirs)
        code, said, ran = self.looks(root)
        self.assertEqual((code, ran), (0, []), said)
        self.assertIn("no looks", said)
        self.assertEqual(self.written(root), theirs)

    def test_a_body_the_recipe_has_a_model_step_for_is_not_cooked_again(self):
        """The recipe's own tool is the animation cook, which runs modelcook for the step: the looks run after it made the
        body's model again with the glTF's materials and wrote blocks/models_golem.materials.json, and the package was no longer whole."""
        blocks = {"format": 1, "bodies": {"golem-body": {"model": "models/golem.glb"}}}
        step = {"tool": "modelcook", "op": "model", "gltf": "../models/golem.glb", "name": "models/golem", "stem": "models_golem", "materialMap": {"Skin": "golem.skin"}}
        for tool in ("animcook", "soundcook"):
            theirs = {"format": 1, "tool": tool, "steps": [step, {"tool": "animcook", "op": "skeleton", "name": "golem", "gltf": "../models/golem.glb"}]}
            root = self.mod(theirs, blocks)
            before = sorted(p.relative_to(root) for p in root.rglob("*"))
            for more in (["--check"], ["--update-manifest"]):
                with self.subTest(tool=tool, more=more), mock.patch.object(modelcook.recipe, "run") as cooked:
                    code, said, ran = self.looks(root, *more)
                    self.assertEqual((code, ran, cooked.called), (0, [], False), said)
                    self.assertIn("no looks", said)
            self.assertEqual(sorted(p.relative_to(root) for p in root.rglob("*")), before)

    def test_a_body_no_step_names_still_gets_its_looks(self):
        root = self.mod({"format": 1, "tool": "animcook", "steps": []}, {"format": 1, "bodies": {"golem-body": {"model": "models/golem.glb"}}})
        with mock.patch.object(modelcook.recipe, "needs_cook", return_value=True):
            code, said, ran = self.looks(root, "--check")
        self.assertEqual((code, ran), (1, []), said)
        self.assertIn("cook needed", said)


if __name__ == "__main__":
    unittest.main()
