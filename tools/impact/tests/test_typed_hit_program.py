# SPDX-License-Identifier: MIT
"""Kiln's typed hit program (managed/services/Kiln.Abilities/TypedHits/programs, Combat.Damage with a damage kind, since
0.2.0-dev.33.23): the .kimp assembles to the committed .bin that Kiln.Abilities embeds, passes the linter kiln.abilities'
verifier follows, has the GUID and the variables TypedHits sets through RunProgram's configs (a 4-byte target, a 52-byte
damage setup with nothing in it until the call puts the amount in its kind's place, the hit reaction and the push-back),
and calls the game's applyDamage from the root (the attacker) at the target, with no attacker scaling, no crit and no
block. No game files.

    python3 -m unittest discover -s tools/impact/tests -p 'test_typed_hit_program.py' -v
"""
import re
import sys
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))
sys.path.insert(0, str(HERE.parent.parent / "kfc"))

from impact import asm, catalog, disasm, lint, program as P  # noqa: E402

PROGRAMS = HERE.parents[2] / "managed" / "services" / "Kiln.Abilities" / "TypedHits" / "programs"
TYPED_CS = PROGRAMS.parent / "TypedHits.cs"
CAT = catalog.Catalog.default()
GUID = "6b696c6e-7479-7064-8000-000000000001"  # TypedHits.Program


def build():
    src = (PROGRAMS / "typed_hit.kimp").read_text()
    return asm.assemble(src, CAT, src="typed_hit.kimp")


class TypedHitProgram(unittest.TestCase):
    def test_only_the_typed_hit_program_is_there(self):
        self.assertEqual(["typed_hit"], sorted(p.stem for p in PROGRAMS.glob("*.kimp")))
        self.assertEqual(["typed_hit"], sorted(p.stem for p in PROGRAMS.glob("*.bin")))

    def test_the_committed_blob_is_the_assembled_source(self):
        self.assertEqual(P.encode(build()), (PROGRAMS / "typed_hit.bin").read_bytes(),
                         "typed_hit.bin is stale: python3 tools/impact/impact.py asm typed_hit.kimp -o typed_hit.bin")

    def test_lint_passes_with_the_guid_and_id_kiln_expects(self):
        p = build()
        self.assertEqual(GUID, str(p.guid).lower())
        self.assertEqual(P.program_id(p.guid), p.id)
        rep = lint.lint(p, CAT)
        self.assertTrue(rep.ok, [f"{f.code} {f.msg}" for f in rep.errors])
        self.assertLessEqual(max(rep.max_depth.values()), 31)

    def test_the_guid_and_the_variables_are_the_ones_TypedHits_names(self):
        cs = TYPED_CS.read_text()
        self.assertIn(f'Program = new("{GUID}")', cs)
        m = re.search(r'TargetVariable = "([^"]+)", DamageVariable = "([^"]+)",\s*ReactionVariable = "([^"]+)", PushBackVariable = "([^"]+)"', cs)
        self.assertIsNotNone(m, "TypedHits.cs names its four config variables")
        p = build()
        target, damage, reaction, push = (p.variables[p.var_index(name)] for name in m.groups())
        self.assertEqual(4, target.size)    # an EntityId
        self.assertEqual(52, damage.size)   # impact.DamageSetup: 9 floats, 4 whole numbers
        # no damage compiled in: the call's amount is the only number in it
        self.assertEqual(bytes(52), p.data[damage.offset:damage.offset + 52])
        self.assertEqual(bytes(reaction.size), p.data[reaction.offset:reaction.offset + reaction.size])  # None
        self.assertEqual(bytes(push.size), p.data[push.offset:push.offset + push.size])                  # None

    def test_the_hit_is_the_games_applyDamage_from_the_root_at_the_target(self):
        text = disasm.disassemble(build(), CAT)
        calls = [line.strip() for line in text.splitlines() if "applyDamage(" in line]
        self.assertEqual(1, len(calls), text)
        args = [a.strip() for a in calls[0].split("applyDamage(", 1)[1].rsplit(")", 1)[0].split(",")]
        self.assertEqual(25, len(args))
        self.assertEqual(["$Root::entityId", "$Target::value", "$Target::position"], args[1:4])
        self.assertEqual(["$Pushback::value", "$HitReaction::value", "$Hit::damageSetup"], args[12:15])
        # no attack/stamina/noise factor, no damage scale attribute (the attacker's stats do not scale it), attack and weapon
        # category unconnected, no block or crit (canBeBlocked, canCrit), nothing else
        self.assertEqual(["_"] * 6, args[6:12])
        self.assertEqual(["_"] * 10, args[15:25])
        self.assertEqual(["getRoot", "getTransform", "applyDamage"], re.findall(r"ecall\s+(\w+)\(", text))
        self.assertIn("dself", text)


if __name__ == "__main__":
    unittest.main()
