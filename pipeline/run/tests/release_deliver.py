# SPDX-License-Identifier: MIT
"""deliver.py, site-pages.py, game-catalog.py and gate-api-record.py: what a build leaves on the machine that publishes it, and what it takes from
there or asks there."""
import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest

RUN = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
KILN = os.path.dirname(os.path.dirname(RUN))
V = "1.2.0-dev.4.2"
sys.path.insert(0, f"{KILN}/tools/pipe")
import release  # noqa: E402


class Step(unittest.TestCase):
    def setUp(self):
        t = tempfile.TemporaryDirectory(prefix="deliver-test-", ignore_cleanup_errors=True)
        self.addCleanup(t.cleanup)
        self.t = os.path.realpath(t.name)
        self.private(state=f"{self.t}/state")

    def private(self, **values):
        text, tables = "schema = 1\n", {}
        for k, v in values.items():
            table, _, name = k.rpartition("__")
            tables.setdefault(table, []).append(f"{name} = {json.dumps(v)}\n")
        for table in sorted(tables):
            text += (f"[{table}]\n" if table else "") + "".join(tables[table])
        self.write("private.toml", text)
        os.chmod(f"{self.t}/private.toml", 0o600)

    def write(self, path, text, mode=0o644):
        os.makedirs(os.path.dirname(f"{self.t}/{path}"), exist_ok=True)
        if os.path.exists(f"{self.t}/{path}"):
            os.remove(f"{self.t}/{path}")
        with open(f"{self.t}/{path}", "w", encoding="utf-8") as f:
            f.write(text)
        os.chmod(f"{self.t}/{path}", mode)

    def read(self, path):
        with open(f"{self.t}/{path}", encoding="utf-8") as f:
            return f.read()

    def step(self, script, *args, says="", code=0, **more):
        env = {"PATH": os.environ["PATH"], "LANG": "C.UTF-8", "HOME": self.t, "PIPE_DEP": f"{self.t}/dep", "PIPE_OUT": f"{self.t}/out", "PIPE_REPORT": f"{self.t}/report.json",
               "KILN_RELEASE_NAME": V, "KILN_RELEASE_PRIVATE": f"{self.t}/private.toml", "GIT_CONFIG_GLOBAL": "/dev/null", **more}
        r = subprocess.run([f"{RUN}/{script}", *args], cwd=KILN, env=env, capture_output=True, text=True)
        said = r.stdout + r.stderr
        self.assertEqual(code, r.returncode, said)
        self.assertIn(says, said)
        return said


