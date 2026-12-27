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
    def test_hashes_belong_to_immutable_buffers_only(self):
        buf = bytearray(b"same")
        data = bytes(buf)
        expected = hashlib.sha256(data).hexdigest()
        digest = CP.output_hasher()
        with mock.patch.object(hashlib, "sha256", wraps=hashlib.sha256) as h:
            self.assertEqual(digest(data), expected)
            self.assertEqual(digest(data), expected)
            self.assertEqual(h.call_count, 1)
            self.assertEqual(digest(buf), expected)
            buf[0] += 1
            self.assertNotEqual(digest(buf), expected)
            self.assertEqual(h.call_count, 3)
            self.assertEqual(CP.output_hasher()(data), expected)
            self.assertEqual(h.call_count, 4)

    def test_new_leaf_needs_no_listing_and_no_result_is_kept(self):
        with tempfile.TemporaryDirectory() as d:
            mod = Path(d)
            folder = mod / "assets/cooked"
            folder.mkdir(parents=True)
            recipe = mod / "assets/cook.json"
            leaf = folder / "fresh"
            with mock.patch.object(os, "listdir", wraps=os.listdir) as listing:
                self.assertEqual(CP.cooked(recipe, leaf, "new"), leaf)
                self.assertNotIn(mock.call(folder), listing.call_args_list)
            CP.write(leaf, b"original")
            with mock.patch.object(os, "listdir", wraps=os.listdir) as listing:
                self.assertEqual(CP.cooked(recipe, leaf, "existing"), leaf)
                self.assertNotIn(mock.call(folder), listing.call_args_list)
            if os.name != "nt":
                leaf.unlink()
                leaf.symlink_to(mod / "gone")
                with self.assertRaises(CP.Refused):
                    CP.cooked(recipe, leaf, "again")
                with self.assertRaises(CP.Refused):
                    CP.write(leaf, b"replacement")
                self.assertFalse((mod / "gone").exists())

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

    def test_what_a_cook_replaces_of_the_mods_own_files_is_kept_and_noted_first(self):
        """What Kiln reads after a failed cook to take this cook's writes out again and leave the author's (cook.rs `SetAside::undo`)."""
        sha = lambda b: hashlib.sha256(b).hexdigest()
        with tempfile.TemporaryDirectory() as d:
            kept, mod = Path(d) / "kept", Path(d) / "mod"
            manifest, blocks = mod / "assets/assets.json", mod / "blocks/gl\u00f6ckchen.materials.json"
            kept.mkdir()
            CP.write(manifest, b"1")
            self.assertEqual(list(kept.iterdir()), [], "a tool run by hand keeps nothing")
            with mock.patch.dict(os.environ, KILN_COOK_REPLACED=str(kept)):
                CP.write(manifest, b"2")
                CP.write(mod / "assets/cooked/a.bin", b"made here")
                CP.write(blocks, b"3")
                with mock.patch.object(os, "replace", side_effect=PermissionError("in use")), self.assertRaises(PermissionError):
                    CP.write(manifest, b"4")
            want = [(sha(b"1"), sha(b"2"), "assets.json"), ("-", sha(b"3"), blocks.name), (sha(b"2"), sha(b"4"), "assets.json")]
            self.assertEqual((kept / "writes").read_bytes().decode(), "".join(" ".join(w) + "\n" for w in want))
            self.assertEqual({f.name: f.read_bytes() for f in kept.iterdir() if f.name != "writes"}, {sha(b"1"): b"1", sha(b"2"): b"2"})
            notes = (kept / "writes").read_bytes()
            real = Path.write_bytes

            def full(path, data):
                if path.parent == kept:
                    raise OSError(28, "No space left on device")
                return real(path, data)
            for folder, text in ((Path(d) / "gone", b"5"), (kept, b"6")):
                with mock.patch.dict(os.environ, KILN_COOK_REPLACED=str(folder)), mock.patch.object(Path, "write_bytes", full):
                    CP.write(manifest, text)
                self.assertEqual((manifest.read_bytes(), (kept / "writes").read_bytes()), (text, notes), "no room for the copy stops no cook, and nothing is noted")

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
