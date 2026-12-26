#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Offline regressions for the Linux release audit. No daemon, network, signing keys, or release builds.
  python3 -I tools/release/test_linux_release.py
KILN_RELEASE_TEST_ROOT can point at an immutable export to reproduce failures before the fix.
"""
import contextlib
import base64
import gzip
import hashlib
import importlib.util
import io
import json
import os
import re
from pathlib import Path
import shutil
import signal
import struct
import subprocess
import sys
import tarfile
import tempfile
import time
import unittest
from unittest.mock import patch
import zipfile

HERE = Path(os.environ.get("KILN_RELEASE_TEST_ROOT", Path(__file__).resolve().parent))
# the release's own machines have it (lib/remote-vm.sh); a machine for tests may not
needs_7z = unittest.skipUnless(shutil.which("7z"), "no 7z here: it unpacks archives inside archives and rpm files")
VERSION = "0.2.0-dev.99.2"  # the made-up release the reports and folders below are of
PUBLIC_CLIENT_ID = "unit-test-registration"
PUBLIC_REDIRECT_URI = "http://127.0.0.1:8089/callback"


def module(name):
    spec = importlib.util.spec_from_file_location(name, HERE / "lib" / f"{name}.py")
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


release = module("release")
notices = module("notices")


def rpm_fixture(data, compressor="gzip"):
    def member(name, data, ino):
        name = name.encode() + b"\0"
        fields = [ino, 0o100755, 0, 0, 1, 0, len(data), 0, 0, 0, 0, len(name), 0]
        h = b"070701" + b"".join(f"{n:08x}".encode() for n in fields) + name
        return h + b"\0" * (-len(h) % 4) + data + b"\0" * (-len(data) % 4)

    def header(entries, store):
        return (b"\x8e\xad\xe8\x01" + b"\0" * 4 + struct.pack(">II", len(entries), len(store))
                + b"".join(struct.pack(">IIII", *e) for e in entries) + store)

    body = member("usr/bin/kiln-launcher", data, 1) + member("TRAILER!!!", b"", 0)
    lead = struct.pack(">4sBBHH66sHH16s", b"\xed\xab\xee\xdb", 3, 0, 0, 1, b"probe", 1, 5, b"")
    store, entries = b"", []
    for tag, v in [(1000, b"probe\0"), (1124, b"cpio\0"), (1125, compressor.encode() + b"\0")]:
        entries.append((tag, 6, len(store), 1))
        store += v
    if compressor == "gzip":
        payload = gzip.compress(body, mtime=0)
    else:
        payload = subprocess.run(["zstd", "-q", "-c"], input=body, stdout=subprocess.PIPE, check=True).stdout
    return lead + header([], b"") + header(entries, store) + payload


class LinuxReleaseTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory(prefix="kiln-release-test-")
        self.addCleanup(self.tmp.cleanup)
        self.dir = Path(self.tmp.name)

    def scan(self, path, limit="2.35"):
        s = release.GlibcScan(limit, str(self.dir))
        with patch.object(release, "elf_glibc", return_value=({"2.99"}, None)):
            s.scan_top(str(path), path.name)
        return s

    def elf(self, name="elf"):
        p = self.dir / name
        p.write_bytes(b"\x7fELF" + b"\0" * 508)
        return p

    def release_env(self, flag="1", client_id=PUBLIC_CLIENT_ID, redirect_uri=PUBLIC_REDIRECT_URI, base=None):
        env = dict(os.environ if base is None else base)
        for key, value in [("KILN_NEXUS_ENABLED", flag), ("KILN_NEXUS_OAUTH_CLIENT_ID", client_id),
                           ("KILN_NEXUS_OAUTH_REDIRECT_URI", redirect_uri)]:
            env.pop(key, None)
            if value is not None:
                env[key] = value
        return env

    def selftest_report(self, distribution="nexus", enabled=True):
        return {"ok": True, "passed": 1, "failed": 0, "distribution": distribution,
                "checks": [{"name": "fixture", "ok": True, "detail": "offline fixture"}],
                "buildMarker": release.BUILD_MARKERS[distribution].decode(), "releaseBuild": True,
                "runtimeMarker": release.RUNTIME_MARKERS[distribution].decode(),
                "kiln": VERSION,
                "nexusOAuth": {"enabled": enabled, "configured": enabled,
                               "clientId": PUBLIC_CLIENT_ID if enabled else None,
                               "redirectUri": PUBLIC_REDIRECT_URI if enabled else None}}

    def check_report(self, report, distribution="nexus", version=VERSION, **expected):
        path = self.dir / "selftest.json"
        path.write_text(json.dumps(report))
        return subprocess.run(["bash", "-c", 'set -euo pipefail; source "$1"; ck_report "$2" "$3" "$4"',
                               "test", str(HERE / "checks.sh"), str(path), distribution, version],
                              env=self.release_env(**expected), capture_output=True, text=True)

    def release(self):
        """A release folder as far as start-test.sh looks: linux/, and the runtime zip that names the version."""
        rel = self.dir / "release"
        (rel / "linux").mkdir(parents=True)
        (rel / "runtime").mkdir()
        (rel / f"runtime/kiln-runtime-{VERSION}.zip").touch()
        return rel

    def updater_check(self, data, absent=True):
        pub = base64.b64encode(b"untrusted comment: generated test key\n" + base64.b64encode(b"Ed" + os.urandom(40)) + b"\n")
        needles = release.updater_needles(pubkey=pub)
        binary = self.dir / "kiln-launcher"
        binary.write_bytes(data)
        result = release.updater_scan(str(binary), binary.name, needles, str(self.dir))
        return release.updater_problems(result, binary.name, needles, absent)

    def test_updater_scan_requires_native_binary_and_positive_distribution(self):
        marker = release.BUILD_MARKERS["nexus"]
        self.assertTrue(self.updater_check(marker))
        self.assertTrue(self.updater_check(b"\x7fELF" + bytes(60)))
        self.assertFalse(self.updater_check(b"\x7fELF" + bytes(60) + marker))
        self.assertTrue(self.updater_check(b"\x7fELF" + bytes(60) + release.BUILD_MARKERS["direct"]))

    def test_updater_scan_checks_every_binary_and_deeply_nested_archives(self):
        pub = base64.b64encode(b"untrusted comment: generated test key\n" + base64.b64encode(b"Ed" + os.urandom(40)) + b"\n")
        needles = release.updater_needles(pubkey=pub)
        nested = io.BytesIO()
        with zipfile.ZipFile(nested, "w") as z:
            z.writestr("renamed.dll", b"MZ" + b"tauri-plugin-updater")
        data = nested.getvalue()
        for _ in range(6):
            nested = io.BytesIO()
            with zipfile.ZipFile(nested, "w") as z: z.writestr("next.zip", data)
            data = nested.getvalue()
        path = self.dir / "nested.zip"
        with zipfile.ZipFile(path, "w") as z:
            z.writestr("kiln-launcher", b"\x7fELF" + bytes(60) + release.BUILD_MARKERS["nexus"])
            z.writestr("nested.zip", data)
        result = release.updater_scan(str(path), path.name, needles, str(self.dir))
        problems = release.updater_problems(result, path.name, needles, True)
        self.assertTrue(any("updater plugin" in p for p in problems), problems)

    def test_updater_scan_depth_limit_and_external_symlink_fail_closed(self):
        needles = release.updater_needles(pubkey=b"generated-public-key")
        path = self.dir / "next.zip"
        with zipfile.ZipFile(path, "w") as z:
            z.writestr("kiln-launcher", b"\x7fELF" + release.BUILD_MARKERS["nexus"])
        result = release.updater_scan(str(path), path.name, needles, str(self.dir), depth=32)
        self.assertTrue(any("nesting" in p for p in result["problems"]))
        link = self.dir / "kiln-launcher"
        link.symlink_to("/bin/true")
        result = release.updater_scan(str(link), link.name, needles, str(self.dir))
        self.assertTrue(any("symlink" in p for p in result["problems"]))

    def test_updater_scan_catches_utf16_feeds_and_each_direct_binary_must_have_its_feeds(self):
        marker = b"\x7fELF" + bytes(60) + release.BUILD_MARKERS["nexus"]
        self.assertTrue(self.updater_check(marker + "frostdev.io/kiln/updates".encode("utf-16le")))
        self.assertTrue(self.updater_check(b"\x7fELF" + release.BUILD_MARKERS["direct"], absent=False))

    def test_updater_scan_knows_the_beta_feed(self):
        # dev.29: the beta channel's GitHub feed is one of the self-update's strings: never in the Nexus build, and a
        # direct build without it is missing part of its self-update
        marker = b"\x7fELF" + bytes(60) + release.BUILD_MARKERS["nexus"]
        problems = self.updater_check(marker + b"/releases/download/updates-beta/latest.json")
        self.assertTrue(any("the GitHub beta update feed" in p for p in problems), problems)
        problems = self.updater_check(b"\x7fELF" + release.BUILD_MARKERS["direct"], absent=False)
        self.assertTrue(any("lacks the GitHub beta update feed" in p for p in problems), problems)

    def test_updater_scan_knows_each_part_of_installing_mod_updates(self):
        nexus = b"\x7fELF" + bytes(60) + release.BUILD_MARKERS["nexus"]
        direct = b"\x7fELF" + bytes(60) + release.BUILD_MARKERS["direct"]
        marks = [text for _, text in release.MOD_UPDATES]
        for what, text in release.MOD_UPDATES:
            # any one of them is enough to refuse a Nexus build
            self.assertTrue(any(what in p for p in self.updater_check(nexus + b"\0" + text)), what)
            # and a direct build without any one of them is missing part of the feature
            rest = b"\0".join(m for m in marks if m != text)
            lacks = self.updater_check(direct + b"\0" + rest, absent=False)
            self.assertTrue(any(f"lacks {what}" in p for p in lacks), what)
            self.assertFalse(any(f"lacks {w}" in p for p in lacks for w, t in release.MOD_UPDATES if t != text), lacks)

    def test_each_mod_update_mark_is_still_in_the_code_it_stands_for(self):
        # a file or a command as written, a serde key by its field: renaming either must change the list with it
        repo = HERE.parent.parent
        engine = repo / "crates/kiln-manage/src/updates"
        sources = {
            b"switching.json": (engine / "apply/switching.rs", '"switching.json"'),
            b"dataSwapped": (engine / "before/store.rs", "data_swapped:"),
            b"switchedOn": (engine / "history.rs", "switched_on:"),
            b"sharedToo": (engine / "choice.rs", "shared_too:"),
            b"kiln-update-stage": (engine / "apply/server/put.rs", '"kiln-update-stage"'),
            b"mod_updates_apply_queued": (repo / "launcher/src-tauri/src/commands/mod_updates.rs", "fn mod_updates_apply_queued("),
        }
        self.assertEqual(sorted(sources), sorted(text for _, text in release.MOD_UPDATES))
        for mark, (path, written) in sources.items():
            self.assertIn(written, path.read_text(encoding="utf-8"), mark)

    def test_the_front_end_check_finds_the_words_of_installing_mod_updates(self):
        en = self.dir / "en.json"
        words = [f"This sentence number {i} is long enough." for i in range(12)]
        en.write_text(json.dumps({"other": {"a": "This sentence is said elsewhere too."},
                                  "modInstall": {"short": "Undo", "quoted": "Kiln can't tell whether it fits.",
                                                 "elsewhere": "This sentence is said elsewhere too.", "n": {i: w for i, w in enumerate(words)}}}))
        # not the short words, not one with quotes (a build escapes them), not one another part of the launcher says
        self.assertEqual(release.mod_update_sentences(str(en)), sorted(words))
        dist = self.dir / "dist" / "assets"
        dist.mkdir(parents=True)

        def run(how):
            return subprocess.run([sys.executable, "-I", str(HERE / "lib/release.py"), "frontend", str(dist.parent),
                                   how, "--words", str(en)], capture_output=True, text=True)

        (dist / "index.js").write_text("const words = JSON.parse('{}')")
        self.assertEqual(run("--absent").returncode, 0)
        self.assertNotEqual(run("--present").returncode, 0)
        (dist / "index.js").write_text(json.dumps(words[:1]))
        self.assertNotEqual(run("--absent").returncode, 0)
        self.assertNotEqual(run("--present").returncode, 0)
        # all the words, and no screen that says them
        (dist / "index.js").write_text(json.dumps(words))
        self.assertNotEqual(run("--present").returncode, 0)
        (dist / "index.js").write_text(json.dumps(words) + ';t("modInstall.server.live")')
        self.assertEqual(run("--present").returncode, 0)
        # a screen that came in past its stand-in: the words are left out all the same, its code asks for them
        (dist / "index.js").write_text('const words={};x(t("modInstall.server.live"))')
        self.assertNotEqual(run("--absent").returncode, 0)
        (dist / "index.js").unlink()
        self.assertNotEqual(run("--absent").returncode, 0, "no pages at all is not a clean build")

    def test_nexus_upload_gate_rejects_a_direct_build_even_in_nexus_folder(self):
        spec = importlib.util.spec_from_file_location("nexus_gate", HERE / "nexus.py")
        nexus = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(nexus)
        repo = self.dir / "repo"
        cfg = repo / "launcher/src-tauri"
        cfg.mkdir(parents=True)
        (cfg / "tauri.conf.json").write_text(json.dumps({"plugins": {"updater": {"pubkey": base64.b64encode(os.urandom(42)).decode()}}}))
        scan_dir = repo / "tools/release/lib"
        scan_dir.mkdir(parents=True)
        shutil.copy(HERE / "lib/release.py", scan_dir)
        path = self.dir / "nexus.zip"
        for dist, runtime in (("nexus", "nexus"), ("direct", "direct"), ("nexus", "direct")):
            with zipfile.ZipFile(path, "w") as z:
                z.writestr("kiln-launcher", b"\x7fELF" + bytes(60) + release.BUILD_MARKERS[dist] + release.RUNTIME_MARKERS[runtime])
            if dist == runtime == "nexus":
                nexus.validate_launcher_archive(str(path), str(repo))
            else:
                with self.assertRaises(nexus.Fail):
                    nexus.validate_launcher_archive(str(path), str(repo))

    def test_selftest_report_requires_the_matching_compiled_marker(self):
        for marker, ok in [(release.BUILD_MARKERS["nexus"].decode(), True), (None, False), (release.BUILD_MARKERS["direct"].decode(), False)]:
            report = self.selftest_report()
            report["buildMarker"] = marker
            r = self.check_report(report)
            self.assertEqual(r.returncode == 0, ok, r.stderr)

    def test_selftest_report_requires_the_distributions_own_runtime_marker(self):
        for distribution, other in (("direct", "nexus"), ("nexus", "direct")):
            for marker, ok in [(release.RUNTIME_MARKERS[distribution].decode(), True), (None, False),
                               (release.RUNTIME_MARKERS[other].decode(), False)]:
                report = self.selftest_report(distribution)
                report["runtimeMarker"] = marker
                r = self.check_report(report, distribution)
                self.assertEqual(r.returncode == 0, ok, (distribution, marker, r.stderr))

    def test_official_selftest_report_refuses_missing_or_unconfigured_oauth(self):
        registered = self.selftest_report()["nexusOAuth"]
        for oauth, release_build, ok in [(None, True, False), ({"configured": False}, True, False),
                ({"configured": True}, True, False), (registered, False, False), (registered, True, True),
                ({"enabled": False, "configured": False, "clientId": None, "redirectUri": None}, True, True),
                ({"enabled": False, "configured": True, "clientId": "stale", "redirectUri": None}, True, False),
                ({"enabled": "0", "configured": False}, True, False),
                ({"enabled": True, "configured": False}, True, False)]:
            report = self.selftest_report()
            report.update(releaseBuild=release_build, nexusOAuth=oauth)
            r = self.check_report(report, flag="0" if oauth and oauth.get("enabled") is False else "1")
            self.assertEqual(r.returncode == 0, ok, r.stderr)

    def test_selftest_report_matches_expected_capability_in_each_distribution(self):
        for distribution in ("direct", "nexus"):
            for flag in (None, "1", "0"):
                for enabled in (False, True):
                    with self.subTest(distribution=distribution, flag=flag, enabled=enabled):
                        r = self.check_report(self.selftest_report(distribution, enabled), distribution, flag=flag)
                        self.assertEqual(r.returncode == 0, enabled == (flag != "0"), r.stdout + r.stderr)

    def test_selftest_report_matches_each_expected_public_registration(self):
        for distribution in ("direct", "nexus"):
            for flag in (None, "1"):
                for field, env_key, other in [("clientId", "client_id", "different-public-registration"),
                        ("redirectUri", "redirect_uri", "http://127.0.0.1:8090/other/callback")]:
                    with self.subTest(distribution=distribution, flag=flag, field=field):
                        report = self.selftest_report(distribution)
                        r = self.check_report(report, distribution, flag=flag, **{env_key: other})
                        self.assertNotEqual(r.returncode, 0, r.stdout + r.stderr)
                        report["nexusOAuth"][field] = other
                        r = self.check_report(report, distribution, flag=flag)
                        self.assertNotEqual(r.returncode, 0, r.stdout + r.stderr)
                        r = self.check_report(report, distribution, flag=flag, **{env_key: other})
                        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_selftest_report_rejects_malformed_expected_capability(self):
        for flag in ("", "false", "true", " 0", "0 ", "00", "01", "2", "\n1", "١"):
            for enabled in (False, True):
                with self.subTest(flag=flag, enabled=enabled):
                    r = self.check_report(self.selftest_report(enabled=enabled), flag=flag)
                    self.assertNotEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_selftest_report_requires_valid_expected_registration(self):
        invalid = [("clientId", "client_id", value) for value in
                   (None, "", "bad registration", "bad\nregistration", "é", "x" * 129)]
        invalid += [("redirectUri", "redirect_uri", value) for value in
                    (None, "", "https://example.invalid/callback", "http://localhost:8089/callback",
                     "http://127.0.0.1:08089/callback", "http://127.0.0.1:0/callback",
                     "http://127.0.0.1:65536/callback", "http://127.0.0.1:+8089/callback",
                     "http://127.0.0.1:8089/", "http://127.0.0.1:8089/a/../callback",
                     "http://127.0.0.1:8089/a/./callback", "http://127.0.0.1:8089/a//callback",
                     "http://127.0.0.1:8089/callback/", "http://127.0.0.1:8089/callback?code=fake",
                     "http://127.0.0.1:8089/callback#fragment", "http://127.0.0.1:8089/" + "x" * 129)]
        for flag in (None, "1"):
            for field, env_key, value in invalid:
                with self.subTest(flag=flag, field=field, value=value):
                    report = self.selftest_report()
                    r = self.check_report(report, flag=flag, **{env_key: value})
                    self.assertNotEqual(r.returncode, 0, r.stdout + r.stderr)
                    # Matching malformed values must still fail syntax validation.
                    report["nexusOAuth"][field] = value
                    r = self.check_report(report, flag=flag, **{env_key: value})
                    self.assertNotEqual(r.returncode, 0, r.stdout + r.stderr)
        for client_id, redirect_uri in [(None, None), ("", ""), ("ignored invalid id", "invalid")]:
            r = self.check_report(self.selftest_report(enabled=False), flag="0",
                                  client_id=client_id, redirect_uri=redirect_uri)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_selftest_report_accepts_registration_shape_boundaries(self):
        for client_id, redirect_uri in [("x", "http://127.0.0.1:1/c"),
                ("A" * 128, "http://127.0.0.1:65535/" + "p" * 128),
                ("a_B.c-9", "http://127.0.0.1:8089/.well-known/oauth_v1/callback-2")]:
            with self.subTest(client_id=client_id, redirect_uri=redirect_uri):
                report = self.selftest_report()
                report["nexusOAuth"].update(clientId=client_id, redirectUri=redirect_uri)
                r = self.check_report(report, client_id=client_id, redirect_uri=redirect_uri)
                self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_selftest_report_requires_explicit_disabled_metadata(self):
        disabled = self.selftest_report(enabled=False)["nexusOAuth"]
        variants = [None, [], "disabled", {}, {**disabled, "enabled": 0},
                    {**disabled, "configured": 0}, {**disabled, "clientId": "stale"},
                    {**disabled, "redirectUri": PUBLIC_REDIRECT_URI}]
        variants += [{k: v for k, v in disabled.items() if k != missing} for missing in disabled]
        for oauth in variants:
            with self.subTest(oauth=oauth):
                report = self.selftest_report(enabled=False)
                report["nexusOAuth"] = oauth
                r = self.check_report(report, flag="0")
                self.assertNotEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_selftest_report_preserves_release_distribution_and_check_failures(self):
        for distribution in ("direct", "nexus"):
            for key, value in [("ok", False), ("ok", "true"), ("releaseBuild", False),
                    ("releaseBuild", None), ("releaseBuild", 1), ("distribution", "other"),
                    ("buildMarker", None), ("checks", [{"name": "fixture", "ok": False, "detail": "failed"}])]:
                with self.subTest(distribution=distribution, key=key, value=value):
                    report = self.selftest_report(distribution)
                    report[key] = value
                    r = self.check_report(report, distribution)
                    self.assertNotEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_selftest_report_of_another_version_is_refused(self):
        self.assertEqual(self.check_report(self.selftest_report()).returncode, 0)
        for said in ("0.2.0-dev", "0.2.0-dev.99.1", VERSION + ".local", VERSION + "0", "", None):
            with self.subTest(said=said):
                r = self.check_report({**self.selftest_report(), "kiln": said})
                self.assertNotEqual(r.returncode, 0, r.stdout + r.stderr)
        report = self.selftest_report()
        del report["kiln"]
        self.assertNotEqual(self.check_report(report).returncode, 0)
        self.assertNotEqual(self.check_report({**self.selftest_report(), "kiln": ""}, version="").returncode, 0)

    def test_only_glibc_requirements_not_definitions_or_filename(self):
        out = (b"/tmp/GLIBC_99.0: file format elf64-x86-64\nVersion definitions:\n"
               b"1 0x00 GLIBC_88.0\nDYNAMIC SYMBOL TABLE:\n"
               b"000 g DF .text 000 GLIBC_77.0 definition\nVersion References:\n"
               b"  required from libc.so.6:\n    0x123 0x00 02 GLIBC_2.35\n"
               b"    0x456 0x00 03 GLIBC_ABI_DT_RELR\n")
        with patch.object(release.subprocess, "run", return_value=subprocess.CompletedProcess([], 0, out, b"")):
            versions, error = release.elf_glibc("/tmp/GLIBC_99.0")
        self.assertIsNone(error)
        self.assertEqual(versions, {"2.35", "ABI_DT_RELR"})

    def test_objdump_error_is_not_a_static_success(self):
        with patch.object(release.subprocess, "run", return_value=subprocess.CompletedProcess([], 1, b"", b"no symbols; damaged object")):
            _, error = release.elf_glibc("elf")
        self.assertIsNotNone(error)

    @needs_7z
    def test_nested_extensionless_archives_and_tar_are_checked(self):
        data = self.elf().read_bytes()
        for _ in range(6):
            b = io.BytesIO()
            with zipfile.ZipFile(b, "w") as z:
                z.writestr("no-extension", data)
            data = b.getvalue()
        p = self.dir / "nested.tar.gz"
        with tarfile.open(p, "w:gz") as t:
            info = tarfile.TarInfo("payload")
            info.size = len(data)
            t.addfile(info, io.BytesIO(data))
        s = self.scan(p)
        self.assertEqual(s.elfs, 1)
        self.assertTrue(any("GLIBC_2.99" in p for p in s.problems), s.problems)

    def test_recursion_limit_fails_closed(self):
        data = b"end"
        for _ in range(34):
            b = io.BytesIO()
            with zipfile.ZipFile(b, "w") as z:
                z.writestr("next.zip", data)
            data = b.getvalue()
        p = self.dir / "deep.zip"
        p.write_bytes(data)
        self.assertTrue(any("nesting" in p for p in self.scan(p).problems))

    def test_top_symlink_is_checked(self):
        p = self.dir / "alias"
        p.symlink_to(self.elf())
        self.assertEqual(self.scan(p).elfs, 1)

    def test_external_symlink_fails_closed(self):
        p = self.dir / "external"
        p.symlink_to("/bin/true")
        self.assertTrue(any("symlink" in p for p in self.scan(p).problems))

    def test_zip_symlink_is_not_flattened_into_text(self):
        p = self.dir / "links.zip"
        with zipfile.ZipFile(p, "w") as z:
            info = zipfile.ZipInfo("external")
            info.create_system = 3
            info.external_attr = 0o120777 << 16
            z.writestr(info, "/bin/true")
        self.assertTrue(any("symlink" in p for p in self.scan(p).problems))

    @needs_7z
    def test_rpm_compressed_payload_is_actually_checked(self):
        for compression in ("gzip", "zstd"):
            with self.subTest(compression=compression):
                if compression == "zstd" and not shutil.which("zstd"):
                    self.skipTest("no zstd here")
                p = self.dir / f"probe-{compression}.rpm"
                p.write_bytes(rpm_fixture(self.elf().read_bytes(), compression))
                s = self.scan(p)
                self.assertEqual(s.elfs, 1, s.problems)
                self.assertTrue(any("GLIBC_2.99" in p for p in s.problems), s.problems)
                which = shutil.which
                with patch.object(release.shutil, "which", lambda x: None if x == "zstd" else which(x)):
                    s = self.scan(p)
                # a newer 7z has unpacked it by itself; an older one cannot, and then the message names what is missing
                self.assertTrue(s.elfs == 1 or compression == "zstd" and any("the program zstd is needed" in p for p in s.problems), s.problems)

    def test_empty_linux_package_cannot_pass(self):
        p = self.elf("empty.AppImage")
        data = bytearray(p.read_bytes())
        data[8:11] = b"AI\x02"
        p.write_bytes(data)
        with patch.object(release.GlibcScan, "extract"):
            s = self.scan(p, "99.0")
        self.assertTrue(any("no ELF" in p for p in s.problems))

    def test_unknown_glibc_marker_is_a_failure(self):
        s = release.GlibcScan("2.35", str(self.dir))
        with patch.object(release, "elf_glibc", return_value=({"ABI_FUTURE"}, None)):
            s.scan_top(str(self.elf()), "elf")
        self.assertTrue(s.problems)

    def test_appimage_inspection_does_not_execute_it(self):
        p = self.elf("app.AppImage")
        with patch.object(release, "extract") as extract, patch.object(release.subprocess, "run") as run:
            release.GlibcScan.extract("appimage", str(p), str(self.dir))
        extract.assert_called_once()
        run.assert_not_called()

    def test_append_notices_preserves_host_sections(self):
        p = self.dir / "notices.txt"
        p.write_text("host NuGet licenses\n")
        with patch.object(notices, "appimage_libs", return_value=[("lib:amd64", "1", "", "", [("copyright", "license")])]), \
             patch.object(notices, "cargo_crates", side_effect=AssertionError("must not regenerate host notices")), \
             patch("sys.argv", ["notices.py", "--src", "/unused", "--out", str(p), "--append-appimage", "--appimage-root", "/unused"]), \
             contextlib.redirect_stdout(io.StringIO()):
            notices.main()
        self.assertTrue(p.read_text().startswith("host NuGet licenses\n"))
        self.assertIn("lib:amd64", p.read_text())

    def test_notices_list_compiled_in_build_dependencies_and_not_kiln_own_path_crates(self):
        # kiln-sfi.dll and kiln-eml.dll compile Lua in (mlua "vendored": the lua-src build dependency); cc only builds
        node = {"deps": [{"pkg": "a", "name": "serde_json", "dep_kinds": [{"kind": None, "target": None}]},
                         {"pkg": "b", "name": "lua_src", "dep_kinds": [{"kind": "build", "target": None}]},
                         {"pkg": "c", "name": "cc", "dep_kinds": [{"kind": "build", "target": None}]},
                         {"pkg": "d", "name": "tempfile", "dep_kinds": [{"kind": "dev", "target": None}]}]}
        self.assertEqual(notices.shipped_deps(node), ["a", "b"])
        src = self.dir / "src"
        own = {"source": None, "manifest_path": str(src / "crates/sfi/sfi-package/Cargo.toml")}
        self.assertTrue(notices.own_crate(str(src), own))
        self.assertFalse(notices.own_crate(str(src), dict(own, source="registry+https://github.com/rust-lang/crates.io-index")))
        self.assertFalse(notices.own_crate(str(src), {"source": None, "manifest_path": str(self.dir / "elsewhere/Cargo.toml")}))
        # no crates/sfi in the tree: no kiln-sfi section
        self.assertEqual(notices.sfi_crates(str(src)), [])

    def test_nexus_build_keeps_every_default_feature_but_self_update_and_the_runtime_download(self):
        toml = self.dir / "launcher/src-tauri/Cargo.toml"
        toml.parent.mkdir(parents=True)
        script = HERE.parent / "launcher" / "shipped-runtime.sh"
        for default, want in (('["self-update"]', ""), ('["self-update", "sfi"]', "sfi"),
                              ('["a", "self-update", "b"]  # c', "a,b"), ("[]", ""),
                              ('["self-update", "runtime-fetch", "sfi"]', "sfi"), ('["runtime-fetch"]', ""),
                              ('["sfi", "runtime-fetch", "runtime-fetch-x"]', "sfi,runtime-fetch-x")):
            toml.write_text(f'[package]\nname = "x"\n\n[features]\ndefault = {default}\nself-update = []\n\n'
                            '[dependencies]\ndefault = 1\n')
            r = subprocess.run(["bash", "-c", 'set -euo pipefail; repo=$1; source "$2"; nexus_features', "-", str(self.dir), str(script)],
                               capture_output=True, text=True, timeout=60)
            self.assertEqual((r.returncode, r.stdout.strip()), (0, want), default + r.stderr)

    def test_scan_home_path_context_redacts_secrets(self):
        secret = b"private-password-value"
        scanner = release.Scanner([secret], str(self.dir))
        scanner.scan_bytes("artifact", b"/home/player/ " + secret)
        self.assertTrue(scanner.problems)
        self.assertNotIn(secret.decode(), "\n".join(scanner.problems))

    def test_kfc_containers_are_game_data_but_text_about_them_is_not(self):
        scanner = release.Scanner([], str(self.dir))
        # the real header: "KFC4" then binary fields (sizes, offsets) with NUL bytes
        scanner.scan_bytes("leak/archive.bin", b"KFC4\xb0\x02A\x00\x0c\x00\x00\x00" + b"\x00" * 64)
        self.assertEqual(scanner.problems, ["leak/archive.bin: game data (a KFC container)"])
        scanner = release.Scanner([], str(self.dir))
        scanner.scan_bytes("docs/review-summary.de.md", "KFC4-Profilanalyse für Enshrouded\n\nSteam-Build 1.".encode())
        scanner.scan_bytes("big.kfc_data", b"x" * 5000)  # the name alone still counts
        self.assertEqual(scanner.problems, ["big.kfc_data: game data (a KFC container)"])

    def test_the_pinned_save_backup_fixture_passes_and_every_other_ksd_is_a_save(self):
        """pr-q4's 6-byte world0.ksd (schema/fixtures/save-backup) passes the leak scan in the source archive with its
        pinned bytes only; the same path with other bytes, and any other .ksd, is a save file."""
        rel = "schema/fixtures/save-backup/client/20261204T120000Z-1a2b3c4d5e6f/steam-12345/world0.ksd"
        fixture = (HERE.parent.parent / rel).read_bytes()
        self.assertEqual((len(fixture), hashlib.sha256(fixture).hexdigest()), release.PINNED_FIXTURES[rel])

        def scan(files):
            src = self.dir / "src.tar.gz"
            with tarfile.open(src, "w:gz") as t:
                for name, data in files.items():
                    info = tarfile.TarInfo("kiln-0.2.0-dev.32.15/" + name)
                    info.size = len(data)
                    t.addfile(info, io.BytesIO(data))
            scanner = release.Scanner([], str(self.dir))
            scanner.scan_file(str(src), "source/kiln-0.2.0-dev.32.15-src.tar.gz")
            return [p.split("!", 1)[1] for p in scanner.problems]

        where = "kiln-0.2.0-dev.32.15/" + rel
        self.assertEqual(scan({rel: fixture}), [])
        self.assertEqual(scan({rel: b"world1"}), [where + ": a save file"])
        self.assertEqual(scan({rel: fixture + b"\n"}), [where + ": a save file"])
        other = rel.replace("world0.ksd", "world1.ksd")
        self.assertEqual(scan({rel: fixture, other: fixture}), ["kiln-0.2.0-dev.32.15/" + other + ": a save file"])
        # outside the source archive the name alone still counts, the pinned bytes included
        scanner = release.Scanner([], str(self.dir))
        scanner.scan_name("kiln-0.2.0-dev.32.15-linux-x64.zip!" + rel, fixture)
        scanner.scan_name(rel, fixture)
        scanner.scan_name("source/kiln-0.2.0-dev.32.15-src.tar.gz!kiln-0.2.0-dev.32.15/saves/world0.ksd", fixture)
        self.assertEqual(len(scanner.problems), 3, scanner.problems)

    def test_short_key_password_is_not_ignored(self):
        password = self.dir / "updater.key.password"
        password.write_bytes(b"short\n")
        self.assertIn(b"short", release.secrets_from_files([str(password)]))

    def test_the_public_address_of_the_image_is_no_secret(self):
        """The docs tell everybody where to pull it. What stands beside it is one."""
        f = self.dir / "registry.env"
        f.write_text("# made up\nREGISTRY_HOST=registry.example\nexport REGISTRY_REPO='registry.example/kiln/server'\nREGISTRY_PUSH_USER=made-up-user\n"
                     "export REGISTRY_PUSH_TOKEN=made-up-token\n=made-up-nameless\n")
        self.assertEqual([b"made-up-user", b"made-up-token", b"made-up-nameless"], release.secrets_from_files([str(f)]))

    def test_every_value_of_a_toml_file_is_a_secret(self):
        """Not the whole file as one: no file of a release would ever hold that."""
        f = self.dir / "store.toml"
        f.write_text('schema = 1\n[bucket]\nkey_id = "made-up-key-id"  # of the bucket\nsecret = \'\'\'\nmade-up-secret\'\'\'\nport = 12345678\nmore = ["made-up-token", "short"]\n')
        self.assertEqual([b"made-up-key-id", b"made-up-secret", b"made-up-token"], release.secrets_from_files([str(f)]))
        f.write_text("made-up-secret")
        with self.assertRaises(SystemExit) as e:
            release.secrets_from_files([str(f)])
        self.assertNotIn("made-up-secret", str(e.exception))

    def test_directory_symlinks_are_checked_without_escaping_release(self):
        root = self.dir / "release"
        root.mkdir()
        target = root / "windows"
        target.mkdir()
        (target / "elf").write_bytes(self.elf().read_bytes())
        (root / "linux-link").symlink_to(target, target_is_directory=True)
        args = type("Args", (), {"dir": str(root), "files": [], "max": "2.35", "tmp": str(self.dir)})()
        with patch.object(release, "elf_glibc", return_value=({"2.99"}, None)), \
             contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()):
            with self.assertRaises(SystemExit):
                release.cmd_glibc(args)
        (root / "linux-link").unlink()
        (root / "external-dir").symlink_to(self.dir, target_is_directory=True)
        with contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()):
            with self.assertRaises(SystemExit):
                release.cmd_glibc(args)

    def test_multiarch_package_identity_and_documentation_path(self):
        lib = self.dir / "libprobe.so.1"
        lib.write_bytes(b"lib")
        queries, docs = [], []
        def output(cmd, **kwargs):
            queries.append(cmd)
            if cmd[0] == "pacman":
                raise FileNotFoundError()
            if cmd[0] == "dpkg":
                return "libprobe:amd64: /usr/lib/libprobe.so.1\n"
            return "1.2\thttps://example.invalid"
        with patch.object(notices.glob, "glob", return_value=[str(lib)]), \
             patch.object(notices.os, "walk", return_value=[("/usr/lib", [], [lib.name])]), \
             patch.object(notices.subprocess, "check_output", side_effect=output), \
             patch.object(notices, "license_files", side_effect=lambda p: docs.append(p) or []):
            entries = notices.appimage_libs("/unused")
        self.assertEqual(entries[0][0], "libprobe:amd64")
        self.assertTrue(any(cmd[-1] == "libprobe:amd64" and cmd[0] == "dpkg-query" for cmd in queries))
        self.assertIn("/usr/share/doc/libprobe", docs)

    def mock_docker(self):
        bindir = self.dir / "bin"
        bindir.mkdir()
        docker = bindir / "docker"
        docker.write_text('''#!/usr/bin/python3
import json, os, sys, time
from pathlib import Path
with open(os.environ["MOCK_CALLS"], "a") as f: f.write(json.dumps(sys.argv[1:])+"\\n")
if sys.argv[1:3] == ["image", "inspect"] and "--format" in sys.argv: print("sha256:" + "a"*64)
if sys.argv[1] == "run":
    if os.environ.get("MOCK_BLOCK"): time.sleep(30)
    if os.environ.get("MOCK_SELFTEST") and os.environ.get("MOCK_EXIT", "0") == "0":
        for arg in sys.argv:
            if arg.endswith(":/out"):
                Path(arg[:-len(":/out")], "selftest.json").write_text(os.environ["MOCK_SELFTEST"])
    sys.exit(int(os.environ.get("MOCK_EXIT", "0")))
''')
        docker.chmod(0o755)
        self.calls = self.dir / "calls.jsonl"
        return self.release_env(flag="0", client_id=None, redirect_uri=None, base={**os.environ,
            "PATH": f"{bindir}:/usr/bin:/bin", "MOCK_CALLS": str(self.calls),
            "MOCK_SELFTEST": json.dumps(self.selftest_report("direct", enabled=False)),
            "KILN_GLIBC_DIR": str(self.dir / "cache")})

    def script(self, name, *args, env=None):
        return subprocess.run(["bash", str(HERE / "linux-build" / name), *map(str, args)], env=env,
                              cwd=self.dir, text=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE)

    def test_release_linux_wrapper_forwards_public_oauth_registration(self):
        # Exercise release.sh's actual Linux wrapper through run.sh and a fake Docker client.
        # No release, signing environment, image build or provider request is involved.
        env = self.mock_docker()
        env.update(KILN_LAUNCHER_BASE_RELEASE="0.2.0-dev.28", KILN_NEXUS_ENABLED="0", KILN_NEXUS_OAUTH_CLIENT_ID="unit-test-registration",
                   KILN_NEXUS_OAUTH_REDIRECT_URI="http://127.0.0.1:8089/callback",
                   KILN_LINUX_IMAGE="sha256:" + "a" * 64)
        wrapper = re.search(r"^  linux\(\) \{\n.*?^  \}", (HERE / "release.sh").read_text(), re.M | re.S)
        self.assertIsNotNone(wrapper)
        source, work = self.dir / "source", self.dir / "work"
        source.mkdir(); work.mkdir()
        harness = self.dir / "wrapper.sh"
        harness.write_text('set -euo pipefail\nhere=$1\nsrc=$2\nwork=$3\nlin_target=$4\nlin_rustflags=fixture\n'
                           + wrapper.group() + '\nlinux true\n')
        r = subprocess.run(["bash", str(harness), str(HERE), str(source), str(work), str(self.dir / "target")],
                           cwd=source, env=env, capture_output=True, text=True)
        self.assertEqual(r.returncode, 0, r.stderr)
        run = next(json.loads(line) for line in self.calls.read_text().splitlines() if json.loads(line)[0] == "run")
        forwarded = [run[i + 1] for i, arg in enumerate(run[:-1]) if arg == "-e"]
        self.assertIn("KILN_LAUNCHER_BASE_RELEASE", forwarded)
        self.assertIn("KILN_NEXUS_ENABLED", forwarded)
        self.assertIn("KILN_NEXUS_OAUTH_CLIENT_ID", forwarded)
        self.assertIn("KILN_NEXUS_OAUTH_REDIRECT_URI", forwarded)

    def test_secret_mount_rejected_before_docker(self):
        env = self.mock_docker()
        home = self.dir / "home"
        home.mkdir()
        r = self.script("run.sh", "--mount", home, "--", "true", env={**env, "HOME": str(home)})
        self.assertNotEqual(r.returncode, 0)
        self.assertFalse(self.calls.exists(), r.stderr)

    def test_mount_spaces_symlinks_and_failure_cleanup(self):
        env = self.mock_docker()
        actual = self.dir / "actual folder"
        actual.mkdir()
        alias = self.dir / "alias folder"
        alias.symlink_to(actual, target_is_directory=True)
        r = self.script("run.sh", "--mount", alias, "--", "printf", "%s", "one argument", env={**env, "MOCK_EXIT": "17"})
        self.assertEqual(r.returncode, 17, r.stderr)
        calls = [json.loads(l) for l in self.calls.read_text().splitlines()]
        run = next(c for c in calls if c[0] == "run")
        self.assertIn(f"{actual}:{alias}:rw", run)
        self.assertEqual(run[-1], "one argument")
        self.assertTrue(any(c[:2] == ["rm", "-f"] for c in calls))

    def test_build_signal_removes_container(self):
        env = self.mock_docker()
        p = subprocess.Popen(["bash", str(HERE / "linux-build/run.sh"), "--mount", str(self.dir), "--", "true"],
                             cwd=self.dir, env={**env, "MOCK_BLOCK": "1"}, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        try:
            deadline = time.monotonic() + 5
            while time.monotonic() < deadline:
                if self.calls.exists() and any(json.loads(l)[0] == "run" for l in self.calls.read_text().splitlines()):
                    break
                time.sleep(.02)
            p.send_signal(signal.SIGTERM)
            p.communicate(timeout=5)
            calls = [json.loads(l) for l in self.calls.read_text().splitlines()]
            self.assertTrue(any(c[:2] == ["rm", "-f"] for c in calls))
            self.assertEqual(p.returncode, 143)
        finally:
            if p.poll() is None:
                p.kill()
                p.communicate()

    def test_start_refuses_output_inside_release_without_deleting(self):
        env = self.mock_docker()
        rel = self.release()
        output = rel / "results"
        output.mkdir()
        marker = output / "keep"
        marker.write_text("preserve")
        r = self.script("start-test.sh", rel, "--out", output, env=env)
        self.assertNotEqual(r.returncode, 0)
        self.assertEqual(marker.read_text(), "preserve")

    def test_start_propagates_docker_failure_and_cleans_up(self):
        env = self.mock_docker()
        rel = self.release()
        output = self.dir / "results"
        r = self.script("start-test.sh", rel, "--out", output, env={**env, "MOCK_EXIT": "23"})
        self.assertEqual(r.returncode, 23, r.stderr)
        self.assertEqual(output.stat().st_mode & 0o777, 0o700)
        calls = [json.loads(l) for l in self.calls.read_text().splitlines()]
        self.assertTrue(any(c[:2] == ["rm", "-f"] for c in calls))

    def test_start_does_not_ignore_a_failed_log_writer(self):
        env = self.mock_docker()
        tee = self.dir / "bin" / "tee"
        tee.write_text("#!/bin/sh\ncat >/dev/null\nexit 29\n")
        tee.chmod(0o755)
        rel = self.release()
        r = self.script("start-test.sh", rel, "--out", self.dir / "results", env=env)
        self.assertEqual(r.returncode, 29, r.stderr)

    def test_container_cli_failure_is_fatal_even_with_version_text(self):
        # BASH_ENV stubs setup before the first CLI, so this executes the real script without root/host changes.
        stubs = self.dir / "stubs.sh"
        stubs.write_text('''getent() { return 0; }
useradd() { :; }
install() { :; }
cd() { builtin cd "$MOCK_DIR"; }
runuser() { echo 'kilnctl 1.0'; return 19; }
''')
        r = self.script("start-test-container.sh", env={**os.environ, "BASH_ENV": str(stubs),
                        "MOCK_DIR": str(self.dir), "OWNER_UID": "1000", "OWNER_GID": "1000"})
        self.assertNotEqual(r.returncode, 0)
        self.assertIn("kilnctl --version failed", r.stderr)
        self.assertNotIn("RESULT: OK", r.stdout)

    def test_nexus_start_selects_variant_and_keeps_release_read_only(self):
        env = self.mock_docker()
        env["MOCK_SELFTEST"] = json.dumps(self.selftest_report("nexus", enabled=False))
        rel = self.release()
        (rel / "nexus/linux").mkdir(parents=True)
        r = self.script("start-test.sh", rel, "--distribution", "nexus", "--out", self.dir / "results", env=env)
        self.assertEqual(r.returncode, 0, r.stderr)
        calls = [json.loads(l) for l in self.calls.read_text().splitlines()]
        run = next(c for c in calls if c[0] == "run")
        self.assertIn("DISTRIBUTION=nexus", run)
        self.assertIn(f"{rel}:/r:ro", run)

    def test_clean_linux_start_checks_actual_report_against_release_environment(self):
        env = self.mock_docker()
        rel = self.release()
        (rel / "nexus/linux").mkdir(parents=True)
        cases = [("0", False, None, True), ("0", True, None, False),
                 ("1", True, None, True), (None, True, None, True),
                 ("1", False, None, False), (None, False, None, False),
                 ("false", False, None, False), ("", True, None, False),
                 ("1", True, ("clientId", "stale-public-registration"), False),
                 ("1", True, ("redirectUri", "http://127.0.0.1:8090/other"), False),
                 ("0", False, ("releaseBuild", False), False),
                 ("0", False, ("buildMarker", "stale"), False),
                 ("0", False, ("distribution", "other"), False),
                 ("0", False, ("kiln", "0.2.0-dev.99.1"), False),
                 ("0", False, ("ok", False), False),
                 ("0", False, ("checks", [{"name": "fixture", "ok": False, "detail": "failed"}]), False)]
        for distribution in ("direct", "nexus"):
            for i, (flag, enabled, change, ok) in enumerate(cases):
                with self.subTest(distribution=distribution, flag=flag, enabled=enabled, change=change):
                    report = self.selftest_report(distribution, enabled)
                    if change:
                        target = report["nexusOAuth"] if change[0] in ("clientId", "redirectUri") else report
                        target[change[0]] = change[1]
                    test_env = self.release_env(flag=flag, base=env)
                    test_env["MOCK_SELFTEST"] = json.dumps(report)
                    r = self.script("start-test.sh", rel, "--distribution", distribution,
                                    "--out", self.dir / f"results-{distribution}-{i}", env=test_env)
                    self.assertEqual(r.returncode == 0, ok, r.stdout + r.stderr)

    def test_clean_linux_start_requires_a_report_even_if_container_succeeds(self):
        env = self.mock_docker()
        env["MOCK_SELFTEST"] = ""
        rel = self.release()
        r = self.script("start-test.sh", rel, "--out", self.dir / "results", env=env)
        self.assertNotEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_start_knows_the_version_from_the_runtime_zip_or_is_told(self):
        env = self.release_env("0", base=self.mock_docker())
        rel = self.release()
        for i, (told, said, code) in enumerate([
                ((), VERSION, 0), ((), "0.2.0-dev.99.1", 1),
                (("--kiln-version", "0.2.0-dev.99.1"), "0.2.0-dev.99.1", 0), (("--kiln-version", "0.2.0-dev.99.1"), VERSION, 1)]):
            with self.subTest(told=told, said=said):
                env["MOCK_SELFTEST"] = json.dumps({**self.selftest_report("direct", enabled=False), "kiln": said})
                r = self.script("start-test.sh", rel, *told, "--out", self.dir / f"results-{i}", env=env)
                self.assertEqual(r.returncode, code, r.stdout + r.stderr)
        for zips in ((), (VERSION, "0.2.0-dev.99.1")):
            with self.subTest(zips=zips):
                for f in (rel / "runtime").iterdir(): f.unlink()
                for v in zips: (rel / f"runtime/kiln-runtime-{v}.zip").touch()
                r = self.script("start-test.sh", rel, "--out", self.dir / "none", env=env)
                self.assertEqual(r.returncode, 2, r.stdout + r.stderr)
                self.assertIn("--kiln-version", r.stderr)

    def cli_versions(self, kilnctl, code=0, kiln=f"kiln {VERSION}"):
        out = self.dir / "release"
        for d, name, says in [("runtime", "kilnctl", kilnctl), ("sdk", "kiln", kiln)]:
            p = out / d / name
            p.parent.mkdir(parents=True, exist_ok=True)
            p.write_text(f"#!/bin/sh\necho '{says}'\nexit {code}\n")
            p.chmod(0o755)
        return subprocess.run(["bash", "-c", 'set -euo pipefail; source "$1"; out=$2 version=$3; if check_cli_versions; then exit 0; else exit 1; fi',
                               "test", str(HERE / "checks.sh"), str(out), VERSION], capture_output=True).returncode

    def test_cli_nonzero_exit_cannot_be_hidden_by_expected_text(self):
        self.assertNotEqual(self.cli_versions(f"kilnctl {VERSION}", 19), 0)

    def test_kilnctl_must_say_this_releases_version(self):
        self.assertEqual(self.cli_versions(f"kilnctl {VERSION}"), 0)
        for other in ("kilnctl 0.2.0-dev", "kilnctl 0.2.0-dev.99.1", f"kilnctl {VERSION}.local", "kilnctl ", VERSION):
            with self.subTest(other=other):
                self.assertNotEqual(self.cli_versions(other), 0)

    def test_kiln_must_say_this_releases_version_too(self):
        for other in ("kiln 0.2.0-dev", "kiln 0.2.0-dev.99.1", "kiln ", VERSION):
            with self.subTest(other=other):
                self.assertNotEqual(self.cli_versions(f"kilnctl {VERSION}", kiln=other), 0)

    def signatures(self, setups=("windows", "nexus/windows"), runtime=("kiln/core/kiln-core.dll", "kiln/dotnet/hostfxr.dll"), broken=""):
        """check_authenticode with a 7z that unpacks a folder, Python as unzip, and an authenticode.sh that says what it was given."""
        shutil.rmtree(self.dir / "signed", ignore_errors=True)
        d, out = self.dir / "signed", self.dir / "signed/release"
        for f in ("ck", "bin", "release/runtime", "release/sdk"):
            (d / f).mkdir(parents=True)
        for f in setups:
            (out / f / "setup.exe").mkdir(parents=True)
            (out / f / "setup.exe/kiln-launcher.exe").touch()
        with zipfile.ZipFile(out / f"runtime/kiln-runtime-{VERSION}.zip", "w") as z:
            for name in runtime:
                z.writestr(name, "MZ")
        if broken == "runtime":
            (out / f"runtime/kiln-runtime-{VERSION}.zip").write_bytes(b"PK\x03\x04")
        elif broken.endswith("empty"):
            (out / broken.removesuffix(" empty") / "setup.exe/kiln-launcher.exe").unlink()
        seven = d / "bin/7z"
        seven.write_text(f'#!/bin/bash\n[[ -z "{broken}" || $4 != *"/release/{broken}/setup.exe" ]] || exit 2\ncp -r "$4/." "${{3#-o}}"\n')
        unzip = d / "bin/unzip"
        unzip.write_text('#!/bin/bash\n[[ "$1 $3" == "-q -d" ]] && exec python3 -I -m zipfile -e "$2" "$4"\n')
        verify = d / "authenticode.sh"
        verify.write_text('#!/bin/bash\nprintf "%s\\n" "$@"\n')
        for f in (seven, unzip, verify):
            f.chmod(0o755)
        script = ('set -euo pipefail; source "$1"; here=$2 ck=$2/ck out=$2/release version=$3 S=setup.exe setup=$4 nexus_setup=$5; '
                  'if check_authenticode; then exit 0; else exit 1; fi')
        return subprocess.run(["bash", "-c", script, "test", str(HERE / "checks.sh"), str(d), VERSION, *(
            "x" if f in setups else "" for f in ("windows", "nexus/windows"))], text=True, capture_output=True,
            env=dict(os.environ, PATH=f"{d / 'bin'}:{os.environ['PATH']}"))

    def test_every_program_of_ours_goes_to_the_signature_check(self):
        for setups in (("windows", "nexus/windows"), ("windows",), ()):
            with self.subTest(setups=setups):
                r = self.signatures(setups)
                self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
                self.assertEqual(r.stdout.count("/kiln-launcher.exe"), len(setups), r.stdout)
                self.assertEqual(r.stdout.count("/kiln-core.dll"), 1)
                self.assertNotIn("hostfxr", r.stdout)

    def test_what_cannot_be_unpacked_is_no_good_signature(self):
        for broken in ("windows", "nexus/windows", "windows empty", "nexus/windows empty", "runtime"):
            with self.subTest(broken=broken):
                r = self.signatures(broken=broken)
                self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        r = self.signatures(runtime=("kiln/dotnet/hostfxr.dll",))
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)



# A stand-in for dotnet in check_template's tests: `new install`, `new kiln-library` and `new kiln-mod -n NAME` (a csproj
# naming Kiln.Sdk/$FAKE_SDK_VERSION, NAMEMod.cs with OnLoad) and `build` (kiln.mod.json with "boot": true when the csproj
# has <KilnBoot>true</KilnBoot> and the source an OnBoot). FAKE_BOOT_BUILD=fail: a KilnBoot build fails (KILN034);
# FAKE_BOOT_BUILD=drop: it leaves "boot" out. Every call logs NUGET_PACKAGES.
FAKE_DOTNET = r"""#!/usr/bin/env python3
import os, pathlib, sys
a = sys.argv[1:]
with open(os.environ["FAKE_LOG"], "a") as log:
    log.write(" ".join(a[:2]) + " NUGET_PACKAGES=" + os.environ.get("NUGET_PACKAGES", "") + "\n")
