#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""What a build of this tree calls itself (tools/release/version.sh build): a release's own VERSION as it is, a committed
tree's working version (0.2.0-dev) as "<current release>.local" (0.2.0-dev.32.37.local), so a mod's
"kiln": ">=0.2.0-dev.32.36" accepts a local build.

The rule has four implementations that must agree: version.sh (also what tools/package/stage.sh and kiln-sfi's build.sh
use), native/cmake/kiln_version.cmake (the core's KilnCore/1 marker, the proxy's, kiln_build_stamp()),
managed/KilnVersion.props (the assemblies' version, Kiln.Api's Kiln.Build stamp) and crates/kiln-manage/build_version.rs
(run on the same table by crates/kiln-manage/tests/contracts.rs). Each runs here on tools/release/testdata/effective-version.json,
on a scratch tree per case; cmake and dotnet are skipped when missing.
    python3 -I tools/release/test_version.py
"""
import json
import os
import re
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
CASES = json.loads((REPO / "tools/release/testdata/effective-version.json").read_text(encoding="utf-8"))["cases"]
PAGE = "agent/skills/kiln-modding/references/versions.md"
COPIED = ["tools/release/version.sh", "native/cmake/kiln_version.cmake", "managed/KilnVersion.props"]
PROBE = '<Project><Import Project="{props}" /><Target Name="x" /></Project>\n'


def tree(root, version, page):
    for rel in COPIED:
        (root / rel).parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(REPO / rel, root / rel)
    (root / "VERSION").write_bytes(version.encode())
    (root / PAGE).parent.mkdir(parents=True, exist_ok=True)
    (root / PAGE).write_bytes(page.encode())
    return root


def env():
    # a caller's own KilnVersion (release.sh exports one) would stand over the file, and KILN_* names are not this test's
    return {k: v for k, v in os.environ.items() if k != "KilnVersion"}


def by_script(root, warned=None):
    done = subprocess.run(["bash", str(root / "tools/release/version.sh"), "build"], capture_output=True, text=True, env=env())
    assert done.returncode == 0, done.stderr
    if warned is not None:
        warned.append(done.stderr.strip())
    return done.stdout.strip()


def by_cmake(root, warned=None):
    done = subprocess.run(["cmake", f"-DKILN_REPO_DIR={root}", f"-DKILN_BASH={shutil.which('bash')}", "-DKILN_VERSION_PRINT=ON",
                           "-P", str(root / "native/cmake/kiln_version.cmake")], capture_output=True, text=True, env=env())
    assert done.returncode == 0, done.stderr
    if warned is not None:
        warned.append(done.stderr.strip())
    return done.stdout.strip()


def by_msbuild(root, given=None, warned=None):
    # the probe lives in a scratch folder of its own, never in the tree it asks about
    with tempfile.TemporaryDirectory(prefix="kiln-version-probe-") as probe_dir:
        probe = Path(probe_dir) / "probe.proj"
        probe.write_text(PROBE.format(props=root / "managed/KilnVersion.props"))
        e = env()
        if given is not None:
            e["KilnVersion"] = given
        done = subprocess.run(["dotnet", "msbuild", str(probe), "-getProperty:KilnVersion", "-getProperty:KilnVersionWarning",
                               "-nologo"], capture_output=True, text=True, env=e, cwd=probe_dir)
    assert done.returncode == 0, done.stdout + done.stderr
    props = json.loads(done.stdout)["Properties"]
    if warned is not None:
        warned.append(props["KilnVersionWarning"].strip())
    return props["KilnVersion"].strip()


HAS_CMAKE = shutil.which("cmake") is not None
HAS_DOTNET = shutil.which("dotnet") is not None


class EffectiveVersion(unittest.TestCase):
    def test_every_case_in_every_implementation(self):
        with tempfile.TemporaryDirectory(prefix="kiln-version-") as tmp:
            for n, case in enumerate(CASES):
                root = tree(Path(tmp) / str(n), case["version"], case["page"])
                impls = [("version.sh", by_script)] + ([("kiln_version.cmake", by_cmake)] if HAS_CMAKE else []) \
                    + ([("KilnVersion.props", by_msbuild)] if HAS_DOTNET else [])
                for impl, by in impls:
                    with self.subTest(case["name"], impl=impl):
                        warned = []
                        self.assertEqual(by(root, warned=warned), case["expect"])
                        # the warning names the page; no warning is no text at all
                        if case["warn"]:
                            self.assertIn("versions.md has no usable", " ".join(warned[0].split()))  # CMake wraps lines
                        else:
                            self.assertEqual(warned[0], "")

    @unittest.skipUnless(HAS_DOTNET, "no dotnet")
    def test_a_given_KilnVersion_stands_over_the_file(self):
        # tools/release/release.sh exports KilnVersion=<the release> before it builds
        with tempfile.TemporaryDirectory(prefix="kiln-version-") as tmp:
            root = tree(Path(tmp), "0.2.0-dev\n", "**Current:** Kiln 0.2.0-dev.32.37, x\n")
            self.assertEqual(by_msbuild(root, given="0.2.0-dev.32.38"), "0.2.0-dev.32.38")
            self.assertEqual(by_msbuild(root), "0.2.0-dev.32.37.local")

    def test_no_versions_page_at_all_warns_and_stays_VERSION(self):
        with tempfile.TemporaryDirectory(prefix="kiln-version-") as tmp:
            for version, expect, warns in (("0.2.0-dev\n", "0.2.0-dev", True), ("0.2.0-dev.32.37\n", "0.2.0-dev.32.37", False)):
                root = tree(Path(tmp) / version.strip(), version, "")
                (root / PAGE).unlink()
                impls = [by_script] + ([by_cmake] if HAS_CMAKE else []) + ([by_msbuild] if HAS_DOTNET else [])
                for by in impls:
                    with self.subTest(version=version, impl=by.__name__):
                        warned = []
                        self.assertEqual(by(root, warned=warned), expect)
                        self.assertEqual(bool(warned[0]), warns, warned[0])

    @unittest.skipUnless(HAS_DOTNET, "no dotnet")
    def test_no_VERSION_file_is_unknown_not_local(self):
        with tempfile.TemporaryDirectory(prefix="kiln-version-") as tmp:
            root = tree(Path(tmp), "", "**Current:** Kiln 0.2.0-dev.32.37, x\n")
            (root / "VERSION").unlink()
            self.assertEqual(by_msbuild(root), "0.0.0-unknown")

    def test_this_tree_says_its_current_release_local(self):
        # a release export (VERSION numbered) is the release's own: nothing to check but that it is as it is
        version = (REPO / "VERSION").read_text().strip()
        page = (REPO / PAGE).read_text(encoding="utf-8")
        current = re.search(r"^\*\*Current:\*\* Kiln ([0-9A-Za-z.+-]+)", page, re.M)
        self.assertIsNotNone(current, f"{PAGE} has no '**Current:** Kiln <version>' line: the local builds' version comes from it")
        got = by_script(REPO)
        if re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+-([0-9A-Za-z-]+\.)*[0-9]+|[0-9]+\.[0-9]+\.[0-9]+", version):
            self.assertEqual(got, version)
        elif "-" in current.group(1):
            self.assertEqual(got, current.group(1) + ".local", "a local build is the current release, local")
        else:
            # the current release is a stable one: a local build is on the way to a later patch, never below that release
            core = lambda v: tuple(int(x) for x in v.split("-")[0].split("."))
            self.assertRegex(got, r"^[0-9]+\.[0-9]+\.[0-9]+-[0-9A-Za-z.-]*[A-Za-z][0-9A-Za-z-]*$")
            self.assertGreater(core(got), core(current.group(1)), "a local build sorts above the stable release it follows")
        if HAS_CMAKE:
            self.assertEqual(by_cmake(REPO), got)
        if HAS_DOTNET:
            self.assertEqual(by_msbuild(REPO), got)

    def test_the_local_version_sorts_above_the_release_it_follows_and_below_the_next(self):
        # semver precedence (semver.org 11), the order Kiln.Host's SemVer.cs and kiln-manage use
        def key(v):
            core, _, pre = v.partition("-")
            ids = [(0, int(i), "") if i.isdigit() else (1, 0, i) for i in pre.split(".")] if pre else None
            return tuple(int(x) for x in core.split(".")), (1, []) if ids is None else (0, ids)
        local = "0.2.0-dev.32.37.local"
        for lower in ("0.2.0-dev", "0.2.0-dev.32.36", "0.2.0-dev.32.37", "0.2.0-dev.31.99"):
            self.assertGreater(key(local), key(lower), lower)
        for higher in ("0.2.0-dev.32.38", "0.2.0-dev.33", "0.2.0"):
            self.assertLess(key(local), key(higher), higher)


if __name__ == "__main__":
    unittest.main()
