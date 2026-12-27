# SPDX-License-Identifier: MIT
"""Lab mods as parts: built once for their sources, with their own files only. A small script stands in for dotnet."""
import os
from pathlib import Path
import re
import shutil
import subprocess
import time
import unittest
from unittest import mock

import world
from lab import mods, parts
from lab.play import Broken, Machine, Stopped

# "Compiles" each project of the solution and the Kiln project it names: one line per compiled project goes to the log. Like MSBuild it leaves a
# project alone whose output is not older than its sources.
DOTNET = r'''#!/usr/bin/env python3
import os, pathlib, re, sys
out = pathlib.Path(sys.argv[sys.argv.index("--artifacts-path") + 1])
log = open(os.environ["FAKE_DOTNET_LOG"], "a")
log.write("build git=%s\n" % os.environ.get("KILN_GIT"))
def compile(project):
    name = project.stem
    dll = out / "obj" / name / ("release" if "-p:ShouldUnsetParentConfigurationAndPlatform=false" in sys.argv else "debug") / (name + ".dll")
    sources = sorted(project.parent.rglob("*.cs")) + [project]
    if "Kiln." in name and "-p:BuildProjectReferences=false" in sys.argv:
        if not dll.exists():
            print("CSC : error CS0006: Metadata file '%s' could not be found [%s]" % (dll, project)); sys.exit(1)
        return dll
    if not dll.exists() or any(s.stat().st_mtime_ns > dll.stat().st_mtime_ns for s in sources):
        log.write("compiled %s\n" % name)
        for s in sources:
            if "KILL" in s.read_text():
                log.close(); dll.parent.mkdir(parents=True); dll.write_text("half"); os._exit(137)
            if "SLOW" in s.read_text():
                import time
                if os.fork() == 0:
                    os.setsid()  # a node of the build that would stay
                time.sleep(60)
            if "NO NET" in s.read_text():
                print("%s : error NU1301: Unable to load the service index for source" % project); sys.exit(1)
            if "no C#" in s.read_text():
                print("%s(3,7): error CS1003: Syntax error [%s]" % (s, project)); sys.exit(1)
        dll.parent.mkdir(parents=True, exist_ok=True)
        dll.write_text("".join(s.read_text() for s in sources))
    return dll
for path in re.findall(r'Project Path="([^"]+)"', open(sys.argv[2]).read()):
    project = pathlib.Path(path)
    used = [compile(pathlib.Path(os.path.normpath(project.parent / u))) for u in re.findall(r'ProjectReference Include="([^"]+)"', project.read_text())]
    own = compile(project)
    to = out / "bin" / project.stem / "release"
    (to / "content").mkdir(parents=True, exist_ok=True)
    for dll in [own, *used]:
        (to / dll.name).write_text(dll.read_text())
        (to / (dll.stem + ".pdb")).write_text("")
        (to / (dll.stem + ".xml")).write_text("")
    for name in ("Third.Party.dll", project.stem + ".deps.json", "content/data.json"):
        (to / name).write_text("{}")
'''


