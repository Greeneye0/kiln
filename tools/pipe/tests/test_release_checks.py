# SPDX-License-Identifier: MIT
"""The checks on the finished files (pipeline/run/check-*.sh) against a small made-up release folder, with one fault planted per check."""
import gzip
import hashlib
import io
import json
import lzma
import os
import re
import shutil
import subprocess
import tarfile
import tempfile
import tomllib
import unittest
import zipfile

from tests.made_up import PIPE, MadeUp

KILN = os.path.dirname(os.path.dirname(PIPE))
V = "1.2.3-dev.4"
KILNCTL = f'''#!/bin/sh
[ "$1" = --version ] && {{ echo "kilnctl {V}"; exit; }}
[ "$1 $2" = "bundle verify" ] || exit 9
exec python3 -c 'import hashlib, sys, zipfile
z = zipfile.ZipFile(sys.argv[1])
for name, h in (l.split() for l in z.read("manifest").decode().splitlines()):
    if hashlib.sha256(z.read(name)).hexdigest() != h: sys.exit(name + ": not what the manifest says")' "$3"
'''


def deb(path, version, program, more=()):
    def tar(files):
        out = io.BytesIO()
        with tarfile.open(fileobj=out, mode="w:gz") as t:
            for name, data in files:
                m = tarfile.TarInfo(name)
                m.size, m.mode = len(data), 0o755
                t.addfile(m, io.BytesIO(data))
        return out.getvalue()
    control = f"Package: kiln-launcher\nVersion: {version}\nArchitecture: amd64\nDescription: made up\n".encode()
    with open(path, "wb") as f:
        f.write(b"!<arch>\n")
        for name, data in (("debian-binary", b"2.0\n"), ("control.tar.gz", tar([("./control", control)])), ("data.tar.gz", tar([("./usr/bin/kiln-launcher", program), *more]))):
            f.write(f"{name:<16}{0:<12}{0:<6}{0:<6}{100644:<8}{len(data):<10}`\n".encode() + data + b"\n" * (len(data) % 2))


