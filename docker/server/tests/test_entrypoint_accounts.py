# SPDX-License-Identifier: MIT
"""entrypoint.sh's account bootstrap: PUID/PGID that already belong to an account in the image.

The entrypoint runs for real (bash), with the account tools (getent, useradd, usermod, groupadd, groupmod), id,
chown and gosu replaced by stand-ins that work on a fake /etc/passwd and /etc/group shaped like the image's
(ubuntu:24.04 without its "ubuntu" user). Like the real gosu, the stand-in sets HOME from the passwd entry of the
UID it switches to, so the command sees the HOME SteamCMD would write under."""

from __future__ import annotations

import os
import subprocess
import tempfile
import unittest
from pathlib import Path

import helpers  # noqa: F401
from helpers import SCRIPTS_DIR

ENTRYPOINT = SCRIPTS_DIR / "entrypoint.sh"
CLI_ENV = SCRIPTS_DIR / "_cli_env.sh"

IMAGE_PASSWD = """\
root:x:0:0:root:/root:/bin/bash
daemon:x:1:1:daemon:/usr/sbin:/usr/sbin/nologin
bin:x:2:2:bin:/bin:/usr/sbin/nologin
sys:x:3:3:sys:/dev:/usr/sbin/nologin
games:x:5:60:games:/usr/games:/usr/sbin/nologin
www-data:x:33:33:www-data:/var/www:/usr/sbin/nologin
nobody:x:65534:65534:nobody:/nonexistent:/usr/sbin/nologin
"""

IMAGE_GROUP = """\
root:x:0:
daemon:x:1:
bin:x:2:
sys:x:3:
www-data:x:33:
games:x:60:
users:x:100:
nogroup:x:65534:
"""

# One stand-in for every tool, picked by the name it is called as; calls are logged to $FAKE_ETC/calls.log.
STUB = r'''#!/usr/bin/env python3
import os, sys
from pathlib import Path

etc = Path(os.environ["FAKE_ETC"])
tool, args = Path(sys.argv[0]).name, sys.argv[1:]
with open(etc / "calls.log", "a") as log:
    log.write(" ".join([tool, *args]) + "\n")


def rows(db):
    return [line.split(":") for line in (etc / db).read_text().splitlines() if line]


def save(db, rs):
    (etc / db).write_text("".join(":".join(r) + "\n" for r in rs))


def find(rs, key):
    key = str(int(key)) if key.isdigit() else key
    return next((r for r in rs if (r[2] == key if key.isdigit() else r[0] == key)), None)


def opts(argv, valued):
    o, rest, i = {}, [], 0
    while i < len(argv):
        if argv[i] in valued:
            o[argv[i]] = argv[i + 1]
            i += 2
        else:
            (o.__setitem__(argv[i], True) if argv[i].startswith("-") else rest.append(argv[i]))
            i += 1
    return o, rest


def group_id(key):
    g = find(rows("group"), key)
    if g is None:
        print(f"{tool}: group '{key}' does not exist", file=sys.stderr)
        sys.exit(6)
    return g[2]


if tool == "id":
    print(os.environ.get("FAKE_UID", "0") if "-u" in args else os.environ.get("FAKE_GID", "0"))
elif tool == "getent":
    key = args[1]
    if key.isdigit():  # glibc's getent: (uid_t) strtoul(key, 10), so 4294967296 looks up 0 (root)
        key = str(min(int(key), 2**64 - 1) & 0xFFFFFFFF)
    r = find(rows(args[0]), key)
    if r is None:
        sys.exit(2)
    print(":".join(r))
elif tool in ("chown", "gosu"):
    if tool == "gosu":
        account = find(rows("passwd"), args[0].split(":")[0])
        if account is not None:
            os.environ["HOME"] = account[5]
        os.execvp(args[1], args[1:])
elif (etc / "readonly").exists():
    print(f"{tool}: cannot lock /etc/passwd; try again later.", file=sys.stderr)
    sys.exit(1)
elif tool == "useradd":
    o, (name,) = opts(args, {"-u", "-g", "-d", "-s"})
    pw = rows("passwd")
    if any(r[0] == name for r in pw):
        sys.exit(9)
    if any(r[2] == o["-u"] for r in pw):
        sys.exit(4)
    pw.append([name, "x", o["-u"], group_id(o["-g"]), "", o["-d"], o.get("-s", "/bin/sh")])
    save("passwd", pw)
elif tool == "usermod":
    o, (name,) = opts(args, {"-u", "-g", "-d", "-l"})
    pw = rows("passwd")
    r = next((r for r in pw if r[0] == name), None)
    if r is None:
        sys.exit(6)
    if "-u" in o:
        if any(x[2] == o["-u"] and x is not r for x in pw):
            sys.exit(4)
        r[2] = o["-u"]
    if "-g" in o:
        r[3] = group_id(o["-g"])
    if "-d" in o:
        r[5] = o["-d"]
    save("passwd", pw)
elif tool in ("groupadd", "groupmod"):
    o, (name,) = opts(args, {"-g"})
    gr = rows("group")
    if any(g[2] == o["-g"] for g in gr):
        sys.exit(4)
    if tool == "groupadd":
        if any(g[0] == name for g in gr):
            sys.exit(9)
        gr.append([name, "x", o["-g"], ""])
    else:
        g = next((g for g in gr if g[0] == name), None)
        if g is None:
            sys.exit(6)
        g[2] = o["-g"]
    save("group", gr)
'''

