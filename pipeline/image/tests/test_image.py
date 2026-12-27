# SPDX-License-Identifier: MIT
"""The build image's recipe: complete, consistent with itself and with the versions the rest of the repository names. No Docker."""
import hashlib
import json
import os
import pathlib
import re
import subprocess
import sys
import tempfile
import threading
import time
import tomllib
import unittest
from unittest import mock

IMAGE = pathlib.Path(__file__).resolve().parents[1]
REPO = IMAGE.parents[1]
if str(IMAGE) not in sys.path:
    sys.path.insert(1, str(IMAGE))
import image  # noqa: E402

GOOD = """schema = 1
[base]
image = "x@sha256:1"
apt_snapshot = "20260101T000000Z"
[[rust.part]]
name = "linux"
version = "1.0.0"
commit = "0"
pinned_in = "a"
makes = "b"
[[file]]
name = "a/b.zip"
url = "https://example.invalid/b.zip"
sha256 = "%s"
why = "c"
""" % ("0" * 64)


class Lock(unittest.TestCase):
    def said(self, text):
        with tempfile.TemporaryDirectory() as tmp:
            (pathlib.Path(tmp) / "lock.toml").write_text(text)
            try:
                image.lock(pathlib.Path(tmp))
            except image.ImageError as e:
                return str(e)
        return ""

    def test_a_good_one_and_every_bad_one(self):
        self.assertEqual("", self.said(GOOD))
        for old, new, words in (('sha256 = "0', 'sha256 = "G', "64 small hex digits"), ("https://", "http://", "not https"),
                                ('why = "c"', "", "needs name, url, sha256, why"), ("a/b.zip", "../b.zip", "not a path inside"),
                                ("a/b.zip", "/b.zip", "not a path inside"), ("x@sha256:1", "x:22.04", "not named by digest"),
                                ('makes = "b"', "", "needs name, version, commit, pinned_in, makes"), ("schema = 1", "schema = 2", "format 2")):
            with self.subTest(new=new, words=words):
                self.assertIn(words, self.said(GOOD.replace(old, new, 1)))
        twice = GOOD + GOOD[GOOD.index("[[file]]"):]
        self.assertIn("stands there twice", self.said(twice))

    def test_ours_is_good_and_the_dockerfile_takes_every_file_of_it_and_no_other(self):
        d = image.lock()
        names = {f["name"] for f in d["file"]}
        text = (IMAGE / "Dockerfile").read_text()
        taken = set(re.findall(r"/dl/([\w.\-]+)", text)) - {"rust-parts.txt"}
        tops = {n.partition("/")[0] for n in names}
        self.assertEqual(tops, taken)

    def test_only_apt_goes_online_and_all_its_packages_are_of_one_day(self):
        runs = re.split(r"^RUN ", (IMAGE / "Dockerfile").read_text(), flags=re.M)[1:]
        runs = [re.split(r"(?<!\\)\n", r)[0] for r in runs]
        self.assertGreater(len(runs), 8)
        for r in runs:
            with self.subTest(run=r[:70]):
                self.assertNotEqual("--network=none" in r, "apt-get " in r)
        day, first = runs[0].index("[snapshot=${APT_SNAPSHOT:?}]"), runs[0].index("apt-get ")
        self.assertLess(day, first, "a package comes from today's archive: the image cannot be built again next month")

    def test_every_program_of_the_image_is_part_of_the_recipe(self):
        self.assertEqual({f"tools/{p.name}" for p in (IMAGE / "tools").iterdir()}, {n for n in image.RECIPE if n.startswith("tools/")})

    def test_every_rust_part_has_its_four_files_and_its_list(self):
        d = image.lock()
        names = {f["name"] for f in d["file"]}
        for p in d["rust"]["part"]:
            with self.subTest(part=p["name"]):
                self.assertIn(f"rust/dist/channel-rust-{p['version']}.toml", names)
                have = {n.rpartition("/")[2] for n in names if f"-{p['version']}-" in n}
                self.assertEqual({f"{c}-{p['version']}-{t}.tar.xz" for c, t in (
                    ("rustc", "x86_64-unknown-linux-gnu"), ("cargo", "x86_64-unknown-linux-gnu"),
                    ("rust-std", "x86_64-unknown-linux-gnu"), ("rust-std", "x86_64-pc-windows-msvc"))}, have)

    def test_the_versions_are_the_ones_the_release_scripts_name(self):
        """As long as a release is built by both ways, both use the same compilers."""
        d = image.lock()
        parts = {p["name"]: p["version"] for p in d["rust"]["part"]}
        script = (REPO / "tools/release/lib/remote-vm.sh").read_text()
        docker = (REPO / "tools/release/linux-build/Dockerfile").read_text()
        self.assertEqual(parts["windows"], re.search(r"^RUST_WINDOWS=(\S+)$", script, re.M)[1])
        self.assertEqual(parts["linux"], re.search(r"^ARG RUST_VERSION=(\S+)$", docker, re.M)[1])
        urls = " ".join(f["url"] for f in d["file"])
        for name, form in (("LLVM", "/LLVM-{}-Linux"), ("DOTNET", "/dotnet-sdk-{}-linux"), ("CMAKE", "/cmake-{}-linux")):
            with self.subTest(tool=name):
                self.assertIn(form.format(re.search(rf"^{name}=(\S+)", script, re.M)[1]), urls)

    def test_a_file_that_somebody_replaced_is_refused_and_not_kept(self):
        with tempfile.TemporaryDirectory() as tmp, mock.patch.object(image, "STORE", pathlib.Path(tmp) / "store"):
            src, to = pathlib.Path(tmp) / "x", pathlib.Path(tmp) / "to"
            src.write_bytes(b"new")
            f = {"name": "a/x", "url": src.as_uri(), "sha256": hashlib.sha256(b"old").hexdigest(), "why": ""}
            with self.assertRaisesRegex(image.ImageError, "a/x: .*lock.toml says"):
                image.fetch([f], to)
            self.assertEqual([], os.listdir(image.STORE / "dl"))
            f["sha256"] = hashlib.sha256(b"new").hexdigest()
            image.fetch([f], to)
            self.assertEqual(b"new", (to / "a/x").read_bytes())
            (image.STORE / "dl" / f["sha256"]).unlink()
            (image.STORE / "dl" / f["sha256"]).write_bytes(b"torn")  # a damaged download is fetched again
            image.fetch([f], pathlib.Path(tmp) / "to2")
            self.assertEqual(b"new", (pathlib.Path(tmp) / "to2/a/x").read_bytes())


