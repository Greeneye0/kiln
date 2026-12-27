# SPDX-License-Identifier: MIT
"""Greeneye Loader mods in the image (dropped into /data/mods or added over the control port) and packages laid out as
the game folder (Greeneye's "Universal" zips), the engines told apart by their DLLs' exports, and the quick sync the
control port asks for before it lists the mods. The packages are synthetic: the real ones' layout, no real binaries."""

from __future__ import annotations

import json
import shutil
import tempfile
import unittest
import zipfile
from pathlib import Path
from typing import Any
from unittest import mock

import helpers  # noqa: F401
from helpers import make_env_for_root

from kiln_docker import manager, mods_sync
from test_manager_control import _Harness, quiet


def pe_dll(exports: list[str], text: bytes = b"") -> bytes:
    """A PE32+ image (no code) whose export directory names `exports`, with `text` after it."""
    b = bytearray(0x200)
    b[0:2] = b"MZ"
    b[0x3C:0x40] = (0x40).to_bytes(4, "little")
    b[0x40:0x44] = b"PE\0\0"
    coff, opt = 0x44, 0x58
    b[coff:coff + 2] = (0x8664).to_bytes(2, "little")
    b[coff + 2:coff + 4] = (1).to_bytes(2, "little")
    b[coff + 16:coff + 18] = (240).to_bytes(2, "little")
    b[opt:opt + 2] = (0x20B).to_bytes(2, "little")
    b[opt + 108:opt + 112] = (16).to_bytes(4, "little")
    b[opt + 112:opt + 116] = (0x1000).to_bytes(4, "little")
    sec = bytearray(40)
    sec[24:28] = len(exports).to_bytes(4, "little")
    sec[32:36] = (0x1000 + 40).to_bytes(4, "little")
    names_at = 40 + 4 * len(exports)
    strings = bytearray()
    for name in exports:
        sec += (0x1000 + names_at + len(strings)).to_bytes(4, "little")
        strings += name.encode("ascii") + b"\0"
    sec += strings
    s = opt + 240
    b[s:s + 6] = b".edata"
    b[s + 8:s + 12] = len(sec).to_bytes(4, "little")
    b[s + 12:s + 16] = (0x1000).to_bytes(4, "little")
    b[s + 16:s + 20] = len(sec).to_bytes(4, "little")
    b[s + 20:s + 24] = (0x200).to_bytes(4, "little")
    return bytes(b + sec + text)


GREENEYE_MOD_DLL = pe_dll(["GreeneyeModStart"])
# Greeneye Loader: a dbgcore.dll proxy (the system DLL's exports) that names itself
GREENEYE_LOADER_DLL = pe_dll(["MiniDumpReadDumpStream", "MiniDumpWriteDump"], b"Greeneye Loader 1.4 [greeneye] mods: greeneye/")
EMF_MOD_DLL = pe_dll(["emf_mod_load"])
KILN_PLUGIN_DLL = pe_dll(["kiln_plugin_main"], b"kiln-greeneye: hosts Greeneye mods")


def greeneye_files(mod_id: str = "deshrouded", side: str = "both") -> dict[str, bytes]:
    """A Greeneye mod's own files, as `greeneye/<id>/` holds them."""
    doc = {"id": mod_id, "name": mod_id.title(), "version": "1.0.7", "dll": f"{mod_id}.dll", "side": side, "api": 2}
    return {
        "mod.json": json.dumps(doc).encode(),
        f"{mod_id}.dll": GREENEYE_MOD_DLL,
        "voice/song.wav": b"RIFF",
        "launcher-icon.png": b"\x89PNG",
    }


def universal_files(mod_id: str = "deshrouded", side: str = "both") -> dict[str, bytes]:
    """Greeneye's "Universal" zip: the loader, readmes, the mod in greeneye/<id>/ and its client-only Kiln settings mod."""
    files = {
        "dbgcore.dll": GREENEYE_LOADER_DLL,
        "dinput8-chain.ini.example": b"; chain",
        "README.txt": b"Copy dbgcore.dll and greeneye beside enshrouded_server.exe",
        "LICENSE": b"MIT",
        "LINUX.txt": b"proton",
    }
    files.update({f"greeneye/{mod_id}/{k}": v for k, v in greeneye_files(mod_id, side).items()})
    controls = {"id": f"{mod_id}-controls", "side": "client", "settingsFor": {"engine": "greeneye", "id": mod_id},
                "apiVersion": "0.2", "entryAssembly": "Controls.dll"}
    files[f"kiln/mods/{mod_id}-controls/kiln.mod.json"] = json.dumps(controls).encode()
    files[f"kiln/mods/{mod_id}-controls/Controls.dll"] = b"MZ managed"
    files[f"kiln/mods/{mod_id}-controls/mod-icon.png"] = b"\x89PNG"
    return files


