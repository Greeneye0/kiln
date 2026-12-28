# SPDX-License-Identifier: MIT
"""Looks that wear one model file in different ways (other materials, levels or slot): each has its own cooked model, and nothing a mod ships changes.

    python3 -m unittest discover -s tools/modelcook/tests -p test_two_looks.py
"""
import json
import os
import subprocess
import sys
import unittest
import uuid
from contextlib import contextmanager
from pathlib import Path
from unittest import mock

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

import test_material_cook as MC  # noqa: E402
import test_worn as TW  # noqa: E402
from cook import material as MB, recipe, steps, worn as W  # noqa: E402

HAT, NAMESPACE = "models/hat.gltf", uuid.UUID("6f6d2a44-53c1-5c52-9d51-0a3c6e1f2b77")
MATERIALS = {"red": {"kind": "metal"}, "blue": {"kind": "metal"}}


def look(material=None, **more):
    return dict({"model": HAT, "attach": "Head"}, **({"materials": {"*": material}} if material else {}), **more)


def cosmetics(**looks):
    return {"cosmetics": {n: {"name": n, "slot": "head", "look": v} for n, v in looks.items()}}


@contextmanager
def player():
    with mock.patch.object(steps, "game_target", lambda k, t, g: TW.target_with()), mock.patch.object(steps, "slot_joints", lambda k, t, g: {"Head": 2}), \
            mock.patch.object(steps, "global_scale_of", lambda k, t, g: 1.0):
        yield


class Base(MC.Base):
    def mod(self, name, looks, steps_=None, material="cloth"):
        """A mod's folder; with no steps_ it has no recipe."""
        root = Path(self.tmp.name) / name
        (root / "assets").mkdir(parents=True)
        (root / "models").mkdir()
        (root / "blocks").mkdir()
        (root / "kiln.mod.json").write_text('{ "id": "two-looks", "name": "x", "version": "1.0.0", "apiVersion": "0.2", "entryAssembly": "x.dll" }')
        TW.write_gltf(root / HAT, {}, material=material)
        TW.write_gltf(root / "models/hat1.gltf", {}, positions=[(x * .5, y, z) for x, y, z in TW.QUAD], material=material)
        TW.write_gltf(root / "models/cap.gltf", {}, positions=[(x, y * .5, z) for x, y, z in TW.QUAD], material=material)
        self.blocks(root, looks)
        if steps_ is not None:
            (root / "assets/cook.json").write_text(json.dumps({"format": 1, "steps": steps_}))
        return root

    def blocks(self, root, looks):
        (root / "blocks/m.json").write_text(json.dumps({"format": 1, "materials": MATERIALS, **looks}))

    def recipe_of(self, root):
        own = root / "assets/cook.json"
        return (own, None) if own.is_file() else recipe.looks_recipe(root)

    def cook(self, root, **kw):
        path, given = self.recipe_of(root)
        with player():
            r = recipe.run(path, self.kfc, TW.TYPES, update_manifest=True, given=given, **kw)
        self.assertTrue(r["ok"], json.dumps(r, indent=1)[:3000])
        self.assertFalse(recipe.needs_cook(path, given), "it would be cooked at every start")
        return r

    def server_cook(self, root):
        with mock.patch.object(recipe, "side_of", lambda k: "server"):
            return self.cook(root)

    def cooked(self, root, look_, name=HAT):
        """The side file of the model a look wears, found as Kiln.Blocks finds it: its own, else the file's."""
        at = root / "assets/cooked"
        for stem in (f"{W.stem_of(name)}-look-{W.look_key(look_)}", W.stem_of(name)):
            if (at / f"{stem}.model.json").is_file():
                return json.loads((at / f"{stem}.model.json").read_text())
        return None

    def own_list(self, root):
        f = root / "assets/cooked" / W.LOOKS_FILE
        return json.loads(f.read_text())["entries"] if f.is_file() else []

    def drawn_with(self, root, look_):
        return self.cooked(root, look_)["materials"]

    def block(self, name):
        return MB.block_guid("two-looks", name)


def shipped(root):
    """What a mod is: every file but its cooked ones."""
    return {f.relative_to(root).as_posix(): f.read_bytes() for f in root.rglob("*") if f.is_file() and "cooked" not in f.relative_to(root).parts}


