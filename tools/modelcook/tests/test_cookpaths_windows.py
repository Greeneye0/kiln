# SPDX-License-Identifier: MIT
"""Package cooks under the default-length Steam path. Only writes inside a temporary directory."""
import errno
import hashlib
import json
import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

TOOLS = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(TOOLS / "modelcook"))
from cook import cookpaths as CP  # noqa: E402


class PackagePaths(unittest.TestCase):
    def test_ledger_material_in_default_steam_folder(self):
        length = len(r"C:\Program Files (x86)\Steam\steamapps\common\Enshrouded")
        self.assertEqual(length, 56)
        with tempfile.TemporaryDirectory() as d:
            base = Path(d).absolute()
            game = base / ("g" * max(1, length - len(str(base)) - 1))
            mod = game / "kiln/data/kiln-storage-terminal/.kiln-content" / ("a" * 64)
            recipe = mod / "assets/cook.json"
            recipe.parent.mkdir(parents=True)
            recipe.write_text("{}")
            image = recipe.parent / "cooked/materials/flamebound-ledger/Ember-stained_slate_albedo.png"
            target = CP.cooked(recipe, image, "texture")
            old_tmp = target.with_name(f".{target.name}.0123456789ab.cook-tmp")
            self.assertEqual(len(str(target)) - len(str(game)) + length, 240)
            self.assertEqual(len(str(old_tmp)) - len(str(game)) + length, 263)
            real_open = os.open
            created = []

            def open_temp(path, flags, mode):
                # Emulate legacy MAX_PATH even on runners with long paths enabled.
                if len(path.name) + len(str(old_tmp)) - len(old_tmp.name) - len(str(game)) + length >= 260:
                    raise FileNotFoundError(errno.ENOENT, "temporary filename too long", str(path))
                self.assertEqual(path.parent, target.parent)
                self.assertTrue(flags & os.O_EXCL)
                created.append(path.name)
                return real_open(path, flags, mode)

            with mock.patch.object(os, "open", open_temp):
                self.assertEqual(CP.write(target, b"old"), target)
                self.assertEqual(CP.write(target, b"new"), target)
            self.assertEqual(target.read_bytes(), b"new")
            self.assertEqual(len(set(created)), 2)
            self.assertTrue(all(target.name not in name for name in created))
            self.assertEqual(list(target.parent.iterdir()), [target])

    def test_near_component_limit_and_cleanup_after_failed_replace(self):
        with tempfile.TemporaryDirectory() as d:
            path = Path(d) / ("x" * 238 + ".png")
            CP.write(path, b"first")
            with mock.patch.object(os, "replace", side_effect=PermissionError("in use")):
                with self.assertRaises(PermissionError):
                    CP.write(path, b"second")
            self.assertEqual([f.name for f in path.parent.iterdir()], [path.name])
            self.assertEqual(CP.fs_path(path).read_bytes(), b"first")

    def test_tool_copies_match(self):
        copies = [(TOOLS / package / "cookpaths.py").read_bytes() for package in
                  ("modelcook/cook", "animcook/anicook", "soundcook/sndcook", "impact/impact")]
        self.assertEqual(len(set(copies)), 1)

    @unittest.skipUnless(os.name == "nt", "needs Windows path handling")
    def test_windows_deep_package_keeps_logical_receipt_paths(self):
        with tempfile.TemporaryDirectory() as d:
            game = Path(d)
            mod = game / "kiln/data/kiln-storage-terminal/.kiln-content" / ("a" * 64)
            recipe = mod / "assets/cook.json"
            recipe.parent.mkdir(parents=True)
            recipe.write_text("{}")
            target = CP.cooked(recipe, "cooked/" + "deep/" * 34 + "image.png", "texture")
            self.assertGreater(len(str(target)), 260)
            self.assertTrue(str(CP.fs_path(target)).startswith("\\\\?\\"))
            self.assertEqual(CP.fs_path(CP.fs_path(target)), CP.fs_path(target))
            self.assertEqual(CP.write(target, b"asset"), target)
            self.assertTrue(CP.matches(target, hashlib.sha256(b"asset").hexdigest()))
            self.assertFalse(CP.matches(target, hashlib.sha256(b"other").hexdigest()))
            with mock.patch.dict(os.environ, KILN_COOK_RECEIPT="1"):
                doc = json.loads(CP.receipt(game, recipe, "modelcook", {target: b"asset"}).read_bytes())
            self.assertEqual(doc["mod"], str(mod))
            self.assertEqual(list(doc["files"]), [target.relative_to(recipe.parent).as_posix()])
            unc = Path(r"\\server\share") / ("subfolder/" * 32)
            self.assertTrue(str(CP.fs_path(unc)).startswith("\\\\?\\UNC\\server\\share\\"))


if __name__ == "__main__":
    unittest.main()