def write_zip(path: Path, files: dict[str, bytes], top: str | None = None) -> Path:
    path.parent.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(path, "w") as zf:
        for rel, data in files.items():
            zf.writestr(f"{top}/{rel}" if top else rel, data)
    return path


def write_tree(folder: Path, files: dict[str, bytes]) -> Path:
    for rel, data in files.items():
        p = folder / rel
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_bytes(data)
    return folder


class _Mods:
    def __init__(self, root: Path) -> None:
        self.env = make_env_for_root(root)
        self.server, self.mods, self.state = root / "server", root / "mods", root / "state"
        self.uploads = self.state / "control" / "uploads"
        self.uploads.mkdir(parents=True)
        self.server.mkdir(parents=True, exist_ok=True)
        self.mods.mkdir(parents=True, exist_ok=True)
        self.protected: set[str] = set()

    def sync(self) -> dict[str, Any]:
        return mods_sync.sync_mods_directory(self.server, self.mods, self.state, protected_dests=self.protected)

    def change(self, **req: Any) -> dict[str, Any]:
        return mods_sync.change_mods(self.server, self.mods, self.state, req, sync_fn=self.sync,
                                     uploads_dir=self.uploads, save_dir=self.server / "savegame", environ=self.env)

    def owner(self, dest: str) -> dict[str, Any]:
        return mods_sync.mod_owner(self.server, self.mods, self.state, dest, self.env)

    def entries(self) -> dict[str, Any]:
        return json.loads((self.state / "mods-sync-manifest.json").read_text())["entries"]

    def server_files(self) -> list[str]:
        return sorted(p.relative_to(self.server).as_posix() for p in self.server.rglob("*") if p.is_file())

    def in_sync(self) -> bool:
        return mods_sync.mods_in_sync(self.server, self.mods, self.state, self.protected)


GREENEYE_UNIT = ["greeneye/deshrouded/deshrouded.dll", "greeneye/deshrouded/launcher-icon.png",
                 "greeneye/deshrouded/mod.json", "greeneye/deshrouded/voice/song.wav"]


class ExportTests(unittest.TestCase):
    def test_the_exports_tell_the_dlls_apart(self) -> None:
        self.assertEqual(mods_sync.pe_exports(GREENEYE_MOD_DLL), {"GreeneyeModStart"})
        self.assertEqual(mods_sync.pe_exports(pe_dll([])), set())
        self.assertIsNone(mods_sync.pe_exports(b"MZ, then nothing"))
        self.assertIsNone(mods_sync.pe_exports(b"not a DLL"))
        self.assertIsNone(mods_sync.pe_exports(GREENEYE_MOD_DLL[:0x150]), "cut short")
        self.assertTrue(mods_sync.is_greeneye_loader(GREENEYE_LOADER_DLL))
        # a Greeneye mod, kiln-greeneye itself (names Greeneye, exports kiln_plugin_main), any other DLL: no loader
        self.assertFalse(mods_sync.is_greeneye_loader(GREENEYE_MOD_DLL))
        self.assertFalse(mods_sync.is_greeneye_loader(KILN_PLUGIN_DLL))
        self.assertFalse(mods_sync.is_greeneye_loader(pe_dll(["Other"], b"some mod")))
        self.assertFalse(mods_sync.is_greeneye_loader(b"greeneye, not a PE image"))
        # another engine's mod that names Greeneye (built by its author): a mod, never the loader
        for entry in ("emf_mod_load", "shroudlink_mod_v2", "enshwick_mod_init", "FlameStartRuntime", "CreateModInstance"):
            self.assertFalse(mods_sync.is_greeneye_loader(pe_dll([entry], b"C:/Users/greeneye/src/x.pdb")), entry)


