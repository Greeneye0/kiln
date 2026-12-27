# SPDX-License-Identifier: MIT
"""A release for the beta channel alone changes nothing that the others use, and one for stable is offered to nobody before its manifests
are. Both in a world that has a stable release already."""
import json
import os
import unittest

from tests.prepared import Prepared
from tests.world import GITHUB, KINDS, OLD, STABLE, put, read, run

BETA = "1.3.0-beta.2"


def around(w):
    """All that a release for beta alone must leave as it is."""
    return {"git": {n: w.remote(n) for n in ("kiln", "site", "public")}, "live": os.readlink(f"{w.base}/live/current"), "releases": sorted(os.listdir(f"{w.base}/live/releases")),
            "links": [os.readlink(f"{w.web}/{x}") for x in ("api", "mcp/current.zip")], "program": read(f"{w.web}/mcp/program"),
            "nexus": (w.nexus.description, len(w.nexus.uploads), len(w.nexus.changelogs), [f["versions"] for f in w.nexus.files]), "images": {t: w.image(t) for t in ("stable", "dev", "latest")},
            "channels": {k: v for k, v in w.manifests().items() if not k.endswith("-beta")}, "feed": json.loads(read(f"{w.web}/status/feed.json"))["latest"]["dev"],
            "archive": os.path.exists(f"{w.base}/archive")}


class Beta(Prepared):
    HOW = {"v": BETA, "channels": ("beta",), "stable": True}

    def test_a_beta_and_back(self):
        w = self.world(self.fresh)
        before = around(w)
        plan = w.pipe("plan", f"release:{BETA}").out
        self.assertIn(f"Kiln {BETA} for beta", plan)
        self.assertEqual(8, plan.count("NOT DONE: a release for the beta channel alone leaves it as it is"), plan)
        self.assertIn("who may say go: somebody who names its receipt", plan)
        w.prepare()
        self.nothing_public(w)
        self.assertEqual(w.top, w.remote("kiln", f"release/{BETA}"))
        self.assertEqual(4, w.pipe("go", BETA).code, "a standing permission covers no beta")
        w.go()
        self.assertEqual(before, around(w))
        self.assertEqual({"1.3.0+beta.2"}, {v for k, v in w.manifests().items() if k.endswith("-beta")})
        [r] = w.releases(f"v{BETA}")
        self.assertEqual((False, True, "Kiln 1.3.0 beta 2 (test build)"), (r["draft"], r["prerelease"], r["name"]))
        self.assertEqual(f"v{STABLE}", json.loads(w.gh("api", f"repos/{GITHUB}/releases/latest"))["tag_name"])
        d = f"{w.web}/downloads/{BETA}"
        run("sha256sum", "--quiet", "-c", "SHA256SUMS", cwd=d)
        self.assertFalse(os.path.exists(f"{d}/sdk"))
        self.assertEqual(w.image(BETA), w.image("beta"))
        self.assertNotIn(w.image("beta"), (None, w.old_image))
        feed = json.loads(read(f"{w.web}/status/feed.json"))["latest"]["beta"]
        self.assertEqual(("1.3.0+beta.2", f"https://github.com/{GITHUB}/releases/tag/v{BETA}"), (feed["version"], feed["notesUrl"]))
        self.assertEqual(1, len(os.listdir(f"{w.base}/kept-symbols")))
        r = w.pipe("undo", BETA)
        self.assertEqual(0, r.code, r.out)
        self.assertNotIn("Nexus", r.out)
        self.assertEqual(before, around(w))
        self.assertEqual({"stable": STABLE, "dev": OLD, "beta": OLD}, {k.partition("-")[2]: v for k, v in w.manifests().items()})
        self.assertEqual(OLD, json.loads(read(f"{w.web}/status/feed.json"))["latest"]["beta"]["version"])

    def test_the_first_beta_there_ever_was(self):
        """The channel is new: undo leaves none, for there is no build to go back to."""
        w = self.world(self.fresh)
        os.unlink(f"{w.web}/updates/beta/latest.json")
        w.gh("release", "delete-asset", "updates-beta", "latest.json", "--repo", GITHUB, "--yes")
        w.prepare()
        w.go()
        self.assertEqual("1.3.0+beta.2", w.manifests()["web-beta"])
        r = w.pipe("undo", BETA)
        self.assertEqual(0, r.code, r.out)
        self.assertFalse(os.path.exists(f"{w.web}/updates/beta/latest.json"))
        self.assertEqual([], w.releases("updates-beta")[0]["assets"])


