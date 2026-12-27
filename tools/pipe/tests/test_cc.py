# SPDX-License-Identifier: MIT
"""The compiler launcher: what it takes from its cache, and above all what it must not take. Truth is the compiler itself."""
import concurrent.futures
import contextlib
import json
import os
import shutil
import subprocess
import sys
import tempfile
import time
import unittest
from unittest import mock

import cc

HERE = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
CC = [sys.executable, "-IS", f"{HERE}/cc.py"]
# g++ behind clang-cl's options, so that the reading of those is tested where there is no clang-cl
CLANG_CL = '''#!/bin/sh
for a; do shift; case $a in /Fo*) set -- "$@" -o "${a#/Fo}" ;; /clang:*) set -- "$@" "${a#/clang:}" ;; /I*) set -- "$@" "-I${a#/I}" ;; /nologo|/O2|-MT|/Zi|-TP) ;;
*) set -- "$@" "$a" ;; esac; done
exec g++ -g "$@"
'''


class Folder(unittest.TestCase):
    def setUp(self):
        t = tempfile.TemporaryDirectory(prefix="cc-test-")
        self.addCleanup(t.cleanup)
        self.home = t.name
        for d in ("src", "tmp", "bin", "out"):
            os.mkdir(f"{self.home}/{d}")
        self.log = f"{self.home}/log"
        env = {k: v for k, v in os.environ.items() if k not in (*cc.ENV, *cc.ENV_PASS) and k not in ("PIPE_CORES", "CMAKE_BUILD_PARALLEL_LEVEL")}
        env.update(CC_CACHE=f"{self.home}/cache", CC_LOG=self.log, TMPDIR=f"{self.home}/tmp", PATH=f"{self.home}/bin:{os.environ['PATH']}")
        p = mock.patch.dict(os.environ, env, clear=True)
        p.start()
        self.addCleanup(p.stop)
        self.program("clang-cl", CLANG_CL)
        was = os.getcwd()
        self.addCleanup(os.chdir, was)
        os.chdir(f"{self.home}/src")

    def program(self, name, text):
        self.write(f"{self.home}/bin/{name}", text)
        os.chmod(f"{self.home}/bin/{name}", 0o755)

    @staticmethod
    def write(path, text):
        os.makedirs(os.path.dirname(path) or ".", exist_ok=True)
        with open(path, "w", encoding="utf-8") as f:
            f.write(text)

    @staticmethod
    def settle():
        time.sleep(3 * cc.TICK / 1e9)  # what was just written counts as changing while it is compiled

    def cl(self, source, *more, search=()):
        return ["clang-cl", "/nologo", "-TP", *(f"/I{d}" for d in search), "/O2", "-MT", "/Zi", *more, "/clang:-MD", f"/clang:-MT{source}.obj",
                f"/clang:-MF{self.home}/out/{source.replace('/', '.')}.d", f"/Fo{self.home}/out/{source.replace('/', '.')}.obj", "-c", source]

    def call(self, *args, **env):
        return subprocess.run([*CC, *args], capture_output=True, text=True, env={**os.environ, **env})

    def did(self):
        with open(self.log, encoding="utf-8") as f:
            return json.loads(f.read().splitlines()[-1])

    def expect(self, what, *args, **env):
        self.settle()
        r = self.call(*args, **env)
        self.assertEqual(0, r.returncode, r.stderr)
        self.assertEqual(what, self.did()["did"], self.did())
        return r


