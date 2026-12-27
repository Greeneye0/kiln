#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Other people's files in the Windows setups are signed once per version of theirs (tools/release/lib/signed-once.sh,
authenticode.sh sign and sign-once). The account, the signer and osslsigncode are stand-ins: no key, no network.
Run: python3 -I tools/release/test_signed_once.py"""
import hashlib, os, re, subprocess, tempfile, unittest
from pathlib import Path
HERE = Path(__file__).resolve().parent
PYTHON = [n + ".dll" for n in ("libcrypto-3", "libffi-8", "libssl-3", "libtommath", "python3", "python314", "sqlite3", "vcruntime140",
                               "vcruntime140_1")] + ["python.exe", "pythonw.exe"]
PLUGINS = ["NSISdl.dll", "StartMenu.dll", "System.dll", "nsDialogs.dll"]


class Base(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory(prefix="signed-once-")
        self.addCleanup(tmp.cleanup)
        self.d = Path(os.path.realpath(tmp.name))
        for n in ("bin", "home", "run", "calls"):
            (self.d / n).mkdir()
        self.tool("curl", 'cat >/dev/null; echo \'{"access_token": "none"}\'')   # (it reads the secret, as curl does)
        # each call: a file with the names it signed. A signature is a line at the end, another one each time, with its signer
        # ($T/signer) and its timestamp (none with $T/untimed). osslsigncode's words are those of 2.5
        self.tool("jsign", 'while [[ $1 == --* ]]; do case $1 in --replace) shift ;; *) shift 2 ;; esac; done\n'
                  '[[ ! -e $T/fail ]] || exit 1\nc=$(mktemp "$T/calls/XXXXXX")\n'
                  'for f in "$@"; do basename "$f" >>"$c"; echo "signature $RANDOM$RANDOM$([[ -e $T/untimed ]] || echo " timed") by $(<"$T/signer")" >>"$f"; done')
        self.tool("osslsigncode", '[[ ! -e $T/bad ]] && s=$(grep "^signature" "${!#}") || exit 1\n'
                  'printf "\\nSigner\\x27s certificate:\\n\\tSigner #0:\\n\\t\\tSubject: /CN=%s\\n\\t\\tIssuer : /CN=ca\\n" "${s##* by }"\n'
                  'printf "\\nNumber of certificates: 2\\n\\tSigner #0:\\n\\t\\tSubject: /CN=ca\\n"\n'
                  '[[ $s != *timed* ]] || printf "\\nThe signature is timestamped: Dec 25 04:13:44 2026 GMT\\n"\necho Succeeded')
        (self.d / "signer").write_text("us\n")
        self.account("one")

    def tool(self, name, text):
        p = self.d / "bin" / name
        p.write_text("#!/usr/bin/env bash\n" + text + "\n")
        p.chmod(0o755)

    def account(self, profile):
        (self.d / "account.env").write_text("".join(f"{k}=x\n" for k in (
            "AZURE_TENANT_ID", "AZURE_CLIENT_ID", "AZURE_CLIENT_SECRET", "AZURE_SIGNING_ENDPOINT", "AZURE_SIGNING_ACCOUNT"))
            + f"AZURE_SIGNING_PROFILE={profile}\n")

    def sh(self, *args, ok=True, **env):
        r = subprocess.run(["bash", str(HERE / "authenticode.sh"), *map(str, args)], capture_output=True, text=True, timeout=60,
                           env={"PATH": f"{self.d}/bin:{os.environ['PATH']}", "HOME": str(self.d / "home"), "T": str(self.d),
                                "XDG_RUNTIME_DIR": str(self.d / "run"), "KILN_AUTHENTICODE_ENV": str(self.d / "account.env"), **env})
        if ok:
            self.assertEqual(0, r.returncode, r.stderr)
        return r

    def calls(self):
        """The signer's calls so far: how many files each had."""
        got = [len(p.read_text().split()) for p in (self.d / "calls").iterdir()]
        for p in (self.d / "calls").iterdir():
            p.unlink()
        return sorted(got)

    def file(self, rel, text="bytes\n"):
        p = self.d / rel
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_text(text)
        return p

    def kept(self):
        return sorted(p for p in (self.d / "home/.cache/kiln-release/signed").glob("*/*") if p.name != "signer")


