# SPDX-License-Identifier: MIT
"""Read-only static checks for ItemDetail tooltip lines (kiln#219, client 27093864), values (the power and armour) and
perks (the enhancement rows' and damage shares' walks over ItemInfo.perkIds).

Checks sigdb definitions in sigdb/symbols/client.d/equip-tooltips.json and, when KILN_CHECKED_CLIENT_EXE is set
to enshrouded.exe 27093864, verifies @ui/DetailMode.fields captures 0x180 (not 0x58) and ItemDetail compact-mode
branching skips DetailAfterStats/DetailContentEnd directly to DetailLinesAppend with r15 zeroed.
"""
import hashlib
import json
import os
from pathlib import Path
import struct
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
sys.path.insert(0, str(Path(__file__).resolve().parent))
from peimg import Image  # noqa: E402
from sigdb_check import HOLE, Resolver  # noqa: E402
from test_client_checked_values import load_doc  # noqa: E402

ROOT = Path(__file__).resolve().parents[3]
FRAGMENT = ROOT / "sigdb/symbols/client.d/equip-tooltips.json"
ENV = "KILN_CHECKED_CLIENT_EXE"
SHA_27093864 = "12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33"


class TooltipDefinitions(unittest.TestCase):
    def test_feature_includes_compact_mode_and_append_site(self):
        doc = json.loads(FRAGMENT.read_text())
        feat = doc["features"]["ui.tooltip.lines"]
        for sym in ("ui/DetailLinesAppend", "@ui/DetailMode.fields", "@ui/DetailCompact.fields"):
            self.assertIn(sym, feat["symbols"])
        for const in ("ui/detail.mode", "ui/detail.compact"):
            self.assertIn(const, feat["constants"])

    def test_detail_mode_captures_32bit_mode_offset(self):
        doc = json.loads(FRAGMENT.read_text())
        finds = doc["symbols"]["@ui/DetailMode.fields"]["find"]
        holes = [(h.group(1), h.group(2)) for f in finds for h in HOLE.finditer(f["pattern"])]
        self.assertIn(("ui/detail.mode", "d32"), holes)
        self.assertNotIn(("ui/detail.mode", "d8"), holes)


# ui.tooltip.values scales the item's power and armour where the client computes them for the detail view (kiln b-power-
# tooltip): the power formula and the view's damage field (captured from ui/ViewFill's store), the armour add. Offline
# resolves of the six client builds (tools/sigport/build_record.py), checked by hand against each exe's code.
VALUES_RESOLVED = {
    "ce6fdba63e27744943b695921383a29133285d359e07671f6ca33a47e2147618": (0xE778C0, 0xE6DF00),  # 26404966
    "5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77": (0xE779A0, 0xE6DFE0),  # 26430625
    "9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c": (0xE97360, 0xE8D9A0),  # 27054636
    "20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d": (0xE97E40, 0xE8E480),  # 27063612
    "12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33": (0xE984D0, 0xE8EB10),  # 27093864
    "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6": (0xE98800, 0xE8EE40),  # 27234833
}