RECORD_HOME = 'printf "%s" "$HOME" > "$FAKE_ETC/home"'

TOOLS = ("id", "getent", "chown", "gosu", "useradd", "usermod", "groupadd", "groupmod")
EDITS = ("useradd", "usermod", "groupadd", "groupmod")


class EntrypointAccountTests(unittest.TestCase):
    def setUp(self) -> None:
        self._td = tempfile.TemporaryDirectory()
        self.root = Path(self._td.name)
        self.etc = self.root / "etc"
        self.bin = self.root / "bin"
        self.data = self.root / "data"
        self.etc.mkdir()
        self.bin.mkdir()
        (self.etc / "passwd").write_text(IMAGE_PASSWD)
        (self.etc / "group").write_text(IMAGE_GROUP)
        stub = self.bin / "_stub.py"
        stub.write_text(STUB)
        stub.chmod(0o755)
        for tool in TOOLS:
            (self.bin / tool).symlink_to(stub)
        self.home = str(self.data / "state" / "home")

    def tearDown(self) -> None:
        self._td.cleanup()

    def launch(self, puid: str, pgid: str, argv: list[str]) -> subprocess.CompletedProcess[str]:
        (self.etc / "calls.log").write_text("")
        (self.etc / "home").write_text("")
        env = {
            "PATH": f"{self.bin}{os.pathsep}{os.environ.get('PATH', '/usr/bin:/bin')}",
            "FAKE_ETC": str(self.etc),
            "FAKE_UID": "0",
            "FAKE_GID": "0",
            "PUID": puid,
            "PGID": pgid,
            "TZ": "",
            "DATA_DIR": str(self.data),
        }
        return subprocess.run(argv, env=env, capture_output=True, text=True, timeout=60)

    def start(self, puid: str, pgid: str) -> subprocess.CompletedProcess[str]:
        """The container starting as root: the entrypoint with a command that records its HOME."""
        return self.launch(puid, pgid, ["bash", str(ENTRYPOINT), "sh", "-c", RECORD_HOME])

    def cli(self, puid: str, pgid: str) -> subprocess.CompletedProcess[str]:
        """A docker exec helper (kiln-cmd, kiln-backup...) as root: _cli_env.sh's exec_as_kiln."""
        return self.launch(puid, pgid, ["bash", "-c", f'source "$0"; exec_as_kiln sh -c \'{RECORD_HOME}\'', str(CLI_ENV)])

    def account(self, uid: str) -> list[str] | None:
        return next((r.split(":") for r in (self.etc / "passwd").read_text().splitlines() if r.split(":")[2] == uid), None)

    def group(self, gid: str) -> list[str] | None:
        return next((r.split(":") for r in (self.etc / "group").read_text().splitlines() if r.split(":")[2] == gid), None)

    def calls(self, *tools: str) -> list[str]:
        lines = (self.etc / "calls.log").read_text().splitlines()
        return [c for c in lines if c.split(" ", 1)[0] in tools]

    def assertRanAs(self, spec: str, proc: subprocess.CompletedProcess[str]) -> None:
        """The server command ran as PUID:PGID with HOME = the writable home (gosu takes HOME from /etc/passwd)."""
        self.assertEqual(proc.returncode, 0, proc.stderr)
        self.assertTrue(self.calls("gosu")[-1].startswith(f"gosu {spec} sh -c "), self.calls("gosu"))
        self.assertEqual((self.etc / "home").read_text(), self.home)

    def test_uid_and_gid_of_an_image_account_get_the_writable_home(self) -> None:
        # games:games (5:60) has the home /usr/games; gosu made it HOME and SteamCMD could not write there
        proc = self.start("5", "60")
        self.assertRanAs("5:60", proc)
        self.assertEqual(self.account("5"), ["games", "x", "5", "60", "games", self.home, "/usr/sbin/nologin"])
        self.assertIsNone(next((r for r in (self.etc / "passwd").read_text().splitlines() if r.startswith("kiln:")), None))
        self.assertEqual((self.etc / "group").read_text(), IMAGE_GROUP)

    def test_nobody_gets_the_writable_home(self) -> None:
        proc = self.start("65534", "65534")
        self.assertRanAs("65534:65534", proc)
        self.assertEqual(self.account("65534")[0], "nobody")
        self.assertEqual(self.account("65534")[5], self.home)

    def test_existing_uid_with_a_free_gid(self) -> None:
        proc = self.start("5", "1234")
        self.assertRanAs("5:1234", proc)
        self.assertEqual(self.group("1234")[0], "kiln")
        self.assertEqual(self.account("5")[0], "games")
        self.assertEqual(self.account("5")[5], self.home)

    def test_free_uid_with_an_existing_gid(self) -> None:
        # e.g. Synology's 1026:100 (users)
        proc = self.start("1026", "100")
        self.assertRanAs("1026:100", proc)
        self.assertEqual(self.account("1026"), ["kiln", "x", "1026", "100", "", self.home, "/bin/bash"])
        self.assertEqual(self.group("100")[0], "users")
        self.assertEqual(self.calls("groupadd", "groupmod"), [])

    def test_default_ids_create_kiln(self) -> None:
        proc = self.start("1000", "1000")
        self.assertRanAs("1000:1000", proc)
        self.assertEqual(self.account("1000"), ["kiln", "x", "1000", "1000", "", self.home, "/bin/bash"])
        self.assertEqual(self.group("1000")[0], "kiln")

    def test_repeated_starts_change_nothing(self) -> None:
        for puid, pgid in (("5", "60"), ("1000", "1000"), ("1026", "100"), ("65534", "65534")):
            with self.subTest(puid=puid, pgid=pgid):
                self.assertRanAs(f"{puid}:{pgid}", self.start(puid, pgid))
                passwd, group = (self.etc / "passwd").read_text(), (self.etc / "group").read_text()
                self.assertRanAs(f"{puid}:{pgid}", self.start(puid, pgid))
                self.assertEqual(self.calls(*EDITS), [])
                self.assertEqual(((self.etc / "passwd").read_text(), (self.etc / "group").read_text()), (passwd, group))

    def test_changed_ids_move_kiln_and_leave_image_accounts_alone(self) -> None:
        self.assertRanAs("1000:1000", self.start("1000", "1000"))
        self.assertRanAs("1001:1001", self.start("1001", "1001"))
        self.assertEqual(self.account("1001")[0], "kiln")
        self.assertEqual(self.group("1001")[0], "kiln")
        self.assertRanAs("5:60", self.start("5", "60"))
        self.assertEqual(self.account("5")[0], "games")
        self.assertEqual(self.account("5")[5], self.home)

    def test_root_ids_are_refused(self) -> None:
        for puid, pgid in (("0", "1000"), ("1000", "0"), ("0", "0"), ("00", "60")):
            with self.subTest(puid=puid, pgid=pgid):
                proc = self.start(puid, pgid)
                self.assertNotEqual(proc.returncode, 0)
                self.assertIn("Refusing to run Wine/Enshrouded as root", proc.stderr)
                self.assertEqual(self.calls("gosu", *EDITS), [])
        self.assertEqual((self.etc / "passwd").read_text(), IMAGE_PASSWD)

    def test_ids_out_of_range_are_refused_before_any_account_edit(self) -> None:
        # getent cuts the number to 32 bits: 4294967296 looked up root, and root's home was set to the data folder
        for puid, pgid in (("4294967296", "60"), ("5", "4294967296"), ("2147483648", "60"), ("18446744073709551616", "60")):
            with self.subTest(puid=puid, pgid=pgid):
                proc = self.start(puid, pgid)
                self.assertNotEqual(proc.returncode, 0)
                self.assertIn("must be at most 2147483647", proc.stderr)
                self.assertEqual(self.calls("gosu", *EDITS), [])
        self.assertEqual((self.etc / "passwd").read_text(), IMAGE_PASSWD)
        self.assertEqual((self.etc / "group").read_text(), IMAGE_GROUP)

    def test_leading_zeros_are_decimal(self) -> None:
        # bash reads 060 as octal 48 and 08 as an error; gosu, chown and getent read them as decimal
        self.assertRanAs("5:60", self.start("005", "060"))
        self.assertEqual(self.account("5")[5], self.home)
        self.assertRanAs("8:1000", self.start("08", "01000"))
        self.assertEqual(self.group("1000")[0], "kiln")

    def test_cli_helpers_get_the_same_account_and_refuse_root(self) -> None:
        self.assertRanAs("5:60", self.start("5", "60"))
        self.assertRanAs("5:60", self.cli("5", "60"))
        for puid, pgid in (("0", "60"), ("5", "00"), ("000", "000")):
            with self.subTest(puid=puid, pgid=pgid):
                proc = self.cli(puid, pgid)
                self.assertNotEqual(proc.returncode, 0)
                self.assertIn("Refusing to run as root", proc.stderr)
                self.assertEqual(self.calls("gosu"), [])

    def test_unwritable_account_files_stop_with_a_clear_message(self) -> None:
        (self.etc / "readonly").write_text("")
        proc = self.start("5", "60")
        self.assertNotEqual(proc.returncode, 0)
        self.assertIn("read-only root filesystem is not supported", proc.stderr)
        self.assertEqual(self.calls("gosu"), [])


if __name__ == "__main__":
    unittest.main()