class Deliver(Step):
    def setUp(self):
        super().setUp()
        self.private(state=f"{self.t}/state", build__to=f"{self.t}/built")
        self.dep("programs", "release/runtime/kilnctl", "the program", 0o555)
        self.dep("release-stage", "symbols/core/kiln-core.pdb", "symbols")
        self.dep("release-stage", "rest/core/kiln/x.txt", "no part of the folder")
        self.dep("server-image", "image.tar", "an image")
        self.dep("sign-programs", "release/runtime/kilnctl.exe", "a signed program")
        self.dep("sign-programs", "signed.jsonl", json.dumps({"t": "1", "path": "/w/kilnctl.exe", "in": "a", "out": "b"}) + "\n")
        self.dep("sign-updater", "updater.pub", "a key\n")
        self.dep("sign-updater", "signed.jsonl", json.dumps({"t": "1", "path": "/o/linux/x", "updater": "c"}) + "\n")
        self.sums()

    def dep(self, step, path, text, mode=0o444):
        self.write(f"dep/{step}/{path}", text, mode)

    def sums(self):
        """SHA256SUMS over what the steps made, as folder-texts writes it."""
        os.makedirs(f"{self.t}/view", exist_ok=True)
        subprocess.run([sys.executable, "-I", f"{RUN}/folder-view.py", f"{self.t}/view/a", *(f"{self.t}/dep/{x}/release" for x in ("programs", "sign-programs"))], check=True)
        subprocess.run([sys.executable, "-I", f"{KILN}/tools/release/lib/release.py", "sums", f"{self.t}/view/a"], check=True, capture_output=True)
        with open(f"{self.t}/view/a/SHA256SUMS", encoding="utf-8") as f:
            self.dep("folder-texts", "release/SHA256SUMS", f.read())
        subprocess.run(["rm", "-r", f"{self.t}/view/a"], check=True)

    def test_the_whole_folder(self):
        self.step("deliver.py", says="7 files")
        self.step("deliver.py", "--verify", says="7 files")
        at = f"{self.t}/built/{V}"
        self.assertEqual({"image/image.tar", "relay/signed.jsonl", "relay/updater.pub", "release/SHA256SUMS", "release/runtime/kilnctl", "release/runtime/kilnctl.exe",
                          "symbols/core/kiln-core.pdb"}, {os.path.relpath(os.path.join(d, n), at) for d, _, names in os.walk(at) for n in names})
        self.assertEqual((0o755, 0o644), tuple(os.stat(f"{at}/release/runtime/{n}").st_mode & 0o777 for n in ("kilnctl", "kilnctl.exe")))
        self.assertEqual(1, os.stat(f"{at}/release/runtime/kilnctl").st_nlink)
        self.assertEqual(["/w/kilnctl.exe", "/o/linux/x"], [json.loads(x)["path"] for x in self.read(f"built/{V}/relay/signed.jsonl").splitlines()])
        self.assertEqual([V], os.listdir(f"{self.t}/built"))
        # once more, with signatures of a repeated step: the same folder
        was = os.stat(at).st_ino
        self.dep("sign-programs", "signed.jsonl", json.dumps({"t": "2", "path": "/w/kilnctl.exe", "in": "a", "out": "b"}) + "\n")
        self.step("deliver.py", says="has this build already")
        self.assertEqual(was, os.stat(at).st_ino)

    def test_what_came_and_went_since_the_last_release(self):
        self.step("deliver.py", says="no other release lies in")
        for path in ("0.1.0/release/runtime/kilnctl", "0.1.0/release/linux/kiln_0.1.0.deb", "0.1.0/release/old.txt", "0.1.0.before/release/x", "notes/release/x"):
            self.write(f"built/{path}", "x")
        shutil.rmtree(f"{self.t}/built/{V}")
        self.dep("programs", f"release/linux/kiln_{V}.deb", "a package")
        said = self.step("deliver.py", says="against 0.1.0: 1 files gone\n  old.txt\n")
        self.assertIn("against 0.1.0: 2 files new\n  SHA256SUMS\n  runtime/kilnctl.exe\n", said)

    def test_what_is_there_is_read_back(self):
        self.step("deliver.py")
        for path, text, says in ((f"built/{V}/release/runtime/kilnctl", "another", "kilnctl is another file"), (f"built/{V}/release/more", "x", "release/more is not of this build")):
            with self.subTest(says):
                self.write(path, text, 0o755)
                self.step("deliver.py", "--verify", says=says, code=1)
                self.step("deliver.py", says="another build of")   # and the same command mends it
                self.step("deliver.py", "--verify")
        os.chmod(f"{self.t}/built/{V}/release/runtime/kilnctl", 0o644)
        self.step("deliver.py", "--verify", says="kilnctl is another file", code=1)
        os.remove(f"{self.t}/built/{V}/symbols/core/kiln-core.pdb")
        self.step("deliver.py", "--verify", says="is", code=1)
        self.dep("folder-texts", "release/SHA256SUMS", self.read("dep/folder-texts/release/SHA256SUMS").split("\n", 1)[1])
        self.step("deliver.py")
        self.step("deliver.py", "--verify", says="SHA256SUMS does not name what is there", code=1)

    def test_another_build_of_the_same_version(self):
        self.step("deliver.py")
        self.write(f"built/.{V}.new/release/half", "of a try that was killed")
        self.dep("programs", "release/runtime/kilnctl", "a mended program", 0o555)
        self.sums()
        self.step("deliver.py", says=f"it is {self.t}/built/{V}.before now")
        self.step("deliver.py", "--verify")
        self.assertEqual(("a mended program", "the program"), tuple(self.read(f"built/{x}/release/runtime/kilnctl") for x in (V, f"{V}.before")))
        self.assertEqual([V, f"{V}.before"], sorted(os.listdir(f"{self.t}/built")))
        release.State(f"{self.t}/state", V).note("public", receipt="0" * 64)
        self.step("deliver.py", says="has this build already")
        self.dep("programs", "release/runtime/kilnctl", "a third one", 0o555)
        self.step("deliver.py", says="has been public", code=1)
        self.assertEqual("a mended program", self.read(f"built/{V}/release/runtime/kilnctl"))

    def test_somebody_works_on_that_version(self):
        """`pipe go` reads the folder: it must not be another one half way."""
        self.step("deliver.py")
        self.dep("programs", "release/runtime/kilnctl", "a mended program", 0o555)
        self.sums()
        with release.working(release.State(f"{self.t}/state", V), "pipe go"):
            self.step("deliver.py", says=f"another command works on {V} here right now", code=1, KILN_DELIVER_WAIT_S="0.3")
        self.assertEqual("INFRA", json.loads(self.read("report.json"))["verdict"])
        self.assertEqual(("the program", [V]), (self.read(f"built/{V}/release/runtime/kilnctl"), os.listdir(f"{self.t}/built")))
        self.step("deliver.py", says="another build of")

    def test_a_disk_with_no_room(self):
        """Of the stand-in's own making: the real disk is never filled."""
        for what, says in (("statvfs", "GB free, and this release needs 1.1: make room there"), ("copyfile", "it could not be written to")):
            with self.subTest(what):
                self.write("planted/sitecustomize.py", "import errno, os, shutil, types\n" + (
                    "os.statvfs = lambda at: types.SimpleNamespace(f_bavail=1000, f_frsize=1000000)\n" if what == "statvfs" else
                    "real, n = shutil.copyfile, []\ndef copyfile(a, b):\n    n.append(b)\n    if len(n) > 3:\n        raise OSError(errno.ENOSPC, 'No space left on device')\n"
                    "    return real(a, b)\nshutil.copyfile = copyfile\n"))
                self.step("deliver.py", says=says, code=1, PYTHONPATH=f"{self.t}/planted")
                self.assertEqual("INFRA", json.loads(self.read("report.json"))["verdict"])
                self.assertEqual([], os.listdir(f"{self.t}/built") if os.path.isdir(f"{self.t}/built") else [])

    def test_what_the_steps_before_must_leave(self):
        self.dep("sign-programs", "release/runtime/kilnctl", "a second one")
        self.step("deliver.py", says="release/runtime/kilnctl is made by two steps: programs and sign-programs", code=1)
        os.remove(f"{self.t}/dep/sign-programs/release/runtime/kilnctl")
        for path, says in (("folder-texts/release/SHA256SUMS", "release/SHA256SUMS"), ("server-image/image.tar", "image/image.tar"), ("sign-updater/updater.pub", "relay/updater.pub"),
                           ("release-stage/symbols/core/kiln-core.pdb", "symbols/")):
            with self.subTest(path):
                os.rename(f"{self.t}/dep/{path}", f"{self.t}/aside")
                self.step("deliver.py", says=f"left no {says}", code=1)
                os.rename(f"{self.t}/aside", f"{self.t}/dep/{path}")
        self.assertFalse(os.path.exists(f"{self.t}/built"))
        self.private(state=f"{self.t}/state")
        self.step("deliver.py", says="build.to", code=1)
        self.assertEqual("BROKEN", json.loads(self.read("report.json"))["verdict"])


