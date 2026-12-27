# SPDX-License-Identifier: MIT
"""Makes a machine ready for labs: the parts wine, prefix and game, when it does not have them. `pipe lab run` does this by itself;
`pipe lab ready` does it before anybody waits for it.

    wine/<tag>        the server image's Wine: tag, archive and SHA-512 stand in docker/server/Dockerfile. No other bytes are taken.
    prefix/<tag>      a prefix that this very Wine made here, with its graphics switched off.
    game/<build>      the dedicated server, from a folder of this machine (KILN_LAB_GAME, --game-from) or from Steam, without an account.

Labs that need a part at the same time make it once. Wine and prefixes are dropped when no run used them for a month; for the builds of the game,
which lie once per machine, game.py says when."""
import contextlib
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import signal
import subprocess
import time
import urllib.error
import urllib.request

from . import server as servers, system
from .game import Games, how_to_get, number
from .parts import MADE_HERE, file_hash
from .play import Broken, Machine, Stopped

PIN = "docker/server/Dockerfile"
PINNED = re.compile(r"^ARG GE_PROTON_(TAG|ARCHIVE|SHA512)=(\S+)", re.M)
WINE_AT = "https://github.com/GloriousEggroll/proton-ge-custom/releases/download/{TAG}/{ARCHIVE}"
APP = "2278520"             # the dedicated server; Steam gives it to everybody, and only its present build
STEAMCMDS = ("/usr/games/steamcmd", "/opt/steamcmd/steamcmd.sh")   # Debian's package and the server image; neither is on every PATH
FETCH_S, PREFIX_S, STEAM_S = 900, 180, 3600
TRIES = 3
NOT_THE_GAMES = {"kiln", "savegame", "logs", "backup", "steamapps", "dinput8.dll", "enshrouded_server.json"}   # what a server folder holds beside the game


def pinned(repo):
    """{TAG, ARCHIVE, SHA512} of the server image's Wine, as far as the Dockerfile has them."""
    file = Path(repo) / PIN
    return dict(PINNED.findall(file.read_text(encoding="utf-8"))) if file.is_file() else {}


def known_builds(repo):
    """{SHA-256 of enshrouded_server.exe: Steam's build number} of the game builds that this commit knows."""
    out = {}
    for f in (Path(repo) / "sigdb/builds/server").glob("*.json"):
        got = json.loads(f.read_text(encoding="utf-8"))
        out[got["sha256"]] = got.get("steam_build", 0)
    return out


def newest(known):
    """The hash of the newest game build of `known_builds`, or ""."""
    return max(known, key=known.get, default="")


