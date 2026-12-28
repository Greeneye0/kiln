#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Tests for the runtime plugin check (tools/release/lib/plugins.py) and its wiring: every compatibility plugin is
expected, a missing one or one in a non-default component fails, stage.sh is strict and release.sh/checks.sh run the
check; Enshwick's loader build refuses a checkout that is not the pinned commit.

  python3 -I tools/release/test_plugins.py
"""
import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tarfile
import tempfile
import unittest
from unittest.mock import patch
import zipfile
import zlib

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent.parent
spec = importlib.util.spec_from_file_location("plugins", HERE / "lib" / "plugins.py")
pl = importlib.util.module_from_spec(spec)
spec.loader.exec_module(pl)
spec = importlib.util.spec_from_file_location("notices", HERE / "lib" / "notices.py")
notices = importlib.util.module_from_spec(spec)
spec.loader.exec_module(notices)
spec = importlib.util.spec_from_file_location("release", HERE / "lib" / "release.py")
release = importlib.util.module_from_spec(spec)
spec.loader.exec_module(release)

BOTH = ["server", "client"]
COMPONENTS = {
    "core": {"sides": BOTH, "default": True},
    "emf": {"sides": BOTH, "default": True, "requires": ["core"]},
    "eml": {"sides": BOTH, "default": True, "requires": ["core"]},
    "shroudforge": {"sides": BOTH, "default": True, "requires": ["core"]},
    "enshwick": {"sides": BOTH, "default": True, "requires": ["core"]},
    "greeneye": {"sides": BOTH, "default": True, "requires": ["core"]},
    "samples": {"sides": ["server"], "default": False, "requires": ["core"]},
    # Kiln's interpreter (component sfi)
    "sfi": {"sides": BOTH, "default": True, "requires": ["core", "eml"]},
}


def runtime(path, exp, drop=(), components=None, sizes=None):
    files = [{"path": p, "component": c, "size": (sizes or {}).get(p, 4), "sha256": hashlib.sha256(b"MZ..").hexdigest()}
             for p, c in exp if p not in drop]
    m = {"format": 1, "components": components or COMPONENTS, "files": files}
    with zipfile.ZipFile(path, "w") as z:
        z.writestr("kiln-runtime.json", json.dumps(m))
    return str(path)


class ExpectedTests(unittest.TestCase):
    def test_uninitialized_shroudforge_is_still_required(self):
        with tempfile.TemporaryDirectory() as d:
            src = Path(d)
            adapter = src / "native/plugins/shroudforge/CMakeLists.txt"
            adapter.parent.mkdir(parents=True)
            adapter.write_text("kiln_plugin(shroudforge src/plugin.cpp)\n")
            exp = dict(pl.expected(d))
            self.assertIn("kiln/plugins/shroudforge/shroudforge-runtime.dll", exp)
            rt = runtime(src / "rt.zip", list(exp.items()))
            self.assertEqual(pl.main(["check", "--src", d, rt]), 1)

    def test_every_compatibility_plugin_is_expected(self):
        exp = dict(pl.expected(str(ROOT)))
        for p in ("flame", "shroudtopia", "set", "enshwick", "shroudlink", "ember", "shroudforge"):
            self.assertEqual(exp.get(f"kiln/plugins/kiln-{p}.dll"), "core", p)
        self.assertEqual(exp["kiln/plugins/kiln-emf.dll"], "emf")
        # GreenEye support is a default part of its own: players may leave it out (antivirus tools flag the DLL)
        self.assertEqual(exp["kiln/plugins/kiln-greeneye.dll"], "greeneye")
        for name in ("lua.dll", "mod.json", "EMF-LICENSE.txt", "Lua-LICENSE.txt", "SOURCE.txt"):
            self.assertEqual(exp[f"kiln/plugins/emf-lua/{name}"], "emf")
        self.assertEqual(exp["kiln/plugins/kiln-eml.dll"], "eml")
        self.assertEqual(exp["kiln/plugins/shroudforge/shroudforge-runtime.dll"], "shroudforge")
        self.assertEqual(exp["kiln/plugins/shroudforge/kfc-runtime.dll"], "shroudforge")
        self.assertEqual(exp["kiln/plugins/enshwick/enshwick.dll"], "enshwick")
        self.assertEqual(exp["kiln/plugins/enshwick/LICENSE.txt"], "enshwick")
        self.assertEqual(exp["kiln/plugins/enshwick/enshwick.tag"], "enshwick")
        # rented hosts' FTP may refuse "*version.txt" names (G-Portal): no such file in the component
        self.assertEqual([p for p in exp if p.startswith("kiln/plugins/enshwick/") and "version" in p.lower()], [])
        # compat is the plugins' shared code and host tests: no DLL of its own
        self.assertNotIn("kiln/plugins/kiln-compat.dll", exp)
        # the interpreter in its own component, never core; kiln-eml's archive inspector in eml
        self.assertEqual(exp["kiln/plugins/kiln-sfi.dll"], "sfi")
        self.assertEqual(exp["kiln/tools/eml-inspect/linux-x86_64/kiln-eml-inspect"], "eml")
        self.assertEqual(exp["kiln/tools/eml-inspect/windows-x86_64/kiln-eml-inspect.exe"], "eml")
        # a plugin folder added later is expected without editing the list, unless it opts out explicitly
        for d in (ROOT / "native" / "plugins").iterdir():
            if (d / "CMakeLists.txt").is_file() and pl.NO_PLUGIN not in (d / "CMakeLists.txt").read_text():
                self.assertIn(f"kiln/plugins/kiln-{d.name}.dll", exp)


class CheckTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory(prefix="kiln-plugins-test-")
        self.addCleanup(self.tmp.cleanup)
        self.dir = Path(self.tmp.name)
        self.exp = pl.expected(str(ROOT))

    def check(self, rt):
        # the real tree's plugin list, whether or not this checkout has third_party/shroudforge initialized (CI runners
        # and lane worktrees often do not): ExpectedTests covers the uninitialized submodule's refusal
        with patch.object(pl, "shroudforge_source_present", return_value=True):
            return pl.main(["check", "--src", str(ROOT), rt])

    def test_complete_runtime_passes(self):
        self.assertEqual(self.check(runtime(self.dir / "rt.zip", self.exp)), 0)

    def test_missing_plugin_fails_by_name(self):
        rt = runtime(self.dir / "rt.zip", self.exp, drop={"kiln/plugins/kiln-shroudlink.dll"})
        components, files = pl.from_zip(rt)
        bad = pl.problems(self.exp, components, files)
        self.assertEqual(bad, ["kiln/plugins/kiln-shroudlink.dll: missing (expected in component core)"])
        self.assertEqual(self.check(rt), 1)
        rt = runtime(self.dir / "rt2.zip", self.exp, drop={"kiln/plugins/enshwick/enshwick.dll"})
        self.assertEqual(self.check(rt), 1)

    def test_missing_bundled_lua_manifest_fails_by_name(self):
        path = "kiln/plugins/emf-lua/mod.json"
        rt = runtime(self.dir / "rt.zip", self.exp, drop={path})
        comps, files = pl.from_zip(rt)
        self.assertEqual(pl.problems(self.exp, comps, files), [f"{path}: missing (expected in component emf)"])

    def test_non_default_or_one_sided_component_fails(self):
        comps = json.loads(json.dumps(COMPONENTS))
        comps["emf"]["default"] = False
        comps["enshwick"]["sides"] = ["client"]
        components, files = pl.from_zip(runtime(self.dir / "rt.zip", self.exp, components=comps))
        bad = pl.problems(self.exp, components, files)
        self.assertIn("kiln/plugins/kiln-emf.dll: component emf is not installed by default", bad)
        self.assertIn("kiln/plugins/enshwick/enshwick.dll: component enshwick is not for server", bad)

    def test_wrong_component_and_empty_file_fail(self):
        exp = [(p, "core" if p.endswith("enshwick.dll") else c) for p, c in self.exp]
        components, files = pl.from_zip(runtime(self.dir / "rt.zip", exp, sizes={"kiln/plugins/kiln-flame.dll": 0}))
        bad = pl.problems(self.exp, components, files)
        self.assertIn("kiln/plugins/enshwick/enshwick.dll: in component core, expected enshwick", bad)
        self.assertIn("kiln/plugins/kiln-flame.dll: empty", bad)

    def test_stage_folder(self):
        stage = self.dir / "stage"
        for p, c in self.exp:
            f = stage / c / p
            f.parent.mkdir(parents=True, exist_ok=True)
            f.write_bytes(b"MZ..")
        (stage / "kiln-runtime.json").write_text(json.dumps({"format": 1, "components": COMPONENTS}))
        self.assertEqual(self.check(str(stage)), 0)
        (stage / "greeneye" / "kiln/plugins/kiln-greeneye.dll").unlink()
        self.assertEqual(self.check(str(stage)), 1)

    def test_a_plugin_part_that_is_only_optional_on_one_side_fails(self):
        comps = json.loads(json.dumps(COMPONENTS))
        comps["eml"]["sides"] = ["server"]
        comps["eml"]["optionalSides"] = ["client"]
        components, files = pl.from_zip(runtime(self.dir / "rt.zip", self.exp, components=comps))
        bad = pl.problems(self.exp, components, files)
        self.assertIn("kiln/plugins/kiln-eml.dll: component eml is only optional on client", bad)
        self.assertNotIn("kiln/plugins/kiln-eml.dll: component eml is not for client", bad)

    def versioned(self, name, version, proxy, core, kiln=None):
        """A runtime zip as kilnctl bundle create writes it (`version` with +build metadata, `kiln` without), with
        dinput8.dll and kiln/kiln-core.dll (None: left out)."""
        extra = {p: b for p, b in ((pl.PROXY, proxy), (pl.CORE, core)) if b is not None}
        files = [{"path": p, "component": c, "size": 4, "sha256": "0" * 64} for p, c in self.exp]
        files += [{"path": p, "component": "core", "size": len(b), "sha256": "0" * 64} for p, b in extra.items()]
        m = {"format": 1, "version": version + "+20261211.abcdef1", "components": COMPONENTS, "files": files}
        if kiln is not False:
            m["kiln"] = kiln or version
        path = self.dir / name
        with zipfile.ZipFile(path, "w") as z:
            z.writestr("kiln-runtime.json", json.dumps(m))
            for p in self.exp:
                z.writestr(p[0], b"MZ..")
            for p, b in extra.items():
                z.writestr(p, b)
        return str(path)

    def test_proxy_and_core_must_say_the_runtimes_version(self):
        """32.36's Runtime page showed proxy 32.36 next to core 32.32: the release now checks both files' markers."""
        v = "0.2.0-dev.32.37"
        good = self.versioned("good.zip", v, b"MZ..KilnProxy/2 " + v.encode() + b"\0", b"MZ..KilnCore/1 " + v.encode() + b"\0")
        _, files = pl.from_zip(good)
        self.assertEqual(pl.version_problems(v, pl.read_file(good, pl.PROXY, files), pl.read_file(good, pl.CORE, files)), [])
        # the bundle's version carries +build metadata; the DLLs' markers do not: `kiln` is what they must say
        self.assertEqual(pl.manifest_version(good), v)
        self.assertEqual(self.check(good), 0)
        # a manifest without `kiln`: the version less its metadata
        self.assertEqual(pl.manifest_version(self.versioned("nokiln.zip", v, None, None, kiln=False)), v)
        # a stage folder (no version yet) is not held to it
        stage = self.dir / "stage"
        stage.mkdir()
        (stage / "kiln-runtime.json").write_text(json.dumps({"format": 1, "kiln": v, "components": COMPONENTS}))
        self.assertIsNone(pl.manifest_version(str(stage)))
        stale = self.versioned("stale.zip", v, b"KilnProxy/2 " + v.encode() + b"\0", b"KilnCore/1 0.2.0-dev.32.32\0")
        self.assertEqual(self.check(stale), 1)
        _, files = pl.from_zip(stale)
        self.assertEqual(pl.version_problems(v, pl.read_file(stale, pl.PROXY, files), pl.read_file(stale, pl.CORE, files)),
                         ["kiln/kiln-core.dll: says 0.2.0-dev.32.32, the runtime is 0.2.0-dev.32.37 (a stale file from another build)"])
        old_core = self.versioned("old.zip", v, b"KilnProxy/2 " + v.encode() + b"\0", b"MZ core without a marker")
        self.assertEqual(self.check(old_core), 1)
        self.assertEqual(pl.version_problems(v, None, b"KilnCore/1 " + v.encode()),
                         [f"dinput8.dll: missing (the runtime's version {v} cannot be checked)"])
        self.assertEqual(pl.version_problems(v, b"KilnProxy/2 0.2.0-dev.32.36", b"KilnCore/1 " + v.encode()),
                         [f"dinput8.dll: says 0.2.0-dev.32.36, the runtime is {v} (a stale file from another build)"])

    def test_the_core_marker_is_in_the_source(self):
        header = (ROOT / "native/core/src/core_version.h").read_text()
        self.assertIn('#define KILN_CORE_MARKER_PREFIX "KilnCore/1 "', header)
        self.assertIn("kCoreMarker + sizeof(KILN_CORE_MARKER_PREFIX) - 1", header)


def services_step():
    """stage.sh's native services step: what follows the kiln-core install, up to the host's copy."""
    script = (ROOT / "tools/package/stage.sh").read_text()
    anchor = 'install -m 644 "$bin/kiln-core.dll" "$bin/kiln-core.pdb" "$k/"\n'
    start = script.index(anchor) + len(anchor)
    return script[start:script.index("\nrsync -a --include='Kiln.*'", start)]


def deploy_fixture(root):
    """A copy of tools/deploy-server.sh in a minimal repo with a built KILN_OUT (kiln-labbot among the services, the
    labbot-test mod among the mods) and a server folder: what a --no-build deploy reads. Nothing is built or run but the
    script (the server's exe is a fixture file)."""
    repo, out, server = root / "repo", root / "out", root / "server"
    # This server is inert fixture data. Swap the real process-liveness scan in the copied script for one that finds
    # nothing, so the test neither inspects host processes nor depends on a game that happens to be running.
    script, swapped = re.subn(
        rb'\nserver_pid\(\) \{\n.*?\n\}\n', b'\nserver_pid() { :; }\n',
        (ROOT / "tools/deploy-server.sh").read_bytes(), count=1, flags=re.S)
    if swapped != 1:
        raise AssertionError("tools/deploy-server.sh has no server_pid() to swap out; update deploy_fixture")
    files = {
        repo / "tools/deploy-server.sh": script,
        # Check only the inert private runtime below. A fixture must never fetch a runtime.
        repo / "tools/package/fetch-dotnet.sh": b'#!/bin/sh\n[ "$1" = --check ] && test -s "$(dirname "$0")/../../.cache/dotnet-win-x64/root/dotnet.exe"\n',
        repo / "tools/sigport/sides.py": (ROOT / "tools/sigport/sides.py").read_bytes(),
        repo / "tools/package/kiln_json.py": (ROOT / "tools/package/kiln_json.py").read_bytes(),  # how it reads kiln.json
        repo / "native/core/compat-rules.json": b"{}\n",
        repo / "runtime/locales/en.json": b"{}\n",
        repo / "sigdb/symbols/server.json": b"{}\n",
        repo / "sigdb/engine/server/fixture.json": b"{}\n",
        repo / "regmap/notread.json": (ROOT / "regmap/notread.json").read_bytes(),
        repo / "regmap/common/items.json": b"{}\n",
        repo / ".cache/dotnet-win-x64/root/dotnet.exe": b"MZ fixture",
        out / "cmake/bin/dinput8.dll": b"MZ fixture",
        out / "cmake/bin/kiln-core.dll": b"MZ fixture",
        out / "cmake/bin/kiln-core.pdb": b"pdb",
        out / "host/Kiln.Host.dll": b"MZ fixture",
        server / "enshrouded_server.exe": b"MZ fake server exe for the deploy test\n",
    }
    # the cook tools a dedicated server gets: the real stager, over one file of each tool
    files[repo / "tools/package/stage-cooktools.py"] = (ROOT / "tools/package/stage-cooktools.py").read_bytes()
    archive = b"pinned archive fixture"
    files[repo / ".cache/python-win-x64/python.zip"] = archive
    files[repo / "tools/package/fetch-python.sh"] = b"SHA256=" + hashlib.sha256(archive).hexdigest().encode()
    for entry in ("animcook/animcook.py", "impact/impact.py", "kfc/kfc/archive.py", "modelcook/modelcook.py", "soundcook/soundcook.py"):
        files[repo / "tools" / entry] = b"# fixture\n"
    for name in ("kiln-labbot.dll", "kiln-labbot.pdb", "kiln-world.dll", "kiln-world.pdb"):
        files[out / "cmake/bin/services" / name] = b"MZ fixture"
    for mod, dll in (("labbot-test", "LabBotTest"), ("lab-agent", "LabAgent"), ("hit-listener", "HitListener"), ("tools-test", "ToolsTest"), ("aitarget-lab", "AiTargetLab"),
                     ("damage-lab", "DamageLab"), ("atkspeed-test", "AtkSpeedTest"), ("modattr-lab", "ModAttrLabTest"), ("carried-lab-test", "CarriedLabTest"),
                     ("tool-materials-test", "ToolMaterialsTest"), ("routines-travel-test", "RoutinesTravelTest"), ("pets-sample", "PetsSample")):
        files[out / "mods" / mod / "kiln.mod.json"] = json.dumps({"id": mod, "entryAssembly": dll + ".dll"}).encode()
        files[out / "mods" / mod / (dll + ".dll")] = b"MZ fixture"
    for path, data in files.items():
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data)
    (repo / "tools/deploy-server.sh").chmod(0o755)
    (repo / "tools/package/fetch-dotnet.sh").chmod(0o755)
    return repo, out, server


