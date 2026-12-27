# SPDX-License-Identifier: MIT
"""The engine itself, as a person starts it, with build steps in the build image. Skipped, and says so, on a machine without the image."""
import os
import shutil
import subprocess
import sys
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
PIPE = os.path.normpath(f"{HERE}/../../../tools/pipe")
sys.path[:0] = [p for p in (HERE, PIPE) if p not in sys.path]
import execute  # noqa: E402
import seal  # noqa: E402
import test_seal as seal_tests  # noqa: E402


class Joined(seal_tests.Sealed):
    def setUp(self):
        super().setUp()
        if not hasattr(execute.Engine, "_runner"):
            self.skipTest("the engine does not start its steps through the seal yet")
        sys.path.insert(1, os.path.join(PIPE, "tests"))
        import made_up
        self.m = made_up.MadeUp()
        self.m.setUp()
        self.addCleanup(self.m.doCleanups)
        os.makedirs(f"{self.m.store}/image")  # the image was read whole once already, for SEAL: 10 s that a new store would take again
        shutil.copy(seal.images().STORE / f"{seal_tests.SEAL.image.removeprefix('sha256:')}.json", f"{self.m.store}/image")
        self.m.steps("""
            [step.lib]
            run = "make.sh"
            src = ["a.cpp"]
            out = ["a.o"]
            kind = "build"
            ram_gb = 1
            why = "a library"
            [target.all]
            why = "all"
            steps = ["lib"]
            """)
        self.m.write("make.sh", """
            #!/bin/bash
            clang-cl --target=x86_64-pc-windows-msvc /nologo /c /Fo$PIPE_OUT/a.o a.cpp
            """)
        self.m.write("a.cpp", "#include \"a.h\"\nint a() { return A; }\n")
        self.m.write("a.h", "#define A 1\n")

    def pipe(self, want, *args, **env):
        return self.m.pipe("run", "all", *args, want=want, timeout=120, **{"PIPE_SEAL": "auto", **env}).stdout

    def test_a_forgotten_input_is_broken_and_named_and_a_good_result_counts_everywhere(self):
        self.m.commit()
        said = self.pipe(4)
        self.assertIn("it reads what its src does not name: a.h", said)
        r = self.m.result("lib")
        self.assertEqual(("BROKEN", "docker", seal_tests.SEAL.digest), (r["verdict"], r["seal"], r["image"]))
        text = self.m.repo + "/pipeline/steps.toml"
        with open(text, encoding="utf-8") as f:
            steps = f.read()
        self.m.write("pipeline/steps.toml", steps.replace('["a.cpp"]', '["a.cpp", "a.h"]'))
        self.m.commit()
        self.pipe(0)
        r = self.m.result("lib")
        self.assertEqual(("PASS", "docker", None), (r["verdict"], r["seal"], r["reused_from"]))
        self.assertEqual(seal_tests.SEAL.versions, r["facts"]["tools"])
        self.pipe(0, PIPE_MACHINE="another")
        self.assertEqual("box", self.m.result("lib")["reused_from"]["machine"])

    def one(self, script, more=""):
        """One build step that runs this script, and whatever other steps are given."""
        self.m.steps("""
            [step.lib]
            run = "make.sh"
            out = ["o"]
            kind = "build"
            cache = ["obj"]
            why = "a file"
            """ + more + """
            [target.all]
            why = "all"
            steps = ["lib"]
            """)
        self.m.write("make.sh", "#!/bin/bash\n" + script)
        self.m.commit()

    def test_a_step_cannot_write_into_an_input_that_others_share_even_if_it_puts_the_time_back(self):
        self.one("""cp $PIPE_IN/game/data $PIPE_OUT/o\n""", """
            deps = ["spoil"]
            src = ["game:data", "a.h"]
            [input.game]
            why = "a folder"
            [step.spoil]
            run = "spoil.sh"
            src = ["game:data", "a.h"]
            out = ["said"]
            kind = "build"
            why = "writes where it must not"
            """)
        self.m.write("spoil.sh", """
            #!/bin/bash
            for f in $PIPE_IN/game/data $PIPE_SRC/a.h; do
              was=$(stat -c %y $f); chmod u+w $f; printf X | dd of=$f conv=notrunc status=none; touch -d "$was" $f; chmod 444 $f
            done 2>$PIPE_OUT/said
            true
            """)
        self.m.commit()
        game = f"{self.m.runs}-game"
        os.makedirs(game)
        self.addCleanup(lambda: execute.make_away(game))
        with open(f"{game}/data", "w", encoding="ascii") as f:
            f.write("as it was\n")
        self.pipe(0, "--input", f"game={game}")
        self.assertEqual(("PASS", "PASS"), (self.m.result("spoil")["verdict"], self.m.result("lib")["verdict"]))
        with open(f"{self.m.store}/blob/{(sha := self.m.result('lib')['outputs'][0]['sha256'])[:2]}/{sha}", encoding="ascii") as f:
            self.assertEqual("as it was\n", f.read())

    def test_the_next_engine_ends_what_a_killed_one_left_and_goes_on(self):
        marker = f"98765{int.from_bytes(os.urandom(3))}"
        self.addCleanup(lambda: self.assertEqual([], seal_tests.processes(marker), "a process is left"))
        # the first time it waits for ever, the next time its cache says that it had begun
        self.one(f"[ -e $PIPE_CACHE/obj/begun ] && exec touch $PIPE_OUT/o\ntouch $PIPE_CACHE/obj/begun\nsetsid sleep {marker} &\nsleep 40\n")
        p = subprocess.Popen([sys.executable, f"{PIPE}/pipe", "run", "all"], cwd=self.m.repo, env=self.m.env(PIPE_SEAL="auto"),
                             stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        self.addCleanup(p.wait)
        self.addCleanup(p.kill)
        self.assertTrue(seal_tests.wait(lambda: seal_tests.processes(marker)), "the step never started")
        (box,) = [x for x in seal_tests.containers("lib") if marker in subprocess.run(["docker", "top", x], capture_output=True, text=True).stdout]
        run = subprocess.run(["docker", "inspect", "--format", '{{index .Config.Labels "kiln.run"}}', box], check=True, capture_output=True, text=True).stdout.strip()
        self.assertTrue(run)
        self.addCleanup(seal_tests.sweep, run, "kiln.run")
        seal_tests.stubborn(run, marker + "1")
        p.kill()
        p.wait()
        self.pipe(0)
        self.assertEqual([], seal_tests.containers(run, "kiln.run"))
        self.assertEqual([], seal_tests.processes(marker))
        self.assertEqual(1, len([n for n in os.listdir(self.m.runs) if n != ".lock"]), "it began a new run")

    def test_a_sealed_step_and_an_unsealed_one_share_no_object_cache(self):
        self.one("echo >>$PIPE_CACHE/obj/x; cp $PIPE_CACHE/obj/x $PIPE_OUT/o\n")
        for how in ("none", "auto"):
            self.pipe(0, PIPE_SEAL=how)
            r = self.m.result("lib")
            self.assertEqual((1, None), (r["outputs"][0]["size"], r["reused_from"]), f"PIPE_SEAL={how} got the other's cache, or its result")
        self.assertEqual("docker", r["seal"])
        self.assertEqual(2, len([x for x in os.scandir(f"{self.m.store}/cache/obj") if x.is_dir()]))   # beside each: when it was used last

    def test_nothing_is_kept_of_a_step_that_ended_before_its_helpers(self):
        self.one("echo half >$PIPE_OUT/o; (sleep 30; echo whole >$PIPE_OUT/o) & exit 0\n")
        self.assertIn("so an output may be half written: let the script wait for them", self.pipe(4))
        self.assertEqual("BROKEN", self.m.result("lib")["verdict"])


if __name__ == "__main__":
    unittest.main()
