# SPDX-License-Identifier: MIT
"""New files in the way: the cache against a small compiler written here, which looks for an #include as Microsoft's or GNU's does. It needs
no real compiler, so thousands of files can be planted. Its object is what it read, so one byte of another header is another object."""
import contextlib
import io
import json
import os
import random
import re
import signal
import subprocess
import sys
import tempfile
import time
import unittest
from unittest import mock

import cc

TICK = cc.TICK
LINE = re.compile(r'\s*#\s*(include_next|include|if __has_include_next|if __has_include|else|endif|pragma once)\b\s*\(?(?:"([^"]+)"|<([^>]+)>)?')


class Compiler:
    """stack: "x" is also looked for beside the files that include the one it stands in, the nearest first."""

    def __init__(self, *builtin):
        self.builtin = builtin    # folders of its own, that no option names

    def compile(self, args, stack):
        search = [d for d, _ in cc.folders(args)] + [*self.builtin]
        forced = [args[i + 1] for i, a in enumerate(args) if a == "-include"] + [a[3:] for a in args if a.startswith("/FI")]
        read, out, once = [], [], set()

        def find(name, quoted, way, after):
            if after is None and quoted:
                for f in reversed(way if stack else way[-1:]):
                    p = cc.join(os.path.dirname(f), name)
                    if os.path.isfile(p):
                        return p, None
            for n, d in enumerate(search):
                if (after is None or n > after) and os.path.isfile(f"{d}/{name}"):
                    return f"{d}/{name}", n
            return None, None

        def enter(path, at, way):
            if path not in read:
                read.append(path)
            if path in once:
                return
            if len(way) > 40:
                raise RecursionError(path)
            on = [True]
            with open(path, encoding="utf-8") as f:
                for line in f:
                    m = LINE.match(line)
                    if not m:
                        out.append(f"{path}: {line}" if all(on) else "")
                        continue
                    what, name = m[1], m[2] or m[3]
                    after = at if what.endswith("_next") else None
                    if what.startswith("if"):
                        on.append(find(name, bool(m[2]), [*way, path], after)[0] is not None)
                    elif what == "else":
                        on[-1] = not on[-1]
                    elif what == "endif":
                        on.pop()
                    elif not all(on):
                        continue
                    elif what == "pragma once":
                        once.add(path)
                    else:
                        p, n = find(name, bool(m[2]), [*way, path], after)
                        if not p:
                            raise FileNotFoundError(f"{path}: {name}")
                        enter(p, n, [*way, path])

        source = next(a for a in args if a.endswith(".cpp"))
        for name in forced:
            p, n = (name, None) if os.path.isfile(name) else find(name, True, [source], None)
            if not p:
                raise FileNotFoundError(name)
            enter(p, n, [source])
        enter(source, None, [])
        return "".join(out).encode(), read


class Folder(unittest.TestCase):
    def setUp(self):
        t = tempfile.TemporaryDirectory(prefix="cc-search-")
        self.addCleanup(t.cleanup)
        self.addCleanup(os.chdir, os.getcwd())
        self.home, self.n = t.name, 0
        os.mkdir(f"{self.home}/src")
        os.chdir(f"{self.home}/src")
        self.sdk = f"{self.home}/opt"
        self.compiler = Compiler(f"{self.sdk}/llvm/lib/include")
        env = {"PATH": os.environ["PATH"], "CC_FIXED": self.sdk, "CC_LOG": f"{self.home}/log"}
        for p in (mock.patch.dict(os.environ, env, clear=True), mock.patch.object(cc, "TICK", 0), mock.patch.object(cc, "run", self.run_it)):
            p.start()
            self.addCleanup(p.stop)

    @staticmethod
    def write(path, text):
        os.makedirs(os.path.dirname(path) or ".", exist_ok=True)
        with open(path, "w", encoding="utf-8") as f:
            f.write(text)

    def run_it(self, cmd, *_, **__):
        self.ran += 1
        dep = next(a.partition("-MF")[2] for a in cmd if "-MF" in a)
        obj = next(a[3:] for a in cmd if a.startswith("/Fo"))
        try:
            data, read = self.compiler.compile(cmd, self.stack)
        except FileNotFoundError as e:
            return 1, b"", str(e).encode(), 0.0
        with open(obj, "wb") as f:
            f.write(data)
        with open(dep, "w", encoding="utf-8") as f:
            f.write("x: " + " ".join(read) + "\n")
        return 0, b"", b"", 0.0

    def why(self):
        with open(f"{self.home}/log", encoding="utf-8") as f:
            return f.read().splitlines()[-1]

    def args(self, source, *more, search=(), system=()):
        return [*more, *(f"/I{d}" for d in search), *(f"-imsvc{d}" for d in system), "/clang:-MD", f"/clang:-MF{self.home}/out.d", f"/Fo{self.home}/out.obj", "-c", source]

    def both(self, args, stack=True):
        """(what the cache gives, what the compiler makes, was it taken); None for a unit that does not compile"""
        self.stack, self.ran, self.n = stack, 0, self.n + 1
        try:
            truth = self.compiler.compile(args, stack)[0]
        except FileNotFoundError:
            truth = None
        tmp = f"{self.home}/tmp/{self.n}"
        call = cc.cl_call(f"{os.environ['CC_FIXED']}/bin/clang-cl", args)
        call.stack = stack
        with contextlib.redirect_stdout(io.TextIOWrapper(io.BytesIO())), contextlib.redirect_stderr(io.TextIOWrapper(io.BytesIO())):
            rc = cc.compile_one(call, cc.Cache(f"{self.home}/cache.{stack}", cc.Files(tmp)), tmp, 0.0)
        got = None
        if rc == 0:
            with open(f"{self.home}/out.obj", "rb") as f:
                got = f.read()
        return got, truth, not self.ran

    def taken(self, args, want=True, stack=True):
        got, truth, taken = self.both(args, stack)
        self.assertEqual(truth, got, "the cache gave another object than the compiler")
        self.assertEqual(want, taken, self.why())

    def shadowed(self, args, new, stack=True):
        """A new file: the compiler takes it, so the cache must not give the object of before."""
        before, _, _ = self.both(args, stack)
        self.taken(args, stack=stack)
        self.write(new, f"new {new}\n")
        try:
            got, truth, taken = self.both(args, stack)
        finally:
            os.unlink(new)
        self.assertNotEqual(before, truth, "the new file is not in the compiler's way: this proves nothing")
        self.assertEqual((truth, False), (got, taken), f"{new} was planted and the object from before it was taken")
        self.taken(args, stack=stack)