class Machine(unittest.TestCase):
    """What building and removing images does on a machine, with a made-up Docker."""

    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        p = mock.patch.object(image, "STORE", pathlib.Path(tmp.name))
        p.start()
        self.addCleanup(p.stop)

    def test_the_current_image_and_the_last_one_before_it_stay_and_what_is_in_use(self):
        ids = {n: f"sha256:{n * 64}" for n in "abcdef"}
        for age, n in enumerate("abcdef"):  # a is the current one, b the one before it
            image.note(ids[n], "json").write_text("{}")
            os.utime(image.note(ids[n], "json"), (1e9 - age, 1e9 - age))
        image.note(ids["b"], "lock").touch()
        tags = {n: [f"kiln-build:{n}", f"kiln-build:recipe-{n}"] for n in "abcde"} | {"c": ["kiln-build:c", "somebody:else"], "f": None}
        removed = []

        def docker(*args):
            if args[:2] == ("image", "ls"):
                self.assertIn("label=kiln.image.recipe", args)
                return "\n".join([*ids.values(), ids["c"]])
            if args[:2] == ("image", "inspect"):
                return json.dumps([{"RepoTags": tags[args[2][7]]}])
            if "kiln-build:e" in args:
                raise image.ImageError("a container uses it")
            removed.extend(args[2:])
        with mock.patch.object(image, "docker", docker):
            fd = image.hold(ids["d"])  # an engine runs steps in it
            os.utime(image.note(ids["d"], "lock"), (1, 1))
            image.tidy(ids["a"])
            os.close(fd)
        self.assertEqual({"kiln-build:c", ids["f"]}, set(removed))
        self.assertEqual({"a", "b", "d", "e"}, {p.name[0] for p in image.STORE.glob("*.json")})

    def test_two_jobs_that_want_the_image_build_it_once(self):
        built, there = [], threading.Event()

        def ready():
            if not there.is_set():
                raise image.NotHere("not here")
            return "sha256:1", "c" * 64, {}

        def one(*_):
            built.append(1)
            time.sleep(0.3)
            there.set()
        with mock.patch.multiple(image, ready=ready, _build=one, room=lambda: None, pinned=lambda: {"contents": "c" * 64}):
            jobs = [threading.Thread(target=image.build) for _ in range(2)]
            for j in jobs:
                j.start()
            for j in jobs:
                j.join()
        self.assertEqual([1], built)

    def test_a_disk_that_is_too_small_is_said_before_anything_is_downloaded(self):
        with mock.patch.multiple(image, docker=lambda *_: "/", pinned=lambda: {"contents": "c" * 64}, ready=mock.Mock(side_effect=image.NotHere),
                                 NEEDS_GB=1e9, fetch=mock.Mock(side_effect=AssertionError)):
            with self.assertRaisesRegex(image.ImageError, "the disk of / has [0-9]+ GB free, a build of the image needs"):
                image.build()

    def test_the_slice_that_a_container_is_put_into(self):
        for groups, want in (("0::/user.slice/user-1000.slice/session-4.scope", "user-1000.slice"), ("0::/some.slice/some-jobs.slice/a.scope", "some-jobs.slice"),
                             ("0::/user.slice/user-1000.slice/user@1000.service/app.slice/a.scope", None), ("0::/", None), ("1:cpu:/x.slice", None)):
            with self.subTest(groups=groups), mock.patch.object(image, "open", mock.mock_open(read_data=groups + "\n"), create=True):
                with mock.patch.object(image, "docker", lambda *_: "systemd\n"):
                    self.assertEqual(["--cgroup-parent", want] if want else [], image.cgroup_parent())
                    whole = groups[3:].partition(want or "/")[0] + (want or "")
                    self.assertEqual(["--cgroup-parent", whole] if want else [], image.cgroup_parent(build=True))
                with mock.patch.object(image, "docker", lambda *_: "cgroupfs\n"):
                    self.assertEqual([], image.cgroup_parent())


