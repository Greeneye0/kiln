#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""tools/deploy-server.sh with KILN_BUILD_FROM=pipe: the runtime comes from `pipe get runtime`, and nothing is compiled there. Without it
the script builds as always. Each case runs a copy of the script beside stand-ins for the build and for pipe, and ends at the
ShroudForge completeness check, so no server folder is written:
    python3 -I tools/release/test_deploy_from_pipe.py
"""
import os
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
NOTE = '#!/bin/sh\necho "{name} $PWD $*" >> "$STUB_LOG"\n{more}\n'


class DeployFromPipe(unittest.TestCase):
    def deploy(self, *args, build_from="", pipe_ends=0, out="", note=""):
        tmp = tempfile.TemporaryDirectory(prefix="kiln-deploy-pipe-")
        self.addCleanup(tmp.cleanup)
        root = Path(tmp.name).resolve()
        self.repo, self.out = root / "repo", root / "build"
        for name, more in {"tools/package/fetch-dotnet.sh": "", "native/build.sh": "", "mods/samples/build.sh": "", "tools/typegen/build-game.sh": "",
                           "tools/pipe/pipe": f'[ {pipe_ends} = 0 ] || {{ echo "pipe: native is red" >&2; exit {pipe_ends}; }}\n'
                                              'mkdir -p "$4/shroudforge-build/shroudforge"'}.items():
            path = self.repo / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(NOTE.format(name=name, more=more))
            path.chmod(0o755)
        shutil.copyfile(REPO / "tools/deploy-server.sh", self.repo / "tools/deploy-server.sh")
        (self.repo / "tools/package/one_solution.py").write_text("import os\nopen(os.environ['STUB_LOG'], 'a').write('one_solution\\n')\n")
        (root / "server").mkdir()
        (root / "server/enshrouded_server.exe").write_text("fixture only - never executed")
        if build_from != "pipe" or "--no-build" in args:
            (self.out / "shroudforge-build/shroudforge").mkdir(parents=True)
        env = {k: v for k, v in os.environ.items() if k != "KILN_BUILD_FROM"}
        if note:
            (self.out / ".pipe-get.json").write_text(note)
        env.update(KILN_OUT=out or str(self.out), STUB_LOG=str(root / "log"))
        if build_from:
            env["KILN_BUILD_FROM"] = build_from
        done = subprocess.run(["bash", str(self.repo / "tools/deploy-server.sh"), str(root / "server"), *args], env=env, capture_output=True, text=True, cwd=root)
        said = (root / "log").read_text().splitlines()
        self.assertFalse((root / "server/kiln").exists())
        return done, [x for x in said if not x.startswith("tools/package/fetch-dotnet.sh")]

    def test_pipe_gets_it_and_nothing_is_compiled(self):
        done, said = self.deploy(build_from="pipe")
        self.assertEqual([f"tools/pipe/pipe {self.repo} get runtime --to {self.out}"], said, done.stderr)
        self.assertIn("incomplete ShroudForge component", done.stderr)  # it went on with what pipe brought

    def test_a_folder_named_from_where_the_caller_stands(self):
        done, said = self.deploy(build_from="pipe", out="build")
        self.assertEqual([f"tools/pipe/pipe {self.repo} get runtime --to {self.out}"], said, done.stderr)
        self.assertIn("incomplete ShroudForge component", done.stderr)

    def test_what_a_cut_off_get_left_is_not_deployed(self):
        for done_, refused in (("false", True), ("true", False)):
            done, _ = self.deploy("--no-build", note=f'{{\n "schema": 1,\n "done": {done_},\n "files": []\n}}\n')
            self.assertEqual(refused, "of two builds" in done.stderr, done.stderr)
            self.assertEqual(refused, "incomplete ShroudForge" not in done.stderr, done.stderr)

    def test_with_the_loader_samples(self):
        done, said = self.deploy("--loader-samples", build_from="pipe")
        self.assertEqual(["tools/pipe/pipe", "mods/samples/build.sh"], [x.split()[0] for x in said], done.stderr)

    def test_a_red_build_ends_the_deploy(self):
        done, said = self.deploy(build_from="pipe", pipe_ends=1)
        self.assertEqual((1, 1), (done.returncode, len(said)), done.stderr)
        self.assertIn("pipe: native is red", done.stderr)
        self.assertIn("pipe get runtime failed", done.stderr)
        self.assertNotIn("incomplete ShroudForge", done.stderr)

    def test_without_it_the_build_is_made_here(self):
        for value in ("", "0"):
            done, said = self.deploy(build_from=value)
            self.assertIn(f"native/build.sh {done.args[1].removesuffix('/repo/tools/deploy-server.sh')} kiln-core kiln-proxy kiln-native-hello", said, done.stderr)
            self.assertFalse([x for x in said if x.startswith("tools/pipe/pipe")])

    def test_no_build_means_no_build(self):
        done, said = self.deploy("--no-build", build_from="pipe")
        self.assertEqual([], said, done.stderr)


if __name__ == "__main__":
    unittest.main()
