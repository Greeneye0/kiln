#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The files of a release that come early (lib/early_files.py, lib/early-files.sh): what the machine that builds gives out, and how the PC
takes it. The machine is a folder here, SSH a script that can be cut; rsync is the real one. No network.
Run: python3 -I tools/release/test_early_files.py"""
import contextlib
import hashlib
import json
import os
import re
import shutil
import signal
import subprocess
import sys
import tempfile
import time
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
LIB = f"{HERE}/lib"
sys.path.insert(0, LIB)
import early_files  # noqa: E402

COMMIT, V = "a" * 40, "1.2.3-dev.4"
STAGES = "export cli runtime launcher-linux launcher-linux-final launcher-windows sdk samples folder".split()
L = f"kiln-launcher_{V}"
GIVEN = {   # stage -> {final name: the file in the work folder (w) or the build folder (o)}
    "export": {f"source/kiln-{V}-src.tar.gz": f"w/source/kiln-{V}-src.tar.gz", "source/shroudforge-kiln-0-src.tar.gz": "w/source/shroudforge-kiln-0-src.tar.gz"},
    "cli": {"runtime/kilnctl": "w/linux-bin/kilnctl", "sdk/kiln": "w/linux-bin/kiln", "runtime/kilnctl.exe": "w/win-bin/kilnctl.exe", "sdk/kiln.exe": "w/win-bin/kiln.exe"},
    "runtime": {f"runtime/kiln-runtime-{V}.{ext}": f"w/dist/kiln-runtime-{V}.{ext}" for ext in ("zip", "tar.zst")},
    "launcher-linux": {f"linux/{L}_amd64.deb": f"o/bundles/linux/Kiln Launcher_{V}_amd64.deb", "THIRD-PARTY-NOTICES.txt": "w/notices/THIRD-PARTY-NOTICES.txt"},
    "launcher-linux-final": {f"linux/{L}_amd64.AppImage": f"o/bundles/linux/Kiln Launcher_{V}_amd64.AppImage",
                             f"nexus/linux/{L}_amd64.AppImage": f"o/bundles/linux-nexus/Kiln Launcher_{V}_amd64.AppImage",
                             f"nexus/linux/{L}_amd64.deb": f"o/bundles/linux-nexus/Kiln Launcher_{V}_amd64.deb"},
    "launcher-windows": {f"windows/{L}_x64-setup.exe": "o/bundles/windows/kiln-launcher-setup.exe",
                         f"nexus/windows/{L}_x64-setup.exe": "o/bundles/windows-nexus/kiln-launcher-setup.exe"},
    "sdk": {f"sdk/Kiln.Sdk.{V}.nupkg": f"o/nuget/Kiln.Sdk.{V}.nupkg", "sdk/kiln-vscode-0.1.0.vsix": "o/vscode/kiln-vscode-0.1.0.vsix"},
    "samples": {"samples/a.zip": "w/samples/a.zip", "samples/b.zip": "w/samples/b.zip"},
}
PROGRAMS = ("kilnctl", "kiln", ".AppImage")
LAST = {f"windows/{L}_x64-setup.exe.sig": b"a signature", "sdk/api/index.html": b"<html>", "sdk/api/a/b.html": b"<html>b", "README.txt": b"read me"}


def sha(b):
    return hashlib.sha256(b).hexdigest()


def put(path, data, mode=0o644, when=None):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "wb") as f:
        f.write(data)
    os.chmod(path, mode)
    if when:
        os.utime(path, (when, when))


def tree(root):
    """{path: (mode, content)}"""
    out = {}
    for d, _, names in os.walk(root):
        for n in names:
            with open(os.path.join(d, n), "rb") as f:
                out[os.path.relpath(os.path.join(d, n), root)] = (os.stat(os.path.join(d, n)).st_mode & 0o777, f.read())
    return out


class Build(unittest.TestCase):
    """The machine: release.sh's folders with made-up files, and early-files.sh as release.sh calls it."""

    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.d = os.path.realpath(tmp.name)
        self.vm, self.work, self.out = f"{self.d}/vm", f"{self.d}/vm/work", f"{self.d}/vm/out"
        for files in GIVEN.values():
            for name, source in files.items():
                put(self.at(source), f"content of {name}".encode(), 0o755 if source.endswith(PROGRAMS) else 0o644, when=1700000000)
        put(f"{self.work}/symbols/core/kiln-core.pdb", b"symbols", when=1700000001)
        put(f"{self.work}/api-index/artifacts/bin/Kiln.Api/Kiln.Api.xml", b"<doc/>", when=1700000002)
        put(f"{self.work}/api-index/artifacts/bin/Kiln.Api/Kiln.Api.dll", b"not asked for")

    def at(self, source):
        return f"{self.work}/{'out/' if source[0] == 'o' else ''}{source[2:]}"

    def sh(self, script, **more):
        """Lines of release.sh, which ends at the first command that fails (set -e)."""
        values = {"name": V, "version": V, "launcher_only": 0, "skip_windows": 0, "nexus_build": 1, "full": COMMIT, **more}
        r = subprocess.run(["bash", "-c", f"""set -euo pipefail
            {' '.join(f'{k}={v}' for k, v in values.items())} work={self.work} out={self.out} lib={LIB} log={self.vm}/log
            KILN_OUT=$work/out KILN_SDK_VERSION=$version lin=$work/out/bundles/linux linux_bin=$work/linux-bin win_bin=$work/win-bin
            notices=$work/notices/THIRD-PARTY-NOTICES.txt
            note() {{ echo "$*" | tee -a "$log"; }}
            source "$lib/early-files.sh"
            {script}
            echo "the release goes on" """], capture_output=True, text=True, timeout=60)
        self.assertEqual((0, "", "the release goes on"), (r.returncode, r.stderr, r.stdout.splitlines()[-1]), r.stdout + r.stderr)
        return r.stdout.removesuffix("the release goes on\n")

    def assemble(self, stages=STAGES[:-1], last=LAST):
        """The finished folder: the stages' files as cp and install put them there, now, and the ones that only this stage makes."""
        for s in stages:
            for name, source in GIVEN[s].items():
                with open(self.at(source), "rb") as f:
                    put(f"{self.out}/{name}", f.read(), 0o755 if source.endswith(PROGRAMS) else 0o644)
        for name, data in last.items():
            put(f"{self.out}/{name}", data)
        self.sums()

    def sums(self):
        subprocess.run([sys.executable, "-I", f"{LIB}/release.py", "sums", self.out], check=True, stdout=subprocess.DEVNULL)

    def listed(self, name, folder="lists"):
        with open(f"{self.work}/early/{folder}/{name}.json", encoding="utf-8") as f:
            return json.load(f)

    def times(self, root):
        return {p: os.stat(f"{root}/{p}").st_mtime_ns for p in tree(root)}

    def whole(self):
        self.assemble()
        return self.sh("early_begin; for s in preflight " + " ".join(STAGES) + "; do early_stage $s; done")


