# SPDX-License-Identifier: MIT
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import creature_points as points  # noqa: E402


class CreaturePoints(unittest.TestCase):
    def test_joint_zero_is_only_published_for_root_when_the_game_reorders_slots(self):
        names = ["Head", "Root", "Chest", "Pelvis", "FootL", "FootR", "FootRL", "FootRR",
                 "HandR", "HandL", "KneeR", "KneeL", "ArmL", "Block", "HandPalmR", "HandPalmL"]
        names.extend(f"Generic{i:02}" for i in range(20))
        rigs = names, dict.fromkeys(points.SAMPLE, "graph"), {"graph": ("rig", 3, (0, 0, 2) + (0,) * 33)}
        outputs = {path.suffix: "\n".join(lines) for path, lines in points.generate(rigs, rigs).items()}
        self.assertIn("0x5UL", outputs[".cs"])
        self.assertIn("| `Root` | 0 |", outputs[".md"])
        self.assertNotIn("| `Head` |", outputs[".md"])
        self.assertIn("| `Chest` | 2 |", outputs[".md"])


if __name__ == "__main__":
    unittest.main()