class Kept(Base):
    ROOT = "src/.cache/python-win-x64/root/"

    def test_a_second_time_gives_the_same_bytes_and_asks_nobody(self):
        f = self.file(self.ROOT + "python3.dll")
        self.sh("sign", f)
        signed = f.read_text()
        self.assertEqual([1], self.calls())
        self.file(self.ROOT + "python3.dll")          # unpacked again for the next setup
        self.assertIn("was signed before", self.sh("sign", f).stdout)
        self.assertEqual((signed, []), (f.read_text(), self.calls()))
        self.file(self.ROOT + "python3.dll", "a new version\n")
        self.sh("sign", f)
        self.assertEqual([1], self.calls())
        self.assertIn("a new version", f.read_text())

    def test_kilns_own_files_are_signed_every_time(self):
        for _ in range(2):
            self.sh("sign", self.file("release/kiln-launcher.exe"), self.file("nsis/x64/other/a.dll"))
            self.assertEqual([1, 1], self.calls())
        self.assertEqual([], self.kept())

    def test_only_what_is_missing_is_signed(self):
        a, b = self.file("new/a.dll", "a\n"), self.file("new/b.dll", "b\n")
        self.sh("sign-once", a)
        self.calls()
        self.file("new/a.dll", "a\n")
        self.sh("sign-once", a, b)
        self.assertEqual([1], self.calls())
        self.assertTrue(all("signature" in p.read_text() for p in (a, b)))

    def test_a_damaged_kept_file_is_never_used(self):
        f = self.file("new/a.dll")
        self.sh("sign-once", f)
        self.calls()
        self.kept()[0].write_text("damaged\n")
        self.file("new/a.dll")
        r = self.sh("sign-once", f)
        self.assertIn("is damaged", r.stderr)
        self.assertEqual([1], self.calls())
        self.assertRegex(f.read_text(), r"^bytes\nsignature \d+ timed by us\n$")
        self.assertEqual(1, len(self.kept()))

    def again(self):
        """a.dll is asked for once more after a release has signed a file of Kiln's: signed anew, and nothing old is left."""
        old = self.kept()
        self.sh("sign", self.file("release/kiln.exe"))
        f = self.file("new/a.dll")
        r = self.sh("sign-once", f)
        self.assertEqual([1, 1], self.calls())
        self.assertIn("it is signed again", r.stderr)
        self.assertEqual([], [p for p in old if p.exists()])
        return f.read_text()

    def test_a_kept_signature_of_another_signer_is_not_used(self):
        self.sh("sign-once", self.file("new/a.dll"))
        self.calls()
        (self.d / "signer").write_text("us renamed\n")
        self.assertIn("by us renamed", self.again())
        self.assertIn("was signed before", self.sh("sign-once", self.file("new/a.dll")).stdout)

    def test_a_kept_signature_that_no_longer_verifies_is_not_used(self):
        self.sh("sign-once", self.file("new/a.dll"))
        self.calls()
        (self.d / "bad").touch()                       # as with a certificate that was taken back
        self.again()
        self.assertEqual([], self.kept())

    def test_a_signature_without_a_timestamp_is_not_kept_and_not_used(self):
        (self.d / "untimed").touch()
        self.assertIn("not kept for the next time", self.sh("sign-once", self.file("new/a.dll")).stderr)
        self.assertEqual([], self.kept())
        (self.d / "untimed").unlink()
        self.sh("sign-once", self.file("new/a.dll"))
        self.calls()
        kept = self.kept()[0]                          # one from elsewhere under a name that fits its bytes
        text = b"bytes\nsignature 1 by us\n"
        kept.unlink()
        kept.with_name(kept.name.split(".")[0] + "." + hashlib.sha256(text).hexdigest()).write_bytes(text)
        self.assertIn(" timed by us", self.again())

    def test_nothing_is_used_while_the_signer_is_not_known(self):
        self.sh("sign-once", self.file("new/a.dll"))
        self.calls()
        (self.kept()[0].parent / "signer").unlink()
        self.assertIn("it is signed again", self.sh("sign-once", self.file("new/a.dll")).stderr)
        self.assertEqual([1], self.calls())

    def test_only_the_owner_reads_and_writes_the_kept_files(self):
        self.sh("sign-once", self.file("new/a.dll"))
        kept = self.kept()[0]
        self.assertEqual((0o700, 0o600), (kept.parent.stat().st_mode & 0o777, kept.stat().st_mode & 0o777))

    def test_another_account_and_the_switch_sign_again(self):
        f = self.file("new/a.dll")
        self.sh("sign-once", f)
        self.calls()
        self.account("two")
        self.sh("sign-once", self.file("new/a.dll"))
        self.assertEqual([1], self.calls())
        self.sh("sign-once", self.file("new/a.dll"), KILN_SIGN_ONCE="0")
        self.assertEqual([1], self.calls())

    def test_nothing_is_kept_of_a_signature_that_failed_or_does_not_verify(self):
        (self.d / "bad").touch()
        self.assertIn("not kept for the next time", self.sh("sign-once", self.file("new/a.dll")).stderr)
        (self.d / "bad").unlink()
        (self.d / "fail").touch()
        self.assertNotEqual(0, self.sh("sign-once", self.file("new/a.dll"), self.file("new/b.dll"), ok=False).returncode)
        self.assertEqual([], self.kept())


