# SPDX-License-Identifier: MIT
"""A machine that has nothing: the game, Wine and a prefix come by themselves, once, and only the right ones."""
import hashlib
import json
import os
import shutil
import tarfile
import threading
import time
import unittest
from unittest import mock

import world
from lab import parts, ready
from lab.play import Machine, Stopped

# what the archive's bin/wine does here: a prefix appears, a helper stays behind as Wine's do, anything else is started
WINE = r'''#!/bin/sh
echo "$1 ${DISPLAY-none} $WAYLAND_DISPLAY" >>"$LOG"
case "$1" in
  wineboot) mkdir -p "$WINEPREFIX/drive_c/Temp"; echo REGEDIT4 >"$WINEPREFIX/system.reg"; (cd / && exec setsid sleep 60 >/dev/null 2>&1 </dev/null) & ;;
  reg) echo "$*" >>"$WINEPREFIX/user.reg" ;;
  *) exec "$@" ;;
esac
'''
STEAM = r'''#!/bin/sh
echo "$HOME $*" >>"$LOG"
while [ $# -gt 0 ]; do [ "$1" = +force_install_dir ] && to=$2; shift; done
[ "$BUILD" ] || { echo "ERROR! Failed to install app '2278520' (Missing configuration)"; exit 8; }
mkdir -p "$to/steamapps" "$to/logs"
cp "$GAME"/* "$to/"
printf '"AppState"\n{\n\t"StateFlags"\t\t"%s"\n\t"buildid"\t\t"%s"\n}\n' "${STATE-4}" "$BUILD" >"$to/steamapps/appmanifest_2278520.acf"
'''