class WhatIsTaken(Folder):
    def setUp(self):
        super().setUp()
        self.write("a.cpp", '#include "a.h"\nint f() { return A; }\n')
        self.write("inc/a.h", "#define A 1\n")
        self.a = self.cl("a.cpp", search=["first", "inc"])
        os.mkdir("first")

    def obj(self, name="a.cpp.obj"):
        with open(f"{self.home}/out/{name}", "rb") as f:
            return f.read()

    def test_the_same_again(self):
        self.expect("compiled", *self.a)
        obj, dep = self.obj(), self.read_dep()
        os.unlink(f"{self.home}/out/a.cpp.obj")
        os.unlink(f"{self.home}/out/a.cpp.d")
        self.expect("taken", *self.a)
        self.assertEqual((obj, dep), (self.obj(), self.read_dep()))

    def read_dep(self):
        with open(f"{self.home}/out/a.cpp.d", encoding="utf-8") as f:
            return f.read()

    def test_a_changed_file_even_in_a_comment(self):
        self.expect("compiled", *self.a)
        self.write("inc/a.h", "#define A 1\n// more\n")
        self.expect("compiled", *self.a)
        self.assertIn("inc/a.h changed", self.did()["why"])
        self.write("a.cpp", '#include "a.h"\nint f() { return A + 1; }\n')
        self.expect("compiled", *self.a)
        self.write("inc/a.h", "#define A 1\n")
        self.write("a.cpp", '#include "a.h"\nint f() { return A; }\n')
        self.expect("taken", *self.a)  # as it was at first

    def test_a_change_that_keeps_size_and_time(self):
        self.expect("compiled", *self.a)
        s = os.stat("inc/a.h")
        self.write("inc/a.h", "#define A 2\n")
        os.utime("inc/a.h", ns=(s.st_atime_ns, s.st_mtime_ns))
        self.expect("compiled", *self.a)

    def test_a_new_header_that_comes_first(self):
        self.expect("compiled", *self.a)
        self.write("first/b.h", "")
        self.expect("taken", *self.a)
        self.write("first/a.h", "#define A 3\n")
        self.expect("compiled", *self.a)
        self.assertIn("first/a.h is new", self.did()["why"])
        self.write("a.h", "#define A 4\n")  # beside the source comes before every folder
        self.expect("compiled", *self.a)
        os.unlink("a.h")
        os.unlink("first/a.h")
        self.expect("taken", *self.a)

    def test_a_header_that_comes_first_for_another_header(self):
        self.write("inc/a.h", '#include "deep/c.h"\n#define A C\n')
        self.write("inc/deep/c.h", '#include "d.h"\n#define C D\n')
        self.write("inc/d.h", "#define D 1\n")
        self.expect("compiled", *self.a)
        self.write("inc/deep/d.h", "#define D 2\n")
        self.expect("compiled", *self.a)
        self.expect("taken", *self.a)
        self.write("first/deep/c.h", "#define C 5\n")
        self.expect("taken", *self.a)  # inc/a.h finds its own neighbour inc/deep/c.h before any other
        # Microsoft's way, which clang-cl follows: "d.h" in inc/deep/c.h is also looked for beside inc/a.h and a.cpp
        os.unlink("inc/deep/d.h")
        os.rename("inc/d.h", "first/d.h")
        self.expect("compiled", *self.a)
        self.write("d.h", "#define D 6\n")
        self.expect("compiled", *self.a)
        self.assertIn("d.h is new", self.did()["why"])

    def test_a_header_that_was_asked_for(self):
        self.write("inc/a.h", '#if defined(__has_include) && __has_include("maybe.h")\n#include "maybe.h"\n#else\n#define A 1\n#endif\n')
        self.expect("compiled", *self.a)
        self.expect("taken", *self.a)
        self.write("inc/maybe.h", "#define A 9\n")
        self.expect("compiled", *self.a)
        os.unlink("inc/maybe.h")
        self.expect("taken", *self.a)
        self.write("inc/a.h", '#if __has_include("maybe.h")\n#define A 2\n#else\n#define A 1\n#endif\n')
        self.write("inc/maybe.h", "")
        self.expect("compiled", *self.a)
        os.unlink("inc/maybe.h")  # asked for, never read
        self.expect("compiled", *self.a)
        self.assertIn("inc/maybe.h is gone", self.did()["why"])

    def test_a_header_that_was_only_asked_for_is_on_clangs_list(self):
        self.program("clang-cl", CLANG_CL.replace("exec g++", "g++") + "for a; do case $a in -MF*) sed -i '$ s|$| inc/maybe.h|' \"${a#-MF}\" ;; esac; done\n")
        self.write("inc/a.h", '#if __has_include(<maybe.h>)\n#define A 2\n#else\n#define A 1\n#endif\n')
        self.write("inc/maybe.h", "")
        self.expect("compiled", *self.a)
        self.expect("taken", *self.a)
        self.write("first/maybe.h", "")
        self.expect("compiled", *self.a)

    def results(self):
        return [n for _, _, names in os.walk(f"{self.home}/cache") for n in names if n.endswith((".json", ".o"))]

    def test_a_name_says_what_a_result_was_made_from(self):
        self.write("a.cpp", '#if __has_include("maybe.h")\nint f() { return 1; }\n#else\nint f() { return 2; }\n#endif\n')
        self.expect("compiled", *self.a)
        self.write("inc/maybe.h", "")
        self.expect("compiled", *self.a)  # the same files were read, with another answer
        kept = self.results()
        self.assertEqual([4, 2], [len(kept), len({n.partition(".")[0] for n in kept})])
        self.expect("taken", *self.a)

    def test_what_is_never_kept(self):
        self.write("name.txt", "1")
        for text, why in (('#include "a.h"\nconst char *f() { return __DATE__; }\n', "asks for the time"),
                          ('#define N "a.h"\n#if __has_include(N)\n#include N\n#endif\nint f() { return A; }\n', "not written out"),
                          ('#include "a.h"\n#if 0\n#embed "name.txt"\n#endif\nint f() { return A; }\n', "#embed")):
            with self.subTest(why):
                self.write("a.cpp", text)
                self.expect("compiled", *self.a)
                self.assertIn(why, self.did()["unkept"])
                self.expect("compiled", *self.a)
        self.write("a.cpp", "int f() { return 1; }\n")
        self.expect("compiled", *self.cl("a.cpp", "-DLIST=name.txt"))
        self.assertIn("name.txt, named by an option", self.did()["unkept"])

    def test_a_macro_for_a_name(self):
        self.write("inc/a.h", "#define A 1\n/* like this:\n   #include ...\n*/\n#if defined(USER_H)\n#include USER_H\n#endif\n")
        self.write("inc/u.h", "#undef A\n#define A 2\n")
        self.expect("compiled", *self.a)
        self.expect("taken", *self.a)  # nothing gives it a value, so it is off
        for n, line in enumerate(('#define USER_H "u.h"', '#define \\\n  USER_H "u.h"', '/* x */ # /* y */ define /* z */ USER_H "u.h"', '%:define USER_H <u.h>')):
            with self.subTest(line):
                self.write("a.cpp", f'{line}\n#include "a.h"\nint f() {{ return A; }}\n// {n}\n')
                self.expect("compiled", *self.a)
                self.assertIn("not written out: USER_H", self.did()["unkept"])
        self.write("a.cpp", '#include "a.h"\nint f() { return A; }\n')
        self.expect("taken", *self.a)
        for n, more in enumerate((["-DUSER_H=<u.h>"], ['-DOTHER="u.h"', "-DUSER_H=OTHER"], ['-DUSER_H="no.h"', '-UUSER_H', '-DUSER_H="u.h"'], ["-D", 'USER_H="u.h"'])):
            with self.subTest(more):
                self.expect("compiled", *self.cl("a.cpp", *more, search=["first", "inc"]))
                self.assertIn("not written out: USER_H", self.did()["unkept"])

    def test_an_option_that_names_a_file(self):
        self.write("inc/deep/a.h", "#define A 1\n#ifdef USER_H\n#include USER_H\n#endif\n")
        self.write("a.cpp", '#include "deep/a.h"\nint f() { return A; }\n')
        self.write("inc/u.h", "#undef A\n#define A 2\n")
        given = self.cl("a.cpp", '-DUSER_H="u.h"', search=["first", "inc"])
        self.expect("compiled", *given)
        self.expect("taken", *given)
        for path in ("first/u.h", "inc/deep/u.h"):  # both are looked at before inc/u.h
            with self.subTest(path):
                self.write(path, "#undef A\n#define A 3\n")
                self.expect("compiled", *given)
                self.assertIn(f"{path} is new", self.did()["why"])
                os.unlink(path)
                self.expect("taken", *given)
        self.write("inc/u.h", "#undef A\n#define A 4\n")
        self.expect("compiled", *given)
        self.expect("taken", *given)
        self.write("a.cpp", '#undef USER_H\n#define USER_H "v.h"\n#include "deep/a.h"\nint f() { return A; }\n')
        self.write("inc/v.h", "")
        self.expect("compiled", *given)
        self.assertIn("not written out: USER_H", self.did()["unkept"])

    def test_an_include_that_is_not_seen(self):
        self.write("a.cpp", '/* */ #include "a.h"\nint f() { return A; }\n')
        self.expect("compiled", *self.a)
        self.assertIn("an #include that is written in an odd way", self.did()["unkept"])
        self.write("a.cpp", "int f() { return A; }\n")
        forced = self.cl("a.cpp", "-include", "inc/a.h")
        self.expect("compiled", *forced)
        self.expect("taken", *forced)

    def test_options_with_more_files(self):
        for more in ("/Ycx.h", "/clang:-save-temps", "-fprofile-use=x", "/FAx", "@x", "-gsplit-dwarf", "/clang:-MMD", "/showIncludes"):
            self.assertTrue(cc.cl_call("clang-cl", self.cl("a.cpp", more)[1:]).why, more)
        for more in ("/EHa", "/EHsc", "/FIa.h", "-MT", "/Fdx/", "/external:W0", "/std:c++23preview", "/permissive-", "-imsvc", "/Zc:preprocessor", "/W4"):
            self.assertEqual("", cc.cl_call("clang-cl", self.cl("a.cpp", more)[1:]).why, more)
        self.assertTrue(cc.cl_call("clang-cl", ["/Foa.obj", "-c", "a.cpp"]).why)
        self.assertTrue(cc.cl_call("clang-cl", ["/clang:-MD", "/clang:-MFx", "/Foa.obj", "-c", "a.cpp", "b.cpp"]).why)

    def test_other_arguments_folder_environment_compiler(self):
        self.expect("compiled", *self.a)
        self.expect("compiled", *self.cl("a.cpp", "-DX=1", search=["first", "inc"]))
        self.expect("compiled", *self.a, CPATH="/nowhere")
        self.expect("taken", *self.a, SOMETHING="else")
        for f in ("a.cpp", "inc/a.h"):
            with open(f, encoding="utf-8") as r:
                self.write(f"../other/{f}", r.read())
        os.chdir("../other")
        self.expect("compiled", *self.a)
        os.chdir("../src")
        self.program("clang-cl", CLANG_CL + "# another one\n")
        self.expect("compiled", *self.a)

    def test_a_damaged_object(self):
        self.expect("compiled", *self.a)
        good = self.obj()
        (kept,) = [os.path.join(b, n) for b, _, ns in os.walk(f"{self.home}/cache") for n in ns if n.endswith(".o")]
        with open(kept, "r+b") as f:
            f.seek(100)
            f.write(b"\xff\xfe\xfd")
        self.expect("compiled", *self.a)
        self.assertEqual("the kept object is damaged", self.did()["why"])
        self.assertEqual(good, self.obj())
        self.expect("taken", *self.a)
        os.unlink(kept)
        self.expect("compiled", *self.a)

    def test_a_file_that_changes_while_it_is_compiled(self):
        self.program("clang-cl", CLANG_CL.replace("exec g++", 'printf "#define A 7\\n" > inc/a.h; exec g++'))
        self.expect("compiled", *self.a)
        self.assertIn("changed while it was compiled", self.did()["unkept"])
        self.program("clang-cl", CLANG_CL)
        self.expect("compiled", *self.a)

    def test_messages_and_failures(self):
        self.write("a.cpp", '#include "a.h"\n#warning look here\nint f() { return A; }\n')
        first = self.expect("compiled", *self.a)
        self.assertIn("look here", first.stderr)
        self.assertEqual(first.stderr, self.expect("taken", *self.a).stderr)
        self.write("a.cpp", "int f() { return nothing; }\n")
        self.settle()
        for _ in range(2):
            r, own = self.call(*self.a), subprocess.run(self.a, capture_output=True, text=True)
            self.assertEqual((own.returncode, own.stderr), (r.returncode, r.stderr))
            self.assertNotEqual(0, r.returncode)

    def test_without_a_cache(self):
        r = subprocess.run([*CC, *self.a], capture_output=True, text=True, env={k: v for k, v in os.environ.items() if k != "CC_CACHE"})
        self.assertEqual(0, r.returncode, r.stderr)
        self.assertTrue(self.obj())
        self.assertFalse(os.path.exists(f"{self.home}/cache"))

    def test_few_results_for_a_unit_and_trim(self):
        for n in range(cc.KEEP + 3):
            self.write("inc/a.h", f"#define A {n}\n")
            self.expect("compiled", *self.a)
        kept = self.results()
        self.assertEqual(2 * cc.KEEP, len(kept), kept)
        self.expect("taken", *self.a)
        self.assertEqual(0, self.call("--trim", "1").returncode)
        self.expect("taken", *self.a)
        import packs
        cache = f"{self.home}/cache"
        (lock,) = os.listdir(f"{cache}/.busy")
        with contextlib.closing(cc.Once(cache, f"{cache}/{lock}").turn()) as held:
            self.assertCountEqual(kept, [os.path.basename(p) for p, _ in packs.Packs._files(cache)])
            self.assertFalse(packs._belongs(f".busy/{lock}"), "a pack cannot replace a lock either")
            self.assertEqual(0, self.call("--trim", "0").returncode)
            self.assertEqual([], self.results())
            self.assertTrue(os.path.samefile(held.fd, held.path), "the next caller must meet the same lock")

    def test_the_sum(self):
        self.expect("compiled", *self.a)
        self.expect("taken", *self.a)
        s = json.loads(self.call("--sum", self.log).stdout)
        self.assertEqual((1, 1, ["a.cpp"], 0), (s["compiled"], s["taken"], s["which"], s["not_kept"]))