class Compiler(unittest.TestCase):
    """third-party-compiler.py: the compiler's commit in a finished file against the one of the file's part."""

    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.dep = pathlib.Path(tmp.name)
        self.commit = {p["name"]: p["commit"] for p in image.lock()["rust"]["part"]}

    def check(self, *args, **files):
        for name, commits in files.items():
            (self.dep / "s").mkdir(exist_ok=True)
            (self.dep / "s" / name).write_bytes(b"MZ\0" + b"\0".join(b"/rustc/%s/library/core/src/x.rs" % c.encode() for c in commits))
        r = subprocess.run([sys.executable, REPO / "pipeline/run/third-party-compiler.py", *args], capture_output=True, text=True,
                           env={**os.environ, "PIPE_DEP": str(self.dep), "PIPE_REPORT": str(self.dep / "r.json")})
        return r.returncode, r.stdout + r.stderr

    def test_right_wrong_mixed_and_nothing_to_look_at(self):
        w, x = self.commit["windows"], self.commit["linux"]
        code, said = self.check("enshwick=s/e", "linux=s", e=[self.commit["enshwick"]] * 2)
        self.assertEqual(1, code, said)  # the folder holds only a Windows file
        self.assertEqual(0, self.check("enshwick=s/e")[0])
        code, said = self.check("enshwick=s/e", e=[x])  # what the release 33.32 shipped
        self.assertEqual(1, code)
        self.assertRegex(said, r"s/e was built with Rust 1\.99\.1; the part enshwick wants Rust 1\.100\.1 \(Enshwick's own")
        self.assertEqual("FAIL", json.loads((self.dep / "r.json").read_text())["verdict"])
        self.assertIn("Rust 1.100.1 and Rust 1.99.1", self.check("windows=s/e", e=[w, x])[1])
        self.assertIn("an unknown Rust (fffffffff)", self.check("windows=s/e", e=["f" * 40])[1])
        self.assertIn("no Rust at all", self.check("windows=s/e", e=[])[1])
        code, said = self.check("windows=s")
        self.assertEqual(1, code)
        self.assertIn("nothing was checked", said)
        self.assertIn("s/gone is not there", self.check("windows=s/gone")[1])
        self.assertIn("must be PART=PATH", self.check("mac=s")[1])


