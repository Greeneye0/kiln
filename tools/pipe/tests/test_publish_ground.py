# SPDX-License-Identifier: MIT
"""What stops a go because the outside is not what the release was prepared on. Each fault is planted in a prepared release of its own."""
import json
import os
import unittest

from tests.prepared import Prepared
from tests.world import GITHUB, KILN, V, module, put, read, run

publish_git = module("publish_git", f"{KILN}/tools/release/lib/publish_git.py")
PUBLIC_FILES = ["^src/data/", "^content/"]   # as in the world's private file


class Ground(Prepared):
    def test_the_ground_moved(self):
        w = self.world(self.ready)
        d = f"{w.base}/other"
        run("git", "clone", "-q", f"{w.base}/remote/kiln.git", d)
        put(f"{d}/somebody.txt", "else\n")
        run("git", "-C", d, "add", "-A")
        run("git", "-C", d, "commit", "-q", "-m", "somebody else's work")
        run("git", "-C", d, "push", "-q", "origin", "main")
        r = w.go(want=1)
        self.assertIn("Kiln's main moved from", r.out)
        self.nothing_public(w)
        # prepared again, the closing commit is made anew on top of both, and nothing is forced
        w.prepare()
        w.go()
        log = run("git", "-C", f"{w.base}/remote/kiln.git", "log", "--format=%s", "main")
        self.assertIn("somebody else's work", log)
        self.assertIn(f"Kiln roadmap: {V} released", log)
        self.assertNotIn("force", read(f"{w.base}/log/push"))

    def test_somebody_deployed_another_site(self):
        w = self.world(self.ready)
        put(f"{w.base}/live/releases/{'a' * 40}/.ok")
        run("ln", "-sfn", f"releases/{'a' * 40}", f"{w.base}/live/current")
        self.assertIn("what is live on the site moved", w.go(want=1).out)
        self.nothing_public(w)

    def test_commits_of_the_site_that_nobody_pushed_are_named(self):
        w = self.world(self.ready)
        put(f"{w.base}/site/src/later.md", "for later\n")
        for words in (("add", "-A"), ("commit", "-qm", "A page for later")):
            run("git", "-C", f"{w.base}/site", *words)
        said = w.go().out
        self.assertRegex(said, r'publish-site-commit .*left out: what the site\'s clone has on main and origin does not: 1 commit\(s\), the newest "A page for later"')
        self.assertNotIn("src/later.md", run("git", "-C", f"{w.base}/remote/site.git", "ls-tree", "-r", "--name-only", "main"))

    def test_the_site_is_a_folder_of_its_repository(self):
        """site.folder: the release writes into the folder, and the public site gets the same files under the same names as without one."""
        w = self.world(self.fresh)
        site, public = f"{w.base}/site", f"{w.base}/remote/public.git"
        before = run("git", "-C", public, "ls-tree", "-r", "--name-only", "main").split()
        os.makedirs(f"{site}/web")
        for words in (("mv", "src", "content", "web/"), ("commit", "-qm", "The site moves into a folder"), ("push", "-q", "origin", "main")):
            run("git", "-C", site, *words)
        rev = run("git", "-C", site, "rev-parse", "HEAD")
        put(f"{w.base}/live/releases/{rev}/.ok")
        run("ln", "-sfn", f"releases/{rev}", f"{w.base}/live/current")
        w.private(site__folder="web", site__update=['cp "$NOTES" "web/content/notes/$VERSION.md"', "mkdir -p web/content/skill && cp -r \"$KILN\"/agent/skills/. web/content/skill/"],
                  site__build="cp -a web/content web/src \"$DIST/\"", site__files=["^web/src/data/", "^web/content/"], site__may_differ=["^web/src/data/"])
        w.prepare()
        w.go()
        def files(repo, at):
            return dict(reversed(line.split("\t")) for line in run("git", "-C", repo, "ls-tree", "-r", at).splitlines())
        whole, inside, out = files(f"{w.base}/remote/site.git", "main"), files(f"{w.base}/remote/site.git", "main:web"), files(public, "main")
        self.assertEqual([], [p for p in whole if p.startswith(("src/", "content/"))])
        self.assertIn(f"content/notes/{V}.md", inside)
        self.assertNotEqual("{}", run("git", "-C", f"{w.base}/remote/site.git", "show", "main:web/src/data/kilnRoadmap.json"))
        self.assertEqual([], [p for p in before if p not in out])
        listed = {p: v for p, v in inside.items() if p.startswith(("src/data/", "content/"))}
        self.assertEqual(listed, {p: v for p, v in out.items() if p.startswith(("src/data/", "content/"))})

    def test_the_nexus_page_was_edited(self):
        w = self.world(self.ready)
        w.nexus.description += "\nA line that somebody wrote by hand."
        r = w.go(want=1)
        self.assertIn("somebody edited the page's text", r.out)
        self.nothing_public(w)
        w.prepare()
        w.go()
        self.assertIn("A line that somebody wrote by hand.", w.nexus.description)
        self.assertIn(f"Kiln {V} is out", w.nexus.description)

    def test_somebody_changed_the_feed_at_that_moment(self):
        """The feed is read, changed and put back. What somebody announced in between must not be lost."""
        w = self.world(self.ready)
        ssh, feed = read(f"{w.base}/bin/ssh"), f"{w.web}/status/feed.json"
        put(f"{w.base}/bin/ssh", ssh.replace("moment ssh before\n", f"[[ $* != *--server*feed.json.new* ]] || sed -i 's/{{/{{\"told\": \"meanwhile\",/;1q' {feed}\nmoment ssh before\n"), 0o755)
        put(feed, json.dumps(json.loads(read(feed))) + "\n")
        r = w.go(want=1)
        self.assertIn("somebody changed the feed at this very moment", r.out)
        self.assertEqual(["publish-feed"], [s for s in w.status()["red"]])
        put(f"{w.base}/bin/ssh", ssh, 0o755)
        w.go()
        now = json.loads(read(feed))
        self.assertEqual(("meanwhile", V), (now.get("told"), now["latest"]["dev"]["version"]))

    def test_what_would_go_public_is_checked_against_the_list(self):
        """The commit for the public site is made of listed files only. Should another one ever get there, the check sees it."""
        w = self.world(self.ready)
        private, public = f"{w.base}/site", f"{w.base}/public"
        base, new = run("git", "-C", public, "rev-parse", "origin/main"), run("git", "-C", public, "rev-parse", f"refs/pipe/release/{V}")
        commit = run("git", "-C", private, "rev-parse", f"refs/pipe/release/{V}")
        def bad(tip, unlisted=()):
            return [f"{p}: {t}" for p, t in publish_git.check_public(private, commit, public, base, tip, PUBLIC_FILES, list(unlisted))]
        self.assertEqual([], bad(new))
        self.assertIn("names an unlisted page (entry 1", " ".join(bad(new, ["fewer surprises"])))
        git = publish_git.Git(public, "A <a@example.invalid>", "2026-12-25T00:00:00Z")
        blob = git("hash-object", "-w", "--stdin", data=b"a plan\n")
        listed = next(p for p in git.files(new) if git.files(new)[p] != git.files(base).get(p))
        kept = {p: v for p, v in git.files(new).items() if git.files(base).get(p) != v}
        self.assertIn("plans/x.md: it changes, but it is not on the list", " ".join(bad(git.commit(base, {**kept, "plans/x.md": ("100644", blob)}, "x"))))
        self.assertIn(f"{listed}: it is not byte for byte", " ".join(bad(git.commit(base, {**kept, listed: ("100644", blob)}, "x"))))
        self.assertIn("is not one commit on the public main", " ".join(bad(git.commit(new, {"content/more.md": ("100644", blob)}, "x"))))

    def test_the_web_server_does_not_answer(self):
        w = self.world(self.ready)
        put(f"{w.base}/ssh-down")
        self.assertIn("does not answer", w.go(want=3).out)
        os.unlink(f"{w.base}/ssh-down")
        w.go()

    def test_a_draft_from_an_earlier_try_is_found(self):
        """Two drafts of one tag, the way it happened: nothing guesses which one is right."""
        w = self.world(self.ready)
        w.gh("release", "create", f"v{V}", "--repo", GITHUB, "--draft", "--target", w.build, "--title", "by hand", "--notes", "x")
        self.assertIn("2 releases or drafts", w.go(want=1).out)
        self.nothing_public(w)

    def test_a_changed_receipt_or_checkout_is_refused(self):
        w = self.world(self.ready)
        path = f"{w.state}/{V}/{w.receipt}/in/receipt.json"
        whole = read(path)
        put(path, whole.replace('"644"', '"755"', 1))
        self.assertIn("was changed after it was written", w.go(want=4).out)
        self.assertEqual(1, w.pipe("prove", path).code)
        put(path, whole)
        self.assertEqual(0, w.pipe("prove", path).code)
        put(f"{w.kiln}/managed/Kiln.Api/Mods.cs", "another file\n")
        self.assertIn("Mods.cs differ", w.go(want=4).out)
        self.nothing_public(w)

    def test_the_folder_must_be_built_from_this_history(self):
        w = self.world(self.fresh)
        put(f"{w.kiln}/crates/kiln-manage/src/profile.rs", read(f"{w.kiln}/crates/kiln-manage/src/profile.rs") + "// more\n")
        w.commit("code after the build")
        self.assertIn("files that go into Kiln: crates/kiln-manage/src/profile.rs", w.prepare(want=4).out)


if __name__ == "__main__":
    unittest.main()
