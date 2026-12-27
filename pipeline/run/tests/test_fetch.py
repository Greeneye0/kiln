# SPDX-License-Identifier: MIT
"""fetch.py and unpack.py: only what the lock file names gets through, the same bytes every time, and the tools find it. No network: a made-up one."""
import contextlib
import hashlib
import io
import json
import os
import subprocess
import sys
import tarfile
import tempfile
import unittest
from unittest import mock

RUN = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, RUN)
import fetch  # noqa: E402
import unpack  # noqa: E402

INDEX = "registry+https://github.com/rust-lang/crates.io-index"


def crate(name, text):
    out = io.BytesIO()
    with tarfile.open(fileobj=out, mode="w:gz") as t:
        info = tarfile.TarInfo(f"{name}/src/lib.rs")
        info.size = len(text)
        t.addfile(info, io.BytesIO(text))
    return out.getvalue()


class Fetch(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(tmp.cleanup)
        self.tmp = os.path.realpath(tmp.name)
        self.net = {}
        self.asked = []
        for m in (mock.patch.object(fetch, "get", self.get), mock.patch.dict(os.environ, HOME=f"{self.tmp}/home", PIPE_CORES="2")):
            m.start()
            self.addCleanup(m.stop)

    def get(self, url):
        self.asked.append(url)
        return self.net[url]

    def write(self, name, text):
        os.makedirs(os.path.dirname(f"{self.tmp}/{name}"), exist_ok=True)
        with open(f"{self.tmp}/{name}", "w", encoding="utf-8") as f:
            f.write(text)
        return f"{self.tmp}/{name}"

    def out(self, name="out"):
        os.makedirs(f"{self.tmp}/{name}")
        return f"{self.tmp}/{name}"

    def refused(self, *args):
        with self.assertRaises(SystemExit) as e:
            args[0](*args[1:])
        return str(e.exception)

    def lock(self, source=INDEX, sum_=None):
        rows = ['[[package]]\nname = "own"\nversion = "0.1.0"\n']
        for name, text in (("b", b"// b"), ("a", b"// a")):
            data = crate(f"{name}-1.0.0", text)
            self.net[f"https://static.crates.io/crates/{name}/{name}-1.0.0.crate"] = data
            rows.append(f'[[package]]\nname = "{name}"\nversion = "1.0.0"\nsource = "{source}"\nchecksum = "{sum_ or hashlib.sha256(data).hexdigest()}"\n')
        return self.write("Cargo.lock", "\n".join(rows))

    def test_crates_the_same_twice_and_as_cargo_wants_them(self):
        lock, one, two = self.lock(), self.out("one"), self.out("two")
        fetch.crates(one, lock)
        fetch.crates(two, lock)
        with open(f"{one}/crates.tar", "rb") as a, open(f"{two}/crates.tar", "rb") as b:
            self.assertEqual(a.read(), b.read())
        with tarfile.open(f"{one}/crates.tar") as t:
            self.assertEqual([("a-1.0.0.crate", 0, 0), ("b-1.0.0.crate", 0, 0)], [(m.name, m.mtime, m.uid) for m in t])
        unpack.crates(f"{self.tmp}/reg", f"{one}/crates.tar")
        with open(f"{self.tmp}/reg/a-1.0.0/src/lib.rs", encoding="utf-8") as f:
            self.assertEqual("// a", f.read())
        with open(f"{self.tmp}/reg/a-1.0.0/.cargo-checksum.json", encoding="utf-8") as f:
            self.assertEqual(hashlib.sha256(self.net["https://static.crates.io/crates/a/a-1.0.0.crate"]).hexdigest(), json.load(f)["package"])
        with open(f"{self.tmp}/home/.cargo/config.toml", encoding="utf-8") as f:
            self.assertIn(f'directory = "{self.tmp}/reg"', f.read())

    def test_other_bytes_and_other_places(self):
        self.assertIn(f"not {'0' * 64}", self.refused(fetch.crates, self.out(), self.lock(sum_="0" * 64)))
        self.assertEqual([], os.listdir(f"{self.tmp}/out"))
        self.assertIn("only crates.io", self.refused(fetch.crates, f"{self.tmp}/out", self.lock(source="git+https://example.invalid/a")))

    def test_npm_takes_what_this_system_installs(self):
        def row(name, **more):
            url = f"https://registry.npmjs.org/{name}/-/{name}-1.0.0.tgz"
            self.net[url] = name.encode()
            return {"resolved": url, "integrity": "sha512-" + fetch.base64.b64encode(hashlib.sha512(name.encode()).digest()).decode(), **more}
        packages = {"": {}, "node_modules/all": row("all"), "node_modules/ours": row("ours", os=["linux"], cpu=["x64"]), "node_modules/mac": row("mac", os=["darwin"]),
                    "node_modules/arm": row("arm", cpu=["arm64"]), "node_modules/musl": row("musl", libc=["musl"]), "node_modules/most": row("most", os=["!win32"])}
        fetch.npm(self.out(), self.write("lock.json", json.dumps({"packages": packages})))
        with tarfile.open(f"{self.tmp}/out/npm.tar") as t:
            self.assertEqual(["all", "most", "ours"], [n.partition("~")[0] for n in t.getnames()])
        packages["node_modules/all"]["resolved"] = "https://example.invalid/all.tgz"
        self.assertIn("only registry.npmjs.org", self.refused(fetch.npm, f"{self.tmp}/out", self.write("lock.json", json.dumps({"packages": packages}))))

    def test_nuget(self):
        self.net["https://api.nuget.org/v3-flatcontainer/some.lib/1.2.3/some.lib.1.2.3.nupkg"] = b"x"
        fetch.nuget(self.out(), self.write("list.txt", f"# a comment\n\nSome.Lib 1.2.3 {hashlib.sha256(b'x').hexdigest()}\n"))
        unpack.nuget(f"{self.tmp}/feed", f"{self.tmp}/out/nuget.tar")
        self.assertEqual(["some.lib.1.2.3.nupkg"], os.listdir(f"{self.tmp}/feed"))
        with open(f"{self.tmp}/home/.nuget/NuGet/NuGet.Config", encoding="utf-8") as f:
            self.assertIn("<clear />", f.read())

    def test_a_list_of_files(self):
        self.net["https://example.invalid/tool"] = b"x"
        sum_ = hashlib.sha256(b"x").hexdigest()
        fetch.files(self.out(), self.write("list.txt", f"# a comment\n\nthe-tool {sum_} https://example.invalid/tool\n"))
        with tarfile.open(f"{self.tmp}/out/files.tar") as t:
            self.assertEqual(["the-tool"], t.getnames())
        for line, why in ((f"the-tool {'0' * 64} https://example.invalid/tool", "not 000"), (f"the-tool {sum_} http://example.invalid/tool", "is no line of the form"),
                          (f"the-tool {sum_[1:]} https://example.invalid/tool", "is no line of the form"), (f"{sum_} https://example.invalid/tool", "is no line of the form")):
            with self.subTest(line):
                self.assertIn(why, self.refused(fetch.files, f"{self.tmp}/out", self.write("list.txt", line)))

    def repo(self, name, files, link=None):
        env = {**os.environ, "GIT_CONFIG_GLOBAL": "/dev/null", "GIT_CONFIG_SYSTEM": "/dev/null", **{f"GIT_{w}_{k}": v for w in ("AUTHOR", "COMMITTER")
               for k, v in (("NAME", "t"), ("EMAIL", "t@example.invalid"), ("DATE", "2026-01-02T03:04:05Z"))}}
        where = f"{self.tmp}/{name}"

        def git(*args):
            return subprocess.run(["git", "-C", where, *args], env=env, check=True, capture_output=True, text=True).stdout.strip()
        os.makedirs(where)
        git("init", "-q")
        for path, text in files.items():
            self.write(f"{name}/{path}", text)
        os.chmod(f"{where}/run.sh", 0o755)
        os.symlink("run.sh", f"{where}/same")
        git("add", "-A")
        if link:
            git("update-index", "--add", "--cacheinfo", f"160000,{link[1]},{link[0]}")
        git("commit", "-q", "-m", "x")
        return where, git("rev-parse", "HEAD")

    def test_a_commit_with_its_submodule(self):
        inner, at = self.repo("inner", {"run.sh": "inner\n"})
        outer, commit = self.repo("outer", {"run.sh": "outer\n", ".gitmodules": f'[submodule "x"]\n\tpath = deep/x\n\turl = file://{inner}\n'}, ("deep/x", at))
        fetch.git(self.out(), f"file://{outer}", commit)
        with open(f"{self.tmp}/out/source.tar", "rb") as f:
            # in /: where the folder's path has more than 128 characters (TMPDIR of a run may), an older git takes the error of its getcwd for one of the number it reads
            r = subprocess.run(["git", "get-tar-commit-id"], stdin=f, capture_output=True, text=True, cwd="/")
        self.assertEqual((0, commit), (r.returncode, r.stdout.strip()), r.stderr)
        unpack.source(f"{self.tmp}/src", f"{self.tmp}/out/source.tar")
        for path, text in (("run.sh", "outer\n"), ("same", "outer\n"), ("deep/x/run.sh", "inner\n")):
            with open(f"{self.tmp}/src/{path}", encoding="utf-8") as f:
                self.assertEqual(text, f.read())
        self.assertTrue(os.access(f"{self.tmp}/src/run.sh", os.X_OK) and os.path.islink(f"{self.tmp}/src/same"))
        self.assertIn("not a full commit id", self.refused(fetch.git, f"{self.tmp}/out", f"file://{outer}", "main"))
        with mock.patch.object(fetch.time, "sleep"), contextlib.redirect_stderr(io.StringIO()):
            self.assertIn("failed", self.refused(fetch.git, f"{self.tmp}/out", f"file://{outer}", "0" * 40))

    def test_a_fork_at_the_commit_a_submodule_is_pinned_to(self):
        inner, at = self.repo("inner", {"run.sh": "inner\n"})
        fork, commit = self.repo("some/fork", {"run.sh": "outer\n", ".gitmodules": f'[submodule "x"]\n\tpath = deep/x\n\turl = file://{inner}\n'}, ("deep/x", at))
        ours, _ = self.repo("ours", {"run.sh": ""}, ("third/fork", commit))
        pin = self.write("view/third/fork.commit", f"{commit}\n")
        fetch.fork(self.out(), f"file://{fork}", pin, commit)     # as a step: the engine's file with the pin
        self.addCleanup(os.chdir, os.getcwd())
        os.chdir(ours)
        fetch.fork(self.out("two"), f"file://{fork}", "third/fork.commit", commit)   # as `fetch.py update` in a checkout
        with open(f"{self.tmp}/out/source.tar", "rb") as a, open(f"{self.tmp}/two/source.tar", "rb") as b:
            self.assertEqual(a.read(), b.read())
        unpack.source(f"{self.tmp}/src", f"{self.tmp}/out/source.tar")
        said = {}
        for n in ("COMMIT", "EPOCH", "SUBMODULES.json"):
            with open(f"{self.tmp}/src/KILN-SOURCE-{n}", encoding="utf-8") as f:
                said[n] = f.read()
        self.assertEqual((f"some/fork {commit}\n", "1767323045\n", [{"path": "deep/x", "commit": at}]), (said["COMMIT"], said["EPOCH"], json.loads(said["SUBMODULES.json"])))
        self.assertIn("third/other is no submodule here", self.refused(fetch.fork, f"{self.tmp}/two", f"file://{fork}", "third/other.commit", commit))
        self.assertIn(f"third/fork is pinned to {commit}, and the sha256 in its step is the one of {at}", self.refused(fetch.fork, f"{self.tmp}/two", f"file://{fork}", "third/fork.commit", at))

    def test_a_pin_that_moved(self):
        """The rule says it when the pin is committed, not a release that fetches; update writes the new commit and the new sum."""
        fork, old = self.repo("some/fork", {"run.sh": "old\n"})
        ours, _ = self.repo("ours", {"run.sh": ""}, ("third/fork", old))
        steps = f'[step.zero]\ncores = 1\n\n[step.two]\nrun = "pipeline/run/fetch.py fork file://{fork} third/fork.commit {old}"\nkind = "fetch"\nsha256 = "11"\n'
        self.write("ours/pipeline/steps.toml", steps)
        said = lambda *a: subprocess.run([sys.executable, f"{RUN}/fetch.py", *a], cwd=ours, capture_output=True, text=True)  # noqa: E731
        self.assertEqual((0, ""), (said("pins").returncode, said("pins").stderr))
        new = "1" * 40
        subprocess.run(["git", "update-index", "--cacheinfo", f"160000,{new},third/fork"], cwd=ours, check=True)
        r = said("pins")
        self.assertEqual((1, True), (r.returncode, f"third/fork is pinned to {new}, and the sha256 in [step.two] is the one of {old}" in r.stderr), r.stderr)
        self.write("ours/pipeline/steps.toml", steps.replace(old, new))
        subprocess.run(["git", "update-index", "--cacheinfo", f"160000,{old},third/fork"], cwd=ours, check=True)
        os.makedirs(f"{ours}/pipeline/run")
        os.symlink(f"{RUN}/fetch.py", f"{ours}/pipeline/run/fetch.py")
        r = said("update", "two")
        self.assertEqual(0, r.returncode, r.stderr)
        self.assertEqual((0, ""), (said("pins").returncode, said("pins").stderr))
        with open(f"{ours}/pipeline/steps.toml", encoding="utf-8") as f:
            text = f.read()
        self.assertIn(old, text)
        self.assertNotIn('"11"', text)

    def test_update_writes_the_new_sum_of_one_step(self):
        self.write("pipeline/run/made.py", "import os\nopen(os.environ['PIPE_OUT'] + '/f', 'w').write('new')\n")
        steps = '[step.one]\nrun = "pipeline/run/made.py"\nkind = "fetch"\nsha256 = "00"\n\n[step.two]\nrun = "pipeline/run/made.py"\nkind = "fetch"\nsha256 = "11"\n'
        self.write("pipeline/steps.toml", steps)
        subprocess.run([sys.executable, f"{RUN}/fetch.py", "update", "two"], cwd=self.tmp, check=True, capture_output=True)
        with open(f"{self.tmp}/pipeline/steps.toml", encoding="utf-8") as f:
            self.assertEqual(steps.replace('"11"', f'"{hashlib.sha256(b"new").hexdigest()}"'), f.read())


if __name__ == "__main__":
    unittest.main()