class Link(unittest.TestCase):
    """rust-link.py: the linker sees the same names whatever rustc's folder is called."""

    def link(self, name, coding=None):
        with tempfile.TemporaryDirectory() as tmp:
            os.makedirs(f"{tmp}/bin")
            os.makedirs(f"{tmp}/out/{name}")
            with open(f"{tmp}/out/{name}/symbols.o", "w", encoding="ascii") as f:
                f.write("symbols")
            with open(f"{tmp}/bin/lld-link", "w", encoding="ascii") as f:  # says what it was given and reads its file
                f.write('#!/bin/sh\nfor a; do case $a in @*) tr -d "\\0" <"${a#@}" | tail -c +3;; *) echo "$a";; esac; done\ncat "$OUT/rustc-link/symbols.o"\nexit 7\n')
            os.chmod(f"{tmp}/bin/lld-link", 0o755)
            args = [f"/DEF:{tmp}/out/{name}/lib.def", f"{tmp}/out/{name}/symbols.o", f"/OUT:{tmp}/out/x.dll"]
            if coding:
                with open(f"{tmp}/out/{name}/args", "w", encoding=coding) as f:
                    f.write("\n".join(args) + "\n")
                args = [f"@{tmp}/out/{name}/args"]
            r = subprocess.run([sys.executable, REPO / "pipeline/run/rust-link.py", *args], capture_output=True, text=True,
                               env={**os.environ, "PATH": f"{tmp}/bin:{os.environ['PATH']}", "OUT": f"{tmp}/out"})
            self.assertEqual((7, ""), (r.returncode, r.stderr))
            self.assertEqual([name], os.listdir(f"{tmp}/out"))
            return r.stdout.replace(tmp, "")

    def test_the_name_is_always_the_same_and_the_files_are_found(self):
        want = "/DEF:/out/rustc-link/lib.def\n/out/rustc-link/symbols.o\n/OUT:/out/x.dll\nsymbols"
        self.assertEqual(want, self.link("rustcAbC123"))
        self.assertEqual(want, self.link("rustcZZ9xy0"))
        self.assertEqual(want, self.link("rustcZZ9xy0", "utf-16"))


    def test_two_at_once_in_one_folder_each_get_their_own_files(self):
        with tempfile.TemporaryDirectory() as tmp:
            os.makedirs(f"{tmp}/bin")
            with open(f"{tmp}/bin/lld-link", "w", encoding="ascii") as f:  # reads its file only after the other one has begun
                f.write('#!/bin/sh\nsleep 0.5\ncat "$1"\n')
            os.chmod(f"{tmp}/bin/lld-link", 0o755)
            running = []
            for name in ("rustcAAAAAA", "rustcBBBBBB"):
                os.makedirs(f"{tmp}/deps/{name}")
                with open(f"{tmp}/deps/{name}/symbols.o", "w", encoding="ascii") as f:
                    f.write(name)
                running.append(subprocess.Popen([sys.executable, REPO / "pipeline/run/rust-link.py", f"{tmp}/deps/{name}/symbols.o"], text=True,
                                                stdout=subprocess.PIPE, env={**os.environ, "PATH": f"{tmp}/bin:{os.environ['PATH']}"}))
            self.assertEqual([("rustcAAAAAA", 0), ("rustcBBBBBB", 0)], [(p.communicate(timeout=30)[0], p.returncode) for p in running])


