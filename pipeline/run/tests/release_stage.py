# SPDX-License-Identifier: MIT
"""release-stage.py: what goes to the signer, what stays out of the release, and what ends the step. (That the whole way gives the bytes of a
published release was shown once by hand, on 0.2.0-dev.33.33's runtime zip: it needs kilnctl.)"""
import os
import subprocess
import sys
import tempfile
import unittest

RUN = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
NATIVE = b"MZ RSDS LLD"


class Stage(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory(prefix="stage-test-")
        self.addCleanup(tmp.cleanup)
        self.t = tmp.name
        for d in ("src", "dep", "out", "tmp"):
            os.mkdir(f"{self.t}/{d}")
        self.put("src/LICENSE", b"MIT")
        self.put("src/third_party/shroudforge.commit", b"a" * 40 + b"\n")
        self.put("src/pipeline/run/signed-names.txt", b"# names\ndinput8.dll\nkiln/kiln-core.dll\nkiln/host/Kiln.Host.dll\n")
        self.put("dep/notices/notices.txt", b"Kiln @VERSION@ third-party notices\n")
        self.stage({"core/dinput8.dll": NATIVE, "core/dinput8.pdb": b"p", "core/kiln/kiln-core.dll": NATIVE, "core/kiln/kiln-core.pdb": b"p",
                    "core/kiln/host/Kiln.Host.dll": b"MZ managed", "core/kiln/host/Kiln.Host.pdb": b"p", "core/kiln/dotnet/hostfxr.dll": b"MZ theirs",
                    "core/kiln/kiln.json": b"{}", "kiln-runtime.json": b"{}"})

    def put(self, path, data):
        os.makedirs(os.path.dirname(f"{self.t}/{path}"), exist_ok=True)
        with open(f"{self.t}/{path}", "wb") as f:
            f.write(data)

    def stage(self, files):
        for name, data in files.items():
            self.put(f"dep/runtime-stage/{name}", data)

    def run_(self, what):
        r = subprocess.run([sys.executable, f"{RUN}/release-stage.py", what], cwd=f"{self.t}/src", capture_output=True, text=True,
                           env={**os.environ, "PIPE_DEP": f"{self.t}/dep", "PIPE_OUT": f"{self.t}/out", "TMPDIR": f"{self.t}/tmp",
                                "KILN_RELEASE_VERSION": "1.2.3", "PIPE_COMMIT": "b" * 40, "PIPE_DATE": "1700000000"})
        return r.returncode, r.stdout + r.stderr

    def out(self, below=""):
        root = f"{self.t}/out/{below}"
        return {os.path.relpath(os.path.join(d, n), root) for d, _, names in os.walk(root) for n in names}

    def test_each_file_in_its_place(self):
        code, text = self.run_("split")
        self.assertEqual(0, code, text)
        self.assertEqual({"core/dinput8.dll", "core/kiln/kiln-core.dll", "core/kiln/host/Kiln.Host.dll"}, self.out("unsigned"))
        self.assertEqual({"core/dinput8.pdb", "core/kiln/kiln-core.pdb"}, self.out("symbols"))
        self.assertEqual({"core/kiln/host/Kiln.Host.pdb", "core/kiln/dotnet/hostfxr.dll", "core/kiln/kiln.json", "kiln-runtime.json",
                          "core/kiln/THIRD-PARTY-NOTICES.txt", "core/kiln/LICENSE.txt"}, self.out("rest"))
        with open(f"{self.t}/out/THIRD-PARTY-NOTICES.txt", encoding="utf-8") as f:
            self.assertEqual("Kiln 1.2.3 third-party notices\n", f.read())

    def test_only_assembly_xml_docs_stay_out(self):
        self.stage({"core/kiln/host/Kiln.Host.xml": b"<doc>text</doc>", "core/plain.xml": b"<doc/>",
                    "core/dinput8.xml": b"<settings/>"})
        code, text = self.run_("split")
        self.assertEqual(0, code, text)
        self.assertEqual({"core/plain.xml", "core/dinput8.xml"}, {p for p in self.out("rest") if p.endswith(".xml")})

    def test_licences_that_lie_in_the_runtime(self):
        sf, lua = "shroudforge/kiln/plugins/shroudforge", "emf/kiln/plugins/emf-lua"
        self.stage({"eml/kiln/plugins/kiln-eml.dll": NATIVE, f"{sf}/NOTICE.txt": b"their notice\n", f"{sf}/LICENSES/b.txt": b"text b\n", f"{sf}/LICENSES/A.txt": b"text A\n",
                    f"{lua}/SOURCE.txt": b"where\n", f"{lua}/EMF-LICENSE.txt": b"emf\n", f"{lua}/Lua-LICENSE.txt": b"lua\n"})
        self.put("src/pipeline/run/signed-names.txt", b"dinput8.dll\nkiln/kiln-core.dll\nkiln/host/Kiln.Host.dll\nkiln/plugins/kiln-eml.dll\n")
        self.assertEqual(0, self.run_("split")[0])
        with open(f"{self.t}/out/rest/core/kiln/THIRD-PARTY-NOTICES.txt", encoding="utf-8") as f:
            text = f.read()
        parts = ["kiln-eml corresponding source: source/kiln-1.2.3-src.tar.gz, directory gpl/kiln-eml/.", "their notice", "--- A.txt\ntext A", "--- b.txt\ntext b",
                 f"source/shroudforge-kiln-{'a' * 12}-src.tar.gz", f"at commit {'a' * 40}.", "--- EMF-LICENSE.txt\nemf", "--- Lua-LICENSE.txt\nlua"]
        self.assertEqual(sorted(text.index(p) for p in parts), [text.index(p) for p in parts])

    def test_a_new_file_of_ours_needs_its_line(self):
        self.stage({"core/kiln/services/kiln-new.dll": NATIVE})
        code, text = self.run_("split")
        self.assertEqual(1, code)
        self.assertIn("no release signed before: kiln/services/kiln-new.dll\n", text)
        self.assertIn("signed-names.txt", text)

    def test_the_list_is_asked_before_a_release(self):
        self.put("src/tools/package/stage.sh", b"rsync -a --exclude='kiln-labbot.*' --include='*.dll' x y\n")
        for path, text in (("native/services/a_b", b"kiln_service(a-b CLIENT)\n"), ("native/services/labbot", b"kiln_service(labbot)\n"), ("native/plugins/compat", b"# Builds no plugin\n"),
                           ("native/plugins/set", b"kiln_plugin(set)\nadd_library(kiln-set-labprobe SHARED x.cpp)\n")):
            self.put(f"src/{path}/CMakeLists.txt", text)
        code, text = self.run_("names")
        self.assertEqual(1, code)
        self.assertIn("this check does not know any more", text)
        self.put("src/managed/services/Kiln.Map/Kiln.Map.csproj", b"")
        code, text = self.run_("names")
        self.assertEqual(1, code)
        self.assertIn("  kiln/host/Kiln.Map.dll (managed/services/Kiln.Map/Kiln.Map.csproj)\n  kiln/plugins/kiln-set.dll (native/plugins/set/CMakeLists.txt)\n"
                      "  kiln/services/kiln-a-b.dll (native/services/a_b/CMakeLists.txt)\nAdd them", text)
        self.put("src/pipeline/run/signed-names.txt", b"kiln/host/Kiln.Map.dll\nkiln/plugins/kiln-set.dll\nkiln/services/kiln-a-b.dll\n")
        self.assertEqual((0, "3 DLLs of services and plugins, each on the list\n"), self.run_("names"))

    def test_a_file_that_is_gone_is_only_said(self):
        os.remove(f"{self.t}/dep/runtime-stage/core/kiln/host/Kiln.Host.dll")
        code, text = self.run_("split")
        self.assertEqual(0, code, text)
        self.assertIn("not in this runtime: kiln/host/Kiln.Host.dll", text)

    def test_no_symbols(self):
        for name in ("core/dinput8.pdb", "core/kiln/kiln-core.pdb"):
            os.remove(f"{self.t}/dep/runtime-stage/{name}")
        code, text = self.run_("split")
        self.assertEqual(1, code)
        self.assertIn("no debug symbols", text)

    def test_join_wants_every_file_signed(self):
        self.put("dep/release-stage/unsigned/core/dinput8.dll", NATIVE)
        self.put("dep/release-stage/unsigned/core/kiln/kiln-core.dll", NATIVE)
        self.put("dep/sign-runtime/signed/core/dinput8.dll", NATIVE)
        code, text = self.run_("join")
        self.assertEqual(1, code)
        self.assertIn("signed/ does not have the files of unsigned/: kiln-core.dll", text)


if __name__ == "__main__":
    unittest.main()