class TooltipValuesDefinitions(unittest.TestCase):
    def test_values_feature_names_power_and_armour_not_the_stat_draw(self):
        feat = json.loads(FRAGMENT.read_text())["features"]["ui.tooltip.values"]
        for sym in ("ui/ItemDetail", "ui/DetailPower", "ui/DetailArmorAdd", "@ui/ViewFill.power", "@ui/DetailArmorAdd.call"):
            self.assertIn(sym, feat["symbols"])
        self.assertIn("ui/view.damage", feat["constants"])
        self.assertIn("ui/armor.isSet", feat["constants"])
        # the values no longer multiply what StatValueDraw gets (that drew "base > scaled", its upgrade arrow)
        for sym in ("ui/StatValueDraw", "ui/DetailStatsBlockCall", "ui/DetailAfterStats"):
            self.assertNotIn(sym, feat["symbols"])

    def test_power_capture_is_scoped_to_view_fill(self):
        finds = json.loads(FRAGMENT.read_text())["symbols"]["@ui/ViewFill.power"]["find"]
        self.assertEqual(1, len(finds))
        self.assertEqual({"symbol": "ui/ViewFill", "size": 2304}, finds[0]["scope"])
        holes = [(h.group(1), h.group(2)) for h in HOLE.finditer(finds[0]["pattern"])]
        self.assertEqual([("ui/DetailPower", "rel32"), ("ui/view.damage", "d8")], holes)

    def test_armour_add_capture_pins_the_nine_shares(self):
        # the base armour function's isSet test after the shares: kiln.ui.values installs only when it is 4 x 9
        finds = json.loads(FRAGMENT.read_text())["symbols"]["@ui/DetailArmorAdd.call"]["find"]
        self.assertEqual(1, len(finds))
        holes = [(h.group(1), h.group(2)) for h in HOLE.finditer(finds[0]["pattern"])]
        self.assertEqual([("ui/armor.isSet", "d8"), ("ui/DetailArmorAdd", "rel32")], holes)

    def test_client_records_resolve_power_armour_and_damage(self):
        for sha, (power, armor) in VALUES_RESOLVED.items():
            with self.subTest(sha=sha[:8]):
                rec = json.loads((ROOT / "sigdb/builds/client" / f"{sha}.json").read_text())
                self.assertTrue(rec["features"]["ui.tooltip.values"])
                self.assertEqual(power, int(rec["symbols"]["ui/DetailPower"], 16))
                self.assertEqual(armor, int(rec["symbols"]["ui/DetailArmorAdd"], 16))
                self.assertEqual(0x28, int(rec["constants"]["ui/view.damage"], 16))
                self.assertEqual(0x24, int(rec["constants"]["ui/armor.isSet"], 16))
                svc = rec["services"]["equip-tooltips"]
                for name in ("ui/DetailPower", "ui/DetailArmorAdd", "@ui/ViewFill.power", "@ui/DetailArmorAdd.call"):
                    self.assertEqual("static", svc["symbols"][name])
                self.assertEqual("static", svc["constants"]["ui/view.damage"])
                self.assertEqual("static", svc["constants"]["ui/armor.isSet"])


# ui.tooltip.perks points the item detail's two walks over ItemInfo.perkIds at the copy's own perks (kiln b-perk-rows,
# Items.SetPerk): the stats builder's enhancement rows (the slot pointer's store) and the damage-kind shares (the first
# slot read). sigdb_check.py on each client exe, with the site contracts checked by kiln-fptool; checked by hand
# against each exe's code. sha -> (ui/DetailPerkRows, ui/DetailPerkShares, ui/info.perkIds)
PERKS_RESOLVED = {
    "ce6fdba63e27744943b695921383a29133285d359e07671f6ca33a47e2147618": (0xB1E638, 0xDA2C32, 0x658),  # 26404966
    "5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77": (0xB1E718, 0xDA2D12, 0x658),  # 26430625
    "9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c": (0xB24998, 0xDBC1E2, 0x65C),  # 27054636
    "20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d": (0xB24968, 0xDBC0D2, 0x65C),  # 27063612
    "12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33": (0xB24EB8, 0xDBC762, 0x65C),  # 27093864
    "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6": (0xB25128, 0xDBC9E2, 0x65C),  # 27234833
}
SITES = ROOT / "sigdb/symbols/client.d/sites-ui-client.json"


