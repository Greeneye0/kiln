#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""A release built on a rented machine (tools/release/remote-build.sh): what its signing relay signs and what it refuses,
and the whole way of a request with a stand-in for SSH, the signer and tools/run's folders. No key, no network.
Run: python3 -I tools/release/test_remote_release.py"""
import fcntl, json, os, struct, subprocess, sys, tempfile, textwrap, time, unittest, zipfile
here = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(here, "lib"))
import sign_relay as sr


def pe(body=b"", cert=b""):
    """The smallest PE32+ file with a certificate table entry; body is what tells two apart."""
    h = bytearray(0x200)
    h[0:2] = b"MZ"
    struct.pack_into("<I", h, 0x3C, 0x80)
    h[0x80:0x84] = b"PE\0\0"
    struct.pack_into("<H", h, 0x80 + 20, 240)
    struct.pack_into("<H", h, 0x80 + 24, 0x20B)
    b = bytes(h) + body
    b += bytes(-len(b) % 8)
    if cert:
        b = bytearray(b)
        struct.pack_into("<II", b, 0x80 + 24 + 112 + 32, len(b), len(cert))
        b = bytes(b) + cert
    return b


W, O = "/mnt/x/work", "/srv/kiln-release/1.0.0/out"
REL = W + "/cargo/x86_64-pc-windows-msvc/release/"


def policy(foreign=()):
    return sr.Policy(W, O, "1.0.0", {"kiln/core/kiln-core.dll", "dxgi.dll"}, {sr.sha(sr.content(b)) for b in foreign})


class PolicyTest(unittest.TestCase):
    def ok(self, p, path, data): self.assertEqual("", p.check(path, data))
    def no(self, p, path, data, why): self.assertIn(why, p.check(path, data))

    def test_own_files_once(self):
        p = policy()
        for f in (W + "/win-bin/kiln.exe", W + "/cook-helpers/kiln-soundcook.exe", W + "/stage/core/kiln/core/kiln-core.dll",
                  W + "/stage/proxy/dxgi.dll", O + "/sdk/library-check/Kiln.Api.dll"):
            self.ok(p, f, pe(b"a"))
            self.no(p, f, pe(b"b"), "1 time(s) in this run already")
        self.ok(p, REL + "kiln-launcher.exe", pe(b"direct"))
        self.ok(p, REL + "kiln-launcher.exe", pe(b"nexus"))
        self.no(p, REL + "kiln-launcher.exe", pe(b"third"), "2 time(s)")

    def test_other_paths(self):
        p = policy()
        for f in ("/tmp/evil.exe", "/tmp/makensisAAAAAAA", W + "/stage/core/kiln/core/other.dll", W + "/stage/kiln-core.dll",
                  W + "/win-bin/x.exe", W + "2/win-bin/kiln.exe", O + "/windows/kiln-launcher_1.0.0_x64-setup.exe",
                  REL + "bundle/nsis/Kiln Launcher_2.0.0_x64-setup.exe", O + "/sdk/library-check/x/Kiln.Api.dll",
                  W + "/stage/core/kiln/dotnet/hostfxr.dll"):
            self.no(p, f, pe(b"a"), "not on the list")
        self.no(p, W + "/stage/../win-bin/kiln.exe", pe(b"a"), "not a plain path")
        self.no(p, "win-bin/kiln.exe", pe(b"a"), "not a plain path")

    def test_content(self):
        p = policy()
        self.no(p, W + "/win-bin/kiln.exe", b"\x7fELF" + bytes(600), "not a PE file")
        self.no(p, W + "/win-bin/kiln.exe", pe(b"a", b"somebody else"), "not from this run")
        setup = REL + "bundle/nsis/Kiln Launcher_1.0.0_x64-setup.exe"
        self.no(p, setup, pe(b"a"), "not an NSIS program")
        self.ok(p, setup, pe(b"Nullsoft.NSIS.exehead"))
        for n in "ab":
            self.ok(p, "/tmp/makensisAbcde" + n, pe(b"Nullsoft"))
        self.no(p, "/tmp/makensisAbcdec", pe(b"Nullsoft"), "third uninstaller")

    def test_foreign_files_only_with_known_bytes(self):
        # the PC's copy has its own signature: the bytes count, not the signature
        p = policy([pe(b"python", b"the foundation's")])
        f = W + "/src/.cache/python-win-x64/root/python3.dll"
        self.ok(p, f, pe(b"python"))
        self.no(p, f, pe(b"pythoN"), "not the file this PC has")
        self.no(p, REL + "nsis/x64/Plugins/x86-unicode/System.dll", pe(b"else"), "not the file this PC has")

    def test_audit(self):
        with tempfile.TemporaryDirectory() as d:
            os.mkdir(d + "/out")
            mine, not_mine = pe(b"m", b"sig-mine"), pe(b"n", b"sig-else")
            with zipfile.ZipFile(d + "/out/r.zip", "w") as z:
                z.writestr("kiln/core/kiln-core.dll", mine)
                z.writestr("kiln/dotnet/hostfxr.dll", not_mine)  # Microsoft's
                z.writestr("kiln/core/unsigned.dll", pe(b"u"))
            open(d + "/log", "w").write(json.dumps({"path": "x", "out": sr.sha(mine)}) + "\n")
            quiet = dict(stdout=subprocess.DEVNULL)
            cmd = [sys.executable, "-I", here + "/lib/sign_relay.py", "audit", d + "/out", d + "/log"]
            self.assertEqual(0, subprocess.run(cmd, **quiet).returncode)
            open(d + "/out/kiln.exe", "wb").write(not_mine)
            self.assertEqual(1, subprocess.run(cmd, **quiet).returncode)


class RelayTest(unittest.TestCase):
    """The job of the machine is a script here; `ssh` runs its command on this machine."""

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        d = self.d = os.path.realpath(self.tmp.name)
        self.work, self.out = d + "/vm/work", d + "/vm/out"
        for n in ("tools/.run", "tools/.hz2", "tmp", "bin", "vm/relay/req", "vm/relay/resp", "vm/work/win-bin", "vm/work/stage/a",
                  "vm/out/linux", "home/kiln-runner/jobs", "pc"):
            os.makedirs(f"{d}/{n}")
        open(d + "/tools/.hz2/slots", "w").write("3\n")
        self.file("bin/ssh", 'shift\nexport HOME=%s/home\nexec bash -c "$*"\n' % d)
        self.file("bin/signer", 'for f in "$@"; do python3 -I %s/bin/sign.py "$f" || exit 1; done\n' % d)
        self.file("bin/sign.py", textwrap.dedent('''\
            import struct, sys
            b = bytearray(open(sys.argv[1], "rb").read())
            struct.pack_into("<II", b, 0x80 + 24 + 112 + 32, len(b), 16)
            open(sys.argv[1], "wb").write(bytes(b) + b"test-signature!!")
            '''), False)
        self.file("bin/tauri", 'f=${@: -1}; [[ $TAURI_SIGNING_PRIVATE_KEY_PASSWORD == pw ]] && echo "sig of $(basename "$f")" >"$f.sig"\n')
        open(d + "/pc/key", "w").write("k")
        open(d + "/pc/key.password", "w").write("pw\n")
        with zipfile.ZipFile(d + "/pc/last.zip", "w") as z:
            z.writestr("dxgi.dll", b"")
        self.procs = []
        self.addCleanup(lambda: [(p.kill(), p.wait()) for p in self.procs if p.poll() is None])

    def file(self, name, text, sh=True):
        with open(f"{self.d}/{name}", "w") as f:
            f.write("#!/usr/bin/env bash\n" * sh + text)
        os.chmod(f"{self.d}/{name}", 0o755)

    def start(self, script, started=True):
        """The build job (it begins when whole.json names it) and the relay."""
        d = self.d
        env = {"PATH": os.environ["PATH"], "KILN_SIGN_RELAY": d + "/vm/relay", "KILN_SIGN_RELAY_TIMEOUT": "40", "HOME": d + "/home"}
        job = subprocess.Popen(["bash", "-c", f'until [[ -e {d}/go ]]; do sleep 0.05; done\nsource {here}/lib/sign-relay.sh\n{script}'],
                               env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
        self.procs.append(job)
        self.whole(job.pid, started)
        c = {"ssh": ["bash", d + "/bin/ssh"], "host": "vm", "signer": [d + "/bin/signer"], "runner": "hz2", "tools": d + "/tools",
             "relay": d + "/vm/relay", "vm_work": self.work, "vm_out": self.out, "out": d + "/pc/out", "version": "1.0.0",
             "tmp": d + "/tmp", "log": d + "/pc/signed.jsonl", "pid": job.pid, "last_runtime": d + "/pc/last.zip", "allow_new": [],
             "foreign_zips": [], "foreign_dirs": [], "key": d + "/pc/key", "tauri": [d + "/bin/tauri"]}
        json.dump(c, open(d + "/pc/relay.json", "w"))
        relay = subprocess.Popen([sys.executable, "-I", here + "/lib/sign_relay.py", "serve", d + "/pc/relay.json"],
                                 stdout=open(d + "/pc/relay.log", "w"), stderr=subprocess.STDOUT)
        self.procs.append(relay)
        open(d + "/go", "w").close()
        return job, relay

    def whole(self, pid, started=True):
        json.dump({"runner": "hz2", "pid": pid, "slot": 2, "started": 1.0 if started else None}, open(self.d + "/tools/.run/whole.json", "w"))

    def log(self): return open(self.d + "/pc/relay.log").read()

    def until(self, cond):
        end = time.time() + 20
        while not cond():
            self.assertLess(time.time(), end, self.log())
            time.sleep(0.05)

    def lock(self, path):
        f = open(path, "a")
        self.addCleanup(f.close)
        fcntl.flock(f, fcntl.LOCK_EX | fcntl.LOCK_NB)
        return f

    def test_signs_and_refuses(self):
        exe, dll, app = self.work + "/win-bin/kiln.exe", self.work + "/stage/a/dxgi.dll", self.out + "/linux/kiln-launcher_1.0.0_amd64.AppImage"
        open(exe, "wb").write(pe(b"exe"))
        open(dll, "wb").write(pe(b"dll"))
        open(app, "wb").write(b"\x7fELF app")
        open(self.work + "/other.exe", "wb").write(pe(b"other"))
        job, relay = self.start(f'relay_sign authenticode "{exe}" "{dll}" && relay_sign updater "{app}" && echo signed\n'
                                f'relay_sign authenticode "{self.work}/other.exe" || echo refused')
        said = job.communicate(timeout=40)[0]
        self.assertEqual(0, relay.wait(timeout=20), self.log())
        self.assertIn("\nsigned\n", said)
        self.assertRegex(said, r"did not sign: .*other\.exe: not on the list[^\n]*\nrefused\n$")
        self.assertTrue(open(exe, "rb").read().endswith(b"test-signature!!"))
        self.assertTrue(open(dll, "rb").read().endswith(b"test-signature!!"))
        self.assertFalse(sr.has_signature(open(self.work + "/other.exe", "rb").read()))
        self.assertEqual("sig of kiln-launcher_1.0.0_amd64.AppImage\n", open(app + ".sig").read())
        rows = [json.loads(l) for l in open(self.d + "/pc/signed.jsonl")]
        self.assertEqual([exe, dll, app], [r["path"] for r in rows])
        self.assertEqual(sr.sha(open(exe, "rb").read()), rows[0]["out"])
        self.assertEqual([], os.listdir(self.d + "/tmp"))

    def test_the_signers_words_stay_on_the_pc(self):
        exe = self.work + "/win-bin/kiln.exe"
        with open(exe, "wb") as f:
            f.write(pe(b"exe"))
        self.file("bin/signer", 'echo "tenant 1234" >&2; exit 1\n')
        job, relay = self.start(f'relay_sign authenticode "{exe}" || echo refused')
        said = job.communicate(timeout=40)[0]
        relay.wait(timeout=20)
        self.assertIn("signing failed on the PC\nrefused\n", said)
        self.assertNotIn("tenant", said)
        self.assertIn("tenant 1234", self.log())

    def test_nothing_is_signed_beside_another_job(self):
        exe = self.work + "/win-bin/kiln.exe"
        open(exe, "wb").write(pe(b"exe"))
        locks = [f"{self.d}/tools/.hz2/{i}.lock" for i in (1, 2, 3)]
        own, other = self.lock(locks[1]), self.lock(locks[2])         # 2 is the build's own slot (tools/run holds it)
        there = self.lock(self.d + "/home/kiln-runner/jobs/s3.lock")
        self.lock(self.d + "/home/kiln-runner/jobs/s90.lock")         # the build itself
        job, relay = self.start(f'relay_sign authenticode "{exe}"', started=False)
        self.until(lambda: "a request waits: the build has not started" in self.log())
        self.lock(locks[0]).close()                                    # it took no slot before the build had its own
        self.whole(job.pid)
        self.until(lambda: "a request waits: 1 other job(s)" in self.log())
        with self.assertRaises(OSError):
            self.lock(locks[0])
        other.close()
        self.until(lambda: "a request waits: s3.lock" in self.log())  # it ended for tools/run, but still runs there
        self.assertFalse(sr.has_signature(open(exe, "rb").read()))
        os.unlink(self.d + "/tools/.run/whole.json")                   # tools/run's reservation ends after 2 hours
        own.close()
        there.close()
        self.assertEqual(0, job.wait(timeout=40), self.log())
        self.assertTrue(sr.has_signature(open(exe, "rb").read()))
        relay.wait(timeout=20)
        self.lock(locks[0])                                            # and gives them back


if __name__ == "__main__":
    unittest.main(warnings="ignore")