class OneFileInTheWay(Folder):
    def test_beside_a_header_between(self):
        # a.cpp includes both m1/x.h and m2/x.h, and each of them deep/low.h, which includes "name.h": the way there is another each time
        self.write("a.cpp", '#include "m1/x.h"\n#include "m2/y.h"\n')
        self.write("m1/x.h", '#include "deep/low.h"\n')
        self.write("m2/y.h", '#include "deep/low.h"\n')
        self.write("inc/deep/low.h", '#include "name.h"\n')
        self.write("inc/name.h", "name\n")
        for new in ("m1/name.h", "m2/name.h", "name.h", "inc/deep/name.h"):
            with self.subTest(new):
                self.shadowed(self.args("a.cpp", search=["inc"]), new)

    def test_found_beside_one_and_in_a_folder_from_the_other(self):
        self.write("a.cpp", '#include "m1/x.h"\n#include "m2/y.h"\n')
        for m in ("m1/x.h", "m2/y.h"):
            self.write(m, '#include "low.h"\n')
        self.write("m1/name.h", "of m1\n")
        self.write("inc2/low.h", '#include "name.h"\n')
        self.write("inc3/name.h", "of inc3\n")
        for new in ("m2/name.h", "inc/name.h"):
            with self.subTest(new):
                self.shadowed(self.args("a.cpp", search=["inc", "inc2", "inc3"]), new)

    def test_include_next(self):
        self.write("a.cpp", '#include <name.h>\n')
        self.write("one/name.h", "#include_next <name.h>\nof one\n")
        self.write("three/name.h", "of three\n")
        for stack in (True, False):
            with self.subTest(stack=stack):
                self.shadowed(self.args("a.cpp", search=["one", "two", "three"]), "two/name.h", stack)

    def test_has_include_next(self):
        self.write("a.cpp", '#include <name.h>\n')
        self.write("one/name.h", "#if __has_include_next(<name.h>)\nthere is another\n#else\nthe only one\n#endif\n")
        self.shadowed(self.args("a.cpp", search=["one", "two"]), "two/name.h")

    def test_a_header_of_the_sdk(self):
        self.write("a.cpp", '#include "inc.h"\n#include <big.h>\n')
        self.write("own/inc.h", "ours\n")
        self.write(f"{self.sdk}/xwin/um/big.h", '#include "small.h"\n#include <sys/part.h>\n#include <only.h>\n#if __has_include("extra.h")\nextra\n#endif\n')
        self.write(f"{self.sdk}/xwin/shared/small.h", "small\n")
        self.write(f"{self.sdk}/xwin/shared/sys/part.h", "part\n")
        self.write(f"{self.sdk}/llvm/lib/include/only.h", "the compiler's own\n")
        args = self.args("a.cpp", search=["own"], system=[f"{self.sdk}/xwin/um", f"{self.sdk}/xwin/shared"])
        for new in ("small.h", "own/small.h", "own/sys/part.h", "own/only.h", "own/big.h", "extra.h", "own/extra.h"):
            with self.subTest(new):
                self.shadowed(args, new)

    def test_a_header_that_an_option_names(self):
        self.write("a.cpp", "a\n")
        self.write("one/low.h", "low\n")
        self.write("two/forced.h", "forced\n")
        for option in (["/FIforced.h"], ["-include", "forced.h"]):
            for new in ("forced.h", "one/forced.h"):
                with self.subTest(option=option, new=new):
                    self.shadowed(self.args("a.cpp", *option, search=["one", "two"]), new)

    def test_what_changes_nothing(self):
        self.write("a.cpp", '#include "m/x.h"\n')
        self.write("m/x.h", '#include "low.h"\n')
        self.write("m/low.h", "low\n")
        args = self.args("a.cpp", search=["inc"])
        self.taken(args, False)
        for new in ("inc/low.h", "low.h", "m/other.h", "inc/x.h"):  # m/x.h finds its own neighbour first
            self.write(new, "new\n")
            self.taken(args)


