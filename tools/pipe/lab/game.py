# SPDX-License-Identifier: MIT
"""The builds of the game's dedicated server on this machine, side by side, one place for all stores and all runs of a machine.

    <games>/part/game/<Steam's build number>/   a part as any other (parts.py): whole or not there, every file with its hash
    <games>/current                             the build that is taken where neither the call nor the commit names one, and the "old" of
                                                `--game old,new`. The first build here is it; a person moves it on when Kiln is out for the next one
    <games>/reference/<build>.json              how the game alone started in it (prepare.py)

<games> is KILN_LAB_GAMES, or ~/kiln-games. It lies on the file system of the stores and of the runs, for a lab gets links.

A lab names its build and holds it for as long as it lives. Who needs a build that is not here waits for the one who fetches it (ready.py).
A build goes by itself when it is none of these: held by a lab, `current`, one of the two newest, used within a day, or brought by a person's
own hand (`pipe lab part add`). So an old one stays until two newer ones are here. When the disk is full, the day does not count.

No file of the game is ever written anywhere but into this place, into a lab's folder, and into the pipe of `pipe lab part give` (carry.py)."""
import contextlib
import os
import shutil
import time

from . import system
from .play import Broken, Machine

KEPT = 2             # the newest builds, which stay
UNUSED_S = 86400     # an older one goes when no lab used it for so long
GAME_GB = 9.0        # what one build takes (7.6 to 8.1 measured), with some air
FREE_GB = 5.0        # what is left free beside it: the labs of this machine write logs and worlds


def place():
    return os.environ.get("KILN_LAB_GAMES") or f"{system.home()}/kiln-games"


def number(part):
    """Steam's build number, 0 for a build that has none: the larger, the newer."""
    return int(part.key) if part.key.isdigit() else 0


class Games:
    def __init__(self, parts, say=lambda text: None, heed=lambda: None):
        self.parts, self.say, self.heed = parts, say, heed
        self.root = parts.games.parent
        self._held = {}

    def all(self):
        """The builds that are here, the newest first."""
        return sorted((p for p in self.parts.all() if p.kind == "game"), key=lambda p: (number(p), p.key), reverse=True)

    # ---- which ----
    @property
    def current(self):
        """The part that `current` names, or None."""
        with contextlib.suppress(OSError, Broken):
            return self.parts.get("game", (self.root / "current").read_text(encoding="utf-8").strip())
        return None

    def point(self, part):
        self.root.mkdir(parents=True, exist_ok=True)
        tmp = self.root / f"current.{os.getpid()}.{os.urandom(3).hex()}"
        tmp.write_text(part.key + "\n", encoding="utf-8")
        os.replace(tmp, self.root / "current")

    def named(self, word):
        """The part that a person names: a build, or `new`, `current`, `old`. `old` is `current`, or the newest one before `new` when `current` is `new`."""
        have = self.all()
        told = f"it has {', '.join(p.key for p in have) or 'none'}"
        if word == "current":
            return self.current or self._none(f"no build is marked as current on this machine; {told}")
        if word not in ("old", "new"):
            return self.parts.get("game", word) or self._none(f"this machine has no game build {word}; {told}. {how_to_get(word)}")
        if not have:
            self._none(f"this machine has no build of the game. {how_to_get()}")
        if word == "new":
            return have[0]
        before, current = [p for p in have if number(p) < number(have[0])], self.current
        if not before:
            self._none(f"this machine has only one build of the game, {have[0].key}, and none before it. {how_to_get()}")
        return current if current and current.key != have[0].key else before[0]

    @staticmethod
    def _none(text):
        raise Machine(text)

    # ---- in use ----
    def _use(self, part, shared=False):
        """The lock file that says that labs use this build, locked in this way, or None when others hold it otherwise."""
        locks = self.parts.games / ".lock"
        locks.mkdir(parents=True, exist_ok=True)
        f = open(locks / f"game~{part.key}.used", "a")
        if system.lock(f, shared):
            return f
        f.close()
        return None

    def hold(self, part):
        """Nobody drops this build while this process lives, or until `let_go`. False: it went away just now."""
        if part.key in self._held:
            return True
        while not (f := self._use(part, shared=True)):  # it is being dropped
            self.heed()
            time.sleep(0.05)
        if not self.parts.get("game", part.key):
            f.close()
            return False
        self._held[part.key] = f
        with contextlib.suppress(OSError):
            os.utime(part.home / "SEEN.json")  # when it was used last
        return True

    def let_go(self):
        while self._held:
            self._held.popitem()[1].close()

    def used_now(self, part):
        f = self._use(part)
        if f:
            f.close()
        return not f

    # ---- which go ----
    def drop(self, part):
        """False when a lab uses it: then it stays."""
        f = self._use(part)
        if not f:
            return False
        with f:
            self.parts.drop(part)
        return True

    def loose(self, unused_s=UNUSED_S):
        """The builds that nobody needs any more, the oldest first."""
        from .parts import MADE_HERE
        have, current = self.all(), self.current
        out = []
        for p in reversed(have[KEPT:]):
            with contextlib.suppress(OSError):
                if MADE_HERE in p.facts and (not current or p.key != current.key) and time.time() - (p.home / "SEEN.json").stat().st_mtime >= unused_s:
                    out.append(p)
        return out

    def tidy(self, unused_s=UNUSED_S):
        for p in self.loose(unused_s):
            if self.drop(p):
                self.say(f"part {p.name}: {KEPT} newer builds are here and no lab uses it, dropped")

    def make_room(self, gb=None):
        """Before a build comes: what nobody needs goes when the disk has no room, and when that does not help, nothing is begun."""
        gb = GAME_GB if gb is None else gb
        self.root.mkdir(parents=True, exist_ok=True)
        self.parts.left("game")

        def free():
            return shutil.disk_usage(self.root).free / 1e9
        if free() < gb + FREE_GB:
            self.tidy(0)
        if (now := free()) < gb + FREE_GB:
            sizes = ", ".join(f"{p.key} ({p.manifest['size'] / 1e9:.1f} GB{', in use' if self.used_now(p) else ''})" for p in self.all())
            raise Machine(f"a build of the game needs {gb:.0f} GB and {FREE_GB:.0f} GB beside it, and the disk of {self.root} has {now:.1f} GB free. "
                          f"Builds here: {sizes or 'none'}. Make room (pipe lab game drop BUILD), then start again")


def how_to_get(build=""):
    """What a person does about a build that is not here."""
    if build:
        return (f"Steam gives only its present one. From a machine that has it: pipe lab part give game/{build} there, into pipe lab part take here; or from a "
                "folder: pipe lab game get --from FOLDER")
    return "pipe lab game get brings the one that Steam has now, pipe lab part take one from another machine"