def run_deploy(root, *args):
    repo, out, server = root / "repo", root / "out", root / "server"
    env = dict(os.environ, KILN_OUT=str(out), KILN_NO_BOOT_SNAPSHOT="1")
    return subprocess.run(["bash", str(repo / "tools/deploy-server.sh"), str(server), "--no-build", *args],
                          capture_output=True, text=True, env=env)


class WiringTests(unittest.TestCase):
    def test_deploy_installs_no_reader_evidence(self):
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            repo, _, server = deploy_fixture(root)
            result = run_deploy(root)
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
            self.assertEqual((server / "kiln/regmap/notread.json").read_bytes(), (repo / "regmap/notread.json").read_bytes())
            self.assertTrue((server / "kiln/cooktools/tools/animcook/animcook.py").is_file(), "a server gets the cook tools")
            self.assertEqual((server / "kiln/cooktools/python.zip").read_bytes(), b"pinned archive fixture")

    def test_lab_only_parts_are_deployed_to_labs_only(self):
        # tools/deploy-server.sh deploys labs (--policy any) and also real servers: tools/live/live.sh upgrades the live
        # server with it (--policy verified-only). kiln-labbot and the labbot-test mod (bot players and their control
        # channel) belong on a lab only: a server whose kiln.json policy is "any" after the deploy (the rule kiln.labbot
        # reads: the top level, then the "server" section's). Anywhere else they are left out, and removed when an
        # earlier deploy put them there.
        def deployed(server):
            k = server / "kiln"
            return (sorted(p.name for p in (k / "services").iterdir()), sorted(p.name for p in (k / "mods").iterdir()))

        lab = (["kiln-labbot.dll", "kiln-labbot.pdb", "kiln-world.dll", "kiln-world.pdb"], ["aitarget-lab", "atkspeed-test", "carried-lab-test", "damage-lab", "hit-listener", "lab-agent", "labbot-test", "modattr-lab", "pets-sample", "routines-travel-test", "tool-materials-test", "tools-test"])
        real = (["kiln-world.dll", "kiln-world.pdb"], ["pets-sample"])
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            _, _, server = deploy_fixture(root)
            r = run_deploy(root, "--policy", "any")
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            self.assertEqual(deployed(server), lab, "a lab gets the bot players")
            r = run_deploy(root, "--policy", "verified-only")  # the same folder made a real server: they go again
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            self.assertEqual(deployed(server), real, "a server that is not a lab never has them")
            self.assertEqual(json.loads((server / "kiln/kiln.json").read_text())["server"]["policy"], "verified-only")
            r = run_deploy(root)  # no --policy: the server's kiln.json decides (verified-only now)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            self.assertEqual(deployed(server), real)
            r = run_deploy(root, "--policy", "any")
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            self.assertEqual(deployed(server), lab, "an explicit any replaces the previous opt-out")
            r = run_deploy(root, "--policy", "ask")
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            self.assertEqual(deployed(server), real, "an explicit ask replaces the lab policy")
            (server / "kiln/kiln.json").write_text(json.dumps({"policy": "any"}))
            r = run_deploy(root)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            self.assertEqual(deployed(server), lab, "kiln.json says any: a lab")
            (server / "kiln/kiln.json").write_text(json.dumps({"policy": "any", "server": {"policy": "verified-only"}}))
            r = run_deploy(root)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            self.assertEqual(deployed(server), real, "the server section's policy wins, as kiln.labbot reads it")
        with tempfile.TemporaryDirectory() as d:  # the default ask leaves lab-only parts out
            root = Path(d)
            _, _, server = deploy_fixture(root)
            r = run_deploy(root)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            self.assertEqual(deployed(server), real)
            self.assertEqual(json.loads((server / "kiln/kiln.json").read_text())["policy"], "ask")

    def test_the_client_never_gets_lab_only_services(self):
        # tools/client/client.sh deploys Kiln into a game client: kiln-labbot (server side only) never goes there, and
        # an earlier deploy's copy is removed
        script = (ROOT / "tools/client/client.sh").read_text()
        start = script.index("    rsync -a --delete --include='*.dll' --include='*.pdb' --exclude='*' \"$bin/services/\"")
        step = script[start:script.index("    # Kiln's own plugins (bin/plugins/kiln-*.dll)", start)]
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            for name in ("kiln-labbot.dll", "kiln-labbot.pdb", "kiln-world.dll"):
                f = root / "bin/services" / name
                f.parent.mkdir(parents=True, exist_ok=True)
                f.write_bytes(b"MZ fixture")
            for name in ("kiln-labbot.dll", "kiln-labbot.pdb", "kiln-old.dll"):  # an earlier deploy's
                f = root / "client/kiln/services" / name
                f.parent.mkdir(parents=True, exist_ok=True)
                f.write_bytes(b"MZ fixture")
            r = subprocess.run(["bash", "-c", 'set -euo pipefail; bin=$1/bin; k=$1/client/kiln;\n' + step, "test", str(root)],
                               capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            self.assertEqual(sorted(p.name for p in (root / "client/kiln/services").iterdir()), ["kiln-world.dll"])

    def test_lab_only_services_stay_out_of_the_bundle(self):
        # kiln-labbot (bot players, native/services/labbot) is for lab servers, which tools/deploy-server.sh deploys:
        # a release bundle must never carry it, so no player's server or game ever loads it
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            for name in ("kiln-labbot.dll", "kiln-labbot.pdb", "kiln-world.dll", "kiln-world.pdb", "kiln-repl.dll", "readme.txt"):
                f = root / "bin/services" / name
                f.parent.mkdir(parents=True, exist_ok=True)
                f.write_bytes(b"MZ fixture")
            (root / "stage/core/kiln/services").mkdir(parents=True)
            r = subprocess.run(["bash", "-c", 'set -euo pipefail; bin=$1/bin; k=$1/stage/core/kiln; '
                                'miss() { echo "$*" >&2; exit 1; };\n' + services_step(), "test", str(root)],
                               capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            staged = sorted(p.name for p in (root / "stage/core/kiln/services").iterdir())
            self.assertEqual(staged, ["kiln-repl.dll", "kiln-world.dll", "kiln-world.pdb"])
        # parity.sh compares a bundle with deploy-server.sh's tree, which keeps it: the comparison leaves it out
        parity = (ROOT / "tools/package/parity.sh").read_text()
        self.assertIn("-x 'kiln-labbot.*'", parity)

    def test_native_service_copy_errors_are_not_swallowed(self):
        command = services_step()
        r = subprocess.run(["bash", "-c", 'set -euo pipefail; bin=/fixture; k=/stage; '
                            'rsync() { return 23; }; miss() { echo "$*" >&2; exit 1; };\n' + command],
                           capture_output=True, text=True)
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("native services", r.stderr)

    def test_successful_builds_must_produce_every_required_output(self):
        # Exercise only stage's output checks; no stage, compiler, network or release entry point is run.
        script = (ROOT / "tools/package/stage.sh").read_text()
        checks = script.split("# every plugin the bundle must hold", 1)[1].split("dotnet_root=", 1)[0]
        checks = "# every plugin the bundle must hold" + checks
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            for name in ("native/services/foo/CMakeLists.txt", "managed/services/Kiln.Foo/Kiln.Foo.csproj"):
                f = root / "repo" / name
                f.parent.mkdir(parents=True, exist_ok=True)
                f.touch()
            required = ("cmake/bin/plugins/kiln-eml.dll", "host/Kiln.Eml.dll", "cmake/bin/services/kiln-foo.dll",
                        "host/Kiln.Foo.dll", "host/Kiln.Game.dll", "host/Kiln.Api.dll", "host/Kiln.Libraries.json",
                        "mods/kiln-admin/Kiln.Admin.dll", "mods/kiln-admin/kiln.mod.json",
                        "mods/hello/Hello.dll", "mods/hello/kiln.mod.json", "cmake/bin/kiln-native-hello.dll",
                        "host/game/server-0123456789ab/Kiln.Game.dll")  # one per verified game build (typegen)
            for name in required:
                f = root / "out" / name
                f.parent.mkdir(parents=True, exist_ok=True)
                f.write_bytes(b"fixture")
            def run():
                return subprocess.run(["bash", "-c", 'set -euo pipefail; repo=$1; out=$2; bin=$out/cmake/bin; '
                                       'miss() { echo "$*" >&2; exit 1; };\n' + checks,
                                       "test", str(root / "repo"), str(root / "out")], capture_output=True, text=True)
            self.assertEqual(run().returncode, 0)
            for name in required:
                with self.subTest(missing=name):
                    f = root / "out" / name
                    f.unlink()
                    r = run()
                    self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
                    # the per-build Kiln.Game check is a glob: its message names the pattern, not the file
                    want = "host/game/<side>-<sha12>/Kiln.Game.dll" if name.startswith("host/game/") else str(f)
                    self.assertIn(want, r.stderr)
                    f.write_bytes(b"fixture")

    def test_release_requires_enshwick_notice_provenance(self):
        script = (HERE / "release.sh").read_text()
        checks = "ew_version=" + script.split("\new_version=", 1)[1].split('\npython3 "$lib/notices.py"', 1)[0]
        with tempfile.TemporaryDirectory() as d:
            r = subprocess.run(["bash", "-c", 'set -euo pipefail; stage=$1; KILN_OUT=$1/out; nuget_args=(); '
                                'die() { echo "$*" >&2; exit 1; };\n' + checks, "test", d],
                               capture_output=True, text=True)
            self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
            self.assertIn("Enshwick", r.stderr)
            # the provenance is read from the staged enshwick.tag (tag, then commit): a malformed one is refused as such
            tag = Path(d) / "enshwick/kiln/plugins/enshwick/enshwick.tag"
            tag.parent.mkdir(parents=True)
            tag.write_text("v1.0.0\nnot-a-commit\n")
            r = subprocess.run(["bash", "-c", 'set -euo pipefail; stage=$1; KILN_OUT=$1/out; nuget_args=(); '
                                'die() { echo "$*" >&2; exit 1; };\n' + checks, "test", d],
                               capture_output=True, text=True)
            self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
            self.assertIn("invalid Enshwick loader provenance: " + str(tag), r.stderr)

    def test_stage_and_deploy_ship_the_enshwick_tag(self):
        # stage.sh's and deploy-server.sh's Enshwick blocks, run on a build-runtime.sh output
        stage_sh = (ROOT / "tools/package/stage.sh").read_text().split("\new=$out/enshwick-runtime\n", 1)[1]
        stage_block = "ew=$out/enshwick-runtime\n" + stage_sh.split("\n# sigdb per side", 1)[0]
        deploy_sh = (ROOT / "tools/deploy-server.sh").read_text().split("\newb=$out/enshwick-runtime\n", 1)[1]
        deploy_block = "ewb=$out/enshwick-runtime\n" + deploy_sh.split("\nfi\n", 1)[0] + "\nfi\n"
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            ew = root / "out/enshwick-runtime"
            ew.mkdir(parents=True)
            files = {"enshwick.dll": "MZ fixture", "LICENSE": "MIT\n",
                     "enshwick.tag": "v1.0.0\n" + "0" * 40 + "\n"}
            for name, text in files.items():
                (ew / name).write_text(text)

            def run(block):
                return subprocess.run(["bash", "-c", 'set -euo pipefail; out=$1/out; stage=$1/stage; k=$1/server/kiln; '
                                       'die() { echo "$*" >&2; exit 1; }; miss() { die "$*"; };\n' + block, "test", d],
                                      capture_output=True, text=True)
            for block, dest in ((stage_block, root / "stage/enshwick/kiln/plugins/enshwick"),
                                (deploy_block, root / "server/kiln/plugins/enshwick")):
                r = run(block)
                self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
                self.assertEqual(sorted(p.name for p in dest.iterdir()),
                                 ["LICENSE.txt", "enshwick.dll", "enshwick.tag"])
                self.assertEqual((dest / "enshwick.tag").read_text(), files["enshwick.tag"])
            (ew / "enshwick.tag").unlink()
            r = run(stage_block)
            self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
            self.assertIn("incomplete Enshwick loader build: " + str(ew / "enshwick.tag"), r.stderr)

    def test_stage_is_strict_and_defaults(self):
        s = (ROOT / "tools/package/stage.sh").read_text()
        self.assertNotIn('warn "native plugin', s)
        self.assertIn('miss "native plugin kiln-$p failed to build', s)
        self.assertIn("KILN_RELEASE_BUILD", s)
        self.assertIn("tools/release/lib/plugins.py\" check", s)
        self.assertRegex(s, r'"emf": \{"sides": \["server", "client"\], "default": True')
        self.assertRegex(s, r'"enshwick": \{"sides": \["server", "client"\], "default": True')
        self.assertRegex(s, r'"greeneye": \{"sides": \["server", "client"\], "default": True, "requires": \["core"\]')
        self.assertIn("kiln-greeneye.*) comp=greeneye ;;", s)
        self.assertRegex(s, r'"sfi": \{"sides": \["server", "client"\], "default": True, "requires": \["core", "eml"\]')
        self.assertIn("build-runtime.sh", s)

    def test_release_runs_the_check(self):
        self.assertIn('"$lib/plugins.py" check --src "$src" "$runtime_zip"', (HERE / "release.sh").read_text())
        self.assertIn('"$lib/plugins.py" check --src "$src"', (HERE / "checks.sh").read_text())
        self.assertNotIn("--allow-missing", (HERE / "release.sh").read_text())
        self.assertIn("KILN_RELEASE_BUILD=1", (HERE / "release.sh").read_text())

    def test_release_refuses_lenient_stage_before_any_build(self):
        with tempfile.TemporaryDirectory() as d:
            r = subprocess.run(["bash", str(ROOT / "tools/package/stage.sh"), d + "/stage", "--allow-missing"],
                               env={**os.environ, "KILN_RELEASE_BUILD": "1", "KILN_OUT": d + "/out"},
                               capture_output=True, text=True, timeout=10)
            self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
            self.assertIn("never a release", r.stderr)
            self.assertFalse((Path(d) / "out").exists())

    def test_enshwick_notice_wiring(self):
        self.assertIn("--enshwick-src", (HERE / "release.sh").read_text())
        self.assertIn("def enshwick_entries", (HERE / "lib" / "notices.py").read_text())

    def test_stage_and_deploy_ship_source_built_emf_lua(self):
        stage_sh = (ROOT / "tools/package/stage.sh").read_text()
        deploy_sh = (ROOT / "tools/deploy-server.sh").read_text()
        remote_sh = (ROOT / "tools/release/lib/remote-win1-native.sh").read_text()
        bundled_sh = (ROOT / "native/plugins/emf/tests/run-bundled-lua.sh").read_text()

        # Packaging and deploy build and stage the source-built bin/emf-lua, without stage-emf-lua.py or ZIP fetches.
        self.assertNotIn("stage-emf-lua.py", stage_sh)
        self.assertNotIn("emf-lua-runtime", stage_sh)
        self.assertNotIn("emf-lua-runtime", deploy_sh)
        self.assertIn("targets+=(emf-lua)", stage_sh)
        self.assertIn('built emf-lua "$repo/native/build.sh" emf-lua', stage_sh)
        self.assertIn('"$repo/native/build.sh" emf-lua', deploy_sh)
        self.assertIn("targets+=(emf-lua)", remote_sh)
        self.assertIn("'emf-lua'", remote_sh)
        self.assertIn("${KILN_EMF_LUA_DIR:-$bin/emf-lua}", bundled_sh)

        stage_block = stage_sh.split("# EMF's Lua host (MIT):", 1)[1].split("\n# kiln-eml's archive inspector", 1)[0]
        stage_block = "# EMF's Lua host (MIT):" + stage_block

        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            repo, out, server = deploy_fixture(root)
            lua_bytes = b"MZ source-built emf-lua"
            mod_bytes = b'{"id":"lua","version":"1.43.0","emf":20}\n'
            emf_lic = (ROOT / "licenses/EMF-LICENSE.txt").read_bytes()
            lua_lic = (ROOT / "native/plugins/emf/lua/third_party/lua/LICENSE.txt").read_bytes()
            extras = {
                out / "cmake/bin/plugins/kiln-emf.dll": b"MZ emf",
                out / "cmake/bin/emf-lua/lua.dll": lua_bytes,
                out / "cmake/bin/emf-lua/mod.json": mod_bytes,
                repo / "licenses/EMF-LICENSE.txt": emf_lic,
                repo / "native/plugins/emf/lua/third_party/lua/LICENSE.txt": lua_lic,
            }
            for p, data in extras.items():
                p.parent.mkdir(parents=True, exist_ok=True)
                p.write_bytes(data)

            r = run_deploy(root)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            deploy_dir = server / "kiln/plugins/emf-lua"
            self.assertEqual(sorted(p.name for p in deploy_dir.iterdir()),
                             ["EMF-LICENSE.txt", "Lua-LICENSE.txt", "SOURCE.txt", "lua.dll", "mod.json"])

            stage_dir = root / "stage"
            (stage_dir / "emf/kiln/plugins").mkdir(parents=True)
            (stage_dir / "emf/kiln/plugins/kiln-emf.dll").write_bytes(b"MZ emf")
            rs = subprocess.run(["bash", "-c",
                                 'set -euo pipefail; repo=$1; bin=$2/cmake/bin; stage=$3; '
                                 'miss() { echo "MISS $*" >&2; exit 1; };\n' + stage_block,
                                 "test", str(repo), str(out), str(stage_dir)],
                                capture_output=True, text=True)
            self.assertEqual(rs.returncode, 0, rs.stdout + rs.stderr)
            staged_dir = stage_dir / "emf/kiln/plugins/emf-lua"
            self.assertEqual(sorted(p.name for p in staged_dir.iterdir()),
                             ["EMF-LICENSE.txt", "Lua-LICENSE.txt", "SOURCE.txt", "lua.dll", "mod.json"])

            # Parity: stage.sh and deploy-server.sh write identical files (including SOURCE.txt).
            for name in ("lua.dll", "mod.json", "EMF-LICENSE.txt", "Lua-LICENSE.txt", "SOURCE.txt"):
                self.assertEqual((staged_dir / name).read_bytes(), (deploy_dir / name).read_bytes(), name)
            self.assertEqual((staged_dir / "lua.dll").read_bytes(), lua_bytes)
            self.assertEqual((staged_dir / "mod.json").read_bytes(), mod_bytes)
            self.assertIn("native/plugins/emf/lua", (staged_dir / "SOURCE.txt").read_text())
            self.assertNotIn("EMF-0.6.23.zip", (staged_dir / "SOURCE.txt").read_text())

            # Missing source-built lua.dll fails staging via miss().
            (out / "cmake/bin/emf-lua/lua.dll").unlink()
            shutil.rmtree(staged_dir)
            rs_miss = subprocess.run(["bash", "-c",
                                      'set -euo pipefail; repo=$1; bin=$2/cmake/bin; stage=$3; '
                                      'miss() { echo "MISS $*" >&2; exit 1; };\n' + stage_block,
                                      "test", str(repo), str(out), str(stage_dir)],
                                     capture_output=True, text=True)
            self.assertEqual(rs_miss.returncode, 1, rs_miss.stdout + rs_miss.stderr)
            self.assertIn("MISS EMF Lua host:", rs_miss.stderr)

            # stage.sh's prebuilt path builds emf-lua only if the prebuilt bundle lacks bin/emf-lua.
            prebuilt_block = stage_sh.split("  if [[ -n ${KILN_NATIVE_PREBUILT:-} ]]; then", 1)[1].split(
                "  elif ! built native-all", 1)[0]
            prebuilt_block = "  if [[ -n ${KILN_NATIVE_PREBUILT:-} ]]; then\n" + prebuilt_block + "\n  fi\n"
            pre = root / "pre"
            (pre / "plugins").mkdir(parents=True)
            (pre / "kiln-core.dll").write_bytes(b"MZ core")
            (pre / "dinput8.dll").write_bytes(b"MZ proxy")
            (pre / "kiln_build.h").write_text('#define KILN_BUILD "+19700102.abc1234"\n')
            (repo / "native/plugins/emf/lua").mkdir(parents=True, exist_ok=True)
            (repo / "native/plugins/emf/lua/CMakeLists.txt").write_text("# lua\n")
            pre_env = ('set -euo pipefail; repo=$1; out=$2/pre-out; KILN_NATIVE_PREBUILT=$2/pre; '
                       'die() { echo "DIE $*" >&2; exit 1; }; '
                       'built() { printf "%s\\n" "$1" >> "$out/built.log"; }; '
                       'miss() { echo "MISS $*" >&2; exit 1; };\n' + prebuilt_block)
            rp1 = subprocess.run(["bash", "-c", pre_env, "test", str(repo), str(root)], capture_output=True, text=True)
            self.assertEqual(rp1.returncode, 0, rp1.stdout + rp1.stderr)
            self.assertIn("emf-lua\n", (root / "pre-out/built.log").read_text())
            (pre / "emf-lua").mkdir(parents=True)
            (pre / "emf-lua/lua.dll").write_bytes(lua_bytes)
            (pre / "emf-lua/mod.json").write_bytes(mod_bytes)
            (root / "pre-out/built.log").unlink()
            rp2 = subprocess.run(["bash", "-c", pre_env, "test", str(repo), str(root)], capture_output=True, text=True)
            self.assertEqual(rp2.returncode, 0, rp2.stdout + rp2.stderr)
            self.assertFalse((root / "pre-out/built.log").exists())

            # plugins.py check accepts the staged emf/kiln/plugins/emf-lua layout.
            (out / "cmake/bin/emf-lua/lua.dll").write_bytes(lua_bytes)
            rs_ok = subprocess.run(["bash", "-c",
                                    'set -euo pipefail; repo=$1; bin=$2/cmake/bin; stage=$3; '
                                    'miss() { echo "MISS $*" >&2; exit 1; };\n' + stage_block,
                                    "test", str(repo), str(out), str(stage_dir)],
                                   capture_output=True, text=True)
            self.assertEqual(rs_ok.returncode, 0, rs_ok.stdout + rs_ok.stderr)
            (stage_dir / "kiln-runtime.json").write_text(json.dumps({"format": 1, "components": COMPONENTS}))
            comp_files = [(p, c) for p, c in pl.expected(str(ROOT)) if c == "emf"]
            got_comps, got_files = pl.from_stage(str(stage_dir))
            self.assertEqual(pl.problems(comp_files, got_comps, got_files), [])


class LabOnlyReleaseScanTests(unittest.TestCase):
    """The release's last gate (checks.sh: release.py scan over every file and archive of the release folder) refuses the
    lab-only parts in any artifact, however it got there: kiln-labbot (bot players, native/services/labbot) and the
    labbot-test mod (mods/tests/labbot-test, their control channel). stage.sh leaves them out of the runtime bundle and
    deploy-server.sh deploys them to labs only; this check holds for the server packs, the SDK and every nested archive too
    (review-int, dev.32 beta 1)."""

    def scan(self, files):
        with tempfile.TemporaryDirectory() as d:
            root = Path(d) / "release"
            for rel, data in files.items():
                if rel.endswith(".tar.gz"):  # the release's source/ archives (release.sh: git archive of the commit)
                    p = root / rel
                    p.parent.mkdir(parents=True, exist_ok=True)
                    with tarfile.open(p, "w:gz") as t:
                        for inner, body in data.items():
                            ti = tarfile.TarInfo(inner)
                            ti.size = len(body)
                            t.addfile(ti, io.BytesIO(body))
                elif rel.endswith(".zip"):
                    p = root / rel
                    p.parent.mkdir(parents=True, exist_ok=True)
                    with zipfile.ZipFile(p, "w") as z:
                        for inner, body in data.items():
                            if inner.endswith(".zip"):  # one archive inside another (the SDK holding a bundle)
                                buf = Path(d) / "inner.zip"
                                with zipfile.ZipFile(buf, "w") as zi:
                                    for n, b in body.items():
                                        zi.writestr(n, b)
                                z.write(buf, inner)
                            else:
                                z.writestr(inner, body)
                else:
                    p = root / rel
                    p.parent.mkdir(parents=True, exist_ok=True)
                    p.write_bytes(data)
            s = release.Scanner([], d)
            for rel in release.release_files(str(root)):
                s.scan_file(str(root / rel), rel)
            return s.problems

    def test_aitarget_probe_is_refused_except_as_source(self):
        problems = self.scan({"server/pack.zip": {"kiln/mods/aitarget-lab/kiln.mod.json": b"{}"},
                              "samples/probe.zip": {"AiTargetLab.dll": b"MZ fixture"}})
        self.assertTrue(any("aitarget-lab/kiln.mod.json" in p for p in problems), problems)
        self.assertTrue(any("AiTargetLab.dll" in p for p in problems), problems)
        src = "source/kiln-0.2.0-dev.32-src.tar.gz"
        self.assertEqual(self.scan({src: {"kiln/mods/tests/aitarget-lab/AiTargetLabMod.cs": b"// source"}}), [])
        self.assertTrue(self.scan({src: {"kiln/mods/tests/aitarget-lab/bin/AiTargetLab.dll": b"MZ fixture"}}))

    def test_damage_lab_probe_is_refused_except_as_source(self):
        problems = self.scan({"server/pack.zip": {"kiln/mods/damage-lab/kiln.mod.json": b"{}"},
                              "samples/probe.zip": {"DamageLab.dll": b"MZ fixture"}})
        self.assertTrue(any("damage-lab/kiln.mod.json" in p for p in problems), problems)
        self.assertTrue(any("DamageLab.dll" in p for p in problems), problems)
        src = "source/kiln-0.2.0-dev.32-src.tar.gz"
        self.assertEqual(self.scan({src: {"kiln/mods/tests/damage-lab/DamageLabMod.cs": b"// source"}}), [])
        self.assertTrue(self.scan({src: {"kiln/mods/tests/damage-lab/bin/DamageLab.dll": b"MZ fixture"}}))

    def test_atkspeed_probe_is_refused_except_as_source(self):
        problems = self.scan({"server/pack.zip": {"kiln/mods/atkspeed-test/kiln.mod.json": b"{}"},
                              "sdk/probe.zip": {"nested.zip": {"AtkSpeedTest.dll": b"MZ fixture"}},
                              "AtkSpeedTest.pdb": b"pdb"})
        self.assertEqual(len(problems), 3, problems)
        src = "source/kiln-0.2.0-dev.32-src.tar.gz"
        self.assertEqual(self.scan({src: {"kiln/mods/tests/atkspeed-test/AtkSpeedTestMod.cs": b"// source",
                                         "kiln/mods/tests/atkspeed-test/kiln.mod.json": b"{}"}}), [])
        self.assertTrue(self.scan({src: {"kiln/mods/tests/atkspeed-test/bin/AtkSpeedTest.dll": b"MZ fixture"}}))

    def test_modattr_lab_probe_is_refused_except_as_source(self):
        problems = self.scan({"server/pack.zip": {"kiln/mods/modattr-lab/kiln.mod.json": b"{}"},
                              "sdk/probe.zip": {"nested.zip": {"ModAttrLabTest.dll": b"MZ fixture"}},
                              "ModAttrLabTest.pdb": b"pdb"})
        self.assertEqual(len(problems), 3, problems)
        src = "source/kiln-0.2.0-dev.32-src.tar.gz"
        self.assertEqual(self.scan({src: {"kiln/mods/tests/modattr-lab-test/ModAttrLabMod.cs": b"// source",
                                         "kiln/mods/tests/modattr-lab-test/kiln.mod.json": b"{}"}}), [])
        self.assertTrue(self.scan({src: {"kiln/mods/tests/modattr-lab-test/bin/ModAttrLabTest.dll": b"MZ fixture"}}))

    def test_lab_probes_are_refused_except_as_source(self):
        src = "source/kiln-0.2.0-dev.32-src.tar.gz"
        for mod, assembly in (("carried-lab-test", "CarriedLabTest"), ("routines-travel-test", "RoutinesTravelTest"),
                              ("tool-materials-test", "ToolMaterialsTest")):
            with self.subTest(mod=mod):
                problems = self.scan({"server/pack.zip": {f"kiln/mods/{mod}/kiln.mod.json": b"{}"},
                                      "sdk/probe.zip": {"nested.zip": {f"{assembly}.dll": b"MZ fixture"}},
                                      f"{assembly}.pdb": b"pdb"})
                self.assertEqual(len(problems), 3, problems)
                self.assertEqual(self.scan({src: {f"kiln/mods/tests/{mod}/{assembly}Mod.cs": b"// source",
                                                  f"kiln/mods/tests/{mod}/kiln.mod.json": b"{}"}}), [])
                self.assertTrue(self.scan({src: {f"kiln/mods/tests/{mod}/bin/{assembly}.dll": b"MZ fixture"}}))

    def test_kiln_labbot_in_a_bundle_is_refused(self):
        problems = self.scan({"kiln-runtime-0.2.0.zip": {"core/kiln/services/kiln-labbot.dll": b"MZ fixture",
                                                          "core/kiln/services/kiln-labbot.pdb": b"pdb",
                                                          "core/kiln/services/kiln-world.dll": b"MZ fixture"}})
        self.assertEqual(len([p for p in problems if "kiln-labbot" in p]), 2, problems)
        self.assertTrue(all("lab" in p for p in problems), problems)

    def test_kiln_devbridge_and_its_test_programs_are_refused_anywhere(self):
        problems = self.scan({"kiln-runtime-0.2.0.zip": {"core/kiln/plugins/kiln-devbridge.dll": b"MZ fixture",
                                                          "core/kiln/plugins/kiln-devbridge.pdb": b"pdb",
                                                          "core/kiln/plugins/kiln-world.dll": b"MZ fixture"},
                              "sdk/kiln-sdk.zip": {"bundle/kiln-runtime.zip": {"devbridge-pipe-test.exe": b"MZ fixture",
                                                                              "devbridge-plugin-test.pdb": b"pdb"}},
                              "devbridge-plugin-test.exe": b"MZ fixture"})
        self.assertEqual(len([p for p in problems if "devbridge" in p]), 5, problems)
        self.assertFalse(any("kiln-world" in p for p in problems), problems)
        # the source of the tool is source, not a built part
        src = "source/kiln-0.2.0-dev.32-src.tar.gz"
        self.assertEqual(self.scan({src: {"native/spikes/devbridge/src/plugin.cpp": b"// source"}}), [])
        self.assertTrue(self.scan({src: {"bin/kiln-devbridge.dll": b"MZ fixture"}}))

    def test_labbot_test_mod_in_a_server_pack_is_refused(self):
        problems = self.scan({"server/kiln-server-pack.zip": {"kiln/mods/labbot-test/kiln.mod.json": b"{}",
                                                              "kiln/mods/labbot-test/LabBotTest.dll": b"MZ fixture",
                                                              "kiln/mods/kiln-admin/Kiln.Admin.dll": b"MZ fixture"}})
        self.assertTrue(any("labbot-test/kiln.mod.json" in p for p in problems), problems)
        self.assertTrue(any("LabBotTest.dll" in p for p in problems), problems)
        self.assertFalse(any("Kiln.Admin" in p for p in problems), problems)

    def test_the_lab_agent_and_its_listener_never_ship(self):
        problems = self.scan({"server/kiln-server-pack.zip": {"kiln/mods/lab-agent/kiln.mod.json": b"{}",
                                                              "kiln/mods/hit-listener/kiln.mod.json": b"{}"},
                              "samples/Agent.zip": {"LabAgent.dll": b"MZ fixture", "HitListener.pdb": b"pdb"}})
        self.assertEqual(len(problems), 4, problems)
        src = "source/kiln-0.2.0-dev.32-src.tar.gz"
        self.assertEqual(self.scan({src: {"kiln/mods/tests/lab-agent/AgentMod.cs": b"// source",
                                          "kiln/mods/tests/hit-listener/kiln.mod.json": b"{}"}}), [])
        self.assertTrue(self.scan({src: {"kiln/mods/tests/lab-agent/bin/LabAgent.dll": b"MZ fixture"}}))

    def test_tools_test_mod_never_ships_even_nested_or_renamed(self):
        problems = self.scan({"server/kiln-server-pack.zip": {"kiln/mods/tools-test/kiln.mod.json": b"{}",
                                                               "kiln/mods/tools-test/ToolsTest.dll": b"MZ fixture"},
                              "sdk/kiln-sdk.zip": {"bundle/kiln-runtime.zip": {"core/kiln/mods/tools-test/ToolsTest.dll": b"MZ fixture"}},
                              "samples/ToolsTest.zip": {"ToolsTest.dll": b"MZ fixture"},
                              "ToolsTest.pdb": b"pdb"})
        # Two DLLs match both the folder and assembly rules; five distinct leaked files are refused.
        self.assertEqual(len(problems), 7, problems)
        self.assertTrue(all("lab servers only" in p for p in problems), problems)
        src = "source/kiln-0.2.0-dev.32-src.tar.gz"
        self.assertEqual(self.scan({src: {"kiln/mods/tests/tools-test/ToolsTestMod.cs": b"class ToolsTestMod {}",
                                         "kiln/mods/tests/tools-test/kiln.mod.json": b"{}"}}), [])
        self.assertTrue(self.scan({src: {"kiln/mods/tests/tools-test/bin/ToolsTest.dll": b"MZ fixture"}}))

    def test_lab_only_parts_nested_or_loose_are_refused(self):
        problems = self.scan({"sdk/kiln-sdk.zip": {"bundle/kiln-runtime.zip": {"kiln/services/kiln-labbot.dll": b"MZ fixture"}},
                              "samples/LabBotTest.zip": {"LabBotTest.dll": b"MZ fixture"},
                              "kiln-labbot.dll": b"MZ fixture"})
        self.assertTrue(any("kiln-runtime.zip!kiln/services/kiln-labbot.dll" in p for p in problems), problems)
        self.assertTrue(any(p.startswith("samples/LabBotTest.zip!LabBotTest.dll") for p in problems), problems)
        self.assertTrue(any(p.startswith("kiln-labbot.dll") for p in problems), problems)

    def test_what_players_get_about_lab_bots_is_not_refused(self):
        # the public API (Kiln.Players' LabBots refuses where kiln.labbot is not loaded), its reference pages, the docs that
        # name the lab tools, sigdb's symbol definitions and the ABI header are not the lab-only parts
        problems = self.scan({"kiln-runtime-0.2.0.zip": {"core/kiln/host/Kiln.Players.dll": b"MZ fixture",
                                                          "sigdb-server/kiln/sigdb/symbols/server.d/labbot.json": b"{}"},
                              "sdk/api/api/Kiln.LabBots.html": b"<html>LabBots</html>",
                              "sdk/docs/modding/testing.md": b"tools/labbot and mods/tests/labbot-test on a lab server",
                              "sdk/include/services/kiln_labbot.h": b"/* kiln.labbot */"})
        self.assertEqual(problems, [])

    def test_the_corresponding_source_archive_is_not_refused(self):
        # source/kiln-<version>-src.tar.gz is git archive of the commit: it holds mods/tests/labbot-test and
        # native/services/labbot as source (every release since dev.32 does), which is no lab part anyone runs; a built
        # lab part there, or the source folder of the mod outside the source archive, is still refused
        src = "source/kiln-0.2.0-dev.32-src.tar.gz"
        problems = self.scan({src: {"kiln-0.2.0-dev.32/mods/tests/labbot-test/LabBotTestMod.cs": b"class LabBotTestMod {}",
                                    "kiln-0.2.0-dev.32/mods/tests/labbot-test/kiln.mod.json": b"{}",
                                    "kiln-0.2.0-dev.32/native/services/labbot/labbot.cpp": b"// kiln-labbot"}})
        self.assertEqual(problems, [])
        problems = self.scan({src: {"kiln-0.2.0-dev.32/mods/tests/labbot-test/bin/LabBotTest.dll": b"MZ fixture",
                                    "kiln-0.2.0-dev.32/native/build/bin/services/kiln-labbot.dll": b"MZ fixture"},
                              "samples/labbot-test/kiln.mod.json": b"{}"})
        self.assertTrue(any(p.startswith(src + "!") and "LabBotTest.dll" in p for p in problems), problems)
        self.assertTrue(any(p.startswith(src + "!") and "kiln-labbot.dll" in p for p in problems), problems)
        self.assertTrue(any(p.startswith("samples/labbot-test/kiln.mod.json") for p in problems), problems)


class EnshwickPinTests(unittest.TestCase):
    SCRIPT = ROOT / "native/plugins/enshwick/tools/build-runtime.sh"

    def test_pin_is_a_full_commit(self):
        s = self.SCRIPT.read_text()
        # any release tag (the pin moves with Enshwick's releases; 1.0.0 since dev.33.33), always with its full commit
        self.assertRegex(s, r'\nTAG="v\d+\.\d+\.\d+(-[0-9A-Za-z.]+)?"\n')
        self.assertRegex(s, r'\nCOMMIT="[0-9a-f]{40}"\n')

    def run_script(self, kiln_out, *args):
        env = {**os.environ, "KILN_OUT": str(kiln_out), "CARGO_TARGET_DIR": str(kiln_out / "cargo")}
        return subprocess.run(["bash", str(self.SCRIPT), *args], env=env, capture_output=True, text=True, timeout=60)

    def test_wrong_checkout_is_refused(self):
        with tempfile.TemporaryDirectory(prefix="kiln-enshwick-pin-") as d:
            out = Path(d)
            tag = re.search(r'\nTAG="([^"]+)"', self.SCRIPT.read_text()).group(1)
            src = out / "runtime-src" / f"enshwick-{tag}"
            src.mkdir(parents=True)
            git = ["git", "-C", str(src), "-c", "user.name=t", "-c", "user.email=t@t", "-c", "commit.gpgsign=false"]
            subprocess.run(["git", "init", "-q", str(src)], check=True)
            (src / "LICENSE").write_text("not enshwick\n")
            subprocess.run(git + ["add", "LICENSE"], check=True)
            subprocess.run(git + ["commit", "-q", "-m", "x"], check=True)
            r = self.run_script(out)
            self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
            self.assertIn("not the pinned", r.stderr)
            self.assertFalse((out / "enshwick-runtime").exists())

    def test_tag_without_commit_is_refused(self):
        with tempfile.TemporaryDirectory(prefix="kiln-enshwick-pin-") as d:
            r = self.run_script(Path(d), "--tag", "v9.9.9")
            self.assertEqual(r.returncode, 1)
            self.assertIn("go together", r.stderr)


class EnshwickBuildTests(unittest.TestCase):
    """Real Git repositories, local transport only; Cargo records what it would compile."""
    SCRIPT = EnshwickPinTests.SCRIPT
    REPO = "https://github.com/enshwick/enshwick.git"
    TAG = "v-test"

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory(prefix="kiln-enshwick-build-")
        self.addCleanup(self.tmp.cleanup)
        self.dir = Path(self.tmp.name)
        self.out = self.dir / "out with spaces"
        self.src = self.out / "runtime-src" / ("enshwick-" + self.TAG)
        self.upstream = self.dir / "upstream"
        self.upstream.mkdir()
        self.git_bin = shutil.which("git")
        self.git(self.upstream, "init", "-q")
        for name, body in {"LICENSE": "upstream copyright\n", "Cargo.lock": "# pinned lock\n", "Cargo.toml": "[workspace]\n"}.items():
            (self.upstream / name).write_text(body)
        self.commit = self.commit_upstream()
        self.git(self.upstream, "tag", self.TAG)
        self.src.parent.mkdir(parents=True)
        subprocess.run([self.git_bin, "clone", "-q", str(self.upstream), str(self.src)], check=True)
        self.git(self.src, "remote", "set-url", "origin", self.REPO)
        self.bin = self.dir / "bin"
        self.bin.mkdir()
        # Rewrite transport only, so get-url and config inspection still see the real upstream URL.
        self.executable("git", '''#!/usr/bin/env python3
import os, sys
args = sys.argv[1:]
if "status" in args and os.environ.get("TEST_STATUS_FAIL"):
    sys.exit(128)
if "clone" in args or "fetch" in args:
    args = ["-c", "url." + os.environ["TEST_UPSTREAM"] + ".insteadOf=" + os.environ["TEST_REPO"]] + args
os.execv(os.environ["TEST_GIT"], [os.environ["TEST_GIT"], *args])
''')
        self.executable("cargo", '''#!/usr/bin/env python3
import json, os, pathlib, sys
root = pathlib.Path.cwd()
if os.environ.get("TEST_SWAP"):
    src = pathlib.Path(os.environ["TEST_SOURCE"])
    src.rename(src.with_name(src.name + "-old"))
    src.mkdir()
    (src / "LICENSE").write_text("swapped copyright")
record = {"args": sys.argv[1:], "flags": os.environ.get("CARGO_ENCODED_RUSTFLAGS", "").split("\\x1f"),
          "license": (root / "LICENSE").read_text(), "lock": (root / "Cargo.lock").read_text(), "cwd": str(root),
          "toolchain": os.environ.get("RUSTUP_TOOLCHAIN")}
pathlib.Path(os.environ["TEST_RECORD"]).write_text(json.dumps(record))
dest = pathlib.Path(os.environ["CARGO_TARGET_DIR"]) / "x86_64-pc-windows-msvc/release"
dest.mkdir(parents=True, exist_ok=True)
(dest / "enshwick_loader.dll").write_bytes(b"MZ fixture")
''')
        self.record = self.dir / "cargo.json"
        self.env = {**os.environ, "PATH": str(self.bin) + os.pathsep + os.environ["PATH"],
                    "TEST_GIT": self.git_bin, "TEST_UPSTREAM": str(self.upstream), "TEST_REPO": self.REPO,
                    "TEST_RECORD": str(self.record), "TEST_SOURCE": str(self.src),
                    "KILN_OUT": str(self.out), "CARGO_TARGET_DIR": str(self.out / "cargo")}
        self.env.pop("CARGO_ENCODED_RUSTFLAGS", None)
        self.env.pop("RUSTFLAGS", None)

    def git(self, repo, *args):
        return subprocess.check_output([self.git_bin, "-C", str(repo), "-c", "user.name=t", "-c", "user.email=t@t",
                                        "-c", "commit.gpgsign=false", *args], text=True).strip()

    def commit_upstream(self):
        self.git(self.upstream, "add", ".")
        self.git(self.upstream, "commit", "-qm", "fixture")
        return self.git(self.upstream, "rev-parse", "HEAD")

    def executable(self, name, body):
        path = self.bin / name
        path.write_text(body)
        path.chmod(0o755)

    def run_build(self, **env):
        return subprocess.run(["bash", str(self.SCRIPT), "--tag", self.TAG, "--commit", self.commit],
                              env={**self.env, **env}, capture_output=True, text=True, timeout=30)

    def refused(self, **env):
        r = self.run_build(**env)
        self.assertNotEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertFalse(self.record.exists(), r.stdout + r.stderr)
        return r

    def test_changed_remote_is_refused(self):
        self.git(self.src, "remote", "set-url", "origin", "https://example.invalid/swapped.git")
        self.assertIn("remote", self.refused().stderr)

    def test_git_status_failure_is_not_treated_as_a_clean_checkout(self):
        self.refused(TEST_STATUS_FAIL="1")

    def test_fresh_clone_uses_the_tag_and_pin(self):
        shutil.rmtree(self.src)
        r = self.run_build()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertEqual((self.out / "enshwick-runtime/enshwick.tag").read_text(), self.TAG + "\n" + self.commit + "\n")
        self.assertEqual(sorted(p.name for p in (self.out / "enshwick-runtime").iterdir()),
                         ["LICENSE", "enshwick.dll", "enshwick.tag"])

    def test_the_tags_toolchain_file_decides_the_compiler(self):
        # a build machine that exports RUSTUP_TOOLCHAIN (the rented runners do) would override the pinned source's
        # rust-toolchain.toml, and Enshwick 1.0.0 needs a newer compiler than theirs
        r = self.run_build(RUSTUP_TOOLCHAIN="1.0.0")
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIsNone(json.loads(self.record.read_text())["toolchain"])

    def test_reused_checkout_refetches_tag_and_refuses_a_moved_tag(self):
        (self.upstream / "LICENSE").write_text("changed upstream\n")
        self.commit_upstream()
        self.git(self.upstream, "tag", "-f", self.TAG)
        self.assertIn("pinned", self.refused().stderr)

    def test_dirty_ignored_and_index_hidden_changes_are_refused(self):
        for kind in ("tracked", "untracked", "ignored", "assume-unchanged", "skip-worktree"):
            with self.subTest(kind=kind):
                if kind in ("tracked", "assume-unchanged", "skip-worktree"):
                    if kind != "tracked":
                        self.git(self.src, "update-index", "--" + kind, "LICENSE")
                    (self.src / "LICENSE").write_text("tampered\n")
                else:
                    (self.src / "injected").write_text("tampered\n")
                    if kind == "ignored":
                        (self.src / ".git/info/exclude").write_text("injected\n")
                self.refused()
                self.git(self.src, "update-index", "--no-assume-unchanged", "--no-skip-worktree", "LICENSE")
                self.git(self.src, "reset", "--hard", "HEAD")
                self.git(self.src, "clean", "-fdx")

    def test_checkout_symlink_is_refused(self):
        moved = self.src.with_name("other")
        self.src.rename(moved)
        self.src.symlink_to(moved, target_is_directory=True)
        self.refused()

    def test_cached_git_objects_cannot_impersonate_the_pinned_bytes(self):
        oid = self.git(self.src, "rev-parse", "HEAD:LICENSE")
        data = b"tampered copyright\n"
        obj = self.src / ".git/objects" / oid[:2] / oid[2:]
        replacement = obj.with_suffix(".tmp")
        replacement.write_bytes(zlib.compress(b"blob " + str(len(data)).encode() + b"\0" + data))
        replacement.replace(obj)  # break the fixture clone's hardlink without altering the upstream
        (self.src / "LICENSE").write_bytes(data)
        self.git(self.src, "update-index", "--assume-unchanged", "LICENSE")
        self.refused()

    def test_pinned_submodule_and_lfs_are_refused(self):
        for kind in ("submodule", "lfs"):
            with self.subTest(kind=kind):
                if kind == "submodule":
                    self.git(self.upstream, "update-index", "--add", "--cacheinfo", "160000," + self.commit + ",nested")
                    self.git(self.upstream, "commit", "-qm", "gitlink")
                else:
                    self.git(self.upstream, "rm", "--cached", "nested")
                    (self.upstream / ".gitattributes").write_text("*.dat filter=lfs diff=lfs merge=lfs -text\n")
                    (self.upstream / "large.dat").write_text("version https://git-lfs.github.com/spec/v1\noid sha256:" + "a" * 64 + "\nsize 99\n")
                    self.commit_upstream()
                self.commit = self.git(self.upstream, "rev-parse", "HEAD")
                self.git(self.upstream, "tag", "-f", self.TAG)
                self.git(self.src, "fetch", str(self.upstream), "HEAD")
                self.git(self.src, "reset", "--hard", "FETCH_HEAD")
                self.refused()

    def test_locked_build_preserves_release_and_plain_rustflags(self):
        for flags in ({"CARGO_ENCODED_RUSTFLAGS": "--remap-path-prefix=/home/person=/build\x1f-Cdebuginfo=0"},
                      {"RUSTFLAGS": "--remap-path-prefix=/home/person=/build -Cdebuginfo=0"}):
            with self.subTest(flags=flags):
                r = self.run_build(**flags)
                self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
                record = json.loads(self.record.read_text())
                self.assertIn("--locked", record["args"])
                self.assertEqual(record["lock"], "# pinned lock\n")
                self.assertNotEqual(record["cwd"], str(self.src))
                self.assertIn("--remap-path-prefix=" + record["cwd"] + "=/enshwick", record["flags"])
                for flag in ("--remap-path-prefix=/home/person=/build", "-Cdebuginfo=0", "-Ctarget-feature=+crt-static", "-Ctarget-cpu=x86-64-v2"):
                    self.assertIn(flag, record["flags"])

    def test_swapping_cached_path_cannot_change_the_built_source_or_license(self):
        r = self.run_build(TEST_SWAP="1")
        if r.returncode == 0:
            self.assertEqual((self.out / "enshwick-runtime/LICENSE").read_text(), "upstream copyright\n")
        else:
            self.assertFalse((self.out / "enshwick-runtime/enshwick.dll").exists())


class EnshwickNoticeTests(unittest.TestCase):
    def test_reachable_workspace_and_external_crates_keep_their_actual_notices(self):
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            (root / ".git").mkdir()
            (root / "LICENSE").write_text("Copyright upstream\nMIT permission\n")
            packages = []
            for name in ("enshwick-loader", "enshwick-api", "dependency", "build-only"):
                directory = root / name
                directory.mkdir()
                (directory / "Cargo.toml").touch()
                if name in ("dependency", "build-only"):
                    (directory / "LICENSE").write_text("Copyright " + name)
                packages.append({"id": name, "name": name, "version": "1", "license": "MIT",
                                 "manifest_path": str(directory / "Cargo.toml")})
            meta = {"packages": packages, "workspace_members": ["enshwick-loader", "enshwick-api"],
                    "resolve": {"nodes": [
                        {"id": "enshwick-loader", "deps": [{"pkg": "enshwick-api", "dep_kinds": [{"kind": None}]},
                                                            {"pkg": "build-only", "dep_kinds": [{"kind": "build"}]}]},
                        {"id": "enshwick-api", "deps": [{"pkg": "dependency", "dep_kinds": [{"kind": None}]}]},
                        {"id": "dependency", "deps": []}, {"id": "build-only", "deps": []}]}}
            with patch.object(notices.subprocess, "check_output", side_effect=["a" * 40, json.dumps(meta).encode()]):
                entries = notices.enshwick_entries(d)
            by_name = {e[0]: e for e in entries}
            self.assertIn("enshwick-api", by_name)
            self.assertNotIn("build-only", by_name)
            self.assertIn(("LICENSE", "Copyright dependency"), by_name["dependency"][4])
            self.assertIn(("LICENSE", "Copyright upstream\nMIT permission"), by_name["enshwick-api"][4])
            (root / "dependency/LICENSE").unlink()
            # no licence file but a declared licence with a standard text (bcdec_rs 0.2.1, MIT): no files, so the
            # renderer prints the standard text and says the package had none
            with patch.object(notices.subprocess, "check_output", side_effect=["a" * 40, json.dumps(meta).encode()]):
                entries = notices.enshwick_entries(d)
            self.assertEqual({e[0]: e for e in entries}["dependency"][4], [])
            # neither a file nor a licence with a known text: refused
            for p in packages:
                if p["name"] == "dependency":
                    p["license"] = "LicenseRef-Unknown"
            with patch.object(notices.subprocess, "check_output", side_effect=["a" * 40, json.dumps(meta).encode()]):
                with self.assertRaisesRegex(RuntimeError, "dependency.*licence"):
                    notices.enshwick_entries(d)


if __name__ == "__main__":
    unittest.main()