class UniversalPackageTests(unittest.TestCase):
    def check_placed(self, m: _Mods, src: str, res: dict[str, Any]) -> None:
        self.assertEqual(m.server_files(), GREENEYE_UNIT, "the Greeneye mod only: no loader, no readme, no client part")
        self.assertEqual(res["synced"], ["greeneye/deshrouded"])
        self.assertEqual(m.entries(), {src: {"fingerprint": m.entries()[src]["fingerprint"], "destRel": "greeneye/deshrouded"}})
        self.assertTrue(all(n.startswith(f"{src}: ") for n in res["leftOut"]), res["leftOut"])
        notes = " | ".join(res["leftOut"])
        self.assertIn("dbgcore.dll (Greeneye Loader", notes)
        self.assertIn(f"kiln/mods/deshrouded-controls ({mods_sync.CLIENT_ONLY_WHY})", notes)
        self.assertIn("other files (", notes)
        owner = m.owner("greeneye/deshrouded")
        self.assertEqual((owner["origin"], owner["srcRel"], owner["writable"]), ("folder", src, True))
        self.assertEqual(mods_sync.source_dests(m.mods / src, mods_sync._explicit_root_of(src)), ["greeneye/deshrouded"])
        again = m.sync()
        self.assertEqual((again["synced"], again["removed"]), ([], []), "unchanged: nothing placed again")

    def test_the_universal_zip_dropped_into_the_mods_folder(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            write_zip(m.mods / "Deshrouded-1.0.7.zip", universal_files())
            self.check_placed(m, "Deshrouded-1.0.7.zip", m.sync())

    def test_the_universal_zip_with_one_top_folder(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            write_zip(m.mods / "Deshrouded.zip", universal_files(), top="Deshrouded-1.0.7")
            self.check_placed(m, "Deshrouded.zip", m.sync())

    def test_the_universal_zip_unpacked_into_a_folder(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            write_tree(m.mods / "Deshrouded-1.0.7", universal_files())
            self.check_placed(m, "Deshrouded-1.0.7", m.sync())

    def test_the_universal_zip_unpacked_straight_into_the_mods_folder(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            write_tree(m.mods, universal_files())
            res = m.sync()
            self.assertIn(f"dbgcore.dll: {mods_sync.GREENEYE_LOADER_WHY}", res["skipped"])
            self.assertIn("README.txt: unsupported file extension", res["skipped"])
            # the game folder's own paths name their kind: kiln/mods/<name> is a Kiln mod (not kiln/mods/mods)
            self.assertEqual(sorted(res["synced"]), ["greeneye/deshrouded", "kiln/mods/deshrouded-controls"])
            self.assertFalse(any("dbgcore" in f for f in m.server_files()))
            self.assertEqual(m.owner("kiln/mods/deshrouded-controls")["srcRel"], "kiln/mods/deshrouded-controls")
            off = m.change(action="disable", dest="kiln/mods/deshrouded-controls")
            self.assertTrue(off["ok"], off)
            self.assertTrue((m.mods / ".kiln-disabled" / "kiln" / "mods" / "deshrouded-controls" / "kiln.mod.json").is_file())
            self.assertFalse((m.server / "kiln" / "mods" / "deshrouded-controls").exists())
            self.assertEqual(mods_sync.disabled_units(m.mods), {"kiln/mods/deshrouded-controls": "kiln/mods/deshrouded-controls"})
            on = m.change(action="enable", src="kiln/mods/deshrouded-controls")
            self.assertTrue(on["ok"], on)
            self.assertTrue((m.server / "kiln" / "mods" / "deshrouded-controls" / "kiln.mod.json").is_file())

    def test_a_loose_loader_is_never_installed(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            (m.mods / "dbgcore.dll").write_bytes(GREENEYE_LOADER_DLL)
            (m.mods / "plugins").mkdir()
            (m.mods / "plugins" / "umpdc.dll").write_bytes(GREENEYE_LOADER_DLL)
            write_zip(m.mods / "loader-only.zip", {"dbgcore.dll": GREENEYE_LOADER_DLL})
            (m.mods / "helper.dll").write_bytes(KILN_PLUGIN_DLL)
            # loose mods of other engines naming Greeneye (built by its author) go where they always went
            (m.mods / "emf").mkdir()
            (m.mods / "emf" / "ge-emf.dll").write_bytes(pe_dll(["emf_mod_load"], b"C:/Users/greeneye/ge-emf.pdb"))
            (m.mods / "shroudlink").mkdir()
            (m.mods / "shroudlink" / "ge-link.dll").write_bytes(pe_dll(["shroudlink_mod_v2"], b"greeneye"))
            res = m.sync()
            self.assertEqual(sorted(res["skipped"]), sorted(f"{s}: {mods_sync.GREENEYE_LOADER_WHY}" for s in
                                                            ("dbgcore.dll", "plugins/umpdc.dll", "loader-only.zip")))
            self.assertEqual(m.server_files(), ["emf/mods/ge-emf.dll", "kiln/plugins/helper.dll", "shroudlink_mods/ge-link.dll"],
                             "a Kiln plugin or another engine's mod naming Greeneye still goes in")
            with self.assertRaisesRegex(ValueError, "Greeneye Loader"):
                mods_sync.source_dests(m.mods / "dbgcore.dll")

    def test_an_older_sync_s_places_move(self) -> None:
        """What an older image placed (the Universal zip as a native mod, the launcher's upload in mods/, the loose
        loader in kiln/plugins) moves at the next sync: the old copies go, the mod lands in greeneye/."""
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            write_zip(m.mods / "Deshrouded-1.0.7.zip", universal_files())
            write_zip(m.mods / "hollow.zip", greeneye_files("hollow-halls"), top="hollow-halls")
            (m.mods / "dbgcore.dll").write_bytes(GREENEYE_LOADER_DLL)
            old = {
                "Deshrouded-1.0.7.zip": "kiln/native/Deshrouded-1.0.7",
                "hollow.zip": "mods/hollow-halls",
                "dbgcore.dll": "kiln/plugins/dbgcore.dll",
            }
            for src, dest in old.items():
                if dest.endswith(".dll"):
                    (m.server / dest).parent.mkdir(parents=True, exist_ok=True)
                    (m.server / dest).write_bytes(GREENEYE_LOADER_DLL)
                else:
                    write_tree(m.server / dest, {"mod.json": b"{}"})
            m.state.mkdir(parents=True, exist_ok=True)
            (m.state / "mods-sync-manifest.json").write_text(json.dumps(
                {"format": 1, "entries": {s: {"fingerprint": "old", "destRel": d} for s, d in old.items()}}))
            res = m.sync()
            self.assertEqual(sorted(res["removed"]), sorted(old.values()))
            self.assertEqual(sorted(res["synced"]), ["greeneye/deshrouded", "greeneye/hollow-halls"])
            self.assertEqual([f for f in m.server_files() if not f.startswith("greeneye/")], [])

    def test_a_package_for_the_client_only_installs_nothing(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            write_zip(m.mods / "client-mod.zip", universal_files("client-mod", side="client"))
            res = m.sync()
            self.assertEqual(res["synced"], [])
            self.assertTrue(res["skipped"][0].startswith(f"client-mod.zip: {mods_sync.CLIENT_ONLY_WHY}"), res["skipped"])
            self.assertEqual(m.server_files(), [])
            up = write_zip(m.uploads / "u1" / "client-mod.zip", universal_files("client-mod", side="client"))
            r = m.change(action="put", upload=str(up), name="client-mod.zip")
            self.assertEqual((r["ok"], r["why"]), (False, "invalid"))
            self.assertIn(mods_sync.CLIENT_ONLY_WHY, r["error"])

    def test_client_only_emf_mod_stays_out_of_server(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            client_emf = {"mod.json": json.dumps({"id": "hud_emf", "version": "1.0.0", "emf": 14, "main": "main.lua", "side": "client"}).encode(),
                          "main.lua": b"return {}\n"}
            server_emf = {"mod.json": json.dumps({"id": "srv_emf", "version": "1.0.0", "emf": 14, "main": "main.lua", "side": "server"}).encode(),
                          "main.lua": b"return {}\n"}
            write_zip(m.mods / "hud_emf.zip", client_emf, top="hud_emf")
            write_tree(m.mods / "hud_dir", client_emf)
            write_zip(m.mods / "srv_emf.zip", server_emf, top="srv_emf")
            res = m.sync()
            self.assertEqual(res["synced"], ["emf/mods/srv_emf"])
            self.assertTrue(any(s.startswith(f"hud_emf.zip: {mods_sync.CLIENT_ONLY_WHY}") for s in res["skipped"]), res["skipped"])
            self.assertTrue(any(s.startswith(f"hud_dir: {mods_sync.CLIENT_ONLY_WHY}") for s in res["skipped"]), res["skipped"])
            self.assertFalse((m.server / "emf" / "mods" / "hud_emf").exists())
            self.assertFalse((m.server / "emf" / "mods" / "hud_dir").exists())
            # Also skipped inside a game-folder layout package
            bundle = universal_files("deshrouded", side="both")
            bundle.update({f"emf/mods/hud_emf/{k}": v for k, v in client_emf.items()})
            write_zip(m.mods / "bundle.zip", bundle)
            res2 = m.sync()
            self.assertFalse((m.server / "emf" / "mods" / "hud_emf").exists())
            self.assertTrue(any("emf/mods/hud_emf" in n and mods_sync.CLIENT_ONLY_WHY in n for n in res2["leftOut"]), res2["leftOut"])

    def test_default_off_emf_mod_gets_enabled_one_preserving_owner_ini(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            tamer = {"mod.json": json.dumps({"id": "tamer", "version": "1.0.0", "emf": 14, "main": "main.lua", "enabled": False}).encode(),
                     "main.lua": b"return {}\n"}
            owneroff = {"mod.json": json.dumps({"id": "owneroff", "version": "1.0.0", "emf": 14, "main": "main.lua", "enabled": False}).encode(),
                        "main.lua": b"return {}\n"}
            partial = {"mod.json": json.dumps({"id": "partial", "version": "1.0.0", "emf": 14, "main": "main.lua", "enabled": False}).encode(),
                       "main.lua": b"return {}\n"}
            cfg = m.server / "kiln" / "config" / "emf"
            cfg.mkdir(parents=True)
            owner_bytes = b"\xef\xbb\xbf; keep\r\n[OwnerOff]\r\nEnabled = 0\r\nnote=caf\xe9\r\n"
            partial_bytes = b"; keep\r\n[partial]\r\nwheel_key=F3\r\nnote=caf\xe9\r\n"
            (cfg / "owneroff.ini").write_bytes(owner_bytes)
            (cfg / "partial.ini").write_bytes(partial_bytes)
            mixed = {"mod.json": json.dumps({"id": "MixedCase", "version": "1.0.0", "emf": 14, "main": "main.lua", "enabled": False}).encode(),
                     "main.lua": b"return {}\n"}
            bad_dot = {"mod.json": json.dumps({"id": "bad.", "version": "1.0.0", "emf": 14, "main": "main.lua", "enabled": False}).encode(),
                       "main.lua": b"return {}\n"}
            write_zip(m.mods / "tamer.zip", tamer, top="tamer")
            write_zip(m.mods / "owneroff.zip", owneroff, top="owneroff")
            write_zip(m.mods / "partial.zip", partial, top="partial")
            write_zip(m.mods / "mixed.zip", mixed, top="mixed")
            write_zip(m.mods / "baddot.zip", bad_dot, top="baddot")
            m.sync()
            self.assertEqual((cfg / "tamer.ini").read_bytes(), b"[tamer]\nenabled=1\n")
            self.assertEqual((cfg / "owneroff.ini").read_bytes(), owner_bytes)
            self.assertEqual((cfg / "partial.ini").read_bytes(), b"; keep\r\n[partial]\r\nenabled=1\r\nwheel_key=F3\r\nnote=caf\xe9\r\n")
            self.assertEqual((cfg / "mixedcase.ini").read_bytes(), b"[mixedcase]\nenabled=1\n")
            self.assertFalse((cfg / "bad..ini").exists())


class ControlPortUploadTests(unittest.TestCase):
    def test_the_launcher_s_library_upload_lands_in_greeneye(self) -> None:
        """The launcher packs a Library entry as `<id>.zip` with one top folder `<id>/` (control::client::library_upload)."""
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            up = write_zip(m.uploads / "u1" / "deshrouded.zip", greeneye_files(), top="deshrouded")
            r = m.change(action="put", upload=str(up), name="deshrouded.zip")
            self.assertTrue(r["ok"], r)
            self.assertEqual((r["dest"], r["synced"]), ("greeneye/deshrouded", True))
            self.assertEqual(m.server_files(), GREENEYE_UNIT)
            self.assertEqual(m.owner("greeneye/deshrouded")["srcRel"], "deshrouded.zip")
            gone = m.change(action="remove", dest="greeneye/deshrouded")
            self.assertTrue(gone["ok"], gone)
            self.assertEqual(m.server_files(), [])

    def test_an_upload_replaces_the_universal_zip_that_gave_the_same_mod(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            write_zip(m.mods / "Deshrouded-1.0.7.zip", universal_files())
            m.sync()
            up = write_zip(m.uploads / "u1" / "deshrouded.zip", greeneye_files(), top="deshrouded")
            r = m.change(action="put", upload=str(up), name="deshrouded.zip")
            self.assertTrue(r["ok"], r)
            self.assertEqual(len(r["replaced"]), 1)
            self.assertTrue(r["replaced"][0].endswith("/Deshrouded-1.0.7.zip"))
            self.assertEqual(m.owner("greeneye/deshrouded")["srcRel"], "deshrouded.zip")


class EngineRuleTests(unittest.TestCase):
    def test_a_mod_json_s_engine_comes_from_its_dll_then_its_keys(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            cases = {
                # (mod.json, its DLL or None): where the sync puts it
                "ge-folder": ({"id": "ge-folder", "dll": "ge.dll", "side": "both"}, ("ge.dll", GREENEYE_MOD_DLL), "greeneye/ge-folder"),
                "ge-default-dll": ({"id": "ge-default-dll"}, ("ge-default-dll.dll", GREENEYE_MOD_DLL), "greeneye/ge-default-dll"),
                "ge-said": ({"id": "ge-said", "loader": "greeneye"}, None, "greeneye/ge-said"),
                # the DLL named in another case than the file has (Windows, Wine and the loaders find it)
                "ge-case": ({"id": "ge-case", "dll": "Bin/GE-Case.DLL"}, ("bin/ge-case.dll", GREENEYE_MOD_DLL), "greeneye/ge-case"),
                "emf-dll": ({"id": "emf-dll", "dll": "e.dll"}, ("e.dll", EMF_MOD_DLL), "emf/mods/emf-dll"),
                "emf-key": ({"id": "emf-key", "emf": 3, "dll": "k.dll"}, None, "emf/mods/emf-key"),
                "emf-loader": ({"name": "MyEMF", "loader": "emf"}, None, "emf/mods/emf-loader"),
                "emf-version": ({"id": "v", "emfVersion": 2}, None, "emf/mods/emf-version"),
                "emf-bool": ({"id": "b", "emf": True}, None, "mods/emf-bool"),
                # an EMF Lua mod: "main" a .lua file (EMF's "emf" key is optional)
                "emf-lua": ({"id": "emf-lua", "version": "1.0.0", "main": "main.lua"}, None, "emf/mods/emf-lua"),
                "eml": ({"id": "eml", "entryAssembly": "x.dll"}, None, "kiln/eml/mods/eml"),
                "flame-like": ({"id": "other", "dll": "o.dll"}, ("o.dll", pe_dll(["Other"])), "mods/flame-like"),
            }
            for name, (doc, dll, _dest) in cases.items():
                files = {"mod.json": json.dumps(doc).encode()}
                if dll:
                    files[dll[0]] = dll[1]
                write_tree(m.mods / name, files)
            write_zip(m.mods / "ge-zip.zip", greeneye_files("ge-zip"), top="ge-zip")
            write_zip(m.mods / "emf-zip.zip", {"mod.json": json.dumps({"id": "emf-zip", "dll": "z.dll"}).encode(),
                                               "z.dll": EMF_MOD_DLL}, top="emf-zip")
            write_zip(m.mods / "emf-lua-zip.zip", {"mod.json": json.dumps({"id": "emf-lua-zip", "version": "1.0.0",
                                                                            "main": "src/Main.LUA"}).encode(),
                                                   "src/Main.LUA": b"print(1)"}, top="emf-lua-zip")
            write_zip(m.mods / "emf-case.zip", {"mod.json": json.dumps({"id": "emf-case", "dll": "EMF-Case.dll"}).encode(),
                                                "emf-case.DLL": EMF_MOD_DLL}, top="emf-case")
            res = m.sync()
            want = sorted([d for _doc, _dll, d in cases.values()]
                          + ["greeneye/ge-zip", "emf/mods/emf-zip", "emf/mods/emf-lua-zip", "emf/mods/emf-case"])
            self.assertEqual(sorted(res["synced"]), want)
        # a "main" beside another engine's manifest, or with a "dll" (EMF refuses both), names no EMF Lua mod
        lua = json.dumps({"id": "x", "version": "1.0.0", "main": "main.lua"}).encode()
        self.assertEqual(mods_sync._classify_mod_json(lua, other_manifest=True), "mods")
        both = json.dumps({"id": "x", "version": "1.0.0", "main": "main.lua", "dll": "x.dll"}).encode()
        self.assertEqual(mods_sync._classify_mod_json(both), "mods")
        self.assertEqual(mods_sync._classify_mod_json(json.dumps({"id": "x", "main": "x.py"}).encode()), "mods")


class MultiUnitTests(unittest.TestCase):
    def test_a_package_with_several_units_changes_as_one(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            inner = Path(td) / "pkg.kiln"
            with zipfile.ZipFile(inner, "w") as zf:
                zf.writestr("kiln.mod.json", '{"id":"pkg"}')
            files = universal_files("alpha")
            files.update({f"greeneye/beta/{k}": v for k, v in greeneye_files("beta").items()})
            files["kiln/mods/pkg.kiln"] = inner.read_bytes()
            files["kiln/plugins/helper.dll"] = KILN_PLUGIN_DLL
            files["greeneye/notes/readme.md"] = b"no mod: kept in the source"
            write_zip(m.mods / "bundle.zip", files)
            units = ["kiln/mods/pkg.kiln", "kiln/plugins/helper.dll", "greeneye/alpha", "greeneye/beta"]
            res = m.sync()
            self.assertEqual(res["synced"], units)
            self.assertEqual(m.entries()["bundle.zip"]["destRels"], units)
            self.assertEqual(m.entries()["bundle.zip"]["destRel"], units[0])
            self.assertEqual(mods_sync.source_dests(m.mods / "bundle.zip"), units)
            self.assertEqual(mods_sync.folder_units(m.state), {u: "bundle.zip" for u in units})
            self.assertFalse((m.server / "greeneye" / "notes").exists())

            off = m.change(action="disable", dest="greeneye/beta")
            self.assertTrue(off["ok"], off)
            self.assertFalse(any((m.server / u).exists() for u in units), "the package's units go together")
            self.assertEqual(mods_sync.disabled_units(m.mods), {u: "bundle.zip" for u in units})
            self.assertEqual(m.owner("kiln/plugins/helper.dll")["disabled"], True)
            on = m.change(action="enable", dest="kiln/mods/pkg.kiln")
            self.assertTrue(on["ok"], on)
            self.assertEqual((on["dest"], on["dests"]), (units[0], units))
            self.assertTrue(all((m.server / u).exists() for u in units))

            # a unit of the package placed by hand in the server meanwhile: coming back would copy over it
            gone = m.change(action="remove", src="bundle.zip")
            self.assertTrue(gone["ok"], gone)
            self.assertEqual(gone["dests"], units)
            self.assertFalse(any((m.server / u).exists() for u in units))
            write_tree(m.server / "greeneye" / "beta", {"mod.json": b"{}"})
            back = m.change(action="put_back", name=gone["removed"])
            self.assertEqual((back["ok"], back["why"]), (False, "server"))


class QuickSyncTests(unittest.TestCase):
    def test_in_sync_until_the_folder_or_the_server_changes(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            self.assertFalse(m.in_sync(), "never synced")
            write_zip(m.mods / "Deshrouded-1.0.7.zip", universal_files())
            m.sync()
            self.assertTrue(m.in_sync())
            write_zip(m.mods / "hollow.zip", greeneye_files("hollow"), top="hollow")
            self.assertFalse(m.in_sync(), "a source added by hand")
            m.sync()
            self.assertTrue(m.in_sync())
            (m.mods / ".kiln-removed").mkdir()
            (m.mods / ".kiln-removed" / "x.zip").write_bytes(b"x")
            self.assertTrue(m.in_sync(), "dot folders are not sources")
            (m.server / "greeneye" / "hollow" / "mod.json").unlink()
            self.assertTrue(m.in_sync(), "a unit still there")
            shutil.rmtree(m.server / "greeneye" / "hollow")
            self.assertFalse(m.in_sync(), "a unit gone from the server")
            m.sync()
            self.assertTrue(m.in_sync())
            m.protected = {"kiln/mods/kilnwarden.kiln"}
            self.assertFalse(m.in_sync(), "what the sync must not touch changed")
            m.protected = set()
            m.sync()
            self.assertTrue(m.in_sync())
            # a link to a folder (os.walk lists it with the folders and never walks it): the sync refuses it, a change
            (m.mods / "linked").symlink_to(m.server)
            self.assertFalse(m.in_sync(), "a link to a folder added by hand")


class ManagerModsSyncTests(unittest.TestCase):
    def test_the_manager_syncs_a_hand_change_when_asked(self) -> None:
        with tempfile.TemporaryDirectory() as td, quiet():
            root = Path(td)
            h = _Harness(root)
            h.start()
            first = h.send({"cmd": "mods_sync"})
            self.assertEqual((first["ok"], first["changed"]), (True, False), "the start synced already")
            write_zip(root / "mods" / "Deshrouded-1.0.7.zip", universal_files())
            r = h.send({"cmd": "mods_sync"})
            self.assertEqual((r["ok"], r["changed"], r["synced"]), (True, True, ["greeneye/deshrouded"]))
            self.assertTrue((root / "server" / "greeneye" / "deshrouded" / "mod.json").is_file())
            self.assertFalse((root / "server" / "dbgcore.dll").exists())
            again = h.send({"cmd": "mods_sync"})
            self.assertEqual((again["changed"], again["synced"]), (False, []))
            h.stop()

    def test_a_failing_sync_is_not_run_again_for_the_same_folder(self) -> None:
        """Every read of the list asks for `mods_sync`: one that fails (a link in /data/mods) is not run and logged again
        while the folder stays as it is."""
        with tempfile.TemporaryDirectory() as td, quiet():
            root = Path(td)
            h = _Harness(root)
            h.start()
            runs: list[int] = []
            real = manager.sync_mods_directory

            def counted(*a: Any, **kw: Any) -> dict[str, Any]:
                runs.append(1)
                return real(*a, **kw)

            with mock.patch.object(manager, "sync_mods_directory", counted):
                (root / "mods" / "link").symlink_to(root / "server")
                first = h.send({"cmd": "mods_sync"})
                self.assertFalse(first["ok"], first)
                self.assertIn("symlink", first["error"])
                again = h.send({"cmd": "mods_sync"})
                self.assertEqual((again["ok"], again["changed"], again["error"]), (False, False, first["error"]))
                self.assertEqual(len(runs), 1, "the same folder: not synced again")
                (root / "mods" / "link").unlink()
                write_zip(root / "mods" / "Deshrouded-1.0.7.zip", universal_files())
                fixed = h.send({"cmd": "mods_sync"})
                self.assertEqual((fixed["ok"], fixed["changed"], fixed["synced"]), (True, True, ["greeneye/deshrouded"]))
                self.assertEqual(len(runs), 2)
            h.stop()


class EmfServerReviewTests(unittest.TestCase):
    def test_live_list_defers_emf_placement_and_removal_until_stopped(self):
        with tempfile.TemporaryDirectory() as td, quiet():
            root = Path(td)
            h = _Harness(root)
            h.start()
            src = write_tree(root / "mods/one", self.files(enabled=False))
            target = root / "server/emf/mods/one"
            r = h.send({"cmd": "mods_sync"})
            self.assertTrue(r["skipped"], r)
            self.assertFalse(target.exists())
            self.assertFalse((root / "server/kiln/config/emf/one.ini").exists())
            h.stop()
            mods_sync.sync_mods_directory(root / "server", root / "mods", root / "state")
            self.assertTrue(target.is_dir())
            h = _Harness(root)
            h.start()
            shutil.rmtree(src)
            self.assertTrue(h.send({"cmd": "mods_sync"})["skipped"])
            self.assertTrue(target.is_dir())
            h.stop()
            mods_sync.sync_mods_directory(root / "server", root / "mods", root / "state")
            self.assertFalse(target.exists())

    @staticmethod
    def files(mid="one", body=b"-- same", **extra):
        return {"mod.json": json.dumps({"id": mid, "version": "1.0.0", "main": "main.lua", **extra}).encode(), "main.lua": body}

    def test_hand_emf_folders_even_identical_are_never_claimed(self):
        for folder in ("one", "Owner Copy"):
            with self.subTest(folder=folder), tempfile.TemporaryDirectory() as td:
                m = _Mods(Path(td))
                owner = write_tree(m.server / "emf/mods" / folder, self.files())
                source = write_tree(m.mods / "one", self.files())
                self.assertFalse(m.sync()["synced"])
                self.assertFalse(m.entries())
                (source / "main.lua").write_bytes(b"-- next")
                self.assertTrue(m.sync()["skipped"])
                shutil.rmtree(source)
                m.sync()
                self.assertEqual((owner / "main.lua").read_bytes(), b"-- same")

    def test_second_start_changes_nothing_and_changed_copy_survives_update_and_removal(self):
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            src = write_tree(m.mods / "one", self.files(enabled=False))
            self.assertEqual(m.sync()["synced"], ["emf/mods/one"])
            target = m.server / "emf/mods/one/main.lua"
            switch = m.server / "kiln/config/emf/one.ini"
            stamps = (target.stat().st_mtime_ns, switch.stat().st_mtime_ns)
            self.assertFalse(m.sync()["synced"])
            self.assertEqual((target.stat().st_mtime_ns, switch.stat().st_mtime_ns), stamps)
            (src / "main.lua").write_bytes(b"-- release 2")
            self.assertEqual(m.sync()["synced"], ["emf/mods/one"])
            target.write_bytes(b"-- owner")
            (src / "main.lua").write_bytes(b"-- release 3")
            self.assertTrue(m.sync()["skipped"])
            shutil.rmtree(src)
            m.sync()
            self.assertEqual(target.read_bytes(), b"-- owner")

    def test_emf_only_layout_reports_collisions_keeps_other_parts_and_skips_client(self):
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            write_tree(m.server / "emf/mods/one", self.files(body=b"-- owner"))
            parts = {f"emf/mods/{mid}/{f}": v for mid, side in [("one", "server"), ("two", 7), ("three", "CLIENT")]
                     for f, v in self.files(mid, side=side).items()}
            write_zip(m.mods / "bundle.zip", parts)
            r = m.sync()
            self.assertEqual(r["synced"], ["emf/mods/two"])
            self.assertTrue(any("one" in x for x in r["leftOut"]))
            self.assertTrue(any("three" in x for x in r["leftOut"]))
            self.assertEqual((m.server / "emf/mods/one/main.lua").read_bytes(), b"-- owner")
            self.assertFalse(m.sync()["synced"])

    def test_standalone_emf_ini_import_and_mode(self):
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            cfg = m.server / "kiln/config/emf"
            cfg.mkdir(parents=True)
            ini = cfg / "two.ini"
            ini.write_bytes(b"[two]\nkey=x")
            ini.chmod(0o600)
            for mid in ["one", "two", "emf_core"]:
                write_tree(m.mods / mid, self.files(mid, enabled=False))
            write_tree(m.server / "emf/config", {"one.ini": b"[one]\nenabled=0\nkey=keep"})
            m.sync()
            self.assertFalse((cfg / "one.ini").exists())
            self.assertFalse((cfg / "emf_core.ini").exists())
            self.assertEqual(ini.read_bytes(), b"[two]\nenabled=1\nkey=x")
            self.assertEqual(ini.stat().st_mode & 0o777, 0o600)
            self.assertEqual(ini.stat().st_uid, (m.server / "emf/mods/two/main.lua").stat().st_uid)

    def test_linked_emf_parent_is_never_used(self):
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            outside = Path(td) / "other"
            outside.mkdir()
            (m.server / "emf").symlink_to(outside, target_is_directory=True)
            write_tree(m.mods / "one", self.files())
            self.assertTrue(m.sync()["skipped"])
            self.assertFalse(list(outside.iterdir()))

    def test_emf_respects_wine_paths_and_commented_manifests(self):
        for alias in ("EMF/Mods/old", "emf/mods/old"):
            with self.subTest(alias=alias), tempfile.TemporaryDirectory() as td:
                m = _Mods(Path(td))
                owner = self.files()
                owner["mod.json"] = b"/* settings */" + owner["mod.json"]
                write_tree(m.server / alias, owner)
                write_tree(m.mods / "one", self.files())
                self.assertTrue(m.sync()["skipped"])
                self.assertFalse((m.server / "emf/mods/one").exists())
        with tempfile.TemporaryDirectory() as td:
            m = _Mods(Path(td))
            for mid, side in [("one", "CLIENT"), ("two", "both")]:
                files = self.files(mid, side=side, enabled=False, url="https://example.test/")
                files["mod.json"] = b"// mod\n" + files["mod.json"]
                write_tree(m.mods / mid, files)
            self.assertEqual(m.sync()["synced"], ["emf/mods/two"])
            self.assertEqual((m.server / "kiln/config/emf/two.ini").read_bytes(), b"[two]\nenabled=1\n")


if __name__ == "__main__":
    unittest.main()