class Pages(Step):
    def setUp(self):
        super().setUp()
        self.site({"src/content/kiln-wiki/a/first.md": "# First\n", "public/kiln/known-issues.json": "[]\n", "src/secret.ts": "nothing for a build\n"})
        self.git("clone", "-q", f"{self.t}/upstream", f"{self.t}/clone", at=self.t)
        self.private(state=f"{self.t}/state", site__repo=f"{self.t}/clone", site__remote="origin", site__main="main")

    def git(self, *args, at=""):
        subprocess.run(["git", "-C", at or f"{self.t}/upstream", "-c", "user.name=t", "-c", "user.email=t@example.invalid", *args], check=True, capture_output=True,
                       env={**os.environ, "GIT_CONFIG_GLOBAL": "/dev/null"})

    def site(self, files):
        if not os.path.exists(f"{self.t}/upstream"):
            os.makedirs(f"{self.t}/upstream")
            self.git("init", "-q", "-b", "main")
        for path, text in files.items():
            self.write(f"upstream/{path}", text)
        self.git("add", "-A")
        self.git("commit", "-q", "-m", "pages")

    def test_the_newest_pages_and_nothing_else(self):
        self.site({"src/content/kiln-wiki/b.md": "# Second\n"})   # the clone has not heard of it yet
        self.step("site-pages.py", says="3 files")
        self.step("site-pages.py", "--verify", says="3 files")
        self.assertEqual("# Second\n", self.read("out/site/src/content/kiln-wiki/b.md"))
        self.assertFalse(os.path.exists(f"{self.t}/out/site/src/secret.ts"))
        self.write("out/site/src/content/kiln-wiki/b.md", "# Another\n")
        self.step("site-pages.py", "--verify", says="b.md is no file of the site", code=1)

    def test_a_site_that_is_a_folder_of_its_repository(self):
        self.git("rm", "-q", "-r", "src/content")
        self.site({"web/src/content/kiln-wiki/c.md": "# Third\n", "web/public/kiln/known-issues.json": "[]\n", "web/src/secret.ts": "nothing for a build\n"})
        self.private(state=f"{self.t}/state", site__repo=f"{self.t}/clone", site__remote="origin", site__main="main", site__folder="web")
        self.step("site-pages.py", says="2 files")
        self.step("site-pages.py", "--verify", says="2 files")
        self.assertEqual("# Third\n", self.read("out/site/src/content/kiln-wiki/c.md"))
        self.assertEqual(["public", "src"], sorted(os.listdir(f"{self.t}/out/site")))
        self.assertFalse(os.path.exists(f"{self.t}/out/site/src/secret.ts"))

    def test_a_site_without_them(self):
        self.git("rm", "-q", "-r", "src/content")
        self.site({"x": "y"})
        said = self.step("site-pages.py", code=1)
        self.assertRegex(said, "git archive in site.repo: .*kiln-wiki")
        self.assertFalse(os.path.exists(f"{self.t}/out/site/src"))
        shutil.rmtree(f"{self.t}/out")
        self.site({"src/content/kiln-wiki/a.md": "# A\n", "public/kiln/known-issues.json": "[\n"})
        self.assertIn("JSONDecodeError", self.step("site-pages.py", code=1))
        shutil.rmtree(f"{self.t}/out")
        os.rename(f"{self.t}/upstream", f"{self.t}/away")
        self.step("site-pages.py", says="git fetch in site.repo", code=1)
        self.assertEqual("INFRA", json.loads(self.read("report.json"))["verdict"])