class TheFiveChecks(MadeUp):
    ALL = {"check-sums", "check-deb-direct", "check-bundle", "check-cli", f"check-glibc/linux/kiln-launcher_{V}_amd64.deb", "check-glibc-rest"}

    @classmethod
    def setUpClass(cls):
        cls.shared = tempfile.TemporaryDirectory(prefix="pipe-test-")
        cls.addClassCleanup(cls.shared.cleanup)
        src, exe = f"{cls.shared.name}/x.cpp", f"{cls.shared.name}/x"
        with open(src, "w", encoding="ascii") as f:
            f.write('#include <cstdio>\nint main() { puts("x"); }\n')
        subprocess.run(["g++", src, "-o", exe], check=True)
        with open(exe, "rb") as f:
            cls.program = f.read()
        cls.newer = cls.program.replace(b"GLIBC_2.34", b"GLIBC_2.64")  # the same program, as if built where glibc is newer
        assert cls.newer != cls.program, "the compiler's programs do not name GLIBC_2.34 here"

    def setUp(self):
        super().setUp()
        with open(f"{KILN}/pipeline/steps.toml", "rb") as f:
            doc = tomllib.load(f)
        with open(f"{KILN}/pipeline/checks/release.toml", "rb") as f:
            asked = tomllib.load(f)["target"]["release-checks"]
        wanted = {n: doc["step"][n] for n in asked["steps"] if n in {s.split("/")[0] for s in self.ALL}}
        lines = ["schema = 1", "[settings]", 'unnamed_paths = "off"', "[input.release]", 'why = "x"', "[target.release-checks]", 'why = "x"',
                 f"steps = {json.dumps(list(wanted))}", *(f"[stage.{n}]\nwhy = 'x'" for n in doc["stage"])]
        files = set()
        wanted["check-glibc"]["discover"] = ["release:**/*.deb"]  # there is no made-up AppImage
        for name, e in wanted.items():
            lines += [f"[step.{name}]", *(f"{k} = {json.dumps(v, ensure_ascii=False)}" for k, v in e.items())]
            files |= {e["run"].split()[0], *(p for p in e["src"] if ":" not in p)}
        self.write("pipeline/steps.toml", "\n".join(lines) + "\n")
        for p in files:
            os.makedirs(os.path.dirname(f"{self.repo}/{p}"), exist_ok=True)
            shutil.copy(f"{KILN}/{p}", f"{self.repo}/{p}")
        self.commit()
        self.rel = f"{self.home}/release"
        for d in ("linux", "runtime", "sdk/library-check", "samples", "windows"):
            os.makedirs(f"{self.rel}/{d}")
        deb(f"{self.rel}/linux/kiln-launcher_{V}_amd64.deb", V, self.program)
        self.put("runtime/kilnctl", KILNCTL.encode(), 0o755)
        self.put("sdk/kiln", f'#!/bin/sh\necho "kiln {V}"\n'.encode(), 0o755)
        self.put("sdk/library-check/Kiln.LibraryCheck", self.program, 0o755)
        self.put("samples/hello.txt", b"hello\n")
        self.put("windows/newer.elf", self.newer)  # not looked at: nothing for Linux is in windows/
        self.runtime(b"a" * 1000)
        self.sums()

    def runtime(self, text):
        with zipfile.ZipFile(f"{self.rel}/runtime/kiln-runtime-{V}.zip", "w") as z:
            z.writestr("kiln/a.txt", text)
            z.writestr("manifest", f"kiln/a.txt {hashlib.sha256(b'a' * 1000).hexdigest()}\n")

    def put(self, path, data, mode=0o644):
        with open(f"{self.rel}/{path}", "wb") as f:
            f.write(data)
        os.chmod(f"{self.rel}/{path}", mode)

    def sums(self):
        subprocess.run(["python3", "-I", f"{KILN}/tools/release/lib/release.py", "sums", self.rel], check=True)

    def red(self, expected, needle):
        r = self.pipe("run", "release-checks", "--input", f"release={self.rel}", "--has", "7z", "--has", "unsquashfs", want=1 if expected else 0)
        d = json.loads(self.pipe("status", "--json", want=0).stdout)
        self.assertEqual(self.ALL, {s["step"] for s in d["steps"]})
        self.assertEqual(set(expected), {s["step"] for s in d["steps"] if s.get("verdict") != "PASS"}, r.stdout)
        for s in expected:
            self.assertIn(needle, self.pipe("log", s, want=0).stdout)
        return r.stdout

    def test_a_good_folder(self):
        before = {p: os.stat(os.path.join(b, p)).st_mtime_ns for b, _, f in os.walk(self.rel) for p in f}
        out = self.red([], "")
        for line in ("SHA256SUMS matches the folder", "deb control and files (dpkg-deb -I/-c equivalent)", "kilnctl bundle verify on the runtime zip",
                     "kilnctl and kiln --version (Linux)", "every Linux ELF needs glibc 2.35 at most (objdump -p requirements, archives unpacked)"):
            self.assertEqual(1, out.count(f"PASS  {line}\n"), out)
        self.assertEqual(before, {p: os.stat(os.path.join(b, p)).st_mtime_ns for b, _, f in os.walk(self.rel) for p in f})

    def test_sums_a_changed_file(self):
        self.put("samples/hello.txt", b"jello\n")
        self.red(["check-sums"], "samples/hello.txt: differs")

    def test_sums_a_file_nobody_listed(self):
        self.put("samples/extra.txt", b"x")
        self.red(["check-sums"], "samples/extra.txt: in the folder, not listed")

    def test_deb_of_another_version(self):
        deb(f"{self.rel}/linux/kiln-launcher_{V}_amd64.deb", "1.2.2", self.program)
        self.sums()
        self.red(["check-deb-direct"], "Version '1.2.2', expected '1.2.3-dev.4'")

    def test_a_runtime_that_is_not_what_its_manifest_says(self):
        self.runtime(b"b" * 1000)
        self.sums()
        self.red(["check-bundle"], "kiln/a.txt: not what the manifest says")

    def test_a_damaged_runtime_zip(self):
        path = f"{self.rel}/runtime/kiln-runtime-{V}.zip"
        with open(path, "rb") as f:
            data = f.read()
        with open(path, "wb") as f:
            f.write(data.replace(b"a" * 100, b"a" * 99 + b"b", 1))
        self.sums()
        self.red(["check-bundle", "check-glibc-rest"], "kiln/a.txt")  # the glibc check unpacks it too

    def test_a_program_that_says_something_else(self):
        self.put("sdk/kiln", b"#!/bin/sh\necho 'error while loading shared libraries'\n", 0o755)
        self.sums()
        self.red(["check-cli"], f"expected 'kilnctl {V}' and 'kiln {V}'")

    def test_a_kilnctl_of_another_version(self):
        self.put("runtime/kilnctl", KILNCTL.replace(f"kilnctl {V}", "kilnctl 1.2.3-dev.3").encode(), 0o755)
        self.sums()
        self.red(["check-cli"], f"expected 'kilnctl {V}' and 'kiln {V}'")

    def test_a_kiln_that_says_its_crates_version(self):
        self.put("sdk/kiln", b"#!/bin/sh\necho 'kiln 0.2.0-dev'\n", 0o755)  # as up to 33.34, and only there
        self.sums()
        self.red(["check-cli"], f"expected 'kilnctl {V}' and 'kiln {V}'")

    def test_a_program_for_a_newer_glibc(self):
        self.put("sdk/library-check/Kiln.LibraryCheck", self.newer, 0o755)
        self.sums()
        self.red(["check-glibc-rest"], "sdk/library-check/Kiln.LibraryCheck: needs GLIBC_2.64")

    def test_a_program_for_a_newer_glibc_inside_the_deb(self):
        deb(f"{self.rel}/linux/kiln-launcher_{V}_amd64.deb", V, self.newer)
        self.sums()
        self.red([f"check-glibc/linux/kiln-launcher_{V}_amd64.deb"], "usr/bin/kiln-launcher: needs GLIBC_2.64")


