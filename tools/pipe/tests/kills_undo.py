# SPDX-License-Identifier: MIT
"""Killed at 20 moments each and started again: every step of undo. Then there is the manifests, tags, links and pages from before."""
import unittest

from tests import kills


class Undo(kills.Kills):
    def test_each_step_killed_at_20_moments(self):
        self.kill("undo")


if __name__ == "__main__":
    unittest.main()
