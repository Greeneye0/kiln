# SPDX-License-Identifier: MIT
"""The step files: every rule of README.md with a file that breaks it, and the message it must give."""
import textwrap
import types
import unittest

from tests.made_up import PIPE  # noqa: F401  (puts tools/pipe on the path)
import graph
from formats import PipeError

TREE = {"run/a.sh": "100755", "run/plain.sh": "100644", "src/x.cpp": "100644", "src/deep/y.cpp": "100644", "docs/z.md": "100644",
        "t/one/A.Tests.csproj": "100644", "t/two/B.Tests.csproj": "100644", "t/two/checks.toml": "100644"}
OK = '[step.a]\nrun = "run/a.sh"\nwhy = "a"\nkind = "build"\n'


def load(steps, inputs=None, checks="", settings='unnamed_paths = "off"', tree=TREE, read=None):
    texts = {"pipeline/steps.toml": f"schema = 1\n[settings]\n{settings}\n" + textwrap.dedent(steps)}
    if checks:
        texts["pipeline/checks/x.toml"] = "schema = 1\n" + textwrap.dedent(checks)
    return graph.expand(graph.parse(texts), tree, inputs or {}, read)


class Rules(unittest.TestCase):
    def refused(self, needle, steps, **kw):
        with self.assertRaises(PipeError) as e:
            load(steps, **kw)
        self.assertIn(needle, str(e.exception))
        self.assertEqual("BROKEN", e.exception.verdict)

    def test_a_good_file(self):
        g = load(OK + 'src = ["src/**", "!src/deep/**"]\n[target.all]\nwhy = "all"\nsteps = ["a"]\n')
        s = g.steps["a"]
        self.assertEqual(("run/a.sh", "src/x.cpp"), s.src)
        self.assertEqual((1, 2, 3600, 10), (s.cores, s.ram_gb, s.limit_s, s.est_s))
        self.assertEqual(["a"], [x.name for x in g.wanted("all")])

    def test_a_step_that_only_some_releases_have(self):
        text = """
            [input.release]
            why = "the folder"
            [stage.all]
            why = "all"
            steps = ["zip", "rpm", "shop"]
            files = ["release/a-{version}.zip", "release/shop/a-{version}.zip"]
            [target.all]
            why = "all"
            steps = ["zip", "rpm", "shop", "look"]
            [step.zip]
            run = "run/a.sh"
            why = "the zip"
            kind = "pack"
            out = ["release/a-*.zip"]
            [step.rpm]
            like = "zip"
            only = ["stable"]
            out = ["release/*.rpm"]
            [step.shop]
            like = "zip"
            only = ["stable", "dev"]
            src = ["src/x.cpp"]
            out = ["release/shop/*.zip"]
            [check.look]
            run = "run/a.sh"
            why = "looks"
            deps = ["zip", "rpm", "shop:release/shop/*", "stage:all"]
            """
        d = graph.parse({"pipeline/steps.toml": 'schema = 1\n[settings]\nunnamed_paths = "off"\n' + textwrap.dedent(text)})
        tree = {**TREE, "src/deep/y.cpp": "100644"}
        for version, there, files in (("1.0.0", ["look", "rpm", "shop", "zip"], 2), ("1.0.0-dev.3", ["look", "shop", "zip"], 2), ("1.0.0-beta.3", ["look", "zip"], 1)):
            with self.subTest(version):
                one = graph.only_for(d, version)
                g = graph.expand(one, tree, {})
                self.assertEqual(there, sorted(g.steps))
                self.assertEqual(there, sorted(g.targets["all"][1]))
                self.assertEqual([x for x in ("zip", "rpm", "shop") if x in there], list(g.steps["look"].deps))
                made = graph.makes(one, "all")["all"]
                self.assertEqual(([x for x in ("zip", "rpm", "shop") if x in there], files), (made["steps"], len(made["files"])))
                self.assertNotIn("src/x.cpp", g.unnamed)
        with self.assertRaisesRegex(PipeError, "shop: the release that this commit is made for has no such step"):
            g.wanted("shop")
        with self.assertRaisesRegex(PipeError, r"1.0.0-beta.1 is a release of the kind beta, and \[target.t\] has no step for it"):
            graph.only_for(graph.parse({"pipeline/steps.toml": "schema = 1\n" + OK + 'only = ["dev"]\n[target.t]\nwhy = "t"\nsteps = ["a"]\n'}), "1.0.0-beta.1")
        self.refused("only lists the kinds of release that have this step, out of stable, dev, beta", OK + 'only = ["nightly"]')
        self.refused("only lists the kinds", OK + "only = []")

    def test_the_names_of_made_files(self):
        tree = types.SimpleNamespace(files={"third/x.commit": ("pin", "0123456789abcdef"), "notes.commit": ("100644", "ffffffffffffffff")})
        for path, version, want in (("release/a-{version}.zip", "1.0.0-beta.2", "release/a-1.0.0-beta.2.zip"), ("release/a-{plain}.zip", "1.0.0-beta.2", "release/a-1.0.0.zip"),
                                    ("release/a-{plain}.zip", "1.0.0-dev.2", "release/a-1.0.0-dev.2.zip"),
                                    ("release/x-{third/x.commit}.gz", "1.0.0", "release/x-0123456789ab.gz")):
            self.assertEqual(want, graph.named(path, version, tree))
        for path in ("release/x-{third/y.commit}.gz", "release/x-{notes.commit}.gz"):
            with self.assertRaisesRegex(PipeError, "this commit has no submodule"):
                graph.named(path, "1.0.0", tree)
        text = OK.replace('kind = "build"', 'kind = "pack"\nout = ["release/x-*.gz"]') + '[input.release]\nwhy = "r"\n[stage.s]\nwhy = "s"\nsteps = ["a"]\nfiles = ["release/%s"]\n'
        graph.parse({"pipeline/steps.toml": "schema = 1\n" + text % "x-{third/x.commit}.gz"})
        for bad in ("x-{commit}.gz", "x-{a*.commit}.gz"):
            self.refused("is not the path of one file below an input folder's name", text % bad)
        self.refused("is in the out of none of its steps", text % "y-{third/x.commit}.gz")

    def test_unknown_things(self):
        self.refused("unknown field 'sorce'", OK + 'sorce = ["src/**"]')
        self.refused("Did you mean src", OK + 'srcs = ["src/**"]')
        self.refused("unknown table or field 'steps'", '[steps.a]\nrun = "run/a.sh"')
        self.refused("[settings] has no 'unamed'", OK, settings="unamed = 1")
        self.refused("unknown table or field 'input'", OK, checks='[input.x]\nwhy="x"')
        self.refused("{nme} is unknown", OK.replace('"run/a.sh"', '"run/a.sh {nme}"') + 'discover = "src/*.cpp"')

    def test_one_broken_file_hides_no_fault_behind_hundreds(self):
        """What the broken file declares is missing in every other file: only its own fault is told."""
        texts = {"pipeline/steps.toml": 'schema = 1\n[input.x]\nwhy = "x"\n[input.x]\nwhy = "twice"\n',
                 "pipeline/checks/a.toml": "schema = 1\n" + "".join(f'[check.c{i}]\nrun = "run/a.sh"\nwhy = "w"\nsrc = ["x:*"]\n' for i in range(9))}
        with self.assertRaises(PipeError) as e:
            graph.parse(texts)
        self.assertEqual(2, len(str(e.exception).splitlines()), e.exception)
        self.assertIn("pipeline/steps.toml: not valid TOML", str(e.exception))

    def test_format_number(self):
        for text in ("", "schema = 2\n"):
            with self.assertRaisesRegex(PipeError, "must begin with schema = 1"):
                graph.parse({"pipeline/steps.toml": text})
        with self.assertRaisesRegex(PipeError, "not valid TOML"):
            graph.parse({"pipeline/steps.toml": "schema = 1\n[step.a"})

    def test_wrong_values(self):
        self.refused("run is missing", '[step.a]\nwhy = "a"\nkind = "build"')
        self.refused("kind is missing", '[step.a]\nwhy = "a"\nrun = "run/a.sh"')
        self.refused("kind is 'bild'", OK.replace("build", "bild"))
        self.refused("cores must be a number above 0", OK + "cores = 0")
        self.refused("ram_gb must be a number above 0, is True", OK + "ram_gb = true")
        self.refused("is not a path inside the folder", OK + 'src = ["../x"]')
        self.refused("PIPE_", OK + 'env = ["PIPE_CORES"]')

    def test_the_rules_of_the_design(self):
        self.refused('net = true is only for kind = "fetch"', OK + "net = true")
        self.refused("names the SHA-256", OK.replace("build", "fetch") + "net = true")
        self.refused('needs = ["pc"] is only for kind = "effect"', OK + 'needs = ["pc"]')
        self.refused("an effect needs verify", OK.replace("build", "effect"))
        self.refused("[settings] stamped does not name it", OK + "stamp = true")
        self.assertTrue(load(OK + "stamp = true", settings='unnamed_paths = "off"\nstamped = ["a*"]').steps["a"].stamp)

    def test_generated_files(self):
        check = OK.replace("build", "check")
        self.refused("fix (the command that makes the files) and fixes", check + 'fix = "run/a.sh"')
        self.refused("fix (the command that makes the files) and fixes", check + 'fixes = ["src/*.cpp"]')
        self.refused("go together, on a check", OK + 'fix = "run/a.sh"\nfixes = ["src/*.cpp"]')
        self.refused("run/b.sh is not in the repository", check + 'fix = "run/b.sh"\nfixes = ["src/*.cpp"]')
        s = load(check + 'fix = "run/a.sh --write"\nfixes = ["src/*.cpp"]').steps["a"]
        self.assertEqual((("run/a.sh", "--write"), ("src/*.cpp",)), (s.fix, s.fixes))

    def test_files_that_are_not_there(self):
        self.refused("no file matches 'src/*.rs'", OK + 'src = ["src/*.rs"]')
        self.refused("run/b.sh is not in the repository", OK.replace("a.sh", "b.sh"))
        self.refused("run/plain.sh is not executable", OK.replace("a.sh", "plain.sh"))
        self.refused("every file of 'src/*' is taken out again by a ! pattern", OK + 'src = ["src/*", "!src/x*"]')
        self.refused("Name 'third/x' itself, that brings all of it", OK + 'src = ["third/x/*.h"]', tree={**TREE, "third/x": "160000"})
        self.refused("discover finds no file", OK + '[step.b]\ndiscover = "t/**/*.rs"\nrun = "run/a.sh"\nwhy = "b"\nkind = "check"\n')
        self.refused("discover finds no file", OK + '[step.b]\ndiscover = ["src/*.cpp", "!src/x*"]\nrun = "run/a.sh"\nwhy = "b"\nkind = "check"\n')
        self.refused("matches no file any more", OK + '[unused]\n"old/**" = "gone"')

    def test_names_and_deps(self):
        self.refused("deps names 'b', which is no step", OK + 'deps = ["b"]')
        stage = '[stage.zip]\nwhy = "x"\n'
        self.refused("deps names 'stage:zib', and pipeline/steps.toml has no such [stage.NAME]. Did you mean zip?", stage + OK + 'deps = ["stage:zib"]')
        self.refused("[stage.zip] needs a plain name and exactly one field, why", '[stage.zip]\n' + OK)
        self.refused("unknown table or field 'stage'", OK, checks=stage)
        s = load(stage + OK + 'deps = ["stage:zip"]').steps["a"]
        self.assertEqual(((), ("zip",)), (s.deps, s.stages))
        two = OK + '[step.c]\nrun = "run/a.sh"\nwhy = "c"\nkind = "check"\ndeps = ["stage:zip", "a:bin/*"]\n'
        s = load(stage + two).steps["c"]   # a stage of the build beside a part of a step's outputs
        self.assertEqual((("a",), (("a", ("bin/*",)),), ("zip",)), (s.deps, s.takes, s.stages))
        self.refused("so no step can have that name", OK.replace("step.a", "step.stage"))
        self.refused("the name is taken by pipeline/steps.toml", OK, checks='[check.a]\nrun = "run/a.sh"\nwhy = "x"')
        self.refused("[target.t] names 'q'", OK + '[target.t]\nwhy = "t"\nsteps = ["q"]')
        with self.assertRaisesRegex(PipeError, "no target, step or entry is called 'al'.*Did you mean all"):
            load(OK + '[target.all]\nwhy = "all"\nsteps = ["a"]\n').wanted("al")

    def test_a_target_beside_its_steps(self):
        there = '[target.t]\nwhy = "t"\nsteps = ["a", "b"]\n[check.b]\nrun = "run/a.sh"\nwhy = "b"\n'
        self.assertEqual(["a", "b"], [x.name for x in load(OK, checks=there).wanted("t")])
        self.refused("pipeline/checks/x.toml: [target.t] names 'q', which is no step", OK, checks=there.replace('"b"]', '"q"]'))
        self.refused("pipeline/checks/x.toml: [target.t]: the name is taken by pipeline/steps.toml", OK + '[target.t]\nwhy = "t"\nsteps = ["a"]\n', checks=there)

    def test_a_cycle_is_named(self):
        self.refused("a -> b -> c -> a", "".join(
            f'[step.{n}]\nrun = "run/a.sh"\nwhy = "x"\nkind = "build"\ndeps = ["{d}"]\n' for n, d in ("ab", "bc", "ca")))

    def test_unnamed_paths(self):
        g = load(OK + 'src = ["src/**"]\n[unused]\n"docs/**" = "for people"', settings="")
        self.assertEqual("fail", g.unnamed_rule)
        self.assertEqual(["run/plain.sh", "t/one/A.Tests.csproj", "t/two/B.Tests.csproj", "t/two/checks.toml"], g.unnamed)