class Odd(Folder):
    """What is not understood is compiled each time, and trouble with the cache is no trouble for the build."""

    def setUp(self):
        super().setUp()
        self.write("a.cpp", '#include "low.h"\n')
        self.write("inc/low.h", "low\n")
        self.a = self.args("a.cpp", search=["first", "inc"])

    def unkept(self, why, args=None, **env):
        with mock.patch.dict(os.environ, env):
            for _ in range(2):
                self.taken(args or self.a, False)
                self.assertIn(why, json.loads(self.why())["unkept"])

    def test_includes_that_are_written_in_an_odd_way(self):
        for text, odd in (('/* x */ #include "low.h"', "odd way"), ('/*\n*/ # include "low.h"', "odd way"), ('%:include "low.h"', "odd way"), ('# /**/ include "low.h"', "odd way"),
                          ('??=include "low.h"', "odd way"), ('#include /**/ "low.h"', "not written out"), ("#include_next LOW", "not written out"), ("#if __has_include(LOW)", "not written out"),
                          ('__asm__(".incbin \\"low.h\\"");', "another way"), ('#pragma include_alias("low.h", "x.h")', "another way"), ('import "low.h";', "another way"),
                          ("a\0b", "no text"), ("%:embed <x>", "odd way"), ("int x = __TIME__;", "time"), ("#embed <x>", "embed")):
            with self.subTest(text):
                self.assertIn(odd, cc.includes(f"int a;\n{text}\n".encode())["odd"])
        for text, names in (('\ufeff#include "low.h"', ['"low.h']), ('x\r#include <low.h>\r', ["<low.h"]), ('#inc\\\nlude \\  \n "low.h"', ['"low.h']), ('\f#\tinclude"low.h"//', ['"low.h']),
                            ('#include_next <low.h>', ["+<low.h"]), ('// x \\\n#include "low.h"', []), ("/* like this:\n   #include ...\n*/", []), ("// see #include", [])):
            with self.subTest(text):
                info = cc.includes(text.encode())
                self.assertEqual((names, ""), (info["names"], info["odd"]))

    def test_has_include_in_a_comment(self):
        for text in ("#endif // __has_include", '/* Use "" because of the\n   __has_include argument (GCC PR 80005).  */', "int n = 1'000; // __has_include, isn't it?",
                     "/* // */ int a; // __has_include(X)", "#ifdef __has_include // __has_include\n#endif", '#if __has_include("x.h") // __has_include\n#endif', 'auto s = "/*"; // __has_include */'):
            with self.subTest(text):
                self.assertEqual("", cc.includes(f"{text}\nint b;\n".encode())["odd"])
        for text in ("/* a */ #if __has_include(LOW)", "/* // */ #if __has_include(LOW)", 'auto s = "/*";\n#if __has_include(LOW)\n#endif // */',
                     "auto c = '\"', d = '/*';\n#if __has_include(LOW)\n// */", 'auto r = R"x(/* " )x";\n#if __has_include(LOW)\n#endif /* */',
                     "int n = 1'0; // '/*'\n#if __has_include(LOW)\n#endif /* */", "#define HAS __has_include // __has_include"):
            with self.subTest(text):
                self.assertIn("not written out", cc.includes(f"{text}\nint b;\n".encode())["odd"])

    def test_an_odd_include_of_a_header_that_another_one_includes_too(self):
        self.write("a.cpp", '#include "m/x.h"\n#include "low.h"\n')
        self.write("m/x.h", '/* */ #include "low.h"\n')
        self.unkept("odd way")

    def test_options(self):
        for more in ("-march=native", "/clang:-mtune=native", "-isysroot", "--sysroot=/x", "/winsysroot/x", "-I-", "-I=x", "-ivfsoverlay", "/vfsoverlay", "-working-directory=x",
                     "/clang:-include", "-DWHEN=__DATE__", "-Wp,-MD,x", "--config=x", "--driver-mode=gcc"):
            with self.subTest(more):
                self.assertIn(more, cc.cl_call("clang-cl", self.args("a.cpp", more)).why)
                self.assertTrue(cc.gnu_calls("g++", [more, "-c", "a.cpp"], "/tmp")[2] or cc.gnu_calls("g++", [more, "-c", "a.cpp"], "/tmp")[0][0].why)
        for more in ("-march=x86-64-v2", "-include", "-isystem", "-iquote", "-idirafter", "-Wall", "-Wpedantic", "-I.", "--param"):
            calls, _, why = cc.gnu_calls("g++", [more, "x", "-c", "a.cpp"] if more in cc.VALUE else [more, "-c", "a.cpp"], "/tmp")
            self.assertEqual(("", ""), (why, calls and calls[0].why), more)
        self.assertEqual([("/", False)], cc.folders(["-I/"]))
        self.assertTrue(cc.gnu_calls("g++", ["a.cpp", "-o"], "/tmp")[2])  # an option without its value: the compiler says so

    def test_the_list_that_cmake_asks_for(self):
        cmake = ["-Iinc", "-MD", "-MT", "x/a.o", "-MF", "x/a.d", "-o", "x/a.o", "-c", "a.cpp"]
        calls, link, why = cc.gnu_calls("g++", cmake, "/tmp/mine")
        self.assertEqual((1, None, ""), (len(calls), link, why))
        c = calls[0]
        self.assertEqual(("", "a.cpp", "x/a.o", "x/a.d", [("inc", False)]), (c.why, c.source, c.obj, c.dep, c.search))
        self.assertEqual(["g++", "-Iinc", "-MT", "x/a.o", "-c", "a.cpp", "-o", "x/a.o", "-MD", "-MF", "x/a.d"], c.cmd)
        self.assertIn("x/a.o", c.unit)       # it stands in the list
        self.assertNotIn("x/a.d", c.unit)
        for args in (["-MD", "-c", "a.cpp"], ["-MD", "-MF", "a.d", "-c", "a.cpp"], ["-MF", "a.d", "-MT", "a.o", "-c", "a.cpp"], ["-MMD", "-MT", "a.o", "-MF", "a.d", "-c", "a.cpp"],
                     ["-MD", "-MT", "a.o", "-MF", "a.d", "a.cpp"], ["-MD", "-MT", "a.o", "-MF", "a.d", "-MP", "-c", "a.cpp"], ["-c", "a.cpp", "-MF"]):
            with self.subTest(args):
                self.assertIn("option -M", cc.gnu_calls("g++", args, "/tmp/mine")[2])

    def test_environment(self):
        for n in cc.ENV_PASS:
            with self.subTest(n):
                self.unkept(f"{n} is set", **{n: "x"})
        self.taken(self.a, False)
        self.taken(self.a)
        os.symlink("src", f"{self.home}/other")
        with mock.patch.dict(os.environ, PWD=f"{self.home}/other"):   # that path gets into the debug information
            self.taken(self.a, False)
        with mock.patch.dict(os.environ, PWD="/"):                    # that one does not: it is another folder
            self.taken(self.a)

    def while_it_runs(self, change):
        """A compile during which this happens. With the real TICK: many systems write a file's time by a clock that is some milliseconds behind,
        so a file of now may look older than the start of the compiler."""
        run = self.run_it

        def slow(*a, **k):
            made = run(*a, **k)
            change()
            return made
        time.sleep(3 * TICK / 1e9)   # what the test wrote is no news
        with mock.patch.object(cc, "TICK", TICK), mock.patch.object(cc, "run", slow):
            self.both(self.a)

    def test_a_file_that_came_while_it_was_compiled(self):
        self.while_it_runs(lambda: self.write("first/low.h", "new\n"))
        self.assertIn("first/low.h came while it was compiled", self.why())
        self.taken(self.a, False)

    def test_a_folder_that_a_link_leads_to(self):
        """A step gets a new folder each time, and works in it through a link that always has the same name."""
        link = f"{self.home}/room"
        for n, (low, taken) in enumerate((("low\n", False), ("low\n", True), ("other\n", False), ("low\n", True))):
            self.write(f"{self.home}/run{n}/a.cpp", '#include "low.h"\n')
            self.write(f"{self.home}/run{n}/inc/low.h", low)
            if n:
                os.unlink(link)
            os.symlink(f"run{n}", link)
            os.chdir(link)
            with mock.patch.dict(os.environ, PWD=link), self.subTest(n):
                self.taken(self.a, taken)
        os.chdir(f"{self.home}/run0")
        with mock.patch.dict(os.environ, PWD=link):   # the link leads to another folder than the one it runs in: so it does not count
            self.taken(self.a, False)

    def test_links_that_others_make_while_it_is_compiled(self):
        """Not only a file's content changes its inode, also a link that another step's folder gets."""
        run = self.run_it

        def slow(*a, **k):
            made = run(*a, **k)
            os.link("inc/low.h", f"{self.home}/link{self.n}")
            return made
        time.sleep(3 * TICK / 1e9)
        with mock.patch.object(cc, "TICK", TICK), mock.patch.object(cc, "run", slow):
            self.unkept("inc/low.h changed while it was compiled")
            with mock.patch.dict(os.environ, CC_LINKED=f"{self.home}/elsewhere:{self.home}/src/in"):
                self.unkept("inc/low.h changed while it was compiled")
            with mock.patch.dict(os.environ, CC_LINKED=f"{self.home}/elsewhere:{self.home}/src"):
                self.taken(self.a, False)
                self.taken(self.a)

        self.write("inc/low.h", "old\n")
        with mock.patch.dict(os.environ, CC_LINKED=f"{self.home}/src"):
            self.while_it_runs(lambda: self.write("inc/low.h", "new\n"))
            self.assertIn("inc/low.h changed while it was compiled", self.why())

    def test_a_file_that_went_after_it_was_asked_for(self):
        self.write("a.cpp", '#if __has_include("maybe.h")\nyes\n#endif\n')
        self.write("inc/maybe.h", "")
        self.while_it_runs(lambda: os.unlink("inc/maybe.h"))
        self.assertIn("inc changed while a __has_include looked into it", self.why())
        self.taken(self.a, False)

    def test_the_same_header_twice_under_pragma_once(self):
        # g++ takes the second for the first, by its bytes, and does not list it
        self.write("a.cpp", '#include "one/low.h"\n#include "inc/low.h"\n')
        self.write("one/low.h", "low\n")
        compile_ = self.compiler.compile
        self.compiler.compile = lambda args, stack: (compile_(args, stack)[0], [p for p in compile_(args, stack)[1] if p != "inc/low.h" or os.stat(p).st_size > 4])
        self.taken(self.a, False, stack=False)
        self.taken(self.a, stack=False)
        self.write("inc/low.h", "low, and more\n")
        self.taken(self.a, False, stack=False)

    def test_two_containers_with_the_same_process_numbers(self):
        names = set()
        replace = os.replace

        def seen(a, b):
            names.add(a)
            replace(a, b)
        with mock.patch.object(os, "getpid", lambda: 7), mock.patch.object(os, "replace", seen):
            for _ in range(2):
                cc.write(f"{self.home}/x", b"x")
        self.assertEqual(2, len(names), names)

    def test_a_cache_that_cannot_be_written(self):
        write = cc.write

        def full(path, data):
            if "/cache" in path:
                raise OSError(28, "No space left on device")
            write(path, data)
        with mock.patch.object(cc, "write", full):
            self.unkept("No space left on device")
        self.taken(self.a, False)
        self.taken(self.a)
        with mock.patch.object(cc.Cache, "results", side_effect=PermissionError(13, "Permission denied")):
            self.taken(self.a, False)
            self.assertIn("Permission denied", self.why())

    def test_a_launcher_that_was_killed_keeps_no_place(self):
        """Also when its compiler still runs for a moment: the step it belongs to is ended, and nobody else may wait for it."""
        os.makedirs(f"{self.home}/tmp/all")
        env = {**os.environ, "PIPE_CORES": "1", "CC_PLACES": f"{self.home}/tmp/all:1", "PYTHONPATH": os.path.dirname(cc.__file__)}
        told = f"{self.home}/pid"
        p = subprocess.Popen([sys.executable, "-c", f"import cc; cc.run(['sh', '-c', 'echo $$ >{told}.new; mv {told}.new {told}; exec sleep 60'], {self.home + '/tmp'!r})"], env=env)
        try:
            end = time.monotonic() + 20
            while not os.path.exists(told) and time.monotonic() < end:
                time.sleep(0.02)
            with mock.patch.dict(os.environ, env):
                self.assertRaises(TimeoutError, self.turn, 0.3)   # taken: this test can fail
                p.kill()
                p.wait()
                self.turn(5)
        finally:
            p.kill()
            p.wait()
            with open(told, encoding="utf-8") as f:
                os.kill(int(f.read()), signal.SIGKILL)

    def turn(self, most):
        end = time.monotonic() + most

        def nap(_):
            if time.monotonic() > end:
                raise TimeoutError
        with mock.patch.object(cc.time, "sleep", nap), cc.Turn(f"{self.home}/tmp"):
            pass

    def kept(self, end):
        (p,) = [os.path.join(b, n) for b, _, ns in os.walk(f"{self.home}/cache.True") for n in ns if n.endswith(end)]
        return p

    def test_damage(self):
        self.taken(self.a, False)
        for end, at in ((".json", 200), (".json", 3), (".o", 5)):
            with self.subTest(end):
                with open(self.kept(end), "r+b") as f:
                    f.seek(at)
                    was = f.read(1)
                    f.seek(at)
                    f.write(b"~" if was != b"~" else b"-")
                self.taken(self.a, False)
                self.assertIn("damaged", self.why())
                self.taken(self.a)
        for end in (".json", ".o"):
            with open(self.kept(end), "wb"):
                pass  # what a power cut leaves of a file
            self.taken(self.a, False)
            self.taken(self.a)

    def test_what_is_left_of_writes_that_were_cut_off(self):
        self.taken(self.a, False)
        old = self.kept(".json")
        for name, days in (("x.o", 2), ("y.o", 0), ("z.json.0f.tmp", 2)):
            p = f"{os.path.dirname(old)}/{name}"
            self.write(p, "x")
            os.utime(p, (time.time() - 86400 * days,) * 2)
        with contextlib.redirect_stdout(io.StringIO()):
            cc.trim(f"{self.home}/cache.True", 1)
        self.assertEqual({"y.o", os.path.basename(old), os.path.basename(old)[:-5] + ".o"}, set(os.listdir(os.path.dirname(old))))
        self.taken(self.a)

    def test_another_cc_py_does_not_believe_what_this_one_kept(self):
        self.taken(self.a, False)
        with mock.patch.object(cc, "own_sha", lambda: "0" * 64):
            self.taken(self.a, False)
        self.taken(self.a)

    def test_the_programs_behind_the_compiler(self):
        for n in ("g++", "cc1plus"):
            self.write(f"{self.home}/bin/{n}", f"{n}\n")
            os.chmod(f"{self.home}/bin/{n}", 0o755)
        said = {"cc1plus": f"{self.home}/bin/cc1plus"}
        unit = lambda: cc.Cache(self.home, cc.Files(f"{self.home}/tmp/parts")).unit(cc.gnu_calls(f"{self.home}/bin/g++", ["-c", "a.cpp"], "/tmp")[0][0])
        os.makedirs(f"{self.home}/tmp/parts")
        looks = b"#include <...> search starts here:\n /x\nEnd of search list.\n"
        with mock.patch.object(cc, "run", lambda cmd, *_, **__: (0, said.get(cmd[1].rpartition("=")[2], "").encode() + b"\n", looks, 0.0)):
            first = unit()
            self.assertEqual(first, unit())
            self.write(f"{self.home}/bin/cc1plus", "another\n")
            self.assertNotEqual(first, unit())


