# SPDX-License-Identifier: MIT
"""Killed at 20 moments each and started again: the Nexus files and the page, tidying up and the debug symbols. Then there is exactly one new version of each file, one changelog."""
import json
import unittest

from tests import kills
from tests.world import KINDS, V, World, nexus_tests, put, read

FILE = "publish-nexus-launcher-linux"
LATE = 3   # seconds; the step waits 6 for the made-up page, 600 for the real one


class Nexus(kills.Kills):
    def test_each_step_killed_at_20_moments(self):
        self.kill("nexus")
        self.assertEqual({"launcher-linux": 1, "runtime": 1}, {k: n for k, n in self.versions().items() if n})

    def killed_at_the_post(self, step, name, when, late=0):
        """A world in which the step's POST to Nexus was the last thing: "before" it arrived, or "after" it did and nobody heard of it."""
        w = World(f"{self.tmp}/{name}", like=self.before(step))
        self.addCleanup(w.close)
        w.step(self.steps[step])
        at = max(i for i, m in enumerate(w.moments, 1) if m == f"nexus-POST {when}")
        w.take(self.before(step))
        w.late = late
        self.assertEqual("STOPPED", w.step(self.steps[step], kill_at=at)[0])
        return w

    def test_the_page_shows_a_new_version_late(self):
        w = self.killed_at_the_post(FILE, "late", "after", late=LATE)
        verdict, said, _ = w.step(self.steps[FILE])
        self.assertEqual(("PASS", 1), (verdict, self.versions(w)["launcher-linux"]), said)

    def test_nothing_was_killed_and_the_page_is_late(self):
        w = World(f"{self.tmp}/slow", like=self.before(FILE))
        self.addCleanup(w.close)
        w.late = LATE
        verdict, said, _ = w.step(self.steps[FILE])
        self.assertEqual(("PASS", 1), (verdict, self.versions(w)["launcher-linux"]), said)

    def test_the_page_shows_the_changelog_late(self):
        w = self.killed_at_the_post("publish-nexus-page", "late-changelog", "after", late=LATE)
        verdict, said, _ = w.step(self.steps["publish-nexus-page"])
        self.assertEqual(("PASS", 1), (verdict, len(w.nexus.changelogs)), said)

    def test_somebody_else_added_one_at_that_moment(self):
        """Then nobody can tell whether this release's is there: a person looks, and nothing is uploaded."""
        w = self.killed_at_the_post(FILE, "two", "before")
        self.assertEqual(0, self.versions(w)["launcher-linux"])
        next(f for f in w.nexus.files if f["name"] == KINDS["launcher-linux"][1])["versions"] += 2
        verdict, said, _ = w.step(self.steps[FILE])
        self.assertEqual(("UNSURE", 2), (verdict, self.versions(w)["launcher-linux"]), said)
        self.assertIn("somebody else added one too", said)

    def test_nexus_py_began_and_this_goes_on(self):
        """The two keep one record: what nexus.py has put up is not put up again, whether it heard the answer or not."""
        for name, heard in (("heard", {"done": True}), ("lost", {})):
            with self.subTest(name=name):
                w = World(f"{self.tmp}/began-{name}", like=self.before(FILE))
                self.addCleanup(w.close)
                f = next(f for f in w.nexus.files if f["name"] == KINDS["launcher-linux"][1])
                state = f"{w.base}/nexus-state.json"
                d = nexus_tests.nexus.load_state(state)
                d.setdefault("sent", {})[V] = {"launcher-linux": {"before": f["versions"], "at": 0, **heard}}
                put(state, json.dumps(d))
                f["versions"] += 1
                verdict, said, _ = w.step(self.steps[FILE])
                self.assertEqual(("PASS", {}, []), (verdict, w.nexus.uploads, w.nexus.versions), said)
                self.assertTrue(json.loads(read(state))["sent"][V]["launcher-linux"]["done"])

    def test_this_began_and_nexus_py_goes_on(self):
        w = self.killed_at_the_post(FILE, "over", "after")
        name = KINDS["launcher-linux"][1]
        sent = nexus_tests.nexus.load_state(f"{w.base}/nexus-state.json")["sent"][V]["launcher-linux"]
        self.assertNotIn("done", sent)
        self.assertTrue(nexus_tests.nexus.landed(sent, lambda: next(f["versions"] for f in w.nexus.files if f["name"] == name), name))


if __name__ == "__main__":
    unittest.main()
