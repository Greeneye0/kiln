#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Tests for the server pack builder (tools/release/lib/serverpack.py): only the server components, the manifest's
paths and bytes, deterministic output, safe names, and refusals (tampered file, unlisted entry, unsafe path).

  python3 -I tools/release/test_serverpack.py
The real-runtime test uses a published runtime zip: KILN_SERVERPACK_RUNTIME (default the 0.2.0-dev.17 copy under
/mnt/Dongus/kiln-wave/coord/rel17/); it is skipped when the file is not there. Its scratch files (the dev.17 pack is
~50 MB, built three times) go to KILN_SERVERPACK_TMP, else TMPDIR.
"""
import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
import re
import shutil
import stat
import struct
import subprocess
import sys
import tarfile
import tempfile
import time
import unittest
from unittest.mock import patch
import zipfile

HERE = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location("serverpack", HERE / "lib" / "serverpack.py")
sp = importlib.util.module_from_spec(spec)
spec.loader.exec_module(sp)

TEMPLATE = (HERE / "templates" / "KILN-SERVER-README.txt").read_text(encoding="utf-8")
RUNTIME = Path(os.environ.get("KILN_SERVERPACK_RUNTIME",
                              "/mnt/Dongus/kiln-wave/coord/rel17/kiln-runtime-0.2.0-dev.17.zip"))
SCRATCH = os.environ.get("KILN_SERVERPACK_TMP")
EPOCH = 1794072134  # 2026-11-07T17:22:14Z


def runtime_fixture(path, files, components=None, extra_entries=(), tamper=None):
    """A small runtime zip: files {path: (component, bytes)}."""
    components = components or {
        "core": {"sides": ["server", "client"], "default": True, "requires": []},
        "sigdb-server": {"sides": ["server"], "default": True, "requires": ["core"]},
        "sigdb-client": {"sides": ["client"], "default": True, "requires": ["core"]},
        "admin": {"sides": ["server"], "default": True, "requires": ["core"]},
        "emf": {"sides": ["server", "client"], "default": True, "requires": ["core"]},
        "samples": {"sides": ["server"], "default": False, "requires": ["core"]},
    }
    m = {"format": 1, "version": "9.9.9-test+20260101.abcdef0", "components": components,
         "builds": {"server": [{"sha256": "ab" * 32, "steamBuild": "123", "verified": True}]},
         "files": [{"path": p, "size": len(d), "sha256": hashlib.sha256(d).hexdigest(), "component": c, "config": False}
                   for p, (c, d) in sorted(files.items())]}
    with zipfile.ZipFile(path, "w", zipfile.ZIP_DEFLATED) as z:
        z.writestr("kiln-runtime.json", json.dumps(m))
        for p, (c, d) in sorted(files.items()):
            z.writestr(p, tamper.get(p, d) if tamper else d)
        for name, data in extra_entries:
            z.writestr(name, data)
    return path


FILES = {
    "dinput8.dll": ("core", b"MZ proxy"),
    "kiln/kiln-core.dll": ("core", b"MZ core"),
    "kiln/kiln.json": ("core", b'{"policy": "verified-only"}\n'),
    "kiln/sigdb/server.json": ("sigdb-server", b"{}"),
    "kiln/sigdb/client.json": ("sigdb-client", b"{}"),
    "kiln/mods/kiln-admin/kiln.mod.json": ("admin", b"{}"),
    "kiln/plugins/kiln-emf.dll": ("emf", b"MZ emf"),
    "kiln/mods/hello/Hello.dll": ("samples", b"MZ hello"),
}


class Base(unittest.TestCase):
    scratch = None

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory(prefix="kiln-serverpack-test-", dir=self.scratch)
        self.addCleanup(self.tmp.cleanup)
        self.dir = Path(self.tmp.name)

    def build(self, runtime, name="pack.zip", epoch=EPOCH):
        out = self.dir / name
        r = sp.build(str(runtime), str(out), TEMPLATE, "9.9.9-test", epoch)
        return out, r


class FixtureTests(Base):
    def test_all_compatibility_components_match_installer_defaults(self):
        rt = runtime_fixture(self.dir / "rt.zip", FILES)
        with zipfile.ZipFile(rt) as z:
            comps = json.loads(z.read(sp.MANIFEST))["components"]
        extra = {}
        for comp, path in (("eml", "kiln/plugins/kiln-eml.dll"),
                           ("shroudforge", "kiln/plugins/shroudforge/shroudforge-runtime.dll"),
                           ("enshwick", "kiln/plugins/enshwick/enshwick.dll"),
                           ("greeneye", "kiln/plugins/kiln-greeneye.dll")):
            comps[comp] = {"sides": ["server", "client"], "default": True, "requires": ["core"]}
            extra[path] = (comp, b"MZ compatibility runtime")
        runtime_fixture(rt, {**FILES, **extra}, components=comps)
        out, result = self.build(rt)
        again, _ = self.build(rt, name="again.zip")
        self.assertEqual(result["components"], ["admin", "core", "emf", "eml", "enshwick", "greeneye", "shroudforge", "sigdb-server"])
        self.assertEqual(out.read_bytes(), again.read_bytes())
        with zipfile.ZipFile(out) as z:
            for path in extra:
                self.assertEqual(z.read(path), extra[path][1])
        self.assertEqual(sp.check(str(out), str(rt), TEMPLATE, "9.9.9-test", EPOCH), [])

    def rewrite(self, rt, manifest=None, info=None):
        with zipfile.ZipFile(rt) as z:
            entries = [(i, z.read(i)) for i in z.infolist()]
        with zipfile.ZipFile(rt, "w") as z:
            for i, data in entries:
                if manifest and i.filename == sp.MANIFEST:
                    m = json.loads(data)
                    manifest(m)
                    data = json.dumps(m).encode()
                if info:
                    info(i)
                z.writestr(i, data)

    def test_omitted_defaults_match_kiln_manage(self):
        rt = runtime_fixture(self.dir / "rt.zip", FILES)
        self.rewrite(rt, manifest=lambda m: m["components"]["core"].pop("default"))
        # A component with no dependents must also be installed when default is absent.
        self.rewrite(rt, manifest=lambda m: m["components"]["admin"].pop("default"))
        _, result = self.build(rt)
        self.assertEqual(result["components"], ["admin", "core", "emf", "sigdb-server"])
        # optionalSides (32.37): admin stays a server default with the client optional; a part only optional on the
        # server is not in the pack
        self.rewrite(rt, manifest=lambda m: m["components"]["admin"].update(sides=["server"], optionalSides=["client"]))
        self.assertEqual(self.build(rt)[1]["components"], ["admin", "core", "emf", "sigdb-server"])
        self.rewrite(rt, manifest=lambda m: m["components"]["emf"].update(sides=["client"], optionalSides=["server"]))
        self.assertEqual(self.build(rt)[1]["components"], ["admin", "core", "sigdb-server"])
        self.rewrite(rt, manifest=lambda m: (m["components"]["emf"].pop("optionalSides"), m["components"]["emf"].update(sides=["server", "client"])))
        self.rewrite(rt, manifest=lambda m: m["builds"]["server"][0].pop("verified"))
        out, _ = self.build(rt)
        with zipfile.ZipFile(out) as z:
            self.assertIn("Steam build 123", z.read(sp.README).decode())

    def test_windows_collisions_and_file_directory_conflicts_are_refused(self):
        for name in ("DINPUT8.DLL", "d\u0131nput8.dll", "kiln/KILN-CORE.dll", "kiln/sigdb", "KILN-SERVER-README.txt/child"):
            with self.subTest(name=name):
                files = {**FILES, name: ("core", b"x")}
                with self.assertRaises(sp.PackError):
                    self.build(runtime_fixture(self.dir / "rt.zip", files))

    def test_windows_device_aliases_are_refused(self):
        for name in ("kiln/COM\u00b9.txt", "kiln/lpt\u00b2", "kiln/COM\u00b3", "kiln/CON .txt", "kiln/x ",
                     "kiln/" + "x" * 256, "kiln/" + "\U0001f525" * 128, "kiln/\ud800", "x/" * 32 + "file"):
            with self.subTest(name=name):
                self.assertIsNotNone(sp.unsafe_name(name))

    def test_special_and_truncated_entries_are_refused(self):
        for mode in (stat.S_IFLNK, stat.S_IFIFO, stat.S_IFSOCK, stat.S_IFCHR, stat.S_IFBLK, stat.S_IFDIR):
            with self.subTest(mode=mode):
                rt = runtime_fixture(self.dir / "rt.zip", FILES)
                self.rewrite(rt, info=lambda i: setattr(i, "external_attr", (mode | 0o644) << 16))
                with self.assertRaises(sp.PackError):
                    self.build(rt)
        rt = runtime_fixture(self.dir / "rt.zip", FILES)
        with zipfile.ZipFile(rt) as z:
            z.getinfo("dinput8.dll").orig_filename += "\0hidden"
            with self.assertRaises(sp.PackError):
                sp.read_runtime(z)

    def test_archive_limits(self):
        rt = runtime_fixture(self.dir / "rt.zip", FILES)
        for limit, value in (("MAX_ARCHIVE_BYTES", 100), ("MAX_ENTRIES", 3), ("MAX_CENTRAL_BYTES", 100),
                             ("MAX_MANIFEST_BYTES", 100), ("MAX_FILE_BYTES", 4), ("MAX_TOTAL_BYTES", 20)):
            with self.subTest(limit=limit), patch.object(sp, limit, value, create=True):
                with self.assertRaises(sp.PackError):
                    self.build(rt)

    def test_stream_limit_is_enforced_even_when_metadata_lies(self):
        info = zipfile.ZipInfo("dinput8.dll")
        info.file_size = 1
        class Stream:
            def open(self, _):
                return io.BytesIO(b"x" * 10000)
        out = io.BytesIO()
        with self.assertRaises(sp.PackError):
            sp.copy_bounded(Stream(), info, 100, out)
        self.assertLessEqual(len(out.getvalue()), 100)

    def test_zip64_and_large_central_directory_rejected_before_zipfile(self):
        rt = runtime_fixture(self.dir / "rt.zip", FILES)
        original = rt.read_bytes()
        for offset, fmt, value in ((10, "H", 65535), (12, "I", 0x7fffffff)):
            data = bytearray(original)
            end = data.rfind(b"PK\x05\x06")
            struct.pack_into("<" + fmt, data, end + offset, value)
            rt.write_bytes(data)
            with self.subTest(offset=offset), patch.object(sp.zipfile, "ZipFile", side_effect=AssertionError("parsed too soon")):
                with self.assertRaises(sp.PackError):
                    self.build(rt)

    def test_predictable_temporary_symlink_cannot_overwrite_another_file(self):
        rt = runtime_fixture(self.dir / "rt.zip", FILES)
        victim = self.dir / "keep.txt"
        victim.write_bytes(b"keep me")
        (self.dir / "pack.zip.tmp").symlink_to(victim)
        self.build(rt)
        self.assertEqual(victim.read_bytes(), b"keep me")

    def test_archive_permissions_do_not_depend_on_umask(self):
        rt = runtime_fixture(self.dir / "rt.zip", FILES)
        previous = os.umask(0o077)
        try:
            out, _ = self.build(rt)
        finally:
            os.umask(previous)
        self.assertEqual(stat.S_IMODE(out.stat().st_mode), 0o644)

    def test_only_the_server_default_components(self):
        out, r = self.build(runtime_fixture(self.dir / "rt.zip", FILES))
        # emf is on by default since 0.2.0-dev.18 (Kiln runs every engine's mods); samples and sigdb-client stay out
        self.assertEqual(r["components"], ["admin", "core", "emf", "sigdb-server"])
        with zipfile.ZipFile(out) as z:
            names = z.namelist()
            self.assertEqual(sorted(names), sorted(
                ["dinput8.dll", "kiln/kiln-core.dll", "kiln/kiln.json", "kiln/sigdb/server.json",
                 "kiln/mods/kiln-admin/kiln.mod.json", "kiln/plugins/kiln-emf.dll", sp.README]))
            for n in names:
                if n != sp.README:
                    self.assertEqual(z.read(n), FILES[n][1])
            readme = z.read(sp.README).decode()
        self.assertNotIn("@", readme.replace("@.service", "").replace("@.timer", ""))
        self.assertIn("Kiln server pack 9.9.9-test\n" + "=" * len("Kiln server pack 9.9.9-test") + "\n", readme)
        self.assertIn("Steam build 123", readme)
        self.assertIn("(6 files)", readme)
        self.assertEqual(sp.check(str(out), str(self.dir / "rt.zip"), TEMPLATE, "9.9.9-test", EPOCH), [])

    def test_requires_follow_and_a_new_default_server_component_joins(self):
        comps = {
            "core": {"sides": ["server", "client"], "default": True, "requires": []},
            "base": {"sides": ["server"], "default": False, "requires": []},
            "extra": {"sides": ["server", "client"], "default": True, "requires": ["core", "base"]},
            "clientonly": {"sides": ["client"], "default": True, "requires": ["core"]},
        }
        self.assertEqual(sp.server_components({"components": comps}), ["base", "core", "extra"])
        comps["extra"]["requires"] = ["clientonly"]
        with self.assertRaises(sp.PackError):
            sp.server_components({"components": comps})

    def test_deterministic(self):
        rt = runtime_fixture(self.dir / "rt.zip", FILES)
        a, _ = self.build(rt, "a.zip")
        b, _ = self.build(rt, "b.zip")
        self.assertEqual(a.read_bytes(), b.read_bytes())
        c, _ = self.build(rt, "c.zip", epoch=EPOCH + 86400)
        self.assertNotEqual(a.read_bytes(), c.read_bytes())
        with zipfile.ZipFile(a) as z:
            infos = z.infolist()
        self.assertEqual({i.date_time for i in infos}, {(2026, 11, 7, 17, 22, 14)})
        self.assertEqual([i.filename for i in infos], sorted((i.filename for i in infos), key=str.encode))
        self.assertTrue(all((i.external_attr >> 16) == 0o100644 and i.create_system == 3 and not i.extra for i in infos))

    def test_tampered_file_is_refused(self):
        rt = runtime_fixture(self.dir / "rt.zip", FILES, tamper={"kiln/kiln-core.dll": b"MZ evil!"})
        with self.assertRaisesRegex(sp.PackError, "kiln-core.dll"):
            self.build(rt)
        self.assertFalse((self.dir / "pack.zip").exists())
        self.assertFalse((self.dir / "pack.zip.tmp").exists())

    def test_unlisted_entry_is_refused(self):
        rt = runtime_fixture(self.dir / "rt.zip", FILES, extra_entries=[("kiln/stowaway.dll", b"MZ")])
        with self.assertRaisesRegex(sp.PackError, "does not match"):
            self.build(rt)

    def test_unsafe_paths_are_refused(self):
        for bad in ["../evil.dll", "/abs.dll", "C:/x.dll", "kiln\\x.dll", "kiln//x.dll", "kiln/./x", "kiln/x.",
                    "kiln/con.txt", "kiln/a:b", "kiln/\x01", "kiln/"]:
            self.assertIsNotNone(sp.unsafe_name(bad), bad)
            files = dict(FILES)
            files[bad] = ("core", b"x")
            with self.assertRaises(sp.PackError, msg=bad):
                self.build(runtime_fixture(self.dir / "rt.zip", files))
        for good in ["dinput8.dll", "kiln/dotnet/shared/Microsoft.NETCore.App/10.0.14/System.Private.CoreLib.dll",
                     "kiln/host/Kiln.Host.deps.json"]:
            self.assertIsNone(sp.unsafe_name(good), good)

    def test_check_finds_a_foreign_file(self):
        rt = runtime_fixture(self.dir / "rt.zip", FILES)
        out, _ = self.build(rt)
        bad = self.dir / "bad.zip"
        with zipfile.ZipFile(out) as src, zipfile.ZipFile(bad, "w") as dst:
            for i in src.infolist():
                dst.writestr(i, src.read(i))
            dst.writestr(zipfile.ZipInfo("kiln/mods/hello/Hello.dll", date_time=(2026, 11, 7, 17, 22, 14)), b"MZ hello")
        problems = sp.check(str(bad), str(rt), TEMPLATE, "9.9.9-test", EPOCH)
        self.assertTrue(any("Hello.dll: not a server file (component samples)" in p for p in problems), problems)
        self.assertTrue(any("other bytes" in p for p in problems), problems)


# the four .exe files of a real runtime zip: core's private .NET host and crash-dump helper, eml's Windows archive
# inspector, and shroudforge's pre-start pass helper (all launcher/kilnctl tools, not the server's)
EXES = {
    "kiln/dotnet/dotnet.exe": ("core", b"MZ dotnet host"),
    "kiln/dotnet/shared/Microsoft.NETCore.App/10.0.14/createdump.exe": ("core", b"MZ createdump"),
    "kiln/tools/eml-inspect/windows-x86_64/kiln-eml-inspect.exe": ("eml", b"MZ inspector"),
    "kiln/plugins/shroudforge/kiln-prepass.exe": ("shroudforge", b"MZ prepass"),
}
NOT_EXES = {
    "kiln/dotnet/host/fxr/10.0.14/hostfxr.dll": ("core", b"MZ hostfxr"),
    "kiln/dotnet/shared/Microsoft.NETCore.App/10.0.14/coreclr.dll": ("core", b"MZ coreclr"),
    "kiln/tools/eml-inspect/linux-x86_64/kiln-eml-inspect": ("eml", b"\x7fELF inspector"),
    "kiln/tools/eml-inspect/windows-x86_64/version.json": ("eml", b"{}"),
    "kiln/tools/eml-inspect/windows-x86_64/kiln-eml-inspect.exe.sig": ("eml", b"sig"),
    "kiln/tools/exe/readme.txt": ("core", b"a folder named exe"),
}


class NoExeTests(Base):
    """Rented hosts (GTXGaming, G-Portal, ...) refuse .exe uploads: the server pack holds none."""

    def runtime(self, extra=None, name="rt.zip"):
        comps = {
            "core": {"sides": ["server", "client"], "default": True, "requires": []},
            "sigdb-server": {"sides": ["server"], "default": True, "requires": ["core"]},
            "eml": {"sides": ["server", "client"], "default": True, "requires": ["core"]},
            "shroudforge": {"sides": ["server", "client"], "default": True, "requires": ["core"]},
            "client-tool": {"sides": ["client"], "default": True, "requires": ["core"]},
        }
        files = {"dinput8.dll": ("core", b"MZ proxy"), "kiln/kiln-core.dll": ("core", b"MZ core"),
                 "kiln/sigdb/server.json": ("sigdb-server", b"{}"), "kiln/plugins/kiln-eml.dll": ("eml", b"MZ eml"),
                 "kiln/client-only.exe": ("client-tool", b"MZ client tool"), **NOT_EXES, **EXES, **(extra or {})}
        return runtime_fixture(self.dir / name, files, components=comps), files

    def test_cooktools_preserves_linked_destination(self):
        target = self.dir / "existing"
        target.mkdir()
        keep = target / "unrelated"
        keep.write_bytes(b"saved")
        dest = self.dir / "cooktools"
        try:
            dest.symlink_to(target, target_is_directory=True)
        except OSError as exc:
            self.skipTest(str(exc))
        done = subprocess.run([sys.executable, "-I", str(HERE.parent / "package" / "stage-cooktools.py"),
                               str(HERE.parent.parent), str(dest), "--version", "1.0.0"],
                              capture_output=True, text=True)
        self.assertTrue(keep.exists(), "staging removed unrelated files")
        self.assertEqual(keep.read_bytes(), b"saved")
        self.assertNotEqual(done.returncode, 0)
        self.assertIn("link", done.stderr)

    def test_no_exe_file_is_in_the_pack(self):
        rt, files = self.runtime()
        out, r = self.build(rt)
        with zipfile.ZipFile(out) as z:
            names = z.namelist()
            for n in names:
                self.assertFalse(n.lower().endswith(".exe"), n)
            # everything else of the server components is there, byte for byte
            for n in ("dinput8.dll", "kiln/kiln-core.dll", "kiln/sigdb/server.json", "kiln/plugins/kiln-eml.dll", *NOT_EXES):
                self.assertEqual(z.read(n), files[n][1], n)
            self.assertEqual(sorted(names), sorted(
                [n for n, (c, _) in files.items() if c != "client-tool" and n not in EXES] + [sp.README]))
            readme = z.read(sp.README).decode()
        self.assertEqual(r["dropped"], sorted(EXES))
        # the README counts the files in the pack, not the runtime's
        self.assertIn(f"({len(names) - 1} files)", readme)
        self.assertEqual(sp.check(str(out), str(rt), TEMPLATE, "9.9.9-test", EPOCH), [])

    def test_exe_names_in_any_case_are_exes(self):
        for name in ("kiln/tools/Setup.EXE", "kiln/x.Exe", "a.exe"):
            self.assertTrue(sp.is_exe(name), name)
        for name in ("kiln/x.exe.sig", "kiln/exe/readme.txt", "kiln/x.dll", "kiln/tools/eml-inspect/linux-x86_64/kiln-eml-inspect"):
            self.assertFalse(sp.is_exe(name), name)
        # the three the pack leaves out, also as a case-insensitive file system names them, and createdump of any runtime
        for name in (*EXES, "KILN/DOTNET/DOTNET.EXE", "kiln/dotnet/shared/Microsoft.NETCore.App/10.0.15/createdump.exe"):
            self.assertTrue(sp.left_out_exe(name), name)

    def test_an_exe_the_pack_has_no_rule_for_stops_the_build(self):
        # a server component with an .exe nobody checked: the pack must not drop it silently (a server may start it), and
        # cannot hold it (rented hosts refuse it), so someone decides first
        # (a client part's .exe, kiln/client-only.exe in every runtime here, is not the pack's business: the builds above pass)
        for extra in ({"kiln/tools/Setup.EXE": ("core", b"MZ")}, {"kiln/x.Exe": ("eml", b"MZ")},
                      {"kiln/dotnet/other.exe": ("core", b"MZ")},
                      {"kiln/tools/eml-inspect/linux-x86_64/kiln-eml-inspect.exe": ("eml", b"MZ")}):
            with self.subTest(extra=extra):
                rt, _ = self.runtime(extra, name="rt-extra.zip")
                with self.assertRaisesRegex(sp.PackError, re.escape(next(iter(extra))) + ".*no rule"):
                    self.build(rt, "extra.zip")
                self.assertFalse((self.dir / "extra.zip").exists())

    def test_a_pack_with_an_exe_fails_the_check(self):
        rt, _ = self.runtime()
        # the pack as it would be without the rule: an older builder, or a hand-made zip
        with patch.object(sp, "is_exe", lambda path: False):
            bad, r = self.build(rt, "bad.zip")
        self.assertEqual(r["dropped"], [])
        with zipfile.ZipFile(bad) as z:
            self.assertEqual(sorted(n for n in z.namelist() if n.endswith(".exe")), sorted(EXES))
        problems = sp.check(str(bad), str(rt), TEMPLATE, "9.9.9-test", EPOCH)
        for path in EXES:
            self.assertTrue(any(p.startswith(f"{path}: an .exe file") for p in problems), (path, problems))
        # and the command line the release checks run says so and exits 1
        readme = self.dir / "template.txt"
        readme.write_text(TEMPLATE, encoding="utf-8")
        result = subprocess.run([sys.executable, "-I", str(HERE / "lib" / "serverpack.py"), "check", str(bad), "--runtime",
                                 str(rt), "--readme", str(readme), "--version", "9.9.9-test", "--epoch", str(EPOCH)],
                                capture_output=True, text=True)
        self.assertEqual(result.returncode, 1, result.stdout)
        self.assertIn("an .exe file", result.stderr)

    def test_a_pack_without_one_passes_the_check_on_the_command_line(self):
        rt, _ = self.runtime()
        out, _ = self.build(rt)
        readme = self.dir / "template.txt"
        readme.write_text(TEMPLATE, encoding="utf-8")
        result = subprocess.run([sys.executable, "-I", str(HERE / "lib" / "serverpack.py"), "check", str(out), "--runtime",
                                 str(rt), "--readme", str(readme), "--version", "9.9.9-test", "--epoch", str(EPOCH)],
                                capture_output=True, text=True)
        self.assertEqual(result.returncode, 0, result.stderr)

    def cook_repo(self):
        repo = self.dir / "repo"
        for name in ("animcook", "impact", "kfc", "modelcook", "soundcook"):
            shutil.copytree(HERE.parent / name, repo / "tools" / name, ignore=shutil.ignore_patterns("tests", "native", "lab", "samples"))
        package = repo / "tools/package"
        package.mkdir()
        archive = repo / ".cache/python-win-x64/python.zip"
        archive.parent.mkdir(parents=True)
        with zipfile.ZipFile(archive, "w") as z:
            z.writestr("python.exe", "fixture")
            z.writestr("LICENSE.txt", "licence")
        (package / "fetch-python.sh").write_text("SHA256=" + hashlib.sha256(archive.read_bytes()).hexdigest())
        return repo, archive

    def test_cooktools_missing_or_wrong_archive(self):
        repo, archive = self.cook_repo()
        dest = self.dir / "stage"
        cmd = [sys.executable, "-I", str(HERE.parent / "package/stage-cooktools.py"), str(repo), str(dest)]
        archive.unlink()
        for release in ("0", "1"):
            done = subprocess.run(cmd, capture_output=True, text=True, env=dict(os.environ, KILN_RELEASE_BUILD=release))
            self.assertIn("missing", done.stderr)
            self.assertEqual(done.returncode == 0, release == "0")
        self.assertFalse((dest / "python.zip").exists())
        archive.write_bytes(b"wrong")
        done = subprocess.run(cmd, capture_output=True, text=True)
        self.assertNotEqual(done.returncode, 0)
        self.assertIn("not the pinned", done.stderr)
        self.assertFalse((dest / "python.zip").exists())

    def test_staged_cooktools_component_joins_server_pack_with_no_exes(self):
        repo, archive = self.cook_repo()
        staged = self.dir / "cooktools-stage"
        r = subprocess.run([sys.executable, "-I", str(HERE.parent / "package/stage-cooktools.py"),
                            str(repo), str(staged), "--version", "9.9.9-test"], capture_output=True, text=True)
        self.assertEqual(r.returncode, 0, r.stderr)
        extra = {}
        for p in sorted(staged.rglob("*")):
            if p.is_file():
                rel = "kiln/cooktools/" + p.relative_to(staged).as_posix()
                self.assertFalse(sp.is_exe(rel), rel)
                extra[rel] = ("cooktools", p.read_bytes())
        self.assertEqual(extra["kiln/cooktools/python.zip"], ("cooktools", archive.read_bytes()))
        self.assertIn("kiln/cooktools/VERSION", extra)
        self.assertIn("kiln/cooktools/tools/modelcook/modelcook.py", extra)
        self.assertIn("kiln/cooktools/tools/animcook/animcook.py", extra)
        self.assertIn("kiln/cooktools/tools/impact/impact.py", extra)
        self.assertIn("kiln/cooktools/tools/soundcook/soundcook.py", extra)
        self.assertIn("kiln/cooktools/tools/kfc/kfc/archive.py", extra)
        rt, _ = self.runtime()
        with zipfile.ZipFile(rt) as z:
            comps = json.loads(z.read(sp.MANIFEST))["components"]
        comps["cooktools"] = {"sides": ["server"], "default": True, "requires": ["core"]}
        with zipfile.ZipFile(rt) as z:
            base = {f["path"]: (f["component"], z.read(f["path"])) for f in json.loads(z.read(sp.MANIFEST))["files"]}
        rt2 = runtime_fixture(self.dir / "rt-cook.zip", {**base, **extra}, components=comps)
        out, res = self.build(rt2, "pack-cook.zip")
        self.assertIn("cooktools", res["components"])
        with zipfile.ZipFile(out) as z:
            names = set(z.namelist())
            for rel in extra:
                self.assertIn(rel, names)
            self.assertEqual(z.read("kiln/cooktools/python.zip"), archive.read_bytes())
        self.assertEqual(sp.check(str(out), str(rt2), TEMPLATE, "9.9.9-test", EPOCH), [])

    def test_the_readme_and_the_guide_say_so(self):
        for text in (TEMPLATE, (HERE.parent.parent / "docs/kiln/dedicated-servers.md").read_text()):
            self.assertIn("no .exe files", text)
        guide = (HERE.parent.parent / "docs/kiln/dedicated-servers.md").read_text()
        for left_out in ("dotnet.exe", "createdump.exe", "kiln-eml-inspect.exe", "kiln-prepass.exe"):
            self.assertIn(left_out, guide)


class ReleaseWiringTests(Base):
    def staging_functions(self):
        script = (HERE / "github-draft.sh").read_text()
        return script.split("stage=$dir.github\n", 1)[1].split("# the direct build only", 1)[0]

    def test_duplicate_github_asset_cannot_overwrite_a_hardlinked_source(self):
        a, b = self.dir / "a", self.dir / "b"
        a.write_bytes(b"first")
        b.write_bytes(b"second")
        self.addCleanup(shutil.rmtree, str(self.dir) + ".github", True)
        result = subprocess.run(["bash", "-eu", "-c", 'dir=$1; stage=$dir.github\n' + self.staging_functions() +
                                 '\nput "$dir/a" duplicate.zip\nput "$dir/b" duplicate.zip', "test", str(self.dir)],
                                capture_output=True)
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(a.read_bytes(), b"first")
        self.assertEqual(Path(str(self.dir) + ".github/duplicate.zip").read_bytes(), b"first")

    def test_systemd_tarball_is_deterministic_and_cannot_replace_an_asset(self):
        script = (HERE / "github-draft.sh").read_text()
        block = "units=()" + script.split("units=()", 1)[1].split('put "$dir/runtime/kilnctl"', 1)[0]
        runtime = self.dir / "runtime"
        runtime.mkdir()
        for unit in ("kiln@.service", "kiln-backup@.service", "kiln-backup@.timer", "kiln-control@.service"):
            (runtime / unit).write_bytes((HERE.parent.parent / "runner/systemd" / unit).read_bytes())
        stage = Path(str(self.dir) + ".github")
        self.addCleanup(shutil.rmtree, stage, True)
        setup = ('dir=$1; stage=$dir.github; version=1.2.3; repo_dir=$dir; target=test\n' + self.staging_functions() +
                 '\ngit() { printf "%s\\n" 1794072134; }\n')
        archives = []
        for tz, mask in (("UTC", "022"), ("America/New_York", "077")):
            result = subprocess.run(["bash", "-euo", "pipefail", "-c", setup + f"\numask {mask}\n" + block,
                                     "test", str(self.dir)], capture_output=True,
                                    env={**os.environ, "TZ": tz, **({"POSIXLY_CORRECT": "1"} if mask == "077" else {})})
            self.assertEqual(result.returncode, 0, result.stderr.decode())
            pack = stage / "kiln-systemd-units-1.2.3.tar.gz"
            archives.append(pack.read_bytes())
            with tarfile.open(pack) as tar:
                self.assertEqual(sorted(tar.getnames()), sorted(p.name for p in runtime.iterdir()))
                for entry in tar:
                    self.assertTrue(entry.isfile())
                    self.assertEqual((entry.mode, entry.uid, entry.gid, entry.mtime), (0o644, 0, 0, EPOCH))
                    self.assertEqual(tar.extractfile(entry).read(), (runtime / entry.name).read_bytes())
        self.assertEqual(*archives)
        result = subprocess.run(["bash", "-euo", "pipefail", "-c", setup +
                                 '\nprintf keep >"$stage/kiln-systemd-units-$version.tar.gz"\n' + block,
                                 "test", str(self.dir)], capture_output=True)
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual((stage / "kiln-systemd-units-1.2.3.tar.gz").read_bytes(), b"keep")


class DocumentationTests(unittest.TestCase):
    def test_relative_doc_links_exist(self):
        root = HERE.parent.parent
        for relative in ("docs/kiln/dedicated-servers.md", "docs/kiln/kilnctl.md", "docs/kiln/launcher/README.md",
                         "docs/kiln/launcher/releasing.md"):
            doc = root / relative
            for target in re.findall(r"\]\(([^\s)]+)\)", doc.read_text()):
                path = target.split("#", 1)[0]
                if path and ":" not in path:
                    self.assertTrue((doc.parent / path).exists(), (relative, target))

    def test_server_instructions_match_boot_and_console_contracts(self):
        root = HERE.parent.parent
        guide = (root / "docs/kiln/dedicated-servers.md").read_text()
        boot = (root / "native/core/src/boot.cpp").read_text()
        console = (root / "managed/services/Kiln.Chat/Console.cs").read_text()
        self.assertIn('"build %s: %s%s"', boot)
        self.assertIn('"safe idle: no symbol definitions (%s)"', boot)
        max_lines = re.search(r"MaxLines = (\d+)", console)[1]
        wait = re.search(r"WaitForRunning = TimeSpan.FromSeconds\((\d+)\)", console)[1]
        for text in (guide, TEMPLATE):
            self.assertIn("build <sha256>: verified", text)
            self.assertIn("safe idle: no symbol definitions", text)
            self.assertIn(f"{max_lines} non-empty, non-comment lines", text)
            self.assertIn(f"{wait} seconds", text)
            self.assertIn('"running": true', text)
            self.assertIn("kiln/control/console/", text)
        schema = json.loads((root / "schema/kiln.mod.schema.json").read_text())
        self.assertEqual(schema["properties"]["clients"]["enum"], ["none", "kiln", "mod"])
        # the extended.mod.json a server's EML mods need under ShroudForge: the one kiln-eml's warning names
        discover = (root / "gpl/kiln-eml/kiln-eml/src/discover.rs").read_text()
        switch = re.search(r'pub const SERVER_SWITCH_FILE: &str = r#"(.*?)"#;', discover)[1]
        self.assertTrue(json.loads(switch)["enabled"])
        for text in (guide, TEMPLATE):
            self.assertIn(switch, text)
        for value in schema["properties"]["clients"]["enum"]:
            self.assertIn(f"| `{value}` |", guide)


@unittest.skipUnless(RUNTIME.is_file(), f"no runtime zip at {RUNTIME} (KILN_SERVERPACK_RUNTIME)")
class Dev17Tests(Base):
    """The published 0.2.0-dev.17 runtime: core, sigdb-server and admin; never sigdb-client, emf or samples."""
    scratch = SCRATCH

    @classmethod
    def setUpClass(cls):
        with zipfile.ZipFile(RUNTIME) as z:
            cls.manifest = json.loads(z.read("kiln-runtime.json"))

    def test_dev17_pack(self):
        out, r = self.build(RUNTIME, "kiln-server-0.2.0-dev.17.zip")
        self.assertEqual(r["components"], ["admin", "core", "sigdb-server"])
        server = {f["path"]: f for f in self.manifest["files"]
                  if f["component"] in ("core", "sigdb-server", "admin") and not sp.is_exe(f["path"])}
        with zipfile.ZipFile(out) as z:
            names = z.namelist()
            self.assertEqual(set(names), set(server) | {sp.README})
            self.assertEqual(len(names), len(set(names)))
            for n in names:
                self.assertIsNone(sp.unsafe_name(n), n)
                if n != sp.README:
                    d = z.read(n)
                    self.assertEqual((len(d), hashlib.sha256(d).hexdigest()), (server[n]["size"], server[n]["sha256"]), n)
        for f in self.manifest["files"]:
            if f["component"] in ("sigdb-client", "emf", "samples"):
                self.assertNotIn(f["path"], names)
        for p in ("dinput8.dll", "kiln/kiln-core.dll", "kiln/kiln.json", "kiln/sigdb/server.json",
                  "kiln/mods/kiln-admin/Kiln.Admin.dll", "kiln/host/Kiln.Host.dll"):
            self.assertIn(p, names)
        for p in ("kiln/sigdb/client.json", "kiln/plugins/kiln-emf.dll", "kiln/plugins/kiln-native-hello.dll",
                  "kiln/mods/hello/Hello.dll", "kiln-runtime.json"):
            self.assertNotIn(p, names)
        self.assertTrue(all(n == "dinput8.dll" or n == sp.README or n.startswith("kiln/") for n in names))
        again, _ = self.build(RUNTIME, "again.zip")
        self.assertEqual(out.read_bytes(), again.read_bytes())
        self.assertEqual(sp.check(str(out), str(RUNTIME), TEMPLATE, "9.9.9-test", EPOCH), [])


if __name__ == "__main__":
    unittest.main()