def files(root):
    return {f.relative_to(root).as_posix(): f.read_bytes() for f in root.rglob("*") if f.is_file()}


class TwoLooks(Base):
    def test_each_look_has_its_own_materials(self):
        for name, steps_ in (("looks", None), ("recipe", [])):
            with self.subTest(name):
                root = self.mod(name, cosmetics(a=look("red"), b=look("blue"), c=look("red"), d=look("blue")), steps_)
                self.cook(root)
                made = [m for f in sorted((root / "assets/cooked").glob("*.model.json")) for m in json.loads(f.read_text())["materials"]]
                self.assertEqual(sorted(made), sorted([self.block("red"), self.block("blue")]), "one model for each of the two materials")
                self.assertEqual(self.drawn_with(root, look("red")), [self.block("red")])
                self.assertEqual(self.drawn_with(root, look("blue")), [self.block("blue")])

    def test_the_mesh_is_stored_once(self):
        root = self.mod("mesh", cosmetics(a=look("red"), b=look("blue")))
        made = {o["file"] for o in self.cook(root)["outputs"]}  # what the receipt lists: kiln.assets loads no other cooked file
        there = {f.relative_to(root / "assets").as_posix() for f in (root / "assets/cooked").iterdir() if "report" not in f.name}
        self.assertEqual(made, there)
        self.assertEqual([f.name for f in (root / "assets/cooked").glob("*.blob")], ["models_hat.blob"])
        (blue,) = self.own_list(root)
        self.assertEqual(blue["patch"][0]["blob"], "cooked/models_hat.blob")
        self.assertEqual(blue["guid"], self.cooked(root, look("blue"))["guid"])
        self.assertEqual(blue["sha256"], recipe.CP.file_sha256(root / "assets" / blue["file"]))
        key = W.look_key(look("blue"))
        self.assertEqual(blue["guid"], str(uuid.uuid5(NAMESPACE, f"two-looks:model:models/hat-look-{key}")))
        self.assertEqual(self.cooked(root, look("blue"))["name"], "models/hat", "an older launcher finds the glTF by it")

    def test_what_counts_as_another_look(self):
        lods = {"lods": ["models/hat1.gltf"], "pixelSizes": [0, 0.01]}
        for name, other, own in (
                ("same", look("red"), 0), ("attach", look("red", attach="Hips"), 1), ("lods", look("red", **lods), 1),
                ("sizes", look("red", pixelSizes=[0]), 1), ("materials left out", look(), 0), ("a name for its own", look(materials={"cloth": "red"}), 1)):
            with self.subTest(name), mock.patch.object(steps, "slot_joints", lambda k, t, g: {"Head": 2, "Hips": 1}):
                path = self.mod(f"counts-{name}".replace(" ", "-"), cosmetics(a=look("red"), b=other), material="cloth")
                others = []
                W.steps_from_blocks(path, others=others)
                self.assertEqual(len(others), own)

    def test_levels_of_their_own_make_a_mesh_of_their_own(self):
        far = look("red", lods=["models/hat1.gltf"], pixelSizes=[0, 0.01])
        root = self.mod("levels", cosmetics(a=look("red"), b=far, c=dict(far, materials={"*": "blue"})))
        self.cook(root)
        self.assertEqual(len(list((root / "assets/cooked").glob("*.blob"))), 2, "one mesh with the level, one without")
        named = {e["patch"][0]["blob"] for e in self.own_list(root)}
        self.assertEqual(len(self.own_list(root)), 2)
        self.assertEqual(len(named), 1)
        self.assertTrue((root / "assets" / named.pop()).is_file())

    def test_a_second_body_that_is_the_looks_own_file_is_no_other_look(self):
        root = self.mod("female", cosmetics(a=look("red", female=HAT, pixelSizes=[0]), b=look("red", female="models/cap.gltf")))
        self.cook(root)
        self.assertEqual(self.own_list(root), [])

    def test_a_shared_second_body(self):
        root = self.mod("second", cosmetics(a=look("red", female="models/cap.gltf"), b=dict(look("blue", female="models/cap.gltf"), model="models/hat1.gltf")))
        self.cook(root)
        self.assertEqual(self.cooked(root, look("red"), "models/cap.gltf")["materials"], [self.block("red")])
        self.assertEqual(self.cooked(root, look("blue"), "models/cap.gltf")["materials"], [self.block("blue")])
        self.assertEqual(len(self.own_list(root)), 1)

    def test_nothing_the_mod_ships_changes(self):
        """The mod's files are what the join check compares, and an older Kiln writes assets.json without a word of the second look."""
        for name, steps_ in (("looks", None), ("recipe", [])):
            with self.subTest(name):
                one, two = self.mod(f"one-{name}", cosmetics(a=look("red")), steps_), self.mod(f"two-{name}", cosmetics(a=look("red"), b=look("blue")), steps_)
                at_server = self.mod(f"server-{name}", cosmetics(a=look("red"), b=look("blue")), steps_)
                for root in (one, two):
                    self.cook(root)
                self.server_cook(at_server)
                self.assertEqual((one / "assets/assets.json").read_bytes(), (two / "assets/assets.json").read_bytes())
                self.assertEqual(shipped(two), shipped(at_server))
                self.assertFalse((at_server / "assets/cooked" / W.LOOKS_FILE).exists(), "a server draws nothing")
                a, b = files(one), files(two)
                own = {f for f in b if f not in a}
                self.assertEqual(len(own), 3, own)  # its .bin, its side file and the list
                same = [f for f in a if not f.startswith(("blocks/", "assets/cooked/modelcook", "assets/cooked/cook-report"))]
                self.assertTrue(any(f.endswith("models_hat.bin") for f in same))
                for f in same:
                    self.assertEqual(a[f], b[f], f)

    def test_a_mod_without_the_case_has_no_list(self):
        root = self.mod("without", cosmetics(a=look("red"), b=look("red"), c=dict(look("blue"), model="models/cap.gltf")))
        r = self.cook(root)
        self.assertFalse((root / "assets/cooked" / W.LOOKS_FILE).exists())
        self.assertFalse(any("look-" in f for f in files(root)))
        self.assertFalse(any("look" in s for s in r["steps"]))

    def test_the_recipes_own_step_wins(self):
        root = self.mod("wins", cosmetics(a=look("blue"), b=look("red")), [{"op": "worn", "model": HAT, "attach": "Head", "materials": {"*": "red"}}])
        self.cook(root)
        self.assertEqual(self.own_list(root), [])
        self.assertEqual(self.drawn_with(root, look("blue")), [self.block("red")])

    def test_two_steps_of_a_recipe(self):
        """Looks in code: the last step's model has the file's name, as it always had."""
        def step(material):
            return {"op": "worn", "model": HAT, "attach": "Head", "materials": {"*": material}}
        root, last = self.mod("steps", {}, [step("red"), step("blue")]), self.mod("last", {}, [step("blue")])
        for r in (root, last):
            self.cook(r)
        plain = json.loads((root / "assets/cooked/models_hat.model.json").read_text())
        self.assertEqual(plain["materials"], [self.block("blue")])
        self.assertEqual(self.drawn_with(root, look("red")), [self.block("red")])
        # Earlier cooks list the same resource once for each explicit step, even for an author.
        entries = json.loads((root / "assets/assets.json").read_text())["entries"]
        single = json.loads((last / "assets/assets.json").read_text())["entries"]
        self.assertEqual(entries, [*single, single[-1]])
        for f in ("assets/cooked/models_hat.bin", "assets/cooked/models_hat.blob", "assets/cooked/models_hat.model.json"):
            self.assertEqual((root / f).read_bytes(), (last / f).read_bytes(), f)

    def test_a_players_copy_of_a_recipe_with_two_steps_is_written_as_ever(self):
        """An older cook lists the model once per step; a player's copy that ships without entries gets the same file from this one."""
        def step(material):
            return {"op": "worn", "model": HAT, "attach": "Head", "materials": {"*": material}}
        texts = []
        for name, cook in (("player", self.cook), ("host", self.server_cook)):
            root = self.mod(name, {}, [step("red"), step("blue")])
            with mock.patch.object(recipe.CP, "installed", lambda p: True):
                cook(root)
            texts.append((root / "assets/assets.json").read_text())
        self.assertEqual(texts[0], texts[1])
        names = [(e["kind"], e["file"]) for e in json.loads(texts[0])["entries"]]
        self.assertEqual(names, [("blob", "cooked/models_hat.blob"), ("resource", "cooked/models_hat.bin"), ("resource", "cooked/models_hat.bin")])

    def test_a_look_that_cannot_be_cooked_stops_nothing(self):
        for name, bad in (("material", look("nowhere")), ("slot", look("red", attach="Tail"))):
            with self.subTest(name):
                root = self.mod(f"bad-{name}", cosmetics(a=look("red"), b=bad, c=look("blue")))
                r = self.cook(root)
                (said,) = [w for w in r["warnings"] if "cosmetics.b" in w]
                self.assertIn("cosmetics.a", said)
                self.assertIn(HAT, said)
                self.assertEqual(self.drawn_with(root, bad), [self.block("red")])
                self.assertEqual(self.drawn_with(root, look("blue")), [self.block("blue")])

    def test_omitted_fields_keep_the_first_looks_model(self):
        first = look("red", lods=["models/hat1.gltf"], pixelSizes=[0, 0.01])
        for i, later in enumerate((look(), {"model": HAT}, look(materials={}), look(materials=None))):
            root = self.mod(f"same-{i}", cosmetics(a=first, b=later))
            self.cook(root)
            self.assertEqual(self.own_list(root), [])
            self.assertEqual(self.drawn_with(root, later), [self.block("red")])
            self.assertNotIn("blocks/models_hat.materials.json", shipped(root))

    def test_only_the_field_that_differs_changes(self):
        first = look("red", lods=["models/hat1.gltf"], pixelSizes=[0, 0.01])
        blue = {"model": HAT, "materials": {"*": "blue"}}
        levels = {"model": HAT, "lods": ["models/cap.gltf"]}
        root = self.mod("partial", cosmetics(a=first, b=blue, c=levels))
        self.cook(root)
        self.assertEqual(len(self.own_list(root)), 2)
        self.assertEqual(self.drawn_with(root, blue), [self.block("blue")])
        self.assertEqual(self.drawn_with(root, levels), [self.block("red")])
        self.assertEqual(self.cooked(root, blue)["lods"], self.cooked(root, first)["lods"])
        self.assertEqual(self.cooked(root, levels)["attach"], "Head")
        self.assertNotIn("blocks/models_hat.materials.json", shipped(root))

    def test_what_an_earlier_cook_made_goes(self):
        for name, steps_ in (("looks", None), ("recipe", [])):
            with self.subTest(name):
                root = self.mod(f"gone-{name}", cosmetics(a=look("red"), b=look("blue")), steps_)
                self.cook(root)
                self.assertTrue(self.own_list(root))
                if steps_ is None:
                    (root / "assets/cook.json").write_text('{"format": 1, "steps": []}')  # the other report's name
                self.blocks(root, cosmetics(a=look("red")))
                self.cook(root)
                self.assertFalse([f for f in files(root) if "look-" in f or f.endswith(W.LOOKS_FILE)])

    def test_a_cook_from_before_is_still_good(self):
        """A server needs nothing of these looks, so what an older Kiln cooked there is not cooked again; a player's file list is judged by the launcher."""
        root = self.mod("before", cosmetics(a=look("red"), b=look("blue")))
        real = W.steps_from_blocks
        with mock.patch.object(W, "steps_from_blocks", lambda *a, others=None, **kw: real(*a, **kw)):
            self.server_cook(root)
        path, given = self.recipe_of(root)
        self.assertFalse(recipe.needs_cook(path, given))

    def test_an_older_client_cook_stays_current_until_a_source_changes(self):
        for name, steps_ in (("looks", None), ("recipe", [])):
            root = self.mod(f"old-{name}", cosmetics(a=look("red"), b=look("blue", lods=["models/hat1.gltf"])), steps_)
            real = W.steps_from_blocks
            with mock.patch.object(W, "steps_from_blocks", lambda *a, others=None, **kw: real(*a, **kw)):
                self.cook(root)
            path, given = self.recipe_of(root)
            self.assertFalse(recipe.needs_cook(path, given))
            self.blocks(root, cosmetics(a=look("red"), b=look("blue")))
            self.assertTrue(recipe.needs_cook(path, given))

    def test_server_never_plans_extra_models(self):
        root = self.mod("plain-server", cosmetics(a=look("red"), b=look("blue", lods=["models/hat1.gltf"])))
        with mock.patch.object(W, "look_key", side_effect=AssertionError("a server computed a look key")):
            report = self.server_cook(root)
        self.assertEqual(len(report["steps"]), 1)
        self.assertNotIn("../models/hat1.gltf", report["sources"])

    @mock.patch.dict(os.environ, {"KILN_COOK_RECEIPT": "1"})
    def test_the_client_receipt_follows_the_list_and_its_models(self):
        game = Path(self.kfc.path).parent
        (game / "kiln").mkdir(exist_ok=True)
        root = self.mod("receipt", cosmetics(a=look("red"), b=look("blue")))
        for extra in (True, False):
            if not extra:
                self.blocks(root, cosmetics(a=look("red")))
            self.cook(root)
            (stamp,) = game.joinpath(*recipe.CP.RECEIPTS).glob("*.json")
            made = json.loads(stamp.read_text())["files"]
            self.assertEqual(f"cooked/{W.LOOKS_FILE}" in made, extra)
            self.assertEqual(sum("-look-" in f for f in made), 2 if extra else 0)
            self.assertEqual(made, {f.relative_to(root / "assets").as_posix(): recipe.CP.file_sha256(f)
                                    for f in (root / "assets/cooked").rglob("*") if f.is_file()})

    def test_private_server_cook_skips_the_looks_and_stamps_only_its_report(self):
        import fakegame
        room = Path(self.tmp.name) / "closed"
        looks = cosmetics(a=look("red"), b=look("blue", lods=["models/hat1.gltf"]))
        root = self.mod("closed/work", looks, [])
        client = self.mod("open", looks, [])
        self.cook(client)
        fakegame.build(room / "game", "server", kiln_out=room / "out").close()
        (room / "game/kiln").mkdir()
        (room / "receipts").mkdir()
        keep = {k: v for k, v in os.environ.items() if not k.startswith("KILN_")}
        env = dict(keep, KILN_COOK_JOBS="1", KILN_COOK_PLAY="1", KILN_MODEL_CACHE="0", KILN_OUT=str(room / "out"), PYTHONUTF8="1",
                   KILN_SERVER_COOK="1", KILN_SERVER_GAME=str(room / "game"), KILN_SERVER_WORK=str(root), KILN_SERVER_MOD=str(room / "mod"),
                   KILN_SERVER_RECEIPTS=str(room / "receipts"), KILN_COOK_RECEIPT="1", KILN_COOK_REPLACED=str(room / "replaced"), KILN_COOK_PLACES=str(room / "places"))
        cmd = [sys.executable, "-B", "-I", "-X", "utf8", str(HERE.parent / "modelcook.py"), "--game", str(room / "game"), "recipe", str(root / "assets/cook.json"), "--update-manifest"]
        result = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", timeout=120, env=env)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual(shipped(root), shipped(client))
        report_path = root / "assets/cooked/cook-report.json"
        report = json.loads(report_path.read_text())
        (step,) = report["steps"]
        self.assertIn("skipped", step)
        self.assertNotIn("../models/hat1.gltf", report["sources"])
        self.assertEqual(list(report_path.parent.iterdir()), [report_path])
        (receipt,) = (room / "receipts").glob("*.json")
        stamp = json.loads(receipt.read_text())
        self.assertEqual(stamp["mod"], str(room / "mod"))
        self.assertEqual(stamp["files"], {"cooked/cook-report.json": recipe.CP.file_sha256(report_path)})

    def test_an_extra_uses_the_plain_models_gltf_blocks_once(self):
        root = self.mod("own-defaults", cosmetics(a=look(), b=look(materials={"other": "blue"})))
        with mock.patch.object(steps, "gltf_blocks", wraps=steps.gltf_blocks) as make:
            self.cook(root)
        self.assertEqual(len(self.own_list(root)), 1)
        self.assertEqual(self.drawn_with(root, look()), self.drawn_with(root, look(materials={"other": "blue"})))
        self.assertEqual(make.call_count, 1)

    def test_an_authors_look_field_cannot_turn_a_worn_step_into_an_extra(self):
        root = self.mod("field", {}, [dict(look("red"), op="worn", look="red")])
        self.cook(root)
        self.assertEqual(self.own_list(root), [])
        self.assertEqual(self.drawn_with(root, look("red")), [self.block("red")])

    def test_extra_looks_never_write_material_blocks_into_the_mod(self):
        for installed in (False, True):
            root = self.mod(f"partial-map-{installed}", cosmetics(a=look("red"), b=look(materials={"other": "blue"})))
            with mock.patch.object(recipe.CP, "installed", return_value=installed):
                r = self.cook(root)
            self.assertNotIn("blocks/models_hat.materials.json", shipped(root))
            self.assertIn("cosmetics.b", str(r.get("warnings")))
            self.assertFalse(self.own_list(root))

    def test_repeated_recipe_look_is_made_once(self):
        red, blue = (dict(look(m), op="worn") for m in ("red", "blue"))
        root = self.mod("repeat", {}, [blue, blue, red])
        self.cook(root)
        self.assertEqual(len(self.own_list(root)), 1)
        self.assertEqual(self.drawn_with(root, blue), [self.block("blue")])
        self.assertEqual(self.drawn_with(root, red), [self.block("red")])

    def test_existing_model_never_loses_its_name_to_an_extra_look(self):
        other = "models/hat-look-90f17e2b.gltf"
        root = self.mod("taken", cosmetics(a=look("red"), b=look("blue"), c=dict(look("red"), model=other)))
        TW.write_gltf(root / other, {}, material="cloth")
        report = self.cook(root)
        self.assertFalse(self.own_list(root))
        self.assertIn("cosmetics.b", str(report.get("warnings")))
        self.assertEqual(self.cooked(root, look("red"), other)["materials"], [self.block("red")])

    def test_different_draw_thresholds_do_not_share_a_key(self):
        first = look("red", lods=["models/hat1.gltf"], pixelSizes=[0, 0.0000011])
        second = dict(first, pixelSizes=[0, 0.0000012])
        root = self.mod("threshold", cosmetics(a=first, b=second))
        self.cook(root)
        self.assertNotEqual(W.look_key(first), W.look_key(second))
        self.assertNotEqual(self.cooked(root, first)["guid"], self.cooked(root, second)["guid"])

    def test_slashes_comments_null_and_material_precedence(self):
        root = self.mod("slash", cosmetics(a=look("red")))
        b = root / "blocks/m.json"
        text = json.dumps({"materials": MATERIALS, **cosmetics(z=look("red"), a={"model": "models\\hat.gltf", "lods": None,
                            "materials": {"*": "red", "cloth": "blue"}})})
        b.write_text("// z comes first\n" + text.replace('"cloth": "blue"', '"cloth": "red", "cloth": "blue"'))
        self.cook(root)
        self.assertEqual(self.drawn_with(root, {"materials": {"cloth": "blue", "*": "red"}}), [self.block("blue")])
        self.assertEqual(self.drawn_with(root, look("red")), [self.block("red")])

    def test_repeated_recipe_keeps_its_manifest_and_draws_each_mesh(self):
        blue = dict(look("blue", lods=["models/hat1.gltf"], pixelSizes=[0, 0.01]), op="worn")
        red = dict(look("red"), op="worn")
        root = self.mod("authored", {}, [blue, red])
        server = self.mod("dedicated", {}, [blue, red])
        self.cook(root)
        with mock.patch.object(W, "look_key", side_effect=AssertionError("a server computed a look key")):
            self.server_cook(server)
        self.assertEqual(shipped(root), shipped(server))
        entries = json.loads((root / "assets/assets.json").read_text())["entries"]
        self.assertEqual([e["kind"] for e in entries], ["blob", "resource", "resource"])
        (extra,) = self.own_list(root)
        self.assertNotEqual(extra["patch"][0]["blob"], "cooked/models_hat.blob")
        self.assertTrue((root / "assets" / extra["patch"][0]["blob"]).is_file())

    def test_extra_recipe_model_cannot_replace_an_ordinary_model(self):
        other = "models/hat-look-90f17e2b.gltf"
        steps_ = [dict(v, op="worn") for v in [dict(look("red"), model=other), look("blue"), look("red")]]
        root = self.mod("taken-recipe", {}, steps_)
        TW.write_gltf(root / other, {}, material="cloth")
        report = self.cook(root)
        self.assertFalse(self.own_list(root))
        self.assertIn("another model", str(report.get("warnings")))
        self.assertEqual(self.cooked(root, look("red"), other)["materials"], [self.block("red")])
        self.assertTrue((root / "assets/cooked/models_hat-look-90f17e2b.blob").is_file())

    def test_locked_list_is_retired_before_its_files(self):
        root = self.mod("locked", cosmetics(a=look("red"), b=look("blue", lods=["models/hat1.gltf"], pixelSizes=[0, 0.01])))
        self.cook(root)
        (entry,) = self.own_list(root)
        self.blocks(root, cosmetics(a=look("red")))
        unlink = Path.unlink

        def locked(path, *args, **kw):
            if path.name == W.LOOKS_FILE:
                raise PermissionError("list is open")
            return unlink(path, *args, **kw)

        with mock.patch.object(Path, "unlink", locked):
            self.cook(root)
        for e in self.own_list(root):
            self.assertTrue((root / "assets" / e["file"]).is_file())
            self.assertTrue((root / "assets" / e["patch"][0]["blob"]).is_file())
        self.assertFalse(self.own_list(root))  # may replace a locked list with an empty one
        self.assertFalse((root / "assets" / entry["file"]).exists())

    def test_a_list_that_cannot_be_replaced_keeps_its_files(self):
        root = self.mod("read-only-list", cosmetics(a=look("red"), b=look("blue", lods=["models/hat1.gltf"], pixelSizes=[0, 0.01])))
        self.cook(root)
        (entry,) = self.own_list(root)
        self.blocks(root, cosmetics(a=look("red")))
        unlink, write = Path.unlink, recipe.CP.write

        def refuse(fn):
            def locked(path, *args, **kw):
                if path.name == W.LOOKS_FILE:
                    raise PermissionError("list is open")
                return fn(path, *args, **kw)
            return locked

        with mock.patch.object(Path, "unlink", refuse(unlink)), mock.patch.object(recipe.CP, "write", refuse(write)):
            report = self.cook(root)
        self.assertIn(W.LOOKS_FILE, str(report.get("warnings")))
        self.assertEqual(self.own_list(root), [entry])
        self.assertFalse((root / "assets" / entry["file"]).with_suffix(".model.json").exists())
        self.assertTrue((root / "assets" / entry["file"]).is_file())
        self.assertTrue((root / "assets" / entry["patch"][0]["blob"]).is_file())

    def test_an_extra_respects_windows_file_names(self):
        other = "models/Hat-look-90f17e2b.gltf"
        root = self.mod("case", cosmetics(a=look("red"), b=look("blue"), c=dict(look("red"), model=other)))
        TW.write_gltf(root / other, {}, material="cloth")
        report = self.cook(root)
        self.assertFalse(self.own_list(root))
        self.assertIn("cosmetics.b", str(report.get("warnings")))

    def test_readers_find_extra_models_when_recipe_writes_to_a_subfolder(self):
        root = self.mod("subfolder", cosmetics(a=look("red"), b=look("blue")), [])
        (root / "assets/cook.json").write_text(json.dumps({"format": 1, "out": "cooked/wear", "steps": []}))
        report = self.cook(root)
        (entry,) = self.own_list(root)
        self.assertEqual(entry["patch"][0]["blob"], "cooked/wear/models_hat.blob")
        self.assertEqual(self.cooked(root, look("blue"))["guid"], entry["guid"])
        self.assertTrue((root / "assets" / entry["file"]).is_file())
        self.assertIn("cooked/looks.v1.json", [e["file"] for e in report["outputs"]])
        self.blocks(root, cosmetics(a=look("red")))
        self.cook(root)
        self.assertFalse([f for f in files(root) if "look-" in f or f.endswith(W.LOOKS_FILE)])
        self.assertTrue((root / "assets/cooked/wear/models_hat.bin").is_file())

    def test_the_key(self):
        """Kiln.Blocks (OwnLooksTests.cs) and the launcher (modded_looks.rs) work out the same."""
        for said, key in KEYS:
            with self.subTest(key):
                self.assertEqual(W.look_key(said), key)


KEYS = [
    (look("red"), "6ed0ede2"), (look("blue"), "90f17e2b"), ({"model": HAT}, "92d3006d"),
    ({"model": HAT, "attach": "Hips", "lods": ["models\\hat1.gltf", "models/hat2.gltf"], "pixelSizes": [0.01, 0.0000025, 3], "materials": {"b": "x", "a": "y", "*": "z", "\u00e9": "w", "\U0001f600": "v", "\uffee": "u"}}, "a1266550"),
]


if __name__ == "__main__":
    unittest.main()
