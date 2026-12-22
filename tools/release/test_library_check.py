#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Offline regression tests for Kiln.LibraryCheck companion packaging and release integration.

  python3 -I tools/release/test_library_check.py

Exercises tools/package/library_check.py (finalize, check, determinism, binary/glibc/deps/mode/symlink
and archive checks), release.sh/checks.sh/github-draft.sh/nexus.py/README.txt wiring, without running
any release build, network call or signing step.
"""
import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
import re
import stat
import struct
import subprocess
import tempfile
import unittest
from unittest.mock import patch
import zipfile

HERE = Path(__file__).resolve().parent
REPO = HERE.parent.parent


def load_module(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


lc = load_module("kiln_library_check", REPO / "tools" / "package" / "library_check.py")
nexus = load_module("kiln_nexus_lc", HERE / "nexus.py")
release = load_module("kiln_release_lc", HERE / "lib" / "release.py")


def fake_elf_x64():
    buf = bytearray(64)
    buf[0:4] = b"\x7fELF"
    buf[4] = 2  # 64-bit
    buf[5] = 1  # little-endian
    buf[6] = 1
    struct.pack_into("<H", buf, 16, 3)   # ET_DYN (PIE)
    struct.pack_into("<H", buf, 18, 62)  # EM_X86_64
    return bytes(buf)


def fake_pe64_exe(is_dll=False):
    e_lfanew = 0x80
    buf = bytearray(0x200)
    buf[0:2] = b"MZ"
    struct.pack_into("<I", buf, 0x3C, e_lfanew)
    buf[e_lfanew : e_lfanew + 4] = b"PE\0\0"
    chars = 0x0002 | (0x2000 if is_dll else 0)
    struct.pack_into("<HHIIIHH", buf, e_lfanew + 4, 0x8664, 1, 0, 0, 0, 0xF0, chars)
    struct.pack_into("<H", buf, e_lfanew + 24, 0x20B)  # PE32+
    return bytes(buf)


def populate_checker_dir(checker_dir: Path, platforms=("linux-x86_64", "windows-x86_64"), deps_target=".NETCoreApp,Version=v10.0", *, include_hooks=True):
    checker_dir.mkdir(parents=True, exist_ok=True)
    runtime_dlls = ["Kiln.LibraryCheck.dll", "Kiln.Host.dll", "Kiln.Api.dll", "Kiln.Blocks.dll", "Kiln.Testing.dll"]
    if include_hooks:
        runtime_dlls.append("Kiln.Hooks.dll")
    for dll in runtime_dlls:
        (checker_dir / dll).write_bytes(b"MZ" + dll.encode("ascii") + b"\0" * 64)
    (checker_dir / "Kiln.Libraries.json").write_text('{"binding":"csharp/1/1/0.2.63"}\n', encoding="utf-8")
    deps = {
        "runtimeTarget": {"name": deps_target, "signature": ""},
        "targets": {
            deps_target: {
                "Kiln.LibraryCheck/0.2.0-dev": {
                    "runtime": {dll: {} for dll in runtime_dlls}
                }
            }
        },
    }
    (checker_dir / "Kiln.LibraryCheck.deps.json").write_text(json.dumps(deps, indent=2) + "\n", encoding="utf-8")
    (checker_dir / "Kiln.LibraryCheck.runtimeconfig.json").write_text(
        json.dumps({"runtimeOptions": {"tfm": "net10.0"}}) + "\n", encoding="utf-8"
    )
    if "linux-x86_64" in platforms:
        p = checker_dir / "Kiln.LibraryCheck"
        p.write_bytes(fake_elf_x64())
        os.chmod(p, 0o755)
    if "windows-x86_64" in platforms:
        p = checker_dir / "Kiln.LibraryCheck.exe"
        p.write_bytes(fake_pe64_exe())
        os.chmod(p, 0o644)


class LibraryCheckPackagingTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory(prefix="kiln-lc-test-")
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)
        self.sdk = self.root / "sdk"
        self.checker = self.sdk / "library-check"

    def test_resuming_sdk_rebuilds_its_own_scratch_checker(self):
        # Exercise just the SDK stage with local stand-ins for the builders.
        # A stale stamp can exist even after a clean build, with no
        # interruption marker to trigger the general recovery cleanup.
        release = (REPO / "tools/release/release.sh").read_text()
        stage = "sdk_and_vsix() {" + release.split("sdk_and_vsix() {", 1)[1].split("\n}", 1)[0] + "\n}"
        script = stage + r"""