class TooltipPerksDefinitions(unittest.TestCase):
    def setUp(self):
        self.doc = json.loads(FRAGMENT.read_text())

    def test_perks_feature_names_both_walks_and_the_bound(self):
        feat = self.doc["features"]["ui.tooltip.perks"]
        for sym in ("ui/ItemDetail", "ui/DetailStatsBuild", "ui/DetailPerkRows", "ui/DetailPerkShares"):
            self.assertIn(sym, feat["symbols"])
        for const in ("ui/info.perkIds", "ui/detail.available"):
            self.assertIn(const, feat["constants"])
        self.assertEqual({"min_votes": 2}, self.doc["constants"]["ui/info.perkIds"])

    def test_rows_site_is_the_slot_pointer_store_inside_the_stats_builder(self):
        finds = self.doc["symbols"]["ui/DetailPerkRows"]["find"]
        self.assertEqual(1, len(finds))
        self.assertEqual("ui/DetailStatsBuild", finds[0]["scope"]["symbol"])
        # lea r8, [r13+perkIds] | mov [rbp-0x80], r8 | nop4: the mid replaces the store and the nop (no branch lands there)
        self.assertEqual("4D 8D 85 {ui/info.perkIds:d32} 4C 89 45 80 0F 1F 40 00", finds[0]["pattern"])
        self.assertEqual(7, finds[0]["offset"])

    def test_shares_site_is_the_first_slot_read_before_the_registry_find(self):
        finds = self.doc["symbols"]["ui/DetailPerkShares"]["find"]
        self.assertEqual(1, len(finds))
        holes = [(h.group(1), h.group(2)) for h in HOLE.finditer(finds[0]["pattern"])]
        self.assertEqual([("ui/info.perkIds", "d32")], holes)
        self.assertTrue(finds[0]["pattern"].startswith("4C 8D AF "))  # lea r13, [rdi+perkIds]
        self.assertTrue(finds[0]["pattern"].endswith("41 8B 4D 00 E8"))  # mov ecx, [r13]; call
        self.assertEqual(40, finds[0]["offset"])

    def test_site_contracts_name_the_registers_the_handlers_use(self):
        sites = json.loads(SITES.read_text())["sites"]
        self.assertEqual({"r8", "r13", "rdi"}, set(sites["ui/DetailPerkRows"]["reads"]))
        self.assertEqual({"r8"}, set(sites["ui/DetailPerkRows"]["writes"]))
        self.assertEqual({"r13", "rdi", "r15"}, set(sites["ui/DetailPerkShares"]["reads"]))
        self.assertEqual({"r13"}, set(sites["ui/DetailPerkShares"]["writes"]))

    def test_qualification_matches_every_record(self):
        q = self.doc["features"]["ui.tooltip.perks"]["qualification"]
        self.assertEqual("client", q["side"])
        builds = {b["exe_sha256"]: b for b in q["builds"]}
        self.assertEqual(set(PERKS_RESOLVED), set(builds))
        for sha, (_rows, _shares, perk_ids) in PERKS_RESOLVED.items():
            with self.subTest(sha=sha[:8]):
                rec = json.loads((ROOT / "sigdb/builds/client" / f"{sha}.json").read_text())
                self.assertEqual(rec["steam_build"], builds[sha]["steam_build"])
                self.assertEqual(perk_ids, builds[sha]["constants"]["ui/info.perkIds"])
                self.assertEqual(int(rec["constants"]["ui/detail.available"], 16),
                                 builds[sha]["constants"]["ui/detail.available"])

    def test_client_records_resolve_both_walks(self):
        for sha, (rows, shares, perk_ids) in PERKS_RESOLVED.items():
            with self.subTest(sha=sha[:8]):
                rec = json.loads((ROOT / "sigdb/builds/client" / f"{sha}.json").read_text())
                self.assertTrue(rec["features"]["ui.tooltip.perks"])
                self.assertEqual(rows, int(rec["symbols"]["ui/DetailPerkRows"], 16))
                self.assertEqual(shares, int(rec["symbols"]["ui/DetailPerkShares"], 16))
                self.assertEqual(perk_ids, int(rec["constants"]["ui/info.perkIds"], 16))
                svc = rec["services"]["equip-tooltips"]
                self.assertEqual("static", svc["symbols"]["ui/DetailPerkRows"])
                self.assertEqual("static", svc["symbols"]["ui/DetailPerkShares"])
                self.assertEqual("static", svc["constants"]["ui/info.perkIds"])
                self.assertEqual("static", svc["features"]["ui.tooltip.perks"])


