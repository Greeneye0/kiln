#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Game-record verification for per-slot gear visibility across all pinned sigdb dumps.

Checks offline committed sigdb/types/{client,server}/*.json and sigdb/programs/{client,server}/*.json
without reading any game executable:
  1. keen::ecs::PlayerState.playerStateMask resolves to 4-byte Bitmask32<keen::ecs::PlayerFlags> inside PlayerState.
  2. All five keen::ecs::PlayerFlags Hide* enumerators exist, are distinct bits < 32, and do not collide with any
     other PlayerFlags bit.
  3. keen::ecs::PlayerInput.fromClientSettings.flags resolves to Bitmask16<keen::ecs::PlayerSettingFlags> with the
     same five Hide* names (records the live-client verification dependency with player_control).
  3b. The hold on the player's own Hide settings (0.2.0-dev.33.4) finds PlayerInput.fromClientSettings.flags by name: the
     settings struct lies inside PlayerInput, flags is a 2-byte mask inside it, and the five PlayerSettingFlags Hide*
     bits are distinct and below 16 (the layout kiln.players resolves at runtime, validate_settings_layout).
  3c. `player_control_not_predicted` reads PlayerInput and writes PlayerState on every pinned dump. That program is what
     copies the five settings bits into PlayerState every step (server 27235125: calls 0xe0350 at 0xd17d1; docs/re/player-state.md,
     "Hide settings"), which is why a PlayerState write alone is undone for a player with a client.
  4. On every pinned program dump, PlayerState has server-side writers (!(flags & 1)) and client-world readers
     (flags & 1), including render_equipment_models_ag2 and local_player_ui_render_setup, satisfying the engine's
     FinalizePrograms replication condition (usage & 0x11 == 0x11), while equipment_visuals reads PlayerState and
     writes Equipment. These declarations do not establish field copies, packet delivery or visible results.
"""
import glob
import json
import os
import unittest

REPO = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", "..", "..", ".."))
HIDE_NAMES = (
    "HideHelmet",
    "HideUpperbodyArmour",
    "HideLowerbodyArmour",
    "HideFeetArmour",
    "HideGloves",
)


def resolve_typedef(by_qn, qn):
    cur = by_qn.get(qn)
    for _ in range(8):
        if cur is None or cur.get("kind") != 17:  # KILN_TYPE_TYPEDEF
            return cur
        cur = by_qn.get(cur.get("inner"))
    return None


class GearVisibilitySigdbTest(unittest.TestCase):
    def test_all_pinned_type_dumps_match_gear_visibility_contract(self):
        files = sorted(glob.glob(os.path.join(REPO, "sigdb", "types", "*", "*.json")))
        checked = set()
        for path in files:
            with open(path, encoding="utf-8") as fh:
                data = json.load(fh)
            by_qn = {t["qualifiedName"]: t for t in data.get("types", []) if "qualifiedName" in t}
            if "keen::ecs::PlayerState" not in by_qn:
                # Partial legacy 9-type dump (c5c9fe50...) predates full reflection dumps.
                self.assertTrue(os.path.basename(path).startswith("c5c9fe50"), path)
                continue
            checked.add((data["side"], data["exe_sha256"]))

            ps = by_qn["keen::ecs::PlayerState"]
            self.assertEqual(ps.get("kind"), 18, path)  # Struct
            ps_size = ps["size"]
            mask_fields = [f for f in ps.get("fields", []) if f["name"] == "playerStateMask"]
            self.assertEqual(len(mask_fields), 1, path)
            mf = mask_fields[0]
            mask_ty = resolve_typedef(by_qn, mf["type"])
            self.assertIsNotNone(mask_ty, path)
            self.assertEqual(mask_ty.get("kind"), 15, path)  # KILN_TYPE_BITMASK32
            self.assertEqual(mask_ty.get("size"), 4, path)
            self.assertEqual(mask_ty.get("inner"), "keen::ecs::PlayerFlags", path)
            self.assertGreaterEqual(mf["offset"], 0, path)
            self.assertLessEqual(mf["offset"] + 4, ps_size, path)

            pf = by_qn["keen::ecs::PlayerFlags"]
            self.assertEqual(pf.get("kind"), 12, path)  # Enum
            pf_vals = {v["name"]: v["value"] for v in pf.get("values", [])}
            hide_bits = set()
            for name in HIDE_NAMES:
                self.assertIn(name, pf_vals, f"{path}: missing PlayerFlags.{name}")
                bit = pf_vals[name]
                self.assertGreaterEqual(bit, 0, path)
                self.assertLess(bit, 32, path)
                self.assertNotIn(bit, hide_bits, f"{path}: duplicate bit for {name}")
                hide_bits.add(bit)
            # Every other PlayerFlags bit must be disjoint from the five gear visibility bits.
            for name, val in pf_vals.items():
                if name not in HIDE_NAMES:
                    self.assertNotIn(val, hide_bits, f"{path}: {name} collides with hide bit {val}")

            # Record PlayerInput.fromClientSettings.flags (PlayerSettingFlags) presence on all pinned builds.
            pi = by_qn["keen::ecs::PlayerInput"]
            fcs_fields = [f for f in pi.get("fields", []) if f["name"] == "fromClientSettings"]
            self.assertEqual(len(fcs_fields), 1, path)
            cps = resolve_typedef(by_qn, fcs_fields[0]["type"])
            self.assertIsNotNone(cps, path)
            self.assertEqual(cps["qualifiedName"], "keen::ecs::ClientPlayerSettings", path)
            flag_fields = [f for f in cps.get("fields", []) if f["name"] == "flags"]
            self.assertEqual(len(flag_fields), 1, path)
            sm_ty = resolve_typedef(by_qn, flag_fields[0]["type"])
            self.assertEqual(sm_ty.get("kind"), 14, path)  # KILN_TYPE_BITMASK16
            self.assertEqual(sm_ty.get("inner"), "keen::ecs::PlayerSettingFlags", path)
            self.assertEqual(sm_ty["size"], 2, path)
            self.assertLessEqual(flag_fields[0]["offset"] + sm_ty["size"], cps["size"], path)
            self.assertLessEqual(fcs_fields[0]["offset"] + cps["size"], pi["size"], path)
            psf = by_qn["keen::ecs::PlayerSettingFlags"]
            psf_vals = {v["name"]: v["value"] for v in psf.get("values", [])}
            for name in HIDE_NAMES:
                self.assertIn(name, psf_vals, f"{path}: missing PlayerSettingFlags.{name}")

                self.assertIn(psf_vals[name], range(16), path)
                self.assertEqual(list(psf_vals.values()).count(psf_vals[name]), 1, path)
            # The hold's layout (gear_visibility_logic.h validate_settings_layout): all of it lies inside PlayerInput, and the
            # five settings bits are distinct. The bit numbers differ from PlayerFlags' (6..10 against 20..24 on every pinned build): Kiln maps them by name.
            self.assertGreater(pi["size"], 0, path)
            self.assertGreater(cps["size"], 0, path)
            self.assertEqual(sm_ty["size"], 2, path)
            self.assertLessEqual(fcs_fields[0]["offset"] + flag_fields[0]["offset"] + sm_ty["size"], pi["size"], path)
            self.assertEqual(len({psf_vals[name] for name in HIDE_NAMES}), 5, path)

        programs = glob.glob(os.path.join(REPO, "sigdb", "programs", "*", "*.json"))
        self.assertEqual(checked, {(os.path.basename(os.path.dirname(p)), os.path.basename(p)[:-5]) for p in programs})
        self.assertGreaterEqual(sum(side == "server" for side, _ in checked), 4)
        self.assertGreaterEqual(sum(side == "client" for side, _ in checked), 5)

    def test_all_pinned_program_dumps_show_playerstate_replication_and_consumers(self):
        files = sorted(glob.glob(os.path.join(REPO, "sigdb", "programs", "*", "*.json")))
        self.assertGreaterEqual(len(files), 9)
        for path in files:
            with open(path, encoding="utf-8") as fh:
                progs = json.load(fh)["programs"]
            by_name = {p["name"]: p for p in progs}

            server_writers = []
            client_readers = []
            for p in progs:
                flags = p.get("flags", 0)
                lists = p.get("lists", {})
                writes_ps = any(
                    "PlayerState" in lists.get(k, [])
                    for k in ("write", "write_opt", "other_write", "other_write_unser")
                )
                reads_ps = any(
                    "PlayerState" in lists.get(k, [])
                    for k in ("read", "read_opt", "other_read")
                )
                if writes_ps and (flags & 1) == 0 and (flags & 8) == 0:  # non-init server writer
                    server_writers.append(p["name"])
                if reads_ps and (flags & 1) != 0:  # client-world reader
                    client_readers.append(p["name"])

            # FinalizePrograms replication condition: usage & 0x10 (server write) and usage & 0x01 (client read).
            self.assertGreater(len(server_writers), 0, f"{path}: no server writer of PlayerState")
            self.assertGreater(len(client_readers), 0, f"{path}: no client-world reader of PlayerState")
            self.assertIn("player_control", server_writers, path)
            control = by_name["player_control"]
            self.assertTrue(control["update"], path)
            self.assertEqual(control["interval"], 1, path)
            self.assertIn("PlayerInput", control["lists"].get("read", []), path)
            self.assertIn("PlayerState", control["lists"].get("write", []), path)
            self.assertIn("render_equipment_models_ag2", client_readers, path)
            self.assertIn("local_player_ui_render_setup", client_readers, path)

            # The access lists establish component dependencies, not what bits are copied.
            ev = by_name["equipment_visuals"]
            self.assertIn("PlayerState", ev["lists"].get("read", []), path)
            self.assertIn("Equipment", ev["lists"].get("write", []), path)

            # The game's per-step copy of the player's own Hide settings (PlayerInput) into PlayerState.
            copy = by_name["player_control_not_predicted"]
            self.assertIn("PlayerInput", copy["lists"].get("read", []) + copy["lists"].get("read_opt", []), path)
            self.assertIn("PlayerState", copy["lists"].get("write", []), path)

            # Optional read access does not require PlayerState on every rendered entity.
            rem = by_name["render_equipment_models_ag2"]
            self.assertIn("PlayerState", rem["lists"].get("read_opt", []), path)
            self.assertNotIn("Equipment", rem["lists"].get("read", []) + rem["lists"].get("read_opt", []), path)


if __name__ == "__main__":
    unittest.main()