SEVEN = """#!/usr/bin/env python3
# 7z x -y -oFOLDER [--] FILE, for gzip, xz and what stands here for a setup: a zip behind other bytes
import gzip, lzma, sys, zipfile
out, path = next(a[2:] for a in sys.argv if a.startswith("-o")), sys.argv[-1]
with open(path, "rb") as f:
    data = f.read()
if data[:2] == b"MZ":
    zipfile.ZipFile(path).extractall(out)
    sys.exit(2 if b"cut off" in data else 0)
with open(out + "/inside", "wb") as f:
    f.write(gzip.decompress(data) if data[:2] == b"\\x1f\\x8b" else lzma.decompress(data))
"""


def packed(files):
    """A zip of these (name, bytes): the same bytes whenever it is packed (an entry without a date would get the clock's)."""
    out = io.BytesIO()
    with zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED) as z:
        for name, data in files:
            entry = zipfile.ZipInfo(name)
            entry.external_attr = 0o600 << 16
            z.writestr(entry, data, zipfile.ZIP_DEFLATED)
    return out.getvalue()


def tarred(files, mode="w:gz"):
    out = io.BytesIO()
    with tarfile.open(fileobj=out, mode=mode) as t:
        for name, data in files:
            m = tarfile.TarInfo(name)
            m.size = len(data)
            t.addfile(m, io.BytesIO(data))
    return out.getvalue()


