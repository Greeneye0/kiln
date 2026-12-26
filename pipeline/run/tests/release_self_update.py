# SPDX-License-Identifier: MIT
"""gate-self-update.py: what the last released launcher has to do with a release, and with one that is signed with a key made for a test."""
import importlib.util
import os
import tempfile
from pathlib import Path
import unittest

SCRIPT = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "gate-self-update.py")
spec = importlib.util.spec_from_file_location("gate_self_update", SCRIPT)
gate = importlib.util.module_from_spec(spec)
spec.loader.exec_module(gate)

MANIFEST = {"version": "0.2.0-dev.4.1", "kiln": {"runtime": "0.2.0-dev.4.1+1", "channel": "dev"}, "platforms": {"linux-x86_64-appimage": {"sha256": "new"}}}
SETTINGS = {"savesKeep": 7, "updateCheck": True, "updateChannel": "dev"}
NO = "the signature does not match the file"
SAID = "2026-12-25T23:39:34Z task: update_install-1-6b2efeb5 failed: [refused] The update could not be downloaded and verified from any source. \"%s\" (last step: x)"
SAW = dict(download=True, started=True, game_install=0, game_before="0.2.0-dev.4.0+1", offered=True, pressed=True, heard=True, settings=SETTINGS,
           asked=[[0, "https://frostdev.io/kiln/updates/dev/latest.json", 200]])


def updated(source="frostdev"):
    name = {"frostdev": "frostdev.io", "github": "GitHub"}[source]
    return dict(SAW, source=source, in_place=True, file="new", restarted=True, runs=True, updated=True, game_after="0.2.0-dev.4.1+1", log=[
        f"update: 0.2.0-dev.4.1 from {name} is in place", "runtime: Kiln 0.2.0-dev.4.1+1 downloaded (Pack, 0 bytes) and checked"])


def refused(source="frostdev", words=None):
    words = words or (f"frostdev.io: {NO}; GitHub: {NO}" if source == "frostdev" else f"frostdev.io: no answer; GitHub: {NO}")
    return dict(SAW, source=source, in_place=False, file="last", restarted=False, runs=None, updated=None, game_after="0.2.0-dev.4.0+1", log=[SAID % words, "update: later words"])


class StandIn(unittest.TestCase):
    def test_both_runtime_files_at_both_addresses(self):
        spec = importlib.util.spec_from_file_location("inside", SCRIPT.replace(".py", "-inside.py"))
        inside = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(inside)
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "updates/github").mkdir(parents=True)
            (root / "updates/frostdev.io").mkdir()
            (root / "updates/github/latest.json").write_text('{"platforms": {}}')
            pin = {kind: {"name": name, "urls": [f"https://{host}/path/{name}" for host in inside.HOSTS]}
                   for kind, name in (("zip", "a.zip"), ("pack", "a.tar.zst"))}
            files = inside.feeds(tmp, "dev", pin)
            for artifact in pin.values():
                for url in artifact["urls"]:
                    self.assertEqual(f"{tmp}/runtime/{artifact['name']}", files[url])


class Judge(unittest.TestCase):
    def wrong(self, seen, last=None):
        verdict, _, facts = gate.judge(seen, MANIFEST, last)
        bad = [f["id"] for f in facts if not f["ok"]]
        self.assertEqual("FAIL" if bad else "PASS", verdict)
        return bad

    def test_a_release(self):
        for source in ("frostdev", "github"):
            self.assertEqual([], self.wrong(updated(source)))
            self.assertIn("it downloads this release and puts it into its place", self.wrong(refused(source)))

    def test_an_install_alone_does_not_prove_the_download_or_the_resume(self):
        seen = updated()
        self.assertIn("the launcher library downloads and verifies the pinned runtime from frostdev.io", self.wrong({**seen, "download": False}))
        self.assertIn("the shipped launcher resumes and checks the pack", self.wrong({**seen, "log": seen["log"][:1]}))
        self.assertIn("the launcher library downloads and verifies the pinned runtime from GitHub", self.wrong({**refused("github"), "download": False}, "last"))

    def test_a_build_that_nobody_may_get(self):
        for source in ("frostdev", "github"):
            self.assertEqual([], self.wrong(refused(source), "last"))
            self.assertEqual(5 if source == "frostdev" else 4, len(self.wrong(updated(source), "last")))   # all but the settings

    def test_it_is_refused_for_another_reason(self):
        self.assertEqual(["it refuses the file from GitHub for its signature"], self.wrong(refused(words=f"frostdev.io: {NO}; GitHub: no answer"), "last"))

    def test_something_changed_all_the_same(self):
        for change, fact in ((dict(file="new"), "the last launcher is still the player's"), (dict(game_after="0.2.0-dev.4.1+1"), "the game's Kiln is as it was"),
                             (dict(settings={}), "the player's settings are kept")):
            self.assertEqual([fact], self.wrong({**refused(), **change}, "last"))

    def test_nobody_pressed_the_button(self):
        self.assertEqual("UNSURE", gate.judge({**refused(), "pressed": False}, MANIFEST, "last")[0])


if __name__ == "__main__":
    unittest.main()
