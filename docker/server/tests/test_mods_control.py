# SPDX-License-Identifier: MIT
"""The control port's mod and config changes in the image (control-port.md section 8): origins, `mods_change` through
/data/mods (`.kiln-removed`, `.kiln-disabled`), read-only folders, config that follows, and the settings locks."""

from __future__ import annotations

import errno
import json
import os
import tempfile
import time
import unittest
import zipfile
from pathlib import Path
from typing import Any
from unittest import mock

import helpers  # noqa: F401
from helpers import make_env_for_root

from kiln_docker import config_sync, mods_sync


def write_kiln(path: Path, mod_id: str, extra: bytes = b"MZ") -> Path:
    path.parent.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(path, "w") as zf:
        zf.writestr("kiln.mod.json", json.dumps({"id": mod_id}))
        zf.writestr(f"{mod_id}.dll", extra)
    return path


class _Mods:
    def __init__(self, root: Path, **env: str) -> None:
        self.root = root
        self.env = make_env_for_root(root, **env)
        self.server, self.mods, self.state = root / "server", root / "mods", root / "state"
        self.uploads = self.state / "control" / "uploads"
        self.uploads.mkdir(parents=True)
        self.protected: set[str] = set()

    def sync(self) -> dict[str, Any]:
        return mods_sync.sync_mods_directory(self.server, self.mods, self.state, protected_dests=self.protected)

    def change(self, sync_fn: Any = None, **req: Any) -> dict[str, Any]:
        return mods_sync.change_mods(
            self.server, self.mods, self.state, req,
            sync_fn=self.sync if sync_fn is None else sync_fn,
            uploads_dir=self.uploads, save_dir=self.server / "savegame", environ=self.env,
        )

    def owner(self, dest: str) -> dict[str, Any]:
        return mods_sync.mod_owner(self.server, self.mods, self.state, dest, self.env)

    def leftovers(self) -> list[str]:
        return sorted(p.name for p in self.mods.iterdir() if p.name.startswith(mods_sync.TMP_PREFIX))


