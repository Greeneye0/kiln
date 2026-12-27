# SPDX-License-Identifier: MIT
"""A whole release against a made-up outside world (tests/world.py): prepared, published, finished, taken back, published again."""
import json
import os
import re
import subprocess
import sys
import tempfile
import time
import unittest

from tests.world import API, BANNER, GITHUB, KILN, KINDS, MOD, OLD, OLDER, V, World, module, nexus_tests, put, read, run

last_release = module("last_release", f"{KILN}/pipeline/run/last-release.py")
publish_git = module("publish_git", f"{KILN}/tools/release/lib/publish_git.py")


class AWholeRelease(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        tmp = tempfile.TemporaryDirectory(prefix="pipe-test-", ignore_cleanup_errors=True)
        cls.addClassCleanup(tmp.cleanup)
        cls.w = World(f"{tmp.name}/w")
        cls.addClassCleanup(cls.w.close)

    def test_from_plan_to_undo(self):
        w = self.w
        for word in ("plan", "run"):   # a folder that nobody looked at as a whole goes nowhere
            no = w.pipe(word, f"release:{V}", *w.inputs())
            self.assertEqual(1, no.code, no.out)
            self.assertIn("no whole green run of release-checks is known for exactly these files", no.out)
        w.check_whole()
        plan = w.pipe("plan", f"release:{V}", *w.inputs())
        self.assertEqual(0, plan.code, plan.out)
        self.assertIn("checked as a whole: release-checks-", plan.out)
        self.assertIn("in order", plan.out)
        self.assertIn("sign-off OPEN  the labs", plan.out)
        # what will happen, in words, what is public from where on, and what nobody can take back
        order = [plan.out.index(x) for x in ("the draft is the release, and its tag names the commit", "the channel manifests name this release on both hosts", "from here on it is public",
                                             "the tags name this release's image".replace("the tags", "the server image's tags"), "what nobody can take back")]
        self.assertEqual(sorted(order), order, plan.out)
        self.assertIn("who may say go: a patch: the standing permission", plan.out)
        self.assertRegex(w.pipe("status", V).out, "^NOT PREPARED")

        # everything before "go": nobody sees any of it
        w.prepare()
        self.assertEqual({OLD}, set(w.manifests().values()))
        self.assertFalse(os.path.exists(f"{w.web}/downloads/{V}"))
        self.assertTrue(w.releases(f"v{V}")[0]["draft"])
        self.assertEqual("", w.tag(f"v{V}"))
        self.assertEqual(w.build, w.remote("kiln"), "main moved before go")
        self.assertEqual(w.top, w.remote("kiln", f"release/{V}"))
        self.assertEqual({}, w.nexus.uploads)
        self.assertRegex(w.pipe("status", V).out, "^READY")

        # the same again: the same receipt, nothing made twice
        receipt = w.receipt
        w.prepare()
        self.assertEqual(receipt, w.receipt)
        self.assertEqual(1, len(w.releases(f"v{V}")))
        proof = w.pipe("prove", V, "--input", f"release={w.release}")
        self.assertEqual(0, proof.code, proof.out)
        self.assertIn("PROVED", proof.out)

        out = w.go().out
        self.assertIn("FINISHED", out)
        self.is_out(once=True)
        self.assertRegex(w.pipe("status", V).out, "^FINISHED")

        # go again: every step looks, none acts
        before = self.outside()
        w.go()
        self.assertEqual(before, self.outside())

        began = time.monotonic()
        undo = w.pipe("undo", V)
        took = time.monotonic() - began
        self.assertEqual(0, undo.code, undo.out)
        back = float(re.search(r"no launcher is offered .* any more, ([\d.]+) s", undo.out)[1])
        print(f"undo: the manifests back after {back} s, all of it after {took:.1f} s")
        self.assertLess(back, 10)
        self.assertEqual({OLD}, set(w.manifests().values()))
        self.assertTrue(w.releases(f"v{V}")[0]["draft"])
        self.assertEqual({w.old_image}, {w.image("dev"), w.image("latest")})
        self.assertEqual(f"releases/{w.site0}", os.readlink(f"{w.base}/live/current"))
        self.assertEqual(f"downloads/{OLD}/sdk/api", os.readlink(f"{w.web}/api"))
        self.assertNotIn(V, read(f"{w.web}/status/feed.json"))
        self.assertRegex(w.pipe("status", V).out, "^TAKEN BACK")

        # and out again with the same receipt: still one upload of everything
        w.go()
        self.is_out(once=True)

    def outside(self):
        """What the world looks like: a step that acted a second time would show."""
        w = self.w
        return (len(w.nexus.uploads), len(w.nexus.versions), len(w.nexus.files), len(w.nexus.changelogs), read(f"{w.base}/log/push"), read(f"{w.web}/status/feed.json"),
                [json.loads(x)[1] for x in read(f"{w.base}/log/gh").splitlines() if json.loads(x)[0] == "release" and json.loads(x)[1] != "download"])

    def is_out(self, once):
        w = self.w
        self.assertEqual({V}, set(w.manifests().values()))
        for ch in ("dev", "beta"):
            self.assertEqual(read(f"{w.release}/updates/frostdev.io/{ch}/latest.json"), read(f"{w.web}/updates/{ch}/latest.json"))
        self.assertFalse(os.path.exists(f"{w.web}/updates/stable"), "a channel moved that the release does not name")
        # the download folder: all of the release but nexus/ and updates/, and the receipt
        d = f"{w.web}/downloads/{V}"
        run("sha256sum", "--quiet", "-c", "SHA256SUMS", cwd=d)
        self.assertFalse(os.path.exists(f"{d}/nexus") or os.path.exists(f"{d}/updates"))
        self.assertEqual(w.receipt, run("sha256sum", f"{d}/receipt.json")[:12])
        self.assertEqual([], [n for n in os.listdir(f"{w.web}/downloads") if n.startswith(".")])
        self.assertEqual([OLDER], os.listdir(f"{w.base}/archive"))
        # GitHub: one release, one tag on the commit that was built, every asset whole
        [r] = w.releases(f"v{V}")
        self.assertFalse(r["draft"])
        self.assertTrue(r["prerelease"])
        self.assertEqual(w.build, w.tag(f"v{V}"))
        self.assertIn(f"kiln-receipt-{V}.json", [a["name"] for a in r["assets"]])
        self.assertEqual({"uploaded"}, {a["state"] for a in r["assets"]})
        self.assertEqual([f"v{V}"], [t for t in json.loads(read(f"{w.base}/github/state.json"))["tags_made"] if t == f"v{V}"])
        # git: main has the release and two closing commits, the public site one commit with listed files only
        self.assertIn(f"Kiln roadmap: {V} released", run("git", "-C", f"{w.base}/remote/kiln.git", "log", "-1", "--format=%s", "main"))
        self.assertEqual(f"api: ship the API of {V}", run("git", "-C", f"{w.base}/remote/kiln.git", "log", "-1", "--format=%s", "main^").strip())
        self.assertNotIn("release form", run("git", "-C", f"{w.base}/remote/kiln.git", "show", "main:agent/skills/kiln-modding/references/api-index/INDEX.md"))
        self.assertEqual(w.top, w.remote("kiln", "main~2"))
        road = json.loads(run("git", "-C", f"{w.base}/remote/kiln.git", "show", "main:tools/release/roadmap/roadmap.json"))
        self.assertEqual(V, road["released"][0]["version"])
        api = run("git", "-C", f"{w.base}/remote/kiln.git", "show", "main:pipeline/checks/api.toml")
        self.assertIn(f"/v{V}/Kiln.Api.{V}.nupkg", api)
        self.assertIn(run("sha256sum", f"{w.release}/sdk/Kiln.Api.{V}.nupkg").split()[0], api)
        with tempfile.TemporaryDirectory(dir=w.base) as after:
            run("git", "clone", "-q", f"{w.base}/remote/kiln.git", after)
            self.assertIn(f"compared with Kiln.Api {V}, the last release", run("python3", "-I", f"{after}/pipeline/run/api-baseline.py", cwd=after))
        public = run("git", "-C", f"{w.base}/remote/public.git", "ls-tree", "-r", "--name-only", "main").split()
        self.assertIn(f"content/notes/{V}.md", public)
        self.assertIn("README.md", public)
        self.assertNotIn("plans/secret-plan.md", public)
        self.assertEqual("2", run("git", "-C", f"{w.base}/remote/public.git", "rev-list", "--count", "main"))
        self.assertEqual(w.remote("site"), os.readlink(f"{w.base}/live/current").split("/")[1])
        # feed, links, MCP, image
        latest = json.loads(read(f"{w.web}/status/feed.json"))["latest"]
        self.assertEqual({V}, {latest[c]["version"] for c in ("dev", "beta")})
        self.assertEqual("Fewer surprises", latest["dev"]["headline"])
        self.assertEqual(f"downloads/{V}/sdk/api", os.readlink(f"{w.web}/api"))
        self.assertEqual(f"kiln-mcp-data-{V}.zip", os.readlink(f"{w.web}/mcp/current.zip"))
        self.assertEqual(V, read(f"{w.web}/mcp/program").strip())
        self.assertEqual(1, len({w.image(t) for t in (V, "dev", "beta", "latest")}))
        self.assertNotEqual(w.old_image, w.image("dev"))
        # Nexus: one version of every file, one changelog, the page's text
        self.assertEqual({}, {k: n for k, n in self.versions().items() if n != 1})
        self.assertEqual([V], [c["version"] for c in w.nexus.changelogs])
        self.assertIn(f"Kiln {V} is out", w.nexus.description)
        self.assertIn(BANNER, w.nexus.description)
        self.assertIn(f"Mod API [b]{API}[/b] (use the 4.2 SDK)", w.nexus.description)
        self.assertIn("It said so in 4.1 too.", w.nexus.description)
        self.assertEqual([], w.nexus.errors)
        self.assertEqual(1, len(os.listdir(f"{w.base}/kept-symbols")))

    def versions(self):
        """How many versions of this release each Nexus file got."""
        had = {"launcher-linux": 5, "launcher-windows": 5, "sdk": 5}
        now = {f["name"]: f["versions"] for f in self.w.nexus.files}
        return {k: now.get(KINDS[k][1], 0) - had.get(k, 0) for k in KINDS}


class TheWords(unittest.TestCase):
    def test_a_receipt_is_searched_where_a_person_wrote(self):
        with tempfile.TemporaryDirectory(prefix="pipe-test-") as d:
            def found(**receipt):
                put(f"{d}/receipt.json", json.dumps({"release": {"headline": "Fine"}, **receipt}))
                return publish_git.words({"attribution": [], "banned": [r"\bgravel\b"], "unpublished": []}, [], [f"{d}/receipt.json"])
            self.assertEqual([], found(files=[{"path": "sdk/gravel.json"}], inputs={"image": [{"path": "gravel"}]}, steps=[{"step": "make-gravel"}], checked=[{"steps": ["gravel"]}],
                                       **{"pc-checks": [{"step": "gravel"}]}))
            said = [{"step": "x", "accepted": {"reason": "the gravel looks right", "by": "a person, with pipe accept"}}]   # that is in no other place of it
            for where in ({"release": {"headline": "Gravel for all"}}, {"notes_of_somebody": ["the Gravel"]}, {"steps": said}, {"checked": [{"steps": said}]}, {"pc-checks": said}):
                self.assertEqual(["receipt.json"], [w for w, _ in found(**where)])


class TheClosingCommit(unittest.TestCase):
    """What of the repository it changes: the roadmap, and where the commit has them the package that the API is compared with and the files that
    the labs hold a new Kiln against."""

    def closing(self, package_version, api=True, lacks=""):
        with tempfile.TemporaryDirectory(prefix="pipe-test-") as d:
            feature = {"title": "A", "text": "B.", "area": "core", "kind": "fix"}
            put(f"{d}/r/tools/release/roadmap/roadmap.json", json.dumps({"released": [{"version": OLD, "date": "2026-12-01", "title": "Old", "summary": "Old.", "patch": True, "features": [feature]}],
                "upcoming": [{"version": V, "status": "next", "title": "New", "summary": "New.", "patch": True, "features": [feature]}], "later": [], "milestones": []}, indent=2) + "\n")
            if api:
                for name in ("api", "last-release"):
                    put(f"{d}/r/pipeline/checks/{name}.toml", read(f"{KILN}/pipeline/checks/{name}.toml"))
            put(f"{d}/release/SHA256SUMS", "".join(f"{n:064x}  {path.format(V)}\n" for n, (path, _) in enumerate(last_release.FILES.values()) if not lacks or lacks not in path))
            put(f"{d}/release/sdk/Kiln.Api.{V}.nupkg", nexus_tests.zip_bytes({"Kiln.Api.nuspec": f"<id>Kiln.Api</id><version>{package_version}</version>".encode()}))
            for args in (("init", "-q"), ("add", "-A"), ("commit", "-qm", "x")):
                run("git", *args, cwd=f"{d}/r")
            top = run("git", "rev-parse", "HEAD", cwd=f"{d}/r")
            r = subprocess.run([sys.executable, "-I", f"{KILN}/tools/release/lib/publish_git.py", "closing", f"{d}/r", top, top, V, "2026-12-25", "2026-12-25T00:00:00Z", "A <a@example.invalid>",
                                f"{d}/out.json", f"{d}/release"], capture_output=True, text=True)
            new = json.loads(read(f"{d}/out.json"))["commit"] if r.returncode == 0 else None
            self.pins = run("git", "show", f"{new}:pipeline/checks/last-release.toml", cwd=f"{d}/r") if new and api else ""
            return r, run("git", "diff", "--name-only", top, new, cwd=f"{d}/r").split() if new else None

    def test_all_three_files(self):
        self.assertEqual(["pipeline/checks/api.toml", "pipeline/checks/last-release.toml", "tools/release/roadmap/roadmap.json"], self.closing(V)[1])
        self.assertIn(f"/downloads/{V}/runtime/kiln-runtime-{V}.zip", self.pins)

    API = "managed/services/Kiln.Things"
    FORM = "- This copy is the release form for mod API 0.2.79 (`x`): y.\n"

    def shipping(self, later=(), built=()):
        """main as it is after the release that was built with these files (and `built`), when main got `later` ({path: text}) in the meantime."""
        with tempfile.TemporaryDirectory(prefix="pipe-test-") as d:
            def commit(files):
                for path, text in files.items():
                    put(f"{d}/{path}", text)
                run("git", "add", "-A", cwd=d)
                run("git", "commit", "-q", "--allow-empty", "-m", "x", cwd=d)
                return run("git", "rev-parse", "HEAD", cwd=d).strip()
            run("git", "init", "-q", cwd=d)
            top = commit({f"{self.API}/PublicAPI.Shipped.txt": "#nullable enable\nKiln.B -> int\n[KILNX001]Kiln.D -> int\n",
                          f"{self.API}/PublicAPI.Unshipped.txt": "#nullable enable\n*REMOVED*[KILNX001]Kiln.D -> int\nKiln.C -> int\nKiln.A -> int\n",
                          "managed/Kiln.Api/Mods.cs": 'public const string ApiVersion = "0.2.79";\n', "managed/api-history.tsv": "kind\tproject\tentry\trelease\tmod_api\nmanaged\tKiln.Things\tKiln.B -> int\t<=0.2.0-dev.26\t<=0.2.1\n", publish_git.INDEX: f"# Index\n{self.FORM}- Kiln.A 0.2.79\n",
                          "native/core/abi/services/kiln_x.h": "typedef struct KilnXApi {\n  void (KILN_CALL* go)(void);\n} KilnXApi;\n", **dict(built)})
            base = commit(dict(later)) if later else top
            git = publish_git.Git(d, "A <a@example.invalid>", "2026-12-25T00:00:00Z")
            new = publish_git.ship_api(git, top, base, V)
            self.assertEqual(new, publish_git.ship_api(git, top, base, V))
            self.assertEqual(new, publish_git.ship_api(git, top, new, V))   # what is shipped is shipped once
            self.assertEqual([base, f"api: ship the API of {V}"], run("git", "log", "-1", "--format=%P%n%s", new, cwd=d).splitlines())
            return {p: run("git", "show", f"{new}:{p}", cwd=d) for p in run("git", "ls-tree", "-r", "--name-only", new, cwd=d).split()}.__getitem__

    def test_the_api_is_shipped_with_the_release(self):
        at = self.shipping()
        self.assertEqual("#nullable enable\nKiln.A -> int\nKiln.B -> int\nKiln.C -> int", at(f"{self.API}/PublicAPI.Shipped.txt"))
        self.assertEqual("#nullable enable", at(f"{self.API}/PublicAPI.Unshipped.txt"))
        self.assertEqual("# Index\n- Kiln.A 0.2.79", at(publish_git.INDEX))
        self.assertEqual([f"managed\tKiln.Things\tKiln.A -> int\t{V}\t0.2.79", f"managed\tKiln.Things\tKiln.C -> int\t{V}\t0.2.79",
                          f"native\tservices/kiln_x.h\tservices/kiln_x.h:KilnXApi:go\t{V}\t0.2.79"], [x for x in at("managed/api-history.tsv").splitlines() if V in x])

    def test_a_new_native_row_of_a_release_without_a_new_number(self):
        """api_index.py marks it "upcoming" as long as the ledger lacks it; shipped, it has the number. What main got since is still upcoming."""
        page = publish_git.INDEX.replace("INDEX.md", "native-3.md")
        legend, old, new, later = ("The mod API that added it (`upcoming`: in no stable release yet).", "- kiln_x.h `KilnXApi.old` @8 `0.2.60` — Old.",
                                   "- kiln_x.h `KilnXApi.go` @16{} — Not `upcoming` — any more.", "- kiln_x.h `KilnXApi.later` @24 `upcoming`")
        built = "\n".join((legend, old, new.format(" `upcoming`"))) + "\n"
        at = self.shipping({page: built + later + "\n"}, built={page: built, publish_git.INDEX: "# Index (mod API 0.2.79)\n"})
        self.assertEqual("\n".join((legend, old, new.format(" `0.2.79`"), later)), at(page))
        self.assertEqual("# Index (mod API 0.2.79)", at(publish_git.INDEX))

    def test_what_main_got_after_the_build_is_in_no_release(self):
        at = self.shipping({f"{self.API}/PublicAPI.Unshipped.txt": "#nullable enable\n*REMOVED*[KILNX001]Kiln.D -> int\nKiln.C -> int\nKiln.A -> int\nKiln.Later -> int\n",
                            "managed/Kiln.Api/Mods.cs": 'public const string ApiVersion = "0.2.80";\n', "managed/services/Kiln.New/PublicAPI.Shipped.txt": "#nullable enable\n",
                            "managed/services/Kiln.New/PublicAPI.Unshipped.txt": "#nullable enable\nKiln.N -> int\n",
                            "native/core/abi/services/kiln_x.h": "typedef struct KilnXApi {\n  void (KILN_CALL* go)(void);\n  void (KILN_CALL* later)(void);\n} KilnXApi;\n"})
        self.assertEqual("#nullable enable\nKiln.A -> int\nKiln.B -> int\nKiln.C -> int", at(f"{self.API}/PublicAPI.Shipped.txt"))
        self.assertEqual("#nullable enable\nKiln.Later -> int", at(f"{self.API}/PublicAPI.Unshipped.txt"))
        self.assertEqual("#nullable enable\nKiln.N -> int", at("managed/services/Kiln.New/PublicAPI.Unshipped.txt"))
        ledger = at("managed/api-history.tsv")
        self.assertFalse([x for x in ("Later", "Kiln.N ", "later", "0.2.80") if x in ledger], ledger)
        self.assertEqual(3, ledger.count(V))

    def test_a_release_that_lacks_a_file_of_the_labs(self):
        r, _ = self.closing(V, lacks="-setup.exe")
        self.assertNotEqual(0, r.returncode)
        self.assertIn(f"the SHA256SUMS of {V} do not name windows/kiln-launcher_{V}_x64-setup.exe", r.stdout + r.stderr)

    def test_a_commit_from_before_the_pipeline(self):
        self.assertEqual(["tools/release/roadmap/roadmap.json"], self.closing(V, api=False)[1])

    def test_a_package_of_another_release(self):
        r, _ = self.closing(OLD)
        self.assertNotEqual(0, r.returncode)
        self.assertIn(f"compared with Kiln.Api {OLD}, but the last release is {V}", r.stdout + r.stderr)


if __name__ == "__main__":
    unittest.main()