class OutsideTheImage(Folder):
    """g++ and clang++ of a machine: nobody promises that their own folders stay as they are, and another machine has other packages."""

    def setUp(self):
        super().setUp()
        self.usr = [f"{self.home}/usr/{d}" for d in ("c++", "local/include", "include")]
        for d in self.usr:
            os.makedirs(d)
        self.compiler = Compiler(*self.usr)
        self.says = lambda: "ignoring nonexistent directory \"/x\"\n#include \"...\" search starts here:\n#include <...> search starts here:\n" + \
            "".join(f" {d}\n" for d in self.compiler.builtin) + "End of search list.\nCOMPILER_PATH=/x\n"
        self.program = f"{self.home}/bin/g++"
        self.write(self.program, "g++")
        os.chmod(self.program, 0o755)
        del os.environ["CC_FIXED"]
        self.write("a.cpp", '#include <big.h>\n#include "own.h"\n')
        self.write("own.h", "own\n")
        self.write(f"{self.usr[2]}/big.h", "#include <low.h>\n#if __has_include(<maybe.h>)\nmaybe\n#endif\n")
        self.write(f"{self.usr[2]}/low.h", "low\n")

    def run_it(self, cmd, *_, **more):
        if "-E" in cmd:
            self.assertEqual("C", more["LC_ALL"])   # in the words that are looked for
            return 0, b"", self.says().encode(), 0.0
        if "-o" not in cmd:
            return 0, b"", b"", 0.0
        said, self.ran = self.ran, self.ran + 1
        data, read = self.compiler.compile(cmd, self.stack)
        for option, text in (("-o", data), ("-MF", ("x: " + " ".join(read) + "\n").encode())):
            with open(cmd[cmd.index(option) + 1], "wb") as f:
                f.write(text)
        return 0, b"", b"", 0.0

    def both(self, args, stack=False):
        self.stack, self.ran, self.n = stack, 0, self.n + 1
        truth, tmp = self.compiler.compile(args, stack)[0], f"{self.home}/tmp/{self.n}"
        (call,), _, why = cc.gnu_calls(self.program, [*args, "-o", f"{self.home}/out.o"], self.home)
        self.assertEqual(("", ""), (why, call.why))
        with contextlib.redirect_stdout(io.TextIOWrapper(io.BytesIO())), contextlib.redirect_stderr(io.TextIOWrapper(io.BytesIO())):
            self.assertEqual(0, cc.compile_one(call, cc.Cache(f"{self.home}/cache", cc.Files(tmp)), tmp, 0.0))
        with open(f"{self.home}/out.o", "rb") as f:
            return f.read(), truth, not self.ran

    def test_a_package_that_brings_a_header(self):
        for new in (f"{self.usr[1]}/low.h", f"{self.usr[0]}/big.h", f"{self.usr[1]}/maybe.h", f"{self.usr[2]}/maybe.h", f"{self.usr[0]}/own.h"):
            with self.subTest(new[len(self.home):]):
                args = ["-c", "a.cpp"]
                if new.endswith("own.h"):   # found beside the source: not in the way
                    self.both(args, False)
                    self.write(new, "new\n")
                    self.taken(args, stack=False)
                else:
                    self.shadowed(args, new, False)

    def test_another_machine_looks_in_other_folders(self):
        """clang++ takes the headers of the newest g++ there is: an older one's may be there all the same, unchanged."""
        self.taken(["-c", "a.cpp"], False, False)
        self.taken(["-c", "a.cpp"], True, False)
        newer = f"{self.home}/usr/c++16"
        self.write(f"{newer}/big.h", "of the newer one\n")
        self.compiler = Compiler(newer, *self.usr)
        self.taken(["-c", "a.cpp"], False, False)
        self.compiler = Compiler(*self.usr)
        self.taken(["-c", "a.cpp"], True, False)

    def test_a_file_with_options_of_the_machine(self):
        for words in ("Configuration file: {}", "Reading specs from {}"):
            with self.subTest(words):
                said, file = self.says, f"{self.home}/etc/{words[:4]}.cfg"
                self.write(file, "-O1\n")
                self.says = lambda: words.format(file) + "\n" + said()
                self.taken(["-c", "a.cpp"], False, False)
                self.taken(["-c", "a.cpp"], True, False)
                self.write(file, "-O2\n")
                self.taken(["-c", "a.cpp"], False, False)
                self.says = said

    def test_a_compiler_that_does_not_say_where_it_looks(self):
        self.says = lambda: "g++: error\n"
        for _ in range(2):
            self.taken(["-c", "a.cpp"], False, False)
            self.assertIn("does not say where it looks for headers", self.why())

    def test_many(self):
        """Headers at random in the sources and in the machine's own folders, then packages that bring, change and take away some of them."""
        dice, names, changed = random.Random(7), [f"h{n}.h" for n in range(8)], 0
        os.makedirs("inc")
        places = ["", "inc/", *(f"{d}/" for d in self.usr)]

        def text(n):
            low = [dice.choice(('"{}"', "<{}>")).format(x) for x in dice.sample(names[n + 1:], min(len(names) - n - 1, 2))]
            return "".join(f"#if __has_include({x})\n#include {x}\n#else\nno {x[1:-1]}\n#endif\n" for x in low) + f"{dice.random()}\n"
        self.write("a.cpp", "#include <h0.h>\n#include <h1.h>\n")
        for n, name in enumerate(names):
            self.write(f"{self.usr[2]}/{name}", text(n))
        args, before, taken = ["-Iinc", "-c", "a.cpp"], b"", 0
        for k in range(400):
            n = dice.randrange(len(names))
            p = dice.choice(places) + names[n]
            if n < 2 and p.startswith(self.usr[2]):
                pass
            elif os.path.exists(p) and dice.random() < 0.6:
                os.unlink(p)
            else:
                self.write(p, text(n))
            got, truth, was = self.both(args)
            self.assertEqual(truth, got, f"plant {k}, {p}: {'taken' if was else 'compiled'}")
            changed, taken, before = changed + (truth != before), taken + was, truth
        self.assertGreater(changed, 80)
        self.assertGreater(taken, 40)

    def test_what_it_is_asked(self):
        asked = []
        with mock.patch.object(cc, "run", lambda cmd, *_, **__: asked.append(cmd) or (0, b"", self.says().encode(), 0.0)):
            for compiler, args in (("g++", ["-m32", "-Wall", "-c", "a.c"]), ("gcc", ["-nostdinc", "-c", "a.c"]), ("clang++", ["-target", "x", "-stdlib=libc++", "-c", "a.cpp"])):
                files = cc.Files(f"{self.home}/tmp/asked")
                (call,), _, _ = cc.gnu_calls(compiler, args, "/tmp")
                self.assertEqual((self.usr, []), files.own(call, self.program))
                self.assertEqual((self.usr, []), files.own(call, self.program))   # asked once
        self.assertEqual([["g++", "-m32", "-v", "-E", "-x", "c++", "/dev/null"], ["gcc", "-nostdinc", "-v", "-E", "-x", "c", "/dev/null"],
                          ["clang++", "-target", "x", "-stdlib=libc++", "-v", "-E", "-x", "c++", "/dev/null"]], asked)


