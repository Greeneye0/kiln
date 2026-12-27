# SPDX-License-Identifier: MIT
"""What a key is made from: the commit's tree (a dirty one too), folders outside the repository, and the key itself."""
import concurrent.futures
import functools
import hashlib
import os
import re
import shutil
import stat
import subprocess
import tempfile

import graph as graphs
from formats import KEY_SCHEMA, PipeError, canonical, infra, link_leaves, outputs_digest

# A person's or a machine's own git settings change neither which files count nor the bytes a step sees.
GIT_SETTINGS = {"core.excludesFile": "", "core.attributesFile": "/dev/null", "core.autocrlf": "false", "core.eol": "lf", "core.safecrlf": "false",
                "core.fsmonitor": "false", "core.untrackedCache": "false", "core.splitIndex": "false", "core.hooksPath": "/dev/null",
                "advice.addEmbeddedRepo": "false"}
CONVERTS = ("eol", "crlf", "filter", "ident", "working-tree-encoding")   # attributes that make a file differ from its blob
SUBMODULE, LINK = "160000", "120000"
PACKAGES = ("/var/lib/dpkg/status", "/var/lib/pacman/local", "/var/lib/rpm/rpmdb.sqlite", "/usr/lib/sysimage/rpm/rpmdb.sqlite", "/lib/apk/db/installed")
PIN = "pin"  # SUBMODULE.commit, a file that only steps see: the commit a submodule is pinned to


class NotHere(PipeError):
    """A submodule, or its commit, is not in this checkout."""

    def __init__(self, text):
        super().__init__(text, "INFRA")


def git_env(**more):
    env = {k: v for k, v in os.environ.items() if not k.startswith("GIT_")}
    env.update(LC_ALL="C", GIT_OPTIONAL_LOCKS="0", GIT_CONFIG_COUNT=str(len(GIT_SETTINGS)))
    for i, (k, v) in enumerate(GIT_SETTINGS.items()):
        env.update({f"GIT_CONFIG_KEY_{i}": k, f"GIT_CONFIG_VALUE_{i}": v})
    return {**env, **more}