class Release(Base):
    """The calls of one release: release.sh's own step, then Tauri's file by file (as 0.2.0-dev.33.33's were recorded)."""
    def release(self, **env):
        root, nsis = self.d / "work/src/.cache/python-win-x64/root", self.d / "nsis-3"
        def unpack():
            for n in PYTHON:
                self.file(root / n, f"python {n}\n")
        unpack()
        self.file(root / "_ssl.pyd")                   # not one that Tauri signs
        for n in PLUGINS:
            self.file(nsis / "Plugins/x86-unicode" / n, f"nsis {n}\n")
        text = (HERE / "release.sh").read_text()
        start = text.index("if ((signing && !skip_windows)) && [[ ${KILN_SIGN_ONCE:-} != 0")
        r = subprocess.run(["bash", "-c", "set -euo pipefail\nstep() { :; }\ndeclare -A plan=()\n" + text[start:text.index("\nfi\n", start) + 4]],
                           env={"PATH": f"{self.d}/bin:{os.environ['PATH']}", "HOME": str(self.d / "home"), "T": str(self.d),
                                "XDG_RUNTIME_DIR": str(self.d / "run"), "KILN_AUTHENTICODE_ENV": str(self.d / "account.env"),
                                "here": str(HERE), "src": str(self.d / "work/src"), "work": str(self.d / "work"), "log": "/dev/null",
                                "signing": "1", "skip_windows": "0", "NSIS_PATH": str(nsis), **env},
                           capture_output=True, text=True, timeout=60)
        self.assertEqual(0, r.returncode, r.stderr)
        rel = "work/cargo/x86_64-pc-windows-msvc/release/"
        plugins = rel + "nsis/x64/Plugins/x86-unicode/"
        setups = []
        for kind in ("direct", "nexus"):
            unpack()
            self.sh("sign", self.file(rel + "kiln-launcher.exe", kind), **env)
            for n in PYTHON:
                self.sh("sign", root / n, **env)
            for n in PLUGINS:
                self.sh("sign", self.file(plugins + n, f"nsis {n}\n"), **env)
            self.sh("sign", self.file(plugins + "additional/nsis_tauri_utils.dll", "utils\n"), **env)
            setups.append({n: (root / n).read_text() for n in PYTHON} | {n: (self.d / plugins / n).read_text() for n in PLUGINS})
            self.sh("sign", self.file("makensisAAAAAA", "uninstaller " + kind), **env)
            self.sh("sign", self.file(rel + "bundle/nsis/K-setup.exe", "setup " + kind), **env)
        for files in setups:
            for n, text in files.items():
                self.assertRegex(text, r"^\w+ %s\nsignature \d+ timed by us\n$" % re.escape(n))
        if not env:
            self.assertEqual(*setups)
        return self.calls()

    def test_the_number_of_calls(self):
        # soundcook's helper is one more: 8 at most
        first = self.release()
        self.assertEqual((7, 15), (first.count(1), sum(n for n in first if n > 1)), first)
        self.assertEqual([1] * 6, self.release())               # the next release of the same Python and NSIS
        before = self.release(KILN_SIGN_ONCE="0")
        self.assertEqual([1] * 38, before)                      # as it was


    def test_a_rented_machine_never_takes_a_file_that_an_earlier_run_kept(self):
        text = (HERE / "release.sh").read_text()
        start = text.index("if ((signing && !skip_windows)) && [[ ${KILN_SIGN_ONCE:-} != 0")
        step = text[start:text.index("\nfi\n", start) + 4]
        self.file("work/src/.cache/python-win-x64/root/python3.dll")
        planted = self.file("work/signed-once/kept/" + hashlib.sha256(b"bytes\n").hexdigest() + "." + hashlib.sha256(b"theirs").hexdigest(), "theirs")
        here = self.d / "here"
        (here / "lib").mkdir(parents=True)
        self.tool("asked", 'printf "%s\\n" "$KILN_SIGNED_ONCE" "$@" >"$T/asked"')
        (here / "authenticode.sh").symlink_to(self.d / "bin/asked")
        subprocess.run(["bash", "-c", "set -euo pipefail\nstep() { :; }\ndeclare -A plan=()\n" + step], check=True, timeout=60,
                       env={"PATH": os.environ["PATH"], "T": str(self.d), "here": str(here), "src": str(self.d / "work/src"),
                            "work": str(self.d / "work"), "log": "/dev/null", "signing": "1", "skip_windows": "0",
                            "NSIS_PATH": str(self.d / "nsis"), "KILN_SIGN_RELAY": "x"})
        self.assertEqual([str(self.d / "work/signed-once/kept"), "sign-once", str(self.d / "work/signed-once/new/python3.dll")],
                         (self.d / "asked").read_text().split())
        self.assertFalse(planted.exists())

    def test_no_shell_says_what_a_release_is_held_against(self):
        """KILN_AUTHENTICODE_CA is for the checks of a build with made-up keys, which set it themselves (pipeline/run/check-authenticode.sh)."""
        for name in ("release.sh", "remote-build.sh", "remote-verify.sh"):
            text = (HERE / name).read_text()
            gone = re.search(r"^unset .*\bKILN_AUTHENTICODE_CA\b", text, re.M)
            self.assertTrue(gone, name)
            self.assertNotRegex(text[:gone.start()], r"authenticode\.sh\"? verify", name)


