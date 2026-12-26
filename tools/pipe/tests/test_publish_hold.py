# SPDX-License-Identifier: MIT
"""Who says go: the hold wins over everything, an old receipt never publishes a new build, and undo waits for nobody."""
import json
import os
import threading
import time
import unittest

from tests.prepared import Prepared
from tests.world import OLD, V, put, read, run

DATA = f"docs/kiln/release-notes/{V}.toml"


class Hold(Prepared):
    def test_a_hold_wins_over_go(self):
        w = self.world(self.ready)
        self.assertEqual(0, w.pipe("hold", V, "--reason", "the owner said wait", "--by", "owner").code)
        r = w.go(want=5)
        self.assertIn("the owner said wait (owner)", r.out)
        self.assertIsNone(w.status()["go"], "a go that was refused is not kept for later")
        self.nothing_public(w)
        self.assertRegex(w.pipe("status", V).out, "^ON HOLD")
        self.assertEqual(0, w.pipe("hold", V, "--lift").code)
        self.assertIn("FINISHED", w.go().out)

    def test_a_hold_before_anything_was_sent(self):
        """Said before the release is prepared: then nothing leaves this machine, and the branch with the notes is not seen on GitHub either."""
        w = self.world(self.fresh)
        w.pipe("hold", V, "--reason", "the owner said wait", "--by", "owner")
        self.assertIn("the owner said wait (owner): nothing leaves this machine", w.pipe("plan", f"release:{V}").out)
        self.assertIn("no further step sends anything out", w.prepare(want=5).out)
        self.assertFalse(os.path.exists(f"{w.base}/log/push"), "something was pushed")
        self.assertEqual([], w.releases(f"v{V}"))
        self.assertEqual([], [n for n in os.listdir(f"{w.web}/downloads") if n.startswith(".")])
        self.assertEqual([w.site0], os.listdir(f"{w.base}/live/releases"))
        w.pipe("hold", V, "--lift")
        w.prepare()
        w.go()

    def test_a_hold_in_the_data_file_on_the_disk_wins_too(self):
        w = self.world(self.ready)
        w.data(hold="not before Friday")
        self.assertIn("not before Friday", w.go(want=5).out)
        self.nothing_public(w)
        put(f"{w.kiln}/{DATA}", "not a TOML file [")
        self.assertNotEqual(0, w.go(want=None).code)
        self.nothing_public(w)
        w.data()
        w.go()

    def test_a_hold_that_comes_while_go_runs(self):
        """Said while the draft becomes the release: the manifests do not go out, and go goes on after the hold is lifted."""
        w = self.world(self.ready)
        gh = read(f"{w.base}/bin/gh")
        ledger = f"{w.state}/{V}/ledger.jsonl"
        line = json.dumps({"schema": 1, "t": "2026-12-25T00:00:00Z", "ev": "hold", "reason": "stop", "by": "owner"})
        put(f"{w.base}/bin/gh", gh.replace('elif what == "edit":\n', f'elif what == "edit":\n    open({ledger!r}, "a").write({line!r} + "\\n")\n'), 0o755)
        r = w.go(want=5)
        self.assertIn("on hold: stop (owner)", r.out)
        self.assertIn(f"but this is out already: the download folder downloads/{V}", r.out)
        self.assertIn(f"the release v{V} on GitHub", r.out)
        self.assertEqual({OLD}, set(w.manifests().values()))
        self.assertEqual({}, w.nexus.uploads)
        put(f"{w.base}/bin/gh", gh, 0o755)
        w.go(want=5)
        w.pipe("hold", V, "--lift")
        w.go()
        self.assertEqual({V}, set(w.manifests().values()))

    def test_a_hold_that_comes_inside_the_manifests_step(self):
        """The last moment at which it counts: the files lie beside the old ones already, and none has taken their place."""
        w = self.world(self.ready)
        ssh = read(f"{w.base}/bin/ssh")
        line = json.dumps({"schema": 1, "t": "2026-12-25T00:00:00Z", "ev": "hold", "reason": "stop", "by": "owner"})
        put(f"{w.base}/bin/ssh", ssh.replace("moment ssh before\n", f"[[ $* != *--server*latest.json.new* ]] || echo '{line}' >>'{w.state}/{V}/ledger.jsonl'\nmoment ssh before\n"), 0o755)
        r = w.go(want=5)
        self.assertIn("on hold: stop (owner)", r.out)
        self.assertIn("publish-github", w.status()["done"])
        self.assertEqual({OLD}, set(w.manifests().values()))
        put(f"{w.base}/bin/ssh", ssh, 0o755)
        w.pipe("hold", V, "--lift")
        self.assertIn("FINISHED", w.go().out)

    def test_the_connection_breaks_right_after_the_first_manifest(self):
        """It is out and the answer got lost. From then on nobody may read that a hold keeps it back."""
        w = self.world(self.ready)
        ssh = read(f"{w.base}/bin/ssh")
        put(f"{w.base}/bin/ssh", ssh.replace("moment ssh after\n", "moment ssh after\n[[ $* != 'mv -f '*latest.json.new* ]] || exit 255\n"), 0o755)
        w.go(want=None)
        self.assertEqual({OLD, V}, set(w.manifests().values()))
        self.assertRegex(w.pipe("status", V).out, "^NOT FINISHED")
        r = w.pipe("hold", V, "--reason", "wait", "--by", "owner")
        self.assertEqual((1, True), (r.code, "is public already, so nothing is held: pipe undo" in r.out), r.out)
        put(f"{w.base}/bin/ssh", ssh, 0o755)
        self.assertIn("FINISHED", w.go().out)

    def test_go_waits_for_every_sign_off(self):
        w = self.world(self.ready)
        path = f"{w.state}/{V}/hold-check.txt"
        os.unlink(path)
        self.assertIn(f"sign-off OPEN  the labs: {path} is not written yet", w.pipe("plan", f"release:{V}").out)
        r = w.go(want=5)
        self.assertIn("sign-off OPEN  the labs", r.out)
        self.assertIn("go can't be given while a sign-off is open", r.out)
        self.nothing_public(w)
        self.assertRegex(w.pipe("status", V).out, "^WAITS FOR A SIGN-OFF")
        self.assertEqual(5, w.pipe("go", V).code, "a standing permission does not replace it")
        w.sign(build="9" * 40)
        self.assertIn(f"does not say '{w.build[:10]}'", w.go(want=5).out)
        self.nothing_public(w)
        w.sign()
        self.assertIn("sign-off there the labs", w.pipe("plan", f"release:{V}").out)
        self.assertRegex(w.pipe("status", V).out, "^READY")
        self.assertIn("FINISHED", w.go().out)

    def test_an_old_go_never_publishes_a_new_build(self):
        w = self.world(self.ready)
        old = w.receipt
        put(f"{w.release}/linux/another.txt", "another build\n")
        run("python3", "-I", f"{w.kiln}/tools/release/lib/release.py", "sums", w.release)
        w.prepare()
        self.assertNotEqual(old, w.receipt)
        r = w.go(receipt=old, want=4)
        self.assertIn(f"{old} is not the receipt of {V} any more", r.out)
        self.nothing_public(w)
        self.assertEqual([f".new-{w.receipt}", f".new-{w.receipt}.ok"], sorted(n for n in os.listdir(f"{w.web}/downloads") if n.startswith(".new")))
        w.go()
        self.assertTrue(os.path.exists(f"{w.web}/downloads/{V}/linux/another.txt"))
        # and once it is public, no other files ever
        put(f"{w.release}/linux/another.txt", "a third build\n")
        run("python3", "-I", f"{w.kiln}/tools/release/lib/release.py", "sums", w.release)
        self.assertIn("never gets other files", w.prepare(want=4).out)

    def test_without_a_receipt_only_a_patch_with_a_standing_permission(self):
        w = self.world(self.ready)
        w.private(leave_out=["standing_go"])
        r = w.pipe("go", V)
        self.assertEqual(4, r.code)
        self.assertIn(f"--receipt {w.receipt}", r.out)
        self.nothing_public(w)
        w.private()
        self.assertEqual(0, w.pipe("go", V).code)
        self.assertEqual(0, w.pipe("undo", V).code)
        r = w.pipe("go", V)
        self.assertEqual(4, r.code)
        self.assertIn("taken back once", r.out)

    def test_undo_while_go_runs(self):
        """A step after the manifests takes long; undo does not wait for it."""
        w = self.world(self.ready)
        w.private(host__tidy="sleep 60; : --delete")
        out = {}
        t = threading.Thread(target=lambda: out.update(go=w.go(want=None)))
        t.start()
        until = time.monotonic() + 60
        while time.monotonic() < until and (set(w.manifests().values()) != {V} or "publish-nexus-page" not in w.status()["done"]):
            time.sleep(0.2)
        began = time.monotonic()
        r = w.pipe("undo", V)
        took = time.monotonic() - began
        t.join(60)
        self.assertEqual(0, r.code, r.out)
        self.assertLess(took, 20)
        self.assertEqual(5, out["go"].code, out["go"].out)
        self.assertEqual({OLD}, set(w.manifests().values()))
        self.assertRegex(w.pipe("status", V).out, "^TAKEN BACK")


if __name__ == "__main__":
    unittest.main()