class GivenOut(Build):
    def test_every_stage_under_its_final_names(self):
        self.assertEqual("", self.whole())
        for s, files in GIVEN.items():
            rows = self.listed(s)["inputs"]["release"]
            self.assertEqual({n: ["755" if src.endswith(PROGRAMS) else "644", sha(f"content of {n}".encode())] for n, src in files.items()},
                             {p: [m, h] for p, m, h in rows}, s)
        folder = self.listed("folder")
        self.assertEqual({"schema": 1, "stage": "folder", "commit": COMMIT}, {k: folder[k] for k in ("schema", "stage", "commit")})
        self.assertEqual(tree(self.out), tree(f"{self.work}/early/release"))
        self.assertEqual(sorted(tree(self.out)), [r[0] for r in folder["inputs"]["release"]])
        self.assertEqual(["core/kiln-core.pdb"], [r[0] for r in self.listed("symbols", "files")["files"]])
        self.assertEqual(["Kiln.Api/Kiln.Api.xml"], [r[0] for r in self.listed("api-index-xml", "files")["files"]])
        for s in STAGES:
            self.assertEqual(self.listed(s)["inputs"]["release"], [r[:3] for r in self.listed(s, "files")["files"]])
        # one time for a file, in both folders and in the lists
        times = self.times(self.out)
        self.assertEqual(times, self.times(f"{self.work}/early/release"))
        self.assertEqual(times, {r[0]: r[3] for s in STAGES for r in self.listed(s, "files")["files"]})
        self.assertEqual(1700000000 * 10**9, times["runtime/kilnctl"])
        self.assertEqual([], os.listdir(f"{self.work}/early/tmp"))

    def test_a_copy_and_not_the_stages_own_file(self):
        """The direct AppImage is packed twice into the same place."""
        self.sh("early_begin; early_stage launcher-linux-final")
        with open(self.at(f"o/bundles/linux/Kiln Launcher_{V}_amd64.AppImage"), "ab") as f:
            f.write(b"more")
        self.assertEqual(f"content of linux/{L}_amd64.AppImage".encode(), tree(f"{self.work}/early/release")[f"linux/{L}_amd64.AppImage"][1])

    def test_builds_that_lack_a_part(self):
        for more, gone, stages in (({"skip_windows": 1}, ("runtime/kilnctl.exe", "sdk/kiln.exe"), ("export", "cli")),
                                   ({"launcher_only": 1}, ("sdk/kiln", "sdk/kiln.exe"), ("cli",)),
                                   ({"nexus_build": 0}, (f"nexus/linux/{L}_amd64.deb", f"nexus/linux/{L}_amd64.AppImage", f"nexus/windows/{L}_x64-setup.exe"),
                                    ("launcher-linux-final", "launcher-windows"))):
            with self.subTest(more):
                self.assertEqual("", self.sh("early_begin; for s in cook-tools eml-inspect " + " ".join(stages) + " checks; do early_stage $s; done", **more))
                self.assertEqual({n for s in stages for n in GIVEN[s]} - set(gone), set(tree(f"{self.work}/early/release")))
        # and the folder's list says that the other stages will not come
        subprocess.run(["rm", "-rf", self.out], check=True)
        self.assemble(["cli"])
        self.assertEqual("", self.sh("early_begin; early_stage cli; early_stage folder"))
        for d in ("lists", "files"):
            self.assertEqual({f"{s}.json" for s in STAGES}, set(os.listdir(f"{self.work}/early/{d}")))
        self.assertEqual([], self.listed("samples")["inputs"]["release"])

    def test_the_names_of_a_test_build(self):
        self.sh("early_begin; early_stage launcher-linux; early_stage runtime", name="1.0.0-beta.2")
        self.assertEqual({"linux/kiln-launcher_1.0.0-beta.2_amd64.deb", "THIRD-PARTY-NOTICES.txt", *GIVEN["runtime"]}, set(tree(f"{self.work}/early/release")))

    def test_trouble_never_ends_the_release(self):
        os.unlink(self.at(f"o/bundles/linux/Kiln Launcher_{V}_amd64.deb"))
        said = self.sh("early_begin; early_stage launcher-linux; early_stage cli; early_failed")
        self.assertRegex(said, r"^early files: launcher-linux: .*No such file.*\. Files and checks wait for the finished folder now\n$")
        self.assertEqual([], os.listdir(f"{self.work}/early/lists"), "a stage was still given out after the trouble")

    def test_a_full_disk_never_ends_the_release(self):
        """Not even the reason can be written down. The copies go, they take 2 GB."""
        said = self.sh("early_begin; early_stage cli; printf() { return 1; }; python3() { echo 'No space left on device'; return 1; }; "
                       "early_stage runtime; early_stage samples; early_failed")
        self.assertEqual("early files: runtime: No space left on device. Files and checks wait for the finished folder now\n", said)
        self.assertEqual({"lists", "files", "failed"}, set(os.listdir(f"{self.work}/early")))
        self.assertEqual(["cli.json"], os.listdir(f"{self.work}/early/lists"))
        said = self.sh("mkdir() { echo 'mkdir: No space left on device' >&2; return 1; }; early_begin; early_stage cli; early_failed")
        self.assertEqual("early files: mkdir: No space left on device. Files and checks wait for the finished folder now\n", said)

    def test_a_link_to_a_folder_is_no_file_of_a_release(self):
        self.assemble()
        os.symlink("/tmp", f"{self.out}/sdk/more")
        self.assertIn("sdk/more is a link", self.sh("early_begin; for s in " + " ".join(STAGES) + "; do early_stage $s; done"))

    def test_the_folder_that_was_checked(self):
        """What lib/pipe_checks.py asks before the lines of a run beside the build count."""
        self.whole()
        listed = f"{self.work}/early/lists/folder.json"
        early_files.same(listed, self.out)
        name = f"runtime/kiln-runtime-{V}.zip"
        st = os.stat(f"{self.out}/{name}")
        with open(f"{self.out}/{name}", "rb") as f:
            as_it_was = f.read()
        for words, change, back in (
                (f"{name} in the folder is another file than the one that was checked", lambda: put(f"{self.out}/{name}", as_it_was[::-1]), lambda: put(f"{self.out}/{name}", as_it_was)),
                (f"{name} in the folder is another file", lambda: os.chmod(f"{self.out}/{name}", 0o755), lambda: os.chmod(f"{self.out}/{name}", 0o644)),
                ("new.txt is in the folder, and no check beside the build looked at it", lambda: put(f"{self.out}/new.txt", b""), lambda: os.unlink(f"{self.out}/new.txt")),
                (f"{name} is not in the folder, and was checked", lambda: os.unlink(f"{self.out}/{name}"), lambda: put(f"{self.out}/{name}", as_it_was)),
                ("cannot be read", lambda: os.rename(listed, listed + "x"), lambda: os.rename(listed + "x", listed))):
            with self.subTest(words):
                change()
                if os.path.exists(f"{self.out}/{name}"):
                    os.utime(f"{self.out}/{name}", ns=(st.st_atime_ns, st.st_mtime_ns))   # its size and its time say nothing
                with self.assertRaisesRegex(early_files.Trouble, re.escape(words)):
                    early_files.same(listed, self.out)
                back()
                early_files.same(listed, self.out)

    def test_the_finished_folder_holds_another_file_than_the_one_given_out(self):
        for what, change in (("another file than the one that was given out", lambda: put(f"{self.out}/sdk/kiln", b"built again", 0o755)),
                             ("another file than the one that was given out", lambda: os.chmod(f"{self.out}/sdk/kiln", 0o644)),
                             ("not in the finished folder", lambda: os.unlink(f"{self.out}/sdk/kiln"))):
            with self.subTest(what):
                self.assemble()
                self.sh("early_begin; for s in " + " ".join(STAGES[:-1]) + "; do early_stage $s; done")
                change()
                self.sums()
                self.assertIn(f"folder: early_files.py folder: sdk/kiln: {what}".replace("kiln: another", "kiln in the finished folder is another"), self.sh("early_stage folder"))
                self.assertNotIn("folder.json", os.listdir(f"{self.work}/early/lists") + os.listdir(f"{self.work}/early/files"))

    def test_a_file_that_sha256sums_does_not_name(self):
        self.assemble()
        put(f"{self.out}/extra.txt", b"x")
        self.assertIn("extra.txt: not in SHA256SUMS", self.sh("early_begin; early_stage folder"))

    def test_the_same_stages_as_release_sh_and_the_pc(self):
        with open(f"{HERE}/release.sh", encoding="utf-8") as f:
            made = set(re.findall(r"^\s*(?:if .*)?stage_done ([a-z-]+)", f.read(), re.M))
        with open(f"{LIB}/early-files.sh", encoding="utf-8") as f:
            self.assertEqual(STAGES, re.search(r"^early_stages=\((.*?)\)", f.read(), re.M)[1].split())
        self.assertLessEqual(set(STAGES) - {"export"}, made)
        self.assertEqual({"cook-tools", "eml-inspect"}, made - set(STAGES) - {"checks"}, "a new stage of release.sh: does it make files of the release?")
        with open(f"{LIB}/remote-early.sh", encoding="utf-8") as f:
            self.assertEqual(STAGES, json.loads(re.search(r'"stages": (\[.*?\])', f.read())[1]))
        with open(f"{HERE}/../../pipeline/steps.toml", encoding="utf-8") as f:
            self.assertEqual(STAGES, re.findall(r"^\[stage\.(.*?)\]", f.read(), re.M))


