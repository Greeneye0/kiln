# SPDX-License-Identifier: MIT
"""setup-sign.py: what Tauri gets in the place of a signature, and that nothing without one goes into a setup unseen."""
import hashlib
import os
import struct
import subprocess
import sys
import tempfile
import unittest

SCRIPT = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "setup-sign.py")
FREE, SETUP = b"__TAURI_BUNDLE_TYPE_VAR_UNK", b"__TAURI_BUNDLE_TYPE_VAR_NSS"


def sha(data):
    return hashlib.sha256(data).hexdigest()


def program(text, signed=False):
    """A small Windows program with this text in it. Signed as a signer leaves it: filled up to a multiple of 8, a new checksum, the signature at
    its end and its place in the header."""
    head = bytearray(0x200)
    head[:2], head[0x3C:0x40], head[0x80:0x84], head[0x98:0x9A] = b"MZ", struct.pack("<I", 0x80), b"PE\0\0", struct.pack("<H", 0x20B)
    body = text + bytes(-len(text) % 8) if signed else text
    if signed:
        struct.pack_into("<I", head, 0x98 + 64, 4711)
        struct.pack_into("<II", head, 0x98 + 112 + 32, len(head) + len(body), 16)
    return bytes(head) + body + (b"the signature..." if signed else b"")


