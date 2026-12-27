# SPDX-License-Identifier: MIT
"""pipe get: a target's results in a folder; one build however many ask; nobody else's file is touched."""
import json
import os
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

import lay
from formats import PipeError
from tests.made_up_door import SeveralMachines

from . import made_up

STEPS = '''
[target.program]
why = "what a lab takes"
steps = ["text", "tool"]

[target.checked]
why = "a build with a check beside it"
steps = ["text", "red"]

[step.text]
run = "run/text.sh"
why = "a text"
kind = "build"
src = ["src/text.txt"]
out = ["share/*.txt"]

[step.tool]
run = "run/tool.sh"
why = "a program"
kind = "build"
src = ["src/tool.sh"]
out = ["bin/*"]

[step.red]
run = "run/red.sh"
why = "never green"
kind = "check"
'''


class FullDisk(unittest.TestCase):
    def test_it_says_which_and_the_next_one_goes_on(self):
        with tempfile.TemporaryDirectory() as home:
            to, blob = f"{home}/to", f"{home}/blob"
            with open(blob, "w", encoding="utf-8") as f:
                f.write("new\n")
            store = mock.Mock(get=lambda sha: blob, try_lock=lambda *_: os.open(blob, os.O_RDONLY))
            results = [{"step": "one", "outputs": [{"path": p, "sha256": "0" * 64, "mode": "644"} for p in ("a", "b/c")]}]
            copy = lay.stores.copy

            def full(src, tmp):
                copy(src, tmp)
                if os.path.exists(f"{to}/a"):  # the first one still had room
                    raise OSError(28, "No space left on device")
            with mock.patch.object(lay.stores, "copy", full), self.assertRaises(PipeError) as e:
                lay.lay(store, results, to, {})
            self.assertEqual("INFRA", e.exception.verdict)
            self.assertIn(f"the disk of {to} is full", str(e.exception))
            self.assertEqual((False, ["a", "b/c"]), (lay.note(to)["done"], lay.note(to)["files"]))
            self.assertEqual((2, 8), lay.lay(store, results, to, {}))
            self.assertEqual((True, [".pipe-get.json", "a", "b"]), (lay.note(to)["done"], sorted(os.listdir(to))))


