# SPDX-License-Identifier: MIT
"""Looks of one mesh (cook/shared.py): model steps with the same glTF, skeleton and "attach" make the same render data byte for byte,
so a cook stores it once and their entries in assets.json name one blob. A manifest that names every model in a way that loads is left
as it is, so a mod that shipped its own copies cooks as before. Made-up game (tests/fakegame.py).

    python3 -m unittest discover -s tools/modelcook/tests -p test_shared_meshes.py -v
"""
import json
import os
import shutil
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
sys.path.insert(0, str(HERE.parent))

import fakegame as F  # noqa: E402
from cook import recipe as R, shared as SH  # noqa: E402

SWORD, OTHER = "src/sword.gltf", "src/other.gltf"
C_MODEL, D_MODEL = "0c0c0c0c-0000-4000-8000-00000000000c", "0d0d0d0d-0000-4000-8000-00000000000d"  # D: an entry of no step


def step(stem, gltf=SWORD, guid=None):
    st = {"op": "model", "gltf": gltf, "base": "model", "stem": stem}
    st.update({"guid": guid} if guid else {"guid": "@model", "mode": "override"})
    return st


# a and b are two looks of the sword, c another mesh
STEPS = [step("a"), step("b", guid=F.NEW_MODEL), step("c", OTHER, C_MODEL)]


def entries(mod):
    return json.loads((mod / "assets/assets.json").read_text())["entries"]


def blobs(mod):
    """({blob entries' files}, {model file: the blob its resource names}) of the mod's manifest."""
    man = entries(mod)
    return (sorted(e["file"] for e in man if e["kind"] == "blob"),
            {e["file"]: e["patch"][0]["blob"] for e in man if e["kind"] == "resource"})


def on_disk(mod):
    return sorted(f.name for f in (mod / "assets/cooked").glob("*.blob"))


def write_manifest(mod, patches, extra=()):
    """assets.json as a cook wrote it, with each model naming the blob `patches` says: the blob entries follow from those names."""
    man = entries(mod)
    resources = [e for e in man if e["kind"] == "resource"]
    for e in resources:
        e["patch"][0]["blob"] = patches.get(e["file"], e["patch"][0]["blob"])
    named = sorted({e["patch"][0]["blob"] for e in resources})
    text = json.dumps({"format": 1, "entries": [{"kind": "blob", "file": f} for f in named] + resources + list(extra)}, indent=2) + "\n"
    (mod / "assets/assets.json").write_text(text)
    return text


OWN = {f"cooked/{s}.bin": f"cooked/{s}.blob" for s in "abc"}
SHARED = {"cooked/a.bin": "cooked/a.blob", "cooked/b.bin": "cooked/a.blob", "cooked/c.bin": "cooked/c.blob"}