class OneCheck(unittest.TestCase):
    """A check's script on a made-up release folder, with made-up tools before the machine's."""
    TOOLS = {"7z": SEVEN}

    def setUp(self):
        tmp = tempfile.TemporaryDirectory(prefix="pipe-test-")
        self.addCleanup(tmp.cleanup)
        self.home, self.rel = tmp.name, f"{tmp.name}/in/release"
        for name, text in self.TOOLS.items():
            self.put(f"../../bin/{name}", text.encode(), 0o755)
        self.put("SHA256SUMS", f"{'0' * 64}  runtime/kiln-runtime-{V}.zip\n".encode())

    def put(self, path, data, mode=0o644):
        full = os.path.normpath(f"{self.rel}/{path}")
        os.makedirs(os.path.dirname(full), exist_ok=True)
        with open(full, "wb") as f:
            f.write(data)
        os.chmod(full, mode)

    def check(self, *command, want, **env):
        os.makedirs(f"{self.home}/tmp")
        r = subprocess.run([f"{KILN}/pipeline/run/{command[0]}", *command[1:]], cwd=KILN, text=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=60,
                           env={"PATH": f"{self.home}/bin:{os.environ['PATH']}", "PIPE_IN": f"{self.home}/in", "TMPDIR": f"{self.home}/tmp", "HOME": self.home,
                                "PIPE_REPORT": f"{self.home}/report", "PIPE_CORES": "2", "PYTHONDONTWRITEBYTECODE": "1", **env})
        shutil.rmtree(f"{self.home}/tmp")
        self.assertEqual(want, r.returncode, r.stdout)
        return r.stdout


class TheScan(OneCheck):
    SECRET = b"correct-horse-battery"

    def scan(self, path, data, want):
        shutil.rmtree(f"{self.rel}/samples", ignore_errors=True)
        self.put(f"samples/{path}", data)
        with open(f"{self.home}/key.password", "wb") as f:
            f.write(self.SECRET + b"\n")
        said = self.check("check-scan.sh", "samples", want=want, KILN_BUILD_HOME="/home/somebody", KILN_SECRET_FILES=f"{self.home}/key.password:/not/there")
        self.assertNotIn(self.SECRET.decode(), said)
        return said

    def test_a_secret_wherever_it_lies(self):
        inner = self.SECRET
        for _ in range(7):
            inner = packed([("x", inner)])
        for path, data, where in (("big.bin", b"\0" * ((3 << 20) - 5) + self.SECRET + b"\0" * 99, "samples/big.bin"),
                                  ("a.zip", packed([("b.tar.gz", tarred([("c.zip", packed([("d.txt", b"x" * 70000 + self.SECRET)]))]))]),
                                   "samples/a.zip!b.tar.gz!c.zip!d.txt"),
                                  ("no-name", tarred([("t", self.SECRET)]), "samples/no-name!inside!t"),
                                  ("plain.tar", tarred([("t.zip", packed([("u", self.SECRET)]))], "w"), "samples/plain.tar!t.zip!u"),
                                  ("page.gz", gzip.compress(self.SECRET), "samples/page.gz!inside"), ("page.xz", lzma.compress(self.SECRET), "samples/page.xz!inside"),
                                  ("deep.zip", inner, "samples/deep.zip" + "!x" * 7)):
            with self.subTest(path):
                self.assertIn(f"scan: {where}: a release secret (key password or credential)\n", self.scan(path, data, 1))

    def test_the_home_folder_of_the_machine_that_built_it(self):
        self.assertIn("samples/a.zip!b: a home path", self.scan("a.zip", packed([("b", b"at /home/somebody/kiln/x.cpp")]), 1))

    def test_an_archive_that_nobody_can_look_into_is_not_clean(self):
        deep = b"nothing"
        for _ in range(11):
            deep = packed([("x", deep)])
        for path, data, words in (("a.zip", packed([("b", b"b" * 500)])[:60], "samples/a.zip: cannot open the zip archive to check it"),
                                  ("a.7z", b"7z\xbc\xaf\x27\x1c" + b"\0" * 60, "samples/a.7z: cannot open the packed archive to check it"),
                                  ("a.dmg", b"\xff" * 512 + b"koly" + b"\0" * 508, "samples/a.dmg: cannot open the packed archive to check it"),
                                  ("deep.zip", deep, "a zip archive inside more than 8 others: not looked into")):
            with self.subTest(path):
                self.assertIn(words, self.scan(path, data, 1))

    def test_files_that_only_begin_like_an_archive(self):
        for data in (b"BZh is how bzip2 begins\n", b"\x1f\x8b\x00\x01", b"MSCF", b"MZ" + b"\0" * 50 + b"PK\x05\x06", b""):
            self.assertIn("scan: clean", self.scan("a", data, 0))

    def test_the_launchers_pages_before_they_are_packed_into_it(self):
        """Compressed in the program nobody finds it any more, so the same list is asked before."""
        dist = "../../dep/launcher-web"
        look = lambda want: self.check("gate-launcher-pages.sh", want=want, PIPE_DEP=f"{self.home}/dep", KILN_BUILD_HOME="/home/somebody")  # noqa: E731
        for kind in ("direct", "nexus"):
            self.assertIn(f"launcher-web left no {kind}/index.html", look(1))
            self.put(f"{dist}/{kind}/index.html", b"<html>")
        self.assertIn("scan: clean", look(0))
        for name, data, words in (("app.js.map", b'{"sources":["/home/somebody/kiln/launcher/src/a.ts"]}', "a home path"), ("a.js", b"token='ghp_" + b"a" * 36 + b"'", "a GitHub token"),
                                  ("a.pem", b"-----BEGIN PRIVATE KEY-----\n" + b"A" * 64 + b"\n", "a private key"), ("a.bin", b"KFC4" + b"\0" * 5000, "game data"),
                                  ("a.zip", packed([("b", b"at /home/somebody/x")]), "a home path")):
            for kind in ("direct", "nexus"):
                with self.subTest(kind=kind, name=name):
                    self.put(f"{dist}/{kind}/assets/{name}", data)
                    self.assertRegex(look(1), rf"scan: {kind}/assets/{re.escape(name)}(!b)?: {words}")
                    os.remove(f"{self.home}/dep/launcher-web/{kind}/assets/{name}")

    def test_nothing_to_look_at(self):
        self.assertIn("samples", self.check("check-scan.sh", "samples", want=1, KILN_BUILD_HOME="/home/somebody"))