class Get(made_up.MadeUp):
    def setUp(self):
        super().setUp()
        self.steps(STEPS)
        self.log = f"{self.home}/builds"     # a line for each time the text is made
        self.write("src/text.txt", "one\n")
        self.write("src/tool.sh", "#!/bin/sh\necho tool\n")
        self.write("run/text.sh", f'#!/bin/bash\nset -e\necho x >> {self.log}\nmkdir "$PIPE_OUT/share"\ncp src/text.txt "$PIPE_OUT/share/a.txt"\n'
                                  f'[ ! -e {self.home}/slow ] || sleep 2\n')
        self.write("run/tool.sh", '#!/bin/bash\nset -e\nmkdir "$PIPE_OUT/bin"\ncp src/tool.sh "$PIPE_OUT/bin/tool"\nchmod 755 "$PIPE_OUT/bin/tool"\nln -s tool "$PIPE_OUT/bin/same"\n')
        self.write("run/red.sh", "#!/bin/bash\nexit 1\n")
        self.commit()
        self.to = f"{self.home}/to"

    def read(self, path, to=None):
        with open(f"{to or self.to}/{path}", encoding="utf-8") as f:
            return f.read()

    def builds(self):
        with open(self.log, encoding="utf-8") as f:
            return len(f.read().splitlines())

    def files(self):
        return sorted(os.path.relpath(f"{base}/{n}", self.to) for base, _, names in os.walk(self.to) for n in names)

    def test_out_of_the_store_and_the_callers_own(self):
        self.pipe("get", "program", "--to", self.to, want=0)
        self.assertEqual([".pipe-get.json", "bin/same", "bin/tool", "share/a.txt"], self.files())
        self.assertEqual("tool", os.readlink(f"{self.to}/bin/same"))
        self.assertEqual([0o644, 0o755], [os.stat(f"{self.to}/{p}").st_mode & 0o777 for p in ("share/a.txt", "bin/tool")])
        with open(f"{self.to}/share/a.txt", "a", encoding="utf-8") as f:
            f.write("mine\n")  # the store's own file must not change with it
        runs = len(os.listdir(self.runs))
        said = self.pipe("get", "program@HEAD", "--to", f"{self.home}/second", want=0).stdout
        self.assertEqual("one\n", self.read("share/a.txt", f"{self.home}/second"))
        self.assertEqual(1, self.builds())
        self.assertEqual(runs, len(os.listdir(self.runs)))
        self.assertRegex(said, r"program of [0-9a-f]{12} : 3 files")

    def test_a_commit_and_the_working_tree(self):
        first = self.git("rev-parse", "HEAD")
        self.write("src/text.txt", "two\n")
        self.commit()
        self.write("src/text.txt", "three\n")
        for at, text in ((f"@{first}", "one\n"), ("@HEAD", "two\n"), ("", "three\n"), ("@HEAD~1", "one\n")):
            self.pipe("get", f"program{at}", "--to", self.to, want=0)
            self.assertEqual(text, self.read("share/a.txt"), at)
            said = json.loads(self.read(".pipe-get.json"))
            self.assertEqual((True, at == ""), (said["done"], said["dirty"]))
        self.assertEqual(3, self.builds())
        self.assertIn("the commit nothing is not in", self.pipe("get", "program@nothing", "--to", self.to, want=4).stdout)
        self.assertIn("names no commit", self.pipe("get", "program@", "--to", self.to, want=4).stdout)

    def test_attributes_of_the_commit(self):
        self.write(".gitattributes", "src/text.txt eol=crlf\n")
        self.commit()
        self.write(".gitattributes", "")
        self.commit()
        self.pipe("get", "program@HEAD~1", "--to", self.to, want=0)
        with open(f"{self.to}/share/a.txt", "rb") as f:
            self.assertEqual(b"one\r\n", f.read())

    def test_three_at_once_wait_for_one_build(self):
        open(f"{self.home}/slow", "w").close()
        running = [subprocess.Popen([sys.executable, f"{made_up.PIPE}/pipe", "get", "program@HEAD", "--to", f"{self.home}/to{i}", "--cores", "1"],
                                    cwd=self.repo, env=self.env(), text=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT) for i in range(3)]
        for p in running:
            said, _ = p.communicate(timeout=60)
            self.assertEqual(0, p.returncode, said)
        self.assertEqual(["one\n"] * 3, [self.read("share/a.txt", f"{self.home}/to{i}") for i in range(3)])
        self.assertEqual(1, self.builds())

    def test_what_others_put_there(self):
        os.makedirs(f"{self.to}/share")
        with open(f"{self.to}/share/own.txt", "w", encoding="utf-8") as f:
            f.write("mine")
        self.pipe("get", "program", "--to", self.to, want=0)
        # a file that others share by a link is not written through it, and what the new one no longer has goes
        os.link(f"{self.to}/share/a.txt", f"{self.home}/shared")
        self.write("run/text.sh", '#!/bin/bash\nmkdir "$PIPE_OUT/share"\necho new > "$PIPE_OUT/share/a.txt"\n')
        self.write("run/tool.sh", '#!/bin/bash\nmkdir "$PIPE_OUT/bin"\necho new > "$PIPE_OUT/bin/other"\n')
        self.pipe("get", "program", "--to", self.to, want=0)
        self.assertEqual([".pipe-get.json", "bin/other", "share/a.txt", "share/own.txt"], self.files())
        self.assertEqual(("new\n", "mine"), (self.read("share/a.txt"), self.read("share/own.txt")))
        with open(f"{self.home}/shared", encoding="utf-8") as f:
            self.assertEqual("one\n", f.read())
        # and one that is in the way stays, with everything else
        self.write("run/tool.sh", '#!/bin/bash\nmkdir "$PIPE_OUT/share"\necho new > "$PIPE_OUT/share/own.txt"\n')
        self.steps(STEPS.replace('"bin/*"', '"share/own.txt"'))
        before = {p: self.read(p) for p in self.files()}
        self.assertIn("own.txt is in the way", self.pipe("get", "program", "--to", self.to, want=4).stdout)
        self.assertEqual(before, {p: self.read(p) for p in self.files()})

    def test_a_folder_that_leads_elsewhere(self):
        os.makedirs(f"{self.home}/elsewhere")
        os.makedirs(self.to)
        os.symlink(f"{self.home}/elsewhere", f"{self.to}/bin")
        self.assertIn("bin is in the way", self.pipe("get", "program", "--to", self.to, want=4).stdout)
        self.assertEqual([], os.listdir(f"{self.home}/elsewhere"))

    def test_after_one_that_was_ended_half_way(self):
        self.pipe("get", "program", "--to", self.to, want=0)
        os.unlink(f"{self.to}/share/a.txt")
        with open(f"{self.to}/.pipe-get.tmp", "w", encoding="utf-8") as f:
            f.write("half")
        self.pipe("get", "program", "--to", self.to, want=0)
        self.assertEqual([".pipe-get.json", "bin/same", "bin/tool", "share/a.txt"], self.files())

    def test_only_what_is_built(self):
        self.pipe("get", "checked", "--to", self.to, want=0)  # its check is red and was not asked for
        self.assertEqual([".pipe-get.json", "share/a.txt"], self.files())
        self.assertIn("nothing comes out of red", self.pipe("get", "red", "--to", self.to, want=4).stdout)

    def test_what_stands_on_an_effect(self):
        """An effect is in no store, so nothing above one ever comes out of it whole: the files are the ones that the run just made."""
        self.write("run/given.sh", '#!/bin/bash\necho given > "$PIPE_OUT/given.txt"\n')
        self.write("run/seen.sh", "#!/bin/bash\nexit 0\n")
        self.steps(STEPS + """
[step.given]
run = "run/given.sh"
verify = "run/seen.sh"
why = "what only one machine has"
kind = "effect"
out = ["given.txt"]

[step.upon]
run = "run/upon.sh"
why = "made of it"
kind = "build"
deps = ["given"]
out = ["upon.txt"]
""")
        self.write("run/upon.sh", '#!/bin/bash\ncat "$PIPE_DEP/given/given.txt" > "$PIPE_OUT/upon.txt"\n')
        for _ in range(2):
            self.pipe("get", "upon", "--to", self.to, want=0)
            self.assertEqual("given\n", self.read("upon.txt"))

    def test_a_build_that_fails(self):
        self.pipe("get", "program", "--to", self.to, want=0)
        self.write("run/text.sh", "#!/bin/bash\nexit 1\n")
        r = self.pipe("get", "program", "--to", self.to)
        self.assertIn(r.returncode, (1, 4), r.stdout)
        self.assertIn("was left as it is", r.stdout)
        self.assertEqual("one\n", self.read("share/a.txt"))

    def test_what_is_built_outside_the_image(self):
        r = self.pipe("get", "program", "--to", self.to, want=4, PIPE_SEAL="none")
        self.assertIn("text, tool would be built outside the build image", r.stdout)
        self.assertFalse(os.path.exists(self.to) or os.path.exists(self.log))  # it says so before it builds
        r = self.pipe("get", "program", "--to", self.to, "--unsealed", want=0, PIPE_SEAL="none")
        self.assertIn("NOT FROM THE BUILD IMAGE", r.stdout)
        self.assertTrue(json.loads(self.read(".pipe-get.json"))["unsealed"])
        # also when the store has it already
        self.assertIn("--unsealed", self.pipe("get", "program", "--to", self.to, want=4, PIPE_SEAL="none").stdout)

    def test_two_steps_that_make_the_same_file(self):
        self.write("run/tool.sh", '#!/bin/bash\nmkdir "$PIPE_OUT/share"\necho other > "$PIPE_OUT/share/a.txt"\n')
        self.steps(STEPS.replace('"bin/*"', '"share/a.txt"'))
        self.assertIn("both make share/a.txt, and not the same", self.pipe("get", "program", "--to", self.to, want=4).stdout)

    def test_a_submodule_that_is_not_here(self):
        other = f"{self.home}/other"
        subprocess.run(["git", "clone", "-q", self.repo, other], check=True, capture_output=True)
        self.git("-c", "protocol.file.allow=always", "submodule", "add", "-q", other, "third/x")
        self.steps(STEPS.replace('"src/tool.sh"', '"src/tool.sh", "third/x"'))
        self.commit()
        self.pipe("get", "program@HEAD", "--to", self.to, want=0)
        self.git("submodule", "deinit", "-q", "-f", "third/x")
        self.pipe("get", "program@HEAD", "--to", f"{self.home}/second", want=0)  # the store has it
        self.write("src/text.txt", "two\n")  # the other step runs: this one still does not have to
        self.pipe("get", "program", "--to", self.to, want=0)
        self.assertEqual("two\n", self.read("share/a.txt"))
        self.write("src/tool.sh", "#!/bin/sh\n")
        self.assertIn("tool: third/x is a submodule and not here: git submodule update --init third/x", self.pipe("plan", "program").stdout)
        r = self.pipe("get", "program", "--to", self.to, want=3)
        self.assertIn("third/x is a submodule and not here", r.stdout)


class FromAnotherMachine(SeveralMachines):
    def test_what_the_shared_store_has_is_not_built_again(self):
        self.home_run()
        self.door.cut("")
        self.door.connect("", self.box("two"))
        self.until(lambda: os.path.exists(f"{self.box('two')}/door"), "the door's first word")
        to = f"{self.home}/to"
        self.ended(self.start("two", "get", "prog", "--to", to, "--post", self.box("two"), "--cores", "2", "--ram-gb", "2"), "two")
        self.assertEqual({}, self.where("two"), "nothing was started there")
        self.assertEqual("42\n", subprocess.run([f"{to}/bin/prog"], check=True, capture_output=True, text=True).stdout)
