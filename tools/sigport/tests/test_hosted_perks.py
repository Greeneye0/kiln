# SPDX-License-Identifier: MIT
"""A hosted world's per-copy perks (Items.SetPerk / SetPerks) on every game client build.

A hosted world runs the dedicated server's code inside the game client, so items.gear.perks (server.d/perk-slots.json, shared
with the client unchanged) has to be on and qualified on every client build, not only on the dedicated server builds. The
check reads the build records only (no game executable); native/services/items/tests/perk_slots_sigdb_test.py measures the
code of each build the records name.

    python3 -m unittest discover -s tools/sigport/tests -p test_hosted_perks.py -v
"""
import importlib.util
import json
import sys
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
sys.path.insert(0, str(HERE.parent))

FEATURE = "items.gear.perks"
SYMBOLS = ("items/PerkArmor", "items/PerkDamage", "items/PerkEquip", "items/PerkRegistryFind")
CONSTANTS = ("items/PerkSlots.delta", "items/PerkSlots.ids", "items/PerkSlots.item", "items/PerkSlots.pide",
             "items/PerkSlots.registry")


def records(side):
    return {p.stem: json.loads(p.read_text()) for p in sorted((ROOT / "sigdb/builds" / side).glob("*.json"))}


def sigdb_test():
    """native/services/items/tests/perk_slots_sigdb_test.py, loaded for its CLIENTS table (it measures the code)."""
    path = ROOT / "native/services/items/tests/perk_slots_sigdb_test.py"
    spec = importlib.util.spec_from_file_location("perk_slots_sigdb_test", path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def number(text):
    return int(text, 16)


class HostedPerkRecords(unittest.TestCase):
    def test_every_client_record_has_the_feature_on_and_qualified(self):
        clients = records("client")
        self.assertTrue(clients)
        for sha, rec in clients.items():
            build = rec["steam_build"]
            with self.subTest(build=build):
                self.assertIs(rec["features"].get(FEATURE), True, f"client {build}: {FEATURE} is not on")
                q = rec.get("qualified", {}).get(FEATURE)
                self.assertIsNotNone(q, f"client {build}: {FEATURE} is not qualified, so a hosted world's SetPerk is refused")
                self.assertIn(q["level"], ("static", "lab", "seen"))
                self.assertRegex(q["date"], r"^\d{4}-\d\d-\d\d$")
                self.assertTrue(q["evidence"].strip())
                service = rec["services"].get("perk-slots")
                self.assertIsNotNone(service, f"client {build}: no perk-slots service entry")
                self.assertIn(service["features"].get(FEATURE), ("static", "lab", "seen"))
                for name in SYMBOLS:
                    self.assertIn(name, rec["symbols"], f"client {build}: {name}")
                    self.assertIn(name, service["symbols"])
                for name in CONSTANTS:
                    self.assertIn(name, rec["constants"], f"client {build}: {name}")
                    self.assertIn(name, service["constants"])

    def test_the_two_perk_id_displacements_agree_on_every_client(self):
        # items/PerkSlots.ids (the three server-world consumers) and ui/info.perkIds (the item detail's walks) are two
        # captures of the one ItemInfo.perkIds field; items/PerkSlots.delta is the equipment loop's base before it.
        for rec in records("client").values():
            with self.subTest(build=rec["steam_build"]):
                c = rec["constants"]
                self.assertEqual(number(c["items/PerkSlots.ids"]), number(c["ui/info.perkIds"]))
                self.assertEqual(number(c["items/PerkSlots.ids"]), number(c["items/PerkSlots.delta"]) + 24)

    def test_the_sigdb_test_names_the_same_clients_and_addresses_as_the_records(self):
        table = sigdb_test().CLIENTS
        clients = {r["steam_build"]: (sha, r) for sha, r in records("client").items()}
        self.assertEqual(set(clients), set(table), "every client build record needs a row in perk_slots_sigdb_test.CLIENTS")
        for build, (sha, ids, rvas) in table.items():
            with self.subTest(build=build):
                record_sha, rec = clients[build]
                self.assertEqual(record_sha, sha)
                self.assertEqual(ids, number(rec["constants"]["items/PerkSlots.ids"]))
                self.assertEqual(rvas, [number(rec["symbols"][n]) for n in SYMBOLS])

    def test_the_definition_is_shared_with_the_client_unchanged(self):
        # a standalone client.d/perk-slots.json would replace the server's definition: hosted and dedicated worlds then
        # stop meaning the same sites
        own = ROOT / "sigdb/symbols/client.d/perk-slots.json"
        self.assertFalse(own.exists() and "extends" not in json.loads(own.read_text()))
        doc = json.loads((ROOT / "sigdb/symbols/server.d/perk-slots.json").read_text())
        self.assertIn(FEATURE, doc["features"])


if __name__ == "__main__":
    unittest.main()
