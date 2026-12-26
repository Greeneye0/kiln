#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""A release built on a rented machine (tools/release/remote-build.sh): what its signing relay signs and what it refuses,
the whole way of a request with a stand-in for SSH, the signer and tools/run's folders, and how the folder comes back. No key,
no network.
Run: python3 -I tools/release/test_remote_release.py"""
import contextlib, fcntl, io, json, os, re, shutil, struct, subprocess, sys, tarfile, tempfile, textwrap, time, unittest, zipfile
from pathlib import Path
from unittest import mock
here = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(here, "lib"))
import compare_release, pe_equiv
import sign_relay as sr

APP = b"\x7fELF\x02\x01\x01\0AI\x02"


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


class NewRuntimeFilesTest(unittest.TestCase):
    """remote-build.sh's preflight: a program the runtime will hold that the last release's did not have is named before
    anything is built (the relay would refuse it in the middle of the build)."""
    def tree(self, d):
        def write(path, text=""):
            os.makedirs(os.path.dirname(f"{d}/{path}"), exist_ok=True)
            with open(f"{d}/{path}", "w") as f:
                f.write(text)
        write("native/services/items/CMakeLists.txt", "kiln_service(items a.cpp)\n")
        write("native/services/creature_control/CMakeLists.txt", "# x\nkiln_service(creature-control b.cpp)\n")
        write("native/services/labbot/CMakeLists.txt", "kiln_service(labbot c.cpp)\n")   # never in a runtime
        write("native/services/notes/README.md")                                          # no target
        write("native/plugins/flame/CMakeLists.txt", "add_library(kiln-flame SHARED f.cpp)\n")
        write("native/plugins/compat/CMakeLists.txt", "# Builds no plugin\n")
        write("native/plugins/emf/lua/CMakeLists.txt")
        write("managed/services/Kiln.Items/Kiln.Items.csproj", "<Project/>")
        for sha, verified in (("a" * 64, True), ("b" * 64, False)):
            write(f"sigdb/types/client/{sha}.json", json.dumps({"schema": 2, "side": "client", "exe_sha256": sha}))
            write(f"sigdb/builds/client/{sha}.json", json.dumps({"verified": verified}))

    def run_it(self, d, held, *allowed):
        with zipfile.ZipFile(d + "/last.zip", "w") as z:
            for n in held:
                z.writestr(n, b"x")
        return subprocess.run([sys.executable, "-I", here + "/lib/sign_relay.py", "new-files", d, d + "/last.zip", *allowed],
                              capture_output=True, text=True)

    HELD = ["kiln/services/kiln-items.dll", "kiln/services/kiln-creature-control.dll", "kiln/plugins/kiln-flame.dll",
            "kiln/plugins/emf-lua/lua.dll", "kiln/host/Kiln.Items.dll", "kiln/host/game/client-aaaaaaaaaaaa/Kiln.Game.dll"]

    def test_nothing_new(self):
        with tempfile.TemporaryDirectory() as d:
            self.tree(d)
            r = self.run_it(d, self.HELD)
            self.assertEqual((0, ""), (r.returncode, r.stderr))

    def test_what_is_new_is_named_with_the_setting_to_give(self):
        with tempfile.TemporaryDirectory() as d:
            self.tree(d)
            held = [n for n in self.HELD if "flame" not in n and "Items.dll" not in n and "Game" not in n]
            r = self.run_it(d, held)
            self.assertEqual(1, r.returncode, r.stderr)
            self.assertIn('KILN_REMOTE_SIGN_NEW="kiln/host/Kiln.Items.dll kiln/host/game/client-aaaaaaaaaaaa/Kiln.Game.dll '
                          'kiln/plugins/kiln-flame.dll"', r.stderr)

    def test_what_is_allowed_already_is_not_asked_again_and_stays_in_the_setting(self):
        with tempfile.TemporaryDirectory() as d:
            self.tree(d)
            held = [n for n in self.HELD if "flame" not in n and "Items.dll" not in n]
            r = self.run_it(d, held, "kiln/plugins/kiln-flame.dll", "kiln/host/Kiln.Items.dll")
            self.assertEqual(0, r.returncode, r.stderr)
            r = self.run_it(d, held, "kiln/plugins/kiln-flame.dll")
            self.assertEqual(1, r.returncode, r.stderr)
            self.assertIn('KILN_REMOTE_SIGN_NEW="kiln/host/Kiln.Items.dll kiln/plugins/kiln-flame.dll"', r.stderr)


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

    def test_a_runtime_file_once_in_whatever_stage_folder(self):
        p = policy()
        self.ok(p, W + "/stage/proxy/dxgi.dll", pe(b"a"))
        self.no(p, W + "/stage/another/dxgi.dll", pe(b"b"), "1 time(s) in this run already")

    def test_names_of_a_request(self):
        p, f = policy(), W + "/win-bin/kiln.exe"
        self.assertEqual("", p.names([f, W + "/stage/proxy/dxgi.dll"]))
        self.assertIn("1 time(s)", p.names([f, f]))
        self.assertIn("without a file", p.names([]))
        self.assertIn("not on the list", p.names([f, "/etc/passwd"]))
        self.ok(p, f, pe(b"a"))  # judging names counts nothing

    def test_bytes_hidden_behind_a_signature_entry(self):
        # known bytes with others in the middle, which the certificate entry calls a signature: Windows would load them
        good = pe(b"python" * 40)
        evil = bytearray(good[:0x200] + b"evil" * 4 + good[0x200:])
        struct.pack_into("<II", evil, 0x80 + 24 + 112 + 32, 0x200, 16)
        with self.assertRaises(ValueError):
            pe_equiv.unsigned(bytes(evil))
        p = policy([good])
        self.no(p, W + "/src/.cache/python-win-x64/root/python3.dll", bytes(evil), "with its signature at the end")
        self.assertFalse(compare_release.pe_same(good, bytes(evil)))

    def test_updater_key(self):
        p = policy()
        exe, setup, app = pe(b"exe", b"sig-of-1"), pe(b"setup", b"sig-of-2"), APP + b"app"
        p.made = {sr.sha(exe): W + "/win-bin/kiln.exe", sr.sha(setup): REL + "bundle/nsis/Kiln Launcher_1.0.0_x64-setup.exe"}
        self.assertIn("not a setup this run signed", p.check_updater("windows", "f", exe))  # signed by this run, but no setup
        self.assertIn("not a setup this run signed", p.check_updater("windows", "f", pe(b"x")))
        self.assertIn("not an AppImage", p.check_updater("linux", "f", b"\x7fELF" + bytes(20)))
        for sub, data in (("windows", setup), ("linux", app)):
            self.assertEqual("", p.check_updater(sub, "f", data))
            self.assertIn("in this run already", p.check_updater(sub, "f", data))

    def test_foreign_files_only_with_known_bytes(self):
        # the PC's copy has its own signature: the bytes count, not the signature
        p = policy([pe(b"python", b"the foundation's")])
        f = W + "/src/.cache/python-win-x64/root/python3.dll"
        self.ok(p, f, pe(b"python"))
        self.no(p, f, pe(b"pythoN"), "not the file this PC has")
        self.no(p, REL + "nsis/x64/Plugins/x86-unicode/System.dll", pe(b"else"), "not the file this PC has")
        for name in ("python3.dll", "python.exe"):              # release.sh's copies, asked for together: once each
            self.ok(p, W + "/signed-once/new/" + name, pe(b"python"))
            self.no(p, W + "/signed-once/new/" + name, pe(b"python"), "1 time(s)")
        self.no(p, W + "/signed-once/new/System.dll", pe(b"else"), "not the file this PC has")
        self.no(p, W + "/signed-once/kept/python3.dll", pe(b"python"), "not on the list")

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
            for name, data in (("kiln.exe", not_mine), ("x-setup.exe", pe(b"unsigned")), ("a.AppImage.sig", b"s")):
                with open(d + "/out/" + name, "wb") as f:
                    f.write(data)
                self.assertEqual(1, subprocess.run(cmd, **quiet).returncode, name)
                os.unlink(d + "/out/" + name)
            for name, data, want in (("kiln/core/kiln-core.dll", mine, 0), ("kiln/dotnet/hostfxr.dll", not_mine, 0), ("dxgi.dll", not_mine, 1)):
                b = io.BytesIO()                                       # the runtime as the direct launchers download it
                with tarfile.open(fileobj=b, mode="w") as t:
                    i = tarfile.TarInfo(name)
                    i.size = len(data)
                    t.addfile(i, io.BytesIO(data))
                with open(d + "/out/r.tar.zst", "wb") as f:
                    subprocess.run(["zstd", "-qc"], input=b.getvalue(), stdout=f, check=True)
                self.assertEqual(want, subprocess.run(cmd, **quiet).returncode, name)
            os.unlink(d + "/out/r.tar.zst")
            open(d + "/out/a.AppImage", "wb").write(APP)
            open(d + "/out/a.AppImage.sig", "w").write("s")
            open(d + "/log", "a").write(json.dumps({"path": "a", "updater": sr.sha(APP)}) + "\n")
            self.assertEqual(0, subprocess.run(cmd, **quiet).returncode)


class RelayTest(unittest.TestCase):
    """The job of the machine is a script here; `ssh` runs its command on this machine."""
    name = "1.0.0"

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        d = self.d = os.path.realpath(self.tmp.name)
        self.work, self.out = d + "/vm/work", d + "/vm/out"
        for n in ("tools/.run", "tools/.hz2", "tmp", "bin", "vm/relay/req", "vm/relay/resp", "vm/work/win-bin", "vm/work/stage/a",
                  "vm/out/linux", "home/kiln-runner/jobs", "pc"):
            os.makedirs(f"{d}/{n}")
        open(d + "/tools/.hz2/slots", "w").write("3\n")
        self.file("bin/ssh", 'shift\nexport HOME=%s/home\n'
                  '[[ $* != "rsync --server"* || $* == *--sender* || ! -e %s/cut ]] || { rm %s/cut; exit 255; }\n'
                  'exec bash -c "$*"\n' % (d, d, d))
        self.file("bin/signer", 'for f in "$@"; do python3 -I %s/bin/sign.py "$f" || exit 1; done\n' % d)
        self.file("bin/sign.py", textwrap.dedent('''\
            import struct, sys
            b = bytearray(open(sys.argv[1], "rb").read())
            struct.pack_into("<II", b, 0x80 + 24 + 112 + 32, len(b), 16)
            open(sys.argv[1], "wb").write(bytes(b) + b"test-signature!!")
            '''), False)
        self.file("bin/tauri", 'f=${@: -1}; [[ $TAURI_SIGNING_PRIVATE_KEY_PASSWORD == pw ]] && echo "sig of $(basename "$f") for $6" >"$f.sig"\n')
        open(d + "/pc/key", "w").write("k")
        open(d + "/pc/key.password", "w").write("pw\n")
        with zipfile.ZipFile(d + "/pc/last.zip", "w") as z:
            z.writestr("dxgi.dll", b"")
        self.more = {}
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
                               env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, start_new_session=True)
        self.procs.append(job)
        self.whole(job.pid, started)
        c = {"ssh": ["bash", d + "/bin/ssh"], "host": "vm", "signer": [d + "/bin/signer"], "runner": "hz2", "tools": d + "/tools",
             "relay": d + "/vm/relay", "vm_work": self.work, "vm_out": self.out, "out": d + "/pc/out", "version": "1.0.0",
             "name": self.name, "build_id": self.name.replace("-beta", "+beta"),
             "tmp": d + "/tmp", "log": d + "/pc/signed.jsonl", "pid": job.pid, "last_runtime": d + "/pc/last.zip", "allow_new": [],
             "foreign_zips": [], "foreign_dirs": [d + "/pc/others"], "key": d + "/pc/key", "tauri": [d + "/bin/tauri"], **self.more}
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
        open(app, "wb").write(APP + b"app")
        open(self.work + "/other.exe", "wb").write(pe(b"other"))
        job, relay = self.start(f'relay_sign authenticode "{exe}" "{dll}" && relay_sign updater "{app}" && echo signed\n'
                                f'relay_sign authenticode "{self.work}/other.exe" || echo refused')
        said = job.communicate(timeout=40)[0]
        self.assertEqual(3, relay.wait(timeout=20), self.log())         # it refused something: no good build
        self.assertIn("\nsigned\n", said)
        self.assertRegex(said, r"did not sign: .*other\.exe: not on the list[^\n]*\nrefused\n$")
        self.assertTrue(open(exe, "rb").read().endswith(b"test-signature!!"))
        self.assertTrue(open(dll, "rb").read().endswith(b"test-signature!!"))
        self.assertFalse(sr.has_signature(open(self.work + "/other.exe", "rb").read()))
        self.assertEqual("sig of kiln-launcher_1.0.0_amd64.AppImage for 1.0.0\n", open(app + ".sig").read())
        rows = [json.loads(l) for l in open(self.d + "/pc/signed.jsonl")]
        self.assertEqual([exe, dll, app], [r["path"] for r in rows])
        self.assertEqual(sr.sha(open(exe, "rb").read()), rows[0]["out"])
        self.assertFalse(os.path.exists(self.d + "/tmp"))
        self.assertEqual(APP + b"app", open(self.d + "/pc/out/linux/" + os.path.basename(app), "rb").read())

    def test_a_test_builds_files(self):
        self.name = "1.0.0-beta.3"
        app, setup = self.out + "/linux/kiln-launcher_1.0.0-beta.3_amd64.AppImage", self.work + "/cargo/x86_64-pc-windows-msvc/release/bundle/nsis"
        final = self.out + "/linux/kiln-launcher_1.0.0_amd64.AppImage"  # the release's own name is not this build's
        os.makedirs(setup)
        os.makedirs(self.out + "/windows")
        setup += "/Kiln Launcher_1.0.0_x64-setup.exe"                   # the bundler knows the version only
        for f, b in ((app, APP + b"app"), (final, APP + b"app"), (setup, pe(b"Nullsoft"))):
            with open(f, "wb") as o:
                o.write(b)
        exe = self.out + "/windows/kiln-launcher_1.0.0-beta.3_x64-setup.exe"
        job, relay = self.start(f'relay_sign authenticode "{setup}" && cp "{setup}" "{exe}" && relay_sign updater "{app}" && relay_sign updater "{exe}" '
                                f'&& echo signed\nrelay_sign updater "{final}" || echo refused')
        said = job.communicate(timeout=40)[0]
        self.assertEqual(3, relay.wait(timeout=20), self.log())
        self.assertIn("\nsigned\n", said)
        self.assertRegex(said, r"not a file the updater key signs\nrefused\n$")
        for f in (app, exe):
            self.assertEqual(f"sig of {os.path.basename(f)} for 1.0.0+beta.3\n", open(f + ".sig").read())
    def test_the_updater_key_and_a_file_that_came_early(self):
        """KILN_PIPE_STAGES with the word files: the copy here is signed when it is the file that the machine asks for, and only then."""
        name = "kiln-launcher_1.0.0_amd64.AppImage"
        there, here_ = f"{self.out}/linux/{name}", f"{self.d}/pc/out/linux/{name}"
        self.more = {"early": True}
        self.file("bin/ssh", f'shift\nexport HOME={self.d}/home\necho "$*" >>{self.d}/asked\nexec bash -c "$*"\n')
        os.makedirs(os.path.dirname(here_))
        for what, copy, fetched in (("the same file", APP + b"app", 0), ("half of it", APP, 1), ("no file", None, 1)):
            with self.subTest(what):
                for f in ("go", "asked", "pc/signed.jsonl"):
                    if os.path.exists(f"{self.d}/{f}"):
                        os.unlink(f"{self.d}/{f}")
                shutil.rmtree(self.d + "/vm/relay")
                os.makedirs(self.d + "/vm/relay/req")
                os.makedirs(self.d + "/vm/relay/resp")
                os.makedirs(self.d + "/tmp", exist_ok=True)
                open(there, "wb").write(APP + b"app")
                if copy is None:
                    os.unlink(here_)
                else:
                    open(here_, "wb").write(copy)
                job, relay = self.start(f'relay_sign updater "{there}" && echo signed')
                self.assertEqual("signed\n", job.communicate(timeout=40)[0])
                self.assertEqual(0, relay.wait(timeout=20), self.log())
                self.assertEqual(f"sig of {name} for 1.0.0\n", open(there + ".sig").read())
                asked = [l for l in open(self.d + "/asked") if l.startswith("rsync --server --sender") and l.rstrip().endswith(f"{self.out}/linux/")]
                self.assertEqual(fetched, len(asked), open(self.d + "/asked").read())
                self.assertEqual([{"path": there, "updater": sr.sha(APP + b"app")}],
                                 [{k: json.loads(l)[k] for k in ("path", "updater")} for l in open(self.d + "/pc/signed.jsonl")])
                # the folder is not the relay's then: what came early stays as it is, and nothing gets a name that is not checked yet
                self.assertEqual(copy, open(here_, "rb").read() if os.path.exists(here_) else None)

    def test_only_what_was_asked_for_is_signed(self):
        """The signature is over the bytes that release.sh asked for, whatever becomes of the copy here or of the file there meanwhile."""
        name, mine, other = "kiln-launcher_1.0.0_amd64.AppImage", APP + b"app", APP + b"another"
        there, here_ = f"{self.out}/linux/{name}", f"{self.d}/pc/out/linux/{name}"
        self.more = {"early": True}
        os.makedirs(os.path.dirname(here_))
        self.file("bin/tauri", f'f=${{@: -1}}\n[[ ! -e {self.d}/swap ]] || cp {self.d}/swap {here_}.part && mv {here_}.part {here_}\n'
                               'sha256sum <"$f" | cut -d" " -f1 >"$f.sig"\n')
        ask = f'relay_sign updater "{there}"'
        once = f"{ask} && echo signed"
        # the hash is asked for, and the file is another one when the PC fetches it
        late = f'sha256sum() {{ command sha256sum; cp {self.d}/other "{there}"; }}; {ask}'
        for what, copy, swap, script, said, why in (
                ("the copy here changes while the key signs", "file", True, once, "signed", ""),
                ("a link to another file lies here", "link", False, once, "signed", ""),
                ("another file lies here", "other", False, once, "signed", ""),
                ("the file there changes after it was asked for", None, False, f"{late} || echo refused", "refused", "not the file any more that was asked for"),
                ("nobody says which bytes are meant", None, False, f"sha256sum() {{ :; }}; {ask} || echo refused", "refused", "asked for without its sha256"),
                ("it changes there, and is here as it was asked for", "file", False, f"{late} && echo signed", "signed", ""),
                ("a second one under the same name", "file", False,
                 f'{ask} && echo signed; cp {self.d}/other "{there}"; {ask} || echo refused', "signed refused", "in this run already")):
            with self.subTest(what):
                subprocess.run(["rm", "-rf", *(f"{self.d}/{f}" for f in ("go", "swap", "pc/signed.jsonl", "vm/relay")), here_, there + ".sig"], check=True)
                for f in ("vm/relay/req", "vm/relay/resp", "tmp"):
                    os.makedirs(f"{self.d}/{f}", exist_ok=True)
                for f, data in ((there, mine), (self.d + "/other", other), *([(self.d + "/swap", other)] if swap else [])):
                    open(f, "wb").write(data)
                if copy == "link":
                    os.symlink(self.d + "/other", here_)
                elif copy:
                    open(here_, "wb").write(mine if copy == "file" else other)
                job, relay = self.start(script + "; true")
                self.assertEqual(said.split(), [x for x in job.communicate(timeout=40)[0].splitlines() if x in ("signed", "refused")], self.log())
                self.assertEqual(3 if why else 0, relay.wait(timeout=20), self.log())
                self.assertIn(why, self.log())
                rows = [json.loads(l)["updater"] for l in open(self.d + "/pc/signed.jsonl")]
                self.assertEqual([sr.sha(mine)] if "signed" in said else [], rows)
                if "signed" in said:
                    self.assertEqual(sr.sha(mine), open(there + ".sig").read().strip())

    def others(self):
        """Python's file here and there, asked for by authenticode.sh as in release.sh, twice; then Kiln's own file."""
        os.makedirs(self.d + "/pc/others")
        os.makedirs(self.work + "/signed-once/new")
        f, exe = self.work + "/signed-once/new/python3.dll", self.work + "/win-bin/kiln.exe"
        for p, b in ((self.d + "/pc/others/python3.dll", b"python"), (f, b"python"), (f + ".2", b"python"), (exe, b"exe")):
            with open(p, "wb") as out:
                out.write(pe(b))
        return f, exe, (f"export KILN_SIGNED_ONCE={self.work}/signed-once/kept\nsign() {{ bash {here}/authenticode.sh \"$@\"; }}\n"
                        f'sign sign-once "{f}" && mv "{f}.2" "{f}" && sign sign-once "{f}" && sign sign "{exe}"\n')

    def test_other_peoples_files_go_to_the_signer_that_keeps_them_and_are_asked_for_once(self):
        self.file("bin/once", f'echo "$@" >>{self.d}/pc/once; exec {self.d}/bin/signer "$@"\n')
        self.more = {"signer_once": [self.d + "/bin/once", "sign-once"]}
        self.file("bin/signer", '[[ $1 != sign-once ]] || shift\nfor f in "$@"; do python3 -I %s/bin/sign.py "$f" || exit 1; done\n' % self.d)
        f, exe, script = self.others()
        job, relay = self.start(script)
        said = job.communicate(timeout=40)[0]
        self.assertEqual((0, 0), (job.returncode, relay.wait(timeout=20)), said + self.log())
        self.assertIn("python3.dll was signed before", said)
        self.assertTrue(sr.has_signature(open(f, "rb").read()) and sr.has_signature(open(exe, "rb").read()))
        self.assertEqual([f, exe], [json.loads(l)["path"] for l in open(self.d + "/pc/signed.jsonl")])
        self.assertEqual(1, len(open(self.d + "/pc/once").readlines()))   # Kiln's own file did not go there

    def test_a_kept_file_that_is_another_one_is_not_sent(self):
        self.file("bin/once", f'shift; python3 -I - "$1" <<<\'import sys; b=open(sys.argv[1],"rb").read().replace(b"python", b"pythoN"); '
                  f'open(sys.argv[1],"wb").write(b)\' && exec {self.d}/bin/signer "$1"\n')
        self.more = {"signer_once": [self.d + "/bin/once", "sign-once"]}
        f, _, script = self.others()
        job, relay = self.start(script)
        said = job.communicate(timeout=40)[0]
        self.assertEqual(3, relay.wait(timeout=20), said + self.log())
        self.assertIn("python3.dll: another file after signing", said)
        self.assertFalse(sr.has_signature(open(f, "rb").read()))
        self.assertFalse(os.path.exists(self.work + "/signed-once/kept"))

    def test_a_cut_connection_signs_once(self):
        exe = self.work + "/win-bin/kiln.exe"
        with open(exe, "wb") as f:
            f.write(pe(b"exe"))
        open(self.d + "/cut", "w").close()                             # the way back breaks once
        job, relay = self.start(f'relay_sign authenticode "{exe}"')
        said = job.communicate(timeout=40)[0]
        self.assertEqual((0, 0), (job.returncode, relay.wait(timeout=20)), said + self.log())
        self.assertFalse(os.path.exists(self.d + "/cut"))
        self.assertTrue(sr.has_signature(open(exe, "rb").read()))
        self.assertEqual(1, len(open(self.d + "/pc/signed.jsonl").readlines()))

    def test_what_a_hostile_machine_sends(self):
        exe, req = self.work + "/win-bin/kiln.exe", self.d + "/vm/relay/req"
        def request(i, kind, paths, link=None):
            os.makedirs(f"{req}/{i}/files")
            open(f"{req}/{i}/kind", "w").write(kind)
            open(f"{req}/{i}/paths", "w").write(paths)
            if link:
                os.symlink(link, f"{req}/{i}/files/0")
            open(f"{req}/{i}.ready", "w").close()
        request("1-1", "authenticode\n", exe + "\n", self.d + "/pc/key")  # a link to a file, not a file
        request("2-1", "authenticode\n", "/x\x1b[2J.exe\n")
        request("3-1", "key\n", exe + "\n")
        os.makedirs(req + "/4-1")                                       # nothing in it
        open(req + "/4-1.ready", "w").close()
        resp = self.d + "/vm/relay/resp"
        job, relay = self.start(f"until [[ $(ls {resp} | wc -l) == 4 ]]; do sleep 0.1; done")
        self.assertEqual(0, job.wait(timeout=40), self.log())
        self.assertEqual(3, relay.wait(timeout=20))
        self.assertEqual({f"{n}-1.failed" for n in "1234"}, set(os.listdir(resp)))
        self.assertEqual("unreadable request", open(resp + "/1-1.failed").read())
        self.assertNotIn("\x1b", self.log())
        self.assertEqual("", open(self.d + "/pc/signed.jsonl").read())

    def test_gives_up_without_the_machine(self):
        self.file("bin/ssh", "exit 255\n")
        job = subprocess.Popen(["sleep", "60"])
        self.procs.append(job)
        self.whole(job.pid)
        self.assertEqual(sr.started(job.pid), sr.started(job.pid))
        c = {"ssh": ["bash", self.d + "/bin/ssh"], "host": "vm", "signer": [], "runner": "hz2", "tools": self.d + "/tools",
             "relay": self.d + "/vm/relay", "vm_work": self.work, "vm_out": self.out, "out": self.d + "/pc/out", "version": "1.0.0",
             "name": "1.0.0", "build_id": "1.0.0",
             "tmp": self.d + "/tmp", "log": self.d + "/pc/signed.jsonl", "pid": job.pid, "last_runtime": self.d + "/pc/last.zip",
             "foreign_zips": [], "foreign_dirs": [], "key": "", "tauri": []}
        json.dump(c, open(self.d + "/pc/relay.json", "w"))
        with mock.patch.object(sr, "GIVE_UP_S", 0), contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(1, sr.serve(self.d + "/pc/relay.json"))
        job.kill()
        job.wait()
        self.assertIsNone(sr.started(job.pid))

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


class OptionsTest(unittest.TestCase):
    """remote-build.sh up to its first need of this PC's settings: which versions, channels and notes it takes."""

    def says(self, *args):
        env = {k: v for k, v in os.environ.items() if not k.startswith("KILN_")}
        r = subprocess.run(["bash", here + "/remote-build.sh", *args, "--commit", "HEAD", "--out", "/mnt/x/out", "--work", "/mnt/x/work"],
                           env=env, capture_output=True, text=True, timeout=60)
        self.assertEqual(1, r.returncode, r.stderr)
        return r.stderr

    def test_versions_channels_and_notes(self):
        notes = ("--notes", os.path.abspath(__file__))
        for ok in (("1.0.0", *notes), ("1.0.0", "--to-publish", *notes), ("1.0.0", "--channel", "stable", *notes),
                   ("0.2.0-dev.34", "--channel", "dev", *notes), ("1.0.0", "--beta", "2"), ("1.0.0", "--beta", "2", "--to-publish", *notes),
                   ("1.0.0", "--channel", "beta", "--beta", "2"), ("0.2.0-dev.34", "--beta", "1")):
            self.assertIn("KILN_GLIBC_DIR is not set", self.says(*ok), ok)
        for args, why in ((("1.0.0",), "--notes FILE is needed"), (("1.0.0-beta.2", *notes), "a release version"),
                          (("1.0.0", "--channel", "beta"), "the test build's number"), (("1.0.0", "--beta", "02"), "the test build's number"),
                          (("1.0.0", "--channel", "dev", *notes), "does not fit"), (("1.0.0", "--beta", "2", "--channel", "stable"), "does not fit"),
                          (("1.0.0", "--launcher-only", *notes), "unknown option")):
            self.assertIn(why, self.says(*args), args)


