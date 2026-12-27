# SPDX-License-Identifier: MIT
"""Helpers: machines that take steps of a run and may vanish at any time."""
import os
import signal
import subprocess
import textwrap
import time
import types
import unittest
import unittest.mock

from tests.made_up_door import EFFECT, SLOW, Several
from tests import test_shards

import execute
import formats
import graph as graphs
import keys
import work


class Helpers(Several):
    def test_a_helper_takes_what_does_not_fit(self):
        self.slow(4)
        h = self.helper("two")
        self.home_run()
        self.assertEqual({"one", "two"}, {self.where()[s] for s in ("slow1", "slow2")})
        self.assertEqual("two", self.made()[next(s for s, m in self.where().items() if m == "two")]["machine"])
        self.ended(h, "two")   # it leaves with the run
        self.assertEqual((1, 1), (self.ran(1), self.ran(2)))

    def test_a_lab_goes_to_a_helper_first(self):
        """Though there is room here, and with the folder where that machine has the game."""
        self.write("run/lab.sh", f'#!/bin/sh\necho "$KILN_LAB_GAME" >>{self.home}/games\n')
        labs = "".join(f'''
[step.lab{n}]
run = "run/lab.sh {n}"
why = "lab {n}"
kind = "lab"
deps = ["slow1"]
cores = 1
ram_gb = 0.25
''' for n in (1, 2))
        self.slow(2, SLOW.replace("cores = 2", "cores = 1\nram_gb = 0.25") + labs, target='"slow1", "slow2", "lab1", "lab2"')
        h = self.helper("two", KILN_LAB_GAME="/a/game")
        self.home_run(KILN_LAB_GAME="/another")
        self.assertEqual({"slow1": "one", "slow2": "one", "lab1": "two", "lab2": "two"}, {s: m for s, m in self.where().items() if s[:-1] in ("slow", "lab")})
        self.ended(h, "two")
        self.door.another_run()
        self.home_run(KILN_LAB_GAME="/another")   # nobody helps
        self.assertEqual({"one"}, {self.where()[s] for s in ("lab1", "lab2")})
        with open(f"{self.home}/games", encoding="ascii") as f:
            self.assertEqual(["/a/game"] * 2 + ["/another"] * 2, f.read().split())

    def test_a_lab_that_gave_no_answer_is_played_once_more_while_the_others_run(self):
        self.write("run/lab.sh", f'''#!/bin/sh
echo x >>{self.home}/played-$1
[ $1 = 1 ] && [ "$(wc -l <{self.home}/played-1)" = 2 ] && exit 0
echo '{{"verdict": "UNSURE", "message": "the server ended with code 1"}}' >"$PIPE_REPORT"; exit 1
''')
        labs = "".join(f'''
[step.lab{n}]
run = "run/lab.sh {n}"
why = "lab {n}"
kind = "lab"
deps = ["slow1"]
cores = 1
ram_gb = 0.25
''' for n in (1, 2))
        self.slow("$(($1 * $1 * 2 + 1))", SLOW.replace("cores = 2", "cores = 1\nram_gb = 0.25") + labs, target='"slow1", "slow2", "lab1", "lab2"')   # 3 and 9 seconds
        h = self.helper("two")
        self.home_run(want=2)
        self.ended(h, "two")
        self.assertEqual({"lab1": "two", "lab2": "two"}, {s: m for s, m in self.where().items() if s.startswith("lab")}, "the second time too")
        r = self.made()["lab1"]
        self.assertEqual(("PASS", ["UNSURE"], "no answer the first time: the server ended with code 1"),
                         (r["verdict"], [t["verdict"] for t in r["tries"]], r["findings"][0]["message"]))
        self.assertEqual(("UNSURE", 1), (self.made()["lab2"]["verdict"], len(self.made()["lab2"]["tries"])))
        self.assertIn("no answer the first time: the server ended with code 1", self.said("one"))
        self.assertEqual("slow2", [e["step"] for e in self.lines() if e["ev"] == "end"][-1], "they did not wait until it had ended")

    def test_a_helper_that_vanishes(self):
        self.slow(4)
        h = self.helper("two")
        p = self.home_run(wait=False)
        self.until(lambda: self.ran(1) + self.ran(2) == 2, "both slow steps")
        self.kill(h)
        began = time.monotonic()
        self.ended(p, "one")
        self.assertLess(time.monotonic() - began, 20)
        self.assertIn("two no longer helps (silent for", self.said("one"))
        self.assertEqual({"one"}, set(self.where().values()))
        self.assertEqual([], self.made()["slow1"]["tries"] + self.made()["slow2"]["tries"], "a lost helper is not a red try")

    def test_a_step_that_is_lost_on_the_way(self):
        self.slow(3)
        self.door.lose = 1
        h = self.helper("two")
        self.home_run()
        self.assertIn("two does not have slow", self.said("one"))
        self.assertEqual({"one"}, set(self.where().values()))
        self.ended(h, "two")

    def test_the_door_vanishes_and_the_run_ends_alone(self):
        self.slow(4)
        self.helper("two")
        p = self.home_run(wait=False)
        self.until(lambda: self.ran(1) + self.ran(2) == 2, "both slow steps")
        self.door.cut("")
        self.door.cut("two")
        self.ended(p, "one")
        self.assertEqual({"one"}, set(self.where().values()))

    def test_a_helper_ends_itself_when_nobody_speaks(self):
        self.slow(1)
        h = self.helper("two", PIPE_HOME_SILENT_S="3")
        self.ended(h, "two")
        self.assertIn("nothing was heard of the run", self.said("two"))

    def test_a_helper_with_other_files_takes_nothing(self):
        self.slow(3)
        other = f"{self.home}/other"
        subprocess.run(["git", "clone", "-q", self.repo, other], check=True)
        with open(f"{other}/run/slow.sh", "a", encoding="utf-8") as f:
            f.write("# another line\n")
        self.helper("two", cwd=other)
        self.home_run()
        self.assertEqual({"one"}, set(self.where().values()))
        self.assertIn("two does not take slow", self.said("one"))

    def test_a_red_step_on_a_helper_runs_again_here(self):
        self.slow(2)
        self.write("run/slow.sh", f'#!/bin/sh\necho "$$" >>"{self.home}/ran-$1"\nsleep 2\nexit $(($1 - 1))\n')
        self.commit()
        self.helper("two")
        self.home_run(want=1)
        r = self.made()["slow2"]
        self.assertEqual(("FAIL", 1, 2), (r["verdict"], len(r["tries"]), self.ran(2)))
        self.assertEqual("one", r["machine"], "the second try, with the whole repository in view, runs at home")

    def test_what_the_private_file_says_stays_where_it_is(self):
        """A step that signs or delivers may speak of folders, addresses and accounts; its log goes to a rented machine and into the shared store."""
        private = f"{self.home}/of-this-machine/release.toml"
        os.makedirs(os.path.dirname(private))
        with open(private, "w", encoding="utf-8") as f:
            f.write(f'schema = 1\nstate = "{self.home}/kept"\n[kiln]\nremote = "origin"\n[site]\nremote = "ssh://somebody@made-up.invalid/site"\n[host]\nname = "web-one"\n')
        self.slow(0, EFFECT.replace('needs = ["pc"]', 'needs = ["pc"]\nprivate = ["KILN_RELEASE_PRIVATE"]'), '"after"')
        self.write("run/sign.sh", '#!/bin/sh -e\necho "read $KILN_RELEASE_PRIVATE"; grep -E "state|remote|name" "$KILN_RELEASE_PRIVATE"\n[ "$1" ] || echo x >"$PIPE_OUT/signed"\n'
                   'echo \'{"findings": [{"message": "asked ssh://somebody@made-up.invalid/site, and host made-up.invalid did not answer"}]}\' >"$PIPE_REPORT"\n')
        self.write("run/after.sh", "#!/bin/sh\n")
        self.commit()
        self.helper("pc", "all", "--kinds", "effect", "--has", "pc", KILN_RELEASE_PRIVATE=private)
        self.home_run()
        r = self.made()["sign"]
        with open(f"{self.home}/one/store/blob/{r['log'][7:9]}/{r['log'][7:]}", encoding="utf-8") as f:
            said = f.read()
        self.assertIn('read [the private file]\nstate = "[state]"\nremote = "origin"\nremote = "[site.remote]"\nname = "[host.name]"\n', said)
        self.assertEqual("asked [site.remote], and host [the host of site.remote] did not answer", r["findings"][0]["message"])
        told = [n for n, x in self.bucket.objects.items() if b"made-up.invalid" in x or b"web-one" in x or self.home.encode() + b"/kept" in x]
        self.assertEqual([], told, "in the shared store")
        self.assertIn("as it was written: ", self.said("pc"))

    def test_a_red_gate_ends_what_runs_on_a_helper(self):
        self.slow(30, SLOW.replace("slow2", "gate-now").replace("slow.sh 2", "gate.sh").replace('why = "slow 1"', 'why = "slow 1"\nneeds = ["big"]'),
                  '"slow1", "gate-now"')
        self.write("run/gate.sh", f'#!/bin/sh\nwhile ! [ -e "{self.home}/ran-1" ]; do sleep 0.1; done\nexit 1\n')
        self.commit()
        self.helper("two", "all", "--has", "big")
        began = time.monotonic()
        self.home_run(want=1)
        self.assertLess(time.monotonic() - began, 20)
        self.assertEqual("two", self.where()["slow1"])

    def test_a_build_goes_to_a_helper_and_its_result_to_everybody(self):
        self.slow(1, SLOW.replace('kind = "check"', 'kind = "build"\nout = ["said"]'))
        self.write("run/slow.sh", '#!/bin/sh -e\nsleep 2\n"$PIPE_DEP/prog/bin/prog" >"$PIPE_OUT/said"\n')
        self.commit()
        self.helper("two")
        self.home_run()
        self.assertIn("two", self.where().values())
        self.assertLessEqual({"slow1", "slow2"}, {n.split("/")[1] for n in self.bucket.objects if n.startswith("rec/")})

    def test_the_shards_of_a_check_run_split_by_the_times_of_the_run(self):
        """pipe check with a helper that has other times, or none: both machines must come to the same split."""
        self.write("t/P.classes", "Long 60\nMid 30\nSmall 20\nTiny 10\n")
        wait = 'time.sleep(float(open("run/word.txt").read()))\n'
        self.write("run/part.py", textwrap.dedent(test_shards.InARun.SCRIPT).replace("times = ", wait + "times = ", 1), mode=0o755)
        self.write("pipeline/checks/t.toml", textwrap.dedent('''
            schema = 1
            [check.t]
            discover = "t/*.classes"
            run = "run/part.py {path} {shard}"
            why = "the tests of {name}"
            src = ["tools/pipe/shards.py", "tools/pipe/formats.py", "run/word.txt"]
            split = "class"
            shards = 2
            cores = 2
            tier = "full"
            class = "pure"
            owner = "o"
            protects = "p"
            ram_gb = 0.25
            '''))
        self.write("run/word.txt", "0")
        self.commit()
        self.ended(self.start("one", "check", "--full", "--cores", "2", "--ram-gb", "2"), "one")   # the times are known here now
        self.write("run/word.txt", "4")
        self.commit()
        h = self.helper("two", "check:full")
        self.home_run("--full", "--ram-gb", "0.4", command="check")   # room for one of the two here, whatever they were seen to take
        self.ended(h, "two")
        self.assertEqual({"one", "two"}, set(self.where().values()))
        self.assertEqual([["Long"], ["Mid", "Small", "Tiny"]], [sorted(self.made()[f"t/P@{i}of2"]["tests"]["units"]) for i in (1, 2)])
        self.assertEqual(120, self.made()["t/P"]["tests"]["run"])

    def test_steps_that_measure_time_have_a_machine_for_themselves(self):
        """Here and on a helper."""
        small = SLOW.replace("cores = 2", "cores = 1\nram_gb = 0.25")
        timed = "".join(small.split("\n\n")[0].replace("slow1", f"timed{n}").replace("slow.sh 1", f"slow.sh {n}") + '\nclass = "timing"\n' for n in (3, 4, 5, 6))
        self.slow(2, small + timed, target='"slow1", "slow2", "timed3", "timed4", "timed5", "timed6"')
        self.write("run/slow.sh", f'#!/bin/sh -e\ndate +%s.%N >>"{self.home}/span-$1"\nsleep 2\ndate +%s.%N >>"{self.home}/span-$1"\n')
        self.commit()
        h = self.helper("two")
        self.home_run()
        self.ended(h, "two")
        where, spans = {int(s[-1]): m for s, m in self.where().items() if s[:-1] in ("slow", "timed")}, {}
        for n in where:
            with open(f"{self.home}/span-{n}", encoding="ascii") as f:
                spans[n] = [float(x) for x in f.read().split()]
        self.assertEqual({"one", "two"}, {where[n] for n in (3, 4, 5, 6)})
        for n in (3, 4, 5, 6):
            beside = [x for x in where if x != n and where[x] == where[n] and spans[x][0] < spans[n][1] and spans[n][0] < spans[x][1]]
            self.assertEqual([], beside, f"beside step {n} on {where[n]}: {spans}")

    def test_the_helpers_go_on_while_a_red_step_runs_alone_at_home(self):
        self.write("run/red.sh", "#!/bin/sh\nsleep 3\nexit 1\n")
        red = '''
[step.red]
run = "run/red.sh"
why = "red"
kind = "check"
deps = ["prog"]
'''
        one = SLOW.split("\n\n")[0].replace("cores = 2", 'cores = 1\nram_gb = 0.25\nclass = "timing"')
        names = [f"slow{n}" for n in range(1, 7)]
        self.slow(1, red + "\n".join(one.replace("slow1", n).replace("slow.sh 1", f"slow.sh {n[-1]}") for n in names) + "\n", target=", ".join(f'"{n}"' for n in ["red", *names]))
        h = self.helper("two")
        self.home_run(want=1)
        self.ended(h, "two")
        events = [(e["ev"], e["step"], e.get("try")) for e in self.lines() if e["ev"] in ("start", "end")]
        meanwhile = [step for ev, step, _ in events[events.index(("start", "red", 2)) + 1:events.index(("end", "red", None))] if ev == "start"]
        self.assertTrue(meanwhile, events)
        self.assertEqual({"two"}, {self.where()[s] for s in meanwhile})

    def test_a_target_that_only_the_run_knows(self):
        self.assertEqual(4, self.helper("two", "check:changed", connect=False).wait(30))
        self.assertIn("name the checks, or a tier", self.said("two"))

    def test_what_a_change_touches_with_a_helper(self):
        """Both compare with the commit that they are told."""
        self.write("pipeline/checks/t.toml", "schema = 1\n" + "".join(f'''
            [check.t{i}]
            run = "run/slow.sh {i}"
            why = "slow check {i}"
            src = ["run/word.txt"]
            tier = "full"
            cores = 2
            class = "pure"
            owner = "o"
            protects = "p"
            ram_gb = 0.25
            ''' for i in (7, 8)))
        self.write("run/slow.sh", "#!/bin/sh\nsleep 4\n", mode=0o755)
        self.write("run/word.txt", "one")
        self.commit()
        base = self.git("rev-parse", "HEAD")
        self.write("run/word.txt", "two")
        self.commit()
        h = self.helper("two", "check:changed", "--base", base)
        self.home_run(f"--base={base}", command="check")
        self.ended(h, "two")
        self.assertEqual({"t7", "t8"}, set(self.where()))
        self.assertEqual({"one", "two"}, set(self.where().values()))