class Discover(unittest.TestCase):
    ENTRY = '''
        [check.tests]
        discover = "t/**/*.csproj"
        run = "run/a.sh {name} {path} {dir} {shard}"
        why = "test {name}"
        '''

    def test_one_step_per_file(self):
        g = load(OK, checks=self.ENTRY)
        self.assertEqual(["tests/A.Tests", "tests/B.Tests"], g.entries["tests"])
        s = g.steps["tests/B.Tests"]
        self.assertEqual(("run/a.sh", "B.Tests", "t/two/B.Tests.csproj", "t/two", "all"), s.run)
        self.assertEqual(("run/a.sh", "t/two/B.Tests.csproj"), s.src)
        self.assertEqual(("check", "test B.Tests"), (s.kind, s.why))

    def test_reads_beside_the_file(self):
        read = {"t/two/checks.toml": 'schema = 1\nreads = ["docs/*.md"]'}.get
        g = load(OK, checks=self.ENTRY + 'reads = "checks.toml"', read=read)
        self.assertEqual(("run/a.sh", "t/one/A.Tests.csproj"), g.steps["tests/A.Tests"].src)
        self.assertEqual(("docs/z.md", "run/a.sh", "t/two/B.Tests.csproj", "t/two/checks.toml"), g.steps["tests/B.Tests"].src)

    def test_the_others_of_its_kind_left_out(self):
        g = load(OK, checks=self.ENTRY + 'src = ["t/**", "!t/**/*.csproj"]')
        self.assertEqual(("run/a.sh", "t/one/A.Tests.csproj", "t/two/checks.toml"), g.steps["tests/A.Tests"].src)

    def test_a_dep_on_an_entry_is_a_dep_on_all_of_it(self):
        g = load(OK + 'deps = ["tests"]', checks=self.ENTRY)
        self.assertEqual(("tests/A.Tests", "tests/B.Tests"), g.steps["a"].deps)
        self.assertEqual(["tests/A.Tests", "tests/B.Tests", "a"], [s.name for s in g.wanted("a")])

    def test_a_part_of_a_dep(self):
        entry = self.ENTRY + 'reads = "checks.toml"\ndeps = ["a:bin/{name}/*", "a:all.txt"]'
        read = {"t/two/checks.toml": 'schema = 1\ndeps = ["a:bin/more[1].x", "c"]'}.get
        steps = OK + OK.replace("step.a", "step.c")
        g = load(steps, checks=entry, read=read)
        a, b = g.steps["tests/A.Tests"], g.steps["tests/B.Tests"]
        self.assertEqual((("a",), (("a", ("bin/A.Tests/*", "all.txt")),)), (a.deps, a.takes))
        self.assertEqual((("a", "c"), (("a", ("bin/B.Tests/*", "all.txt", "bin/more[1].x")),)), (b.deps, b.takes))
        self.assertEqual(["a", "tests/A.Tests", "c", "tests/B.Tests"], [s.name for s in g.wanted("tests")])
        # somewhere all of it: then all of it, whichever comes first
        for deps in ('["a:x", "a"]', '["a", "a:x"]'):
            self.assertEqual((), load(steps + f"deps = {deps}".replace("a", "b") + "\n" + OK.replace("step.a", "step.b")).steps["c"].takes)

    def test_a_part_of_a_dep_that_cannot_be(self):
        for deps, needle in (('"a:"', "deps: '' is not a path among the outputs of a"), ('"a:../x"', "'../x' is not a path"),
                             ('"a:/x"', "'/x' is not a path"), ('"q:x"', "deps names 'q', which is no step"), ('"a:{nme}"', "{nme} is unknown")):
            with self.subTest(deps), self.assertRaises(PipeError) as e:
                load(OK, checks=self.ENTRY + f"deps = [{deps}]")
            self.assertIn(needle, str(e.exception))
        for text in ('schema = 1\ndeps = "a"', 'schema = 1\ncores = 2'):
            with self.assertRaisesRegex(PipeError, "must hold schema = 1, reads = .patterns. and deps = .steps., nothing else"):
                load(OK, checks=self.ENTRY + 'reads = "checks.toml"', read={"t/two/checks.toml": text}.get)
        with self.assertRaisesRegex(PipeError, "t/two/checks.toml: a stage of the build belongs into the deps of the step's own table"):
            load(OK, checks=self.ENTRY + 'reads = "checks.toml"', read={"t/two/checks.toml": 'schema = 1\ndeps = ["stage:zip"]'}.get)

    def test_two_files_of_one_name(self):
        tree = {**TREE, "t/three/A.Tests.csproj": "100644"}
        with self.assertRaisesRegex(PipeError, 'two files give the step tests/A.Tests; set name = "path"'):
            load(OK, checks=self.ENTRY, tree=tree)
        g = load(OK, checks=self.ENTRY + 'name = "path"', tree=tree)
        self.assertIn("tests/t/three/A.Tests.csproj", g.steps)