class FetchTest(unittest.TestCase):
    """lib/remote-fetch.sh with the machine as a folder here."""
    COMMIT = "a" * 40

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        d = self.d = os.path.realpath(self.tmp.name)
        os.makedirs(d + "/vm/out/sub")
        for n in ("SHA256SUMS", "sub/file"):
            open(f"{d}/vm/out/{n}", "w").write(n)
        with open(d + "/ssh", "w") as f:
            f.write('#!/usr/bin/env bash\nshift\n[[ ! -e %s/dead ]] || exit 255\nexec bash -c "$*"\n' % d)
        open(d + "/key", "w").write("version=1\n")
        self.stamp()

    def stamp(self, commit=COMMIT):
        subprocess.run([sys.executable, "-I", here + "/lib/resume.py", "done", "--work", self.d + "/vm/work", "--stage", "folder",
                        "--commit", commit, "--key", self.d + "/key", self.d + "/vm/out"], check=True)

    def sh(self, script):
        return subprocess.run(["bash", "-c", f"set -euo pipefail\nlib={here}/lib d={self.d} host=vm rsh='bash {self.d}/ssh'\n"
                               'source "$lib/remote-fetch.sh"\n' + script], capture_output=True, text=True, timeout=60)

    def fetch(self):
        return self.sh(f'fetch_folder "$d/vm/out" "$d/vm/work" {self.COMMIT} "$d/got" "$d/r" || exit 7; echo whole')

    def test_what_tells_of_the_releases_before(self):
        d, there = self.d, self.d + "/vm/1.1.0"
        def folder(path, *names):
            for n in names:
                os.makedirs(os.path.dirname(f"{path}/{n}"), exist_ok=True)
                open(f"{path}/{n}", "w").write(n)
        tells = ("README.txt", "SHA256SUMS", "updates/github/latest.json")
        folder(d + "/old/kiln-1.0.0", *tells, "sdk/Kiln.Api.1.0.0.nupkg", "sdk/kiln.exe", "runtime/kiln-runtime-1.0.0.zip", "updates/github/x")
        folder(d + "/new/kiln-1.0.1", *tells, "windows/kiln-launcher_1.0.1_x64-setup.exe")
        folder(d + "/new/kiln-1.0.2", "README.txt", "sdk/kiln.exe")
        folder(d + "/new/notes", "README.txt")
        folder(there, "in/env", "kiln-1.0.9/README.txt", "last/kiln-0.9.0/README.txt")  # an earlier run's
        r = self.sh(f'ssh=(bash "$d/ssh")\nsend_releases "$d/old/kiln-1.0.0/sdk/Kiln.Api.1.0.0.nupkg" "$d/new" "{there}"')
        self.assertEqual(0, r.returncode, r.stderr)
        got = {os.path.relpath(os.path.join(p, n), there) for p, _, names in os.walk(there) for n in names}
        self.assertEqual({"in/env", "kiln-1.0.2/README.txt", "last/kiln-1.0.0/sdk/Kiln.Api.1.0.0.nupkg"}
                         | {f"{f}/{n}" for f in ("kiln-1.0.1", "last/kiln-1.0.0") for n in tells}, got)
        self.assertEqual((True, False), (os.path.isdir(there + "/kiln-1.0.2/sdk"), os.path.exists(there + "/kiln-1.0.1/sdk")))
        # nothing beside --out yet: the last full release still goes over, and no earlier run's fixes stay
        r = self.sh(f'ssh=(bash "$d/ssh")\nsend_releases "$d/old/kiln-1.0.0/sdk/Kiln.Api.1.0.0.nupkg" "$d/none" "{there}"')
        self.assertEqual(0, r.returncode, r.stderr)
        self.assertEqual((["in", "last"], ["kiln-1.0.0"]), (sorted(os.listdir(there)), os.listdir(there + "/last")))
        self.assertTrue(os.path.isfile(there + "/last/kiln-1.0.0/sdk/Kiln.Api.1.0.0.nupkg"))
        open(d + "/dead", "w").close()
        self.assertNotEqual(0, self.sh(f'ssh=(bash "$d/ssh")\nsend_releases "$d/old/kiln-1.0.0/sdk/Kiln.Api.1.0.0.nupkg" "$d/new" "{there}"').returncode)

    def test_whole_folder(self):
        os.makedirs(self.d + "/got")
        open(self.d + "/got/old", "w").close()
        r = self.fetch()
        self.assertEqual((0, "whole\n"), (r.returncode, r.stdout), r.stderr)
        self.assertEqual(["SHA256SUMS", "sub"], sorted(os.listdir(self.d + "/got")))

    def test_other_folders_are_refused(self):
        self.assertEqual(0, self.fetch().returncode)
        with open(self.d + "/vm/out/sub/file", "a") as f:               # changed after the build stamped it
            f.write("x")
        r = self.fetch()
        self.assertEqual(7, r.returncode)
        self.assertIn("not the folder the build stamped", r.stderr)
        self.stamp("b" * 40)                                            # of another commit
        self.assertIn("no finished release folder", self.fetch().stderr)
        os.unlink(self.d + "/vm/work/stamps/folder.json")               # not finished; the last fetch's stamps do not count
        self.assertIn("no finished release folder", self.fetch().stderr)
        self.stamp()
        open(self.d + "/dead", "w").close()                             # no connection
        r = self.fetch()
        self.assertEqual(7, r.returncode)
        self.assertIn("no stamps from the machine", r.stderr)

    def test_waiting_for_build_and_relay(self):
        for job, relay, want in (("sleep 0.3; exit 4", "sleep 0.6", "4 0"), ("exit 0", "sleep 0.3; exit 3", "0 3"),
                                 ("sleep 0.3", "sleep 0.6; exit 0", "0 0"), ("sleep 50", "sleep 0.5; exit 1", "143 1")):   # (setsid has made the group by then)
            r = self.sh(f"setsid bash -c '{job}' & a=$!\nbash -c '{relay}' & b=$!\nwatch_build $a $b\necho $rc $rrc")
            self.assertEqual((0, want + "\n"), (r.returncode, r.stdout), (job, relay, r.stderr))


