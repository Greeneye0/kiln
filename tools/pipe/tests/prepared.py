# SPDX-License-Identifier: MIT
"""A release that is prepared once and copied for every test. Used by the test_publish_*.py."""
import os
import tempfile
import unittest

from tests.world import World


class Prepared(unittest.TestCase):
    """One prepared release is made once; every test gets a copy of it. HOW: which release (World's v, channels, stable)."""
    HOW = {}

    @classmethod
    def setUpClass(cls):
        tmp = tempfile.TemporaryDirectory(prefix="pipe-test-", ignore_cleanup_errors=True)
        cls.addClassCleanup(tmp.cleanup)
        first = World(f"{tmp.name}/first", **cls.HOW)
        first.receipt = ""
        cls.fresh = first.keep(f"{tmp.name}/fresh")
        first.prepare()
        cls.ready = first.keep(f"{tmp.name}/ready")
        first.close()
        cls.tmp = tmp.name

    def world(self, kept):
        w = World(f"{self.tmp}/{self._testMethodName}", like=kept)
        self.addCleanup(w.close)
        return w

    def nothing_public(self, w):
        self.assertEqual({*w.out().values()}, set(w.manifests().values()))
        self.assertTrue(all(r["draft"] for r in w.releases(f"v{w.v}")))
        self.assertFalse(os.path.exists(f"{w.web}/downloads/{w.v}"))
        self.assertEqual({}, w.nexus.uploads)