class Catalog(Step):
    GOOD = '{"kind": "kiln.catalog", "counts": {"items": 7}, "generated": "today", "generator": "kiln"}'

    def test_the_catalog_of_the_game(self):
        self.private(state=f"{self.t}/state", build__catalog=f"{self.t}/catalog")
        self.write("catalog/client.json", self.GOOD)
        self.write("catalog/other.json", "not for a build")
        self.step("game-catalog.py", says="build.catalog has no server.json", code=1)
        self.assertEqual("INFRA", json.loads(self.read("report.json"))["verdict"])
        self.write("catalog/server.json", self.GOOD)
        self.step("game-catalog.py", says="server.json: 7 items, written by kiln at today")
        self.step("game-catalog.py", "--verify", says="client.json: 7 items")
        self.assertEqual(["client.json", "server.json"], sorted(os.listdir(f"{self.t}/out/catalog")))
        self.write("out/catalog/server.json", self.GOOD + " ")
        self.step("game-catalog.py", "--verify", says="server.json is not the one in build.catalog", code=1)
        for text in ("[]", "{", '{"kind": "kiln.catalog", "counts": {"items": 0}}', '{"kind": "x", "counts": {"items": 7}}'):
            with self.subTest(text):
                self.write("catalog/client.json", text)
                self.step("game-catalog.py", says="client.json in build.catalog is no catalog of the game", code=1)
        self.private(state=f"{self.t}/state")
        self.step("game-catalog.py", says="has no build.catalog", code=1)


