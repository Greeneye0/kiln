# SPDX-License-Identifier: MIT
"""What happens outside between "go" and the end: a newer release, somebody's push, another site. A release that is public is finished
all the same, never over somebody else's work, and undo takes back only what is this release's."""
import json
import os
import shutil
import unittest

from tests.prepared import Prepared
from tests.world import GITHUB, OLD, V, put, read, run

NEWER = "1.2.0-dev.4.9"


class After(Prepared):
    def newer(self, w, *channels):
        """Another release is out in these channels, on both hosts, with its image tags."""
        for ch in channels:
            put(f"{w.web}/updates/{ch}/latest.json", json.dumps(w.old_manifest(NEWER, f"https://test.example.invalid/downloads/{NEWER}/linux/launcher")))
            put(f"{w.base}/newer/latest.json", json.dumps(w.old_manifest(NEWER, "https://github.invalid/x")))
            w.gh("release", "upload", f"updates-{ch}", "--repo", GITHUB, "--clobber", f"{w.base}/newer/latest.json")
        put(f"{w.web}/downloads/{NEWER}/linux/launcher", NEWER)

    def push(self, w, name, path="somebody.txt", text="else\n"):
        d = f"{w.base}/other-{name}"
        run("git", "clone", "-q", f"{w.base}/remote/{name}.git", d)
        put(f"{d}/{path}", text)
        run("git", "-C", d, "add", "-A")
        run("git", "-C", d, "commit", "-q", "-m", "somebody else's work")
        run("git", "-C", d, "push", "-q", "origin", "main")
        return run("git", "-C", d, "rev-parse", "HEAD")

    def test_a_newer_pointer_on_one_host_holds_both_on_resume(self):
        w = self.world(self.ready)
        w.go("--only", "publish-manifests", want=2)
        self.newer(w, "dev")
        for ch in ("dev", "beta"):
            shutil.copyfile(f"{w.state}/{V}/{w.receipt}/before/web-{ch}.json", f"{w.web}/updates/{ch}/latest.json")
        w.go()
        self.assertEqual({"web-dev": OLD, "github-dev": NEWER, "web-beta": V, "github-beta": V}, w.manifests())

    def test_a_newer_release_came_out_before_this_one_was_finished(self):
        w = self.world(self.ready)
        w.go("--only", "publish-manifests", want=2)
        self.newer(w, "dev")
        # and this one had stopped between its two channels, so the manifests step has work left
        shutil.copyfile(f"{w.state}/{V}/{w.receipt}/before/web-beta.json", f"{w.web}/updates/beta/latest.json")
        feed = json.loads(read(f"{w.web}/status/feed.json"))["latest"]["dev"]
        image, latest = w.image("dev"), w.image("latest")
        r = w.go()
        self.assertIn("FINISHED", r.out)
        self.assertEqual(["latest.json"], os.listdir(f"{w.web}/updates/dev"))
        self.assertEqual({"web-dev": NEWER, "github-dev": NEWER, "web-beta": V, "github-beta": V}, w.manifests())
        now = json.loads(read(f"{w.web}/status/feed.json"))["latest"]
        self.assertEqual((feed, V), (now["dev"], now["beta"]["version"]))
        self.assertEqual((image, latest, w.image(V)), (w.image("dev"), w.image("latest"), w.image("beta")))
        # taken back: beta gets the build from before, dev keeps the newer one
        self.assertEqual(0, w.pipe("undo", V).code)
        self.assertEqual({"web-dev": NEWER, "github-dev": NEWER, "web-beta": OLD, "github-beta": OLD}, w.manifests())
        self.assertEqual((image, latest), (w.image("dev"), w.image("latest")))

    def test_a_newer_release_is_out_everywhere(self):
        """Then nothing of what follows the channels is this release's any more: the feed, the image tags and the page on Nexus stay."""
        w = self.world(self.ready)
        w.go("--only", "publish-manifests", want=2)
        self.newer(w, "dev", "beta")
        feed, text, tags = read(f"{w.web}/status/feed.json"), w.nexus.description, [w.image(t) for t in ("dev", "beta", "latest")]
        w.go()
        self.assertEqual((feed, text, tags), (read(f"{w.web}/status/feed.json"), w.nexus.description, [w.image(t) for t in ("dev", "beta", "latest")]))
        self.assertEqual(({}, []), (w.nexus.uploads, w.nexus.changelogs))
        w.pipe("undo", V)
        self.assertEqual({NEWER}, set(w.manifests().values()))

    def test_the_branches_moved_after_it_was_public(self):
        w = self.world(self.ready)
        w.go("--only", "publish-manifests", want=2)
        theirs = {name: self.push(w, name) for name in ("kiln", "site", "public")}
        self.assertIn("It was public already, so it goes on", w.go().out + w.pipe("log", "publish-ground-unmoved").out)
        for name, commit in theirs.items():
            log = run("git", "-C", f"{w.base}/remote/{name}.git", "log", "--format=%H %s", "main")
            self.assertIn(commit, log)
            self.assertIn(f"Merge the release of Kiln {V}", log)
        self.assertNotIn("force", read(f"{w.base}/log/push"))
        self.assertEqual(f"# Kiln {V}", run("git", "-C", f"{w.base}/remote/public.git", "show", f"main:content/notes/{V}.md").split("\n")[0])
        before = {name: w.remote(name) for name in theirs}
        w.go()
        self.assertEqual(before, {name: w.remote(name) for name in theirs}, "merged a second time")

    def test_a_push_that_does_not_merge(self):
        w = self.world(self.ready)
        w.go("--only", "publish-manifests", want=2)
        commit = self.push(w, "kiln", "tools/release/roadmap/roadmap.json", "{}\n")
        r = w.go(want=1)
        self.assertIn("does not merge with the release's commit by itself (tools/release/roadmap/roadmap.json): merge", r.out)
        self.assertEqual((commit, ["publish-main"]), (w.remote("kiln"), w.status()["open"]))

    def test_somebody_put_another_site_live_after_it_was_public(self):
        w = self.world(self.ready)
        w.go("--only", "publish-manifests", want=2)
        theirs = self.push(w, "site")
        put(f"{w.base}/live/releases/{theirs}/.ok")
        run("ln", "-sfn", f"releases/{theirs}", f"{w.base}/live/current")
        r = w.go(want=1)
        self.assertIn(f"somebody put {theirs[:12]} live on the site", r.out)
        self.assertEqual(f"releases/{theirs}", os.readlink(f"{w.base}/live/current"), "their site was replaced")
        self.assertIn(f"Merge the release of Kiln {V}", run("git", "-C", f"{w.base}/remote/site.git", "log", "-1", "--format=%s", "main"))
        # a person deploys main, which has both
        put(f"{w.base}/live/releases/{w.remote('site')}/.ok")
        run("ln", "-sfn", f"releases/{w.remote('site')}", f"{w.base}/live/current")
        w.go()
        # and undo leaves that site: this release never put one live
        live = os.readlink(f"{w.base}/live/current")
        self.assertEqual(0, w.pipe("undo", V).code)
        self.assertEqual(live, os.readlink(f"{w.base}/live/current"))

    def test_undo_remembers_the_previous_launchers_runtime_even_if_its_receipt_disappears(self):
        w = self.world(self.fresh)
        base = f"{w.web}/downloads/{OLD}"
        pair = [f"runtime/kiln-runtime-{OLD}.{ext}" for ext in ("tar.zst", "zip")]
        for f in pair:
            put(f"{base}/{f}", b"old")
        import release
        put(f"{base}/receipt.json", json.dumps(dict(schema=release.SCHEMA, kind="kiln-release-receipt", version=OLD,
                                                   files=[dict(path=f, size=3) for f in pair])))
        w.prepare()
        w.go()
        os.unlink(f"{base}/receipt.json")
        os.unlink(f"{base}/{pair[0]}")
        r = w.pipe("undo", V)
        self.assertEqual(2, r.code, r.out)
        self.assertIn(f"downloads/{OLD}/{pair[0]}", r.out)
        self.assertNotIn(f"downloads/{OLD}/{pair[1]}", r.out)
        self.assertTrue(os.path.exists(f"{w.web}/downloads/{V}/runtime/kiln-runtime-{V}.tar.zst"))

    def test_undo_says_when_the_build_from_before_is_gone(self):
        w = self.world(self.ready)
        w.go()
        mark = f"{w.web}/downloads/.new-{w.receipt}.ok"
        self.assertFalse(os.path.exists(mark))
        put(mark)   # go was killed right after the rename of the hidden folder
        w.go()
        self.assertFalse(os.path.exists(mark), "it stays there for ever")
        shutil.rmtree(f"{w.web}/downloads/{OLD}")
        r = w.pipe("undo", V)
        self.assertEqual(2, r.code, r.out)
        self.assertIn("TAKEN BACK", r.out)
        self.assertIn(f"does not have all of its files on the web server:\nhttp://127.0.0.1:{w.port}/downloads/{OLD}/linux/launcher", r.out)
        self.assertEqual({OLD}, set(w.manifests().values()))


if __name__ == "__main__":
    unittest.main()