class Building(world.World):
    def make_parts(self):
        self.repo = self.tmp / "tree"
        world.put(self.repo / "managed/Kiln.Api/Kiln.Api.csproj", "<Project/>")
        world.put(self.repo / "managed/Kiln.Api/Api.cs", "api one")
        for m in ("first", "second"):
            world.put(self.repo / f"labs/mods/{m}/{m.title()}.csproj", '<Project><ProjectReference Include="../../../managed/Kiln.Api/Kiln.Api.csproj" /></Project>')
            world.put(self.repo / f"labs/mods/{m}/Mod.cs", f"mod {m}")
            world.put(self.repo / f"labs/mods/{m}/kiln.mod.json", '{"id": "%s"}' % m)
        world.put(self.repo / "labs/mods/data/kiln.mod.json", '{"id": "data"}')
        world.put(self.repo / "labs/mods/data/content/x.json", "{}")
        self.log = self.tmp / "dotnet.log"
        world.put(self.tmp / "bin/dotnet", DOTNET, 0o755)
        env = mock.patch.dict(os.environ, PATH=f"{self.tmp / 'bin'}:{os.environ['PATH']}", FAKE_DOTNET_LOG=str(self.log), PIPE_CORES="2")
        env.start()
        self.addCleanup(env.stop)

    def get(self, *names, stop=lambda: False):
        """What a run does: the tree as it lies there, and the parts of these mods. Returns (parts, what was compiled)."""
        self.log.write_text("")
        files = {p.relative_to(self.repo).as_posix(): ("100644", parts.file_hash(p)) for p in self.repo.rglob("*") if p.is_file()}
        self.mods = mods.Mods(self.repo, parts.Parts(self.store), files, stop_asked=stop)
        try:
            got = self.mods.get({n: self.repo / "labs/mods" / n for n in names})
        finally:
            self.compiled = re.findall(r"compiled (\S+)", self.log.read_text())
        return got

    def test_a_part_holds_only_the_mods_own_files(self):
        got = self.get("first", "data")
        have = {m: sorted(f.relative_to(p.files).as_posix() for f in p.files.rglob("*") if f.is_file()) for m, p in got.items()}
        self.assertEqual(have, dict(first=["First.dll", "First.xml", "Third.Party.dll", "content/data.json", "kiln.mod.json"],
                                    data=["content/x.json", "kiln.mod.json"]))

    def test_only_what_changed_is_compiled(self):
        self.get("first", "second")
        self.assertEqual(sorted(self.compiled), ["First", "Kiln.Api", "Second"])
        self.assertIn("git=none", self.log.read_text())  # with a commit in it Kiln.Api would be new for each commit
        self.get("first", "second")
        self.assertEqual(self.log.read_text(), "")  # both are in the store: no build at all
        world.put(self.repo / "labs/mods/first/Mod.cs", "mod first, changed")
        os.utime(self.repo / "managed/Kiln.Api/Api.cs")  # a new checkout: the same text with a new time
        self.get("first", "second")
        self.assertEqual(self.compiled, ["First"])

    def test_a_mod_that_needs_more_of_kiln_than_is_there(self):
        self.get("first")
        world.put(self.repo / "managed/services/Kiln.More/Kiln.More.csproj", "<Project/>")
        text = (self.repo / "labs/mods/second/Second.csproj").read_text()
        world.put(self.repo / "labs/mods/second/Second.csproj", text.replace("</Project>", '<ProjectReference Include="../../../managed/services/Kiln.More/Kiln.More.csproj" /></Project>'))
        self.get("second")
        world.put(self.repo / "labs/mods/first/First.csproj", text.replace("</Project>", '<ProjectReference Include="../../../managed/services/Kiln.More/Kiln.More.csproj" /></Project>'))
        self.get("first")
        self.assertEqual(self.compiled, ["First"])
        shutil.rmtree(next((self.store / "part/.build").glob(f"{self.mods.shared()}/artifacts/obj/Kiln.More")))
        world.put(self.repo / "labs/mods/first/Mod.cs", "mod first, changed")
        self.assertEqual(sorted(p.name for p in self.get("first")["first"].files.glob("*.dll")), ["First.dll", "Third.Party.dll"])
        self.assertEqual(self.compiled, ["Kiln.More", "First"])

    def test_a_change_in_kiln_makes_every_mod_new(self):
        before = self.get("first")["first"]
        world.put(self.repo / "managed/Kiln.Api/Api.cs", "api two")
        os.utime(self.repo / "managed/Kiln.Api/Api.cs", (1, 1))  # older than all that was compiled: the clock must not decide
        after = self.get("first")["first"]
        self.assertEqual(sorted(self.compiled), ["First", "Kiln.Api"])
        self.assertNotEqual(before.key, after.key)

    def test_a_mod_that_does_not_compile(self):
        world.put(self.repo / "labs/mods/first/Mod.cs", "this is no C#")
        with self.assertRaises(mods.BuildFailed) as e:
            self.get("first", "second")
        self.assertEqual(e.exception.found, [("labs/mods/first/Mod.cs", 3, "CS1003: Syntax error")])
        world.put(self.repo / "labs/mods/first/Mod.cs", "repaired")
        self.get("first", "second")
        self.assertEqual(sorted(self.compiled), ["First", "Second"])  # Kiln's part of that build was good

    def test_a_build_that_was_killed_is_thrown_away(self):
        """Half a file is newer than its source, so nothing but the mark tells it from a whole one."""
        world.put(self.repo / "managed/Kiln.Api/Api.cs", "KILL")
        with self.assertRaises(Machine):  # nobody can say that the mod is wrong
            self.get("first")
        half = next((self.store / "part/.build").glob("*/artifacts/obj/Kiln.Api/release/Kiln.Api.dll"))
        self.assertEqual(half.read_text(), "half")
        with self.assertRaises(Machine):
            self.get("first")
        self.assertEqual(self.compiled, ["Kiln.Api"])  # compiled again, not taken as it lay there

    def test_a_build_that_cannot_reach_its_packages(self):
        world.put(self.repo / "labs/mods/first/Mod.cs", "NO NET")
        with self.assertRaisesRegex(Machine, "NU1301"):
            self.get("first")

    def test_a_build_that_is_stopped_or_takes_too_long(self):
        """The compiler's own processes end too."""
        world.put(self.repo / "labs/mods/first/Mod.cs", "SLOW")
        began = time.monotonic()
        with self.assertRaises(Stopped):
            self.get("first", stop=lambda: time.monotonic() > began + 1)
        self.assertEqual(self.left_behind(), [])
        with mock.patch.object(mods, "BUILD_S", 1), self.assertRaisesRegex(Machine, "took longer than 1 s"):
            self.get("first")
        self.assertEqual(self.left_behind(), [])
        self.assertLess(time.monotonic() - began, 30)

    def test_a_mod_that_compiles_files_of_another(self):
        """As lab-agent does with those of labbot-test: a change in them is a change in it."""
        project = self.repo / "labs/mods/first/First.csproj"
        world.put(project, project.read_text().replace("<Project>", '<Project><Compile Include="../second/*.cs" LinkBase="second" />'))
        before = self.get("first", "second")
        world.put(self.repo / "labs/mods/second/Mod.cs", "another second")
        after = self.get("first", "second")
        self.assertNotEqual(before["first"].key, after["first"].key)
        world.put(self.repo / "labs/mods/second/kiln.mod.json", '{"id": "second", "name": "x"}')  # which the first does not take
        self.assertEqual(self.get("first")["first"].key, after["first"].key)

    def test_the_other_ways_in_which_a_project_reads_a_file_beside_it(self):
        """Another project with its sources and what those read, a list, a glob of any depth, a path behind MSBuild's own folder."""
        project, made = self.repo / "labs/mods/first/First.csproj", mods.Mods(self.repo, None, {})
        for text, file in (('<ProjectReference Include="../second/Second.csproj" />', "labs/mods/second/Mod.cs"),
                           ('<ProjectReference Include="../second/Second.csproj" />', "labs/more/Deep.cs"),
                           ('<Compile Include="..\\..\\more\\One.cs;..\\..\\more\\Two.cs" />', "labs/more/Two.cs"),
                           ('<None Include="../../more/**/*.json" />', "labs/more/a/b/deep.json"),
                           ("<Data>$(MSBuildProjectDirectory)/../../more/one.txt</Data>", "labs/more/one.txt")):
            with self.subTest(text=text, file=file):
                world.put(self.repo / "labs/mods/second/Second.csproj", '<Project><Compile Include="../../more/Deep.cs" /></Project>')
                world.put(project, f"<Project>{text}</Project>")
                world.put(self.repo / file, "before")
                before = made.key(project.parent)
                world.put(self.repo / file, "after")
                self.assertNotEqual(made.key(project.parent), before)

    def test_few_old_builds_stay(self):
        for n in range(mods.KEEP_BUILDS + 2):
            world.put(self.repo / "managed/Kiln.Api/Api.cs", f"api {n}")
            self.get("first")
        kept = list((self.store / "part/.build").iterdir())
        self.assertEqual(len(kept), mods.KEEP_BUILDS)
        self.assertIn(self.mods.shared(), {p.name for p in kept})