class Asked(unittest.TestCase):
    """What a machine that signs makes of an order: everything in it comes from a machine that may lie."""
    FILE, OTHER = "ab" * 32, "cd" * 32

    def refused(self, kind="fetch", path="tool.tar", sha=FILE):
        """The answer to an order for a step that needs one file of the step "tool"."""
        steps = {}
        for name, how, more in (("tool", kind, {"out": ("*.tar",), "sha256": self.FILE if kind == "fetch" else ""}), ("use", "effect", {"deps": ("tool",)})):
            steps[name] = graphs.Step(name, name, "steps.toml", how, ("run/x.sh",), "w", **more)
        outputs = [{"path": path, "sha256": sha, "size": 3, "mode": "644"}]
        w = work.Worker.__new__(work.Worker)
        w.steps, w.kinds, w.asked = steps, {"effect"}, []
        w.engine = types.SimpleNamespace(cores=2, ram_gb=2)
        w.shared = types.SimpleNamespace(fetch=lambda blobs: w.asked.append(blobs))   # brings nothing
        why = w._refuse(execute.Task(steps["use"]), {"cores": 1, "ram_gb": 1, "key": "0" * 64,
                                       "deps": {"tool": {"digest": formats.outputs_digest(outputs), "outputs": outputs}}})
        return why, len(w.asked)

    def test_a_download_is_the_one_that_this_machine_names(self):
        self.assertEqual(("the outputs of tool did not get here", 1), self.refused())
        why, asked = self.refused(sha=self.OTHER)
        self.assertIn(f"not the one file with the SHA-256 it names ({self.FILE})", why)
        self.assertEqual(0, asked, "it was fetched all the same")

    def test_a_build_has_the_files_that_it_declares(self):
        self.assertEqual(("the outputs of tool did not get here", 1), self.refused("build", sha=self.OTHER))
        self.assertIn("left an output that its out does not name: tool.exe", self.refused("build", path="tool.exe")[0])

    def test_two_steps_at_once_that_take_other_files_of_the_same_step(self):
        """launcher-deb and launcher-nexus-deb came to a helper within 60 ms, and one was laid out with the files of the other (12-25)."""
        w = work.Worker.__new__(work.Worker)
        w.steps = {"make": graphs.Step("make", "make", "steps.toml", "build", ("run/x.sh",), "w", out=("a/*", "b/*"))}
        for x in "ab":
            w.steps[x] = graphs.Step(x, x, "steps.toml", "pack", ("run/x.sh",), "w", deps=("make",), takes=(("make", (f"{x}/*",)),))
        w.kinds, w.shared = {"pack"}, types.SimpleNamespace(fetch=lambda blobs: True)
        w.engine = types.SimpleNamespace(cores=2, ram_gb=2, tasks={}, tree=None, folders=None, image=lambda s: "", store=types.SimpleNamespace(put_bytes=lambda b: None))
        tasks = {x: execute.Task(w.steps[x]) for x in "ab"}
        with unittest.mock.patch("keys.material", return_value=b"x"):
            for x, t in tasks.items():
                outputs = [{"path": f"{x}/f", "sha256": self.FILE, "size": 3, "mode": "644"}]
                self.assertEqual("", w._refuse(t, {"cores": 1, "ram_gb": 1, "key": keys.key_of(b"x"),
                                                   "deps": {"make": {"digest": formats.outputs_digest(outputs), "outputs": outputs}}}))
        self.assertEqual({"a": ["a/f"], "b": ["b/f"]}, {x: [o["path"] for o in keys.taken(t.step, "make", t.given["make"])] for x, t in tasks.items()})


if __name__ == "__main__":
    unittest.main()