set -eu
src=$1 work=$1 KILN_OUT=$1/out skip_windows=1 version=0.2.0-dev.fixture
mkdir -p "$src/tools/vscode" "$KILN_OUT/library-check" "$KILN_OUT/library-check-dotnet"
touch "$KILN_OUT/retain" "$KILN_OUT/library-check/stale" "$KILN_OUT/library-check-dotnet/stale"
step() { :; }
quiet() {
    if [[ $2 == */library-check.sh ]]; then
        [[ $3 == build && $4 == "$KILN_OUT/library-check" && ! -e $4 && ! -e "$KILN_OUT/library-check-dotnet" ]]
        mkdir "$4"
        touch "$4/new"
    fi
}
stage_done() { [[ $1 == sdk && -f "$KILN_OUT/library-check/new" && -f "$KILN_OUT/retain" ]]; }
sdk_and_vsix
sdk_and_vsix
"""
        result = subprocess.run(["bash", "-c", script, "sdk-stage", str(self.root)],
                                text=True, capture_output=True)
        self.assertEqual(result.returncode, 0, result.stderr)

    def test_shell_staging_returns_success_and_never_replaces_existing_files(self):
        # Stub only publish. Exercise the shell's real cleanup path after its
        # last successful move. The paired CLI fixture uses the real publisher.
        dotnet = self.root / "dotnet"
        dotnet.write_text("""#!/usr/bin/env bash