class WhatModsAreBuiltAgainst(unittest.TestCase):
    PACKED_ONLY = ("native/cmake/clang-cl-xwin.cmake", "native/core/abi/", "tasks/")  # go into the SDK's package, not into an assembly

    def test_every_file_that_kilns_projects_read_is_in_the_key(self):
        """A path that leaves managed/ in one of its project files has to be in mods.SHARED, or a lab would run a mod made for an older Kiln."""
        managed, seen = world.REPO / "managed", {}
        files = subprocess.run(["git", "-C", str(world.REPO), "ls-files", "managed/*.csproj", "managed/*.props", "managed/*.targets"], capture_output=True, text=True).stdout.split() \
            or [str(p.relative_to(world.REPO)) for end in ("csproj", "props", "targets") for p in managed.rglob(f"*.{end}")]
        for f in files:
            if "/tests/" in f:
                continue
            text = re.sub(r"<!--.*?-->", "", (world.REPO / f).read_text(encoding="utf-8"), flags=re.S)
            for root, path in re.findall(r"""(\$\(MSBuildThisFileDirectory\)|\$\(KilnRepoRoot\)|(?<=["';]))((?:\.\./)*[A-Za-z][^"';<>&$]*)""", text):
                at = Path("/r") if "RepoRoot" in root else Path("/r") / Path(f).parent
                full = os.path.normpath(at / path.replace("\\", "/"))
                if ("../" in path or "RepoRoot" in root) and full.startswith("/r/") and not full.startswith("/r/managed"):
                    seen[full[3:]] = f
        self.assertGreater(len(seen), 8, "the search finds nothing any more: it has to be repaired")
        missing = {p: f for p, f in seen.items() if not p.startswith(mods.SHARED) and not p.startswith(self.PACKED_ONLY)}
        self.assertEqual(missing, {}, "add these to mods.SHARED")


if __name__ == "__main__":
    unittest.main()