class OnThePC(OneCheck):
    """The checks on the PC that started a build on a rented machine (pipeline/checks/pc.toml): the ones with a script of their own."""
    SECRET = b"correct-horse-battery"

    def scan(self, *what, want, files=None, **env):
        with open(f"{self.home}/key.password", "wb") as f:
            f.write(self.SECRET + b"\n")
        env = {"KILN_SECRET_FILES": f"{self.home}/key.password", "KILN_SECRET_SET": "made-up", "KILN_BUILD_HOME": "/home/somebody", **env}
        said = self.check("pc-scan.sh", *what, want=want, **{k: v for k, v in env.items() if v is not None})
        self.assertNotIn(self.SECRET.decode(), said)
        return said

    def test_a_secret_of_this_pc(self):
        self.put("runtime/kiln.zip", packed([("a.txt", b"nothing")]))
        self.assertIn("scan: clean", self.scan("runtime/kiln.zip", want=0))
        self.put("runtime/kiln.zip", packed([("a.txt", b"x" + self.SECRET)]))
        self.assertIn("runtime/kiln.zip!a.txt: a release secret", self.scan("runtime/kiln.zip", want=1))
        self.put("README.txt", self.SECRET)
        self.assertIn("README.txt: a release secret", self.scan("rest", want=1))

    def test_no_secrets_to_look_for_is_no_answer(self):
        self.put("samples/a.txt", b"clean")
        for env, words in (({"KILN_SECRET_FILES": None}, "no secrets to look for"), ({"KILN_SECRET_FILES": ""}, "no secrets to look for"),
                           ({"KILN_SECRET_SET": None}, "no secrets to look for"),
                           ({"KILN_SECRET_FILES": f"{self.home}/key.password:{self.home}/gone"}, "is not there any more")):
            with self.subTest(env):
                self.assertIn(words, self.scan("samples", want=1, **env))
                with open(f"{self.home}/report", encoding="utf-8") as f:
                    report = json.load(f)
                self.assertEqual("UNSURE", report["verdict"])
                self.assertIn(words, report["message"])
                os.unlink(f"{self.home}/report")

    @staticmethod
    def pe(body, cert=b""):
        """The smallest Windows program with room for a signature."""
        h = bytearray(0x200)
        h[0:2], h[0x3C:0x40], h[0x80:0x84] = b"MZ", (0x80).to_bytes(4, "little"), b"PE\0\0"
        h[0x94:0x96], h[0x98:0x9A] = (240).to_bytes(2, "little"), (0x20B).to_bytes(2, "little")
        b = bytes(h) + body
        b += bytes(-len(b) % 8)
        if cert:
            b = b[:0x128] + len(b).to_bytes(4, "little") + len(cert).to_bytes(4, "little") + b[0x130:]
        return b + cert

    def test_a_file_that_changes_after_it_was_signed(self):
        exe, app = self.pe(b"program", b"signature of this run"), b"\x7fELF an AppImage"
        relay = f"{self.home}/in/relay"
        os.makedirs(relay)
        with open(f"{relay}/signed.jsonl", "w", encoding="ascii") as f:
            f.writelines(json.dumps(r) + "\n" for r in ({"path": "a", "out": hashlib.sha256(exe).hexdigest()}, {"path": "b", "updater": hashlib.sha256(app).hexdigest()}))
        good = {"sdk/kiln.exe": exe, "linux/a.AppImage": app, "linux/a.AppImage.sig": b"sig"}
        for path, data, words in ((None, None, "0 problem(s)"), ("sdk/kiln.exe", exe[:-1] + b"!", "signed, but not by this run's relay: sdk/kiln.exe"),
                                  ("linux/a.AppImage", app + b"!", "has an updater signature, but not from this run's relay: linux/a.AppImage"),
                                  ("windows/a-setup.exe", self.pe(b"setup"), "not signed: windows/a-setup.exe")):
            with self.subTest(path):
                for p, d in good.items():
                    self.put(p, d)
                if path:
                    self.put(path, data)
                self.assertIn(words, self.check("pc-signed.sh", want=1 if path else 0))

    def test_an_updater_signature_that_is_not_one(self):
        """The version comes from the runtime's name, the key from relay/: without a good signature it is red, whatever the reason."""
        self.put(f"runtime/kiln-runtime-{V}.zip", packed([("a", b"a")]))
        for p in (f"linux/kiln-launcher_{V}_amd64.AppImage", f"windows/kiln-launcher_{V}_x64-setup.exe"):
            self.put(p, b"program")
            self.put(p + ".sig", b"no signature")
        os.makedirs(f"{self.home}/in/relay")
        with open(f"{self.home}/in/relay/updater.pub", "w", encoding="ascii") as f:
            f.write("bm8ga2V5\n")
        self.check("pc-updater.sh", want=1)
        os.unlink(f"{self.rel}/runtime/kiln-runtime-{V}.zip")
        self.check("pc-updater.sh", want=1)


