# SPDX-License-Identifier: MIT
import json
import tempfile
import unittest
from pathlib import Path

from test_npc_body_validation import B


class VisualBounds(unittest.TestCase):
    def test_cook_planning_checks_bounds_without_using_navigation_or_collider_size(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            (root / "blocks").mkdir()
            path = root / "blocks/guide.json"

            def write(bounds):
                path.write_text(json.dumps({"bodies": {"guide": {"like": "fisher", "visualBounds": bounds}}}))

            write({"min": [-1, 0, -.25], "max": [1, 2, .25]})
            self.assertEqual([], B.plan(root)["models"])
            for bounds in ({"max": [1, 2, 3]}, {"min": [0, 0, 1], "max": [1, 1, 0]},
                           {"min": [0, 0, 0], "max": [0, 0, 0]}, {"min": [0, 0, 0], "max": [1, 1, float("inf")]},
                           {"min": [100, 0, 0], "max": [100.000001, 0, 0]}):
                with self.subTest(bounds=bounds):
                    write(bounds)
                    with self.assertRaisesRegex(B.BlocksError, "visualBounds"):
                        B.plan(root)
