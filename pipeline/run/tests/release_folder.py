# SPDX-License-Identifier: MIT
"""What the release's own small checks and folder-view.py say about a good folder and about each fault."""
import hashlib
import json
import os
import shutil
from pathlib import Path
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

    def test_a_finished_folder_gives_the_feed_and_the_sdk_their_names(self):
        for plain, suffix, sdk in (("1.0.0", "-beta.2", "1.0.0-beta.2"), (V, "-beta.2", V), ("1.0.0", "", "1.0.0")):
            shutil.rmtree(f"{self.dir}/in", ignore_errors=True)
            self.put(f"in/release/runtime/kiln-runtime-{plain}.zip", "")
            self.put(f"in/release/linux/kiln-launcher_{plain}{suffix}_amd64.deb", "")
            said = self.run_it("bash", "-eu", "-c", '. pipeline/run/runtime-version.sh; sdk_release; echo "$name $sdk_version"')
            self.assertEqual(f"{plain}{suffix} {sdk}", said.strip())

    def test_a_stable_beta_also_checks_the_packages_and_the_stamp(self):
        for where in ("frostdev.io/beta", "github"):
            self.manifest(where, version="1.0.0+beta.2")
        why = self.look(red=True, KILN_RELEASE_NAME="1.0.0-beta.2")
        self.assertIn("no kiln.api package", why)
        self.assertIn("no runtime bundle", why)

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


class Launcher(Folder):
    def test_a_finished_folder_needs_no_pin_and_both_readers_must_accept_it(self):
        fixture = Path(KILN) / "crates/kiln-runtime-fetch/tests/fixtures/runtime-pack"
        root = Path(self.dir)
        version = "0.2.0-dev.99.1"
        pack = f"kiln-runtime-{version}.tar.zst"
        data = root / "in/release/runtime"
        data.mkdir(parents=True)
        for name in (f"kiln-runtime-{version}.zip", pack):
            shutil.copyfile(fixture / name, data / name)
        self.put(f"in/release/linux/kiln-launcher_{version}_amd64.deb", "")
        tool = "dep/runtime-pack-tool/runtime-pack"
        self.put(tool, '#!/bin/bash\n[[ $1 == check && $2 == --pin && $4 == --zip && $6 == --pack ]] && cmp "$3" "$EXPECTED"\n')
        (root / tool).chmod(0o755)
        params = dict(PIPE_OUT=self.dir, EXPECTED=str(fixture / "kiln-runtime-pin.json"))
        self.run_it(f"{RUN}/check-runtime-pack.sh", **params)
        self.put(tool, "#!/bin/bash\necho refused-by-rust\nexit 1\n")
        self.assertIn("refused-by-rust", self.run_it(f"{RUN}/check-runtime-pack.sh", red=True, **params))
        (data / pack).write_bytes((data / pack).read_bytes()[:-5])
        self.assertNotIn("refused-by-rust", self.run_it(f"{RUN}/check-runtime-pack.sh", red=True, **params))

    def test_selftest_distinguishes_a_download_from_a_carried_runtime(self):
        for kind, marker in (("direct", "fetch"), ("nexus", "carried")):
            r = dict(checks=[{"ok": True, "name": "one", "detail": "ok"}], ok=True, kiln=V, releaseBuild=True, distribution=kind,
                     nexusOAuth=dict(enabled=False, configured=False, clientId=None, redirectUri=None),
                     buildMarker=f"KILN-LAUNCHER-DISTRIBUTION:{kind}:self-update={int(kind == 'direct')}")
            for says in (None, "fetch", "carried"):
                self.put("selftest.json", json.dumps(r if says is None else {**r, "runtimeMarker": f"KILN-LAUNCHER-RUNTIME:{says}"}))
                self.run_it(sys.executable, f"{RUN}/selftest-report.py", f"{self.dir}/selftest.json", kind, V,
                            red=marker != says, KILN_NEXUS_ENABLED="0")


class Pages(Folder):
    def test_the_pages(self):
        for kind in ("direct", "nexus"):
            self.assertIn(f"no {kind}/index.html", self.run_it(f"{RUN}/gate-launcher-pages.sh", red=True))
            self.put(f"dep/launcher-web/{kind}/index.html", "<p>")
        self.assertIn("scan: clean", self.run_it(f"{RUN}/gate-launcher-pages.sh"))
        for kind in ("direct", "nexus"):
            self.put(f"dep/launcher-web/{kind}/assets/a.js", "//# /home/somebody/kiln/launcher/src/x.ts")
            self.assertIn("a.js", self.run_it(f"{RUN}/gate-launcher-pages.sh", red=True))
            self.put(f"dep/launcher-web/{kind}/assets/a.js", "let a = 1")


if __name__ == "__main__":
    unittest.main()