class Tree:
    """A commit's files, or those of the working tree with its changed and new files, without touching either."""

    def __init__(self, repo, scratch):
        self.repo = repo
        self.scratch = scratch
        self.env = git_env(GIT_INDEX_FILE=f"{scratch}/index", GIT_OBJECT_DIRECTORY=f"{scratch}/objects")
        self.commit = self.tree = ""
        self.dirty = False
        self.asked = False    # of a commit that was asked for: the working tree, and what is checked out in it, does not count
        self.files = {}       # path -> (git mode, blob id)
        self.converted = {}   # path -> "eol=crlf": what .gitattributes makes of a file when it is written out, where that is not its blob
        self._inside = {}     # submodule -> its files
        self._modules = {}    # submodule -> the submodules in it, {path below it: commit}
        self._checked = {}    # link -> what is wrong with it, or ""

    @classmethod
    def of(cls, where=".", scratch=None):
        """The working tree around `where`. New objects go to a scratch folder, never into the repository."""
        r = subprocess.run(["git", "-C", where, "rev-parse", "--path-format=absolute", "--show-toplevel", "--git-path", "index",
                            "--git-path", "objects"], capture_output=True, text=True, env=git_env())
        if r.returncode:
            raise PipeError(f"{os.path.abspath(where)} is not in a git checkout ({r.stderr.strip()}): start pipe inside the repository")
        repo, index, objects = r.stdout.splitlines()
        if scratch is None:
            scratch = tempfile.mkdtemp(prefix="pipe-tree-")
        os.makedirs(f"{scratch}/objects", exist_ok=True)
        t = cls(repo, scratch)
        t.env["GIT_ALTERNATE_OBJECT_DIRECTORIES"] = objects
        if os.path.exists(index):
            shutil.copy2(index, f"{scratch}/index")  # git only looks at files whose time or size changed
        t.commit = t.git("rev-parse", "--verify", "HEAD").strip()
        head = t.git("rev-parse", "HEAD^{tree}").strip()
        t._unhide()
        t.git("add", "-A", "--", ".")
        t.tree = t.git("write-tree").strip()
        t.dirty = t.tree != head
        t._list()
        t._conversions()
        return t

    @classmethod
    def at(cls, where, commit, scratch):
        """The files of one commit (its id or a name of it), whatever is checked out in the repository around `where`."""
        r = subprocess.run(["git", "-C", where, "rev-parse", "--path-format=absolute", "--show-toplevel", "--git-path", "objects"],
                           capture_output=True, text=True, env=git_env())
        if r.returncode:
            raise PipeError(f"{os.path.abspath(where)} is not in a git checkout ({r.stderr.strip()}): start pipe inside the repository")
        repo, objects = r.stdout.splitlines()
        t = cls(repo, scratch)
        os.makedirs(f"{scratch}/objects", exist_ok=True)
        t.env["GIT_ALTERNATE_OBJECT_DIRECTORIES"] = objects
        r = subprocess.run(["git", "-C", repo, "rev-parse", "--verify", "--end-of-options", f"{commit}^{{commit}}"], capture_output=True, text=True, env=t.env)
        if r.returncode:
            raise PipeError(f"the commit {commit[:40]} is not in {repo}: git fetch it there first, or check its name")
        t.asked, t.commit = True, r.stdout.strip()
        t.tree = t.git("rev-parse", f"{t.commit}^{{tree}}").strip()
        t.env["GIT_ATTR_SOURCE"] = t.tree  # that commit's .gitattributes, not those of the working tree, also when files are written out
        t._list()
        t._conversions(f"--source={t.tree}")
        return t

    def _list(self):
        for line in self.git("ls-tree", "-r", "-z", "--full-tree", self.tree).split("\0"):
            if line:
                meta, path = line.split("\t", 1)
                mode, _, blob = meta.split()
                self.files[path] = (mode, blob)
                if mode == SUBMODULE:
                    self.files[f"{path}.commit"] = (PIN, blob)

    def git(self, *args, data=None, raw=False, sub=""):
        """sub: in this submodule, with an index of its own."""
        repo, env = (f"{self.repo}/{sub}", git_env(GIT_INDEX_FILE=f"{self.scratch}/index.sub")) if sub else (self.repo, self.env)
        r = subprocess.run(["git", "-C", repo, *args], input=data, capture_output=True, env=env)
        if r.returncode:
            raise infra(f"git {' '.join(args)[:80]} failed in {repo}:\n  {r.stderr.decode(errors='replace').strip()[-600:]}")
        return r.stdout if raw else r.stdout.decode("utf-8", "surrogateescape")

    def _unhide(self):
        """Files marked "assume unchanged" or "skip" in the person's index count with what they hold now, like any other."""
        marked = [(x[0], x[2:]) for x in self.git("ls-files", "-v", "-z").split("\0") if x and (x[0].islower() or x[0] == "S")]
        for option, paths in (("--no-assume-unchanged", [p for tag, p in marked if tag.islower()]),
                              # what a sparse checkout left out stays out
                              ("--no-skip-worktree", [p for tag, p in marked if tag in "sS" and os.path.lexists(f"{self.repo}/{p}")])):
            if paths:
                self.git("update-index", option, "-z", "--stdin", data="\0".join(paths).encode("utf-8", "surrogateescape") + b"\0")

    def _conversions(self, *source):
        rules = [p for p in self.files if p.rpartition("/")[2] == ".gitattributes"]
        if not any(re.search(rb"crlf|filter|ident|working-tree-encoding", self.read(p)) for p in rules):
            return
        said = self.git("check-attr", *source, "-z", "--stdin", *CONVERTS, data="\0".join(self.files).encode("utf-8", "surrogateescape") + b"\0").split("\0")
        for path, name, value in zip(said[::3], said[1::3], said[2::3]):
            if value not in ("unspecified", "unset") and (name, value) not in (("eol", "lf"), ("crlf", "input")):
                self.converted[path] = " ".join([*self.converted.get(path, "").split(), f"{name}={value}"])

    def row(self, path):
        """A file in a key: [path, mode, blob id]. Raises PipeError if these would not say what a step reads. Of a submodule that is not here
        they do say it: what was made of it may be in the store. A step that has to run needs it (away)."""
        mode, blob = self.files[path]
        if mode == SUBMODULE:
            self.away(path)
        elif mode == LINK:
            if path not in self._checked:
                target = self.read(path).decode("utf-8", "surrogateescape")
                self._checked[path] = f"{path} is a link to {target}, outside the repository: what lies there is in no key" if link_leaves(path, target) else ""
            if self._checked[path]:
                raise PipeError(self._checked[path])
        elif path in self.converted:
            if "filter=" in self.converted[path]:
                raise PipeError(f"{path} goes through a git filter ({self.converted[path]}, .gitattributes): what a step would see depends on the "
                                f"machine's git settings. Bring its content in with a fetch step")
            mode = f"{mode} {self.converted[path]}"
        return [path, mode, blob]

    def inside(self, path):
        """The files of a submodule at the commit this tree names, and of the submodules in it at the commits that it names:
        {path below it: mode}."""
        if path not in self._inside:
            files, modules, todo = {}, {}, [("", self.files[path][1])]
            for below, commit in todo:
                at = f"{path}/{below}".rstrip("/")
                if not os.path.exists(f"{self.repo}/{at}/.git"):
                    raise NotHere(f"{at} is a submodule and not here: git submodule update --init {'--recursive ' if below else ''}{path}")
                git = ["git", "-C", f"{self.repo}/{at}"]
                if subprocess.run([*git, "cat-file", "-e", f"{commit}^{{commit}}"], capture_output=True, env=git_env()).returncode:
                    raise NotHere(f"{at} is a submodule and does not have the commit {commit}: git -C {at} fetch origin {commit}")
                r = subprocess.run([*git, "status", "--porcelain"], capture_output=True, text=True, env=git_env())
                if not self.asked and (r.returncode or r.stdout):
                    raise PipeError(f"{at} is a submodule with changes that are not committed in it ({(r.stdout or r.stderr).splitlines()[0].strip()}): it "
                                    f"counts with its commit, so they would not be seen. Commit them there, or put them away")
                for row in self.git("ls-tree", "-r", "-z", "--full-tree", commit, sub=at).split("\0"):
                    if row:
                        meta, p = row.split("\t", 1)
                        mode, _, blob = meta.split()
                        if mode == SUBMODULE:
                            modules[below + p] = blob
                            todo.append((f"{below}{p}/", blob))
                        else:
                            files[below + p] = mode
            self._inside[path], self._modules[path] = files, modules
        return self._inside[path]

    def away(self, path):
        """Why a submodule's files are not here, or ""."""
        try:
            self.inside(path)
            return ""
        except NotHere as e:
            return str(e)

    def submodules(self, paths):
        """What the files of the submodules among these paths do not say, and their commit does:
        {path: {"commit": …, "date": seconds since 1970, "inside": {path below it: commit}}}"""
        subs = [p for p in paths if self.files[p][0] == SUBMODULE and self.inside(p) is not None]
        return {p: {"commit": self.files[p][1], "date": int(self.git("show", "-s", "--format=%ct", self.files[p][1], sub=p)),
                    "inside": self._modules[p]} for p in subs}

    def expand(self, paths):
        """These paths as files: a submodule is all its files."""
        out = []
        for p in paths:
            out += [f"{p}/{x}" for x in self.inside(p)] if self.files[p][0] == SUBMODULE else [p]
        return out

    def read(self, path):
        if self.files[path][0] == PIN:
            return self.files[path][1].encode() + b"\n"
        return self.git("cat-file", "blob", self.files[path][1], raw=True)

    def version(self):
        return self.read("VERSION").decode().strip() if "VERSION" in self.files else ""

    def commit_time(self):
        return int(self.git("show", "-s", "--format=%ct", self.commit).strip())

    def export(self, dest, paths):
        """Writes these files into dest, read only, and returns them all: also those of the submodules among the paths."""
        subs = [p for p in paths if self.files[p][0] == SUBMODULE]
        pins = [p for p in paths if self.files[p][0] == PIN]
        plain = [p for p in paths if self.files[p][0] not in (SUBMODULE, PIN)]
        os.makedirs(dest, exist_ok=True)
        if plain:
            self.git("read-tree", self.tree)
            self.git("checkout-index", "-f", "-z", "--stdin", f"--prefix={dest}/", data="\0".join(plain).encode("utf-8", "surrogateescape") + b"\0")
        modes = {p: self.files[p][0] for p in [*plain, *pins]}
        for p in pins:
            os.makedirs(os.path.dirname(f"{dest}/{p}"), exist_ok=True)
            with open(f"{dest}/{p}", "wb") as f:
                f.write(self.read(p))
        for sub in subs:
            modes.update({f"{sub}/{p}": mode for p, mode in self.inside(sub).items()})
            for at, commit in [(sub, self.files[sub][1]), *((f"{sub}/{p}", c) for p, c in self._modules[sub].items())]:
                self.git("read-tree", commit, sub=at)
                self.git("checkout-index", "-f", "-a", f"--prefix={dest}/{at}/", sub=at)
        for p, mode in modes.items():
            if mode != LINK:
                os.chmod(f"{dest}/{p}", 0o555 if mode == "100755" else 0o444)
        return list(modes)

    def has(self, path):
        """False for a submodule that is not checked out here, or not clean."""
        try:
            return self.files[path][0] != SUBMODULE or self.inside(path) is not None
        except PipeError:
            return False

    def close(self):
        shutil.rmtree(self.scratch, ignore_errors=True)