class Pc(Build):
    def setUp(self):
        super().setUp()
        # `cut`: a line for each of the next transfers, how many bytes come before the connection is gone; `dead`: no connection
        put(f"{self.d}/bin/ssh", f"""#!/usr/bin/env bash
shift
[[ ! -e {self.d}/dead ]] || exit 255
echo "$*" >>{self.d}/asked
if [[ -e {self.d}/cut && $* == rsync* ]]; then n=$(sed -n 1p {self.d}/cut); sed -i 1d {self.d}/cut; [[ -s {self.d}/cut ]] || rm {self.d}/cut
  bash -c "$*" | python3 -I {self.d}/bin/first.py "$n" || kill -9 $$; exit; fi
exec bash -c "$*"
""".encode(), 0o755)
        put(f"{self.d}/bin/first.py", b"""import os, sys, time   # not head(1): it keeps bytes for itself until it has many
n = int(sys.argv[1])
while n > 0 and (b := os.read(0, min(n, 65536))):
    n -= os.write(1, b)
if n == 0:
    time.sleep(0.5)   # what is on its way arrives
    sys.exit(1)
""")
        real = subprocess.run(["bash", "-c", "command -v rsync"], capture_output=True, text=True, check=True).stdout.strip()
        put(f"{self.d}/path/rsync", f'#!/bin/sh\n[ "$1" = --server ] || echo "$*" >>{self.d}/rsyncs\nexec {real} "$@"\n'.encode(), 0o755)
        self.pc = f"{self.d}/pc"
        put(f"{self.pc}/r/signed.jsonl", b"{}\n")
        put(f"{self.pc}/r/embedded.pub", b"a key\n")
        self.c = {"ssh": [f"{self.d}/bin/ssh"], "host": "vm", "early": f"{self.work}/early", "commit": COMMIT, "to": f"{self.pc}/got",
                  "arriving": f"{self.pc}/arriving", "lock": f"{self.pc}/lock", "lock_s": 10, "stages": STAGES,
                  "also": {"symbols": f"{self.pc}/symbols", "api-index-xml": f"{self.pc}/xml"}, "lists": f"{self.pc}/lists",
                  "relay": {"signed.jsonl": f"{self.pc}/r/signed.jsonl", "updater.pub": f"{self.pc}/r/embedded.pub"}, "relay_to": f"{self.pc}/relay",
                  "ended": f"{self.pc}/ended", "game": f"{self.d}/last-game", "game_kbps": 200, "pause_s": 0.05, "give_up_s": 20}
        self.procs = []

    def tearDown(self):
        for p in self.procs:
            if p.poll() is None:
                p.kill()
            p.wait()

    def begin(self, **more):
        os.makedirs(self.c["lists"], exist_ok=True)
        put(f"{self.pc}/pull.json", json.dumps({**self.c, **more}).encode())
        with open(f"{self.pc}/log", "ab") as log:
            p = subprocess.Popen([sys.executable, "-I", f"{LIB}/early_files.py", "pull", f"{self.pc}/pull.json"], stdout=log, stderr=log,
                                 env={**os.environ, "PATH": f"{self.d}/path:{os.environ['PATH']}"})
        self.procs.append(p)
        return p

    def log(self):
        with open(f"{self.pc}/log", encoding="utf-8") as f:
            return f.read()

    def ends(self, p, want):
        self.assertEqual(want, p.wait(timeout=40), self.log())
        return self.log()

    def until(self, cond, seconds=20):
        end = time.time() + seconds
        while not cond():
            self.assertLess(time.time(), end, self.log())
            time.sleep(0.02)

    def big(self, megabytes=3):
        """The runtime zip, as large and as random as needed for a transfer that lasts."""
        put(self.at(GIVEN["runtime"][f"runtime/kiln-runtime-{V}.zip"]), os.urandom(megabytes << 20))

    def is_whole(self):
        self.assertEqual(tree(self.out), tree(self.c["to"]))
        asked = subprocess.run(["rsync", "-ani", "--delete", f"{self.out}/", f"{self.c['to']}/"], capture_output=True, text=True, check=True).stdout
        self.assertEqual("", asked, "the last look (fetch_folder) would still have something to do")


