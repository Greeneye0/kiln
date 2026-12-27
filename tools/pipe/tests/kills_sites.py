# SPDX-License-Identifier: MIT
"""Killed at 20 moments each and started again: the hosted MCP, the site, the closing commits and the image. Then there is one commit on each branch, one image under its tags."""
import unittest

from tests import kills


class Sites(kills.Kills):
    def test_each_step_killed_at_20_moments(self):
        self.kill("sites")


if __name__ == "__main__":
    unittest.main()
