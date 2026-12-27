# SPDX-License-Identifier: MIT
"""Killed at 20 moments each and started again: the hidden upload, the staged site and the Nexus dry run. Then there is one hidden folder, one staged site, nothing public."""
import unittest

from tests import kills


class Hidden(kills.Kills):
    def test_each_step_killed_at_20_moments(self):
        self.kill("hidden")


if __name__ == "__main__":
    unittest.main()