class ApiRecord(Step):
    """A clone that has not heard of the last release's tag yet, and the commit that is built."""
    API = "managed/Kiln.Api"

    def setUp(self):
        super().setUp()
        os.makedirs(f"{self.t}/upstream")
        self.git("init", "-q", "-b", "main")
        self.commit({"PublicAPI.Shipped.txt": "#nullable enable\nKiln.A -> int\n", "PublicAPI.Unshipped.txt": "#nullable enable\nKiln.B -> int\n", "Mods.cs": 'public const string ApiVersion = "0.2.1";\n'})
        self.git("clone", "-q", f"{self.t}/upstream", f"{self.t}/clone", at=self.t)
        self.git("tag", "v0.2.0-dev.1")
        self.private(state=f"{self.t}/state", kiln__repo=f"{self.t}/clone", kiln__remote="origin")

    def git(self, *args, at=""):
        return subprocess.run(["git", "-C", at or f"{self.t}/upstream", "-c", "user.name=t", "-c", "user.email=t@example.invalid", *args], check=True, capture_output=True, text=True,
                              env={**os.environ, "GIT_CONFIG_GLOBAL": "/dev/null"}).stdout.strip()

    def commit(self, files, fetched=True):
        for name, text in files.items():
            self.write(f"upstream/{self.API}/{name}", text)
        self.git("add", "-A")
        self.git("commit", "-q", "-m", "x")
        if fetched and os.path.exists(f"{self.t}/clone"):
            self.git("fetch", "-q", "--no-tags", "origin", at=f"{self.t}/clone")
        self.top = self.git("rev-parse", "HEAD")

    def ask(self, says, code=0, name="0.2.0-dev.3"):
        for more in ((), ("--verify",)):
            self.step("gate-api-record.py", *more, says=says, code=code, PIPE_COMMIT=self.top, KILN_RELEASE_NAME=name)

    def test_stable_uses_the_pinned_package_and_the_named_remote(self):
        self.git("remote", "rename", "origin", "published", at=f"{self.t}/clone")
        self.private(state=f"{self.t}/state", kiln__repo=f"{self.t}/clone", kiln__remote="published")
        self.write("upstream/VERSION", "0.2.0\n")
        self.write("upstream/schema/registry/ids.lock.json", "{}")
        self.commit({"Other.cs": "x"}, fetched=False)
        self.git("tag", "v0.2.0-dev.2")
        self.commit({"Mods.cs": 'public const string ApiVersion = "1.0.0";\n'}, fetched=False)
        self.git("fetch", "-q", "--no-tags", "published", at=f"{self.t}/clone")
        self.ask("one pinned Kiln.Api package", code=1, name="1.0.0")
        self.write("dep/api-baseline/Kiln.Api.0.2.0-dev.2.nupkg", "not a package")
        self.ask("the previous full release before 1.0.0: v0.2.0-dev.2", code=1, name="1.0.0")
        self.git("tag", "v1.0.1")
        self.ask("refusing a rollback", code=1, name="1.0.0")

    def test_the_api_only_grows(self):
        new = {"PublicAPI.Unshipped.txt": "#nullable enable\nKiln.B -> int\nKiln.C -> int\n"}
        self.commit(new)
        self.ask("new API needs a higher number", code=1)
        self.commit({"Mods.cs": 'public const string ApiVersion = "0.2.2";\n'})
        self.ask("API version 0.2.1 at v0.2.0-dev.1 -> 0.2.2: fine")
        self.git("tag", "v0.2.0-dev.2")          # published, and built once more: held against the release before, not against itself
        self.ask("since v0.2.0-dev.1")
        self.commit({"PublicAPI.Unshipped.txt": "#nullable enable\nKiln.C -> int\n"})   # B was shipped by dev.1 as an Unshipped line
        self.ask("API that v0.2.0-dev.2 shipped is gone", code=1)

    def test_a_test_build_is_held_against_the_last_release_too(self):
        self.git("tag", "v0.2.0-beta.7")
        self.ask("since v0.2.0-dev.1", name="0.2.0-beta.8")
        self.commit({"Other.cs": "x"})
        self.git("tag", "v0.2.0-beta.8")
        self.ask("since v0.2.0-dev.1")

    def test_what_the_clone_lacks(self):
        self.ask("no release has a tag before this commit", code=1)   # its only commit is the tagged one
        self.commit({"Other.cs": "x"}, fetched=False)
        self.git("checkout", "-q", "--detach")
        self.commit({"Other.cs": "y"}, fetched=False)   # on no branch, so no fetch brings it
        self.ask(f"kiln.repo has no {self.top[:12]}", code=1)
        self.assertEqual("INFRA", json.loads(self.read("report.json"))["verdict"])
        os.rename(f"{self.t}/upstream", f"{self.t}/away")
        self.ask("cannot be fetched into kiln.repo", code=1)
        self.assertEqual("INFRA", json.loads(self.read("report.json"))["verdict"])


if __name__ == "__main__":
    unittest.main()
