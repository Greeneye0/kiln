# SPDX-License-Identifier: MIT
"""sign.py: what it signs, what it refuses, and that the same bytes are signed once. The keys here are made up on the spot, the signer is a
stand-in that puts a made-up signature behind a program."""
import base64
import hashlib
import io
import json
import os
import re
import subprocess
import sys
import tarfile
import tempfile
import textwrap
import unittest
import zipfile

RUN = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
KILN = os.path.dirname(os.path.dirname(RUN))
V = "1.2.0-dev.4.2"

SIGNER = '''
import hashlib, json, os, shutil, struct, sys
kept, word = os.environ["KILN_RELEASE_CACHE"] + "/signed/account", sys.argv[1]
state = os.environ["SIGNER"]
print("signing as account-of-somebody")
if os.listdir(os.environ["XDG_RUNTIME_DIR"]):
    sys.exit("somebody else's pass lies there")
open(os.environ["XDG_RUNTIME_DIR"] + "/pass", "w").close()
if word == "verify":
    sys.exit(any(b"made-up signature" not in open(f, "rb").read() for f in sys.argv[2:]))
if os.path.exists(state + "/down"):
    sys.exit("the signing service does not answer")
os.makedirs(kept, exist_ok=True)
with open(state + "/log", "a") as log:
    log.write(json.dumps([os.path.basename(f) for f in sys.argv[2:]]) + "\\n")
for f in sys.argv[2:]:
    b = bytearray(open(f, "rb").read())
    before = hashlib.sha256(b).hexdigest()
    old = [n for n in os.listdir(kept) if n.startswith(before + ".")]
    if old:
        shutil.copyfile(f"{kept}/{old[0]}", f)
        continue
    b += bytes(-len(b) % 8)
    cert = b"made-up signature " + os.urandom(8).hex().encode()   # no two signatures are the same, as with a time stamp
    cert += bytes(-len(cert) % 8)
    struct.pack_into("<II", b, 0x80 + 24 + 112 + 32, len(b), len(cert))
    if os.path.exists(state + "/other"):
        b[0x200] ^= 1
    open(f, "wb").write(b + cert)
    after = hashlib.sha256(b + cert).hexdigest()
    shutil.copyfile(f, f"{kept}/{before}.{after}")
'''

# `bun install` puts Tauri's program there; this one signs as minisign does, with the made-up key
BUN = '''#!/usr/bin/env python3
import os, sys
os.makedirs("node_modules/.bin")
p = "node_modules/.bin/tauri"
open(p, "w").write(open(os.environ["SIGNER"] + "/tauri.py").read())
os.chmod(p, 0o755)
'''
TAURI = '''#!/usr/bin/env python3
import base64, hashlib, os, sys
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey
a = sys.argv[1:]
assert a[:3] == ["signer", "sign", "-f"] and a[4] == "--app-version", a
if os.environ["TAURI_SIGNING_PRIVATE_KEY_PASSWORD"] != "the password":
    sys.exit("wrong password")
key = Ed25519PrivateKey.from_private_bytes(bytes.fromhex(open(a[3]).read()))
sig = key.sign(hashlib.blake2b(open(a[6], "rb").read(), digest_size=64).digest())
said = f"timestamp:1\\tfile:{os.path.basename(a[6])}\\tversion:{a[5]}"
text = "untrusted comment: x\\n" + base64.b64encode(b"ED" + b"KEYIDNUM" + sig).decode() + "\\ntrusted comment: " + said + "\\n" + base64.b64encode(key.sign(sig + said.encode())).decode() + "\\n"
open(a[6] + ".sig", "wb").write(base64.b64encode(text.encode()))
'''


def pe(body=b""):
    sys.path.insert(0, f"{KILN}/tools/release")
    try:
        import test_remote_release
    finally:
        sys.path.remove(f"{KILN}/tools/release")
    return test_remote_release.pe(body.ljust(16, b"."))


def zipped(files):
    f = io.BytesIO()
    with zipfile.ZipFile(f, "w") as z:
        for name, data in files.items():
            z.writestr(name, data)
    return f.getvalue()


