# SPDX-License-Identifier: MIT
"""Lab mods as parts: each one built once for the sources it was made from, all that a run names in one build.

A part holds the mod's own files and none of Kiln's: the server has those. What Kiln's projects compile to stays in the store, in
<store>/part/.build/<hash of their sources>/, so the next mod against the same Kiln compiles only itself.
"""
import glob
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import tempfile
import time

from .parts import NAME, _remove, canonical
from .play import Broken, Machine, Stopped
from .scenario import _short
from .server import held

BUILD_S = 900
# What every mod is built against: Kiln's projects and what they read elsewhere in the repository. test_mods.py finds what is missing here.
SHARED = ("managed/", "mods/Directory.", "VERSION", "agent/skills/kiln-modding/references/versions.md", "sigdb/programs/", "sigdb/typealias/",
          "sigdb/types/", "tools/typegen/", "runtime/locales/en.json", "launcher/src/editor/data/skills.json", "launcher/src/data/vendor-components.json",
          "launcher/src/assets/mod-icons/default-", "launcher/src-tauri/icons/128x128.png")
NOT_SHARED = ("managed/tests/",)
UPWARDS = re.compile(r"""(?:\.\.[/\\])+[^"'<>;$]+""")  # a path in a project file that leaves its folder: one of a list, a glob, behind $(MSBuildProjectDirectory)/
LAYOUT = 2        # one more when a part made of the same sources comes out in another way
KEEP_BUILDS = 3   # of how many states of Kiln's sources the compiled projects stay (a few hundred MB each)


class Files:
    """The files of a folder that is no checkout, as keys.Tree: path -> (mode, blob id). A step of the engine has one, and the engine itself notes the commit."""
    commit, tree, dirty = "", "", False

    def __init__(self, folder):
        self.files = {}
        for home, _, names in os.walk(folder):
            for n in names:
                p = Path(home, n)
                data = os.readlink(p).encode() if p.is_symlink() else p.read_bytes()
                mode = "120000" if p.is_symlink() else "100755" if os.access(p, os.X_OK) else "100644"
                self.files[p.relative_to(folder).as_posix()] = (mode, hashlib.sha1(b"blob %d\0" % len(data) + data).hexdigest())