class Token(Base):
    def test_two_signing_runs_at_once_both_get_the_token(self):
        """Both ask the signing service for a token (none kept yet; the Tauri signCommand and the release's own signing can run
        at once): each writes its own temporary file. With one fixed <cache>.tmp the second run's mv found it moved away and
        that run failed, its files unsigned."""
        self.tool("curl", 'cat >/dev/null; sleep 1; echo \'{"access_token": "none"}\'')
        runs = []
        for n in ("one", "two"):
            f = self.d / f"{n}.dll"
            f.write_text("bytes\n")
            runs.append(subprocess.Popen(["bash", str(HERE / "authenticode.sh"), "sign", str(f)], stdout=subprocess.PIPE,
                                         stderr=subprocess.PIPE, text=True,
                                         env={"PATH": f"{self.d}/bin:{os.environ['PATH']}", "HOME": str(self.d / "home"),
                                              "T": str(self.d), "XDG_RUNTIME_DIR": str(self.d / "run"),
                                              "KILN_AUTHENTICODE_ENV": str(self.d / "account.env")}))
        for r in runs:
            out, err = r.communicate(timeout=60)
            self.assertEqual(0, r.returncode, err)
        for n in ("one", "two"):
            self.assertIn("by us", (self.d / f"{n}.dll").read_text())
        self.assertEqual([], [p.name for p in (self.d / "run").iterdir() if not p.name.endswith(".token")], "a temporary file stayed")


if __name__ == "__main__":
    unittest.main()