class Maker:
    def __init__(self, repo, parts, say, stop_asked=lambda: False):
        self.repo, self.parts, self.say, self.stop_asked = Path(repo), parts, say, stop_asked
        self.games = Games(parts, say, self._heed)

    # ---- Wine ----
    def wine(self):
        """The server image's Wine as a part, or None when the Dockerfile does not say what its bytes are."""
        pin = pinned(self.repo)
        if len(pin) < 3:
            return None
        return self.parts.made("wine", pin["TAG"], lambda to: self._unpack(pin, to), {MADE_HERE: "yes"})

    def _unpack(self, pin, to):
        with self.parts.folder() as tmp:
            archive, tree = tmp / "archive", tmp / "tree"
            tree.mkdir()
            self._fetch(WINE_AT.format(**pin), archive, pin["SHA512"])
            self._run(["tar", "-xzf", archive, "--strip-components=1", "-C", tree], FETCH_S, "unpacking " + pin["ARCHIVE"])
            if not (tree / "files/bin/wine").is_file():
                raise Broken(f"{pin['ARCHIVE']} holds no files/bin/wine: {PIN} names something else than a GE-Proton")
            os.rename(tree / "files", to)

    def _fetch(self, url, to, sha512):
        """Downloads one file. What it holds is decided by the hash alone."""
        self.say(f"fetches {url}")
        for n in range(TRIES):
            h, end = hashlib.sha512(), time.monotonic() + FETCH_S
            try:
                with urllib.request.urlopen(urllib.request.Request(url, headers={"User-Agent": "kiln-build"}), timeout=60) as r, open(to, "wb") as f:
                    while block := r.read(1 << 20):
                        self._heed()
                        if time.monotonic() > end:
                            raise TimeoutError(f"not here after {FETCH_S} s")
                        h.update(block)
                        f.write(block)
            except (OSError, urllib.error.URLError) as exc:
                code = getattr(exc, "code", 0)
                if getattr(exc, "errno", None) in (28, 122):  # the disk is full: `folder` says so
                    raise
                if n + 1 == TRIES or 400 <= code < 500 and code not in (408, 429):
                    raise Machine(f"{url} could not be fetched: {exc}") from None
                time.sleep(2 ** n)
                continue
            if h.hexdigest() != sha512:
                raise Machine(f"{url} is not the file that {PIN} names: its SHA-512 is {h.hexdigest()[:16]}…, not {sha512[:16]}…")
            return

    # ---- its prefix ----
    def prefix(self, wine):
        """A prefix that this Wine made."""
        return self.parts.made("prefix", wine.key, lambda to: self._boot(wine, to), {"wine": wine.key, MADE_HERE: "yes"})

    def _boot(self, wine, to):
        with self.parts.folder() as tmp:
            pfx, exe, server = tmp / "pfx", wine / "bin/wine", wine / "bin/wineserver"
            env = servers.wine_env(pfx)
            env["HOME"] = env.get("HOME") or system.home()
            try:
                self._run([exe, "wineboot", "--init"], PREFIX_S, f"{wine.name} making a prefix", env, code=False)
                # without a screen the game would wait for one
                self._run([exe, "reg", "add", r"HKCU\Software\Wine\Drivers", "/v", "Graphics", "/d", "null", "/f"], PREFIX_S, f"{wine.name} making a prefix, its graphics off,", env)
                self._run([server, "-w"], PREFIX_S, f"{wine.name} making a prefix, its server,", env, code=False)
            finally:
                servers.end_all(tmp)  # Wine's helpers have the prefix in their environment
            if not (pfx / "system.reg").is_file():
                raise Machine(f"{wine.name} made no prefix on this machine: there is no system.reg")
            os.rename(pfx, to)

    # ---- the game ----
    def game(self, source=None, build=None):
        """The dedicated server as a part: from a folder that has it, or from Steam. build: this one and no other."""
        have = not source and (self.parts.get("game", build) if build else self.right_game())
        if have:
            return have
        with self.parts.lock("game", "to-come", heed=self._heed):  # its name is known only when it is here
            if source:
                return self._from_folder(Path(source).expanduser())
            if have := self.parts.get("game", build) if build else self.right_game():
                return have  # another lab has just brought it
            folder = os.environ.get("KILN_LAB_GAME")
            if folder and self._fits(Path(folder).expanduser(), build):
                return self._from_folder(Path(folder).expanduser())
            newest_here = next(iter(self.games.all()), None)
            if build and newest_here and build.isdigit() and number(newest_here) > int(build):
                raise Machine(f"this machine does not have the game build {build}. {how_to_get(build)}")
            got = self._from_steam()
            if build and got.key != build:
                raise Machine(f"Steam has the game build {got.key} now, which is kept, and {build} is wanted. {how_to_get(build)}")
            return got

    def _fits(self, folder, build):
        """Whether the game in the folder that KILN_LAB_GAME names is the one wanted: this build, or none older than the newest that this commit knows."""
        exe, known = folder / "enshrouded_server.exe", known_builds(self.repo)
        if not exe.is_file():
            raise Machine(f"{folder} holds no enshrouded_server.exe: that is no dedicated server")
        its = int(installed(folder).get("buildid") or known.get(file_hash(exe), 0))
        wanted = build or str(known.get(newest(known), 0))
        if not its or not wanted.isdigit() or (its == int(wanted) if build else its >= int(wanted)):
            return True
        self.say(f"the folder that KILN_LAB_GAME names has the game build {its}, and {wanted} is wanted: Steam is asked")
        return False

    def right_game(self):
        """The part with the newest game build that this commit knows, or with one that is newer still (Steam has only its present one), or None."""
        have, known, current = self.games.all(), known_builds(self.repo), self.games.current
        best = newest(known)
        if not best:  # nobody can say which is the right one: no question if there is only one
            return current or (have[0] if len(have) == 1 else None)
        newer = [p for p in have if number(p) > known[best]]
        return next((p for p in have if p.facts.get("exe_sha256") == best), None) or next((p for p in newer if current and p.key == current.key), next(iter(newer), None))

    def _from_folder(self, source):
        exe = source / "enshrouded_server.exe"
        if not exe.is_file():
            raise Machine(f"{source} holds no enshrouded_server.exe: that is no dedicated server")
        facts = {"exe_sha256": file_hash(exe), MADE_HERE: "yes"}
        before = installed(source)
        have = next((p for p in self.games.all() if p.facts.get("exe_sha256") == facts["exe_sha256"] and before.get("buildid", p.key) == p.key), None)
        if have:  # two builds may have the same program and other data: then Steam's number tells them apart
            return have
        if before and not whole(before):
            raise Machine(f"Steam is not done with the game in {source} (StateFlags {before.get('StateFlags', 'missing')}): start again when it is, or name another folder")
        key = before.get("buildid") or str(known_builds(self.repo).get(facts["exe_sha256"]) or f"exe-{facts['exe_sha256'][:16]}")
        self.games.make_room()
        self.say(f"takes the game (build {key}) from a folder of this machine")
        with self.parts.folder("game") as tmp:
            tree = tmp / "tree"
            tree.mkdir()
            for x in source.iterdir():  # copies: a lab must never share a file with a folder that others use
                if x.name not in NOT_THE_GAMES:
                    self._heed()
                    shutil.copytree(x, tree / x.name, symlinks=True) if x.is_dir() and not x.is_symlink() else shutil.copy2(x, tree / x.name, follow_symlinks=False)
            if installed(source) != before or file_hash(tree / "enshrouded_server.exe") != facts["exe_sha256"] or file_hash(exe) != facts["exe_sha256"]:
                raise Machine(f"the game in {source} was changed while it was copied: start again")
            return self._add(key, tree, facts)

    def _from_steam(self):
        cmd = os.environ.get("STEAMCMD") or shutil.which("steamcmd") or next((x for x in STEAMCMDS if Path(x).is_file()), None)
        if not cmd:
            raise Machine("this machine has neither the game nor steamcmd to get it with. Name a folder that holds the dedicated server (--game-from FOLDER or "
                          "KILN_LAB_GAME), or install steamcmd")
        self.games.make_room()
        with self.parts.folder("game") as tmp:
            tree = tmp / "tree"
            tree.mkdir()
            self.say(f"fetches the game (app {APP}) from Steam, some 8 GB")
            env = {**os.environ, "HOME": os.environ.get("HOME") or system.home()}
            words = [cmd, "+@NoPromptForPassword", "1", "+@sSteamCmdForcePlatformType", "windows", "+force_install_dir", tree, "+login", "anonymous",
                     "+app_info_update", "1", "+app_update", APP, "validate", "+quit"]
            _, said = servers.held(words, tmp, env, tmp / "said", STEAM_S, self._heed, "steamcmd")
            if "Missing configuration" in said:  # often its answer when it runs for the first time on a machine; the second run knows the app
                self.say("steamcmd did not know the game yet, as often in its first run on a machine: asks once more")
                _, said = servers.held(words, tmp, env, tmp / "said", STEAM_S, self._heed, "steamcmd")
            got = installed(tree)
            if not (tree / "enshrouded_server.exe").is_file() or not whole(got):  # after a cut download the manifest is there, and some of the files
                raise Machine(f"steamcmd brought no whole game: {' / '.join(said.splitlines()[-4:])[-600:]}")
            facts = {"exe_sha256": file_hash(tree / "enshrouded_server.exe"), MADE_HERE: "yes"}
            for x in NOT_THE_GAMES & set(os.listdir(tree)):
                shutil.rmtree(tree / x) if (tree / x).is_dir() else (tree / x).unlink()
            return self._add(got["buildid"], tree, facts)

    def _add(self, key, tree, facts):
        known = known_builds(self.repo)
        if known and facts["exe_sha256"] not in known:
            self.say(f"this commit does not know the game build {key} (its newest is {known[newest(known)]}): what a lab finds may be the game's doing")
        got = self.parts.get("game", key) or self.parts.add("game", key, tree, facts, take=True)
        if not self.games.current:
            self.games.point(got)
        return got

    # ---- how ----
    def _heed(self):
        if self.stop_asked():
            raise Stopped("stopped while a part was made")

    def _run(self, words, seconds, what, env=None, code=True):
        """A program to its end; nothing of it outlives this. code: anything but 0 is a failure. Returns what it said."""
        p = subprocess.Popen([str(w) for w in words], env=env, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, start_new_session=True)
        end, said = time.monotonic() + seconds, b""
        os.set_blocking(p.stdout.fileno(), False)
        try:
            while p.poll() is None:
                self._heed()
                if time.monotonic() > end:
                    raise Machine(f"{what} did not come to an end within {seconds} s")
                said = (said + (p.stdout.read() or b""))[-20000:]
                time.sleep(0.05)
            said = (said + (p.stdout.read() or b""))[-20000:]
        finally:
            with contextlib.suppress(ProcessLookupError, PermissionError):
                if p.poll() is None:
                    p.kill() if system.WINDOWS else os.killpg(p.pid, signal.SIGKILL)
            p.wait()
            p.stdout.close()
        text = said.decode(errors="replace").strip()
        if code and p.returncode:
            raise Machine(f"{what} ended with code {p.returncode}: {text[-400:] or 'it said nothing'}")
        return text


def installed(folder):
    """What Steam wrote down about an installed game: { buildid, StateFlags }, or {}."""
    try:
        text = (Path(folder) / f"steamapps/appmanifest_{APP}.acf").read_text(encoding="utf-8", errors="replace")
    except OSError:
        return {}
    return dict(re.findall(r'"(buildid|StateFlags)"\s+"(\d+)"', text))


def whole(got):
    """Whether Steam says of `installed` that every file is there and that it changes nothing now. 4: installed; 2, 8, 16, 64: there is an update, encrypted,
    locked, running; every other bit is a download or an update that is not over, or files that are missing."""
    flags = int(got.get("StateFlags", 0))
    return bool(int(got.get("buildid", 0))) and flags & 4 == 4 and not flags & ~(2 | 4 | 8 | 16 | 64)