class Mods:
    def __init__(self, repo, parts, files, say=lambda text: None, stop_asked=lambda: False):
        """files: path -> (mode, git blob) of the repository as it lies there, new and changed files too (keys.Tree)."""
        self.repo, self.parts, self.files, self.say, self.stop_asked, self._shared = Path(repo), parts, files, say, stop_asked, None

    def key(self, folder):
        """The hash of all that decides how the mod comes out."""
        folder = Path(folder).resolve()
        if folder.is_relative_to(self.repo.resolve()):
            at = folder.relative_to(self.repo.resolve()).as_posix() + "/"
            own = [[p[len(at):], *f] for p, f in self.files.items() if p.startswith(at)]
        else:  # a private mod beside the repository
            own = [[p.relative_to(folder).as_posix(), hashlib.sha256(p.read_bytes()).hexdigest()] for p in folder.rglob("*")
                   if p.is_file() and not {"bin", "obj"} & set(p.relative_to(folder).parts)]
        own += self._from_beside(folder)
        return hashlib.sha256(canonical([LAYOUT, sorted(own), self.shared() if list(folder.glob("*.csproj")) else None])).hexdigest()[:24]

    def _from_beside(self, folder):
        """The files outside its folder that its project reads: those of another mod (lab-agent compiles labbot-test's), and another project with all that lies there."""
        found, projects = set(), sorted(folder.glob("*.csproj"))
        for p in projects:  # grows on the way
            for x in UPWARDS.findall(p.read_text(encoding="utf-8")):
                for f in map(os.path.normpath, glob.glob(str(p.parent / x.strip().replace("\\", "/")), recursive=True)):
                    if not os.path.isfile(f) or f in found or os.path.relpath(f, self.repo).startswith(SHARED) or Path(f).is_relative_to(folder):
                        continue
                    found.add(f)
                    if f.endswith(".csproj"):
                        projects.append(Path(f))
                        found |= {str(o) for o in Path(f).parent.rglob("*") if o.is_file() and not {"bin", "obj"} & set(o.relative_to(Path(f).parent).parts)}
        return [[os.path.relpath(f, folder), hashlib.sha256(Path(f).read_bytes()).hexdigest()] for f in found]

    def shared(self):
        """The hash of what every mod is compiled against."""
        if self._shared is None:
            found = [[p, *f] for p, f in self.files.items() if p.startswith(SHARED) and not p.startswith(NOT_SHARED)]
            self._shared = hashlib.sha256(canonical(sorted(found))).hexdigest()[:24]
        return self._shared

    def get(self, wanted):
        """{mod id: its Part}. wanted: {mod id: its folder}. What is missing is built, all in one go."""
        names = {m: f"{m}@{self.key(f)}" for m, f in wanted.items()}
        for m, n in names.items():
            if not NAME.fullmatch(n):
                raise Broken(f"the mod id {m!r} cannot name a part")
        with self.parts.lock("labmods", "build"):  # a second runner on this machine waits, and then finds them
            out = {m: self.parts.get("labmods", n) for m, n in names.items()}
            missing = {m: Path(wanted[m]) for m, p in out.items() if p is None}
            if missing:
                out.update(self.make(missing, names))
        return out

    def make(self, missing, names):
        out = {}
        with tempfile.TemporaryDirectory(prefix="lab-mods-", dir=self._room()) as tmp:
            projects = {m: p for m, f in missing.items() if (p := next(iter(sorted(f.glob("*.csproj"))), None))}
            made = self.build(projects, Path(tmp)) if projects else None
            for m, folder in missing.items():
                to = Path(tmp) / "out" / m
                if m in projects:
                    self.own_files(made, projects[m].stem, to)
                else:
                    shutil.copytree(folder, to)
                shutil.copyfile(folder / "kiln.mod.json", to / "kiln.mod.json")
                out[m] = self.parts.add("labmods", names[m], to, facts=dict(id=m), take=True)
        return out

    @staticmethod
    def own_files(made, project, to):
        """What the build of a mod left, without the copies of other projects' assemblies that .NET puts beside it."""
        if not (made / "bin" / project / "release").is_dir():
            raise Broken(f"the build of {project}.csproj left nothing in bin/{project}/release")
        others = {f.stem for p in (made / "obj").iterdir() if p.name != project for f in p.glob("*/*.dll")}  # obj: what it compiled itself

        def not_its_own(folder, names):
            return [n for n in names if n.endswith((".pdb", ".deps.json")) or n.endswith((".dll", ".xml")) and n[:-4] in others]
        shutil.copytree(made / "bin" / project / "release", to, ignore=not_its_own)

    def _room(self):
        room = self.parts.root / ".tmp"
        room.mkdir(parents=True, exist_ok=True)
        return room

    def kept(self):
        """The folder with what Kiln's projects compiled to. Its name is the hash of their sources, so whatever lies there is right."""
        home = self.parts.root / ".build"
        here = home / self.shared()
        here.mkdir(parents=True, exist_ok=True)
        os.utime(here)
        for old in sorted((p for p in home.iterdir() if p.is_dir()), key=lambda p: p.stat().st_mtime, reverse=True)[KEEP_BUILDS:]:
            _remove(old)
        if (here / "half-done").exists():  # the last build was killed: nobody knows which files are whole
            _remove(here)
            here.mkdir()
        return here

    def build(self, projects, tmp):
        """One build of all of them; Kiln's projects are compiled only when one that they need is not there yet. The folder with
        bin/<project>/ and obj/<project>/."""
        dotnet = shutil.which("dotnet")
        if not dotnet:
            raise Machine(f"there is no dotnet on this machine, and {len(projects)} lab mods are not built yet: {', '.join(projects)}")
        clash = {p.stem for p in projects.values() if sum(q.stem == p.stem for q in projects.values()) > 1}
        if clash:
            raise Broken(f"two lab mods have a project called {clash.pop()}.csproj: their projects need names of their own")
        here = self.kept()
        out = here / "artifacts"
        solution = tmp / "labs.slnx"
        solution.write_text("<Solution>\n" + "".join(f'  <Project Path="{p}" />\n' for p in projects.values()) + "</Solution>\n", encoding="utf-8")
        cores = int(float(os.environ.get("PIPE_CORES") or min(8, os.cpu_count() or 1)))
        cmd = [dotnet, "build", str(solution), "-c", "Release", f"-m:{cores}", "-nodeReuse:false", "-p:UseSharedCompilation=false", "-p:NuGetAudit=false",
               "-p:ShouldUnsetParentConfigurationAndPlatform=false",  # else a solution builds the projects that only its projects name in Debug
               # the same sources give the same bytes, wherever the repository lies and whatever its commit is
               f"-p:PathMap={self.repo.resolve()}/=/_/", "-p:EnableSourceControlManagerQueries=false", "-p:DebugType=none",
               "--artifacts-path", str(out), "-v", "q", "-nologo"]
        env = {**os.environ, "DOTNET_CLI_TELEMETRY_OPTOUT": "1", "DOTNET_NOLOGO": "1", "DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE": "1",
               "MSBUILDTERMINALLOGGER": "off", "SOURCE_DATE_EPOCH": "1", "KILN_GIT": "none"}  # no commit in Kiln.Api: a mod does not depend on it
        self.say(f"builds {len(projects)} lab mods: {', '.join(projects)}")
        (here / "half-done").touch()

        def heed():
            if self.stop_asked():
                raise Stopped("stopped while the lab mods were built")
        for only in (["-p:BuildProjectReferences=false"], []) if out.is_dir() else ([],):
            for folder in (out / of / p.stem for p in projects.values() for of in ("bin", "obj")):
                if folder.exists():
                    _remove(folder)
            code, text = held([*cmd, *only], self.repo, env, tmp / "build.txt", BUILD_S, heed, "the build of the lab mods")
            found = self.errors(text)
            if not code or found and "error CS0006" not in text:  # CS0006: an assembly it needs is not there
                break
        if code and not found:  # not the compiler's word on a mod: the next build begins from nothing
            if code in (-9, 137) or re.search(r"error NU13\d\d", text):  # NU13xx: NuGet does not reach its packages
                raise Machine(f"the build of the lab mods could not do its work on this machine (code {code}): {json.dumps(text.strip()[-400:])}")
            raise BuildFailed(found, text)
        (here / "half-done").unlink()
        if code:
            raise BuildFailed(found, text)
        return out

    def errors(self, text):
        """[(file, line, message)] of the compiler's errors, each once."""
        found = dict.fromkeys(re.findall(r"^\s*(.+?)\((\d+),\d+\): error (\w+: .+?)(?: \[[^\]]*\])?$", text, re.M))
        return [(_short(f, self.repo), int(n), m) for f, n, m in found]


class BuildFailed(Broken):
    """A lab mod does not compile. found: [(file, line, message)]."""

    def __init__(self, found, output, which=""):
        self.found, self.output = found, output
        what = "; ".join(f"{f}:{n}: {m}" for f, n, m in found[:3]) or json.dumps(output.strip()[-400:])
        super().__init__(f"the lab mods do not compile {which}".rstrip() + f": {what}" + (f"; {len(found) - 3} more errors" if len(found) > 3 else ""))