@unittest.skipUnless(os.environ.get(ENV), f"set {ENV} to a read-only copy of enshrouded.exe")
class TooltipClient27093864(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        exe = Path(os.environ[ENV])
        cls.sha = hashlib.sha256(exe.read_bytes()).hexdigest()
        if cls.sha != SHA_27093864:
            raise unittest.SkipTest(f"{exe} is not client 27093864 ({SHA_27093864[:8]})")
        cls.image = Image(str(exe))
        cls.syms, cls.consts, cls.feats = Resolver(cls.image, load_doc()).run()

    def test_detail_mode_and_compact_resolve_accurately(self):
        self.assertTrue(self.feats["ui.tooltip.lines"])
        self.assertEqual(0x180, self.consts["ui/detail.mode"]["value"])
        self.assertEqual(0xBC, self.consts["ui/detail.compact"]["value"])
        self.assertEqual(0xC1D8E3, self.syms["ui/DetailAfterStats"]["rva"])
        self.assertEqual(0xC1DF40, self.syms["ui/DetailContentEnd"]["rva"])
        self.assertEqual(0xC1E125, self.syms["ui/DetailLinesAppend"]["rva"])

    def test_compact_branch_skips_h1_and_h2_and_zeroes_r15_before_append(self):
        # 0xc1d38b: cmp dword ptr [rbp+0x1978], 0; ... je 0xc1d5ab -> compact != 0 jumps at 0xc1d5a6 past H2/H1 to 0xc1df55
        self.assertEqual(bytes.fromhex("83 BD 78 19 00 00 00"), self.image.img[0xC1D38B:0xC1D392])
        rel_je = struct.unpack_from("<i", self.image.img, 0xC1D39D)[0]
        self.assertEqual(0xC1D5AB, 0xC1D3A1 + rel_je)
        rel_jmp = struct.unpack_from("<i", self.image.img, 0xC1D5A7)[0]
        self.assertEqual(0xC1DF55, 0xC1D5AB + rel_jmp)
        self.assertGreater(0xC1DF55, self.syms["ui/DetailContentEnd"]["rva"])
        # compact == 0 reaches H2 (0xC1D8E3) then H1 (0xC1DF40), and mode_ptr (0x180) is nullable (test rax,rax; je -> r13d=0)
        self.assertLess(self.syms["ui/ItemDetail"]["rva"], 0xC1CD11)
        self.assertLess(0xC1D5AB, self.syms["ui/DetailAfterStats"]["rva"])
        self.assertEqual(bytes.fromhex("48 8B 86 80 01 00 00"), self.image.img[0xC1CD18:0xC1CD1F])
        self.assertEqual(bytes.fromhex("48 85 C0 74 05 44 8B 28 EB 03 45 8B EE"), self.image.img[0xC1CD2C:0xC1CD39])
        # 0xc1e11c: xor r15d, r15d immediately before DetailLinesAppend 0xc1e125
        self.assertEqual(bytes.fromhex("45 33 FF 41 BD 01 00 00 00"), self.image.img[0xC1E11C:0xC1E125])

    def test_values_power_and_armour_resolve_to_the_formulas(self):
        self.assertTrue(self.feats["ui.tooltip.values"])
        self.assertEqual(0xE984D0, self.syms["ui/DetailPower"]["rva"])
        self.assertEqual(0xE8EB10, self.syms["ui/DetailArmorAdd"]["rva"])
        self.assertEqual(0x28, self.consts["ui/view.damage"]["value"])
        self.assertEqual(0x24, self.consts["ui/armor.isSet"]["value"])
        # the power formula: mov rax, [r9+0x20] (the balancing's table); movaps xmm3, xmm1; movaps xmm4, xmm0
        self.assertEqual(bytes.fromhex("49 8B 41 20 0F 28 D9 0F 28 E0"), self.image.img[0xE984D0:0xE984DA])
        # the armour add: mov r10, [r9+0x20]; xorps xmm3, xmm3; xorps xmm0, xmm0
        self.assertEqual(bytes.fromhex("4D 8B 51 20 0F 57 DB 0F 57 C0"), self.image.img[0xE8EB10:0xE8EB1A])

    def test_perks_walks_resolve_to_the_slot_pointer(self):
        self.assertTrue(self.feats["ui.tooltip.perks"])
        rows, shares = self.syms["ui/DetailPerkRows"]["rva"], self.syms["ui/DetailPerkShares"]["rva"]
        self.assertEqual((0xB24EB8, 0xDBC762), (rows, shares))
        self.assertEqual(0x65C, self.consts["ui/info.perkIds"]["value"])
        self.assertEqual(0x2D, self.consts["ui/detail.available"]["value"])
        # rows: lea r8, [r13+0x65c]; mov [rbp-0x80], r8; nop dword [rax+0] (the loop head follows the nop)
        self.assertEqual(bytes.fromhex("4D 8D 85 5C 06 00 00 4C 89 45 80 0F 1F 40 00"), self.image.img[rows - 7:rows + 8])
        self.assertLess(self.syms["ui/DetailStatsBuild"]["rva"], rows)
        # shares: lea r13, [rdi+0x65c] 40 bytes before; at the site mov ecx, [r13+0]; call (the client perk find)
        self.assertEqual(bytes.fromhex("4C 8D AF 5C 06 00 00"), self.image.img[shares - 40:shares - 33])
        self.assertEqual(bytes.fromhex("41 8B 4D 00 E8"), self.image.img[shares:shares + 5])


if __name__ == "__main__":
    unittest.main()