class TheSignatures(OneCheck):
    TOOLS = {"7z": SEVEN, "osslsigncode": '#!/bin/sh\n[ "$1 $2 $4 $6" = "verify -CAfile -TSA-CAfile -in" ] && grep -q "BEGIN CERTIFICATE" "$3" && grep -q signed "$7"\n'}
    SETUP = [("kiln-launcher.exe", b"MZ signed"), ("python/python3.dll", b"MZ signed"), ("$PLUGINSDIR/MicrosoftEdgeWebview2Setup.exe", b"MZ")]

    def setUp(self):
        super().setUp()
        for path in ("runtime/kilnctl.exe", "sdk/kiln.exe", "sdk/library-check/Kiln.LibraryCheck.dll", "sdk/library-check/Kiln.Api.dll"):
            self.put(path, b"MZ signed")
        self.put(f"runtime/kiln-runtime-{V}.zip", packed([]))
        for d in ("windows", "nexus/windows"):
            self.setup(d, self.SETUP)

    def setup(self, folder, files, head=b"MZ signed"):
        self.put(f"{folder}/kiln-launcher_{V}_x64-setup.exe", head + packed(files))

    def test_a_signed_release(self):
        self.assertIn("6 files", self.check("check-authenticode.sh", "files", want=0))
        for d in ("windows", "nexus/windows"):
            self.assertIn("2 files", self.check("check-authenticode.sh", "setup", d, want=0))

    def test_a_release_with_keys_made_for_a_test(self):
        """Held against the certificate of the data file too, beside Microsoft's, which files of the last release still have. Without the data file's word
        nothing but Microsoft's counts."""
        self.put("../../bin/osslsigncode", b'#!/bin/sh\ngrep -q "BEGIN CERTIFICATE" "$3" && grep -q "made for a test" "$3"\n', 0o755)
        self.assertIn("made for this test", self.check("check-authenticode.sh", "files", want=0, KILN_TEST_SIGNER="made for a test"))
        self.assertIn("authenticode FAILED", self.check("check-authenticode.sh", "files", want=1))

    def test_a_dll_in_the_setup_that_nobody_signed(self):
        self.setup("windows", [*self.SETUP, ("runtime/new.dll", b"MZ")])
        self.assertIn("runtime/new.dll", self.check("check-authenticode.sh", "setup", "windows", want=1))

    def test_a_setup_that_opens_only_in_part(self):
        self.setup("windows", self.SETUP, b"MZ signed, cut off")
        self.assertIn("cannot be unpacked", self.check("check-authenticode.sh", "setup", "windows", want=1))

    def test_a_setup_without_the_launcher(self):
        self.setup("windows", self.SETUP[1:])
        self.assertIn("no kiln-launcher.exe", self.check("check-authenticode.sh", "setup", "windows", want=1))

    def test_a_new_program_in_the_folder_that_nobody_signed(self):
        self.put("sdk/tools/new/helper.exe", b"MZ")
        self.assertIn("sdk/tools/new/helper.exe", self.check("check-authenticode.sh", "files", want=1))

    def test_a_setup_that_is_not_there(self):
        os.unlink(f"{self.rel}/nexus/windows/kiln-launcher_{V}_x64-setup.exe")
        self.assertIn("nexus/windows", self.check("check-authenticode.sh", "files", want=1))

    def test_a_test_build(self):
        """Its launchers carry its number, the runtime does not, and there is nothing for Nexus Mods."""
        shutil.rmtree(f"{self.rel}/nexus")
        for d in ("beta.2", "beta.x"):
            os.rename(f"{self.rel}/windows/{os.listdir(f'{self.rel}/windows')[0]}", f"{self.rel}/windows/kiln-launcher_{V}-{d}_x64-setup.exe")
            good = d == "beta.2"
            self.assertIn("5 files" if good else f"must hold exactly one kiln-launcher_{V}_x64-setup.exe", self.check("check-authenticode.sh", "files", want=not good))
            self.assertIn("2 files" if good else f"it holds: kiln-launcher_{V}-beta.x_x64", self.check("check-authenticode.sh", "setup", "windows", want=not good))
        self.setup("windows", self.SETUP)
        self.assertIn(f"kiln-launcher_{V}-beta.x", self.check("check-authenticode.sh", "setup", "windows", want=1))   # two of them