class SetupSign(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory(prefix="setup-test-")
        self.addCleanup(tmp.cleanup)
        self.t = tmp.name
        self.step("sign-setup-parts", {"plugins/System.dll": b"system", "python/python.exe": b"python"})
        self.step("sign-setup-files", {"direct/kiln-launcher.exe": b"direct", "nexus/kiln-launcher.exe": b"nexus",
                                       "direct/uninstall.exe": b"gone", "nexus/uninstall.exe": b"gone too"})
        self.put("log", b"")

    def put(self, path, data):
        os.makedirs(os.path.dirname(f"{self.t}/{path}"), exist_ok=True)
        with open(f"{self.t}/{path}", "wb") as f:
            f.write(data)
        return f"{self.t}/{path}"

    def read(self, path):
        with open(f"{self.t}/{path}", "rb") as f:
            return f.read()

    def step(self, name, files):
        for path, text in files.items():
            self.put(f"dep/{name}/signed/{path}", program(text, signed=True))

    def run_(self, *args, **env):
        r = subprocess.run([sys.executable, SCRIPT, *args], capture_output=True, text=True, env={
            **os.environ, "KILN_SETUP_SIGNED": f"{self.t}/dep", "KILN_SETUP_LOG": f"{self.t}/log", "SOURCE_DATE_EPOCH": "1700000000", **env})
        return r.returncode, r.stdout + r.stderr

    def sign(self, word, name, data, **env):
        path = self.put(f"tauri/{name}", data)
        code, text = self.run_(word, path, KILN_SETUP_UNINSTALLER=f"{self.t}/kept/uninstall.exe", **env)
        self.assertEqual(0, code, text)
        return self.read(f"tauri/{name}")

    def test_mark(self):
        a, b = self.put("in.exe", b"MZ.." + FREE + b".."), f"{self.t}/new/out.exe"
        self.assertEqual(0, self.run_("mark", a, b)[0])
        self.assertEqual(b"MZ.." + SETUP + b"..", self.read("new/out.exe"))
        for data, times in ((b"MZ" + SETUP, 0), (b"MZ" + FREE * 2, 2)):
            code, text = self.run_("mark", self.put("in.exe", data), b)
            self.assertEqual(1, code)
            self.assertIn(f"{times} times, not once", text)

    def test_a_whole_setup(self):
        for name, data in (("kiln-launcher.exe", b"direct"), ("python.exe", b"python"), ("System.dll", b"system"), ("makensisAb12xZ", b"gone")):
            self.assertEqual(program(data, signed=True), self.sign("setup", name, program(data)))
        self.assertEqual(1700000000, os.stat(f"{self.t}/tauri/python.exe").st_mtime)
        self.assertEqual(b"the setup", self.sign("setup", "Kiln Launcher_1_x64-setup.exe", b"the setup"))
        code, text = self.run_("all", "direct")
        self.assertEqual((0, "4 signed files are in the direct setup\n"), (code, text))

    def test_a_signed_file_that_is_not_in_the_setup(self):
        self.sign("setup", "kiln-launcher.exe", program(b"direct"))
        self.sign("setup", "python.exe", program(b"python"))
        code, text = self.run_("all", "direct")
        self.assertEqual(1, code)
        for part in ("plugins/System.dll", "direct/uninstall.exe"):
            self.assertIn(part, text)
        self.assertNotIn("nexus/", text)

    def test_an_uninstaller_that_both_setups_have(self):
        """One signature under two names: each setup misses it under its own."""
        self.step("sign-setup-files", {"direct/uninstall.exe": b"gone", "nexus/uninstall.exe": b"gone"})
        for kind in ("direct", "nexus"):
            with self.subTest(kind):
                self.put("log", b"")
                for name, data in (("kiln-launcher.exe", kind.encode()), ("python.exe", b"python"), ("System.dll", b"system")):
                    self.sign("setup", name, program(data))
                code, text = self.run_("all", kind)
                self.assertEqual(1, code, text)
                self.assertIn(f"/signed/{kind}/uninstall.exe", text)
                self.sign("setup", "makensisAb12xZ", program(b"gone"))
                self.assertEqual((0, f"4 signed files are in the {kind} setup\n"), self.run_("all", kind))

    def test_the_same_uninstaller_signed_twice(self):
        """Real signatures hold the time: one uninstaller for both setups comes back as two files, and each setup takes its own."""
        own = {}
        for kind in ("direct", "nexus"):
            data = program(b"gone", signed=True)[:-16] + f"signed {kind}".ljust(16).encode()
            own[kind] = self.read(os.path.relpath(self.put(f"dep/sign-setup-files/signed/{kind}/uninstall.exe", data), self.t))
        self.assertNotEqual(own["direct"], own["nexus"])
        for kind in ("direct", "nexus"):
            with self.subTest(kind):
                self.put("log", b"")
                for name, data in (("kiln-launcher.exe", kind.encode()), ("python.exe", b"python"), ("System.dll", b"system")):
                    self.sign("setup", name, program(data), KILN_SETUP_KIND=kind)
                self.assertEqual(own[kind], self.sign("setup", "makensisAb12xZ", program(b"gone"), KILN_SETUP_KIND=kind))
                self.assertEqual((0, f"4 signed files are in the {kind} setup\n"), self.run_("all", kind))

    def test_unknown_bytes_end_the_build(self):
        for word, name in (("setup", "makensisAb12xZ"), ("setup", "kiln-launcher.exe"), ("setup", "new.dll"), ("uninstaller", "new.dll")):
            for data in (b"other bytes", program(b"other bytes")):
                with self.subTest(f"{word} {name}", program=data[:2] == b"MZ"):
                    path = self.put(f"tauri/{name}", data)
                    code, text = self.run_(word, path)
                    self.assertEqual(1, code)
                    self.assertIn(f"REFUSED: Tauri wants a signature for {path} (SHA-256 {sha(data)})", text)
                    self.assertEqual(b"", self.read("log"))

    def test_the_setup_made_for_its_uninstaller(self):
        signed = program(b"system", signed=True)
        self.assertEqual(signed, self.sign("uninstaller", "System.dll", program(b"system")))
        self.assertEqual(signed, self.sign("uninstaller", "System.dll", signed), "it was put in place before")
        self.assertEqual(b"empty", self.sign("uninstaller", "kiln-launcher.exe", b"empty"))
        self.assertEqual(b"new uninstaller", self.sign("uninstaller", "makensisAb12xZ", b"new uninstaller"))
        self.assertEqual(b"new uninstaller", self.read("kept/uninstall.exe"))

    def test_the_folders_in_one_order(self):
        script = 'Section\r\n    CreateDirectory "$INSTDIR\\runtime"\r\n    CreateDirectory "$INSTDIR\\python"\r\n    File x\r\nCreateDirectory "$INSTDIR\\a"\r\n'
        self.assertEqual(0, self.run_("makensis", "/bin/true", "-V2", self.put("x.nsi", script.encode()))[0])
        self.assertEqual(script.replace("runtime", "?").replace("python", "runtime").replace("?", "python"), self.read("x.nsi").decode())

    def test_a_signing_step_whose_files_are_not_all_there(self):
        os.remove(f"{self.t}/dep/sign-setup-parts/signed/python/python.exe")
        code, text = self.run_("setup", self.put("tauri/python.exe", program(b"python")))
        self.assertEqual(1, code)
        self.assertIn("no signing step has signed these bytes", text)

    def test_a_signed_file_that_is_no_program(self):
        self.put("dep/sign-setup-parts/signed/plugins/list.txt", b"text")
        code, text = self.run_("setup", self.put("tauri/x.dll", program(b"x")))
        self.assertEqual(1, code)
        self.assertIn("plugins/list.txt is not a program", text)

    def test_the_list_with_the_time_in_it_is_not_asked(self):
        self.assertFalse(os.path.exists(f"{self.t}/dep/sign-setup-parts/signed.jsonl"))   # steps.toml: the setups take signed/** alone
        self.sign("setup", "python.exe", program(b"python"))

    def test_without_a_signing_step(self):
        code, text = self.run_("setup", self.put("tauri/x.dll", b"x"), KILN_SETUP_SIGNED=f"{self.t}/tauri")
        self.assertEqual(1, code)
        self.assertIn("no signing step before this one", text)


if __name__ == "__main__":
    unittest.main()