class Fetched(Pc):
    def test_file_by_file_while_it_is_built(self):
        self.assemble()
        p = self.begin()
        self.sh("early_begin; early_stage cli")
        self.until(lambda: os.path.exists(f"{self.c['lists']}/cli.json"))
        self.assertEqual(set(GIVEN["cli"]), set(tree(self.c["to"])))
        look = {n: os.stat(f"{self.c['to']}/{n}") for n in GIVEN["cli"]}
        self.assertIsNone(p.poll())
        self.sh("for s in preflight " + " ".join(s for s in STAGES if s != "cli") + "; do early_stage $s; done")
        self.ends(p, 0)
        self.is_whole()
        for n, st in look.items():   # the checks here begin once it is listed, and end the run when a file is not as it was
            now = os.stat(f"{self.c['to']}/{n}")
            self.assertEqual((st.st_ino, st.st_mtime_ns, st.st_size), (now.st_ino, now.st_mtime_ns, now.st_size), n)
        for s in STAGES[:-1]:
            with open(f"{self.c['lists']}/{s}.json", encoding="utf-8") as f:
                self.assertEqual(self.listed(s), json.load(f))
        with open(f"{self.c['lists']}/folder.json", encoding="utf-8") as f:
            self.assertEqual([["signed.jsonl", "644", sha(b"{}\n")], ["updater.pub", "644", sha(b"a key\n")]], json.load(f)["inputs"]["relay"])
        self.assertEqual({"signed.jsonl", "updater.pub"}, set(os.listdir(self.c["relay_to"])))
        self.assertEqual({"core/kiln-core.pdb": (0o644, b"symbols")}, tree(f"{self.pc}/symbols"))
        self.assertEqual({"Kiln.Api/Kiln.Api.xml": (0o644, b"<doc/>")}, tree(f"{self.pc}/xml"))
        self.assertEqual(1700000001, os.stat(f"{self.pc}/symbols/core/kiln-core.pdb").st_mtime)
        self.assertFalse(os.path.exists(self.c["arriving"]))

    def test_a_cut_connection_goes_on_where_it_was(self):
        self.big()
        self.whole()
        put(f"{self.d}/cut", f"{2 << 20}\n{3 << 19}\n".encode())   # 2 MB of the 3; the second time 1.5 MB are enough for the rest, not for all
        p = self.begin(stages=["runtime", "folder"], pause_s=1)
        partial, final = f"{self.c['arriving']}/runtime/kiln-runtime-{V}.zip", f"{self.c['to']}/runtime/kiln-runtime-{V}.zip"
        self.until(lambda: "trying again" in self.log())
        self.assertFalse(os.path.exists(final), "half a file has the name of a whole one")
        self.until(lambda: os.path.getsize(partial) > 1 << 20, 5)   # rsync's second process still writes what had come
        self.assertEqual(1, self.ends(p, 0).count("trying again"))
        self.assertFalse(os.path.exists(f"{self.d}/cut"))
        self.is_whole()

    def test_a_machine_that_is_away_for_a_while_and_one_that_never_comes_back(self):
        self.whole()
        put(f"{self.d}/dead", b"")
        p = self.begin()
        self.until(lambda: "trying again" in self.log())
        os.unlink(f"{self.d}/dead")
        self.ends(p, 0)
        self.is_whole()
        put(f"{self.d}/dead", b"")
        self.assertIn("given up: the machine did not answer", self.ends(self.begin(give_up_s=0.3), 3))

    def test_a_file_that_is_not_what_its_list_says(self):
        self.whole()
        put(f"{self.work}/early/release/samples/a.zip", b"somebody else's")
        p = self.begin()
        self.assertIn("given up: samples/a.zip arrived 3 times, and never as its list says", self.ends(p, 3))
        self.assertNotIn("samples/a.zip", tree(self.c["to"]))
        self.assertNotIn("samples.json", os.listdir(self.c["lists"]))

    def test_a_stage_that_was_built_again_replaces_its_files_and_the_others_stay(self):
        self.whole()
        self.ends(self.begin(), 0)
        kept = os.stat(f"{self.c['to']}/runtime/kilnctl").st_ino
        put(f"{self.c['to']}/of-an-earlier-build.txt", b"x")
        put(f"{self.d}/rsyncs", b"")
        put(self.at(GIVEN["samples"]["samples/a.zip"]), b"mended")   # release.sh --resume after a red check
        self.whole()
        self.ends(self.begin(), 0)
        self.is_whole()
        self.assertEqual(b"mended", tree(self.c["to"])["samples/a.zip"][1])
        self.assertEqual(kept, os.stat(f"{self.c['to']}/runtime/kilnctl").st_ino)
        with open(f"{self.d}/rsyncs", encoding="utf-8") as f:
            self.assertEqual(3, len(f.readlines()), "samples, what the folder has new, and the last look")

    def test_the_owner_plays(self):
        self.big()
        self.whole()
        put(f"{self.d}/last-game", b"")
        p = self.begin(stages=["runtime", "folder"])
        self.until(lambda: os.path.exists(self.c["arriving"]))
        time.sleep(1.5)
        self.assertIsNone(p.poll(), "3 MB at 200 KB/s take 15 s")
        self.assertNotIn("runtime.json", os.listdir(self.c["lists"]))
        os.utime(f"{self.d}/last-game", (1, 1))
        t0 = time.time()
        self.ends(p, 0)
        self.assertLess(time.time() - t0, 6)
        self.assertIn("no game any more: at full speed", self.log())
        self.is_whole()
        with open(f"{self.d}/rsyncs", encoding="utf-8") as f:
            runs = f.readlines()
        self.assertIn("--bwlimit=200 ", runs[0])
        self.assertNotIn("--bwlimit", "".join(runs[1:]))

    def test_a_game_begins(self):
        self.big(40)
        self.whole()
        with open(f"{self.d}/path/rsync", encoding="utf-8") as f:
            slow = f.read().replace('exec ', '[ "$1" = --timeout=60 ] && set -- --bwlimit=4000 "$@"\nexec ')
        put(f"{self.d}/path/rsync", slow.encode(), 0o755)   # so that there is time for a game to begin
        p = self.begin(stages=["runtime", "folder"])
        self.until(lambda: os.path.exists(f"{self.c['arriving']}/runtime"))
        put(f"{self.d}/last-game", b"")
        self.until(lambda: "a game runs: slower from here" in self.log())
        self.until(lambda: "--bwlimit=200 " in open(f"{self.d}/rsyncs", encoding="utf-8").read())
        p.terminate()
        self.assertEqual(143, p.wait(timeout=10))

    def test_killed_and_started_again(self):
        self.big()
        self.whole()
        put(f"{self.d}/last-game", b"")
        for how, left in ((signal.SIGTERM, False), (signal.SIGKILL, True)):   # killed hard, its transfer still writes for a moment
            with self.subTest(how):
                put(f"{self.d}/rsyncs", b"")
                p = self.begin(stages=["runtime", "folder"])
                self.until(lambda: os.path.getsize(f"{self.d}/rsyncs"))
                time.sleep(0.5)
                p.send_signal(how)
                p.wait(timeout=10)
                self.assertNotIn(f"runtime/kiln-runtime-{V}.zip", tree(self.c["to"]))
        self.assertIn("a transfer of an earlier run still writes here", self.ends(self.begin(lock_s=1), 3))
        os.utime(f"{self.d}/last-game", (1, 1))
        self.ends(self.begin(stages=["runtime", "folder"], lock_s=40), 0)
        self.is_whole()

    def test_a_machine_that_names_other_places(self):
        def lists(**change):
            put(f"{self.work}/early/files/cli.json", json.dumps({"schema": 1, "name": "cli", "commit": COMMIT, "folder": f"{self.work}/early/release",
                                                                 "files": [], **change}).encode())
        for path in ("../outside", "/tmp/outside", "a/../../outside", "a//b", "a\nb", ""):
            with self.subTest(path):
                lists(files=[[path, "644", "0" * 64, 1]])
                self.assertIn("the list cli from the machine is no list of its files", self.ends(self.begin(), 3))
                self.assertEqual({}, tree(self.c["to"]))
        self.assertFalse(os.path.exists(f"{self.pc}/outside"))
        for change in ({"files": 7}, {"files": [["a", "777", "0" * 64, 1]]}, {"files": [["a", "644", "0" * 64]]}, {"name": "export"}, {"schema": 2}, {"folder": None}):
            with self.subTest(change):
                lists(**change)
                self.assertIn("the list cli from the machine is no list of its files", self.ends(self.begin(), 3))

    def test_a_list_that_is_cut_off(self):
        self.whole()
        at = f"{self.work}/early/files/folder.json"
        with open(at, "rb") as f:
            text = f.read()
        put(at, text[:len(text) // 2])
        self.assertIn("the list folder from the machine is no list of its files", self.ends(self.begin(), 3))

    def test_nothing_is_written_through_a_link(self):
        """A copy of the whole folder brings links as they are, and --resume goes on in it."""
        self.whole()
        os.makedirs(f"{self.d}/elsewhere")
        for to in (self.c["to"], self.c["also"]["symbols"], self.c["arriving"]):
            os.makedirs(to)
        os.symlink(f"{self.d}/elsewhere", f"{self.c['to']}/linux")
        os.symlink(f"{self.d}/elsewhere", f"{self.c['also']['symbols']}/core")
        os.symlink(f"{self.d}/elsewhere", f"{self.c['arriving']}/runtime")
        self.ends(self.begin(), 0)
        self.assertEqual([], os.listdir(f"{self.d}/elsewhere"))
        self.is_whole()

    def test_a_list_of_another_commit(self):
        self.whole()
        self.assertIn(f"is of another commit than {'b' * 40}", self.ends(self.begin(commit="b" * 40), 3))

    def test_a_later_stage_that_lists_another_file(self):
        self.whole()
        at = f"{self.work}/early/files/folder.json"
        d = self.listed("folder", "files")
        name = next(r[0] for r in d["files"][::-1] if r[0] in GIVEN["cli"])
        next(r for r in d["files"] if r[0] == name)[2] = "0" * 64
        put(at, json.dumps(d).encode())
        self.assertIn(f"{name}: folder lists another file than an earlier stage", self.ends(self.begin(), 3))

    def test_the_build_gives_up_or_ends(self):
        self.whole()
        os.unlink(f"{self.work}/early/files/folder.json")
        p = self.begin()
        self.until(lambda: os.path.exists(f"{self.c['lists']}/samples.json"))
        self.assertIsNone(p.poll())
        put(self.c["ended"], b"")
        self.assertIn("given up: the build ended, and it never listed folder", self.ends(p, 3))
        os.unlink(self.c["ended"])
        put(f"{self.work}/early/failed", b"sdk: no space\x1b[2J left\n")
        said = self.ends(self.begin(), 3)
        self.assertIn("the machine stopped giving files out early: sdk: no space [2J left", said)


class BesideTheBuild(Pc):
    """lib/remote-early.sh as remote-build.sh calls it: the files come and are checked while the build runs. The engine is the real one, its
    checks are made up."""
    CHECKS = {"check-sums": "release:**", "pc-signed": "relay:signed.jsonl", "pc-scan": "release:samples/*"}

    def setUp(self):
        super().setUp()
        self.repo = f"{self.d}/repo"
        shutil.copytree(f"{HERE}/../pipe", f"{self.repo}/tools/pipe", ignore=shutil.ignore_patterns("tests", "__pycache__"))
        put(f"{self.repo}/.gitignore", b"__pycache__/\n")
        self.steps()
        put(f"{self.d}/secret", b"correct-horse-battery\n", 0o600)
        # as `ssh`, with options before the machine's name
        put(f"{self.d}/bin/ssh2", f"""#!/usr/bin/env bash
[[ $* != *"-O exit"* ]] || exit 0
echo "$*" | grep -o 'ControlPath=[^ ]*' >>{self.d}/paths
while [[ $1 != vm ]]; do shift; done
exec {self.d}/bin/ssh "$@"
""".encode(), 0o755)

    def steps(self, more="", **scripts):
        text = ["schema = 1", "[settings]", 'unnamed_paths = "off"', "[input.release]", "why = 'x'", "[input.relay]", "why = 'x'", more,
                "[target.pc-checks]", "why = 'x'", f"steps = {json.dumps(list(self.CHECKS))}", *(f"[stage.{s}]\nwhy = 'x'" for s in STAGES)]
        for name, src in self.CHECKS.items():
            text.append(f"[step.{name}]\nrun = 'run/{name}.sh'\nwhy = 'the text of {name}'\nkind = 'check'\nsrc = ['{src}']\nram_gb = 0.25\nlimit_s = 50\n"
                        "env = ['KILN_SECRET_FILES', 'KILN_SECRET_SET']" + ("\ndeps = ['stage:samples']" if name == "pc-scan" else ""))
            put(f"{self.repo}/run/{name}.sh", f"#!/usr/bin/env bash\necho {name} >>{self.d}/began\n{scripts.get(name.replace('-', '_'), 'true')}\n".encode(), 0o755)
        put(f"{self.repo}/pipeline/steps.toml", "\n".join(text).encode())
        subprocess.run(["bash", "-c", "git init -q; git add -A; git -c user.name=t -c user.email=t@example.invalid commit -qm x"], cwd=self.repo, check=True)

    PLAYS = "sleep() { command sleep 0.2; }"   # its looks for a game, in less time
    NO_SCOPE = "remote-build: systemd gives no scope here, so a game does not stop the checks on this PC"   # so it is on a machine without a login session

    def remote_build(self, before_end="", old_way="", before_lines="", **more):
        """The part of remote-build.sh that lib/remote-early.sh is for. The build has ended when the file `built` is there."""
        env = {k: v for k, v in os.environ.items() if not k.startswith("PIPE_")}
        p = subprocess.Popen(["bash", "-c", f"""set -euo pipefail
            r={self.pc}/r got={self.pc}/got work={self.pc}/work vm_work={self.work} full={COMMIT} tools={self.d}/tools host=vm lib={LIB} repo={self.repo} test=
            ssh=({self.d}/bin/ssh2 -o ControlPath={self.d}/control) secret_files=({self.d}/secret {self.d}/not-there)
            mkdir -p "$work" "$tools/.run"
            early_stop() {{ :; }}
            before_check() {{ :; }}
            low=(env)
            trap early_stop EXIT
            {self.PLAYS}
            source "$lib/remote-early.sh"
            early_begin || {{ echo "not early"; exit 0; }}
            until [[ -e {self.d}/built ]]; do sleep 0.05; done
            {before_end}
            early_end && echo "the folder is here" || {{ early_old_way; echo "the old way"; {old_way}
              exit 0; }}
            {before_lines}
            early_lines || {{ before_check; echo "check it the old way"; }} """], env={**env, "PATH": f"{self.d}/path:{env['PATH']}", "PIPE_SEAL": "test", "PIPE_CLASS": "test", **more},
                             stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, start_new_session=True)
        self.procs.append(p)
        self.addCleanup(self.nothing_left, p.pid)
        return p

    def left(self):
        left = []
        for pid in filter(str.isdigit, os.listdir("/proc")):
            try:
                with open(f"/proc/{pid}/cmdline", "rb") as f:
                    if self.d.encode() in f.read():
                        left.append(int(pid))
            except (FileNotFoundError, ProcessLookupError, PermissionError):
                pass
        return left

    def nothing_left(self, session):
        left = self.left()
        for pid in left:
            with contextlib.suppress(ProcessLookupError):
                os.kill(pid, signal.SIGKILL)
        self.assertEqual([], left, "still there after the release")

    def said(self, p):
        put(f"{self.d}/built", b"")
        out = p.communicate(timeout=90)[0]
        self.assertEqual(0, p.returncode, out + self.log())
        return [x for x in out.splitlines() if x != self.NO_SCOPE]

    def read(self, name):
        with open(f"{self.pc}/{name}", encoding="utf-8") as f:
            return f.read()

    def log(self):
        return "".join(self.read(f) for f in ("r/early.log", "r/early/checks.txt") if os.path.exists(f"{self.pc}/{f}"))

    def began(self):
        try:
            with open(f"{self.d}/began", encoding="utf-8") as f:
                return f.read().split()
        except FileNotFoundError:
            return []

    LINES = [f"PASS  the text of {n}" for n in CHECKS]

    def test_checked_as_the_files_come(self):
        self.assemble()
        p = self.remote_build()
        self.sh("early_begin; early_stage samples")
        self.until(lambda: self.began() == ["pc-scan"], 40)
        self.assertEqual(set(GIVEN["samples"]), set(tree(f"{self.pc}/got")))
        self.sh("for s in " + " ".join(s for s in STAGES if s != "samples") + "; do early_stage $s; done")
        said = self.said(p)
        self.assertRegex(said[0], r"^early files \(\d+ s\): the release folder is here$")
        self.assertEqual(["the folder is here", *self.LINES], said[1:])
        self.assertEqual(sorted(self.CHECKS), sorted(self.began()), "each ran once")
        self.assertEqual(tree(self.out), tree(f"{self.pc}/got"))
        # a connection beside the one of the signing
        with open(f"{self.d}/paths", encoding="utf-8") as f:
            self.assertEqual({f"ControlPath={self.d}/control-early"}, set(f.read().split()))

    def again(self, p):
        """The lines of the checks, without the note that a result is from an earlier run of the same release."""
        return [re.sub(r" \(as it was in \S+: pipe log \S+\)$", "", x) for x in self.said(p)[2:]]

    def test_the_secrets_themselves_are_in_no_file_of_the_run(self):
        self.steps(pc_scan='[[ $KILN_SECRET_FILES == */secret && -n $KILN_SECRET_SET ]] && grep -q horse "$KILN_SECRET_FILES"')
        self.whole()
        self.assertEqual(self.LINES, self.said(self.remote_build())[2:])
        self.assertEqual(1, subprocess.run(["grep", "-rlE", "correct-horse|" + sha(b"correct-horse-battery\n"), f"{self.pc}/r", f"{self.pc}/got"]).returncode)
        first = self.read("r/secret-set")
        self.assertEqual(0o600, os.stat(f"{self.pc}/r/secret-set").st_mode & 0o777)
        self.assertEqual(self.LINES, self.again(self.remote_build()))
        self.assertEqual((first, 1), (self.read("r/secret-set"), self.began().count("pc-scan")), "the same files and secrets: nothing is looked at again")
        put(f"{self.d}/secret", b"another-horse\n", 0o600)
        self.assertEqual(self.LINES, self.again(self.remote_build()))
        self.assertEqual(2, self.began().count("pc-scan"), "other secrets: every file is searched again")
        self.assertNotEqual(first.split()[1], self.read("r/secret-set").split()[1])

    def test_a_red_check(self):
        self.steps(pc_signed="echo a file that nobody signed; exit 1")
        self.whole()
        self.assertEqual([self.LINES[0], f"FAIL  the text of pc-signed (see pipe log pc-signed) (see {self.pc}/r/local-checks.log)", self.LINES[2]],
                         self.said(self.remote_build())[2:], self.log())
        self.assertIn("  | a file that nobody signed", self.read("r/local-checks.log"))

    def test_no_answer_about_the_files_is_no_line(self):
        answers = """echo '{"verdict": "%s", "message": "x"}' >$PIPE_REPORT; exit 1"""
        for what, words, kind in (("the step files are wrong", "no run|earlier one", dict(more="[step.x]\nrun = 5")),
                                  ("no network", "INFRA: INFRA  the text of pc-signed", dict(pc_signed=answers % "INFRA")),
                                  ("it could not decide", "UNSURE: UNSURE  the text of pc-signed", dict(pc_signed=answers % "UNSURE")),
                                  ("it wrote into its input", "BROKEN: BROKEN  the text of pc-signed", dict(pc_signed="chmod u+w $PIPE_IN/relay/signed.jsonl; echo x >>$PIPE_IN/relay/signed.jsonl; exit 1"))):
            with self.subTest(what):
                self.steps(**kind)
                self.whole()
                said = self.said(self.remote_build())
                self.assertRegex(said[-2], rf"^\(the checks beside the build gave no answer: pipe_checks\.py: .*{words}.*\. They run again now; .*/checks\.txt\)$")
                self.assertEqual("check it the old way", said[-1])
                self.assertFalse([x for x in said if x.startswith(("PASS", "FAIL"))])

    def test_the_files_do_not_come_early(self):
        self.steps(pc_scan="sleep 40")
        self.whole()
        os.unlink(f"{self.work}/early/files/folder.json")
        p = self.remote_build()
        self.until(lambda: self.began() == ["pc-scan"], 40)
        put(f"{self.work}/early/failed", b"folder: no space left\n")
        said = self.said(p)
        self.assertIn("the machine stopped giving files out early: folder: no space left", said[0])
        self.assertEqual("the old way", said[1])   # and the engine and its step have ended (nothing_left)

    def test_the_folder_changes_after_its_checks(self):
        """While they stood still for a game, or by the last look at the machine's folder: green about other files is no answer."""
        self.whole()
        said = self.said(self.remote_build(before_lines=f"wait $early_checks; echo another >{self.pc}/got/samples/a.zip"))
        self.assertIn("samples/a.zip in the folder is another file than the one that was checked. They run again now", said[-2])
        self.assertEqual("check it the old way", said[-1])

    def test_the_old_way_by_the_same_rules_for_a_game(self):
        self.whole()
        put(f"{self.work}/early/failed", b"folder: no space left\n")
        put(f"{self.d}/tools/.run/last-game", b"")
        with open(f"{self.d}/rsyncs", "w", encoding="ascii"):
            pass
        p = self.remote_build(old_way=f"""pull --delete vm:{self.out}/ {self.pc}/got/; pull vm:{self.d}/not-there {self.pc}/x 2>/dev/null || echo "it says so"
            (command sleep 1; touch -d @1 {self.d}/tools/.run/last-game; echo over) & before_check; echo "a check" """)
        said = self.said(p)
        self.assertEqual(["the old way", "it says so", "(a game runs: the checks go on after it)", "over", "a check"], said[1:])
        with open(f"{self.d}/rsyncs", encoding="utf-8") as f:
            self.assertRegex(f.readlines()[-1 - 1], "^--bwlimit=2500 .* --delete ")
        self.assertEqual(tree(self.out), tree(f"{self.pc}/got"))

    def test_a_disk_that_takes_nothing(self):
        put(f"{self.d}/path/mkdir", b'#!/bin/sh\n[ -e "$2" ] || case "$*" in */lists*) echo no space >&2; exit 1;; esac\nexec /bin/mkdir "$@"\n', 0o755)
        self.assertEqual(["no space", "not early"], self.said(self.remote_build()))

    def test_a_release_that_is_killed_without_a_word(self):
        self.steps(pc_scan="sleep 40")
        self.big(8)
        self.whole()
        os.unlink(f"{self.work}/early/files/folder.json")
        p = self.remote_build()
        self.until(lambda: self.began() == ["pc-scan"], 40)
        p.kill()
        p.wait(timeout=10)
        self.until(lambda: not self.left(), 15)

    def test_a_build_that_stops_takes_everything_with_it(self):
        self.steps(pc_scan="sleep 40")
        self.whole()
        os.unlink(f"{self.work}/early/files/folder.json")
        p = self.remote_build("exit 0")
        self.until(lambda: self.began() == ["pc-scan"], 40)
        self.said(p)


if __name__ == "__main__":
    unittest.main(warnings="ignore")