class Checks(unittest.TestCase):
    def test_the_engine_takes_the_checks_file_and_finds_all_it_names(self):
        """A fault in one step file stops every `pipe` command, whatever it was asked for."""
        sys.path.insert(1, str(REPO / "tools/pipe"))
        import graph
        name = "pipeline/checks/image.toml"
        files = {os.path.relpath(os.path.join(b, n), REPO): "100755" if os.access(os.path.join(b, n), os.X_OK) else "100644"
                 for d in ("pipeline", "tools/pipe", "tools/release") for b, _, names in os.walk(REPO / d) for n in names}
        d = graph.parse({"pipeline/steps.toml": 'schema = 1\n[settings]\nunnamed_paths = "off"\n', name: (REPO / name).read_text()})
        steps = graph.expand(d, files, {}, lambda p: (REPO / p).read_text()).steps
        self.assertEqual({"image-known", "bench", *(f"image-tests/{t.stem}" for t in (IMAGE / "tests").glob("test_*.py"))}, set(steps))
        self.assertEqual([], [(n, s.problem) for n, s in steps.items() if s.problem])


class Script(unittest.TestCase):
    def test_a_machine_without_the_image_does_not_look_as_if_the_tests_had_run(self):
        with tempfile.TemporaryDirectory() as tmp:
            r = subprocess.run([REPO / "pipeline/run/image-tests.sh", "test_seal"], cwd=REPO, capture_output=True, text=True,
                               env={**os.environ, "DOCKER_HOST": f"unix://{tmp}/nowhere", "PIPE_REPORT": f"{tmp}/report"})
            self.assertEqual(0, r.returncode, r.stderr)
            tests = json.loads(pathlib.Path(f"{tmp}/report").read_text())["tests"]
        self.assertEqual(0, tests["run"])  # which the engine calls UNSURE
        self.assertGreater(tests["skipped"], 20)


class Built(unittest.TestCase):
    def test_the_pinned_digest_belongs_to_the_recipe_and_the_known_steps_to_the_digest(self):
        contents = image.pinned()["contents"]  # raises when pipeline/image was changed and not built again
        self.assertRegex(contents, "^[0-9a-f]{64}$")
        known = image.read_toml(IMAGE / "known" / "known.toml")
        self.assertEqual(contents, known["contents"], "image.py known --pin was not run after image.py build --pin")
        self.assertEqual(5, len(known["step"]))

    def test_every_crate_with_a_lock_file_here_is_a_workspace_of_its_own(self):
        """A release fetches the crates of every Cargo.lock (tools/release/lib/remote-vm.sh), and cargo refuses one below the workspace at the root."""
        crates = [f.with_suffix(".toml") for f in sorted(IMAGE.rglob("Cargo.lock"))]
        self.assertGreaterEqual(len(crates), 2)
        self.assertEqual([], [str(f) for f in crates if "workspace" not in tomllib.loads(f.read_text(encoding="utf-8"))])

    def test_a_changed_recipe_is_said(self):
        with tempfile.TemporaryDirectory() as tmp:
            here = pathlib.Path(tmp)
            (here / "tools").mkdir()
            for name in image.RECIPE:
                (here / name).write_text(name)
            with self.assertRaisesRegex(image.ImageError, "built.toml is missing"):
                image.pinned(here)
            (here / "built.toml").write_text(f'schema = 1\nrecipe = "{image.recipe(here)}"\ncontents = "c"\n')
            self.assertEqual("c", image.pinned(here)["contents"])
            for name in image.RECIPE:
                with self.subTest(name=name):
                    (here / name).write_text("changed")
                    with self.assertRaisesRegex(image.ImageError, "has changed since the image was built"):
                        image.pinned(here)
                    (here / name).write_text(name)


if __name__ == "__main__":
    unittest.main()
