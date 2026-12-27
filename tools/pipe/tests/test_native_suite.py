# SPDX-License-Identifier: MIT
"""How a native host suite runs (pipeline/run/native-suite.sh, with-compilers.sh, host-compilers.sh), with compilers that only write down what they were asked: what is
compiled again, what a suite sees, and what its end means."""
import os
import re
import shutil

from tests.made_up import KILN, MadeUp

# "compiles" one source and what it includes from its own folder; links objects to a script that prints them
COMPILER = '''#!/bin/bash
[[ $1 == -dumpversion ]] && { echo @VERSION@; exit; }
[[ $1 == -print-prog-name=* ]] && { echo "${1#*=}"; exit; }
[[ " $* " == *" -E "* ]] && { printf '%s\\n' '#include <...> search starts here:' ' @HOME@/usr' 'End of search list.' >&2; exit; }
now() { flock @HOME@/count.lock bash -c 'n=$(($(cat "$0" 2>/dev/null || echo 0) + $1)); echo $n >"$0"; [ $1 = -1 ] || echo $n >>"$0.all"' @HOME@/count "$1"; }
for a; do
  case $last in -o) out=$a ;; -MF) dep=$a ;; esac
  case $a in *.cpp) src=$a; srcs+=("$a") ;; *.o) objs+=("$a") ;; -c) only=1 ;; esac
  last=$a
done
if [[ -z $only && -n $src ]]; then   # the whole in one call, as it is without the launcher
  for s in "${srcs[@]}"; do "$0" -c "$s" -o "$out.${s##*/}.o" -MF "$out.d"; objs+=("$out.${s##*/}.o"); done
fi
[[ -n $only ]] || { { echo '#!/bin/sh'; cat "${objs[@]}"; } >"$out"; chmod +x "$out"; exit; }
echo "$src" >>@HOME@/compiled
now 1; sleep 0.2
header=${src%/*}/a.h
{ echo "echo 'made from $src in $PWD'"; cat "$src" "$header"; } | grep -v '^#' >"$out"
echo "$out: $src $header" >"$dep"
now -1
'''
SUITE = '''#!/usr/bin/env bash
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
echo "in $here, out $KILN_OUT, $(find "$KILN_OUT/" | wc -l), $ASAN_OPTIONS, $CC"
mkdir "$KILN_OUT/x"
"${CXX:-old}" -g "$here/%s.cpp" "$here/more.cpp" -o "$KILN_OUT/x/prog"
"$KILN_OUT/x/prog"
'''
ENTRY = '''schema = 1
[check.native-suites]
discover = "native/**/*_test.sh"
name     = "path"
run      = "pipeline/run/native-suite.sh {path}"
src      = ["native/**", "pipeline/run/host-compilers.sh", "tools/pipe/cc.py"]
needs    = ["g++-16"]
env      = ["KILN_PLAIN_COMPILERS"]
cache    = ["cc-tests"]
cores    = 2
ram_gb   = 0.25
limit_s  = 50
tier     = "full"
class    = "pure"
owner    = "o"
protects = "p"
why      = "native suite {name}"
'''