class ModOriginTests(unittest.TestCase):
    def test_each_unit_has_an_origin(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td), KILN_MODPACK_URL="https://example.invalid/pack.kilnpack")
            write_kiln(m.mods / "coolmod.kiln", "coolmod")
            m.sync()
            (m.server / "kiln").mkdir(parents=True, exist_ok=True)
            (m.server / "kiln" / ".install.json").write_text(json.dumps({"files": [{"path": "kiln/mods/kiln-core.kiln"}]}))
            (m.state / "kilnwarden-state.json").write_text(json.dumps({"managedModRel": "kiln/mods/kilnwarden-0.3.1.kiln"}))
            (m.state / "modpack-state.json").write_text(json.dumps({"appliedKey": "k", "units": ["kiln/mods/pack-mod.kiln"]}))

            folder = m.owner("kiln/mods/coolmod.kiln")
            self.assertEqual((folder["origin"], folder["srcRel"], folder["writable"], folder["why"], folder["exists"]),
                             ("folder", "coolmod.kiln", True, None, True))
            self.assertEqual(folder["src"], str(m.mods / "coolmod.kiln"))
            self.assertEqual(m.owner("kiln/mods/kiln-core.kiln")["origin"], "kiln")
            self.assertEqual(m.owner("kiln/mods/kilnwarden-0.3.1.kiln")["origin"], "kilnwarden")
            self.assertEqual(m.owner("kiln/mods/pack-mod.kiln")["origin"], "modpack")
            other = m.owner("kiln/mods/placed-by-launcher.kiln")
            self.assertEqual((other["origin"], other["writable"], other["src"]), ("server", True, None))
            with self.assertRaises(ValueError):
                m.owner("../escape.kiln")

            # the modpack's units count only while a modpack is configured
            m.env.pop("KILN_MODPACK_URL")
            self.assertEqual(m.owner("kiln/mods/pack-mod.kiln")["origin"], "server")

    def test_modpack_units_come_from_the_receipt_the_pack_left(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td), KILN_MODPACK_URL="file:///pack.kilnpack")
            receipt = m.server / mods_sync.SERVER_RECEIPT
            receipt.parent.mkdir(parents=True)
            receipt.write_text(json.dumps({
                str(m.server / "kiln" / "mods" / "a.kiln"): {"kind": "EngineCopy"},
                str(m.server / "emf" / "mods" / "b"): {"kind": "EngineCopy"},
                "/elsewhere/c.kiln": {},
            }))
            self.assertEqual(mods_sync.server_receipt_units(m.server), ["emf/mods/b", "kiln/mods/a.kiln"])
            (m.state / "modpack-state.json").write_text(json.dumps({"appliedKey": "k"}))  # applied before units were kept
            self.assertEqual(mods_sync.modpack_units(m.server, m.state, m.env), ["emf/mods/b", "kiln/mods/a.kiln"])
            m.env["KILN_MODPACK_SYNC"] = "off"
            self.assertEqual(mods_sync.modpack_units(m.server, m.state, m.env), [])

    def test_source_dest_names_the_unit_the_sync_makes(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            write_kiln(m.mods / "coolmod.kiln", "coolmod")
            inner = write_kiln(Path(td) / "inner.kiln", "inner")
            with zipfile.ZipFile(m.mods / "wrapped.zip", "w") as zf:
                zf.write(inner, arcname="Wrapped/inner.kiln")
            with zipfile.ZipFile(m.mods / "kmod-archive.zip", "w") as zf:
                zf.writestr("FancyMod/kiln.mod.json", '{"id":"fancy"}')
                zf.writestr("FancyMod/Fancy.dll", b"MZ")
            (m.mods / "my-emf-mod").mkdir()
            (m.mods / "my-emf-mod" / "mod.json").write_text(json.dumps({"name": "MyEMF", "loader": "emf"}))
            (m.mods / "plugins").mkdir()
            (m.mods / "plugins" / "helper.dll").write_bytes(b"MZ-dll")
            (m.mods / "readme.txt").write_text("not a mod")
            m.sync()
            manifest = json.loads((m.state / "mods-sync-manifest.json").read_text())["entries"]
            self.assertEqual(len(manifest), 5)
            for src_rel, entry in manifest.items():
                got = mods_sync.source_dest(m.mods / src_rel, mods_sync._explicit_root_of(src_rel))
                self.assertEqual(got, entry["destRel"], src_rel)
            self.assertIsNone(mods_sync.source_dest(m.mods / "readme.txt"))


class ModChangeTests(unittest.TestCase):
    def test_remove_moves_the_source_then_the_sync_removes_the_copy_and_put_back_returns_it(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            write_kiln(m.mods / "coolmod.kiln", "coolmod")
            m.sync()
            res = m.change(action="remove", dest="kiln/mods/coolmod.kiln", by="test")
            self.assertTrue(res["ok"], res)
            self.assertEqual((res["changed"], res["synced"], res["why"], res["dest"]), (True, True, None, "kiln/mods/coolmod.kiln"))
            stamp, name = res["removed"].split("/", 1)
            self.assertEqual(name, "coolmod.kiln")
            self.assertTrue((m.mods / ".kiln-removed" / stamp / "coolmod.kiln").is_file())
            self.assertFalse((m.mods / "coolmod.kiln").exists())
            self.assertFalse((m.server / "kiln" / "mods" / "coolmod.kiln").exists())
            self.assertIn("next start", res["message"])

            # removing by its source works too (and a second removal in the same second gets its own folder)
            write_kiln(m.mods / "coolmod.kiln", "coolmod")
            m.sync()
            res2 = m.change(action="remove", src="coolmod.kiln")
            self.assertTrue(res2["ok"], res2)
            self.assertNotEqual(res2["removed"], res["removed"])

            back = m.change(action="put_back", name=res["removed"])
            self.assertTrue(back["ok"], back)
            self.assertTrue((m.server / "kiln" / "mods" / "coolmod.kiln").is_file())
            self.assertFalse((m.mods / ".kiln-removed" / stamp).exists())  # emptied folders go
            again = m.change(action="put_back", name=res2["removed"])
            self.assertEqual((again["ok"], again["why"]), (False, "exists"))
            self.assertEqual(m.change(action="put_back", name="20000101T000000Z/none.kiln")["why"], "not-found")
            self.assertEqual(m.change(action="put_back", name="../x.kiln")["ok"], False)

    def test_a_stop_between_the_move_and_the_sync_heals_at_the_next_sync(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            write_kiln(m.mods / "coolmod.kiln", "coolmod")
            m.sync()

            def stopped() -> None:
                raise RuntimeError("the container stopped")

            with mock.patch.object(mods_sync, "log_warn"):
                res = m.change(sync_fn=stopped, action="remove", dest="kiln/mods/coolmod.kiln")
            self.assertEqual((res["ok"], res["changed"], res["synced"]), (True, True, False))
            self.assertIn("stopped", res["syncError"])
            self.assertTrue((m.server / "kiln" / "mods" / "coolmod.kiln").is_file())  # not yet
            out = m.sync()  # the next start
            self.assertIn("kiln/mods/coolmod.kiln", out["removed"])
            self.assertFalse((m.server / "kiln" / "mods" / "coolmod.kiln").exists())

            # a source already gone (moved, then stopped before the answer): removing again only syncs
            res = m.change(action="remove", src="coolmod.kiln")
            self.assertEqual((res["ok"], res["changed"], res["synced"]), (True, False, True))

    def test_a_read_only_mods_folder_is_refused_with_why(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            write_kiln(m.mods / "coolmod.kiln", "coolmod")
            m.sync()
            with mock.patch.object(mods_sync, "probe_writable", return_value=False):
                owner = m.owner("kiln/mods/coolmod.kiln")
                self.assertEqual((owner["origin"], owner["writable"], owner["why"]), ("folder", False, "host-folder-read-only"))
                for req in ({"action": "remove", "dest": "kiln/mods/coolmod.kiln"}, {"action": "disable", "src": "coolmod.kiln"},
                            {"action": "put", "name": "x.kiln", "upload": str(m.uploads / "u")}):
                    res = m.change(**req)
                    self.assertEqual((res["ok"], res["why"], res["changed"]), (False, "host-folder-read-only", False), req)
            self.assertTrue((m.mods / "coolmod.kiln").is_file())
            self.assertTrue((m.server / "kiln" / "mods" / "coolmod.kiln").is_file())

    @unittest.skipIf(os.geteuid() == 0, "root writes into a read-only folder")
    def test_a_read_only_mods_folder_on_disk(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            write_kiln(m.mods / "coolmod.kiln", "coolmod")
            m.sync()
            m.mods.chmod(0o555)
            try:
                self.assertFalse(mods_sync.probe_writable(m.mods))
                res = m.change(action="remove", dest="kiln/mods/coolmod.kiln")
                self.assertEqual((res["ok"], res["why"]), (False, "host-folder-read-only"))
            finally:
                m.mods.chmod(0o755)

    def test_modpack_kilnwarden_and_kiln_units_are_refused(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td), KILN_MODPACK_URL="https://example.invalid/pack.kilnpack")
            for rel in ("kiln/mods/kiln-core.kiln", "kiln/mods/kilnwarden-0.3.1.kiln", "kiln/mods/pack-mod.kiln"):
                write_kiln(m.server / rel, "x")
            (m.server / "kiln" / ".install.json").write_text(json.dumps({"files": [{"path": "kiln/mods/kiln-core.kiln"}]}))
            (m.state / "kilnwarden-state.json").write_text(json.dumps({"managedModRel": "kiln/mods/kilnwarden-0.3.1.kiln"}))
            (m.state / "modpack-state.json").write_text(json.dumps({"appliedKey": "k", "units": ["kiln/mods/pack-mod.kiln"]}))
            m.protected = {"kiln/mods/kilnwarden-0.3.1.kiln"}
            for rel, why in (("kiln/mods/kiln-core.kiln", "kiln"), ("kiln/mods/kilnwarden-0.3.1.kiln", "kilnwarden"),
                             ("kiln/mods/pack-mod.kiln", "modpack")):
                for action in ("remove", "disable"):
                    res = m.change(action=action, dest=rel)
                    self.assertEqual((res["ok"], res["why"]), (False, why), (rel, action))
                up = write_kiln(m.uploads / f"up-{why}", "y")
                res = m.change(action="put", name=Path(rel).name, upload=str(up))
                self.assertEqual((res["ok"], res["why"]), (False, why), rel)
                self.assertTrue((m.server / rel).is_file())
            self.assertEqual(m.leftovers(), [])
            self.assertEqual(sorted(p.name for p in m.mods.iterdir()), [])

    def test_switch_off_and_on(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            write_kiln(m.mods / "coolmod.kiln", "coolmod")
            (m.mods / "plugins").mkdir()
            (m.mods / "plugins" / "helper.dll").write_bytes(b"MZ-dll")
            m.sync()

            res = m.change(action="disable", dest="kiln/mods/coolmod.kiln")
            self.assertEqual((res["ok"], res["disabled"]), (True, "coolmod.kiln"))
            self.assertTrue((m.mods / ".kiln-disabled" / "coolmod.kiln").is_file())
            self.assertFalse((m.server / "kiln" / "mods" / "coolmod.kiln").exists())
            res = m.change(action="disable", src="plugins/helper.dll")
            self.assertEqual(res["dest"], "kiln/plugins/helper.dll")
            self.assertFalse((m.server / "kiln" / "plugins" / "helper.dll").exists())

            res = m.change(action="enable", src="plugins/helper.dll")
            self.assertTrue(res["ok"], res)
            self.assertTrue((m.server / "kiln" / "plugins" / "helper.dll").is_file())
            self.assertFalse((m.mods / ".kiln-disabled" / "plugins").exists())

            # a new copy with the same name came meanwhile: switching the old one on is refused
            write_kiln(m.mods / "coolmod.kiln", "coolmod", b"v2")
            self.assertEqual(m.change(action="enable", src="coolmod.kiln")["why"], "exists")
            # switching the new one off keeps the older switched-off copy in .kiln-removed
            res = m.change(action="disable", src="coolmod.kiln")
            self.assertTrue(res["ok"], res)
            self.assertEqual(len(res["replaced"]), 1)
            self.assertTrue((m.mods / ".kiln-removed" / res["replaced"][0]).is_file())
            res = m.change(action="enable", src="coolmod.kiln")
            self.assertTrue(res["ok"], res)
            with zipfile.ZipFile(m.server / "kiln" / "mods" / "coolmod.kiln") as zf:
                self.assertEqual(zf.read("coolmod.dll"), b"v2")
            self.assertEqual(m.change(action="enable", src="coolmod.kiln")["why"], "not-found")
            for bad in (".kiln-disabled/coolmod.kiln", "a/b/c.kiln", "notakind/x.kiln"):
                self.assertEqual(m.change(action="disable", src=bad)["why"], "invalid", bad)

    def test_put_adds_or_replaces_and_keeps_what_it_replaced(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            write_kiln(m.mods / "coolmod.kiln", "coolmod")
            m.sync()

            up = write_kiln(m.uploads / "u1", "newmod")
            res = m.change(action="put", name="newmod.kiln", upload=str(up), by="test")
            self.assertTrue(res["ok"], res)
            self.assertEqual((res["dest"], res["src"], res["synced"]), ("kiln/mods/newmod.kiln", "newmod.kiln", True))
            self.assertTrue((m.server / "kiln" / "mods" / "newmod.kiln").is_file())
            self.assertTrue(up.is_file())  # the daemon's upload is its own: copied, never moved
            self.assertEqual(m.owner("kiln/mods/newmod.kiln")["origin"], "folder")

            # the same name again: the old file moves to .kiln-removed
            up2 = write_kiln(m.uploads / "u2", "newmod", b"v2")
            res = m.change(action="put", name="newmod.kiln", upload=str(up2))
            self.assertEqual(len(res["replaced"]), 1)
            with zipfile.ZipFile(m.server / "kiln" / "mods" / "newmod.kiln") as zf:
                self.assertEqual(zf.read("newmod.dll"), b"v2")

            # another file that makes the same unit (a zip around coolmod.kiln): coolmod.kiln's source moves aside
            inner = write_kiln(Path(td) / "coolmod.kiln", "coolmod", b"v3")
            up3 = m.uploads / "u3"
            with zipfile.ZipFile(up3, "w") as zf:
                zf.write(inner, arcname="Cool/coolmod.kiln")
            res = m.change(action="put", name="coolmod-v3.zip", upload=str(up3), dest="kiln/mods/coolmod.kiln")
            self.assertTrue(res["ok"], res)
            self.assertEqual(res["dest"], "kiln/mods/coolmod.kiln")
            self.assertEqual([r.split("/", 1)[1] for r in res["replaced"]], ["coolmod.kiln"])
            self.assertFalse((m.mods / "coolmod.kiln").exists())
            self.assertEqual(m.owner("kiln/mods/coolmod.kiln")["srcRel"], "coolmod-v3.zip")
            with zipfile.ZipFile(m.server / "kiln" / "mods" / "coolmod.kiln") as zf:
                self.assertEqual(zf.read("coolmod.dll"), b"v3")
            self.assertEqual(m.leftovers(), [])

    def test_put_refusals(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            good = write_kiln(m.uploads / "good", "good")
            outside = write_kiln(Path(td) / "outside.kiln", "evil")
            (m.uploads / "link").symlink_to(outside)
            (m.uploads / "notzip").write_bytes(b"not a zip")
            cases = [
                ({"name": "x.kiln", "upload": str(outside)}, "invalid"),
                ({"name": "x.kiln", "upload": str(m.uploads / "link")}, "invalid"),
                ({"name": "x.kiln", "upload": "good"}, "invalid"),
                ({"name": "x.kiln", "upload": str(m.uploads / "gone")}, "not-found"),
                ({"name": "x.kiln", "upload": str(m.uploads / "notzip")}, "invalid"),
                ({"name": "sub/x.kiln", "upload": str(good)}, "invalid"),
                ({"name": ".x.kiln", "upload": str(good)}, "invalid"),
                ({"name": "x.txt", "upload": str(good)}, "invalid"),
                ({"name": "x.kiln"}, "invalid"),
                ({"name": "", "upload": str(good)}, "invalid"),
            ]
            for req, why in cases:
                res = m.change(action="put", **req)
                self.assertEqual((res["ok"], res["why"]), (False, why), req)
            with mock.patch.object(mods_sync, "_free_bytes", return_value=1024):
                res = m.change(action="put", name="x.kiln", upload=str(good))
            self.assertEqual((res["ok"], res["why"]), (False, "disk-full"))
            self.assertEqual(res["detail"]["free"], 1024)
            self.assertGreaterEqual(res["detail"]["need"], mods_sync.DISK_RESERVE)
            self.assertEqual(m.change(action="explode")["why"], "invalid")
            self.assertEqual(m.leftovers(), [])
            self.assertEqual(sorted(p.name for p in m.mods.iterdir()), [])


    def test_what_comes_back_must_not_take_another_owners_unit(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td), KILN_MODPACK_URL="https://example.invalid/pack.kilnpack")
            for n in ("packed", "placed", "twice"):
                write_kiln(m.mods / f"{n}.kiln", n)
            m.sync()
            removed = {n: m.change(action="remove", dest=f"kiln/mods/{n}.kiln")["removed"] for n in ("packed", "placed")}
            self.assertEqual(m.change(action="disable", dest="kiln/mods/twice.kiln")["disabled"], "twice.kiln")
            # meanwhile: the modpack places packed.kiln, the launcher places placed.kiln straight into the server, and
            # another /data/mods source makes twice.kiln
            write_kiln(m.server / "kiln" / "mods" / "packed.kiln", "packed", b"pack")
            (m.state / "modpack-state.json").write_text(json.dumps({"appliedKey": "k", "units": ["kiln/mods/packed.kiln"]}))
            write_kiln(m.server / "kiln" / "mods" / "placed.kiln", "placed", b"server")
            write_kiln(m.mods / "kiln" / "twice.kiln", "twice", b"other")
            m.sync()

            for req, why in (({"action": "put_back", "name": removed["packed"]}, "modpack"),
                             ({"action": "put_back", "name": removed["placed"]}, "server"),
                             ({"action": "enable", "src": "twice.kiln"}, "exists")):
                res = m.change(**req)
                self.assertEqual((res["ok"], res["why"]), (False, why), req)
            # nothing moved, and nothing was copied over the other owners' units
            self.assertTrue((m.mods / ".kiln-removed" / removed["packed"]).is_file())
            self.assertTrue((m.mods / ".kiln-removed" / removed["placed"]).is_file())
            self.assertTrue((m.mods / ".kiln-disabled" / "twice.kiln").is_file())
            for n, body in (("packed", b"pack"), ("placed", b"server"), ("twice", b"other")):
                with zipfile.ZipFile(m.server / "kiln" / "mods" / f"{n}.kiln") as zf:
                    self.assertEqual(zf.read(f"{n}.dll"), body, n)

            # once the server's own copy is gone, the removed source comes back
            (m.server / "kiln" / "mods" / "placed.kiln").unlink()
            res = m.change(action="put_back", name=removed["placed"])
            self.assertEqual((res["ok"], res["dest"]), (True, "kiln/mods/placed.kiln"), res)
            self.assertEqual(m.owner("kiln/mods/placed.kiln")["origin"], "folder")

    def test_remove_or_disable_by_source_checks_its_units_owner(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            write_kiln(m.mods / "kiln-core.kiln", "core")  # a host's copy over one of Kiln's own files
            m.sync()
            (m.server / "kiln" / ".install.json").write_text(json.dumps({"files": [{"path": "kiln/mods/kiln-core.kiln"}]}))
            for action in ("remove", "disable"):
                res = m.change(action=action, src="kiln-core.kiln")
                self.assertEqual((res["ok"], res["why"]), (False, "kiln"), action)
            self.assertTrue((m.mods / "kiln-core.kiln").is_file())
            self.assertTrue((m.server / "kiln" / "mods" / "kiln-core.kiln").is_file())

    def test_put_over_a_unit_placed_in_the_server_is_left_to_the_daemon(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            write_kiln(m.server / "kiln" / "mods" / "placed.kiln", "placed", b"server")
            up = write_kiln(m.uploads / "u", "placed", b"new")
            res = m.change(action="put", name="placed.kiln", upload=str(up))
            self.assertEqual((res["ok"], res["why"], res["dest"]), (False, "server", "kiln/mods/placed.kiln"))
            self.assertEqual(sorted(p.name for p in m.mods.iterdir()), [])
            with zipfile.ZipFile(m.server / "kiln" / "mods" / "placed.kiln") as zf:
                self.assertEqual(zf.read("placed.dll"), b"server")

    def test_a_switched_off_unit_stays_the_folders_and_switches_on_by_unit(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            unit = "kiln/mods/coolmod.kiln"
            write_kiln(m.mods / "coolmod.kiln", "coolmod")
            m.sync()
            self.assertTrue(m.change(action="disable", dest=unit)["ok"])
            o = m.owner(unit)
            self.assertEqual((o["origin"], o["disabled"], o["srcRel"], o["exists"], o["writable"]),
                             ("folder", True, "coolmod.kiln", False, True))
            self.assertEqual(o["src"], str(m.mods / ".kiln-disabled" / "coolmod.kiln"))
            self.assertEqual(m.change(action="disable", dest=unit)["why"], "exists")
            self.assertEqual(m.change(action="remove", dest=unit)["why"], "not-found")
            self.assertEqual(m.change(action="enable", dest="kiln/mods/nothere.kiln")["why"], "not-found")

            res = m.change(action="enable", dest=unit)
            self.assertEqual((res["ok"], res["src"], res["dest"]), (True, "coolmod.kiln", unit), res)
            self.assertTrue((m.server / unit).is_file())
            self.assertFalse(m.owner(unit)["disabled"])

            # an upload of a switched-off mod replaces the switched-off copy
            self.assertTrue(m.change(action="disable", dest=unit)["ok"])
            up = write_kiln(m.uploads / "u", "coolmod", b"v2")
            res = m.change(action="put", name="coolmod.kiln", upload=str(up))
            self.assertTrue(res["ok"], res)
            self.assertEqual([r.split("/", 1)[1] for r in res["replaced"]], ["coolmod.kiln"])
            self.assertFalse((m.mods / ".kiln-disabled" / "coolmod.kiln").exists())
            with zipfile.ZipFile(m.server / unit) as zf:
                self.assertEqual(zf.read("coolmod.dll"), b"v2")

    def test_a_put_that_fails_half_way_puts_back_what_it_moved_and_answers_why(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            write_kiln(m.mods / "coolmod.kiln", "coolmod")
            m.sync()
            up = write_kiln(m.uploads / "u", "coolmod", b"v2")
            real_move = mods_sync._move

            def full_disk(src: Path, dst: Path) -> None:
                if src.parent.name.startswith(mods_sync.TMP_PREFIX):
                    raise OSError(errno.ENOSPC, "No space left on device")
                real_move(src, dst)

            with mock.patch.object(mods_sync, "_move", side_effect=full_disk):
                res = m.change(action="put", name="coolmod.kiln", upload=str(up))
            self.assertEqual((res["ok"], res["why"], res["changed"]), (False, "disk-full", False))
            with zipfile.ZipFile(m.mods / "coolmod.kiln") as zf:
                self.assertEqual(zf.read("coolmod.dll"), b"MZ")
            self.assertEqual(list((m.mods / ".kiln-removed").iterdir()), [])
            self.assertEqual(m.leftovers(), [])

            with mock.patch.object(mods_sync, "_move", side_effect=OSError(errno.EIO, "Input/output error")):
                res = m.change(action="remove", dest="kiln/mods/coolmod.kiln")
            self.assertEqual((res["ok"], res["why"]), (False, "io-error"))

    def test_a_put_clears_temporary_folders_a_stopped_put_left(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            m.mods.mkdir(parents=True, exist_ok=True)
            stale = m.mods / f"{mods_sync.TMP_PREFIX}dead"
            stale.mkdir()
            (stale / "half.kiln").write_bytes(b"half")
            old = time.time() - 2 * 3600
            os.utime(stale, (old, old))
            fresh = m.mods / f"{mods_sync.TMP_PREFIX}live"
            fresh.mkdir()
            up = write_kiln(m.uploads / "u", "newmod")
            self.assertTrue(m.change(action="put", name="newmod.kiln", upload=str(up))["ok"])
            self.assertEqual(m.leftovers(), [fresh.name])


class ConfigTests(unittest.TestCase):
    def _dirs(self, td: str, **env: str) -> tuple[Path, Path, Path, dict[str, str]]:
        root = Path(td)
        e = make_env_for_root(root, **env)
        return root / "server", root / "config", root / "state", e

    def test_config_owner_names_the_copy_the_sync_brings(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            server, config, state, env = self._dirs(td)
            files = {
                "mymod.toml": "root", "kiln/config/mymod.toml": "deep",
                "kiln.json": "{}", "kilnwarden/settings.json": "short", "kiln/data/kilnwarden/settings.json": "long",
                "only.json": "1",
            }
            for rel, text in files.items():
                (config / rel).parent.mkdir(parents=True, exist_ok=True)
                (config / rel).write_text(text)
            config_sync.sync_config_directory(server, config, state)
            for dest in ("kiln/config/mymod.toml", "kiln/kiln.json", "kiln/data/kilnwarden/settings.json", "kiln/config/only.json"):
                owner = config_sync.config_owner(server, config, state, dest, env)
                self.assertEqual((owner["origin"], owner["writable"], owner["exists"]), ("config", True, True), dest)
                # the source named is the one whose bytes the sync left in the server
                self.assertEqual(Path(owner["src"]).read_text(), (server / dest).read_text(), dest)
                self.assertEqual(owner["src"], str(config / owner["srcRel"]))

            other = config_sync.config_owner(server, config, state, "kiln/config/launcher-made.json", env)
            self.assertEqual((other["origin"], other["src"], other["writable"]), ("server", None, True))
            with mock.patch.object(config_sync, "_config_writable", return_value=False):
                ro = config_sync.config_owner(server, config, state, "kiln/config/only.json", env)
            self.assertEqual((ro["writable"], ro["why"]), (False, "host-folder-read-only"))
            with self.assertRaises(ValueError):
                config_sync.config_owner(server, config, state, "../x.json", env)

    def test_enshrouded_server_json_is_the_config_folders_only_in_file_mode(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            server, config, state, env = self._dirs(td)
            for mode, origin in (("merge", "server"), ("env", "server"), ("file", "config")):
                env["SERVER_CONFIG_MODE"] = mode
                owner = config_sync.config_owner(server, config, state, "enshrouded_server.json", env)
                self.assertEqual(owner["origin"], origin, mode)
            self.assertEqual(owner["src"], str(config / "enshrouded_server.json"))

    def test_a_write_to_both_copies_follows_and_one_to_the_server_only_does_not(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            server, config, state, env = self._dirs(td)
            (config / "mymod.toml").write_text("a = 1\n")
            config_sync.sync_config_directory(server, config, state)
            dest = server / "kiln" / "config" / "mymod.toml"

            dest.write_text("a = 2\n")  # the server's copy only
            config_sync.sync_config_directory(server, config, state)
            self.assertEqual(dest.read_text(), "a = 1\n")

            owner = config_sync.config_owner(server, config, state, "kiln/config/mymod.toml", env)
            for path in (Path(owner["src"]), dest):  # what the daemon does for a `config` file
                path.write_text("a = 3\n")
            config_sync.sync_config_directory(server, config, state)
            self.assertEqual(dest.read_text(), "a = 3\n")

    def test_settings_locks_per_mode_match_what_the_sync_brings_back(self) -> None:
        env_keys = {
            "SERVER_NAME": "Locked Name",
            "MAX_PLAYERS": "8",
            "SERVER_PASSWORD": "throwaway-friend",
            "SERVER_ADMIN_PASSWORD": "throwaway-admin",
            "GAME_SETTINGS_PLAYER_HEALTH_FACTOR": "2",
            "SERVER_TAGS": "a,b",
        }
        expected = ["name", "queryPort", "slotCount", "tags", "userGroups.0.password", "userGroups.1.password",
                    "gameSettings.playerHealthFactor", "gameSettingsPreset"]
        for mode in ("merge", "env"):
            with tempfile.TemporaryDirectory() as td:
                server, config, state, env = self._dirs(td, SERVER_CONFIG_MODE=mode, QUERY_PORT="15637", **env_keys)
                config_sync.sync_enshrouded_server_json(server, config, state, env)
                locks = config_sync.settings_locks(server, env)
                self.assertEqual(locks["mode"], mode)
                self.assertEqual(sorted(locks["locked"]), sorted(expected), mode)

                # every locked path comes back at the next start; an unlocked one stays as written
                path = server / "enshrouded_server.json"
                doc = json.loads(path.read_text())
                before = json.loads(json.dumps(doc))
                for dotted in locks["locked"]:
                    _set(doc, dotted, _other(_get(doc, dotted)))
                _set(doc, "gameSettings.enemyDamageFactor", 3)
                _set(doc, "enableTextChat", True)
                path.write_text(json.dumps(doc))
                config_sync.sync_enshrouded_server_json(server, config, state, env)
                after = json.loads(path.read_text())
                for dotted in locks["locked"]:
                    self.assertEqual(_get(after, dotted), _get(before, dotted), (mode, dotted))
                self.assertEqual(_get(after, "gameSettings.enemyDamageFactor"), 3)
                self.assertEqual(after["enableTextChat"], True)

        with tempfile.TemporaryDirectory() as td:
            server, config, state, env = self._dirs(td, SERVER_CONFIG_MODE="file", **env_keys)
            self.assertEqual(config_sync.settings_locks(server, env), {"mode": "file", "locked": []})
            env2 = dict(env, SERVER_CONFIG_MODE="merge", USER_GROUPS='[{"name":"Admin","password":"x"}]')
            self.assertIn("userGroups", config_sync.settings_locks(server, env2)["locked"])
            self.assertFalse(any(p.startswith("userGroups.") for p in config_sync.settings_locks(server, env2)["locked"]))


def _get(doc: Any, dotted: str) -> Any:
    for part in dotted.split("."):
        doc = doc[int(part)] if isinstance(doc, list) else doc.get(part)
    return doc


def _set(doc: Any, dotted: str, value: Any) -> None:
    parts = dotted.split(".")
    for part in parts[:-1]:
        doc = doc[int(part)] if isinstance(doc, list) else doc.setdefault(part, {})
    if isinstance(doc, list):
        doc[int(parts[-1])] = value
    else:
        doc[parts[-1]] = value


def _other(value: Any) -> Any:
    if isinstance(value, bool):
        return not value
    if isinstance(value, int):
        return value + 1000 if value < 60000 else value - 1000
    if isinstance(value, float):
        return value + 1.5
    if isinstance(value, list):
        return value + ["changed"]
    return f"{value}-changed"


if __name__ == "__main__":
    unittest.main()