if a[:2] == ["new", "install"]:
    sys.exit(0)
if a[:2] in (["new", "kiln-mod"], ["new", "kiln-library"]):
    name = a[a.index("-n") + 1]
    d = pathlib.Path(name)
    d.mkdir()
    (d / f"{name}.csproj").write_text(f'<Project Sdk="Kiln.Sdk/{os.environ["FAKE_SDK_VERSION"]}">\n  <PropertyGroup>\n'
                                      f'    <KilnModId>{name.lower()}</KilnModId>\n  </PropertyGroup>\n</Project>\n')
    (d / f"{name}Mod.cs").write_text("public sealed class M : Mod\n{\n    public override void OnLoad()\n    {\n    }\n}\n")
    sys.exit(0)
if a[:1] == ["build"]:
    proj = next(pathlib.Path(".").glob("*.csproj")).read_text()
    src = "".join(p.read_text() for p in pathlib.Path(".").glob("*.cs"))
    boot = "<KilnBoot>true</KilnBoot>" in proj and "override void OnBoot(BootContext boot)" in src
    mode = os.environ.get("FAKE_BOOT_BUILD", "")
    if boot and mode == "fail":
        print("error KILN034: 'M.OnBoot' never runs")
        sys.exit(1)
    if pathlib.Path.cwd().name == "CheckLibrary":
        assert "-t:KilnPack" in a
        packs = pathlib.Path(next(x.split("=", 1)[1] for x in a if x.startswith("-p:KilnPackageOutputPath=")))
        packs.mkdir(parents=True)
        obj = pathlib.Path("obj/Release/net10.0")
        obj.mkdir(parents=True)
        for artifact in (packs / "check-library-0.1.0.kiln", obj / "check-library.contract.json", obj / "check-library.api.md"):
            if artifact.name != mode:
                artifact.write_text("fixture")
    out = pathlib.Path("bin/Release/net10.0")
    out.mkdir(parents=True)
    (out / "kiln.mod.json").write_text('{"id": "m"' + (', "boot": true' if boot and mode != "drop" else "") + "}")
    sys.exit(0)