class Gnu(Folder):
    def setUp(self):
        super().setUp()
        self.write("a.cpp", '#include "a.h"\nint g();\nint main() { return A + g() - 3; }\n')
        self.write("b.cpp", '#include "b.h"\nint g() { return B; }\n')
        self.write("a.h", "#define A 1\n")
        self.write("b.h", "#define B 2\n")
        self.all = ["g++", "-O1", "a.cpp", "b.cpp", "-lm", "-o", f"{self.home}/out/x"]

    def rows(self):
        with open(self.log, encoding="utf-8") as f:
            rows = [json.loads(x) for x in f]
        os.unlink(self.log)
        return sorted((r["did"], r["source"]) for r in rows if r["did"] != "linked")

    def test_several_sources_and_a_link(self):
        self.settle()
        for want in ([("compiled", "a.cpp"), ("compiled", "b.cpp")], [("taken", "a.cpp"), ("taken", "b.cpp")]):
            r = self.call(*self.all)
            self.assertEqual(0, r.returncode, r.stderr)
            self.assertEqual(0, subprocess.run([f"{self.home}/out/x"]).returncode)
            self.assertEqual(want, self.rows())
        self.write("b.h", "#define B 3\n")
        self.settle()
        self.call(*self.all)
        self.assertEqual([("compiled", "b.cpp"), ("taken", "a.cpp")], self.rows())
        self.assertEqual(1, subprocess.run([f"{self.home}/out/x"]).returncode)

    def test_a_call_of_cmakes(self):
        cmake = ["g++", "-O1", "-MD", "-MT", "x/b.o", "-MF", "../out/b.d", "-o", "../out/b.o", "-c", "b.cpp"]
        made = []
        for want in ("compiled", "taken"):
            self.expect(want, *cmake)
            with open("../out/b.d", encoding="utf-8") as d, open("../out/b.o", "rb") as o:
                made.append((d.read(), o.read()))
            os.unlink("../out/b.d")
            os.unlink("../out/b.o")
        self.assertEqual(made[0], made[1])
        self.assertRegex(made[0][0], r"^x/b\.o: b\.cpp [^:]*\bb\.h\n$")
        subprocess.run(cmake, check=True)
        with open("../out/b.d", encoding="utf-8") as d, open("../out/b.o", "rb") as o:
            self.assertEqual(made[0], (d.read(), o.read()))

    def test_a_failure_is_told_once_in_the_compilers_words(self):
        self.write("b.cpp", "int g() { return nothing; }\n")
        r, own = self.call(*self.all), subprocess.run(self.all, capture_output=True, text=True)
        self.assertEqual((own.returncode, own.stderr), (r.returncode, r.stderr))

    def test_what_runs_as_it_is(self):
        for args in (["g++", "-E", "a.cpp"], ["g++", "-MM", "a.cpp"], ["g++", "--version"], ["g++", "-fsyntax-only", "a.cpp"]):
            r, own = self.call(*args), subprocess.run(args, capture_output=True, text=True)
            self.assertEqual((own.returncode, own.stdout), (r.returncode, r.stdout))
            self.assertEqual("passed", self.did()["did"])

    def test_the_same_source_at_the_same_time_is_compiled_once(self):
        self.program("g++", f"""#!/bin/sh
case " $* " in *" -c "*) echo + >> {self.home}/count; sleep 0.3 ;; esac
exec {shutil.which("g++")} "$@"
""")
        self.settle()
        with concurrent.futures.ThreadPoolExecutor(4) as pool:
            for r in pool.map(lambda n: self.call("g++", "-O1", "-c", "b.cpp", "-o", f"{self.home}/out/{n}.o"), range(4)):
                self.assertEqual(0, r.returncode, r.stderr)
        with open(f"{self.home}/count", encoding="utf-8") as f:
            self.assertEqual(1, len(f.readlines()))
        self.assertEqual(3, json.loads(self.call("--sum", self.log).stdout)["taken"])
        # one that cannot be kept: nobody waits for the next of its kind, and each makes its own
        self.write("b.cpp", "const char* g() { return __DATE__; }\n")
        self.settle()
        self.call("g++", "-O1", "-c", "b.cpp", "-o", f"{self.home}/out/first.o")
        began = time.monotonic()
        with concurrent.futures.ThreadPoolExecutor(4) as pool:
            list(pool.map(lambda n: self.call("g++", "-O1", "-c", "b.cpp", "-o", f"{self.home}/out/{n}.o"), range(8)))
        self.assertLess(time.monotonic() - began, 8 * 0.3 + 0.5)
        with open(f"{self.home}/count", encoding="utf-8") as f:
            self.assertEqual(1 + 1 + 8, len(f.readlines()))

    def test_whoever_holds_the_turn_and_stands_still_stops_nobody_for_good(self):
        unit = f"{self.home}/ab/cdef"
        with contextlib.closing(cc.Once(self.home, unit).turn()) as first, mock.patch.object(cc, "WAIT_S", 0.3):
            began = time.monotonic()
            with contextlib.closing(cc.Once(self.home, unit).turn()) as second:
                self.assertTrue(second.waited)
            self.assertLess(0.25, time.monotonic() - began)
            self.assertFalse(first.waited)

    def test_a_folder_of_its_own_counts_only_for_who_asks_for_it(self):
        """-DWHERE="/tmp/this test's folder/data" in a call with several sources: only the one that names WHERE is another object."""
        self.write("a.cpp", '#include "a.h"\nextern const char* where();\nint main() { return A + !where()[0] - 1; }\n')
        self.write("b.cpp", '#include "b.h"\nconst char* where() { return PLACE; }\n')
        self.write("b.h", "#define PLACE WHERE\n")

        def build(at, *more, **env):
            self.settle()
            r = self.call("g++", "-O1", f'-DWHERE="{self.home}/{at}/data"', *more, "a.cpp", "b.cpp", "-o", f"{self.home}/out/x", CC_LOOSE=f"{self.home}/{at}", **env)
            self.assertEqual(0, r.returncode, r.stderr)
            with open(f"{self.home}/out/x", "rb") as f:
                self.assertIn(f"{self.home}/{at}/data\0".encode(), f.read())
            return self.rows()

        both = [("compiled", "a.cpp"), ("compiled", "b.cpp")]
        self.assertEqual(both, build("one"))
        self.assertEqual([("compiled", "b.cpp"), ("taken", "a.cpp")], build("two"))
        self.assertEqual([("taken", "a.cpp"), ("taken", "b.cpp")], build("one"))
        self.assertEqual([("taken", "a.cpp"), ("taken", "b.cpp")], build("two"))
        # a header that begins to ask for it
        self.write("a.h", "#ifdef WHERE\n#define A 1\n#else\n#define A 2\n#endif\n")
        self.assertEqual([("compiled", "a.cpp"), ("taken", "b.cpp")], build("one"))
        self.assertEqual([("compiled", "a.cpp"), ("taken", "b.cpp")], build("two"))
        # the name put together out of two parts
        self.write("a.h", "#define JOIN(a, b) a##b\n#define PUT(x) JOIN(WHE, x)\n#define A (sizeof PUT(RE) > 0)\n#define B2 WHE ## RE\n")
        self.assertEqual([("compiled", "a.cpp"), ("taken", "b.cpp")], build("one"))
        self.assertEqual([("compiled", "a.cpp"), ("taken", "b.cpp")], build("two"))
        # another value that is no folder of the test's, and one that is said twice, always count
        self.write("a.h", "#define A 1\n")
        for more in (["-DN=1"], ["-DN=2"], [f'-DN="{self.home}/three/n"', "-UN"], [f'-DN="{self.home}/three/m"', "-UN"]):
            self.assertEqual(both, build("three", *more))
        self.assertEqual(both, build("four", CC_CACHE=f"{self.home}/cache2"))
        self.settle()
        self.call("g++", "-O1", f'-DWHERE="{self.home}/five/data"', "-c", "a.cpp", "-o", f"{self.home}/out/a.o", CC_CACHE=f"{self.home}/cache2")
        self.assertEqual([("compiled", "a.cpp")], self.rows(), "without CC_LOOSE every option counts")

    def test_the_preprocessor_can_use_a_path_without_spelling_its_name(self):
        for name, source, args in (
            ("paste", "#define JOIN(a,b) a##b\nconst char *f() { return JOIN(WHE,RE); }\n", []),
            ("alias", "const char *f() { return PLACE; }\n", ["-DPLACE=WHERE"]),
            ("debug", "int f() { return 1; }\n", ["-g3"]),
        ):
            with self.subTest(name):
                self.write("b.cpp", source)
                for folder in ("one", "two"):
                    path = f"{self.home}/{folder}"
                    self.expect("compiled", "g++", *args, f'-DWHERE="{path}/data"', "-c", "b.cpp", "-o", "../out/b.o", CC_LOOSE=path)
                    with open("../out/b.o", "rb") as f:
                        self.assertIn(f"{path}/data".encode(), f.read())

    def test_a_generated_header_found_through_an_indirect_query(self):
        self.write("b.cpp", '#define JOIN(a,b) a##b\n#if JOIN(__has_,include)("made.h")\n#error stale\n#endif\nint f() { return 1; }\n')
        args = ("g++", "-c", "b.cpp", "-o", "../out/b.o")
        env = {"CC_LOOSE": f"{self.home}/out"}
        self.expect("compiled", *args, **env)
        self.write("made.h", "")
        result = self.call(*args, **env)
        self.assertNotEqual(0, result.returncode, self.did())
        self.assertIn("stale", result.stderr)

    def test_the_compilers_search_path_can_change_between_suites(self):
        first = f"{self.home}/one"
        second = f"{self.home}/two"
        self.write(f"{first}/a.h", "#define A 1\n")
        self.write(f"{second}/a.h", "#error new search path\n")
        self.write("b.cpp", "#include <a.h>\nint f() { return A; }\n")
        self.program("driver", f'#!/bin/sh\nexec g++ -isystem "$(cat {self.home}/search)" -isystem "{first}" "$@"\n')
        args = ("driver", "-c", "b.cpp", "-o", "../out/b.o")
        env = {"CC_MEMO": f"{self.home}/memo"}
        self.write(f"{self.home}/search", first)
        self.expect("compiled", *args, **env)
        self.write(f"{self.home}/search", second)
        os.mkdir(f"{self.home}/other")
        result = self.call(*args, **env, TMPDIR=f"{self.home}/other")
        self.assertNotEqual(0, result.returncode, self.did())
        self.assertIn("new search path", result.stderr)

    def test_never_more_compilers_than_the_share(self):
        self.program("g++", f'''#!/bin/sh
echo + >> {self.home}/count; sleep 0.05; echo - >> {self.home}/count
for a; do case $last in -o) echo x > "$a" ;; -MF) echo "x: $src" > "$a" ;; esac; case $a in *.cpp) src=$a ;; esac; last=$a; done
''')
        for n in range(12):
            self.write(f"n{n}.cpp", "")
        self.settle()
        with concurrent.futures.ThreadPoolExecutor(4) as pool:
            for r in pool.map(lambda n: self.call("g++", f"n{n}.cpp", f"n{n + 1}.cpp", f"n{n + 2}.cpp", "-o", f"{self.home}/out/n{n}", PIPE_CORES="3"), range(0, 12, 3)):
                self.assertEqual(0, r.returncode, r.stderr)
        now = most = 0
        with open(f"{self.home}/count", encoding="utf-8") as f:
            for line in f:
                now += 1 if line == "+\n" else -1
                most = max(most, now)
        self.assertEqual(3, most)


if __name__ == "__main__":
    unittest.main()