class Fresh(world.Running):
    def make_parts(self):
        super().make_parts()
        have = parts.Parts(self.store)
        for kind, key in (("game", "1000"), ("wine", "fake-1"), ("prefix", "p1")):
            have.drop(have.get(kind, key))
        self.log = self.tmp / "log.txt"
        os.environ.update(LOG=str(self.log), GAME=str(self.tmp / "made/game"), BUILD="2000", STEAMCMD=str(world.put(self.tmp / "steamcmd", STEAM, 0o755)), DISPLAY=":9")
        os.environ.pop("HOME", None)
        self.archive()
        p = mock.patch.object(ready, "WINE_AT", f"file://{self.tmp}/net/{{TAG}}/{{ARCHIVE}}")
        p.start()
        self.addCleanup(p.stop)
        self.exe = parts.file_hash(self.tmp / "made/game/enshrouded_server.exe")
        self.known({self.exe: 2000})

    def archive(self, tag="GE-9", files="files", wrong=False):
        """The Wine archive as its makers offer it, and the Dockerfile that names it."""
        tree = self.tmp / "ge" / f"{tag}-x86_64"
        shutil.rmtree(tree, ignore_errors=True)
        world.put(tree / files / "bin/wine", WINE, 0o755)
        world.put(tree / files / "bin/wineserver", '#!/bin/sh\necho "server $*" >>"$LOG"\n', 0o755)
        world.put(tree / "proton", "a script that no lab needs\n")
        out = self.tmp / "net" / tag / f"{tag}.tar.gz"
        out.parent.mkdir(parents=True, exist_ok=True)
        with tarfile.open(out, "w:gz") as t:
            t.add(tree, tree.name, filter=lambda x: x.replace(mtime=1_600_000_000, deep=False))   # packed long ago, as the real one is
        sha = hashlib.sha512(out.read_bytes()).hexdigest()
        world.put(self.repo / ready.PIN, f"FROM x\nARG GE_PROTON_TAG={tag}\nARG GE_PROTON_ARCHIVE={tag}.tar.gz\nARG GE_PROTON_SHA512={'0' * 128 if wrong else sha}\n")
        return out

    def known(self, builds):
        shutil.rmtree(self.repo / "sigdb/builds/server", ignore_errors=True)
        for sha, n in builds.items():
            world.put(self.repo / f"sigdb/builds/server/{sha}.json", json.dumps(dict(sha256=sha, steam_build=n)))

    def have(self):
        return sorted(p.name for p in parts.Parts(self.store).all() if p.kind != "runtime")

    def said(self):
        return self.log.read_text().splitlines() if self.log.exists() else []

    def test_everything_comes_by_itself_and_once(self):
        r, said = self.lab(world.plain(), image=self.exe)
        self.assertEqual(r["verdict"], "PASS", said)
        self.assertEqual(self.have(), ["game/2000", "prefix/GE-9", "wine/GE-9"])
        have = parts.Parts(self.store)
        self.assertEqual(sorted(have.get("wine", "GE-9").files.iterdir()), [have.get("wine", "GE-9") / "bin"])  # the archive's folder `files`, nothing else of it
        self.assertEqual(sorted(p.name for p in have.get("game", "2000").files.iterdir()), ["enshrouded_server.exe", "enshrouded_server.kfc", "steam_api64.dll"])
        pfx = have.get("prefix", "GE-9")
        self.assertIn("/v Graphics /d null", (pfx / "user.reg").read_text())
        self.assertTrue((pfx / "drive_c/Temp").is_dir())
        told = self.said()
        self.assertEqual([x.split()[0] for x in told[1:4]], ["wineboot", "reg", "server"])
        self.assertIn("none kiln-no-display", told[1])  # no window of Wine's on the screen of whoever sits here
        self.assertIn("+login anonymous", told[0])
        self.assertTrue(told[0].startswith("/"), told[0])  # a step of the engine has no HOME, and Steam wants one
        code, said = self.pipe("ready")
        self.assertEqual(code, 0, said)
        self.assertIn("game/2000, wine/GE-9, prefix/GE-9", said)
        self.assertNotIn("fetches", said)
        self.assertEqual([p for p in (self.store / "part/.tmp").iterdir()], [])

    def test_two_labs_at_once_bring_it_once(self):
        def one():
            ready.Maker(self.repo, parts.Parts(self.store), lambda text: None).game()
        both = [threading.Thread(target=one) for _ in range(2)]
        [t.start() for t in both]
        [t.join() for t in both]
        self.assertEqual(len(self.said()), 1)
        self.assertEqual(self.have(), ["game/2000"])

    def test_other_bytes_are_not_taken(self):
        self.archive(wrong=True)
        code, said = self.pipe("ready")
        self.assertEqual(code, 3, said)
        self.assertIn("is not the file that docker/server/Dockerfile names", said)
        self.assertEqual(self.have(), ["game/2000"])
        (self.tmp / "net/GE-9/GE-9.tar.gz").unlink()
        with mock.patch.object(ready.time, "sleep"):
            code, said = self.pipe("ready")
        self.assertEqual(code, 3, said)
        self.assertIn("could not be fetched", said)
        self.archive(files="dist")
        code, said = self.pipe("ready")
        self.assertEqual(code, 4, said)
        self.assertIn("names something else than a GE-Proton", said)

    def test_a_wine_that_makes_no_prefix(self):
        with mock.patch(__name__ + ".WINE", '#!/bin/sh\n[ "$1" = reg ] || exit 0\necho "it cannot start here"; exit 53\n'):
            self.archive()
        code, said = self.pipe("ready")
        self.assertEqual(code, 3, said)
        self.assertIn("wine/GE-9 making a prefix, its graphics off, ended with code 53: it cannot start here", said)
        self.assertEqual(self.have(), ["game/2000", "wine/GE-9"])

    def test_steam_brings_nothing(self):
        os.environ["BUILD"] = ""
        code, said = self.pipe("ready")
        self.assertEqual(code, 3, said)
        self.assertIn("steamcmd brought no whole game: ERROR! Failed to install app '2278520' (Missing configuration)", said)
        self.assertEqual(self.log.read_text().count("+app_update"), 2, "once more, and then it says so")
        os.environ["STEAMCMD"] = ""
        with mock.patch.object(ready.shutil, "which", lambda name: None), mock.patch.object(ready, "STEAMCMDS", ()):
            code, said = self.pipe("ready")
        self.assertEqual(code, 3, said)
        self.assertIn("--game-from FOLDER or KILN_LAB_GAME", said)

    def test_the_first_run_of_steamcmd_on_a_machine(self):
        """It knows no app yet and says so; asked again it brings the game. Seen on hz2, 12-25, minutes after its start."""
        first = STEAM.replace('[ "$BUILD" ] ||', '[ -e "$GAME/../knows" ] || { : >"$GAME/../knows"; BUILD=; }\n[ "$BUILD" ] ||')
        world.put(self.tmp / "steamcmd", first, 0o755)
        code, said = self.pipe("ready")
        self.assertEqual(code, 0, said)
        self.assertIn("asks once more", said)
        self.assertIn("game/2000", self.have())
        self.assertEqual(self.log.read_text().count("+app_update"), 2)

    def test_half_a_game_is_none(self):
        """A cut download and an update that Steam is in the middle of: the program is there, and who knows which other files."""
        for build, state in (("0", "1026"), ("2000", "1026"), ("2000", "38"), ("0", "4")):
            with mock.patch.dict(os.environ, BUILD=build, STATE=state):
                code, said = self.pipe("ready")
            self.assertEqual(code, 3, said)
            self.assertIn("steamcmd brought no whole game", said)
        folder = shutil.copytree(self.tmp / "made/game", self.tmp / "installed")
        manifest = world.put(folder / "steamapps/appmanifest_2278520.acf", '"StateFlags"\t\t"1030"\n"buildid"\t\t"2000"\n')
        code, said = self.pipe("ready", "--game-from", folder)
        self.assertEqual(code, 3, said)
        self.assertIn("Steam is not done with the game in", said)
        manifest.write_text('"StateFlags"\t\t"4"\n"buildid"\t\t"2000"\n')

        def meanwhile(source, to, **kw):
            manifest.write_text('"StateFlags"\t\t"1030"\n"buildid"\t\t"2000"\n')
            return copy(source, to, **kw)
        copy = shutil.copy2
        with mock.patch.object(ready.shutil, "copy2", meanwhile):
            code, said = self.pipe("ready", "--game-from", folder)
        self.assertEqual(code, 3, said)
        self.assertIn("was changed while it was copied", said)
        self.assertEqual([x for x in self.have() if x.startswith("game")], [])

    def test_the_game_from_a_folder(self):
        """Another tool of this machine has the server, with its Kiln, its world and its logs: only the game is taken, and nothing is shared with that folder."""
        folder = shutil.copytree(self.tmp / "made/game", self.tmp / "installed")
        for x in ("kiln/kiln.json", "savegame/world0.ksd", "logs/a.log", "dinput8.dll", "enshrouded_server.json"):
            world.put(folder / x, "{}")
        world.put(folder / "steamapps/appmanifest_2278520.acf", '"StateFlags"\t\t"6"\n"buildid"\t\t"2000"\n')
        with mock.patch.dict(os.environ, KILN_LAB_GAME=str(folder)):
            code, said = self.pipe("ready")
        self.assertEqual(code, 0, said)
        game = parts.Parts(self.store).get("game", "2000")
        self.assertEqual(sorted(game.manifest["files"]), ["enshrouded_server.exe", "enshrouded_server.kfc", "steam_api64.dll"])
        self.assertEqual(os.stat(folder / "enshrouded_server.kfc").st_nlink, 1)
        self.assertFalse(any("app_update" in x for x in self.said()))
        self.assertIn("holds no enshrouded_server.exe", self.pipe("ready", "--game-from", self.tmp)[1])
        self.assertIn("holds the game build 2000, and --game names 1", self.pipe("ready", "--game-from", folder, "--game", "1")[1])

    def test_the_newest_build_that_this_commit_knows(self):
        have = parts.Parts(self.store)
        old = world.put(self.tmp / "old/enshrouded_server.exe", "an old one", 0o755)
        have.add("game", "1000", old.parent, dict(exe_sha256=parts.file_hash(old)))
        self.known({parts.file_hash(old): 1000, self.exe: 2000})
        self.assertIn("ready after", self.pipe("ready")[1])
        self.assertEqual(self.have(), ["game/1000", "game/2000", "prefix/GE-9", "wine/GE-9"])  # the old one is there, and the newest is brought
        self.known({parts.file_hash(old): 1000})  # an older commit takes its own
        self.assertIn("game/1000, wine", self.pipe("ready")[1])
        have.drop(have.get("game", "1000"))  # Steam no longer has that one, so the newer one does
        code, said = self.pipe("ready")
        self.assertIn("game/2000, wine", said)
        have.drop(have.get("game", "2000"))
        code, said = self.pipe("ready")
        self.assertIn("this commit does not know the game build 2000 (its newest is 1000)", said)
        self.assertEqual(code, 0, said)
        self.assertEqual(len([x for x in self.said() if "app_update" in x]), 2)

    def test_what_nobody_uses_goes_and_what_is_used_stays(self):
        """The builds of the game go by a rule of their own (test_game.py)."""
        self.pipe("ready")
        have = parts.Parts(self.store)
        have.add("wine", "by-hand", self.tmp / "made/wine")
        for p in have.all():
            os.utime(p.home / "SEEN.json", (1, 1))
        have.tidy([have.get("wine", "GE-9"), have.get("runtime", "r1")])
        self.assertEqual(self.have(), ["game/2000", "wine/GE-9", "wine/by-hand"])
        have.tidy()  # it was used just now
        self.assertEqual(self.have(), ["game/2000", "wine/GE-9", "wine/by-hand"])

    def test_a_stop_ends_what_it_does(self):
        world.put(self.tmp / "steamcmd", "#!/bin/sh\nexec sleep 60\n", 0o755)
        stop, began = threading.Event(), time.monotonic()
        threading.Timer(0.3, stop.set).start()
        with self.assertRaises(Stopped):
            ready.Maker(self.repo, parts.Parts(self.store), lambda text: None, stop.is_set).game()
        self.assertLess(time.monotonic() - began, 10)
        with mock.patch.object(ready, "STEAM_S", 0.3), self.assertRaises(Machine) as e:
            ready.Maker(self.repo, parts.Parts(self.store), lambda text: None).game()
        self.assertIn("steamcmd took longer than 0.3 s", str(e.exception))


if __name__ == "__main__":
    unittest.main()