class BeforeTheMachine(unittest.TestCase):
    """What remote-build.sh says before it asks for a machine. The runner that is named does not exist: it ends there at the latest."""

    def test_a_gate_against_an_older_release_than_the_last_one(self):
        top = Path(__file__).resolve().parents[2]
        with tempfile.TemporaryDirectory() as tmp:
            repo = Path(tmp) / "repo"
            shutil.copytree(top / "tools/release", repo / "tools/release", ignore=shutil.ignore_patterns("__pycache__", "test_*"))
            for f in ("pipeline/run/last-release.py", "pipeline/checks/last-release.toml"):
                (repo / f).parent.mkdir(parents=True, exist_ok=True)
                shutil.copy(top / f, repo / f)
            (repo / "tools/pipe").mkdir()
            (repo / "tools/pipe/pipe").write_text("")
            (repo / "tools/pipe/pipe").chmod(0o755)
            (Path(tmp) / "notes.md").write_text("x")

            def said(words):
                r = subprocess.run(["bash", str(repo / "tools/release/remote-build.sh"), "9.9.9-dev.9", "--commit", "HEAD", "--out", f"{tmp}/o", "--work", f"{tmp}/w", "--notes",
                                    f"{tmp}/notes.md"], capture_output=True, text=True, timeout=60, env={
                                        "PATH": os.environ["PATH"], "HOME": tmp, "KILN_GLIBC_DIR": "x", "KILN_API_BASELINE": "x", "KILN_SITE_DIR": "x", "KILN_NEXUS_ENABLED": "0",
                                        "KILN_REMOTE": "hz9", "KILN_PIPE_STAGES": words})
                self.assertEqual(1, r.returncode, r.stderr)
                return r.stderr.strip()
            self.assertEqual("remote-build: no runner hz9", said("checks gate files"))
            pin = repo / "pipeline/checks/last-release.toml"
            pin.write_text(re.sub(r"(0\.2\.0-dev\.33)\.\d+", r"\1.1", pin.read_text(encoding="utf-8")), encoding="utf-8")
            self.assertRegex(said("checks gate files"), "(?s)holds a new Kiln against the last one: .*last-release.py --set")
            self.assertEqual("remote-build: no runner hz9", said("checks files"))


if __name__ == "__main__":
    unittest.main(warnings="ignore")
