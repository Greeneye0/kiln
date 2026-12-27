# SPDX-License-Identifier: MIT
"""The API checks (pipeline/checks/api.toml): the pin of the last release's package, tools laid out without a network, and a check that
could not run is never a red one."""
import hashlib
import importlib.util
import json
import os
import re
import shutil
import subprocess
import sys
import unittest
import zipfile

from tests.made_up import PIPE, MadeUp

KILN = os.path.dirname(os.path.dirname(PIPE))
CHECKS = "pipeline/checks/api.toml"
_spec = importlib.util.spec_from_file_location("api_baseline", f"{KILN}/pipeline/run/api-baseline.py")
baseline = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(baseline)


# fetch.py file on a network that gives this answer (0: none at all)
FETCH = """
import importlib.util, sys, urllib.error, urllib.request
spec = importlib.util.spec_from_file_location("fetch", sys.argv[1])
fetch = importlib.util.module_from_spec(spec)
spec.loader.exec_module(fetch)
code = int(sys.argv[2])
def answer(request, timeout):
    raise urllib.error.HTTPError(request.full_url, code, "no", {}, None) if code else urllib.error.URLError("no route")
urllib.request.urlopen, fetch.time.sleep = answer, lambda s: None
import os
fetch.file(os.environ["PIPE_OUT"], "https://example.invalid/x")
"""


def text(path):
    with open(path, encoding="utf-8") as f:
        return f.read()


class Scripts(MadeUp):
    def setUp(self):
        super().setUp()
        for p in ("api-baseline.py", "api-docs.sh", "api-compat.sh", "dotnet-env.sh", "fetch.py", "rule.py", "tool-package.sh"):
            self.write(f"pipeline/run/{p}", text(f"{KILN}/pipeline/run/{p}"), mode=0o755)
        self.write("pipeline/checks/api.toml", text(f"{KILN}/{CHECKS}"))

    def roadmap(self, version):
        self.write("tools/release/roadmap/roadmap.json", json.dumps({"released": [{"version": version}, {"version": "0.0.1"}]}))

    def package(self, name, files):
        with zipfile.ZipFile(f"{self.home}/{name}", "w") as z:
            for path, data in files.items():
                z.writestr(path, data)
        return f"{self.home}/{name}"

    def call(self, *words, **env):
        return subprocess.run([f"{self.repo}/pipeline/run/{words[0]}", *words[1:]], cwd=self.repo, env={**os.environ, **env},
                              stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)


class TheLastRelease(Scripts):
    def test_the_pin_follows_the_release(self):
        old = baseline.pinned(text(f"{KILN}/{CHECKS}"))
        self.assertIsNotNone(old)
        self.roadmap(old)
        self.assertEqual(0, self.call("api-baseline.py").returncode)
        self.roadmap("9.9.9-dev.1")
        red = self.call("api-baseline.py")
        self.assertEqual(1, red.returncode)
        self.assertIn(f"compared with Kiln.Api {old}, but the last release is 9.9.9-dev.1", red.stdout)
        self.assertIn("run pipeline/run/api-baseline.py --set 9.9.9-dev.1, then commit pipeline/checks/api.toml", red.stdout)
        new = self.package("new.nupkg", {"Kiln.Api.nuspec": "<package><metadata><id>Kiln.Api</id><version>9.9.9-dev.1</version></metadata></package>", "lib/x": "x"})
        self.assertIn("api-baseline: 9.9.9-dev.1", self.call("api-baseline.py", "--set", new).stdout)
        self.assertEqual(0, self.call("api-baseline.py").returncode)
        with open(new, "rb") as f:
            sha = hashlib.sha256(f.read()).hexdigest()
        before, after = text(f"{KILN}/{CHECKS}").splitlines(), text(f"{self.repo}/{CHECKS}").splitlines()
        changed = [b for a, b in zip(before, after, strict=True) if a != b]
        self.assertEqual(['run    = "pipeline/run/fetch.py file https://github.com/frostdev-ops/kiln/releases/download/v9.9.9-dev.1/Kiln.Api.9.9.9-dev.1.nupkg"',
                          f'sha256 = "{sha}"'], changed, "only the address and the hash")

    def test_another_package_is_refused(self):
        other = self.package("other.nupkg", {"Kiln.Sdk.nuspec": "<id>Kiln.Sdk</id><version>1</version>"})
        r = self.call("api-baseline.py", "--set", other)
        self.assertEqual(1, r.returncode)
        self.assertIn("is the package Kiln.Sdk, not Kiln.Api", r.stdout)
        self.assertEqual(text(f"{KILN}/{CHECKS}"), text(f"{self.repo}/{CHECKS}"))