class NativeSuites(MadeUp):
    def setUp(self):
        super().setUp()
        self.steps("")
        for p in ("pipeline/run/native-suite.sh", "pipeline/run/host-compilers.sh", "tools/pipe/cc.py"):
            os.makedirs(os.path.dirname(f"{self.repo}/{p}"), exist_ok=True)
            shutil.copy2(f"{KILN}/{p}", f"{self.repo}/{p}")
        # a name of its own: the suites of two tests that run at once would share a room's name
        self.unit = "t" + re.sub(r"\W", "", os.path.basename(self.home))
        self.entry = f"s-{self.unit[-8:]}"
        self.write("pipeline/checks/native.toml", ENTRY.replace("native-suites", self.entry))
        self.addCleanup(self.tidy)
        self.suite("a")
        for f in ("a.cpp", "b.cpp", "more.cpp"):
            self.write(f"native/{self.unit}/{f}", '#include "a.h"\necho one\n')
        self.write(f"native/{self.unit}/a.h", "echo header\n")
        self.bin = f"{self.home}/bin"
        for name, version in (("g++", 13), ("gcc", 13), ("g++-16", 16), ("gcc-16", 16), ("clang++", 19)):
            self.program(name, COMPILER.replace("@HOME@", self.home).replace("@VERSION@", str(version)))
        self.commit("first")

    def tidy(self):
        rooms = f"/tmp/kiln-suites-{os.getuid()}"
        for n in os.listdir(rooms) if os.path.isdir(rooms) else ():
            if n.startswith((f"native.{self.unit}.", f"of.{self.entry}.")):
                shutil.rmtree(f"{rooms}/{n}")

    def program(self, name, text):
        os.makedirs(self.bin, exist_ok=True)
        with open(f"{self.bin}/{name}", "w", encoding="utf-8") as f:
            f.write(text)
        os.chmod(f"{self.bin}/{name}", 0o755)

    def suite(self, name, text=None):
        self.write(f"native/{self.unit}/{name}_test.sh", text or SUITE % name)

    def check(self, want=0, *args, **env):
        """Runs the suites; the sources that were compiled for it."""
        r = self.pipe("check", self.entry, *args, want=want, **{"PATH": f"{self.bin}:{os.environ['PATH']}", **env})
        try:
            with open(f"{self.home}/compiled", encoding="utf-8") as f:
                made = sorted(os.path.basename(x.strip()) for x in f)
            os.unlink(f"{self.home}/compiled")
        except FileNotFoundError:
            made = []
        return made, r.stdout

    def step(self, name="a"):
        return f"{self.entry}/native/{self.unit}/{name}_test.sh"

    def said(self, name="a"):
        return self.pipe("log", self.step(name), want=0).stdout

    def test_the_second_run_compiles_only_what_changed(self):
        self.suite("b")
        made, _ = self.check()
        self.assertEqual(["a.cpp", "b.cpp", "more.cpp"], made, "two suites, and the source that both have is compiled once")
        first = self.said()
        rooms = f"/tmp/kiln-suites-{os.getuid()}"
        room, src = f"{rooms}/native.{self.unit}.a_test.sh.1", re.search(rf"in ({rooms}/of\.{self.entry}\.\d/src)/native/{self.unit}, ", first)[1]
        self.assertIn(f"in {src}/native/{self.unit}, out {room}/out, 1, detect_leaks=0, gcc\n", first)
        self.assertIn(f"made from {src}/native/{self.unit}/a.cpp in {src}\n", first)
        self.assertEqual(["lock"], os.listdir(room))
        did = [self.result(self.step(n))["facts"]["compiler"] for n in "ab"]
        self.assertEqual([1, 3], [sum(d[k] for d in did) for k in ("taken", "compiled")])
        made, _ = self.check()
        self.assertEqual(([], first), (made, self.said()))
        self.assertEqual(2, self.result(self.step())["facts"]["compiler"]["taken"])
        self.write(f"native/{self.unit}/b.cpp", '#include "a.h"\necho two\n')
        self.assertEqual(["b.cpp"], self.check()[0])
        self.assertIn("two", self.said("b"))
        self.write(f"native/{self.unit}/a.h", "echo another\n")
        self.assertEqual(3, len(self.check()[0]))
        self.assertIn("another", self.said())
        self.assertEqual(4, len(self.check(KILN_PLAIN_COMPILERS="1")[0]), "without the launcher every call compiles")
        self.assertEqual(0, self.result(self.step())["facts"]["compiler"]["compiled"])

    def test_the_wrapper_keeps_explicit_debug_levels_in_order(self):
        self.program("g++-16", '#!/bin/sh\nif [ "$1" = -dumpversion ]; then echo 16; else echo "options $*"; fi\n')
        self.suite("a", 'g++ -g -O1 -g3\ng++ -g2 -g -g0\n')
        self.check(KILN_PLAIN_COMPILERS="1")
        self.assertIn("options -g1 -O1 -g3\noptions -g2 -g1 -g0\n", self.said())

    def test_a_define_with_the_suites_own_folder(self):
        """$KILN_OUT in an option: the sources that never ask for it are still compiled once for all."""
        text = (SUITE % "a").replace("-g ", '-g -DDATA="\\"$KILN_OUT/data\\"" ')
        self.suite("a", text)
        self.suite("b", text)
        self.write(f"native/{self.unit}/a.cpp", '#include "a.h"\necho DATA\n')
        self.assertEqual(["a.cpp", "a.cpp", "more.cpp"], self.check()[0])

    def test_a_suite_may_change_what_it_copies_and_not_the_sources(self):
        self.write(f"native/{self.unit}/data/a/x.json", "1\n")
        self.suite("a", f'set -e\ncp -r native/{self.unit}/data "$KILN_OUT/data"\necho 2 >"$KILN_OUT/data/a/x.json"\ntouch "$KILN_OUT/data/a/new"\n'
                        f'cat native/{self.unit}/data/a/x.json\nif echo 3 >native/{self.unit}/data/a/x.json; then exit 5; fi\n'
                        f'if touch native/{self.unit}/data/a/new; then exit 6; fi\nif cp gone here; then exit 7; fi\necho "all of it"\n')
        self.check()
        self.assertIn("all of it", self.said())

    def test_what_its_end_means(self):
        self.suite("a", "#!/bin/bash\necho 'SKIP the signatures: no copy of the game here'\necho SKIP: more\necho done\n")
        self.suite("b", "#!/bin/bash\necho no graphics chip here\necho\nexit 77\n")
        out = self.check()[1]
        self.assertIn(f"ran no test: {self.step('b')} (skipped itself: no graphics chip here)", out)
        self.assertIn(f"\n1 left something out: {self.step()} (the signatures: no copy of the game here", out)
        self.assertRegex(out, r"\nPASS  native suite \S+/a_test.sh \(left out: the signatures: no copy of the game here and 1 more: pipe log")
        self.assertEqual(["the signatures: no copy of the game here", "more"], self.result(self.step())["facts"]["left_out"])
        self.assertEqual((0, 1), tuple(self.result(self.step("b"))["tests"][k] for k in ("run", "skipped")))
        self.suite("a", "#!/bin/bash\necho SKIP it all\necho 'FAILED: 1 != 2'\nexit 7\n")
        out = self.check(1)[1]
        self.assertIn("exit 7: FAILED: 1 != 2", out)
        self.assertNotIn("left something out", out)

    def test_the_words_for_a_part_left_out(self):
        out = ["cases: SKIP the graph: none given", "code_clone: SKIP the footer: no copy", "SKIPPED, not tested here: a case about memory",
               "hover sigdb: no client exe: skipped", "view sigdb: 12 passed; no client exe, resolve checks skipped", "sight: skipped, no capstone here",
               "NOTE no exe here for client 1: skipped", "glow: spirv-val not on PATH (skipped validator step)", "(no screenshot tool: skipped)",
               "style: no TTF found: the atlas part is skipped", "note: not checked, no copy here: 1", "tags: DIR not set, the game's own data is not checked",
               "note: no ajv found; the schema check was not run", "3 passed, 0 failed, 10 skipped"]
        kept = ["PASS the nearest node wins; node 0 is skipped", "ok the writer: skipped", "-- 18: skipped puts", "FAIL the row is not checked",
                "[ OK ] one is skipped", "fold: 3 sets (2 observations with skipped writes), the same trace", "all 12 checks passed", "0 skipped", "3 passed, 0 failed, 0 skipped"]
        self.suite("a", "#!/bin/bash\ncat <<'END'\n" + "\n".join(out + kept) + "\nEND\n")
        self.check()
        self.assertEqual(out, [x if x in out else "SKIP" + x for x in self.result(self.step())["facts"]["left_out"]])

    def test_another_test_that_compiles(self):
        """with-compilers.sh: the test's own report and its end stay as they are, and what the compilers did is added."""
        shutil.copy2(f"{KILN}/pipeline/run/with-compilers.sh", f"{self.repo}/pipeline/run/with-compilers.sh")
        self.write("pipeline/checks/native.toml", ENTRY.replace("native-suites", self.entry).replace('"native/**",', '"native/**", "pipeline/run/with-compilers.sh",', 1)
                   .replace("native-suite.sh {path}", "with-compilers.sh bash {path}"))
        text = f"""cd native/{self.unit} && "$CXX" ./a.cpp ./more.cpp -o "$TMPDIR/prog" && "$TMPDIR/prog" || exit\n"""
        self.suite("a", text + """echo '{"tests": {"run": 3}, "facts": {"seen": 1}}' >"$PIPE_REPORT"\n""")
        self.suite("b", text + "echo no report from me\nexit 5\n")
        for want in (["a.cpp", "more.cpp"], []):   # both tests have the same sources
            made, out = self.check(1, "--keep-going")
            r = self.result(self.step())
            self.assertEqual(("PASS", 3, 1), (r["verdict"], r["tests"]["run"], r["facts"]["seen"]))
            self.assertEqual((want, 2), (made, sum(r["facts"]["compiler"][k] for k in ("compiled", "taken"))))
            self.assertEqual("FAIL", self.result(self.step("b"))["verdict"])
            self.write(f"native/{self.unit}/other.txt", "the same sources, a new run\n")

    def test_a_source_that_does_not_compile(self):
        self.program("g++-16", '#!/bin/sh\n[ "$1" = -dumpversion ] && echo 16 && exit\necho "a.cpp:1: error: no such thing" >&2\nexit 1\n')
        self.assertIn("error: no such thing", self.check(1)[1])

    def test_a_machine_without_such_a_compiler(self):
        os.unlink(f"{self.bin}/g++-16")
        if not shutil.which("g++-16"):
            self.assertIn("this machine does not offer g++-16", self.check(3)[1])
        self.program("gcc-16", '#!/bin/sh\necho 14\n')
        if not shutil.which("g++-15"):   # and one that was promised without being there
            out = self.check(1, "--has", "g++-16", PATH=f"{self.bin}:{self.tools()}")[1]
            self.assertIn("of version 15 or newer is on the PATH: install g++-16", self.said() + out)

    def tools(self):
        """The programs a suite needs, without this machine's own compilers."""
        plain = f"{self.home}/plain"
        os.makedirs(plain)
        for n in ("bash", "sh", "python3", "git", "env", "cat", "flock", "mkdir", "find", "tee", "rm", "ln", "tr", "uname", "chmod", "realpath"):
            os.symlink(shutil.which(n), f"{plain}/{n}")
        return plain

    def test_never_more_compilers_than_cores(self):
        """The engine promises a quarter more cores than there are, since not every step uses its own all the time. These would."""
        for n in "abcdefgh":   # sources of its own for each: the same ones would be compiled once for all
            self.suite(n, (SUITE % n).replace("more.cpp", f"more_{n}.cpp"))
            for f in (n, f"more_{n}"):
                self.write(f"native/{self.unit}/{f}.cpp", f'#include "a.h"\necho {n}\n')
        self.check(0, "--cores", "8")
        with open(f"{self.home}/count.all", encoding="utf-8") as f:
            self.assertIn(max(map(int, f)), (6, 7, 8))

    def test_two_runs_at_once(self):
        self.suite("a", SUITE % "a" + f'echo "$CC_PLACES" >>"{self.home}/limits"\ntouch "{self.home}/in.$(basename "$(dirname "$KILN_OUT")")"\n'
                                      f'for i in $(seq 200); do [ $(ls {self.home}/in.* | wc -l) = 2 ] && exit; sleep 0.05; done; exit 1\n')
        self.write("docs/x.md", "1")
        import concurrent.futures
        with concurrent.futures.ThreadPoolExecutor(2) as pool:
            for _, out in pool.map(lambda k: self.check(0, **k), ({}, {"PIPE_STORE": f"{self.home}/store2", "PIPE_RUNS": f"{self.home}/runs2"})):
                self.assertIn("GREEN", out)
        self.assertEqual([1, 2], sorted(int(n.rpartition(".")[2]) for n in os.listdir(self.home) if n.startswith("in.")))
        with open(f"{self.home}/limits", encoding="utf-8") as f:
            self.assertEqual(2, len(set(f)), "each run has its own share of the machine, so neither takes the other's places")