class Sign(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory(prefix="sign-test-")
        self.addCleanup(tmp.cleanup)
        self.t = tmp.name
        for d in ("dep", "home", "state", "bin"):
            os.makedirs(f"{self.t}/{d}")
        self.put("signer.py", SIGNER)
        self.put("state/tauri.py", TAURI)
        self.put("bin/bun", BUN)
        os.chmod(f"{self.t}/bin/bun", 0o755)
        self.key()

    def key(self, seed=1):
        from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey
        key = bytes([seed]) * 32
        pub = Ed25519PrivateKey.from_private_bytes(key).public_key().public_bytes_raw()
        self.put("home/updater.key", key.hex())
        self.put("home/updater.key.password", "the password\n")
        self.put("home/updater.pub", base64.b64encode(b"untrusted comment: x\n" + base64.b64encode(b"Ed" + b"KEYIDNUM" + pub) + b"\n").decode())
        self.private()

    def private(self, more=""):
        self.put("private.toml", textwrap.dedent(f"""\
            schema = 1
            state = "{self.t}/releases"
            home = "{self.t}/home"
            [sign]
            command = ["{sys.executable}", "{self.t}/signer.py", "sign"]
            check = ["{sys.executable}", "{self.t}/signer.py", "verify"]
            updater = "~/updater.key"
            updater_pub = "~/updater.pub"
            """) + more)

    def put(self, path, data):
        path = f"{self.t}/{path}"
        os.makedirs(os.path.dirname(path), exist_ok=True)
        with open(path, "wb") as f:
            f.write(data if isinstance(data, bytes) else data.encode())

    def dep(self, files):
        for name, data in files.items():
            self.put(f"dep/{name}", data)

    def read(self, path):
        with open(f"{self.t}/{path}", "rb") as f:
            return f.read()

    def run_(self, *args, out="out"):
        for d in (out, f"tmp-{out}"):
            os.makedirs(f"{self.t}/{d}", exist_ok=True)
        with tempfile.TemporaryDirectory(dir=f"{self.t}/tmp-{out}") as tmp:
            env = {**os.environ, "PIPE_DEP": f"{self.t}/dep", "PIPE_OUT": f"{self.t}/{out}", "TMPDIR": tmp, "KILN_RELEASE_NAME": V,
                   "HOME": f"{self.t}/home", "PIPE_REPORT": f"{self.t}/report.json",
                   "KILN_RELEASE_PRIVATE": f"{self.t}/private.toml", "SIGNER": f"{self.t}/state", "PATH": f"{self.t}/bin:{os.environ['PATH']}"}
            r = subprocess.run([sys.executable, "pipeline/run/sign.py", *args], cwd=KILN, env=env, capture_output=True, text=True)
        return r.returncode, r.stdout + r.stderr

    def good(self, kind, out="out"):
        for args in ((kind,), (kind, "--verify")):
            code, text = self.run_(*args, out=out)
            self.assertEqual(0, code, text)

    def refused(self, kind, why):
        code, text = self.run_(kind)
        self.assertEqual(1, code, text)
        self.assertRegex(text, why)
        self.assertFalse(os.path.exists(f"{self.t}/state/log"), "it was signed before somebody looked")
        self.assertEqual([], os.listdir(f"{self.t}/out"))

    def batches(self):
        return [json.loads(x) for x in self.read("state/log").splitlines()]

    # ---- each kind

    def test_cook_helper(self):
        self.dep({"cook-helper/cook-helpers/kiln-soundcook.exe": pe(b"cook"), "cook-helper/cook-helpers/kiln-soundcook": b"\x7fELF"})
        self.good("cook-helper")
        self.assertEqual({"signed.jsonl", "cook-helpers"}, set(os.listdir(f"{self.t}/out")))
        self.assertIn(b"made-up signature", self.read("out/cook-helpers/kiln-soundcook.exe"))
        row, = map(json.loads, self.read("out/signed.jsonl").splitlines())
        self.assertEqual({"t", "path", "in", "out"}, set(row))
        self.assertEqual(hashlib.sha256(self.read("out/cook-helpers/kiln-soundcook.exe")).hexdigest(), row["out"])

    def test_programs_lie_where_the_release_has_them(self):
        self.dep({f"rust-stamped-windows-signed/cli/{n}.exe": pe(n.encode()) for n in ("kilnctl", "kiln")})
        self.good("programs")
        for path in ("release/runtime/kilnctl.exe", "release/sdk/kiln.exe"):
            self.assertIn(b"made-up signature", self.read(f"out/{path}"))
        self.assertEqual([["kilnctl.exe", "kiln.exe"]], self.batches(), "one request for both")

    def test_the_same_bytes_are_signed_once(self):
        self.dep({f"rust-stamped-windows-signed/cli/{n}.exe": pe(n.encode()) for n in ("kilnctl", "kiln")})
        self.good("programs")
        self.good("programs", out="again")
        for path in ("release/runtime/kilnctl.exe", "release/sdk/kiln.exe"):
            self.assertEqual(self.read(f"out/{path}"), self.read(f"again/{path}"))
        self.dep({"rust-stamped-windows-signed/cli/kiln.exe": pe(b"new")})
        self.good("programs", out="third")
        self.assertEqual(self.read("out/release/runtime/kilnctl.exe"), self.read("third/release/runtime/kilnctl.exe"))
        self.assertNotEqual(self.read("out/release/sdk/kiln.exe"), self.read("third/release/sdk/kiln.exe"))

    def test_what_nobody_asked_for_long_is_not_kept(self):
        self.dep({"cook-helper/cook-helpers/kiln-soundcook.exe": pe(b"cook")})
        self.good("cook-helper")
        kept = f"{self.t}/releases/signed-files/signed/account"
        mine, = os.listdir(kept)
        old = f"{'0' * 64}.{'1' * 64}"
        for name in (old, "signer"):
            self.put(f"releases/signed-files/signed/account/{name}", b"x")
        for name in (old, "signer", mine):
            os.utime(f"{kept}/{name}", (0, 0))
        self.good("cook-helper", out="again")
        self.assertEqual({mine, "signer"}, set(os.listdir(kept)))
        self.assertGreater(os.stat(f"{kept}/{mine}").st_mtime, 1e9, "it was used just now")

    def test_runtime(self):
        with open(f"{RUN}/signed-names.txt", encoding="utf-8") as f:
            names = [x for x in f.read().split("\n") if x and x[0] != "#"]
        self.assertGreater(len(names), 100)
        self.assertEqual(sorted(set(names)), names)
        self.assertFalse([x for x in names if x.startswith("kiln/dotnet/") or not x.endswith((".dll", ".exe"))])
        self.dep({f"release-stage/unsigned/core/{n}": pe(n.encode()) for n in names[:20]})
        self.good("runtime")
        self.assertIn(b"made-up signature", self.read(f"out/signed/core/{names[0]}"))

    def test_runtime_with_a_new_file(self):
        self.dep({"release-stage/unsigned/core/dinput8.dll": pe(b"a"), "release-stage/unsigned/core/kiln/core/new.dll": pe(b"b")})
        self.refused("runtime", r"kiln/core/new\.dll: not on the list of files a release signs\n.*signed-names\.txt")

    def test_runtime_file_in_two_components(self):
        self.dep({f"release-stage/unsigned/{c}/dinput8.dll": pe(c.encode()) for c in ("core", "other")})
        self.refused("runtime", r"dinput8\.dll: signed 1 time\(s\) in this run already")

    def test_library_check(self):
        self.dep({f"library-check/unsigned/{n}": pe(n.encode()) for n in ("Kiln.LibraryCheck.exe", "Kiln.Api.dll")})
        self.good("library-check")
        self.dep({"library-check/unsigned/Other.dll": pe(b"x")})
        self.assertRegex(self.run_("library-check", out="again")[1], "Other.dll: not on the list")

    def setup_files(self):
        self.dep({"fetch-python-win/python.zip": zipped({"python.exe": pe(b"python"), "x.dll": pe(b"x dll")})})
        nsis = zipped({"nsis-3/Plugins/x86-unicode/System.dll": pe(b"system")})
        tar = io.BytesIO()
        with tarfile.open(fileobj=tar, mode="w") as t:
            for name, data in (("nsis.zip", nsis), ("nsis_tauri_utils.dll", pe(b"utils"))):
                m = tarfile.TarInfo(name)
                m.size = len(data)
                t.addfile(m, io.BytesIO(data))
        self.dep({"fetch-pack-tools/files.tar": tar.getvalue()})
        self.dep({**{f"setup-programs/unsigned/{k}/kiln-launcher.exe": pe(k.encode()) for k in ("direct", "nexus")},
                  **{f"setup-uninstallers/unsigned/{k}/uninstall.exe": pe(b"Nullsoft " + k.encode()) for k in ("direct", "nexus")},
                  "setup-parts/unsigned/plugins/System.dll": pe(b"system"), "setup-parts/unsigned/plugins/additional/nsis_tauri_utils.dll": pe(b"utils"),
                  "setup-parts/unsigned/python/python.exe": pe(b"python"), "setup-parts/unsigned/python/x.dll": pe(b"x dll")})

    def test_setup_files(self):
        self.setup_files()
        self.good("setup-parts")
        self.good("setup-files", out="files")
        self.assertEqual([4, 4], [len(self.read(f"{o}/signed.jsonl").splitlines()) for o in ("out", "files")])
        self.assertEqual(2, len(self.batches()))

    def test_a_launcher_that_is_missing(self):
        """A test build leaves out whole steps, never one file of a step."""
        self.setup_files()
        os.remove(f"{self.t}/dep/setup-uninstallers/unsigned/nexus/uninstall.exe")
        self.refused("setup-files", "there is no setup-uninstallers/unsigned/nexus/uninstall.exe")

    def test_somebody_elses_file_that_is_not_theirs(self):
        self.setup_files()
        self.dep({"setup-parts/unsigned/python/python.exe": pe(b"python, and more")})
        self.refused("setup-parts", r"python\.exe: not the file this PC has under that name")

    def test_an_uninstaller_that_is_none(self):
        self.setup_files()
        self.dep({"setup-uninstallers/unsigned/direct/uninstall.exe": pe(b"something")})
        self.refused("setup-files", "makensisDirect: not an NSIS program")

    # ---- what must stop it

    def test_a_file_that_is_no_program(self):
        self.dep({"cook-helper/cook-helpers/kiln-soundcook.exe": b"#!/bin/sh\n"})
        self.refused("cook-helper", "not a PE file")

    def test_a_file_with_somebodys_signature(self):
        self.dep({"cook-helper/cook-helpers/kiln-soundcook.exe": pe(b"cook")})
        self.good("cook-helper", out="first")
        os.remove(f"{self.t}/state/log")
        self.dep({"cook-helper/cook-helpers/kiln-soundcook.exe": self.read("first/cook-helpers/kiln-soundcook.exe")})
        self.refused("cook-helper", "has a signature that is not from this run")

    def test_a_step_before_left_nothing(self):
        self.dep({"rust-stamped-windows-signed/cli/kiln.exe": pe(b"kiln")})
        self.refused("programs", "there is no rust-stamped-windows-signed/cli/kilnctl.exe")

    def test_the_signer_does_not_answer(self):
        self.dep({"cook-helper/cook-helpers/kiln-soundcook.exe": pe(b"cook")})
        self.put("state/down", "")
        self.refused("cook-helper", r"^sign: the signer did not sign these 1 file\(s\)\. What it said is on the machine with the keys, in .*/releases/signer/[\d-]+-sign-\d+\.log\.")

    def test_what_the_signer_says_is_not_in_the_steps_log(self):
        """The log goes to the machine that builds; the signer may name its account, its folders, an address."""
        self.dep({"cook-helper/cook-helpers/kiln-soundcook.exe": pe(b"cook")})
        self.put("state/down", "")
        said = self.run_("cook-helper")[1]
        self.assertNotRegex(said, "account-of-somebody|does not answer")
        words = f"{self.t}/releases/signer"
        self.assertEqual(b"signing as account-of-somebody\nthe signing service does not answer\n", self.read(f"releases/signer/{os.listdir(words)[0]}"))
        self.assertEqual(0o700, os.stat(words).st_mode & 0o777)
        os.remove(f"{self.t}/state/down")
        for n in range(120):
            self.put(f"releases/signer/20200101-000000-sign-{n:03}.log", "old")
        self.good("cook-helper")
        self.assertLessEqual(len(os.listdir(words)), 102)
        self.assertNotIn("account-of-somebody", self.run_("cook-helper", "--verify")[1])

    def test_which_signature_does_not_verify(self):
        self.dep({f"rust-stamped-windows-signed/cli/{n}.exe": pe(n.encode()) for n in ("kilnctl", "kiln")})
        self.good("programs")
        path = "out/release/sdk/kiln.exe"
        rows = self.read("out/signed.jsonl").decode()
        other = self.read(path).replace(b"made-up signature", b"another signature")
        self.put("out/signed.jsonl", rows.replace(hashlib.sha256(self.read(path)).hexdigest(), hashlib.sha256(other).hexdigest()))
        self.put(path, other)
        said = self.run_("programs", "--verify")[1]
        self.assertRegex(said, "release/sdk/kiln.exe: its signature does not verify")
        self.assertNotIn("kilnctl.exe", said)

    def test_without_the_private_file(self):
        self.dep({"cook-helper/cook-helpers/kiln-soundcook.exe": pe(b"cook")})
        os.remove(f"{self.t}/private.toml")
        self.refused("cook-helper", "the private file .* cannot be read")
        self.assertEqual("INFRA", json.loads(self.read("report.json"))["verdict"])

    def test_verify_sees_what_was_changed(self):
        self.dep({"cook-helper/cook-helpers/kiln-soundcook.exe": pe(b"cook")})
        path = "out/cook-helpers/kiln-soundcook.exe"
        self.good("cook-helper")
        good, rows = self.read(path), self.read("out/signed.jsonl")
        other = bytearray(good)
        other[0x200] ^= 1
        for name, data, why in ((path, pe(b"cook"), "has no signature"), (path, bytes(other), "another program"),
                                (path, good.replace(b"made-up signature", b"another signature"), r"another SHA-256"),
                                ("out/more.exe", b"x", "more.exe is here, and nobody asked for it"),
                                ("out/signed.jsonl", rows * 2, "does not name the files that were asked for")):
            with self.subTest(why):
                was = self.read(name) if os.path.exists(f"{self.t}/{name}") else None
                self.put(name, data)
                code, text = self.run_("cook-helper", "--verify")
                self.assertEqual(1, code)
                self.assertRegex(text, why)
                os.remove(f"{self.t}/{name}") if was is None else self.put(name, was)
        self.assertEqual(0, self.run_("cook-helper", "--verify")[0])

    def test_a_signer_that_gives_another_program(self):
        self.dep({"cook-helper/cook-helpers/kiln-soundcook.exe": pe(b"cook")})
        self.put("state/other", "")
        self.assertEqual(0, self.run_("cook-helper")[0])
        self.assertRegex(self.run_("cook-helper", "--verify")[1], "another program than the one that was to be signed")

    # ---- the updater's key

    def for_updater(self):
        self.dep({"setup-direct/setup.exe": pe(b"Nullsoft setup"), "setup-nexus/setup.exe": pe(b"Nullsoft nexus"),
                  f"launcher-appimage/release/linux/kiln-launcher_{V}_amd64.AppImage": b"\x7fELF\x02\x01\x01\0AI\x02 the launcher",
                  "fetch-launcher-bun/bun.tar": zero_tar()})
        self.good("setup-direct", out="dep/sign-setup-direct")
        self.good("setup-nexus", out="nexus")

    def test_updater(self):
        self.for_updater()
        self.good("updater")
        rows = [json.loads(x) for x in self.read("out/signed.jsonl").splitlines()]
        self.assertEqual(["path", "t", "updater"], sorted(rows[0]))
        self.assertEqual(self.read("home/updater.pub"), self.read("out/updater.pub"))
        for x in (f"linux/kiln-launcher_{V}_amd64.AppImage", f"windows/kiln-launcher_{V}_x64-setup.exe"):
            self.assertTrue(self.read(f"out/release/{x}.sig"))
        self.assertNotIn(b"the password", b"".join(self.read(f"out/{x}") for x in ("signed.jsonl", "updater.pub")))

    def test_updater_takes_only_a_setup_of_this_run(self):
        self.for_updater()
        self.dep({f"sign-setup-direct/release/windows/kiln-launcher_{V}_x64-setup.exe": self.read(f"nexus/release/nexus/windows/kiln-launcher_{V}_x64-setup.exe")})
        code, text = self.run_("updater")
        self.assertEqual(1, code)
        self.assertRegex(text, "REFUSED: .*not a setup this run signed")

    def test_updater_with_another_key_than_the_launchers(self):
        self.for_updater()
        self.good("updater")
        self.put("private.toml", re.sub(r"updater_pub.*\n", "", self.read("private.toml").decode()))   # now it must be the launcher's
        self.assertRegex(self.run_("updater", "--verify")[1], "updater.pub is not the key that the launcher has")
        self.key(seed=2)
        with open(f"{self.t}/out/updater.pub", "wb") as f:
            f.write(self.read("home/updater.pub"))
        self.assertRegex(self.run_("updater", "--verify")[1], "a launcher would refuse this update")

    def test_updater_without_a_password(self):
        self.for_updater()
        os.remove(f"{self.t}/home/updater.key.password")
        code, text = self.run_("updater")
        self.assertEqual("INFRA", json.loads(self.read("report.json"))["verdict"])
        self.assertRegex(text, "^sign: the password of the updater's key cannot be read")
        self.assertNotIn(f"{self.t}/home", text)

    def test_updater_with_a_wrong_password(self):
        self.for_updater()
        self.put("home/updater.key.password", "wrong")
        code, text = self.run_("updater")
        self.assertEqual(1, code)
        self.assertRegex(text, "the updater's key did not sign")
        self.assertNotIn("wrong password", text)


def zero_tar():
    f = io.BytesIO()
    tarfile.open(fileobj=f, mode="w").close()
    return f.getvalue()


if __name__ == "__main__":
    unittest.main()
