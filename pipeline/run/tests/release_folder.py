# SPDX-License-Identifier: MIT
"""What the release's own small checks and folder-view.py say about a good folder and about each fault."""
import hashlib
import json
import os
import subprocess
import sys
import tempfile
import unittest

RUN = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
KILN = os.path.dirname(os.path.dirname(RUN))
V = "1.2.3-dev.4"


class Folder(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.dir = self.tmp.name
        self.env = {**os.environ, "PIPE_IN": f"{self.dir}/in", "PIPE_DEP": f"{self.dir}/dep", "TMPDIR": self.dir, "KILN_BUILD_HOME": "/home/somebody"}

    def put(self, path, text):
        os.makedirs(os.path.dirname(f"{self.dir}/{path}"), exist_ok=True)
        with open(f"{self.dir}/{path}", "w", encoding="utf-8") as f:
            f.write(text)

    def run_it(self, *command, red=False, cwd=KILN, **env):
        r = subprocess.run(command, cwd=cwd, env={**self.env, **env}, capture_output=True, text=True)
        self.assertEqual(red, r.returncode != 0, r.stdout + r.stderr)
        return r.stdout + r.stderr


class Texts(Folder):
    def test_the_folder_as_it_will_be(self):
        self.put("dep/a/release/linux/x.deb", "x" * 2048)
        self.put("dep/b/release/nexus/linux/x.deb", "y")
        self.put("dep/b/release/sdk/api/index.html", "z")
        self.put("dep/b/release/sdk/kiln", "k" * (3 << 20))
        self.run_it(f"{RUN}/folder-view.py", f"{self.dir}/all", f"{self.dir}/dep/a/release", f"{self.dir}/dep/b/release")
        self.put("t.txt", "Kiln @VERSION@\n@FILES@\n")
        self.run_it(f"{RUN}/folder-view.py", "--fill", f"{self.dir}/t.txt", f"{self.dir}/out.txt", f"{self.dir}/all", R_VERSION=V)
        with open(f"{self.dir}/out.txt", encoding="utf-8") as f:
            self.assertEqual([f"Kiln {V}", "linux/x.deb 2.0 KB", "sdk/kiln 3.0 MB", "README.txt", "SHA256SUMS"], [" ".join(x.split()) for x in f])

    def test_two_steps_with_one_file(self):
        for d in "ab":
            self.put(f"dep/{d}/release/linux/x.deb", d)
        self.assertIn("linux/x.deb comes from two steps", self.run_it(f"{RUN}/folder-view.py", f"{self.dir}/all", f"{self.dir}/dep/a/release", f"{self.dir}/dep/b/release", red=True))

    def test_a_key_that_nobody_gave(self):
        self.put("t.txt", "@VERSION@ @NEW_KEY@\n")
        self.assertIn("nothing was given for @NEW_KEY@", self.run_it(f"{RUN}/folder-view.py", "--fill", f"{self.dir}/t.txt", f"{self.dir}/o", R_VERSION=V, red=True))
        self.assertFalse(os.path.exists(f"{self.dir}/o"))


class TestBuild(Folder):
    NAME = f"{V}-beta.2"

    def look(self, red=False, **env):
        return self.run_it(sys.executable, f"{RUN}/check-beta-folder.py", red=red, **{"KILN_RELEASE_NAME": self.NAME, **env})

    def manifest(self, path, version=f"{V}+beta.2", channel="beta", beta=2):
        self.put(f"in/release/updates/{path}/latest.json", json.dumps({"version": version, "kiln": {"channel": channel, "beta": beta}}))

    def test_each_fault(self):
        self.manifest("frostdev.io/beta")
        self.assertIn("there is no updates/github/latest.json", self.look(red=True))
        self.manifest("github")
        self.assertIn(f"beta manifests: {V}+beta.2", self.look())
        self.manifest("frostdev.io/dev")
        self.assertIn("must not write updates/frostdev.io/dev/latest.json", self.look(red=True))
        os.unlink(f"{self.dir}/in/release/updates/frostdev.io/dev/latest.json")
        for wrong in ({"version": V}, {"channel": "dev"}, {"beta": 3}):
            self.manifest("github", **wrong)
            self.assertIn("updates/github/latest.json names", self.look(red=True))
        self.manifest("github")
        self.put("in/release/nexus/README.txt", "x")
        self.assertIn("has a nexus/ folder", self.look(red=True))
        self.assertIn("is no test build", self.look(red=True, KILN_RELEASE_NAME=V))


class Names(Folder):
    def look(self, *files, red=False, name=V):
        files = [f"runtime/kiln-runtime-{V}.zip", f"linux/kiln-launcher_{name}_amd64.AppImage", "sdk/kiln-vscode-0.1.0.vsix", "samples/kiln-bells-1.0.0.zip", *files]
        self.put("in/release/SHA256SUMS", "".join(f"{hashlib.sha256(f.encode()).hexdigest()}  {f}\n" for f in files))
        return self.run_it("pipeline/run/check-folder-names.sh", red=red)

    def test_good_ones(self):
        self.look(f"sdk/Kiln.Api.{V}.nupkg", f"linux/kiln-launcher-{V}.x86_64.rpm", f"source/kiln-{V}-src.tar.gz", "source/shroudforge-kiln-aa76c05ec187-src.tar.gz")
        self.look(f"linux/kiln-launcher_{V}-beta.2_amd64.deb", name=f"{V}-beta.2")

    def test_another_version(self):
        for file, version in (("sdk/Kiln.Api.1.2.3-dev.3.nupkg", "1.2.3-dev.3"), (f"windows/kiln-launcher_{V}.1_x64-setup.exe", f"{V}.1"), ("linux/kiln-launcher-1.2.3.x86_64.rpm", "1.2.3"),
                              (f"linux/kiln-launcher_{V}-beta.2_amd64.deb", f"{V}-beta.2")):
            self.assertIn(f"{file} carries the version {version}, and this is {V}", self.look(file, red=True))


class Pages(Folder):
    def test_the_pages(self):
        self.put("dep/launcher-web/dist/assets/a.js", "let a = 1")
        self.assertIn("no dist/index.html", self.run_it(f"{RUN}/gate-launcher-pages.sh", red=True))
        self.put("dep/launcher-web/dist/index.html", "<p>")
        self.assertIn("scan: clean", self.run_it(f"{RUN}/gate-launcher-pages.sh"))
        self.put("dep/launcher-web/dist/assets/a.js", "//# /home/somebody/kiln/launcher/src/x.ts")
        self.assertIn("a.js", self.run_it(f"{RUN}/gate-launcher-pages.sh", red=True))


if __name__ == "__main__":
    unittest.main()
