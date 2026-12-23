# SPDX-License-Identifier: MIT
"""kfc/hitmaterials.py: how a hit material gets its word, its name and its armour mark. No game files.

    python3 -m unittest discover -s tools/kfc/tests -p test_hitmaterials.py
"""
import collections
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from kfc import hitmaterials as H  # noqa: E402

BLADE, BLUNT, PLATE, FOGGER, SPELL, NAMELESS = 1, 2, 10, 11, 12, 13


def named(*names):
    return collections.Counter(names)


class HitMaterials(unittest.TestCase):
    def rows(self):
        materials = {BLADE: named("hit_weapon_blade_default"), BLUNT: named("hit_weapon_blunt_default"), PLATE: named(), FOGGER: named(),
                     SPELL: named("hit_magic_heal"), NAMELESS: named()}
        pairs = {(BLADE, PLATE): named("hit_weapon_blade_on_armor_plate"), (BLUNT, PLATE): named("hit_weapon_blunt_on_armor_plate"),
                 (BLADE, FOGGER): named("hit_weapon_blade_on_armor_foggerArmored"), (BLADE, BLUNT): named("hit_weapon_blade_on_prop_metal")}
        return {i: (word, name, armour) for i, word, name, armour in H.rows(materials, pairs)}

    def test_a_target_is_named_by_what_hits_it_and_a_striker_by_itself(self):
        self.assertEqual(self.rows(), {
            BLADE: ("weapon_blade", "Blade", False), BLUNT: ("weapon_blunt", "Blunt", False), PLATE: ("armor_plate", "Plate armour", True),
            FOGGER: ("armor_fogger_armored", "Armoured fogger", True), SPELL: ("magic_heal", "Magic heal", False)})

    def test_the_file_in_the_repository_is_what_the_rules_say(self):
        """Made by hand nowhere: every row's name and armour mark follow from its word, sorted, no number twice."""
        text = (Path(__file__).resolve().parents[3] / "managed/services/Kiln.Combat/Data/hit-materials.tsv").read_text(encoding="utf-8")
        rows = [line.split("\t") for line in text.splitlines() if not line.startswith("#")]
        self.assertGreater(len(rows), 250)
        for number, word, name, armour in rows:
            self.assertEqual((name, armour), (H.display(word), str(int(H.is_armour(word)))), number)
        self.assertEqual(rows, sorted(rows, key=lambda r: (r[1], int(r[0], 16))))
        self.assertEqual(len({r[0] for r in rows}), len(rows))


if __name__ == "__main__":
    unittest.main()