class WithoutANetwork(Scripts):
    TOOL = {"Some.Tool.nuspec": "<id>Some.Tool</id><version>1.2.3</version>", "templates/x.txt": "x", "tools/net8.0/any/Some.Tool.dll": "d",
            "tools/net8.0/any/DotnetToolSettings.xml": '<Commands><Command Name="some" EntryPoint="Some.Tool.dll" Runner="dotnet" /></Commands>'}

    def test_a_tool_lies_as_dotnet_installs_it(self):
        os.makedirs(f"{self.home}/bin")
        with open(f"{self.home}/bin/dotnet", "w", encoding="utf-8") as f:
            f.write('#!/bin/sh\necho "$@"\n')
        os.chmod(f"{self.home}/bin/dotnet", 0o755)
        self.assertEqual(0, self.call("tool-package.sh", self.package("t.nupkg", self.TOOL), f"{self.home}/tools").returncode)
        store = f"{self.home}/tools/.store/some.tool/1.2.3/some.tool/1.2.3"
        self.assertTrue(os.path.isfile(f"{store}/templates/x.txt"))
        r = subprocess.run([f"{self.home}/tools/some", "a b", "c"], env={**os.environ, "PATH": f"{self.home}/bin:{os.environ['PATH']}"}, stdout=subprocess.PIPE, text=True)
        self.assertEqual(f"{store}/tools/net8.0/any/Some.Tool.dll a b c\n", r.stdout)

    def test_a_server_that_does_not_answer_is_no_red_check(self):
        for code, want in ((0, "INFRA"), (503, "INFRA"), (404, None)):   # no connection, a server in trouble, a wrong address
            with self.subTest(code=code):
                report = f"{self.home}/{code}.json"
                r = subprocess.run([sys.executable, "-c", FETCH, f"{self.repo}/pipeline/run/fetch.py", str(code)], env={**os.environ, "PIPE_OUT": self.home, "PIPE_REPORT": report},
                                   stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
                self.assertEqual(1, r.returncode, r.stdout)
                self.assertIn("fetch: https://example.invalid/x", r.stdout)
                self.assertEqual(want, json.loads(text(report))["verdict"] if os.path.exists(report) else None)

    def test_a_tool_of_another_version_than_the_script_wants(self):
        for script, dep, name, path, line in (("api-docs.sh", "docfx", "docfx.1.0.nupkg", "tools/docs-site/build.sh", "version=2.0\n"),
                                              ("api-compat.sh", "apicompat-tool", "microsoft.dotnet.apicompat.tool.1.0.nupkg", "tools/release/apicompat.sh", "APICOMPAT_VERSION=2.0  # why\n")):
            with self.subTest(script):
                self.write(path, line)
                os.makedirs(f"{self.home}/dep/{dep}")
                shutil.copy(self.package("t.nupkg", self.TOOL), f"{self.home}/dep/{dep}/{name}")
                report = f"{self.home}/report.json"
                r = self.call("rule.py", f"pipeline/run/{script}", PIPE_DEP=f"{self.home}/dep", PIPE_MARK="m", PIPE_CORES="1", TMPDIR=self.home, PIPE_REPORT=report)
                self.assertEqual(2, r.returncode, r.stdout)
                self.assertRegex(r.stdout, rf"the step {dep} brings {re.escape(name[:-6])}, {path} names [\w.]+\.2\.0")
                self.assertEqual("BROKEN", json.loads(text(report))["verdict"])

    def test_what_a_rule_says(self):
        self.write("rule.sh", "#!/bin/sh\nprintf '%s\\n' 'x: the table is STALE' 'how to repair it' '--- a' '+++ b' '-old' '+new'\nexit $1\n", mode=0o755)
        report = f"{self.home}/report.json"
        for words, code, want in (((), "1", {"message": "+new", "findings": 5}), (("--message", "STALE", "--find", "^[-+][^-+]"), "1", {"message": "x: the table is STALE", "findings": 2}),
                                  ((), "2", {"verdict": "BROKEN", "message": "the rule could not run (exit 2): +new"}), (("--warn", "STALE"), "0", {"message": "1 warnings: x: the table is STALE"})):
            with self.subTest(words=words, code=code):
                self.assertEqual(int(code), self.call("rule.py", *words, "./rule.sh", code, PIPE_REPORT=report).returncode)
                got = json.loads(text(report))
                self.assertEqual(want, {k: len(v) if k == "findings" else v.strip() for k, v in got.items()})


if __name__ == "__main__":
    unittest.main()
