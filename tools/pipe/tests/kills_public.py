# SPDX-License-Identifier: MIT
"""Killed at 20 moments each and started again: the download folder, the GitHub release, the channel manifests, the feed and the links. Then there is exactly one release and one tag."""
import unittest

from tests import kills


class Public(kills.Kills):
    def test_each_step_killed_at_20_moments(self):
        self.kill("public")


if __name__ == "__main__":
    unittest.main()