sys.exit("fake dotnet: unexpected " + " ".join(a))
"""


class TemplateCheckTests(unittest.TestCase):
    """check_template (checks.sh): the packed templates' mod and a KilnBoot mod with an OnBoot build; its package cache stays
    its own."""

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory(prefix="kiln-template-check-")
        self.addCleanup(self.tmp.cleanup)
        self.dir = Path(self.tmp.name)
        (self.dir / "bin").mkdir()
        fake = self.dir / "bin" / "dotnet"
        fake.write_text(FAKE_DOTNET)
        fake.chmod(0o755)
        sdk = self.dir / "out" / "sdk"
        sdk.mkdir(parents=True)
        package = sdk / "Kiln.Sdk.9.9.9-test.nupkg"
        with zipfile.ZipFile(package, "w") as archive:
            archive.writestr("Kiln.Sdk.nuspec", "<package><metadata><id>Kiln.Sdk</id>"
                             "<version>9.9.9-test</version></metadata></package>")
        (sdk / "Kiln.Api.9.9.9-test.nupkg").touch()
        self.examples = sdk / "kiln-library-examples-9.9.9.zip"
        subprocess.run([sys.executable, "-I", str(HERE.parents[1] / "mods/samples/Community/Local/export.py"),
                        str(package), str(self.examples)], check=True, capture_output=True)

    def run_check(self, mode=""):
        env = dict(os.environ, PATH=f"{self.dir / 'bin'}:{os.environ['PATH']}", FAKE_LOG=str(self.dir / "dotnet.log"),
                   FAKE_SDK_VERSION="9.9.9-test", FAKE_BOOT_BUILD=mode, NUGET_PACKAGES="/caller/packages")
        script = ('set -euo pipefail; source "$1"; ck=$2; out=$3; src=$4; version=9.9.9; sdk_version=9.9.9-test; '
                  'if check_template; then rc=0; else rc=1; fi; echo "after NUGET_PACKAGES=$NUGET_PACKAGES DOTNET_CLI_HOME=${DOTNET_CLI_HOME:-}"; exit $rc')
        r = subprocess.run(["bash", "-c", script, "test", str(HERE / "checks.sh"), str(self.dir / "ck"),
                            str(self.dir / "out"), str(HERE.parents[1])],
                           env=env, capture_output=True, text=True)
        log = (self.dir / "dotnet.log").read_text() if (self.dir / "dotnet.log").exists() else ""
        return r, log

    def test_the_boot_mod_is_built_with_KilnBoot_and_an_OnBoot(self):
        r, log = self.run_check()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("built (KilnBoot): BootCheck/bin/Release/net10.0/kiln.mod.json", r.stdout)
        proj = (self.dir / "ck" / "template" / "BootCheck" / "BootCheck.csproj").read_text()
        self.assertIn("<KilnBoot>true</KilnBoot>", proj)
        self.assertIn("<WarningsAsErrors>$(WarningsAsErrors);KILN035</WarningsAsErrors>", proj)
        src = (self.dir / "ck" / "template" / "BootCheck" / "BootCheckMod.cs").read_text()
        self.assertIn("override void OnBoot(BootContext boot)", src)
        self.assertIn("Config.Register<BootCheckSettings>().Value", src)
        # every dotnet call used the check's own cache; the caller's shell keeps its own
        self.assertIn("new kiln-library ", log)
        self.assertEqual(log.count("NUGET_PACKAGES="), 7, log)
        self.assertNotIn("NUGET_PACKAGES=/caller/packages", log)
        self.assertEqual(log.count(f"NUGET_PACKAGES={self.dir / 'ck' / 'template' / 'packages'}"), 7, log)
        self.assertIn("after NUGET_PACKAGES=/caller/packages DOTNET_CLI_HOME=\n", r.stdout)

    def test_a_library_without_a_package_contract_or_page_fails_the_check(self):
        for name in ("check-library-0.1.0.kiln", "check-library.contract.json", "check-library.api.md"):
            with self.subTest(artifact=name):
                r, _ = self.run_check(name)
                self.assertNotEqual(r.returncode, 0, r.stdout + r.stderr)
                self.assertIn("after NUGET_PACKAGES=/caller/packages DOTNET_CLI_HOME=\n", r.stdout)

    def test_the_shipped_examples_have_to_match_the_sdk(self):
        self.examples.write_bytes(b"other SDK")
        r, _ = self.run_check()
        self.assertNotEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("examples.zip", r.stdout + r.stderr)

    def test_a_KilnBoot_build_that_fails_fails_the_check_and_leaks_no_cache(self):
        r, _ = self.run_check("fail")
        self.assertNotEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("the boot mod (KilnBoot, OnBoot) did not build against the packed SDK", r.stdout)
        self.assertIn("after NUGET_PACKAGES=/caller/packages DOTNET_CLI_HOME=\n", r.stdout)

    def test_a_manifest_without_boot_fails_the_check(self):
        r, _ = self.run_check("drop")
        self.assertNotEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn('kiln.mod.json of the KilnBoot mod has no "boot": true', r.stdout + r.stderr)


class SourceArchiveTests(unittest.TestCase):
    """lib/sf-source.sh: the ShroudForge source archive is world-readable (0644) like the release's other downloads."""

    def test_the_archive_is_0644_whatever_the_umask(self):
        with tempfile.TemporaryDirectory(prefix="kiln-sf-source-") as tmp:
            repo = Path(tmp) / "fork"
            repo.mkdir()
            git = ["git", "-C", str(repo), "-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false"]
            subprocess.run(git + ["init", "-q"], check=True)
            (repo / "a.txt").write_text("a\n")
            subprocess.run(git + ["add", "a.txt"], check=True)
            subprocess.run(git + ["commit", "-qm", "a"], check=True)
            commit = subprocess.run(git + ["rev-parse", "HEAD"], check=True, capture_output=True, text=True).stdout.strip()
            out = Path(tmp) / "source" / f"shroudforge-kiln-{commit[:12]}-src.tar.gz"
            r = subprocess.run(["bash", "-c", 'umask 077; exec "$@"', "sf", str(HERE / "lib" / "sf-source.sh"), str(repo), commit, str(out)],
                               capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            self.assertEqual(out.stat().st_mode & 0o777, 0o644)
            with tarfile.open(out) as t:
                self.assertIn(f"shroudforge-kiln-{commit[:12]}/a.txt", t.getnames())

    def test_check_wants_every_pinned_commit_and_writes_nothing(self):
        with tempfile.TemporaryDirectory(prefix="kiln-sf-check-") as tmp:
            root = Path(tmp)
            git = ["git", "-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false", "-c", "protocol.file.allow=always"]
            def run(repo, *args):
                return subprocess.run([*git, "-C", str(repo), *args], check=True, capture_output=True, text=True).stdout.strip()
            def check(checkout, commit):
                scratch = root / "scratch"
                scratch.mkdir(exist_ok=True)
                r = subprocess.run(["bash", str(HERE / "lib" / "sf-source.sh"), "--check", str(checkout), commit], cwd=root,
                                   env={**os.environ, "TMPDIR": str(scratch)}, capture_output=True, text=True)
                self.assertEqual(list(scratch.iterdir()), [])
                self.assertNotIn("Traceback", r.stderr)
                return r
            for name in ("inner", "fork"):
                (root / name).mkdir()
                run(root / name, "init", "-q")
                (root / name / "a.txt").write_text("a\n")
                run(root / name, "add", "a.txt")
                run(root / name, "commit", "-qm", "a")
            run(root / "fork", "submodule", "add", "-q", str(root / "inner"), "deps/inner")
            run(root / "fork", "commit", "-qm", "inner")
            commit = run(root / "fork", "rev-parse", "HEAD")
            before = sorted(root.iterdir())
            r = check(root / "fork", commit)
            self.assertEqual(r.returncode, 0, r.stderr)
            self.assertIn("its 1 submodules are here", r.stdout)
            self.assertEqual(sorted(p for p in root.iterdir() if p.name != "scratch"), before)
            # a new worktree: the fork's folder is there, empty, inside another repository
            outer = root / "outer"
            (outer / "third_party" / "shroudforge").mkdir(parents=True)
            run(outer, "init", "-q")
            r = check(outer / "third_party" / "shroudforge", commit)
            self.assertNotEqual(r.returncode, 0)
            self.assertIn("uninitialized submodule", r.stderr)
            # the fork cloned without its own submodules, and one that lacks the pin
            run(root, "clone", "-q", str(root / "fork"), str(root / "clone"))
            r = check(root / "clone", commit)
            self.assertNotEqual(r.returncode, 0)
            self.assertIn("uninitialized submodule: " + str(root / "clone" / "deps/inner"), r.stderr)
            self.assertNotEqual(check(root / "fork", "0" * 39 + "1").returncode, 0)

if __name__ == "__main__":
    unittest.main()
