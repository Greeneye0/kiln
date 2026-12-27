# SPDX-License-Identifier: MIT
"""Killed at 20 moments each and started again: the closing commits, the pushed branches and the draft. Then there is one draft and one branch, nothing public."""
import unittest

from tests import kills


class Drafts(kills.Kills):
    def test_each_step_killed_at_20_moments(self):
        self.kill("drafts")


if __name__ == "__main__":
    unittest.main()