class TheRustOfEveryProgram(OneCheck):
    def setUp(self):
        super().setUp()
        with open(f"{KILN}/pipeline/image/lock.toml", "rb") as f:
            self.commits = {p["name"]: p["commit"] for p in tomllib.load(f)["rust"]["part"]}
        w, x = self.rust("windows"), self.rust("linux")
        self.runtime = [("kiln/plugins/enshwick/enshwick.dll", self.rust("enshwick")), ("kiln/tools/eml-inspect/linux-x86_64/kiln-eml-inspect", x), ("kiln/a.txt", b"a"),
                        *((f"kiln/{n}", w) for n in ("plugins/kiln-eml.dll", "plugins/kiln-sfi.dll", "plugins/kiln-shroudlink.dll",
                                                     "plugins/shroudforge/shroudforge-runtime.dll", "tools/eml-inspect/windows-x86_64/kiln-eml-inspect.exe"))]
        self.put(f"runtime/kiln-runtime-{V}.zip", packed(self.runtime))
        for path, data in (("runtime/kilnctl", x), ("sdk/kiln", x), ("runtime/kilnctl.exe", w), ("sdk/kiln.exe", w)):
            self.put(path, data)
        for d in ("linux", "nexus/linux"):
            self.launcher(d, x, packed(self.runtime))
        for d in ("windows", "nexus/windows"):
            self.put(f"{d}/kiln-launcher_{V}_x64-setup.exe", b"MZ Nullsoft" + packed([("kiln-launcher.exe", w), ("python/python314.zip", packed([("a.py", b"")]))]))

    def rust(self, part, commit=None):
        return (b"\x7fELF" if part == "linux" else b"MZ") + f" /rustc/{commit or self.commits[part]}/library/core/src/x.rs".encode()

    def launcher(self, folder, program, runtime):
        deb_path = f"{self.rel}/{folder}/kiln-launcher_{V}_amd64.deb"
        os.makedirs(os.path.dirname(deb_path), exist_ok=True)
        deb(deb_path, V, program, [("./usr/lib/Kiln Launcher/runtime/kiln-runtime.zip", runtime)])

    def test_every_part_from_its_own_rust(self):
        said = self.check("check-third-party-compiler.py", want=0)
        self.assertEqual(7 + 4 + 4, said.count("ok   "), said)

    def test_a_launcher_from_another_rust(self):
        self.launcher("nexus/linux", self.rust("linux", self.commits["windows"]), packed(self.runtime))
        self.assertIn(f"FAIL  nexus/linux/kiln-launcher_{V}_amd64.deb/data/usr/bin/kiln-launcher was built with", self.check("check-third-party-compiler.py", want=1))

    def test_a_launcher_without_its_program(self):
        self.put(f"windows/kiln-launcher_{V}_x64-setup.exe", b"MZ Nullsoft" + packed([("readme.txt", b"")]))
        self.assertIn("x64-setup.exe/kiln-launcher.exe is not there", self.check("check-third-party-compiler.py", want=1))

    def test_another_runtime_in_a_launcher_is_looked_into(self):
        other = [(n, self.rust("windows", "a" * 40) if n.endswith("kiln-sfi.dll") else d) for n, d in self.runtime]
        self.launcher("linux", self.rust("linux"), packed(other))
        self.assertIn("runtime/kiln-runtime.zip/kiln/plugins/kiln-sfi.dll was built with an unknown Rust", self.check("check-third-party-compiler.py", want=1))

    def test_a_dll_that_the_runtime_lacks(self):
        self.put(f"runtime/kiln-runtime-{V}.zip", packed(self.runtime[1:]))
        self.assertIn("runtime/kiln/plugins/enshwick/enshwick.dll is not there", self.check("check-third-party-compiler.py", want=1))