class SharedMeshes(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory()
        cls.root = Path(cls.tmp.name)
        cls.t = F.types()
        cls.client = F.build(cls.root / "client", "client", cls.t)
        cls.server = F.build(cls.root / "server", "server", cls.t)

    @classmethod
    def tearDownClass(cls):
        cls.client.close()
        cls.server.close()
        cls.tmp.cleanup()

    def mod(self, name, steps=STEPS):
        rec = dict(F.RECIPE, inputs={"model": F.RECIPE["inputs"]["model"]}, steps=steps)
        r = F.write_mod(self.root / name, rec)
        F.cube_sword.write(r.parent / OTHER, "cubes")
        return r, r.parent.parent

    def cook(self, r, game=None, **kw):
        rep = R.run(r, game or self.client, self.t, update_manifest=True, **kw)
        self.assertTrue(rep["ok"], json.dumps(rep, indent=1)[:3000])
        return rep

    def test_two_looks_of_one_mesh_store_it_once(self):
        r, mod = self.mod("once")
        rep = self.cook(r)
        self.assertEqual(blobs(mod), (["cooked/a.blob", "cooked/c.blob"], SHARED))
        self.assertEqual(on_disk(mod), ["a.blob", "c.blob"])
        self.assertEqual(sorted(o["file"] for o in rep["outputs"]), ["cooked/a.bin", "cooked/a.blob", "cooked/b.bin", "cooked/c.bin", "cooked/c.blob"])
        self.assertFalse(R.needs_cook(r))
        before = (mod / "assets/assets.json").read_bytes()
        self.cook(r)
        self.assertEqual((mod / "assets/assets.json").read_bytes(), before)

    def test_a_server_writes_the_same_manifest(self):
        r, mod = self.mod("client-side")
        self.cook(r)
        sr, smod = self.mod("server-side")
        self.cook(sr, self.server)
        self.assertEqual((smod / "assets/assets.json").read_bytes(), (mod / "assets/assets.json").read_bytes())
        self.assertEqual(on_disk(smod), [])

    def test_a_transparent_look_shares_with_transparent_looks_only(self):
        """Its vertices have another format. A server makes none of them, and still writes what the client does."""
        def plain(n, stem, material):
            return {"op": "model", "gltf": SWORD, "guid": f"0e0e0e0e-0000-4000-8000-{n:012x}", "mode": "new", "stem": stem, "material": material}

        steps = [plain(1, "a", "steel"), plain(2, "b", "veil"), plain(3, "c", "brass"), plain(4, "d", "pane")]
        clear = {"kind": "transparent", "shader": "shaders/veil.spv"}
        got = []
        for name, game in (("clear", self.client), ("clear-server", self.server)):
            r, mod = self.mod(name, steps)
            (mod / "blocks").mkdir()
            (mod / "blocks/m.json").write_text(json.dumps({"materials": {"steel": {}, "brass": {}, "veil": clear, "pane": clear}}))
            self.cook(r, game)
            got.append((mod / "assets/assets.json").read_text())
            self.assertEqual(blobs(mod), (["cooked/a.blob", "cooked/b.blob"], {"cooked/a.bin": "cooked/a.blob", "cooked/b.bin": "cooked/b.blob",
                                                                              "cooked/c.bin": "cooked/a.blob", "cooked/d.bin": "cooked/b.blob"}))
        self.assertEqual(got[0], got[1])

    def test_a_mod_that_has_its_own_copies_is_left_as_it_is(self):
        """As every cook before 0.2.0-dev.33.28 wrote it: a player's cook may not change the file, the mod would differ from the server's."""
        r, mod = self.mod("own")
        self.cook(r)
        text = write_manifest(mod, OWN)
        for game in (self.client, self.server):
            self.cook(r, game)
            self.assertEqual((mod / "assets/assets.json").read_text(), text)
        self.cook(r)
        self.assertEqual(on_disk(mod), ["a.blob", "b.blob", "c.blob"])
        self.assertFalse(R.needs_cook(r))

    def test_a_players_and_a_servers_copy_without_entries_get_a_copy_per_model(self):
        """A mod shipped without its models' entries has them written by every machine's cook. One with 0.2.0-dev.33.27 names a blob per model:
        a newer one that shared them there would make the player's mod another than the server's."""
        r, mod = self.mod("bare")
        texts = []
        for name, game in (("client", self.client), ("server", self.server)):
            copy = self.root / f"installed-{name}" / "kiln" / "mods" / "bare"
            shutil.copytree(mod, copy)
            (copy.parents[2] / "enshrouded_server.exe").write_bytes(b"")
            self.cook(copy / "assets/cook.json", game)
            self.assertEqual(blobs(copy), (sorted(OWN.values()), OWN), name)
            texts.append((copy / "assets/assets.json").read_text())
        with mock.patch.dict(os.environ, {"KILN_COOK_REPLACED": str(self.root / "nowhere")}):  # the launcher's cook of a Library entry
            self.cook(r)
        texts.append((mod / "assets/assets.json").read_text())
        self.assertEqual(len(set(texts)), 1)

    def test_a_servers_copy_keeps_a_sharing_it_cannot_judge(self):
        """Two files that hold the same mesh: the author's cook compared the bytes, a server makes none."""
        rec = [step("a"), step("b", "src/same.gltf", F.NEW_MODEL)]
        r, mod = self.mod("same-bytes", rec)
        shutil.copy(r.parent / SWORD, r.parent / "src/same.gltf")
        self.cook(r)
        text = write_manifest(mod, {"cooked/b.bin": "cooked/a.blob"})
        self.cook(r)
        self.assertEqual((mod / "assets/assets.json").read_text(), text)
        copy = self.root / "judged" / "kiln" / "mods" / "same"
        shutil.copytree(mod, copy)
        (copy.parents[2] / "enshrouded_server.exe").write_bytes(b"")
        self.cook(copy / "assets/cook.json", self.server)
        self.assertEqual((copy / "assets/assets.json").read_text(), text)

    def test_the_marks_of_the_dev26_cook_are_taken_out_of_a_manifest_with_its_own_copies(self):
        r, mod = self.mod("marked")
        self.cook(r)
        shipped = write_manifest(mod, OWN)
        self.cook(r, self.server)
        report = r.parent / "cooked" / "cook-report.json"
        old = json.loads(report.read_text())
        old["manifest"] = {"missing": [], "mismatched": []}  # as 0.2.0-dev.26 wrote it
        report.write_text(json.dumps(old, indent=2) + "\n")
        man = json.loads(shipped)
        for e in man["entries"]:
            e["side"] = "client"
        (mod / "assets/assets.json").write_text(json.dumps(man, indent=2) + "\n")
        self.cook(r, self.server)
        self.assertEqual((mod / "assets/assets.json").read_text(), shipped)

    def test_a_manifest_that_shares_the_later_copy_is_left_as_it_is(self):
        """A script that made the sharing itself may have picked another of the equal blobs."""
        r, mod = self.mod("later")
        self.cook(r)
        text = write_manifest(mod, {"cooked/a.bin": "cooked/b.blob", "cooked/b.bin": "cooked/b.blob"})
        self.cook(r)
        self.assertEqual((mod / "assets/assets.json").read_text(), text)
        self.assertEqual(on_disk(mod), ["b.blob", "c.blob"])
        self.cook(r, self.server)
        self.assertEqual((mod / "assets/assets.json").read_text(), text)

    def test_the_copy_nothing_names_any_more_is_deleted(self):
        r, mod = self.mod("left-over")
        self.cook(r)
        write_manifest(mod, OWN)
        self.cook(r)
        self.assertEqual(on_disk(mod), ["a.blob", "b.blob", "c.blob"])
        # the author takes the models' entries out to have them written again
        (mod / "assets/assets.json").unlink()
        self.cook(r)
        self.assertEqual(blobs(mod), (["cooked/a.blob", "cooked/c.blob"], SHARED))
        self.assertEqual(on_disk(mod), ["a.blob", "c.blob"])

    def _leave_over(self, name):
        """A mod cooked with a copy per model whose entries are taken out: the next cook has b.blob to delete."""
        r, mod = self.mod(name)
        self.cook(r)
        write_manifest(mod, OWN)
        self.cook(r)
        return r, mod

    def test_a_file_of_the_modders_own_in_a_left_over_copys_place_is_kept(self):
        r, mod = self._leave_over("own-file")
        rec = json.loads(r.read_text())
        rec["steps"].pop(1)
        r.write_text(json.dumps(rec, indent=1))
        (mod / "assets/assets.json").unlink()
        (mod / "assets/cooked/b.blob").write_bytes(b"theirs")
        self.cook(r)
        self.assertEqual((mod / "assets/cooked/b.blob").read_bytes(), b"theirs")

    def test_a_left_over_copy_that_cannot_be_deleted_is_said_and_the_cook_is_good(self):
        r, mod = self._leave_over("read-only")
        (mod / "assets/assets.json").unlink()
        with mock.patch.object(Path, "unlink", side_effect=PermissionError(13, "Permission denied")):
            rep = self.cook(r)
        self.assertEqual(blobs(mod)[1], SHARED)
        self.assertTrue(any("cooked/b.blob" in w and "Permission denied" in w for w in rep["warnings"]), rep.get("warnings"))
        self.assertFalse(R.needs_cook(r))

    def test_a_name_that_differs_only_in_case_is_the_same_file(self):
        """On Windows "Sword.blob" of the last cook is the file this one wrote as "sword.blob"."""
        named = [{"kind": "blob", "file": "cooked/sword.blob"}]
        self.assertEqual(SH.unnamed([], {"cooked/sword.blob": b""}, ["cooked/Sword.blob", "cooked/old.blob"], named), {"cooked/old.blob"})

    def test_a_blob_another_entry_names_is_kept(self):
        r, mod = self.mod("kept")
        self.cook(r)
        write_manifest(mod, OWN)
        self.cook(r)
        theirs = {"kind": "resource", "guid": D_MODEL, "type": "keen::RenderModel", "part": 0, "file": "cooked/hand/z.bin", "mode": "new",
                  "patch": [{"offset": 0, "blob": "cooked/b.blob"}]}
        (mod / "assets/assets.json").write_text(json.dumps({"format": 1, "entries": [theirs]}) + "\n")
        self.cook(r)
        self.assertEqual(blobs(mod)[1]["cooked/b.bin"], "cooked/a.blob")
        self.assertEqual(on_disk(mod), ["a.blob", "b.blob", "c.blob"])

    def test_a_look_whose_meshs_first_owner_is_taken_out_gets_a_blob_the_cook_makes(self):
        """The shared file is named after the first look. Without that step no cook writes it: a player's, which begins with nothing in
        assets/cooked, would have no mesh for the other look and would change the manifest."""
        r, mod = self.mod("first-gone")
        self.cook(r)
        rec = json.loads(r.read_text())
        rec["steps"].pop(0)
        r.write_text(json.dumps(rec, indent=1))
        rep = self.cook(r)
        self.assertEqual(blobs(mod)[1]["cooked/b.bin"], "cooked/b.blob")
        self.assertIn("cooked/b.blob", [o["file"] for o in rep["outputs"]])
        shipped = (mod / "assets/assets.json").read_text()
        player = self.root / "first-gone-player" / "kiln" / "mods" / "m"
        shutil.copytree(mod, player, ignore=shutil.ignore_patterns("cooked"))
        (player.parents[2] / "enshrouded.exe").write_bytes(b"")
        self.cook(player / "assets/cook.json")
        self.assertEqual((player / "assets/assets.json").read_text(), shipped)

    def test_an_entry_the_author_put_after_the_cooks_stays_after_it(self):
        """The later entry of a resource wins in Kiln: a finished file of the author's replaces the cooked one, whatever the cook writes."""
        r, mod = self.mod("replaced")
        own = {"kind": "resource", "guid": F.BASE_MODEL.upper(), "type": "keen::RenderModel", "part": 0, "file": "own/a.bin", "mode": "override"}
        self.cook(r)
        man = entries(mod)
        at = next(i for i, e in enumerate(man) if e["file"] == "cooked/a.bin")
        man.insert(at + 1, own)
        path = mod / "assets/assets.json"

        def write(rows):
            path.write_text(json.dumps({"format": 1, "entries": rows}, indent=2) + "\n")
            return path.read_text()

        for game in (self.client, self.server):
            want = write(man)
            self.cook(r, game)
            self.assertEqual(path.read_text(), want, "nothing to write")
            write([dict(e, mode="new") if e["file"] == "cooked/a.bin" else e for e in man])
            self.cook(r, game)
            self.assertEqual(path.read_text(), want, "an entry that differs is replaced where it stands")
            write([e for e in man if e["file"] != "cooked/a.bin"])
            self.cook(r, game)
            self.assertEqual(path.read_text(), want, "one that is missing goes before the author's")
            write([e for e in man if e["file"] != "cooked/c.bin"])
            self.cook(r, game)
            self.assertEqual(entries(mod), [e for e in man if e["file"] != "cooked/c.bin"] + [e for e in man if e["file"] == "cooked/c.bin"],
                             "one that nothing replaces goes to the end")

    def test_a_look_that_gets_another_mesh_gets_its_own_blob(self):
        r, mod = self.mod("changed")
        self.cook(r)
        rec = json.loads(r.read_text())
        rec["steps"][1]["gltf"] = OTHER
        rec["steps"].pop()
        r.write_text(json.dumps(rec, indent=1))
        self.assertTrue(R.needs_cook(r))
        self.cook(r)
        _, named = blobs(mod)
        self.assertEqual((named["cooked/a.bin"], named["cooked/b.bin"]), ("cooked/a.blob", "cooked/b.blob"))
        self.assertEqual(on_disk(mod)[:2], ["a.blob", "b.blob"])
        self.assertFalse(R.needs_cook(r))


if __name__ == "__main__":
    unittest.main()
