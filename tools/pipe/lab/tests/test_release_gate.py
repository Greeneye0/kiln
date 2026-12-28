# SPDX-License-Identifier: MIT
"""The steps around the labs of a release (pipeline/checks/gate.toml): what they lay out for a lab, and what they refuse."""
import importlib.util
import io
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tarfile
import tempfile
import tomllib
import unittest
import zipfile

REPO = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(REPO / "tools/pipe"))
from lab import mods  # noqa: E402

RUN = REPO / "pipeline/run"


def module(name):
    spec = importlib.util.spec_from_file_location(name.replace("-", "_"), RUN / f"{name}.py")
    m = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(m)
    return m


def packed(files):
    out = io.BytesIO()
    with zipfile.ZipFile(out, "w") as z:
        for name, data in files.items():
            z.writestr(name, data)
    return out.getvalue()


def checks(name="gate"):
    return tomllib.loads((REPO / f"pipeline/checks/{name}.toml").read_text(encoding="utf-8"))


class Folder(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.home = Path(tmp.name)
        for d in ("dep", "in/release/runtime", "in/release/source", "out", "tmp", "src"):
            (self.home / d).mkdir(parents=True)

    def put(self, path, data):
        to = self.home / path
        to.parent.mkdir(parents=True, exist_ok=True)
        to.write_bytes(data if isinstance(data, bytes) else data.encode())
        return to

    def step(self, script, *args, cwd=REPO, **env):
        h = self.home
        return subprocess.run([str(script), *args], cwd=cwd, capture_output=True, text=True, timeout=60, env={
            "PATH": os.environ["PATH"], "HOME": str(h), "TMPDIR": str(h / "tmp"), "PIPE_DEP": str(h / "dep"), "PIPE_IN": str(h / "in"), "PIPE_OUT": str(h / "out"),
            "PIPE_REPORT": str(h / "report.json"), "PIPE_SRC": str(cwd), "PYTHONDONTWRITEBYTECODE": "1", **env})


class OwnMods(Folder):
    PACKAGE = packed({"kiln.mod.json": '\ufeff{"id": "ours"}', "ours.dll": "x"})

    def lay(self, **zips):
        for name, files in zips.items():
            self.put(f"dep/fetch-mod-{name}/{name}.zip", packed(files))
        return self.step(RUN / "gate-own-mods.py")

    def test_a_package_and_a_folder(self):
        r = self.lay(a={"a-1.0.kiln": self.PACKAGE, "README.txt": "x"}, b={"theirs/kiln.mod.json": '{"id": "theirs"}', "theirs/data/x.json": "{}", "LICENSE": "x"})
        self.assertEqual(0, r.returncode, r.stderr)
        laid = sorted(str(p.relative_to(self.home / "out")) for p in (self.home / "out").rglob("*") if p.is_file())
        self.assertEqual(["own-mods/kiln/mods/a-1.0.kiln", "own-mods/kiln/mods/theirs/data/x.json", "own-mods/kiln/mods/theirs/kiln.mod.json"], laid)
        self.assertIn("2 mods: ours (a.zip), theirs (b.zip)", r.stdout)

    def test_what_is_no_mod_is_refused(self):
        for what, files in (("nothing", {"README.txt": "x"}), ("two packages", {"a.kiln": self.PACKAGE, "b.kiln": self.PACKAGE}),
                            ("two folders", {"a/kiln.mod.json": "{}", "b/kiln.mod.json": "{}"}), ("a mod without a folder", {"kiln.mod.json": '{"id": "x"}'})):
            with self.subTest(what):
                self.setUp()
                r = self.lay(a=files)
                self.assertEqual(1, r.returncode)
                self.assertIn("a.zip holds neither one .kiln package nor one mod's folder", r.stderr)

    def test_one_mod_twice_and_no_mod_at_all(self):
        self.assertIn("2 zips with the mods ours, ours", self.lay(a={"a.kiln": self.PACKAGE}, b={"b.kiln": self.PACKAGE}).stderr)
        self.setUp()
        self.assertIn("0 zips with the mods none", self.lay().stderr)


class Players(Folder):
    """gate-labbot.sh on a source archive whose build script only writes down what it was told."""

    BUILD = """#!/usr/bin/env bash
mkdir -p "$KILN_OUT/cmake/bin/services"
echo "$(cat "$(dirname "$0")/../VERSION")+$(date -u -d "@$SOURCE_DATE_EPOCH" +%Y%m%d).$KILN_GIT target $1" >"$KILN_OUT/cmake/bin/services/kiln-labbot.dll"
"""

    def release(self, source, runtime, build=BUILD):
        out = io.BytesIO()
        with tarfile.open(fileobj=out, mode="w:gz") as tar:
            for name, data, mode in (("VERSION", "0.2.0-dev\n", 0o644), ("native/build.sh", build, 0o755)):
                info = tarfile.TarInfo(f"kiln-1.0/{name}")
                info.size, info.mode = len(data), mode
                tar.addfile(info, io.BytesIO(data.encode()))
        self.put(source, out.getvalue())
        self.put(runtime, packed({"kiln-runtime.json": json.dumps(dict(kiln="1.0", git="abc1234", created="2026-12-25T04:01:08Z", version="1.0+20261225.abc1234"))}))

    def test_the_stamp_is_the_one_of_the_runtime(self):
        for which, source, runtime in (("this", "in/release/source/kiln-1.0-src.tar.gz", "in/release/runtime/kiln-runtime-1.0.zip"),
                                       ("last", "dep/fetch-last-source/kiln-1.0-src.tar.gz", "dep/fetch-last-runtime/kiln-runtime-1.0.zip")):
            with self.subTest(which):
                self.setUp()
                self.release(source, runtime)
                r = self.step(RUN / "gate-labbot.sh", which)
                self.assertEqual(0, r.returncode, r.stderr)
                self.assertEqual("1.0+20261225.abc1234 target kiln-labbot\n", (self.home / "out/tools/kiln/services/kiln-labbot.dll").read_text())
                self.assertIn("in no release", r.stdout)

    def test_another_stamp_and_two_archives_are_refused(self):
        self.release("in/release/source/kiln-1.0-src.tar.gz", "in/release/runtime/kiln-runtime-1.0.zip", self.BUILD.replace("$KILN_GIT", "fffffff"))
        r = self.step(RUN / "gate-labbot.sh", "this")
        self.assertEqual((1, True), (r.returncode, "does not carry the stamp of Kiln 1.0+20261225.abc1234" in r.stderr), r.stderr)
        self.put("in/release/source/kiln-1.1-src.tar.gz", b"x")
        self.assertIn("one source archive and one runtime zip are needed", self.step(RUN / "gate-labbot.sh", "this").stderr)


class ServerPack(Folder):
    def test_the_last_ones(self):
        self.put("dep/fetch-last-server/kiln-server-1.0.zip", packed({"dinput8.dll": "x", "kiln/core.dll": "x"}))
        r = self.step(RUN / "gate-kiln.py", "last")
        self.assertEqual((0, True), (r.returncode, (self.home / "out/server/kiln/core.dll").is_file()), r.stderr)

    def test_a_pack_that_is_none(self):
        self.put("dep/fetch-last-server/kiln-server-1.0.zip", packed({"readme.txt": "x"}))
        self.assertIn("no dinput8.dll or no kiln/", self.step(RUN / "gate-kiln.py", "last").stderr)
        self.assertIn("0 files kiln-runtime-*.zip, not one", self.step(RUN / "gate-kiln.py", "this").stderr)


class LabStep(Folder):
    def lab(self, code, *args):
        """gate-lab.sh beside a lab runner that ends with this code."""
        here = self.home / "src"
        (here / "pipeline/run").mkdir(parents=True, exist_ok=True)
        (here / "labs/gate-a").mkdir(parents=True, exist_ok=True)
        (here / "labs/gate-b").mkdir(parents=True, exist_ok=True)
        (here / "labs/other").mkdir(parents=True, exist_ok=True)
        for n in ("gate-lab.sh", "dotnet-env.sh"):
            self.put(f"src/pipeline/run/{n}", (RUN / n).read_text()).chmod(0o755)
        self.put("src/pipeline/run/unpack.py", "")
        self.put("src/tools/pipe/pipe", f"import sys\nprint(*sys.argv[1:])\nsys.exit({code})\n")
        (self.home / "report.json").unlink(missing_ok=True)
        r = self.step("pipeline/run/gate-lab.sh", *args, cwd=here)
        self.assertEqual(code, r.returncode, r.stderr)
        return r.stdout.strip(), json.loads(p.read_text())["verdict"] if (p := self.home / "report.json").exists() else ""

    def test_what_the_runner_is_asked(self):
        dep, source = self.home / "dep", "fetch-last-source/kiln-1.2.3-src.tar.gz"
        self.put(f"dep/{source}", "")
        self.assertEqual((f"lab ready --last-source {dep}/{source}", ""), self.lab(0, "ready"))
        self.assertEqual((f"lab check --compile --last-source {dep}/{source} gate-a gate-b", ""), self.lab(0, "mods"))
        self.assertEqual((f"lab run gate-a --runtime {dep}/gate-kiln/server --tools {dep}/gate-labbot/tools --last {dep}/gate-kiln-last/server "
                          f"--last-tools {dep}/gate-labbot-last/tools --last-source {dep}/{source} --also own-mods={dep}/gate-own-mods/own-mods", ""), self.lab(0, "run", "labs/gate-a"))

    def test_a_machine_that_cannot_is_no_red(self):
        self.assertEqual("INFRA", self.lab(3, "ready")[1])
        self.assertEqual("BROKEN", self.lab(4, "mods")[1])


class SelfUpdate(unittest.TestCase):
    """What the container saw, and what it means."""
    IT = module("gate-self-update")
    NEW = "0.2.0-dev.9.2"
    MANIFEST = {"version": NEW, "kiln": {"channel": "dev", "runtime": f"{NEW}+20261225.abc1234"}, "platforms": {"linux-x86_64-appimage": {"sha256": "a" * 64}}}

    def seen(self, **changes):
        log = ["update: Kiln Launcher 0.2.0-dev.9.1 (pid 7, Appimage, updates in place), channel dev", f"update: automatic check (dev): frostdev.io offers {self.NEW}",
               f"update: {self.NEW} from frostdev.io is in place; it runs after a restart", f"update: restarting into {self.NEW}", f"update: updated from 0.2.0-dev.9.1 to {self.NEW}",
               f"runtime: Kiln {self.MANIFEST['kiln']['runtime']} downloaded (Pack, 0 bytes) and checked"]
        return {**dict(source="frostdev", new=self.NEW, game_before="0.2.0-dev.9.1+x", game_install=0, started=True, offered=True, pressed=True, heard=True, buttons=[], download=True, in_place=True,
                       restarted=True, runs=True, updated=True, file="a" * 64, game_after=self.MANIFEST["kiln"]["runtime"], log=log,
                       settings={"savesKeep": 7, "updateCheck": True, "updateChannel": "dev"}, asked=[[1, "https://frostdev.io/kiln/updates/dev/latest.json", 200]]), **changes}

    def judged(self, **changes):
        return self.IT.judge(self.seen(**changes), self.MANIFEST)

    def test_a_good_one(self):
        verdict, message, facts = self.judged()
        self.assertEqual(("PASS", 11), (verdict, len(facts)), message)

    def test_what_is_the_releases_fault_is_red(self):
        for changes, words in (
                (dict(offered=False, log=["update: automatic check (dev): up to date (frostdev.io)"]), "does not offer 0.2.0-dev.9.2: update: automatic check (dev): up to date"),
                (dict(in_place=False, restarted=False, runs=False, updated=False, log=["update: install failed: frostdev.io: the signature does not match the file"]), "it downloads this"),
                (dict(download=False), "downloads and verifies the pinned runtime from frostdev.io"),
                (dict(log=self.seen()["log"][:-1]), "the shipped launcher resumes and checks the pack"),
                (dict(file="b" * 64), "the file is the one that the manifest names"), (dict(runs=False, updated=False), "this release's launcher runs after it"),
                (dict(game_after="0.2.0-dev.9.1+x"), "this release's Kiln is in the game"),
                (dict(settings={"savesKeep": 3, "updateCheck": True, "updateChannel": "dev"}), "the player's settings are kept"),
                (dict(source="github", asked=[[1, "https://github.com/Kiln-Team/kiln/releases/download/updates-dev/latest.json", 200]]), "it comes from GitHub")):
            with self.subTest(words):
                verdict, message, _ = self.judged(**changes)
                self.assertEqual(("FAIL", True), (verdict, words in message), message)

    def test_what_says_nothing_about_the_release_is_not_red(self):
        for want, changes, words in (("INFRA", dict(started=False), "does not start here"), ("INFRA", dict(trouble="no display"), "no display"),
                                     ("INFRA", dict(game_install=1), "stand-in for the game"), ("UNSURE", dict(asked=[]), "asked for no manifest"),
                                     ("UNSURE", dict(asked=[[1, "https://frostdev.io/kiln/updates/stable/latest.json", 404]]), "it asked for https://frostdev.io/kiln/updates/stable"),
                                     ("UNSURE", dict(pressed=False, buttons=['["Later", "Play"]']), 'the buttons that were seen: ["Later", "Play"]')):
            with self.subTest(words):
                verdict, message, _ = self.judged(**changes)
                self.assertEqual((want, True), (verdict, words in message), message)

    def test_versions_sort_as_releases_do(self):
        versions = ["0.2.0-dev.9", "0.2.0-dev.10", "0.2.0-dev.33", "0.2.0-dev.33.9", "0.2.0-dev.33.10+beta.2", "0.2.0-dev.33.10", "0.2.0", "0.2.1-dev.1", "1.0.0-beta.1",
                    "1.0.0-beta.2", "1.0.0"]
        self.assertEqual(versions, sorted(reversed(versions), key=self.IT.number))

    def test_the_addresses_are_the_launchers(self):
        with tempfile.TemporaryDirectory() as tmp:
            url = "https://frostdev.io/kiln/downloads/1/linux/Kiln.AppImage"
            for f in ("frostdev.io/dev", "frostdev.io/beta", "github"):
                os.makedirs(f"{tmp}/updates/{f}")
                Path(f"{tmp}/updates/{f}/latest.json").write_text(json.dumps({"platforms": {"a": {"url": url}, "b": {"url": "https://x.invalid/not-in-the-folder.exe"}}}))
            os.makedirs(f"{tmp}/linux")
            Path(f"{tmp}/linux/Kiln.AppImage").write_text("x")
            inside = module("gate-self-update-inside")
            pin = {kind: {"name": name, "urls": [f"https://{host}/runtime/{name}" for host in inside.HOSTS]} for kind, name in (("zip", "a.zip"), ("pack", "a.tar.zst"))}
            runtime = {u for artifact in pin.values() for u in artifact["urls"]}
            found = inside.feeds(tmp, "dev", pin)
            self.assertEqual({"https://frostdev.io/kiln/updates/dev/latest.json", "https://frostdev.io/kiln/updates/beta/latest.json",
                              *(at + "download/updates-dev/latest.json" for at in inside.GITHUB), url, *runtime}, set(found))
            self.assertLess({at + "latest/download/latest.json" for at in inside.GITHUB}, set(inside.feeds(tmp, "stable", pin)))
        feed = (REPO / "launcher/src-tauri/src/selfupdate/feed.rs").read_text(encoding="utf-8")
        self.assertIn('"https://frostdev.io/kiln/updates/{channel}/latest.json"', feed)
        self.assertTrue(any(all(f'"{at}{rest}"' in feed for rest in ("latest/download/latest.json", "download/updates-dev/latest.json")) for at in inside.GITHUB))


class ServerUpdate(Folder):
    """The server's half, with a kilnctl that is a script."""

    CTL = """#!/usr/bin/env python3
import json, os, sys, zipfile
bundle, folder, fault = sys.argv[3], sys.argv[5], FAULT
receipt = folder + "/kiln/.install.json"
before = json.load(open(receipt)) if os.path.exists(receipt) else None
with zipfile.ZipFile(bundle) as z:
    m = json.loads(z.read("kiln-runtime.json"))
    mine = [f["path"] for f in m["files"] if f["component"] == "core"]
    if before and fault == "refuses":
        sys.exit("kilnctl: no")
    for p in (before or {}).get("files", []):
        if fault != "leftover":
            os.remove(f"{folder}/{p}")
    for p in mine:
        if not (before and fault == "forgets" and p.endswith("core.dll")):
            z.extract(p, folder)
if before and fault == "eats":
    os.remove(folder + "/kiln/config/theirs.json")
json.dump({"runtime": {"version": m["version"] if not (before and fault == "receipt") else "x"}, "files": mine}, open(receipt, "w"))
print("installed")
"""

    @staticmethod
    def runtime(version, files):
        listed = [dict(path=p, component=c, size=len(t), sha256=__import__("hashlib").sha256(t.encode()).hexdigest()) for p, (c, t) in files.items()]
        about = dict(format=1, version=version, kiln=version, git="abc1234", created="2026-12-25T04:01:08Z", files=listed,
                     components=dict(core=dict(sides=["server", "client"], default=True), ui=dict(sides=["client"], default=True)))
        return packed({**{p: t for p, (_, t) in files.items()}, "kiln-runtime.json": json.dumps(about)})

    def update(self, last="", new=""):
        core = {"dinput8.dll": ("core", "a"), "kiln/core.dll": ("core", "a"), "kiln/ui.dll": ("ui", "a")}
        self.put("dep/fetch-last-runtime/kiln-runtime-1.0.zip", self.runtime("1.0", {**core, "kiln/old.dll": ("core", "a")}))
        self.put("in/release/runtime/kiln-runtime-1.1.zip", self.runtime("1.1", {**core, "kiln/core.dll": ("core", "b"), "kiln/new.dll": ("core", "b")}))
        self.put("dep/fetch-last-kilnctl/kilnctl", self.CTL.replace("FAULT", repr(last)))
        self.put("in/release/runtime/kilnctl", self.CTL.replace("FAULT", repr(new)))
        r = self.step(RUN / "gate-self-update.py", "server", "linux")
        said = json.loads((self.home / "report.json").read_text()) if (self.home / "report.json").exists() else self.fail(r.stderr)
        self.assertEqual({"PASS": 0, "FAIL": 1, "INFRA": 3}[said["verdict"]], r.returncode)
        return said["verdict"], said["message"]

    def test_a_good_one(self):
        self.assertEqual(("PASS", "a server's Kiln goes from 1.0 to 1.1: 10 facts hold"), self.update())

    def test_each_fault_is_named_with_the_program_that_made_it(self):
        for fault, words in (("refuses", "kilnctl says that it went well"), ("leftover", "no file of the last release is left over"), ("forgets", "every file is this release's"),
                             ("eats", "the owner's settings, mods, data and world are as they were"), ("receipt", "the receipt names this release")):
            for who, by in ((dict(new=fault), "this kilnctl"), (dict(last=fault), "the last kilnctl")):
                with self.subTest(fault=fault, by=by):
                    self.setUp()
                    verdict, message = self.update(**who)
                    self.assertEqual(("FAIL", True), (verdict, f"{by}: {words}" in message), message)

    def test_a_last_release_that_cannot_be_installed_here(self):
        with_broken = self.CTL.replace("import json,", "raise SystemExit('no such glibc')\nimport json,")
        self.CTL = with_broken
        self.assertEqual("INFRA", self.update()[0])


class SetupUpdate(Folder):
    """The Windows setup's half, with a Wine that is a script: a setup is a file whose text is the version that it installs."""

    WINE = """#!/usr/bin/env python3
import glob, json, os, shutil, sys
prefix, args, fault = os.environ["WINEPREFIX"], sys.argv[1:], os.environ.get("FAULT", "")
home = prefix + "/drive_c/users/player/AppData/Local"
if args[0] == "--version":
    print("wine-9.9")
elif args[0] == "wineboot":
    os.makedirs(home), os.makedirs(prefix + "/drive_c/users/Public/AppData/Local")
elif args[0].endswith("-setup.exe"):
    new = args[1:] == ["/P", "/UPDATE"]
    if fault == ("refuses" if new else "last refuses"):
        sys.exit(2)
    if not (new and fault == "leaves the old one"):
        to = home + ("/Elsewhere" if new and fault == "goes elsewhere" else "/Kiln Launcher")
        os.makedirs(to, exist_ok=True)
        shutil.copy(args[0], to + "/kiln-launcher.exe")
    if new and fault == "eats the settings":
        os.remove(home + "/Kiln/settings.json")
        open(home + "/Kiln/settings.json", "w").write("{}")
elif "--selftest" in args:
    says = open(args[0]).read()
    red = fault == "a red check"
    json.dump(dict(ok=not red, distribution="direct", releaseBuild=True, kiln=says, runtimeMarker="" if fault == "no runtime address" else "KILN-LAUNCHER-RUNTIME:fetch", checks=[dict(name="data_dirs", ok=not red, detail="x")]),
              open(args[-1].removeprefix("Z:").replace(chr(92), "/"), "w"))
"""

    def update(self, fault=""):
        self.put("bin/wine", self.WINE).chmod(0o755)
        self.put("bin/wineserver", "#!/bin/sh\n").chmod(0o755)
        self.put("dep/fetch-last-setup/kiln-launcher_1.0_x64-setup.exe", "1.0")
        self.put("in/release/windows/kiln-launcher_1.1_x64-setup.exe", "1.1")
        r = self.step(RUN / "gate-self-update.py", "setup", PATH=f"{self.home}/bin:{os.environ['PATH']}", FAULT=fault)   # without a word about how the release was built
        self.said = r.stdout
        said = json.loads((self.home / "report.json").read_text()) if (self.home / "report.json").exists() else self.fail(r.stderr)
        self.assertEqual({"PASS": 0, "FAIL": 1, "INFRA": 3}[said["verdict"]], r.returncode)
        return said["verdict"], said["message"]

    def test_a_good_one(self):
        self.assertEqual(("PASS", "the setup of 1.1 over the last release's: 5 facts hold"), self.update())
        self.assertIn("under wine-9.9\n", self.said)   # which one it was is the first question after a red

    def test_a_program_that_does_not_end_is_no_word_about_the_release(self):
        it, said = module("gate-self-update"), []
        it.report = lambda verdict, message, facts=(): said.append((verdict, message)) or 3
        it.setup = lambda: (_ for _ in ()).throw(subprocess.TimeoutExpired(["wine", "/x/y-setup.exe", "/S"], 180))
        self.assertEqual((3, [("INFRA", "wine y-setup.exe S did not end in 180 s")]), (it.main(("setup",)), said))

    def test_each_fault_is_named(self):
        for fault, want, words in (("refuses", "FAIL", "the setup ends well"), ("leaves the old one", "FAIL", "it is another one"), ("goes elsewhere", "FAIL", "where the last one was"),
                                   ("eats the settings", "FAIL", "the player's settings are kept"), ("a red check", "FAIL", "passes its --selftest"),
                                   ("no runtime address", "FAIL", "passes its --selftest"),
                                   ("last refuses", "INFRA", "left 0 launchers")):
            with self.subTest(fault):
                self.setUp()
                verdict, message = self.update(fault)
                self.assertEqual((want, True), (verdict, words in message), message)


class LastRelease(unittest.TestCase):
    LAST = module("last-release")

    def listed(self, version="0.2.0-dev.9.1", without=""):
        return "".join(f"{i:064x}  {path.format(version)}\n" for i, (step, (path, _)) in enumerate(self.LAST.FILES.items()) if step != without) + f"{9:064x}  README.txt\n"

    def test_the_file_is_what_the_script_writes(self):
        version, text = self.LAST.made_from(self.listed())
        self.assertEqual("0.2.0-dev.9.1", version)
        self.assertEqual(len(self.LAST.FILES), len(tomllib.loads(text)["step"]))
        self.assertEqual("", self.LAST.wrong_with(text, version))
        self.assertIn("brings 0.2.0-dev.9.1, but the last release is 0.2.0-dev.9.2", self.LAST.wrong_with(text, "0.2.0-dev.9.2"))
        self.assertIn("not as last-release.py writes it", self.LAST.wrong_with(text.replace("est_s  = 10", "est_s  = 11", 1), version))
        self.assertIn("brings no release", self.LAST.wrong_with("schema = 1\n", version))

    def test_a_folder_that_is_no_whole_release(self):
        with self.assertRaisesRegex(SystemExit, "do not name runtime/kilnctl.exe"):
            self.LAST.made_from(self.listed(without="kilnctl-exe"))
        for text in ("", self.listed(without="runtime"), self.listed("0.2.0-dev.9.1+beta.2")):
            with self.assertRaisesRegex(SystemExit, "not one"):
                self.LAST.made_from(text)

    def test_the_one_that_is_there(self):
        text = (REPO / self.LAST.STEPS).read_text(encoding="utf-8")
        version = re.search(r"/downloads/([^/]+)/", text)[1]
        self.assertEqual("", self.LAST.wrong_with(text, version))


class Catalogue(unittest.TestCase):
    def test_a_lab_of_the_gate_is_asked_for(self):
        """The release asks for labs/gate-*: a gate with another name would never run, and one that says it is none would run all the same."""
        for f in sorted((REPO / "labs").glob("*/scenario.toml")):
            gate = tomllib.loads(f.read_text(encoding="utf-8")).get("gate", False)
            self.assertEqual(f.parent.name.startswith("gate-"), gate, f)

    def test_the_mods_are_built_for_the_very_steps_that_need_them(self):
        """A lab mod's part is named after its sources and Kiln's. The two steps have to see the same ones, or each lab builds them again."""
        entries = checks()["check"]
        of_mods, of_labs = set(entries["gate-lab-mods"]["src"]), set(entries["gate-lab"]["src"])
        self.assertEqual({"pipeline/run/dotnet-env.sh", "pipeline/run/unpack.py"}, of_mods - of_labs)
        self.assertEqual(set(), of_labs - of_mods)
        for shared in mods.SHARED:
            self.assertTrue(any(shared == p or p.endswith(("**", "*")) and shared.startswith(p.rstrip("*")) or p == "*" and "/" not in shared for p in of_labs)
                            or shared.rstrip("/") + "/**" in of_labs or shared.split("/")[0] + "/**" in of_labs, shared)

    def test_each_lab_gets_both_kilns(self):
        entry = checks()["check"]["gate-lab"]
        self.assertLessEqual({"gate-kiln", "gate-kiln-last", "gate-labbot", "gate-labbot-last", "gate-own-mods", "gate-ready", "gate-lab-mods", "fetch-last-source"}, set(entry["deps"]))
        steps = {**tomllib.loads((REPO / "pipeline/steps.toml").read_text(encoding="utf-8"))["step"],
                 **checks()["step"], **checks("last-release")["step"], **checks("managed")["step"]}
        for name, e in checks()["step"].items():
            for d in e.get("deps", []):
                if name.startswith("gate-") and not d.startswith("stage:"):
                    self.assertIn(d, steps, name)

    def test_the_files_that_a_scenario_names_are_there_where_its_step_runs(self):
        """A step sees the files of its src and no others: a folder that is missing there ends the whole gate BROKEN."""
        entries = {**checks("gate")["check"], **checks("lab")["check"]}
        for scenario in sorted(REPO.glob("labs/*/scenario.toml")):
            lab = tomllib.loads(scenario.read_text(encoding="utf-8"))
            for x in lab["touches"]:
                for name in ("labs", *(("gate-lab", "gate-lab-mods") if lab.get("gate") else ())):
                    self.assertTrue(any(s.endswith("/**") and x.startswith(s[:-2]) or s == x for s in entries[name]["src"]), f"{scenario.parent.name} touches {x}, and [check.{name}] has no such src")


if __name__ == "__main__":
    unittest.main()