class RustWithThreads(OneCheck):
    """rustc-threads.sh with a made-up rustc, which writes down how it was called."""
    TOOLS = {"rustc": '#!/bin/sh\necho "$RUSTC_BOOTSTRAP: $*" >>"$HOME/calls"\ncase "$*" in *-Zthreads*) exit ${WITH:-0} ;; esac\nexit ${WITHOUT:-0}\n'}

    def calls(self, crate, want, **env):
        self.check("rustc-threads.sh", "rustc", "--crate-name", crate, "x.rs", want=want, CARGO_BUILD_JOBS="6", **env)
        with open(f"{self.home}/calls", encoding="ascii") as f:
            calls = f.read().splitlines()
        os.unlink(f"{self.home}/calls")
        return calls

    def test_the_two_big_crates_get_threads_and_no_other_does(self):
        for crate in ("kiln_manage", "kiln_launcher_lib"):
            self.assertEqual([f"1: --crate-name {crate} x.rs -Zthreads=6"], self.calls(crate, 0))
        self.assertEqual([": --crate-name kiln_manage_more x.rs"], self.calls("kiln_manage_more", 0))

    def test_the_ordinary_compile_decides_when_the_one_with_threads_ends_badly(self):
        both = ["1: --crate-name kiln_manage x.rs -Zthreads=6", ": --crate-name kiln_manage x.rs"]
        self.assertEqual(both, self.calls("kiln_manage", 0, WITH="101"))
        self.assertEqual(both, self.calls("kiln_manage", 1, WITH="1", WITHOUT="1"))


if __name__ == "__main__":
    unittest.main()