class ManyFiles(Folder):
    """Trees of headers at random, then files that come, change and go. After each the cache's object is what the compiler makes."""
    TREES, PLANTS = 40, 80

    def tree(self, dice):
        ours, sdk = ["", "m1", "m2", "m2/deep", "inc", "inc/sub", "inc2"], [f"{self.sdk}/xwin/um", f"{self.sdk}/xwin/shared", *self.compiler.builtin]
        names = [f"h{n}.h" for n in range(9)]
        files = {}
        for n, name in enumerate(names):   # a header includes only later ones, so none includes itself, except by include_next
            for d in dice.sample(ours + sdk, dice.choice((1, 1, 2, 3))):
                lines = ["#pragma once\n"] if dice.random() < 0.4 else []
                for low in dice.sample(names[n + 1:], min(len(names) - n - 1, dice.choice((1, 2, 3)))):
                    low = dice.choice(("", "", "", "sub/", "deep/", "../")) + low
                    pair = dice.choice(('"{}"', '"{}"', "<{}>")).format(low)
                    lines.append(dice.choice((f"#include {pair}\n",) * 2 + (f"#if __has_include({pair})\n#include {pair}\n#else\nno {low}\n#endif\n",) * 3))
                if dice.random() < 0.15:
                    lines.append(f"#if __has_include_next(<{name}>)\n#include_next <{name}>\n#endif\n")
                files[os.path.join(d, name)] = "".join(lines)
        for p, text in files.items():
            self.write(p, f"{text}{p}\n")
        near = [p for p in files if not p.startswith("/")][:8]
        self.write("a.cpp", "".join(f'#include "{n}"\n' for n in dice.sample(near, min(4, len(near)))))
        search = dice.sample(["inc", "inc2", "inc/sub", "m1", "."], 3)
        forced = [f"/FI{dice.choice(names)}"] if dice.random() < 0.3 else []
        return names, ours, self.args("a.cpp", *forced, search=search, system=sdk[:2])

    def test_many(self):
        dice, wrong, count = random.Random(33), [], {"trees": 0, "plants": 0, "changed": 0, "needless": 0}
        for t in range(self.TREES * 60):  # many of them do not compile
            if count["trees"] == self.TREES:
                break
            root = f"{self.home}/t{t}"
            os.mkdir(root)
            os.chdir(root)
            self.sdk = f"{root}/opt"
            self.compiler = Compiler(f"{self.sdk}/llvm/lib/include")
            stack = bool(t % 3)
            with mock.patch.dict(os.environ, CC_FIXED=self.sdk):
                names, ours, args = self.tree(dice)
                before, truth, _ = self.both(args, stack)
                if truth is None or not self.both(args, stack)[2]:
                    continue
                count["trees"] += 1
                for k in range(self.PLANTS):
                    p = os.path.join(dice.choice(ours), dice.choice(("", "", "", "sub/", "deep/")) + dice.choice(names))
                    was = None
                    if os.path.exists(p):
                        with open(p, encoding="utf-8") as f:
                            was = f.read()
                    if was is None or dice.random() < 0.5:
                        self.write(p, (was or "") + f"plant {k}\n")
                    else:
                        os.unlink(p)
                    got, truth, taken = self.both(args, stack)
                    count["plants"] += 1
                    count["changed"] += truth != before
                    count["needless"] += truth == before and not taken
                    if got != truth:
                        wrong.append(f"tree {t} plant {k} {p}: {'taken' if taken else 'compiled'}, stack {stack}")
                    before = truth
        self.assertEqual([], wrong[:10], f"{len(wrong)} wrong of {count}")
        self.assertEqual(self.TREES, count["trees"])
        self.assertGreater(count["changed"], count["plants"] // 16)   # the plants are in the way
        self.assertLess(count["needless"], count["plants"] * 3 // 4)


if __name__ == "__main__":
    unittest.main()
