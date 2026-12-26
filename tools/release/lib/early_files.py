#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The files of a release while it is still being built (KILN_PIPE_STAGES with the word files; docs/kiln/launcher/releasing.md, "Files that
come early").

On the machine that builds; lib/early-files.sh calls these, EARLY is <work>/early:
  put EARLY STAGE COMMIT NAME=FILE...    copies what a stage finished to EARLY/release/NAME (NAME/, or none: under its own name), then lists it
  folder EARLY COMMIT OUT STAGE...       the finished folder: copies what no stage gave before, then lists all of it. STAGE...: all names, the
                                         last one is the folder's own; one that never came (a build without samples) gets an empty list
  also EARLY NAME COMMIT DIR SUFFIX      lists the files of a folder beside the release where they lie (the symbols, the API's XML files)
On the PC that started the build; lib/remote-early.sh calls these:
  pull CONFIG.json                       fetches what is listed until the folder is whole. Exit 0: it is; 3: it gave up, and says why
  rsync CONFIG.json ARG...               one transfer, slowly while the owner plays: for a folder that could not come early
On both, for lib/pipe_checks.py: same(LIST, FOLDER), whether the checks beside the build looked at the files of this folder.

Each has two lists: EARLY/files/NAME.json for the PC, with the files' times, and for a stage then EARLY/lists/STAGE.json, as tools/pipe reads
it (tools/pipe/stages.py). A list is written under another name and renamed when its files are there; a file does not change after that, not
even its time. On the PC a file has its name only when its hash is the listed one: until then it lies in another folder, CONFIG's "arriving",
where a transfer that was cut goes on."""
import concurrent.futures
import ctypes
import fcntl
import hashlib
import json
import os
import re
import shlex
import shutil
import signal
import subprocess
import sys
import tempfile
import time

SCHEMA = 1
GIVE_UP_S = 600     # so long without the machine, and the files come after the build, as they do without the word
ENDED_S = 60        # the same once the build has ended
GAME_S = 20         # tools/run's game watcher touches its file every 5 s while a game runs
TRIES = 3           # so often may one file arrive with another content than the listed one


class Trouble(Exception):
    """The files cannot come early. Never the end of a release: they are fetched and checked when the folder is finished."""


class Lost(Exception):
    """The connection: asked again."""


def sha_of(path):
    with open(path, "rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest()


def write(path, data):
    """The whole file or none of it."""
    os.makedirs(os.path.dirname(path), exist_ok=True)
    f, tmp = tempfile.mkstemp(dir=os.path.dirname(path), prefix=".new-")
    with os.fdopen(f, "wb") as out:
        out.write(data)
    os.chmod(tmp, 0o644)
    os.replace(tmp, path)


def write_list(path, d):
    write(path, json.dumps({"schema": SCHEMA, **d}, ensure_ascii=False).encode())


def links_in(root):
    """Links to folders too: os.walk names those among the folders, and does not go into them."""
    return [os.path.join(d, n) for d, dirs, names in os.walk(root) for n in (*dirs, *names) if os.path.islink(os.path.join(d, n))]


def files_of(root, suffix=""):
    """{path in root: its stat}"""
    for full in links_in(root):
        raise Trouble(f"{full} is a link")
    return {os.path.relpath(os.path.join(d, n), root): os.stat(os.path.join(d, n)) for d, _, names in os.walk(root) for n in names if n.endswith(suffix)}


def mode_of(st):
    return "755" if st.st_mode & 0o100 else "644"


def same(listed, folder):
    """Trouble if the finished folder is not, byte for byte, what the last list says: then the checks beside the build looked at other files
    than the ones that are published."""
    try:
        with open(listed, encoding="utf-8") as f:
            want = {p: (mode, sha) for p, mode, sha in json.load(f)["inputs"]["release"]}
    except (OSError, ValueError, KeyError, TypeError) as e:
        raise Trouble(f"{listed} cannot be read: {e}") from None
    there = files_of(folder)
    for p in sorted(set(there) ^ set(want)):
        raise Trouble(f"{p} is " + ("in the folder, and no check beside the build looked at it" if p in there else "not in the folder, and was checked"))
    with concurrent.futures.ThreadPoolExecutor(4) as pool:
        for p, sha in zip(there, pool.map(lambda p: sha_of(f"{folder}/{p}"), there)):
            if (mode_of(there[p]), sha) != want[p]:
                raise Trouble(f"{p} in the folder is another file than the one that was checked")


# ---------------------------------------------------------------- on the machine that builds

def copy(source, early, name):
    """[mode, sha256, time] of the copy EARLY/release/NAME. A copy, not a link: a later stage may write into its own file again."""
    to = f"{early}/release/{name}"
    if os.path.lexists(to):
        raise Trouble(f"{name} is there from an earlier stage")
    h, tmp, st = hashlib.sha256(), f"{early}/tmp/{os.getpid()}", os.stat(source)
    with open(source, "rb") as f, open(tmp, "wb") as out:
        while b := f.read(1 << 20):
            h.update(b)
            out.write(b)
    os.chmod(tmp, int(mode_of(st), 8))
    os.utime(tmp, ns=(st.st_atime_ns, st.st_mtime_ns))
    os.makedirs(os.path.dirname(to), exist_ok=True)
    os.rename(tmp, to)
    return [mode_of(st), h.hexdigest(), st.st_mtime_ns]


def give(early, stage, commit, rows, **more):
    write_list(f"{early}/files/{stage}.json", {"name": stage, "commit": commit, "folder": f"{early}/release", "files": rows, **more})
    write_list(f"{early}/lists/{stage}.json", {"stage": stage, "commit": commit, "inputs": {"release": [r[:3] for r in rows]}})


def put(early, stage, commit, words):
    rows = []
    for w in words:
        name, _, source = w.partition("=")
        name += os.path.basename(source) if name[-1:] in ("", "/") else ""
        rows.append([name, *copy(source, early, name)])
    give(early, stage, commit, rows)


def folder(early, commit, out, stages):
    given = {}
    for s in stages[:-1]:
        try:
            with open(f"{early}/files/{s}.json", "rb") as f:
                given.update({p: row for p, *row in json.load(f)["files"]})
        except FileNotFoundError:
            give(early, s, commit, [])
    with open(f"{out}/SHA256SUMS", encoding="utf-8") as f:
        sums = {line[66:]: line[:64] for line in f.read().splitlines()}
    sums["SHA256SUMS"] = sha_of(f"{out}/SHA256SUMS")
    there, rows = files_of(out), []
    for p in sorted({*there, *sums, *given}):
        if p not in there or p not in sums:
            raise Trouble(f"{p}: " + ("not in SHA256SUMS" if p in there else "not in the finished folder"))
        row = given.get(p) or copy(f"{out}/{p}", early, p)
        if row[:2] != [mode_of(there[p]), sums[p]]:
            raise Trouble(f"{p} in the finished folder is another file than the one that was given out")
        if row[2] != there[p].st_mtime_ns:   # what the PC has already keeps its time, so its last look at this folder finds nothing to do
            os.utime(f"{out}/{p}", ns=(row[2], row[2]))
        rows.append([p, *row])
    give(early, stages[-1], commit, rows, out=out)


def also(early, name, commit, root, suffix):
    there = sorted(files_of(root, suffix).items())
    with concurrent.futures.ThreadPoolExecutor(4) as pool:
        sums = list(pool.map(lambda x: sha_of(f"{root}/{x[0]}"), there))
    write_list(f"{early}/files/{name}.json", {"name": name, "commit": commit, "folder": os.path.realpath(root),
                                              "files": [[p, mode_of(st), sha, st.st_mtime_ns] for (p, st), sha in zip(there, sums)]})


# ---------------------------------------------------------------- on the PC

def checked(text, name, commit):
    """A list from the machine. It decides which files this PC writes, so nothing in it may lead out of the folder."""
    try:
        d = json.loads(text)
        ok = d["schema"] == SCHEMA and d["name"] == name and isinstance(d["folder"], str) and all(
            len(r) == 4 and isinstance(r[0], str) and r[0] and r[0].isprintable() and not r[0].startswith("/") and os.path.normpath(r[0]) == r[0]
            and r[0].split("/")[0] != ".." and r[1] in ("644", "755") and re.fullmatch("[0-9a-f]{64}", r[2]) and isinstance(r[3], int) for r in d["files"])
    except (ValueError, KeyError, TypeError):
        ok = False
    if not ok:
        raise Trouble(f"the list {name} from the machine is no list of its files")
    if d["commit"] != commit:
        raise Trouble(f"the list {name} from the machine is of another commit than {commit}")
    return d, d["files"]


class Pull:
    def __init__(self, c, say=print):
        self.c, self.say = c, say
        self.have = {}    # sha256 -> a file here with that content
        self.listed = {}  # path in the release folder -> [mode, sha256, time]
        self.down = None  # since when the machine does not answer
        self.lock = os.open(c["lock"], os.O_RDWR | os.O_CREAT | os.O_CLOEXEC, 0o600)   # held as long as anything of this may write, rsync too

    # ---- the connection

    def on(self, script):
        try:
            r = subprocess.run([*self.c["ssh"], self.c["host"], script], stdin=subprocess.DEVNULL, capture_output=True, timeout=120)
        except subprocess.TimeoutExpired:
            raise Lost("ssh: no answer in 120 s") from None
        if r.returncode:
            raise Lost(f"ssh: {r.stderr.decode(errors='replace').strip()[-300:] or f'exit {r.returncode}'}")
        return r.stdout.decode(errors="replace")

    def patient(self, what):
        """What, tried again while the connection is away. Trouble after GIVE_UP_S."""
        while True:
            try:
                out = what()
                self.down = None
                return out
            except Lost as e:
                now = time.monotonic()
                if self.down is None:
                    self.down = now
                    self.say(f"{e}: trying again")
                if now - self.down > (ENDED_S if os.path.exists(self.c["ended"]) else self.c.get("give_up_s", GIVE_UP_S)):
                    raise Trouble(f"the machine did not answer for {now - self.down:.0f} s: {e}") from None
                time.sleep(self.c.get("pause_s", 3))

    def playing(self):
        try:
            return time.time() - os.stat(self.c["game"]).st_mtime < GAME_S
        except OSError:
            return False

    def rsync(self, *args, names=None):
        """One transfer. It ends as Lost or Trouble if it does not work. It starts again with the other limit when a game begins or ends: what is there already stays."""
        while True:
            slow = self.playing()
            limit = [f"--bwlimit={self.c['game_kbps']}"] if slow else []
            with tempfile.TemporaryFile() as listed, tempfile.TemporaryFile() as said:
                listed.write("".join(n + "\0" for n in names or ()).encode())
                listed.seek(0)
                p = subprocess.Popen(["rsync", *limit, "--timeout=60", "-e", shlex.join(self.c["ssh"]), *args],
                                     stdin=listed if names else subprocess.DEVNULL, stdout=said, stderr=said, pass_fds=[self.lock])
                try:
                    while p.poll() is None and self.playing() == slow:
                        time.sleep(0.2)
                finally:
                    turned = p.poll() is None
                    if turned:
                        p.terminate()
                        p.wait()
                if turned:
                    self.say("a game runs: slower from here" if not slow else "no game any more: at full speed")
                    continue
                said.seek(0)
                text = said.read().decode(errors="replace").strip()[-300:]
            if p.returncode in (23, 24):
                raise Trouble(f"a listed file is not on the machine any more: {text}")
            if p.returncode:
                raise Lost(f"rsync: {text or f'exit {p.returncode}'}")
            return

    # ---- the files

    def look(self):
        """The names of the lists that the machine has."""
        said = self.on(f"cd {shlex.quote(self.c['early'])} 2>/dev/null || exit 0; [ ! -e failed ] || {{ echo 'failed:'; cat failed; exit 0; }}; "
                       "for f in files/*.json; do [ ! -e \"$f\" ] || echo \"$f\"; done")
        if said.startswith("failed:"):
            raise Trouble("the machine stopped giving files out early: " + "".join(x if x.isprintable() else " " for x in said[7:300]).strip())
        return re.findall(r"^files/([a-z0-9-]+)\.json$", said, re.M)

    def list(self, name):
        return checked(self.patient(lambda: self.on(f"cat {shlex.quote(self.c['early'])}/files/{name}.json")), name, self.c["commit"])

    def fetch(self, source, to, rows):
        """Every file of the rows (path, mode, sha256, time) into the folder `to`, from the folder `source` there. Returns how many bytes came."""
        arriving, came = self.c["arriving"], 0
        os.makedirs(arriving, exist_ok=True)
        for attempt in range(TRIES + 1):
            missing = []
            for p, mode, sha, when in rows:
                full = f"{to}/{p}"
                if self.have.get(sha) != full and not (os.path.isfile(full) and not os.path.islink(full) and sha_of(full) == sha):
                    if sha not in self.have or not self.twin(self.have[sha], full, sha):
                        missing.append(p)
                        continue
                self.have[sha] = full
                os.chmod(full, int(mode, 8))
                os.utime(full, ns=(when, when))
            if not missing:
                return came
            if attempt == TRIES:
                raise Trouble(f"{missing[0]} arrived {TRIES} times, and never as its list says")
            self.patient(lambda: self.rsync("--times", "--partial", "--inplace", "-z", "--compress-choice=zstd", "--from0", "--files-from=-",
                                            f"{self.c['host']}:{source}/", f"{arriving}/", names=missing))  # noqa: B023
            wanted = {p: sha for p, _, sha, _ in rows}
            for p in missing:
                got, full = f"{arriving}/{p}", f"{to}/{p}"
                came += os.path.getsize(got)
                if sha_of(got) != wanted[p]:
                    self.say(f"{p}: not what its list says; fetching it again")
                    os.unlink(got)
                    continue
                os.makedirs(os.path.dirname(full), exist_ok=True)
                os.replace(got, full)
                self.have[wanted[p]] = full

    def twin(self, source, full, sha):
        """The same content under another name: copied here."""
        tmp = f"{self.c['arriving']}/.twin"
        try:
            shutil.copyfile(source, tmp)
        except OSError:
            return False
        if sha_of(tmp) != sha:
            return False
        os.makedirs(os.path.dirname(full), exist_ok=True)
        os.replace(tmp, full)
        return True

    @staticmethod
    def only(root, keep):
        """Removes what is in the folder and not in `keep`: files of an earlier run."""
        for d, dirs, names in os.walk(root, topdown=False):
            for n in names:
                if os.path.relpath(os.path.join(d, n), root) not in keep:
                    os.unlink(os.path.join(d, n))
            for n in dirs:
                full = os.path.join(d, n)
                if os.path.islink(full):
                    os.unlink(full)
                elif not os.listdir(full):
                    os.rmdir(full)

    def stage(self, name):
        t0 = time.monotonic()
        d, rows = self.list(name)
        new = [r for r in rows if r[0] not in self.listed]
        for p, *row in rows:
            if self.listed.setdefault(p, row) != row:
                raise Trouble(f"{p}: {name} lists another file than an earlier stage")
        came = self.fetch(d["folder"], self.c["to"], new)
        inputs = {"release": [r[:3] for r in rows]}
        if name == self.c["stages"][-1]:
            inputs["relay"] = self.whole(d.get("out"))
        write_list(f"{self.c['lists']}/{name}.json", {"stage": name, "commit": d["commit"], "inputs": inputs})
        self.say(f"{name}: {len(new)} files, {came / 1e6:.1f} MB in {time.monotonic() - t0:.1f} s")

    def whole(self, out):
        """The finished folder: nothing else is in it, and remote-build.sh's own look at it (fetch_folder) finds nothing to do. Returns the files
        that say what this PC signed, for the checks here."""
        self.only(self.c["to"], self.listed)
        self.patient(lambda: self.rsync("-a", "--delete", f"{self.c['host']}:{out}/", f"{self.c['to']}/"))
        relay = []
        for name, source in sorted(self.c["relay"].items()):
            with open(source, "rb") as f:
                write(f"{self.c['relay_to']}/{name}", f.read())
            relay.append([name, "644", sha_of(f"{self.c['relay_to']}/{name}")])
        return relay

    def beside(self, name):
        t0 = time.monotonic()
        d, rows = self.list(name)
        to = self.c["also"][name]
        os.makedirs(to, exist_ok=True)
        came = self.fetch(d["folder"], to, rows)
        self.only(to, {r[0] for r in rows})
        self.say(f"{name}: {len(rows)} files, {came / 1e6:.1f} MB in {time.monotonic() - t0:.1f} s")

    def run(self):
        """Until the folder is whole and what lies beside it is here. Trouble: it will not be."""
        for n in range(self.c.get("lock_s", 120) + 1):
            try:
                fcntl.flock(self.lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
                break
            except BlockingIOError:
                if n == self.c.get("lock_s", 120):
                    raise Trouble("a transfer of an earlier run still writes here") from None
                time.sleep(1)
        os.makedirs(self.c["to"], exist_ok=True)
        for root in (self.c["to"], self.c["arriving"], *self.c["also"].values()):
            for link in links_in(root):   # an earlier copy of the whole folder may have brought one: nothing is written through it
                os.unlink(link)
        for root in (self.c["to"], *self.c["also"].values()):   # what an earlier run fetched
            for p in files_of(root) if os.path.isdir(root) else ():
                self.have.setdefault(sha_of(f"{root}/{p}"), f"{root}/{p}")
        stages, beside = list(self.c["stages"]), list(self.c["also"])
        while stages:
            ended = os.path.exists(self.c["ended"])   # asked first: what the build listed before its end is seen below
            there = self.patient(self.look)
            now = [("stage", s) for s in stages[:-1] if s in there] + [("beside", n) for n in beside if n in there]
            if not now and stages[:-1] == [] and stages[-1] in there:
                now = [("stage", stages[-1])]
            for kind, name in now:
                getattr(self, kind)(name)
                (stages if kind == "stage" else beside).remove(name)
            if not now:
                if ended:
                    raise Trouble(f"the build ended, and it never listed {', '.join(stages)}")
                time.sleep(self.c.get("pause_s", 2))
        shutil.rmtree(self.c["arriving"], ignore_errors=True)


def end_with_caller():
    """remote-build.sh may be killed without a word: nobody would ever say that the build has ended."""
    PR_SET_PDEATHSIG = 1
    caller = os.getppid()
    ctypes.CDLL(None).prctl(PR_SET_PDEATHSIG, signal.SIGTERM)
    if os.getppid() != caller:
        sys.exit(143)


def one_transfer(config, args):
    with open(config, encoding="utf-8") as f:
        c = json.load(f)
    signal.signal(signal.SIGTERM, lambda *_: sys.exit(143))
    end_with_caller()
    try:
        Pull(c, lambda text: print(f"remote-build: {text}", flush=True)).rsync(*args)
    except Trouble as e:
        print(e, file=sys.stderr)
        return 23
    except Lost as e:
        print(e, file=sys.stderr)
        return 12
    return 0


def pull(config):
    with open(config, encoding="utf-8") as f:
        c = json.load(f)
    t0 = time.monotonic()

    def say(text):
        print(f"early files ({time.monotonic() - t0:.0f} s): {text}", flush=True)
    signal.signal(signal.SIGTERM, lambda *_: sys.exit(143))   # so that the transfer that runs is ended too
    end_with_caller()
    try:
        Pull(c, say).run()
    except (Trouble, OSError) as e:
        say(f"given up: {e}. The files come when the build is done")
        return 3
    say("the release folder is here")
    return 0


if __name__ == "__main__":
    command, rest = sys.argv[1] if len(sys.argv) > 1 else "", sys.argv[2:]
    try:
        if command == "put" and len(rest) >= 3:
            put(*rest[:3], rest[3:])
        elif command == "folder" and len(rest) >= 4:
            folder(*rest[:3], rest[3:])
        elif command == "also" and len(rest) == 5:
            also(*rest)
        elif command == "pull" and len(rest) == 1:
            sys.exit(pull(rest[0]))
        elif command == "rsync" and len(rest) >= 3:
            sys.exit(one_transfer(rest[0], rest[1:]))
        else:
            sys.exit(__doc__)
    except (Trouble, OSError) as e:
        sys.exit(f"early_files.py {command}: {e}")
