# SPDX-License-Identifier: MIT
"""Kiln's player revive program (managed/services/Kiln.Abilities/Revive/programs, Players.Revive, since
0.2.0-dev.33.23): the .kimp assembles to the committed .bin that Kiln.Abilities embeds, passes the linter kiln.abilities'
verifier follows, has the GUID and the variables PlayerRevives.cs sets and reads (at the indexes it reads), and runs the
game's own revive outcome: isInState(Dead), Health = HealthMax x share through setAttribute, the reviver's shroud time,
body heat and oxygen copied when asked, then SendRevivedPlayerEvent(target, reviver). No game files.

    python3 -m unittest discover -s tools/impact/tests -p 'test_revive_program.py' -v
"""
import re
import sys
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))
sys.path.insert(0, str(HERE.parent.parent / "kfc"))

from impact import asm, catalog, disasm, lint, program as P  # noqa: E402

PROGRAMS = HERE.parents[2] / "managed" / "services" / "Kiln.Abilities" / "Revive" / "programs"
REVIVES_CS = PROGRAMS.parent / "PlayerRevives.cs"
CAT = catalog.Catalog.default()
GUID = "6b696c6e-7265-7669-8000-000000000001"  # Abilities.ReviveProgram

# the game's attributes, as the game's revive program (bde68244-f183-4001-a4d5-4831b3f66e57) names them
HEALTH = "61f22138-a061-4b3f-a15e-35953e731112"
HEALTH_MAX = "99d04119-2cee-41c0-b886-c1d69c48963d"
COPIED = ["50749714-f3d5-47ea-aa42-c94e8c63af90", "13197077-3e8c-4216-a16a-d09649a2fe0b",
          "ca75e932-51df-4789-99e7-f1d31bc5ceaf"]  # shroud time, body heat, oxygen


def source():
    return (PROGRAMS / "revive_player.kimp").read_text()


def build():
    return asm.assemble(source(), CAT, src="revive_player.kimp")


class ReviveProgram(unittest.TestCase):
    def test_only_the_revive_program_is_there(self):
        self.assertEqual(["revive_player"], sorted(p.stem for p in PROGRAMS.glob("*.kimp")))
        self.assertEqual(["revive_player"], sorted(p.stem for p in PROGRAMS.glob("*.bin")))

    def test_the_committed_blob_is_the_assembled_source(self):
        self.assertEqual(P.encode(build()), (PROGRAMS / "revive_player.bin").read_bytes(),
                         "revive_player.bin is stale: python3 tools/impact/impact.py asm revive_player.kimp -o revive_player.bin")

    def test_lint_passes_with_the_guid_and_id_kiln_expects(self):
        p = build()
        self.assertEqual(GUID, str(p.guid).lower())
        self.assertEqual(P.program_id(p.guid), p.id)
        rep = lint.lint(p, CAT)
        self.assertTrue(rep.ok, [f"{f.code} {f.msg}" for f in rep.errors])
        self.assertLessEqual(max(rep.max_depth.values()), 31)

    def test_the_guid_and_the_variables_are_the_ones_PlayerRevives_names(self):
        cs = REVIVES_CS.read_text()
        self.assertIn(f'ReviveProgram = new("{GUID}")', cs)
        names = dict(re.findall(r'Revive(\w+)Var = "([^"]+)"', cs))
        self.assertEqual({"Target", "Reviver", "Share", "Copy", "Revived", "Done"}, set(names))
        p = build()
        sizes = {k: p.variables[p.var_index(v)].size for k, v in names.items()}
        self.assertEqual({"Target": 4, "Reviver": 4, "Share": 4, "Copy": 1, "Revived": 1, "Done": 1}, sizes)
        m = re.search(r"VarReviveRevived = (\d+), VarReviveDone = (\d+)", cs)
        self.assertIsNotNone(m, "PlayerRevives.cs names the indexes it reads")
        self.assertEqual(int(m.group(1)), p.var_index(names["Revived"]))
        self.assertEqual(int(m.group(2)), p.var_index(names["Done"]))

    def test_it_runs_the_games_revive_outcome(self):
        text = disasm.disassemble(build(), CAT)
        self.assertEqual(["isInState", "fetchAttribute", "fetchAttribute", "mul", "setAttribute"]
                         + ["fetchAttribute", "setAttribute"] * 3 + ["SendRevivedPlayerEvent"],
                         re.findall(r"ecall\s+(\w+)\(", text))
        self.assertIn("isInState($IsDead::state, $Target::value)", text)
        self.assertIn("mul($Multiply::result, $Multiply::op, $HealthMax::value, $Share::value)", text)
        self.assertIn("setAttribute($Health::attributeRef, $Target::value, $Multiply::result)", text)
        self.assertIn("SendRevivedPlayerEvent($Target::value, $Reviver::value)", text)
        self.assertIn("dself", text)
        # Health and HealthMax are read from the target; the copied attributes from the reviver onto the target
        src = source()
        self.assertRegex(src, rf"\$Health::attributeRef\s+AttributeReference = {HEALTH}")
        self.assertRegex(src, rf"\$HealthMax::attributeRef\s+AttributeReference = {HEALTH_MAX}")
        for guid in COPIED:
            self.assertIn(guid, src)
        self.assertEqual(3, len(re.findall(r"fetchAttribute\(\$Copy::value, \$\w+::attributeRef, \$Reviver::value\)", text)))
        self.assertEqual(3, len(re.findall(r"setAttribute\(\$\w+::attributeRef, \$Target::value, \$Copy::value\)", text)))
        self.assertRegex(src, r"\$IsDead::state\s+actor\.StateFlag = Dead")
        self.assertRegex(src, r"\$Multiply::op\s+impact_nodes\.ValuesMathOperator = Mul")


if __name__ == "__main__":
    unittest.main()