class Folder:
    """A folder outside the repository that a step reads, declared by content. It is never written to."""

    def __init__(self, name, path, grows=False):
        """grows: a build still writes into it, and its files are added one by one (stages.py)."""
        self.name = name
        self.path = os.path.realpath(path)
        if not os.path.isdir(self.path):
            raise PipeError(f"--input {name}={path}: no such folder")
        self.files = {}   # path -> (mode, (size, mtime_ns, inode))
        self.sums = {}
        for p in () if grows else self.walk():
            self.files[p] = self.look(os.path.join(self.path, p))

    @classmethod
    def made(cls, name, expected):
        """One that the run's own steps fill (stages.Made). expected: the files that are known by name before they are there."""
        f = cls.__new__(cls)
        f.name, f.path, f.files, f.sums, f.expected = name, None, {}, {}, tuple(expected)
        return f

    def walk(self):
        """Every file and link in the folder."""
        for base, dirs, files in os.walk(self.path, onerror=self._error):
            for n in [*files, *(x for x in dirs if os.path.islink(os.path.join(base, x)))]:
                yield os.path.relpath(os.path.join(base, n), self.path)

    def add(self, path):
        if path not in self.files:
            try:
                self.files[path] = self.look(os.path.join(self.path, path))
            except FileNotFoundError:
                raise infra(f"{os.path.join(self.path, path)} is listed by its stage and is not there") from None

    @staticmethod
    def _error(e):
        raise infra(f"cannot read {e.filename}: {e.strerror}")

    @staticmethod
    def look(p):
        s = os.lstat(p)
        if stat.S_ISLNK(s.st_mode):
            mode = "link"
        elif stat.S_ISREG(s.st_mode):
            mode = "755" if s.st_mode & 0o111 else "644"
        else:
            raise PipeError(f"{p} is neither a file nor a link: it cannot be an input")
        return mode, (s.st_size, s.st_mtime_ns, s.st_ino)

    def hash(self, paths, threads=8):
        todo = [p for p in paths if p not in self.sums]
        for p in todo:
            if self.files[p][0] == "link" and link_leaves(p, os.readlink(os.path.join(self.path, p))):
                raise PipeError(f"{os.path.join(self.path, p)} is a link that leads out of the folder: what lies there is in no key. Put the file itself there")
        todo.sort(key=lambda p: -self.files[p][1][0])
        with concurrent.futures.ThreadPoolExecutor(max(1, threads)) as pool:
            for p, h in zip(todo, pool.map(lambda p: file_hash(os.path.join(self.path, p), self.files[p][0]), todo)):
                self.sums[p] = h
        changed = self.changed(todo)
        if changed:
            raise infra(f"{os.path.join(self.path, changed[0])} changed while it was read: is something still writing the folder?")

    def changed(self, paths):
        """Which of these files are not what they were when the folder was first looked at."""
        out = []
        for p in paths:
            try:
                if self.look(os.path.join(self.path, p)) != self.files[p]:
                    out.append(p)
            except (FileNotFoundError, PipeError):
                out.append(p)
        return out


