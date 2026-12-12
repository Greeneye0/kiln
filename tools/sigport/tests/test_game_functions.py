#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Tests of tools/sigport/game_functions.py: checking gameFunctions.json against newest build records or an exe,
reporting broken entries + affected capabilities/services, and exporting to the shared engine-map JSON format.

    python3 -I -m unittest discover -s tools/sigport/tests -p 'test_game_functions.py'
"""
import copy
import io
import json
import shutil
import sys
import tempfile
import unittest
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path
from unittest import mock

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[2]
sys.path.insert(0, str(HERE.parent))

import game_functions as gf  # noqa: E402


SCHEMA = {
    "registrySchema": 1,
    "registry": "gameFunctions",
    "typeName": "GameFunctions",
    "version": "0.1.0",
    "stability": "experimental",
    "experimentalId": "KILNX035",
    "kind": "function",
    "doc": "Test functions.",
    "entries": [
        {
            "id": "ui.gameUiFrame",
            "displayName": "Game UI Frame",
            "side": "client",
            "thread": "clientMain",
            "symbol": "ui/GameUiFrame",
            "callingConvention": "win64",
            "stability": "service",
            "modes": ["observe"],
            "capability": "ui.screens",
            "params": [{"name": "uiSystem", "type": "opaquePtr", "reg": "rcx"}],
            "returns": "void",
            "taps": [
                {
                    "name": "slotLoaded",
                    "symbol": "preview/UiSlotHook",
                    "mode": "observe",
                    "capability": "ui.character_preview_backend",
                    "reads": [{"name": "uiSlot", "reg": "rcx", "type": "opaquePtr"}],
                }
            ],
        },
        {
            "id": "items.equipItem",
            "displayName": "Equip Item",
            "side": "both",
            "thread": "jobWorker",
            "symbol": "items/EquipItem",
            "callingConvention": "win64",
            "stability": "advanced",
            "modes": ["call", "observe"],
            "capability": "items.equip",
            "params": [{"name": "resultOut", "type": "sretPtr", "reg": "rcx"}],
            "returns": "opaquePtr",
        },
        {
            "id": "server.tickOnly",
            "displayName": "Server Tick Only",
            "side": "server",
            "thread": "serverTick",
            "symbol": "world/SimStep",
            "callingConvention": "win64",
            "stability": "internal",
            "modes": ["observe"],
            "capability": "world.tick",
            "params": [],
            "returns": "void",
        },
    ],
}

LOCK = {
    "format": 1,
    "registries": {
        "gameFunctions": {
            "id": 54,
            "kind": "function",
            "version": "0.1.0",
            "fields": {
                "ui.gameUiFrame": {"id": 1, "since": "0.1.0", "kind": "function"},
                "items.equipItem": {"id": 2, "since": "0.1.0", "kind": "function"},
                "server.tickOnly": {"id": 3, "since": "0.1.0", "kind": "function"},
            },
            "retired": {},
        }
    },
    "retiredRegistries": {},
}


def make_repo(server_syms=None, client_syms=None, client_unresolved=None):
    root = Path(tempfile.mkdtemp(prefix="gf-sigport-"))
    (root / "schema" / "registry").mkdir(parents=True)
    (root / "sigdb" / "symbols" / "server.d").mkdir(parents=True)
    (root / "sigdb" / "symbols" / "client.d").mkdir(parents=True)
    (root / "sigdb" / "builds" / "server").mkdir(parents=True)
    (root / "sigdb" / "builds" / "client").mkdir(parents=True)

    (root / "schema" / "registry" / "gameFunctions.json").write_text(json.dumps(SCHEMA), encoding="utf-8")
    (root / "schema" / "registry" / "ids.lock.json").write_text(json.dumps(LOCK), encoding="utf-8")

    (root / "sigdb" / "symbols" / "server.json").write_text(json.dumps({
        "symbols": {"world/SimStep": {"find": []}},
        "constants": {}, "features": {},
    }), encoding="utf-8")
    (root / "sigdb" / "symbols" / "server.d" / "items.json").write_text(json.dumps({
        "symbols": {"items/EquipItem": {"find": []}},
        "constants": {}, "features": {},
    }), encoding="utf-8")
    (root / "sigdb" / "symbols" / "client.json").write_text(json.dumps({
        "symbols": {}, "constants": {}, "features": {},
    }), encoding="utf-8")
    (root / "sigdb" / "symbols" / "client.d" / "ui.json").write_text(json.dumps({
        "symbols": {"ui/GameUiFrame": {"find": []}},
        "constants": {}, "features": {},
    }), encoding="utf-8")
    (root / "sigdb" / "symbols" / "client.d" / "character-preview.json").write_text(json.dumps({
        "symbols": {"preview/UiSlotHook": {"find": []}},
        "constants": {}, "features": {},
    }), encoding="utf-8")

    srv_syms = {"items/EquipItem": "0x1b80a0", "world/SimStep": "0x100000"} if server_syms is None else server_syms
    cli_syms = {
        "ui/GameUiFrame": "0xbdc650",
        "preview/UiSlotHook": "0xbdc697",
        "items/EquipItem": "0x41a710",
    } if client_syms is None else client_syms

    # Write an older build record to confirm newest() picks the higher steam_build
    (root / "sigdb" / "builds" / "server" / ("1" * 64 + ".json")).write_text(json.dumps({
        "sha256": "1" * 64, "side": "server", "record": 2, "steam_build": 1000, "verified": True,
        "symbols": {}, "services": {},
    }), encoding="utf-8")
    (root / "sigdb" / "builds" / "server" / ("2" * 64 + ".json")).write_text(json.dumps({
        "sha256": "2" * 64, "side": "server", "record": 2, "steam_build": 2000, "verified": True,
        "symbols": srv_syms,
        "services": {
            "core": {"level": "lab", "symbols": {"world/SimStep": "lab" if "world/SimStep" in srv_syms else "unresolved"}},
            "items": {"level": "lab", "symbols": {"items/EquipItem": "lab" if "items/EquipItem" in srv_syms else "unresolved"}},
        },
    }), encoding="utf-8")

    cli_services = {
        "ui": {"level": "static", "symbols": {"ui/GameUiFrame": "static" if "ui/GameUiFrame" in cli_syms else "unresolved"}},
        "character-preview": {
            "level": "static",
            "symbols": {"preview/UiSlotHook": "static" if "preview/UiSlotHook" in cli_syms else "unresolved"},
        },
        "items": {"level": "static", "symbols": {"items/EquipItem": "static" if "items/EquipItem" in cli_syms else "unresolved"}},
    }
    if client_unresolved:
        for svc, reasons in client_unresolved.items():
            cli_services.setdefault(svc, {}).setdefault("unresolved", {}).update(reasons)

    (root / "sigdb" / "builds" / "client" / ("3" * 64 + ".json")).write_text(json.dumps({
        "sha256": "3" * 64, "side": "client", "record": 2, "steam_build": 2001, "verified": True,
        "symbols": cli_syms,
        "services": cli_services,
    }), encoding="utf-8")
    return root


class GameFunctionsSigportTests(unittest.TestCase):
    def test_check_passes_when_all_resolve(self):
        root = make_repo()
        try:
            buf = io.StringIO()
            with redirect_stdout(buf):
                rc = gf.main(["check", "--root", str(root)])
            self.assertEqual(rc, 0, buf.getvalue())
            self.assertIn("OK", buf.getvalue())
        finally:
            shutil.rmtree(root, ignore_errors=True)

    def test_check_reports_broken_entries_capabilities_and_services(self):
        root = make_repo(
            server_syms={"world/SimStep": "0x100000"},  # missing items/EquipItem on server
            client_syms={"ui/GameUiFrame": "0xbdc650", "items/EquipItem": "0x41a710"},  # missing tap preview/UiSlotHook
            client_unresolved={"character-preview": {"preview/UiSlotHook": "pattern had 0 matches"}},
        )
        try:
            buf = io.StringIO()
            with redirect_stdout(buf):
                rc = gf.main(["check", "--root", str(root)])
            out = buf.getvalue()
            self.assertEqual(rc, 1, out)
            self.assertIn("items.equipItem", out)
            self.assertIn("items/EquipItem", out)
            self.assertIn("items.equip", out)
            self.assertIn("ui.gameUiFrame.slotLoaded", out)
            self.assertIn("preview/UiSlotHook", out)
            self.assertIn("ui.character_preview_backend", out)
            self.assertIn("character-preview", out)
            self.assertIn("pattern had 0 matches", out)

            jbuf = io.StringIO()
            with redirect_stdout(jbuf):
                rc2 = gf.main(["check", "--root", str(root), "--json"])
            self.assertEqual(rc2, 1)
            payload = json.loads(jbuf.getvalue())
            self.assertFalse(payload["ok"])
            self.assertEqual(len(payload["broken"]), 2)
            by_sym = {b["symbol"]: b for b in payload["broken"]}
            self.assertEqual(by_sym["items/EquipItem"]["service"], "items")
            self.assertEqual(by_sym["items/EquipItem"]["capability"], "items.equip")
            self.assertEqual(by_sym["preview/UiSlotHook"]["service"], "character-preview")
            self.assertEqual(by_sym["preview/UiSlotHook"]["capability"], "ui.character_preview_backend")
        finally:
            shutil.rmtree(root, ignore_errors=True)

    def test_check_exe_mode(self):
        root = make_repo()
        try:
            fake_exe = root / "fake_client.exe"
            fake_exe.write_bytes(b"MZ")
            with mock.patch.object(gf.build_record, "resolve") as mres:
                mres.return_value = (
                    {
                        "@build/zone.stride": {"ok": True},  # resolved probe, no function address
                        "ui/GameUiFrame": {"ok": True, "rva": 0x1000},
                        "preview/UiSlotHook": {"ok": False, "error": "no match"},
                        "items/EquipItem": {"ok": True, "rva": 0x2000},
                    },
                    {}, {}, {},
                )
                buf = io.StringIO()
                with redirect_stdout(buf):
                    rc = gf.main(["check", "--root", str(root), "--side", "client", "--exe", str(fake_exe)])
                self.assertEqual(rc, 1, buf.getvalue())
                self.assertIn("preview/UiSlotHook", buf.getvalue())
                self.assertIn("no match", buf.getvalue())
        finally:
            shutil.rmtree(root, ignore_errors=True)

    def test_export_map_both_server_and_client(self):
        root = make_repo()
        try:
            out_both = root / "map-both.json"
            rc = gf.main(["export-map", "--root", str(root), "--side", "both", "--out", str(out_both)])
            self.assertEqual(rc, 0)
            doc = json.loads(out_both.read_text(encoding="utf-8"))
            self.assertEqual(doc["schema"], 1)
            self.assertEqual(doc["source"], "kiln/gameFunctions")
            self.assertEqual(doc["builds"]["server"]["steamBuild"], 2000)
            self.assertEqual(doc["builds"]["client"]["steamBuild"], 2001)
            by_id = {f["id"]: f for f in doc["functions"]}
            self.assertEqual(by_id["items.equipItem"]["stableId"], (54 << 16) | 2)
            self.assertEqual(by_id["items.equipItem"]["rva"], {"server": "0x1b80a0", "client": "0x41a710"})
            self.assertEqual(by_id["ui.gameUiFrame"]["taps"][0]["rva"], {"client": "0xbdc697"})

            # Server only filters out client-only entries
            buf_srv = io.StringIO()
            with redirect_stdout(buf_srv):
                rc_srv = gf.main(["export-map", "--root", str(root), "--side", "server"])
            self.assertEqual(rc_srv, 0)
            srv_doc = json.loads(buf_srv.getvalue())
            self.assertEqual(list(srv_doc["builds"].keys()), ["server"])
            srv_ids = [f["id"] for f in srv_doc["functions"]]
            self.assertNotIn("ui.gameUiFrame", srv_ids)
            self.assertIn("items.equipItem", srv_ids)
            self.assertIn("server.tickOnly", srv_ids)

            # Client only filters out server-only entries
            buf_cli = io.StringIO()
            with redirect_stdout(buf_cli):
                rc_cli = gf.main(["export-map", "--root", str(root), "--side", "client"])
            self.assertEqual(rc_cli, 0)
            cli_doc = json.loads(buf_cli.getvalue())
            self.assertEqual(list(cli_doc["builds"].keys()), ["client"])
            cli_ids = [f["id"] for f in cli_doc["functions"]]
            self.assertIn("ui.gameUiFrame", cli_ids)
            self.assertIn("items.equipItem", cli_ids)
            self.assertNotIn("server.tickOnly", cli_ids)
        finally:
            shutil.rmtree(root, ignore_errors=True)

    def test_shipped_repo_check_and_export(self):
        buf = io.StringIO()
        with redirect_stdout(buf):
            rc = gf.main(["check", "--root", str(REPO)])
        self.assertEqual(rc, 0, buf.getvalue())

        ebuf = io.StringIO()
        with redirect_stdout(ebuf):
            rc2 = gf.main(["export-map", "--root", str(REPO), "--side", "both"])
        self.assertEqual(rc2, 0)
        doc = json.loads(ebuf.getvalue())
        # every catalog entry is exported once (the count follows the catalog: 558 at Phase 5, 564 after 32.34's hooks)
        catalog = json.loads((REPO / "schema/registry/gameFunctions.json").read_text(encoding="utf-8"))["entries"]
        self.assertEqual(sorted(f["id"] for f in doc["functions"]), sorted(e["id"] for e in catalog))
        by_id = {f["id"]: f for f in doc["functions"]}
        self.assertIn("server", by_id["items.equipItem"]["rva"])
        self.assertIn("client", by_id["items.equipItem"]["rva"])
        self.assertIn("server", by_id["items.getItemVolume"]["rva"])
        self.assertIn("client", by_id["weather.sampleAt"]["rva"])
        self.assertEqual(len(by_id["combat.applyDamage"]["taps"]), 6)
        for tap in by_id["combat.applyDamage"]["taps"]:
            self.assertIn("server", tap["rva"])
            self.assertIn("client", tap["rva"])


if __name__ == "__main__":
    unittest.main()
