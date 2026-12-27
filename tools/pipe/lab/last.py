# SPDX-License-Identifier: MIT
"""The last released Kiln where it differs from this one in what a lab needs of it. Its source archive says both (--last-source):

- Its version line. A mod that was compiled against 1.0.0 does not load in a Kiln 0.2.0. When the lines differ, the lab mods of this commit are compiled a second
  time, against the last release's own sources, and those are what its starts get. The lab's own sources are this commit's in both, so both Kilns are
  asked the same. With one line the same files serve both, and nothing is built twice.
- The builds of the game that it knows. When the game had an update since, the last release does not know the build that this commit is for, and would be blamed
  for it. A scenario that hands a world from one Kiln to the other plays all its starts on the newest build that both know. In one that gives the last
  release a world of its own, only that start is on a build that it knows (run.py, `Setup.parted`)."""
import json
import re
import shutil
import tarfile
import threading
from pathlib import Path

from .mods import BuildFailed, Files, Mods, SHARED
from .play import Broken, Machine
from .ready import known_builds

BUILDS = "sigdb/builds/server/"
OURS = ("mods/tests/", "labs/")   # where the lab mods of this commit lie: they take the place of the last release's
NOT_SOURCES = ("bin", "obj", "__pycache__", "node_modules")


def version_line(version):
    """0.2.0-dev.33.33+… -> 0.2.0: what the assemblies of a Kiln are versioned with."""
    return m[0] if (m := re.match(r"\d+\.\d+\.\d+", version)) else ""


def line_here(repo):
    file = Path(repo) / "VERSION"
    return version_line(file.read_text(encoding="utf-8")) if file.is_file() else ""


def needed(rel):
    return rel.startswith((*SHARED, BUILDS)) or "/" not in rel


class LastSource:
    def __init__(self, source, home, repo, parts, say, stop_asked=lambda: False):
        """source: the archive, or a folder with the sources, which is only read. home: an empty folder for what is needed of them."""
        self.home, self.repo, self.parts, self.say, self.stop_asked = Path(home), Path(repo), parts, say, stop_asked
        self._made, self._laid, self._lock = {}, False, threading.Lock()
        source = Path(source)
        if source.is_dir():
            shutil.copytree(source, self.home, dirs_exist_ok=True, ignore=self._unneeded(source))
        elif source.is_file():
            self._unpack(source)
        else:
            raise Broken(f"--last-source {source}: there is no such archive or folder")
        self.line, self.builds = line_here(self.home), known_builds(self.home)
        if not self.line or not (self.home / "managed").is_dir():
            raise Broken(f"--last-source {source}: these are no sources of Kiln (VERSION and managed/)")

    @staticmethod
    def _unneeded(source):
        def skip(folder, names):
            at = Path(folder).relative_to(source).as_posix()
            at = "" if at == "." else at + "/"
            keep = (*SHARED, BUILDS)
            return [n for n in names if n in NOT_SOURCES or n == ".git" or not (needed(at + n) if (Path(folder) / n).is_file() else
                                                                                any(k.startswith(at + n + "/") or (at + n + "/").startswith(k) for k in keep))]
        return skip

    def _unpack(self, archive):
        try:
            with tarfile.open(archive) as tar:
                for x in tar:
                    _, _, rel = x.name.removeprefix("./").partition("/")  # the archive has everything in one folder
                    if rel and x.isreg() and needed(rel):
                        tar.extract(x.replace(name=rel, deep=False), self.home, filter="data")
        except (tarfile.TarError, EOFError) as exc:
            raise Machine(f"--last-source {archive} cannot be read: {exc}") from None

    def common(self, known):
        """Steam's number of the newest build of the game that both know, or 0. known: ready.known_builds of this commit."""
        return max((n for sha, n in known.items() if sha in self.builds), default=0)

    # ---- this commit's lab mods for it ----
    def mods(self, wanted):
        """{mod id: its Part}. wanted: {mod id: its folder}. Raises Broken when one does not compile against it."""
        with self._lock:
            missing = {m: Path(f).resolve() for m, f in wanted.items() if m not in self._made}
            if missing:
                self._lay_ours()
                placed = {m: self._place(m, f) for m, f in missing.items()}
                try:
                    self._made.update(Mods(self.home, self.parts, Files(self.home).files, self.say, self.stop_asked).get(placed))
                except BuildFailed as exc:
                    raise BuildFailed(exc.found, exc.output, f"for the last release ({self.line}) ") from None
            return {m: self._made[m] for m in wanted}

    def forget(self):
        """The lab mods may be others now."""
        with self._lock:
            self._made, self._laid = {}, False

    def _lay_ours(self):
        if self._laid:
            return
        self._laid = True
        for rel in OURS:
            shutil.rmtree(self.home / rel, ignore_errors=True)
            if (self.repo / rel).is_dir():
                shutil.copytree(self.repo / rel, self.home / rel, ignore=shutil.ignore_patterns(*NOT_SOURCES), symlinks=True)

    def _place(self, mod, folder):
        """The mod's folder in the last release's tree, its manifest with that line's mod API."""
        repo = self.repo.resolve()
        if folder.is_relative_to(repo) and folder.relative_to(repo).as_posix().startswith(OURS):
            to = self.home / folder.relative_to(repo)
        elif list(folder.glob("*.csproj")):
            raise Broken(f"the lab mod {mod} lies in {folder}. For a last release of another line ({self.line}) only mods of this repository can be compiled")
        else:
            to = self.home / "labs/.beside" / mod
            shutil.copytree(folder, to, dirs_exist_ok=True)
        file = to / "kiln.mod.json"
        told = json.loads(file.read_text(encoding="utf-8"))
        if "apiVersion" in told:
            file.chmod(0o644)
            file.write_text(json.dumps({**told, "apiVersion": self.line.rpartition(".")[0]}, ensure_ascii=False, indent=1), encoding="utf-8")
        return to