def file_hash(path, mode="644"):
    if mode == "link":
        return hashlib.sha256(os.fsencode(os.readlink(path))).hexdigest()
    with open(path, "rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest()


def image_of(step, machine):
    """The digest of the build image, for a step that runs in it (seal.py). A build made outside it counts only on this machine, and only
    while the same programs are installed."""
    import seal  # it needs execute.py, which needs this file
    if seal.sealed(step):
        return seal.digest()
    return this_machine(machine, step.needs) if step.kind in ("build", "pack") else "unsealed"


# What a check may name in its `needs` and still be taken when it is green (takeable): each says which one it is when asked so. A check that
# needs anything else (wine and its display, a browser, a graphics card, a device, docker, a Windows SDK) runs every time
PROGRAMS = {
    **{n: ((n, "--version"),) for n in ("bun", "clang", "clang++", "clang-cl", "cmake", "curl", "g++", "g++-16", "git", "glslc", "lld-link", "ninja",
                                        "node", "npm", "objdump", "pkg-config", "python3", "python3.14", "rsync")},
    "7z": (("7z",),), "zip": (("zip", "-v"),), "cargo": (("cargo", "--version"), ("rustc", "--version")),
    "dotnet": (("dotnet", "--list-runtimes"), ("dotnet", "--list-sdks")),
}


def comparable(step):
    """Can we compare test counts with a previous pass on a similar machine?"""
    return step.kind == "check" and step.cls == "pure" and not (step.private or step.net or step.inputs) and all(n in PROGRAMS for n in step.needs)


def takeable(step):
    """A host check can see the clock, network, absolute paths and programs outside needs. Its green cannot replace a run.
    No check currently has a seal. Keep both local and remote reuse closed until checks have isolated, reproducible inputs."""
    import seal
    return comparable(step) and seal.sealed(step)


@functools.lru_cache(maxsize=None)
def _said(command, path):
    """What a program says of itself, or None if it cannot be asked."""
    env = {**os.environ, "PATH": path, "LC_ALL": "C", "DOTNET_NOLOGO": "1", "DOTNET_SKIP_FIRST_TIME_EXPERIENCE": "1"}
    program = shutil.which(command[0], path=path)
    if not program:
        return None
    try:
        r = subprocess.run([program, *command[1:]], capture_output=True, text=True, errors="replace", timeout=60, cwd="/", env=env,
                           stdin=subprocess.DEVNULL)
    except (OSError, subprocess.SubprocessError):
        return None
    return r.stdout + r.stderr if not r.returncode else None


def _installed(path):
    """What the package manager says is installed, or None if there is none to ask."""
    for command in (("dpkg-query", "-W", "-f", "${Package} ${Version} ${db:Status-Abbrev}\n"), ("pacman", "-Q"), ("rpm", "-qa"), ("apk", "info", "-v")):
        if shutil.which(command[0], path=path):
            said = _said(command, path)
            return None if said is None else sorted(said.splitlines())
    return None


@functools.lru_cache(maxsize=None)
def checker(needs, path):
    """What this machine checks with, which the result of a comparable check keeps as its image: "unsealed+<12 hex>", the same on every machine
    that has the same packages and the same versions of the programs in the step's needs, whatever it is called. "unsealed" when that cannot be
    told: such a green is never taken. It is not part of the key: known.py and a helper work a key out on a machine with other programs too."""
    said = [[list(c), _said(c, path)] for n in needs for c in PROGRAMS.get(n, ((n, "--version"),))]
    # in the engine's own tests somebody may install something while they run (programs)
    installed = [] if os.environ.get("PIPE_SEAL") == "test" else _installed(path)
    if installed is None or any(text is None for _, text in said):
        return "unsealed"
    try:
        with open("/etc/os-release", encoding="utf-8", errors="replace") as f:
            system = f.read()
    except OSError:
        system = ""
    return "unsealed+" + hashlib.sha256(canonical([os.uname().machine, system, installed, said])).hexdigest()[:12]


def keyed(image):
    """The image as a key has it, from the image that a result keeps: what a takeable check ran with (checker) is not in its key."""
    return "unsealed" if image.startswith("unsealed+") else image


def this_machine(machine, needs=()):
    """This machine with what is installed on it, in the place of an image's digest. Object caches lie under it too."""
    return f"unsealed:{machine}:{programs(tuple(needs), os.environ.get('PATH', ''))}"


@functools.lru_cache(maxsize=None)
def programs(needs, path):
    """A short hash that changes when this machine's packages do, its PATH, or a program that the step's `needs` names. What was
    installed past the package manager and is not named there goes unseen: only the image ends that. The made-up steps of the engine's
    tests use none of it, and somebody may install something on a rented machine while they run."""
    seen = [path, *os.uname()[4:]]
    packages = () if os.environ.get("PIPE_SEAL") == "test" else PACKAGES
    for f in ("/etc/os-release", *packages, *(shutil.which(n, path=path) or "" for n in needs)):
        try:
            s = os.stat(f)
            seen.append([os.path.realpath(f), s.st_size, s.st_mtime_ns])
        except OSError:
            continue
    return hashlib.sha256(canonical(seen)).hexdigest()[:12]


_listed = {}   # digest of a result's outputs -> (graph.Files, {path: output}): many steps ask about the same build


def taken(step, dep, result):
    """The outputs of a dependency that the step takes: all of them, or those that its deps name behind the colon."""
    patterns = dict(step.takes).get(dep)
    if patterns is None:
        return result["outputs"]
    if result["digest"] not in _listed:
        _listed[result["digest"]] = graphs.Files(o["path"] for o in result["outputs"]), {o["path"]: o for o in result["outputs"]}
    files, by_path = _listed[result["digest"]]
    found = {p: files.match(p) for p in patterns}
    empty = [p for p, hits in found.items() if not hits]
    if empty:
        raise PipeError(f"{step.name}: {dep} made no file {empty[0]!r}, which its deps names")
    return [by_path[p] for p in sorted({p for hits in found.values() for p in hits})]


def part(step, dep, result):
    """The dependency's result with only what the step takes of it, for a machine that has nothing of it yet."""
    if dep not in dict(step.takes):
        return result
    outputs = taken(step, dep, result)
    return {**result, "outputs": outputs, "digest": outputs_digest(outputs)}


def digests_for(step, results):
    """{dep: digest of what the step takes of it}. results: {dep: its result}"""
    part = dict(step.takes)
    return {d: outputs_digest(taken(step, d, results[d])) if d in part else results[d]["digest"] for d in step.deps}


def material(step, tree, folders, dep_digests, *, image, env=os.environ):
    """The canonical bytes a key is the hash of. dep_digests: {step: output digest} for every step in step.deps."""
    missing = [d for d in step.deps if d not in dep_digests]
    if missing:
        raise ValueError(f"{step.name}: no output digest of {missing}")
    script = step.script
    split = {"times": dict(step.times)} if step.shard not in ("", "sum") else {}  # they decide which units a shard runs
    what = {
        "schema": KEY_SCHEMA, "step": step.name, "run": list(step.run), "script": [script, *tree.files[script]],
        "out": list(step.out), "src": [tree.row(p) for p in step.src],
        "inputs": {k: [[p, folders[k].files[p][0], folders[k].sums[p]] for p in paths] for k, paths in step.inputs},
        "deps": {d: dep_digests[d] for d in step.deps}, "image": image, "env": {n: env.get(n) for n in step.env},
        "sha256": step.sha256 or None,
        "stamp": {"version": tree.version(), "commit": tree.commit, "date": tree.commit_time(),
                  "tree": tree.tree if tree.dirty else None} if step.stamp else None, **split,
    }
    try:
        return canonical(what)
    except UnicodeEncodeError as e:
        raise PipeError(f"{step.name}: a file name or value among its inputs is not UTF-8, near {e.object[max(0, e.start - 60):e.end]!r}") from None


def key_of(data):
    return hashlib.sha256(data).hexdigest()


def differences(old, new):
    """Two key materials (decoded JSON) -> lines that name what changed between them."""
    out = []

    def rows(title, a, b, show):
        for k in sorted(set(a) | set(b)):
            if a.get(k) != b.get(k):
                out.append(f"{title} {k}: " + ("new" if k not in a else "gone" if k not in b else show(a[k], b[k])))

    def file(a, b):
        return "changed" if a[1] != b[1] else f"mode {a[0]} -> {b[0]}"

    for k, title in (("run", "command"), ("out", "outputs"), ("image", "image"), ("sha256", "sha256"), ("schema", "key format")):
        if old.get(k) != new.get(k):
            out.append(f"{title}: {old.get(k)} -> {new.get(k)}")
            was, now = (str(x.get(k)).rpartition(":")[0] for x in (old, new))
            if k == "image" and was == now and now.startswith("unsealed:"):
                out[-1] += " (this machine's packages, its PATH or a program in `needs` changed)"
    by_path = lambda rows_: {r[0]: r[1:] for r in rows_}
    rows("file", by_path(old["src"]), by_path(new["src"]), file)
    for name in sorted(set(old["inputs"]) | set(new["inputs"])):
        rows(f"{name}:", by_path(old["inputs"].get(name, [])), by_path(new["inputs"].get(name, [])), file)
    rows("output of", old["deps"], new["deps"], lambda a, b: f"{a[:12]} -> {b[:12]}")
    rows("environment", old["env"], new["env"], lambda a, b: f"{a!r} -> {b!r}")
    rows("stamp", old["stamp"] or {}, new["stamp"] or {}, lambda a, b: f"{a} -> {b}")
    if old.get("times") != new.get("times"):
        out.append("the times it was split by: changed")
    return out