set -eu
while [[ $1 != -o ]]; do shift; done
mkdir -p "$2"
printf 'publish' > "$2/Kiln.LibraryCheck"
""")
        dotnet.chmod(0o755)
        env = dict(os.environ, PATH=str(self.root) + os.pathsep + os.environ["PATH"], TMPDIR=str(self.root))
        command = ["bash", str(REPO / "tools/package/library-check.sh"), "build", str(self.checker),
                   "--skip-windows", "--version", "0.2.0-dev.fixture"]
        completed = subprocess.run(command, env=env, text=True, capture_output=True)
        self.assertEqual(completed.returncode, 0, completed.stderr)
        self.assertEqual((self.checker / "Kiln.LibraryCheck").read_text(), "publish")
        self.assertEqual(set(self.root.iterdir()), {self.sdk, dotnet})
        keep = self.checker / "keep.txt"
        keep.write_text("previous")
        self.assertNotEqual(subprocess.run(command, env=env, capture_output=True).returncode, 0)
        self.assertEqual(keep.read_text(), "previous")

        dotnet.write_text("#!/bin/sh\nexit 71\n")
        command[3] = str(self.sdk / "not-published")
        failed = subprocess.run(command, env=env, text=True, capture_output=True)
        self.assertEqual(failed.returncode, 71, failed.stderr)
        self.assertEqual(set(self.root.iterdir()), {self.sdk, dotnet})
        self.assertEqual(set(self.sdk.iterdir()), {self.checker})

    def run_lc(self, *args, mock_objdump=True):
        if mock_objdump:
            fake_out = subprocess.CompletedProcess(["objdump"], 0, b"Version References:\n  0x0 0x0 1 GLIBC_2.16\n", b"")
            with patch.object(lc.shutil, "which", return_value="/usr/bin/objdump"), \
                 patch.object(lc.subprocess, "run", return_value=fake_out):
                return lc.main(list(args))
        return lc.main(list(args))

    def test_finalize_and_check_produce_deterministic_cross_platform_companion_and_zip(self):
        populate_checker_dir(self.checker)
        v = "0.2.0-dev.33.6"
        rc = self.run_lc("finalize", "--repo", str(REPO), "--sdk", str(self.sdk), "--version", v, "--epoch", "1797350400")
        self.assertEqual(rc, 0)
        zip_path = self.sdk / f"kiln-library-check-{v}.zip"
        self.assertTrue(zip_path.is_file())
        first_bytes = zip_path.read_bytes()

        manifest = json.loads((self.checker / "manifest.json").read_text(encoding="utf-8"))
        self.assertEqual(manifest["format"], 1)
        self.assertEqual(manifest["tool"], "Kiln.LibraryCheck")
        self.assertEqual(manifest["kiln"], v)
        self.assertEqual(manifest["api"], lc.read_repo_contract(REPO)[0])
        self.assertEqual(manifest["bindingPin"], "csharp/1/1/0.2.63")
        self.assertEqual(manifest["platforms"], {
            "linux-x86_64": "Kiln.LibraryCheck",
            "windows-x86_64": "Kiln.LibraryCheck.exe",
        })
        self.assertIn("Kiln.Blocks.dll", manifest["files"])
        self.assertIn("Kiln.Hooks.dll", manifest["files"])
        self.assertIn("Kiln.LibraryCheck", manifest["files"])
        self.assertIn("Kiln.LibraryCheck.exe", manifest["files"])

        # Re-running finalize produces byte-identical zip
        rc = self.run_lc("finalize", "--repo", str(REPO), "--sdk", str(self.sdk), "--version", v, "--epoch", "1797350400")
        self.assertEqual(rc, 0)
        self.assertEqual(zip_path.read_bytes(), first_bytes)

        # Audit passes and verifies mode bits in zip
        self.assertEqual(self.run_lc("check", "--repo", str(REPO), "--sdk", str(self.sdk), "--version", v), 0)
        with zipfile.ZipFile(zip_path) as z:
            lin = z.getinfo("library-check/Kiln.LibraryCheck")
            win = z.getinfo("library-check/Kiln.LibraryCheck.exe")
            self.assertEqual((lin.external_attr >> 16) & 0o777, 0o755)
            self.assertEqual((win.external_attr >> 16) & 0o777, 0o644)

    def test_check_refuses_tampered_missing_extra_mismatched_and_zip_drift(self):
        v = "0.2.0-dev.33.6"
        populate_checker_dir(self.checker)
        self.assertEqual(self.run_lc("finalize", "--repo", str(REPO), "--sdk", str(self.sdk), "--version", v), 0)
        zip_path = self.sdk / f"kiln-library-check-{v}.zip"

        # Wrong expected version
        self.assertEqual(self.run_lc("check", "--repo", str(REPO), "--sdk", str(self.sdk), "--version", "0.2.0-dev.33.5"), 1)

        # Tampered DLL on disk
        orig_blocks = (self.checker / "Kiln.Blocks.dll").read_bytes()
        (self.checker / "Kiln.Blocks.dll").write_bytes(orig_blocks + b"X")
        self.assertEqual(self.run_lc("check", "--repo", str(REPO), "--sdk", str(self.sdk), "--version", v), 1)
        (self.checker / "Kiln.Blocks.dll").write_bytes(orig_blocks)

        # Extra unlisted file
        (self.checker / "Unexpected.dll").write_bytes(b"extra")
        self.assertEqual(self.run_lc("check", "--repo", str(REPO), "--sdk", str(self.sdk), "--version", v), 1)
        (self.checker / "Unexpected.dll").unlink()

        # Zip drift (missing executable bit on Linux apphost inside zip)
        good_zip = zip_path.read_bytes()
        with zipfile.ZipFile(io.BytesIO(good_zip)) as zin, zipfile.ZipFile(zip_path, "w") as zout:
            for info in zin.infolist():
                data = zin.read(info)
                copy = zipfile.ZipInfo(info.filename, date_time=info.date_time)
                copy.external_attr = (0o100644 << 16)
                zout.writestr(copy, data)
        self.assertEqual(self.run_lc("check", "--repo", str(REPO), "--sdk", str(self.sdk), "--version", v), 1)
        zip_path.write_bytes(good_zip)
        self.assertEqual(self.run_lc("check", "--repo", str(REPO), "--sdk", str(self.sdk), "--version", v), 0)

    def test_finalize_refuses_bad_glibc_dll_as_exe_pdb_nested_zip_rid_deps_and_symlinks(self):
        v = "0.2.0-dev.33.6"

        # GLIBC > 2.35 refused
        populate_checker_dir(self.checker)
        bad_glibc = subprocess.CompletedProcess(["objdump"], 0, b"Version References:\n  0x0 0x0 1 GLIBC_2.38\n", b"")
        with patch.object(lc.shutil, "which", return_value="/usr/bin/objdump"), \
             patch.object(lc.subprocess, "run", return_value=bad_glibc):
            self.assertEqual(lc.main(["finalize", "--repo", str(REPO), "--sdk", str(self.sdk), "--version", v]), 1)

        # Windows DLL masquerading as Kiln.LibraryCheck.exe refused
        (self.checker / "Kiln.LibraryCheck.exe").write_bytes(fake_pe64_exe(is_dll=True))
        self.assertEqual(self.run_lc("finalize", "--repo", str(REPO), "--sdk", str(self.sdk), "--version", v), 1)
        (self.checker / "Kiln.LibraryCheck.exe").write_bytes(fake_pe64_exe(is_dll=False))

        # PDB refused
        (self.checker / "Kiln.Host.pdb").write_bytes(b"pdb")
        self.assertEqual(self.run_lc("finalize", "--repo", str(REPO), "--sdk", str(self.sdk), "--version", v), 1)
        (self.checker / "Kiln.Host.pdb").unlink()

        # Nested zip refused
        buf = io.BytesIO()
        with zipfile.ZipFile(buf, "w") as z:
            z.writestr("a.txt", b"a")
        (self.checker / "payload.dat").write_bytes(buf.getvalue())
        self.assertEqual(self.run_lc("finalize", "--repo", str(REPO), "--sdk", str(self.sdk), "--version", v), 1)
        (self.checker / "payload.dat").unlink()

        # Symlink refused
        target = self.root / "outside.dll"
        target.write_bytes(b"outside")
        (self.checker / "link.dll").symlink_to(target)
        self.assertEqual(self.run_lc("finalize", "--repo", str(REPO), "--sdk", str(self.sdk), "--version", v), 1)
        (self.checker / "link.dll").unlink()

        # Missing Kiln.Blocks.dll refused
        (self.checker / "Kiln.Blocks.dll").unlink()
        self.assertEqual(self.run_lc("finalize", "--repo", str(REPO), "--sdk", str(self.sdk), "--version", v), 1)

        # RID-specific deps.json refused
        sdk2 = self.root / "sdk2"
        populate_checker_dir(sdk2 / "library-check", deps_target=".NETCoreApp,Version=v10.0/linux-x64")
        self.assertEqual(self.run_lc("finalize", "--repo", str(REPO), "--sdk", str(sdk2), "--version", v), 1)

    def test_runtime_api_uses_the_loaders_numeric_grammar(self):
        for text in ("1.0.1\u0662", "1.2147483648.0", "1.0.2147483648", "1.0." + "9" * 5000):
            with self.subTest(text=text[:24]), self.assertRaises(lc.Fail):
                lc.validate_runtime_api(text, "test")
        self.assertEqual(lc.validate_runtime_api("1.0.2147483647", "test"), "1.0.2147483647")

    def test_a_duplicate_binding_cannot_attest_the_checker_payload(self):
        populate_checker_dir(self.checker)
        marker = self.checker / "Kiln.Libraries.json"
        marker.write_text('{"binding":"old","binding":"csharp/1/1/0.2.63"}', encoding="utf-8")
        self.assertEqual(self.run_lc("finalize", "--repo", str(REPO), "--sdk", str(self.sdk), "--version", "1.0.0"), 1)

    def test_newer_runtime_api_preserves_binding_pin_and_rejects_mismatches_and_floor_violations(self):
        v = "0.2.0-dev.34.0"

        def fake_repo(name, api, binding="csharp/1/1/0.2.63"):
            repo = self.root / name
            (repo / "managed" / "Kiln.Api").mkdir(parents=True, exist_ok=True)
            (repo / "managed" / "Kiln.Host").mkdir(parents=True, exist_ok=True)
            (repo / "managed" / "Kiln.Api" / "Mods.cs").write_text(
                f'namespace Kiln; public static class Mods {{ public const string ApiVersion = "{api}"; }}\n',
                encoding="utf-8",
            )
            (repo / "managed" / "Kiln.Host" / "Kiln.Libraries.json").write_text(
                json.dumps({"binding": binding}) + "\n", encoding="utf-8"
            )
            return repo

        repo64 = fake_repo("repo-64", "0.2.64")
        # A stale payload may still have a self-consistent deps file. 0.2.64 ships
        # support for providers that reference the host's installed Kiln.Hooks.
        previous = self.root / "sdk-63"
        populate_checker_dir(previous / "library-check", include_hooks=False)
        repo63 = fake_repo("repo-63", "0.2.63")
        self.assertEqual(self.run_lc("finalize", "--repo", str(repo63), "--sdk", str(previous), "--version", v), 0)
        self.assertEqual(self.run_lc("finalize", "--repo", str(repo64), "--sdk", str(previous), "--version", v), 1)
        sdk64 = self.root / "sdk-64"
        populate_checker_dir(sdk64 / "library-check")
        self.assertEqual(self.run_lc("finalize", "--repo", str(repo64), "--sdk", str(sdk64), "--version", v), 0)
        manifest = json.loads((sdk64 / "library-check" / "manifest.json").read_text(encoding="utf-8"))
        self.assertEqual(manifest["api"], "0.2.64")
        self.assertEqual(manifest["bindingPin"], "csharp/1/1/0.2.63")
        self.assertEqual(self.run_lc("check", "--repo", str(repo64), "--sdk", str(sdk64), "--version", v), 0)

        # Exact API mismatch rejected (0.2.64 companion checked against 0.2.63 or 0.2.65 repo)
        for other_api in ("0.2.63", "0.2.65"):
            other_repo = fake_repo(f"repo-{other_api}", other_api)
            self.assertEqual(self.run_lc("check", "--repo", str(other_repo), "--sdk", str(sdk64), "--version", v), 1)

        # Kiln 1.x keeps binding 1 with the same pin: a bare 1.x.y API finalizes and checks, still with
        # Kiln.Hooks.dll and the exact API and pin. The 0.2.63 pin names the binding, not the running API.
        for good_api in ("1.0.0", "1.4.2"):
            repo1 = fake_repo(f"repo-{good_api}", good_api)
            self.assertEqual(self.run_lc("finalize", "--repo", str(repo1), "--sdk", str(previous), "--version", good_api), 1)
            sdk1 = self.root / f"sdk-{good_api}"
            populate_checker_dir(sdk1 / "library-check")
            self.assertEqual(self.run_lc("finalize", "--repo", str(repo1), "--sdk", str(sdk1), "--version", good_api), 0)
            manifest1 = json.loads((sdk1 / "library-check" / "manifest.json").read_text(encoding="utf-8"))
            self.assertEqual((manifest1["api"], manifest1["bindingPin"]), (good_api, "csharp/1/1/0.2.63"))
            self.assertEqual(self.run_lc("check", "--repo", str(repo1), "--sdk", str(sdk1), "--version", good_api), 0)
            self.assertEqual(self.run_lc("check", "--repo", str(repo64), "--sdk", str(sdk1), "--version", good_api), 1)
        pin1 = fake_repo("repo-1-pin", "1.0.0", binding="csharp/1/1/1.0.0")
        pin1_sdk = self.root / "sdk-1-pin"
        populate_checker_dir(pin1_sdk / "library-check")
        self.assertEqual(self.run_lc("finalize", "--repo", str(pin1), "--sdk", str(pin1_sdk), "--version", "1.0.0"), 1)

        # Floor, prerelease, build, partial and later-major violations rejected
        for bad_api in ("0.2.62", "0.2.63-libraries.1", "0.2.64-rc.1", "1.0.0-rc.1", "1.0.0+build.7", "1.0", "01.0.0", "2.0.0"):
            bad_repo = fake_repo(f"repo-bad-{bad_api}", bad_api)
            bad_sdk = self.root / f"sdk-bad-{bad_api}"
            populate_checker_dir(bad_sdk / "library-check")
            self.assertEqual(self.run_lc("finalize", "--repo", str(bad_repo), "--sdk", str(bad_sdk), "--version", v), 1)

        # Changed binding pin rejected
        bad_pin_repo = fake_repo("repo-bad-pin", "0.2.64", binding="csharp/1/1/0.2.64")
        bad_pin_sdk = self.root / "sdk-bad-pin"
        populate_checker_dir(bad_pin_sdk / "library-check")
        self.assertEqual(self.run_lc("finalize", "--repo", str(bad_pin_repo), "--sdk", str(bad_pin_sdk), "--version", v), 1)


class ReleaseIntegrationTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory(prefix="kiln-lc-rel-")
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)

    def make_release_dir(self, version="0.2.0-dev.33.6", *, include_checker_dir=True, include_checker_zip=True):
        rel = self.root / f"rel-{version}"
        for sub in ("linux", "windows", "runtime", "sdk", "samples", "source", "updates/github", "nexus/linux", "nexus/windows"):
            (rel / sub).mkdir(parents=True, exist_ok=True)
        commit = subprocess.run(["git", "-C", str(REPO), "rev-parse", "--short=7", "HEAD"], check=True, capture_output=True, text=True).stdout.strip()
        (rel / "README.txt").write_text(f"Built 2026-12-15 from commit {commit} (dev channel).\n", encoding="utf-8")
        (rel / "RELEASE-NOTES.md").write_text(f"# Kiln {version}\n", encoding="utf-8")
        (rel / "THIRD-PARTY-NOTICES.txt").write_text("notices\n", encoding="utf-8")
        (rel / "nexus" / "README.txt").write_text("nexus readme\n", encoding="utf-8")
        (rel / "updates" / "github" / "latest.json").write_text(json.dumps({"version": version}) + "\n", encoding="utf-8")
        (rel / "linux" / f"kiln-launcher_{version}_amd64.AppImage").write_bytes(b"appimage")
        (rel / "windows" / f"kiln-launcher_{version}_x64-setup.exe").write_bytes(b"setup")
        (rel / "runtime" / f"kiln-runtime-{version}.zip").write_bytes(b"PK\x05\x06" + b"\0" * 18)
        (rel / "runtime" / f"kiln-runtime-{version}.tar.zst").write_bytes(b"\x28\xb5\x2f\xfd")
        (rel / "runtime" / "INSTALL-RUNTIME.txt").write_text("install\n", encoding="utf-8")
        (rel / "runtime" / "kilnctl").write_bytes(b"kilnctl")
        (rel / "runtime" / "kilnctl.exe").write_bytes(b"kilnctl.exe")
        (rel / "sdk" / "kiln").write_bytes(b"kiln")
        (rel / "sdk" / "kiln.exe").write_bytes(b"kiln.exe")
        with zipfile.ZipFile(rel / "sdk" / f"kiln-library-examples-{version}.zip", "x") as examples:
            examples.writestr("examples/README.md", "Editable source")
        (rel / "sdk" / f"Kiln.Sdk.{version}.nupkg").write_bytes(b"PK\x05\x06" + b"\0" * 18)
        (rel / "sdk" / "kiln-vscode-0.1.0.vsix").write_bytes(b"PK\x05\x06" + b"\0" * 18)
        (rel / "samples" / "hello-1.0.0.zip").write_bytes(b"PK\x05\x06" + b"\0" * 18)
        (rel / "source" / f"kiln-{version}-src.tar.gz").write_bytes(b"src")
        if include_checker_dir or include_checker_zip:
            populate_checker_dir(rel / "sdk" / "library-check")
            fake_out = subprocess.CompletedProcess(["objdump"], 0, b"Version References:\n  0x0 0x0 1 GLIBC_2.16\n", b"")
            with patch.object(lc.shutil, "which", return_value="/usr/bin/objdump"), \
                 patch.object(lc.subprocess, "run", return_value=fake_out):
                rc = lc.main(["finalize", "--repo", str(REPO), "--sdk", str(rel / "sdk"), "--version", version])
            self.assertEqual(rc, 0)
            if not include_checker_dir:
                for p in sorted((rel / "sdk" / "library-check").iterdir()):
                    p.unlink()
                (rel / "sdk" / "library-check").rmdir()
            if not include_checker_zip:
                (rel / "sdk" / f"kiln-library-check-{version}.zip").unlink()
        release.cmd_sums(type("A", (), {"dir": str(rel), "check": False})())
        return rel

    def test_nexus_sdk_carries_unpacked_library_check_with_exec_bit_and_refuses_orphan_zip(self):
        v = "0.2.0-dev.33.6"
        rel = self.make_release_dir(v)
        out_zip = nexus.make_zip(str(rel), "sdk", v, str(self.root))
        nexus.refuse_nested_archives(out_zip)
        with zipfile.ZipFile(out_zip) as z:
            names = set(z.namelist())
            self.assertIn("kiln", names)
            self.assertIn("kiln.exe", names)
            self.assertIn("library-check/manifest.json", names)
            self.assertIn("library-check/Kiln.LibraryCheck", names)
            self.assertIn("library-check/Kiln.LibraryCheck.exe", names)
            self.assertIn("library-check/Kiln.Blocks.dll", names)
            self.assertIn("library-check/Kiln.Hooks.dll", names)
            self.assertNotIn(f"kiln-library-check-{v}.zip", names)
            self.assertNotIn(f"kiln-library-examples-{v}.zip", names)
            lin_mode = (z.getinfo("library-check/Kiln.LibraryCheck").external_attr >> 16) & 0o777
            win_mode = (z.getinfo("library-check/Kiln.LibraryCheck.exe").external_attr >> 16) & 0o777
            self.assertEqual(lin_mode, 0o755)
            self.assertEqual(win_mode, 0o644)

        orphan = self.make_release_dir("0.2.0-dev.33.7", include_checker_dir=False, include_checker_zip=True)
        with self.assertRaises(nexus.Fail) as err:
            nexus.make_zip(str(orphan), "sdk", "0.2.0-dev.33.7", str(self.root))
        self.assertIn("library-check/manifest.json", str(err.exception))

    def test_github_draft_stages_standalone_clis_and_library_check_companion_zip(self):
        v = "0.2.0-dev.33.6"
        rel = self.make_release_dir(v)
        r = subprocess.run(
            ["bash", str(HERE / "github-draft.sh"), str(rel), "--dry-run"],
            capture_output=True, text=True, timeout=60,
        )
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        staged = Path(str(rel) + ".github")
        names = {p.name for p in staged.iterdir()}
        self.assertIn(f"kiln-{v}-linux-x86_64", names)
        self.assertIn(f"kiln-{v}-windows-x86_64.exe", names)
        self.assertIn(f"kiln-library-check-{v}.zip", names)
        self.assertIn(f"kiln-library-examples-{v}.zip", names)
        self.assertIn("SHA256SUMS", names)
        check = subprocess.run(["sha256sum", "-c", "SHA256SUMS"], cwd=staged, capture_output=True, text=True)
        self.assertEqual(check.returncode, 0, check.stdout + check.stderr)

    def test_release_scripts_and_readme_wire_library_check_and_preserve_launcher_only_strip(self):
        release_sh = (HERE / "release.sh").read_text(encoding="utf-8")
        checks_sh = (HERE / "checks.sh").read_text(encoding="utf-8")
        readme_tpl = (HERE / "templates" / "README.txt").read_text(encoding="utf-8")

        self.assertIn('"$src/tools/package/library-check.sh" build "$KILN_OUT/library-check"', release_sh)
        self.assertIn('"$KILN_OUT/library-check"', release_sh)
        self.assertIn('"$src/tools/package/library-check.sh" finalize "$out/sdk" "$version"', release_sh)
        self.assertIn('"$src/mods/samples/Community/Local/export.py"', release_sh)
        self.assertIn('cmp "$d/examples.zip" "$out/sdk/kiln-library-examples-$version.zip"', checks_sh)
        self.assertIn('dotnet new kiln-library -n CheckLibrary', checks_sh)
        self.assertIn("check_library_check", checks_sh)
        self.assertIn('"$out/sdk/kiln" library checker --verify-bundle', checks_sh)
        self.assertIn('$out/sdk/library-check', checks_sh)
        self.assertIn("sdk/library-check/", readme_tpl)
        self.assertIn("kiln-library-check-@VERSION@.zip", readme_tpl)

        # Verify release.sh's --launcher-only README Mod authors replacement still matches cleanly
        t2 = re.sub(
            r"Mod authors:\n(?:  sdk/.*\n|  samples/.*\n)+",
            "Mod authors:\n  This quick fix ships the launcher and the runtime only: keep the SDK of the release before it\n",
            readme_tpl,
        )
        self.assertNotEqual(t2, readme_tpl)
        self.assertNotIn("kiln-library-check", t2)


if __name__ == "__main__":
    unittest.main()
