#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The runtime a direct launcher downloads: lib/runtimepack.py (the second reader of the .tar.zst, the zip and the pin),
what release.py's scans make of it, and which launcher build gets the pin and which the runtime in release.sh. No build,
network, signing or launcher: the shared fixture (crates/kiln-runtime-fetch/tests/fixtures/runtime-pack, made by
kiln_runtime_fetch::runtime_pack) and made-up files.
  python3 -I tools/release/test_runtime_pack.py
"""
import hashlib
import importlib.util
import io
import json
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tarfile
import tempfile
import unittest
import zipfile

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
FIXTURE = REPO / "crates/kiln-runtime-fetch/tests/fixtures/runtime-pack"
VERSION = "0.2.0-dev.99.1"
PIN, ZIP, PACK = "kiln-runtime-pin.json", f"kiln-runtime-{VERSION}.zip", f"kiln-runtime-{VERSION}.tar.zst"


def module(name):
    spec = importlib.util.spec_from_file_location(name, HERE / "lib" / f"{name}.py")
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


rp, release = module("runtimepack"), module("release")


def sha(data):
    return hashlib.sha256(data).hexdigest()


def tar_zst(files):
    out = io.BytesIO()
    with tarfile.open(fileobj=out, mode="w", format=tarfile.USTAR_FORMAT) as t:
        for name, data in files:
            i = tarfile.TarInfo(name)
            i.size = len(data)
            t.addfile(i, io.BytesIO(data))
    tar = out.getvalue()
    return subprocess.run(["zstd", "-q", "-c"], input=tar, stdout=subprocess.PIPE, check=True).stdout, len(tar)


class Scratch(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory(prefix="kiln-runtime-pack-")
        self.addCleanup(self.tmp.cleanup)
        self.dir = Path(self.tmp.name)


class Pack(Scratch):
    def setUp(self):
        super().setUp()
        for f in (PIN, ZIP, PACK):
            shutil.copy(FIXTURE / f, self.dir / f)
        self.pin = json.loads((self.dir / PIN).read_text())
        with zipfile.ZipFile(self.dir / ZIP) as z:
            self.files = [(i.filename, z.read(i)) for i in z.infolist()]

    def check(self, **expect):
        return rp.check(self.dir / PIN, self.dir / ZIP, self.dir / PACK, **expect)

    def refused(self, why, **expect):
        with self.assertRaises(rp.Bad) as e:
            self.check(**expect)
        self.assertIn(why, str(e.exception))

    def write_pin(self):
        (self.dir / PIN).write_text(json.dumps(self.pin, indent=2))

    def repack(self, files):
        """Another pack, pinned as it is: only its contents are wrong."""
        data, tar = tar_zst(files)
        (self.dir / PACK).write_bytes(data)
        self.pin["pack"].update(size=len(data), sha256=sha(data), tarSize=tar)
        self.write_pin()

    def test_the_fixture_made_by_the_rust_side_is_right(self):
        pin, files = self.check(release=VERSION, version=VERSION)
        # what trips a reader: build metadata in the version, a time with an odd second in the manifest, a long path
        self.assertIn("+", pin["version"])
        self.assertRegex(pin["about"]["created"], r":[0-5][13579]Z$")
        self.assertEqual(sorted(files), sorted(n for n, _ in self.files))

    def test_a_finished_folder_gives_the_exact_pin_in_the_program(self):
        path = self.dir / "derived.json"
        want = (self.dir / PIN).read_bytes()
        (self.dir / PIN).unlink()
        rp.derive(self.dir / ZIP, self.dir / PACK, VERSION, VERSION, path)
        self.assertEqual(want, path.read_bytes())
        rp.check(path, self.dir / ZIP, self.dir / PACK)
        other = VERSION + "-beta.2"
        rp.derive(self.dir / ZIP, self.dir / PACK, other, VERSION, path)
        got = json.loads(path.read_bytes())
        self.assertEqual(other, got["release"])
        self.assertEqual(rp.urls(other, PACK), got["pack"]["urls"])
        self.assertEqual(rp.urls(other, ZIP), got["zip"]["urls"])

    def test_an_equal_version_with_other_build_metadata_is_another_runtime(self):
        self.pin["version"] = self.pin["about"]["version"] = VERSION + "+20261221.def5678"
        self.write_pin()
        self.refused("the pin's is " + VERSION + "+20261221.def5678")
        self.pin["version"] = VERSION
        self.write_pin()
        self.refused("not a version with its build metadata")

    def test_the_release_names_the_addresses_and_a_test_build_keeps_the_files_names(self):
        self.refused("of release", release="0.2.0-dev.99.2")
        self.refused("of Kiln", version="0.2.0-dev.99.2")
        self.pin["release"] = VERSION + "-beta.2"
        self.write_pin()
        self.refused("not where it is published")
        for part in ("zip", "pack"):
            self.pin[part]["urls"] = rp.urls(VERSION + "-beta.2", self.pin[part]["name"])
        self.write_pin()
        pin, _ = self.check(release=VERSION + "-beta.2", version=VERSION)
        self.assertEqual(pin["pack"]["urls"][1], f"https://github.com/frostdev-ops/kiln/releases/download/v{VERSION}-beta.2/{PACK}")
        self.refused("of release", release=VERSION)
        for other in ("0.2.0-dev.99", VERSION + "-rc.1", VERSION + "-beta."):
            self.pin["release"] = other
            self.write_pin()
            self.refused("is not a release of")

    def test_a_changed_zip_or_pack_is_not_the_pinned_file(self):
        for f in (ZIP, PACK):
            good = (self.dir / f).read_bytes()
            (self.dir / f).write_bytes(good[:-1] + bytes([good[-1] ^ 1]))
            self.refused("is not the pinned file")
            (self.dir / f).write_bytes(good)
        self.check()

    def test_the_packs_files_are_the_manifests_and_the_zips_to_the_byte(self):
        self.repack(self.files)
        self.check()
        name = next(n for n, data in self.files if n != rp.MANIFEST and data)
        for why, files in (
                ("are not those", [f for f in self.files if f[0] != name]),
                ("are not those", self.files + [("kiln/extra.txt", b"x")]),
                ("are not those", [(n, d if n != name else d[:-1] + bytes([d[-1] ^ 1])) for n, d in self.files]),
                ("is twice", self.files + [(name, b"")]),
                ("not a safe path", self.files + [("../outside.txt", b"x")]),
                ("has no kiln-runtime.json", [f for f in self.files if f[0] != rp.MANIFEST]),
                ("not the pinned one", [(n, d if n != rp.MANIFEST else d + b" ") for n, d in self.files])):
            with self.subTest(why=why):
                self.repack(files)
                self.refused(why)

    def test_a_pack_cut_short_is_refused(self):
        data = (self.dir / PACK).read_bytes()[:-2000]
        (self.dir / PACK).write_bytes(data)
        self.pin["pack"].update(size=len(data), sha256=sha(data))
        self.write_pin()
        with self.assertRaises((rp.Bad, tarfile.TarError)):
            self.check()


class Scans(Scratch):
    def test_the_secret_scan_and_the_glibc_check_read_a_tar_zst(self):
        data, _ = tar_zst([("core/kiln/host/a.txt", b"the password is hunter2-hunter2\n"), ("core/kiln/tool", b"\x7fELF" + bytes(508))])
        pack = self.dir / "kiln-runtime-1.0.0.tar.zst"
        pack.write_bytes(data)
        s = release.Scanner([b"hunter2-hunter2"], str(self.dir))
        s.scan_file(str(pack), pack.name)
        self.assertEqual(s.archives, 1)
        self.assertEqual(s.problems, [f"{pack.name}!core/kiln/host/a.txt: a release secret (key password or credential)"])
        g = release.GlibcScan("2.35", str(self.dir))
        g.check_elf = lambda path, where: setattr(g, "elfs", g.elfs + 1)
        g.scan_top(str(pack), pack.name)
        self.assertEqual((g.elfs, g.problems), (1, []))
        pack.write_bytes(data[:-20])
        s = release.Scanner([], str(self.dir))
        s.scan_file(str(pack), pack.name)
        self.assertTrue(any("cannot open the tzst archive" in p for p in s.problems), s.problems)

    def launcher(self, dist, extra=b"", files=()):
        """A launcher package with one native binary: {its scan's problems about the runtime}."""
        p = self.dir / "launcher.zip"
        with zipfile.ZipFile(p, "w") as z:
            z.writestr("bin/kiln-launcher", b"\x7fELF" + bytes(60) + release.RUNTIME_MARKERS[dist] + extra)
            for name, data in files:
                z.writestr(name, data)
        return p

    def problems(self, path, absent, pin=None, runtime=None):
        r = release.updater_scan(str(path), path.name, [], str(self.dir), pin=pin)
        return release.runtime_problems(r, path.name, absent, pin, runtime)

    def test_the_direct_launcher_holds_the_pin_and_no_runtime(self):
        pin = (FIXTURE / PIN).read_bytes()
        bundle = (FIXTURE / ZIP).read_bytes()
        self.assertEqual(self.problems(self.launcher("direct", pin), False, pin), [])
        self.assertIn("does not hold this release's runtime pin", self.problems(self.launcher("direct"), False, pin)[0])
        # another build of the same release
        other = pin.replace(b"20261220.abc1234", b"20261221.def5678")
        self.assertIn("does not hold this release's runtime pin", self.problems(self.launcher("direct", other), False, pin)[0])
        self.assertIn("runtime marker", self.problems(self.launcher("nexus", pin), False, pin)[0])
        # whatever its name, a runtime left over from the other build
        got = self.problems(self.launcher("direct", pin, [("lib/Kiln/runtime/old.bin", bundle)]), False, pin)
        self.assertEqual(len(got), 1)
        self.assertIn("a Kiln runtime in a launcher that downloads it", got[0])

    def test_the_nexus_launcher_carries_the_runtime_and_nothing_that_downloads_it(self):
        bundle = (FIXTURE / ZIP).read_bytes()
        files = [("lib/Kiln/runtime/kiln-runtime.zip", bundle)]
        self.assertEqual(self.problems(self.launcher("nexus", files=files), True, runtime=sha(bundle)), [])
        self.assertIn("does not carry", self.problems(self.launcher("nexus"), True, runtime=sha(bundle))[0])
        self.assertIn("does not carry", self.problems(self.launcher("nexus", files=files), True, runtime=sha(b"another"))[0])
        self.assertTrue(self.problems(self.launcher("direct", files=files), True, runtime=sha(bundle)))
        for left in (b"Kiln's runtime downloads", (FIXTURE / PIN).read_bytes(), release.RUNTIME_MARKERS["direct"],
                     b"https://github.com/frostdev-ops/kiln/releases/download/v"):
            self.assertTrue(self.problems(self.launcher("nexus", left, files), True, runtime=sha(bundle)), left[:40])

    def test_an_installed_exe_alone_has_no_runtime_inside(self):
        exe = self.dir / "kiln-launcher.exe"
        exe.write_bytes(b"MZ" + bytes(60) + release.RUNTIME_MARKERS["nexus"])
        self.assertEqual(self.problems(exe, True, runtime=sha(b"x")), [])


class ReleaseScript(Scratch):
    """release.sh's text: the stages themselves run only in a release."""

    def setUp(self):
        super().setUp()
        self.text = (HERE / "release.sh").read_text()

    def test_each_launcher_build_gets_the_pin_or_the_runtime_never_both(self):
        joined = re.sub(r"\\\n\s*", " ", self.text)
        builds = [line.strip() for line in joined.splitlines() if re.search(r"tools/launcher/build-(linux|windows)\.sh ", line) and not line.strip().startswith("#")]
        kinds = {"nexus": [], "direct": []}
        for b in builds:
            kinds["nexus" if "--nexus" in b else "direct"].append(b)
        # Linux: first build, its retry without rpm, the AppImage again with the notices; Windows
        self.assertEqual((len(kinds["direct"]), len(kinds["nexus"])), (4, 2), builds)
        for b in kinds["direct"]:
            self.assertIn('"${direct[@]}" tools/launcher/build-', b)
            self.assertIn("--runtime none", b)
            self.assertNotIn("$runtime_zip", b)
        for b in kinds["nexus"]:
            self.assertNotIn("${direct[@]}", b)
            self.assertIn('--runtime "$runtime_zip"', b)
        # what both Windows builds share says nothing about the runtime
        self.assertNotIn("--runtime", re.search(r"^ *wargs=\(.*\)$", self.text, re.M)[0])
        self.assertIn("unset KILN_LAUNCHER_RUNTIME_PIN", self.text)

    def test_the_xml_docs_leave_the_stage_and_nothing_else_does(self):
        block = self.text[self.text.index("xml_docs=0\n"):self.text.index('note "XML docs kept out')]
        stage = self.dir / "stage"
        keep = {"core/kiln/host/Kiln.Api.dll": b"MZ", "core/kiln/host/Kiln.Api.pdb": b"BSJB", "core/kiln/data/table.xml": b"<doc>no assembly</doc>",
                "core/kiln/host/settings.xml": b"<settings/>", "core/kiln/host/settings.dll": b"MZ"}
        gone = {"core/kiln/host/Kiln.Api.xml": b'<?xml version="1.0"?>\n<doc>\n  <members/>\n</doc>\n', "samples/kiln/mods/a b/A.xml": b"<doc></doc>"}
        for name, data in {**keep, **gone, "samples/kiln/mods/a b/A.dll": b"MZ"}.items():
            (stage / name).parent.mkdir(parents=True, exist_ok=True)
            (stage / name).write_bytes(data)
        r = subprocess.run(["bash", "-c", f'set -euo pipefail; stage=$1\n{block}\necho "$xml_docs"', "-", str(stage)], capture_output=True, text=True)
        self.assertEqual((r.returncode, r.stdout.strip()), (0, "2"), r.stderr)
        left = {p.relative_to(stage).as_posix() for p in stage.rglob("*") if p.is_file()}
        self.assertEqual(left, {*keep, "samples/kiln/mods/a b/A.dll"})

    def test_the_pack_and_the_pin_are_stage_outputs_and_the_pack_is_in_the_folder(self):
        self.assertIn('"$linux_bin/runtime-pack" "$win_bin/kilnctl.exe"', self.text)  # cli's stamp
        self.assertLess(self.text.index('"$linux_bin/runtime-pack" make "$runtime_zip" --release "$name" --out "$work/dist"'),
                        self.text.index('stage_done runtime -- "$work/dist"'))
        self.assertIn('cp "$runtime_pack" "$out/runtime/kiln-runtime-$version.tar.zst"', self.text)


if __name__ == "__main__":
    unittest.main()