class BetaWithSdk(Prepared):
    HOW = {**Beta.HOW, "sdk_site": True}

    def test_only_this_builds_folder_gets_the_sdk(self):
        w = self.world(self.ready)
        before = around(w)
        w.go()
        self.assertEqual(before, around(w))
        d = f"{w.web}/downloads/{BETA}"
        run("sha256sum", "--quiet", "-c", "SHA256SUMS", cwd=d)
        self.assertIn(f"  sdk/Kiln.Api.{BETA}.nupkg", read(f"{d}/SHA256SUMS"))

    def test_a_different_sdk_at_the_same_address_stays(self):
        w = self.world(self.fresh)
        path = f"{w.web}/downloads/{BETA}/sdk/Kiln.Api.{BETA}.nupkg"
        put(path, "earlier bytes")
        w.prepare(want=1)
        self.assertIn("cannot offer another SDK", w.red_logs())
        self.assertEqual("earlier bytes", read(path))

    def test_private_words_stop_it_before_upload(self):
        w = self.world(self.fresh)
        put(f"{w.base}/private-words.txt", "hello\n")
        w.prepare(want=1)
        self.assertIn("private words", w.red_logs())
        self.nothing_public(w)


class Stable(Prepared):
    HOW = {"v": "1.2.0", "channels": ("stable", "dev", "beta"), "stable": True}

    def latest(self, w):
        return json.loads(w.gh("api", f"repos/{GITHUB}/releases/latest"))["tag_name"]

    def test_a_stable_release_and_back(self):
        """Launchers of the stable channel ask GitHub for its latest release. A hold that comes while the draft becomes the release must still win."""
        w = self.world(self.ready)
        gh, ledger = read(f"{w.base}/bin/gh"), f"{w.state}/{w.v}/ledger.jsonl"
        line = json.dumps({"schema": 1, "t": "2026-12-25T00:00:00Z", "ev": "hold", "reason": "stop", "by": "owner"})
        put(f"{w.base}/bin/gh", gh.replace('elif what == "edit":\n', f'elif what == "edit":\n    open({ledger!r}, "a").write({line!r} + "\\n")\n'), 0o755)
        w.go(want=5)
        put(f"{w.base}/bin/gh", gh, 0o755)
        self.assertFalse(w.releases(f"v{w.v}")[0]["draft"])
        self.assertEqual(f"v{STABLE}", self.latest(w), "the stable channel got it although it was on hold")
        self.assertEqual({STABLE, OLD}, set(w.manifests().values()))
        w.pipe("hold", w.v, "--lift")
        w.go()
        self.assertEqual(f"v{w.v}", self.latest(w))
        self.assertEqual({w.v}, set(w.manifests().values()))
        self.assertEqual({w.image(w.v)}, {w.image(t) for t in ("stable", "dev", "beta", "latest")})
        self.assertIn(f"Kiln {w.v} is out", w.nexus.description)
        self.assertIn("https://example.invalid/notes/1-2-0]notes", w.nexus.description)
        self.assertEqual(len(KINDS), len(w.nexus.files))
        r = w.pipe("undo", w.v)
        self.assertEqual(0, r.code, r.out)
        self.assertEqual(f"v{STABLE}", self.latest(w))
        self.assertEqual({"stable": STABLE, "dev": OLD, "beta": OLD}, {k.partition("-")[2]: v for k, v in w.manifests().items()})
        self.assertEqual({w.old_image}, {w.image(t) for t in ("stable", "dev", "latest")})
        # an undo that was killed after the release lost the word "latest" and before the one from before got it: GitHub chose another one
        put(f"{w.base}/older/latest.json", json.dumps({"version": "1.0.0"}))
        w.gh("release", "create", "v1.0.0", "--repo", GITHUB, "--target", w.remote("kiln"), "--title", "1.0.0", "--notes", "", f"{w.base}/older/latest.json")
        w.gh("release", "edit", "v1.0.0", "--repo", GITHUB, "--latest")
        self.assertEqual("v1.0.0", self.latest(w))
        self.assertEqual(0, w.pipe("undo", w.v).code)
        self.assertEqual(f"v{STABLE}", self.latest(w))
        w.go()
        self.assertEqual({w.v}, set(w.manifests().values()))


if __name__ == "__main__":
    unittest.main()