class InputFolder(unittest.TestCase):
    STEPS = '''
        [input.release]
        why = "the finished folder"
        [step.deb]
        run = "run/a.sh {path}"
        why = "deb"
        kind = "check"
        name = "path"
        discover = "release:**/*.deb"
        src = ["src/x.cpp"]
        [step.whole]
        run = "run/a.sh"
        why = "all but debs"
        kind = "check"
        src = ["release:**", "!release:**/*.deb"]
        '''

    def test_files_of_the_folder(self):
        g = load(self.STEPS, inputs={"release": ["linux/a.deb", "nexus/linux/a.deb", "README.txt"]})
        self.assertEqual(["deb/linux/a.deb", "deb/nexus/linux/a.deb"], g.entries["deb"])
        s = g.steps["deb/linux/a.deb"]
        self.assertEqual((("release", ("linux/a.deb",)),), s.inputs)
        self.assertEqual(("run/a.sh", "src/x.cpp"), s.src)
        self.assertEqual((("release", ("README.txt",)),), g.steps["whole"].inputs)

    def test_the_folder_was_not_given(self):
        g = load(self.STEPS)
        with self.assertRaisesRegex(PipeError, r"needs the folder 'release' \(the finished folder\): add --input release=DIR"):
            g.wanted("deb")

    def test_a_file_that_is_not_in_the_folder_breaks_that_step_only(self):
        g = load(self.STEPS, inputs={"release": ["README.txt"]})
        self.assertIn("has no file **/*.deb", g.steps["deb"].problem)
        self.assertEqual("", g.steps["whole"].problem)
        g = load(self.STEPS, inputs={"release": ["linux/a.deb"]})
        self.assertIn("has no file ** that no ! pattern takes out again", g.steps["whole"].problem)

    def test_a_pattern_that_finds_nothing_beside_one_that_does(self):
        steps = self.STEPS.replace('discover = "release:**/*.deb"', 'discover = ["release:**/*.deb", "release:**/*.exe"]')
        self.assertNotEqual(steps, self.STEPS)
        g = load(steps, inputs={"release": ["linux/a.deb", "README.txt"]})
        self.assertEqual(["deb/linux/a.deb", "deb"], g.entries["deb"])
        self.assertIn("has no file **/*.exe", g.steps["deb"].problem)
        self.assertEqual("", g.steps["deb/linux/a.deb"].problem)

    def test_a_why_that_names_what_a_star_stands_for(self):
        steps = self.STEPS + '[step.v]\nrun = "run/a.sh"\nkind = "check"\nsrc = ["release:README.txt"]\nwhy = "signed for {release:linux/x-*.zip}!"\n'
        for files, said in ((["linux/x-1.2.zip"], "signed for 1.2!"), ([], "signed for {release:linux/x-*.zip}!"),
                            (["linux/x-1.zip", "linux/x-2.zip"], "signed for {release:linux/x-*.zip}!")):
            g = load(steps, inputs={"release": ["README.txt", "linux/a.deb", *files]})
            self.assertEqual(said, g.steps["v"].why)
        for wrong in ("{other:x-*.zip}", "{release:x.zip}", "{release:*-*.zip}", "{release:x-?*.zip}"):
            with self.assertRaisesRegex(PipeError, "must be an input folder of .* exactly one"):
                load(steps.replace("{release:linux/x-*.zip}", wrong), inputs={"release": ["README.txt", "linux/a.deb"]})

    def test_an_unknown_folder(self):
        with self.assertRaisesRegex(PipeError, "--input relase: no such input folder. Did you mean release"):
            load(self.STEPS, inputs={"relase": []})


class Patterns(unittest.TestCase):
    def test_against_a_list(self):
        paths = ["a", "a/b", "a/b/c.x", "a/c.x", "ab/c.x", "a/[1].x"]
        for p, want in (("a", ["a"]), ("a/**", ["a/[1].x", "a/b", "a/b/c.x", "a/c.x"]), ("**/c.x", ["a/b/c.x", "a/c.x", "ab/c.x"]),
                        ("a/*.x", ["a/[1].x", "a/c.x"]), ("a/**/c.x", ["a/b/c.x", "a/c.x"]), ("a?/*", ["ab/c.x"]), ("**", sorted(paths)),
                        ("a/[bc]*", ["a/b", "a/c.x"]), ("a/[!b]*", ["a/[1].x", "a/c.x"]), (graph.quoted("a/[1].x"), ["a/[1].x"])):
            with self.subTest(p):
                self.assertEqual(want, sorted(graph.Files(paths).match(p)))


if __name__ == "__main__":
    unittest.main()
