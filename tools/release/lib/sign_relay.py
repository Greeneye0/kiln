#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The PC's side of the signing relay of a release that is built on a rented machine (tools/release/remote-build.sh).

  sign_relay.py serve CONFIG.json     answers the machine's requests (lib/sign-relay.sh) until the build job ends
  sign_relay.py audit FOLDER LOG      every signed PE file in the finished folder is one that this relay signed
  sign_relay.py new-files TREE LAST_RUNTIME_ZIP [NAME...]
                                      before the build: a program the tree puts into the runtime that the last release's did
                                      not have, and that no NAME allows, is said here (exit 1) with the setting to give

The keys are used here only and never sent. What is signed is a closed list, by the file's path on the machine:
  - Kiln's own files: soundcook's helper, kilnctl.exe, kiln.exe, the DLLs and programs the last release's runtime has at
    the same place (and the names in "allow_new"), the library checker's folder, the launcher, its setup and uninstaller;
  - other people's files that Tauri has signed too (Python, NSIS plugins): only when their bytes, without a signature, are
    those of the copy on this PC. "signer_once" signs these (authenticode.sh sign-once: once per version of theirs, then kept
    on this PC); a kept file is only sent when it is the asked one, byte for byte but for its signature.
Each file is signed a fixed number of times per run, a runtime file once whatever stage folder it is in. The names are judged
before a byte is fetched, and what is checked and signed is the copy here. A file has to be a PE file. The updater key signs two
files, once each per run, whose names this side makes itself (a test build's have VERSION-beta.N and are signed for
VERSION+beta.N): an AppImage, and a setup only when it is byte for byte a setup that this run signed. A file that came early
(CONFIG's "early", lib/early_files.py) is not fetched again when it is the one the machine asks for, by its SHA-256. Nothing
is signed while another job runs on the machine: serve holds every slot of it (jobs that run
there are waited for, never stopped). Everything signed is a line in the log.
serve ends with 0; with 3 when it refused something (the build cannot be good then); with 1 when it had to give up."""
import collections, fcntl, glob, hashlib, io, json, os, re, shlex, shutil, struct, subprocess, sys, tarfile, time, zipfile
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import pe_equiv

PE_MAX = 600 << 20
GIVE_UP_S = 600   # so long without the machine, and the relay ends (the job's own connection is dead by then too)


def sha(b):
    return hashlib.sha256(b).hexdigest()


def is_pe(b):
    if b[:2] != b"MZ" or len(b) < 0x100:
        return False
    pe = struct.unpack_from("<I", b, 0x3C)[0]
    return pe + 24 < len(b) and b[pe:pe + 4] == b"PE\0\0"


def has_signature(b):
    pe = struct.unpack_from("<I", b, 0x3C)[0]
    dd = pe + 24 + (96 if struct.unpack_from("<H", b, pe + 24)[0] == 0x10B else 112)
    return struct.unpack_from("<I", b, dd + 32)[0] != 0


def content(b):
    """A PE file without its signature: also the zero bytes a signer puts before it (to a multiple of 8). ValueError when the
    signature is not the end of the file: what stands between other bytes would go unseen here, and Windows would load it."""
    u = pe_equiv.unsigned(b)
    return u + bytes(-len(u) % 8)


def runtime_names(zip_path):
    with zipfile.ZipFile(zip_path) as z:
        return {n for n in z.namelist() if n.lower().endswith((".dll", ".exe")) and not n.startswith("kiln/dotnet/")}


def planned_runtime(tree):
    """The programs that a list in the tree puts into the runtime zip, by their paths there. The lists are the packing's own
    (tools/package/stage.sh: every native service and plugin folder with a CMakeLists.txt, every managed service;
    tools/typegen/build-game.sh: Kiln.Game once for each verified game build). The zip's other programs are a fixed set."""
    def text(path):
        with open(path, encoding="utf-8") as f:
            return f.read()

    def lists(*parts):
        return [(os.path.basename(os.path.dirname(p)), p) for p in glob.glob(os.path.join(glob.escape(tree), *parts))]

    names = set()
    for folder, p in lists("native", "services", "*", "CMakeLists.txt"):
        if folder != "labbot":  # lab servers only: stage.sh leaves it out
            m = re.search(r"^\s*kiln_service\(\s*([\w-]+)", text(p), re.M)  # (creature_control builds kiln-creature-control.dll)
            names.add(f"kiln/services/kiln-{m[1] if m else folder}.dll")
    names |= {f"kiln/plugins/kiln-{folder}.dll" for folder, p in lists("native", "plugins", "*", "CMakeLists.txt")
              if "Builds no plugin" not in text(p)}
    if os.path.isfile(os.path.join(tree, "native", "plugins", "emf", "lua", "CMakeLists.txt")):
        names.add("kiln/plugins/emf-lua/lua.dll")
    for _, p in lists("managed", "services", "*", "*.csproj"):
        m = re.search(r"<AssemblyName>([^<]+)</AssemblyName>", text(p))
        names.add(f"kiln/host/{m[1] if m else os.path.basename(p)[:-7]}.dll")
    for side, p in lists("sigdb", "types", "*", "*.json"):
        exe = os.path.basename(p)[:-5]
        record = os.path.join(tree, "sigdb", "builds", side, exe + ".json")
        if side not in ("server", "client") or not re.fullmatch("[0-9a-f]{64}", exe) or not os.path.isfile(record):
            continue
        dump = json.loads(text(p))
        if (dump.get("schema"), dump.get("side"), dump.get("exe_sha256")) == (2, side, exe) and json.loads(text(record)).get("verified") is True:
            names.add(f"kiln/host/game/{side}-{exe[:12]}/Kiln.Game.dll")
    return names


def new_files(tree, last_runtime, allowed):
    """What to say before a build whose runtime will hold a program the signing would refuse, or ''."""
    missing = sorted(planned_runtime(tree) - runtime_names(last_runtime) - set(allowed))
    if not missing:
        return ""
    return (f"the runtime will hold {len(missing)} program file(s) that the last release's did not have ({last_runtime}):\n"
            + "".join(f"  {n}\n" for n in missing)
            + "The signing refuses them in the middle of the build. If they belong there, run the same command with\n"
            + f'  KILN_REMOTE_SIGN_NEW="{" ".join(sorted(set(allowed) | set(missing)))}"')


class Policy:
    """Which file at which path may be signed, and how often. names() judges a request's paths, check() one file; both return
    the reason against it, or ''. check() counts."""

    def __init__(self, work, out, version, runtime, foreign):
        self.work, self.out, self.version = work, out, version
        self.runtime, self.foreign = set(runtime), set(foreign)   # paths in the runtime zip; sha256 of content()
        self.count, self.made = collections.Counter(), {}         # what counts -> times; sha256 of a signed file -> path

    def limit(self, path):
        """(times, class, what counts) for a path on the machine, or None"""
        w = self.work + "/"
        if re.fullmatch(r"/tmp/makensis[A-Za-z0-9]{6}", path):
            return 2, "uninstaller", "uninstaller"                # a new name each time: the direct build and the Nexus build
        if path.startswith(self.out + "/sdk/library-check/"):
            rest = path[len(self.out) + 19:]
            ok = re.fullmatch(r"Kiln\.[A-Za-z]+\.dll|Kiln\.LibraryCheck\.exe", rest)
            return (1, "own", path) if ok else None
        if not path.startswith(w):
            return None
        rel = path[len(w):]
        if rel in ("cook-helpers/kiln-soundcook.exe", "win-bin/kilnctl.exe", "win-bin/kiln.exe"):
            return 1, "own", path
        if rel.startswith("stage/"):
            # the component's folder is the machine's word: a runtime file counts by its path in the zip, not once per folder
            part = rel.split("/", 2)
            return (1, "own", "runtime:" + part[2]) if len(part) == 3 and part[2] in self.runtime else None
        bundle = "cargo/x86_64-pc-windows-msvc/release/"
        if rel == bundle + "kiln-launcher.exe":
            return 2, "own", path                                 # the direct build and the Nexus build
        if rel == f"{bundle}bundle/nsis/Kiln Launcher_{self.version}_x64-setup.exe":
            return 2, "setup", path
        if re.fullmatch(re.escape(bundle) + r"nsis/x64/Plugins/x86-unicode/(additional/)?[A-Za-z_]+\.dll", rel):
            return 2, "foreign", path
        if re.fullmatch(r"src/\.cache/python-win-x64/root/[A-Za-z0-9_-]+\.(dll|exe)", rel):
            return 2, "foreign", path
        if re.fullmatch(r"signed-once/new/[A-Za-z0-9_-]+\.(dll|exe)", rel):
            return 1, "foreign", path                             # release.sh's copies of both, asked for together
        return None

    def names(self, paths):
        new = collections.Counter()
        for path in paths:
            if os.path.normpath(path) != path or not path.startswith("/"):
                return f"{path}: not a plain path"
            lim = self.limit(path)
            if lim is None:
                return f"{path}: not on the list of files a release signs"
            times, cls, what = lim
            new[what] += 1
            if self.count[what] + new[what] > times:
                return f"{path}: " + ("a third uninstaller" if cls == "uninstaller" else f"signed {times} time(s) in this run already")
        return "" if paths else "a request without a file"

    def check(self, path, data):
        why = self.names([path])
        if why:
            return why
        _, cls, what = self.limit(path)
        if len(data) > PE_MAX or not is_pe(data):
            return f"{path}: not a PE file"
        try:
            bare = sha(content(data))
        except (ValueError, IndexError, struct.error):
            return f"{path}: not a PE file with its signature at the end"
        if cls == "foreign" and bare not in self.foreign:
            return f"{path}: not the file this PC has under that name"
        if cls in ("uninstaller", "setup") and b"Nullsoft" not in data[:1 << 20]:
            return f"{path}: not an NSIS program"
        if cls != "foreign" and has_signature(data) and sha(data) not in self.made:
            return f"{path}: has a signature that is not from this run"
        self.count[what] += 1
        return ""

    def check_updater(self, sub, path, data):
        """The updater key: every launcher installs what it signed. Once per run and file."""
        if self.count["updater:" + sub]:
            return f"{path}: signed with the updater key in this run already"
        if sub == "windows":
            made = self.limit(self.made.get(sha(data), ""))
            if not made or made[1] != "setup":
                return f"{path}: not a setup this run signed"
        elif data[:4] != b"\x7fELF" or data[8:11] != b"AI\x02":
            return f"{path}: not an AppImage"
        self.count["updater:" + sub] += 1
        return ""


class Machine:
    """The rented machine over one multiplexed SSH connection (its host key pinned by tools/hzN). RuntimeError: the connection
    (asked again); ValueError: what was asked for is not there or cannot be read."""

    def __init__(self, ssh, host):
        self.ssh, self.host = ssh, host

    @staticmethod
    def _run(cmd, limit, data=None):
        try:
            return subprocess.run(cmd, input=data, capture_output=True, timeout=limit)
        except subprocess.TimeoutExpired:
            raise RuntimeError(f"{cmd[0]}: no end after {limit} s") from None

    def run(self, script, data=None):
        r = self._run(self.ssh + [self.host, script], 120, data)
        if r.returncode:
            raise RuntimeError(f"ssh: {r.stderr.decode(errors='replace').strip()[-400:]}")
        return r.stdout.decode(errors="replace")

    def rsync(self, *args):
        r = self._run(["rsync", "-e", shlex.join(self.ssh), *args], 3600)
        if r.returncode in (23, 24):  # a file is missing or unreadable
            raise ValueError(f"rsync: {r.stderr.decode(errors='replace').strip()[-400:]}")
        if r.returncode:
            raise RuntimeError(f"rsync: {r.stderr.decode(errors='replace').strip()[-400:]}")

    def fetch(self, folder, names, to, limit):
        """The named files of a folder there (plain files up to LIMIT, no links) into the folder TO."""
        os.makedirs(to, exist_ok=True)
        self.rsync("-r", "--no-links", f"--max-size={limit}", *(f"--include=/{n}" for n in names), "--exclude=*",
                   f"{self.host}:{folder}/", to + "/")


class Slots:
    """Every slot of the machine: held here from the moment the build has started, so that no other job starts beside it.
    Jobs that run there already are waited for."""

    def __init__(self, tools, runner, pid):
        self.tools, self.runner, self.pid, self.held, self.begun = tools, runner, pid, {}, False

    def build_slot(self):
        """The slot tools/run holds for the build itself; 0 when it holds none (not started, or its 2 hours are over)."""
        try:
            whole = json.load(open(os.path.join(self.tools, ".run", "whole.json")))
        except (OSError, ValueError):
            return 0
        if whole.get("runner") != self.runner or whole.get("pid") != self.pid or not whole.get("started"):
            return 0
        self.begun = True
        return whole.get("slot") or 0

    def alone(self):
        """'' when no other job has a slot there, else why not"""
        own = self.build_slot()
        if not self.begun:  # before that a slot taken here would keep the build itself out
            return f"the build has not started on {self.runner}"
        d = os.path.join(self.tools, "." + self.runner)
        n = int(open(os.path.join(d, "slots")).read().strip() or 16)
        for i in range(1, n + 1):
            if i not in self.held and i != own:
                f = open(os.path.join(d, f"{i}.lock"), "a")
                try:
                    fcntl.flock(f, fcntl.LOCK_EX | fcntl.LOCK_NB)
                    self.held[i] = f
                except OSError:
                    f.close()
        rest = [i for i in range(1, n + 1) if i not in self.held and i != own]
        return f"{len(rest)} other job(s) still run on {self.runner}" if rest else ""


# on the machine itself: job locks that are held, but for the build's own (slot 90)
OTHERS = ("for f in ~/kiln-runner/jobs/s*.lock; do [ -e \"$f\" ] || continue; [ \"${f##*/}\" = s90.lock ] && continue; "
          "flock -n \"$f\" true || echo \"${f##*/}\"; done")


def started(pid):
    """The process's start time while it runs, else None: a later process with the same number is another one."""
    try:
        f = open(f"/proc/{pid}/stat").read().rsplit(")", 1)[1].split()
    except (OSError, IndexError):
        return None
    return None if f[0] == "Z" else f[19]


def clean(text):
    """Text of the machine for the log and the terminal: one line, no control characters."""
    return "".join(x if x.isprintable() else "?" for x in text[:600])


def say(text):
    print(f"sign-relay: {clean(text)}", flush=True)


def serve(cfg):
    c = json.load(open(cfg))
    begun = started(c["pid"])
    relay = Relay(c)
    slots = Slots(c["tools"], c["runner"], c["pid"])
    waiting, down = "", None
    try:
        while begun and started(c["pid"]) == begun:
            time.sleep(1)
            why = slots.alone()
            try:
                ids = relay.waiting()
                if ids:
                    why = why or " ".join(relay.m.run(OTHERS).split())
                    if why and why != waiting:
                        say(f"a request waits: {why}")
                    waiting = why
                    for i in () if why else ids:
                        relay.one(i)
                down = None
            except RuntimeError as e:  # the connection: the request is still there, asked again
                down = down or time.monotonic()
                say(f"{e} (for {time.monotonic() - down:.0f} s)")
                if time.monotonic() - down > GIVE_UP_S:
                    return 1
                time.sleep(3)
    finally:
        shutil.rmtree(c["tmp"], ignore_errors=True)
    return 3 if relay.refused else 0


class Relay:
    def __init__(self, c):
        self.c, self.m = c, Machine(c["ssh"], c["host"])
        self.pol = Policy(c["vm_work"], c["vm_out"], c["version"],
                          runtime_names(c["last_runtime"]) | set(c.get("allow_new", [])), foreign_files(c))
        if os.path.exists(c["log"]):  # --resume: what the run before signed
            for l in map(json.loads, open(c["log"])):
                if "out" in l:
                    self.pol.made[l["out"]] = l["path"]
        self.log = open(c["log"], "a", buffering=1)
        self.updater = {f"{c['vm_out']}/linux/kiln-launcher_{c['name']}_amd64.AppImage": "linux",
                        f"{c['vm_out']}/windows/kiln-launcher_{c['name']}_x64-setup.exe": "windows"}
        self.answers = {}   # request -> (why not, kind, names): judged, but the machine may not have the answer yet
        self.refused = 0

    def waiting(self):
        r = self.c["relay"]
        ids = self.m.run(f"if [ -d {r}/req ]; then ls -1 {r}/req | sed -n 's/\\.ready$//p'; fi").split()
        return [i for i in ids if re.fullmatch(r"[0-9]+-[0-9]+", i)]

    def one(self, i):
        """Judge and sign a request once; send the answer until it got there (a second try signs nothing again)."""
        d = os.path.join(self.c["tmp"], i)
        if i not in self.answers:
            shutil.rmtree(d, ignore_errors=True)
            os.makedirs(d)
            kind, names, why = "", [], ""
            try:
                kind, names, why = self.judge(i, d)
            except (OSError, ValueError, IndexError, struct.error) as e:  # a request that is not what it should be
                say(f"unreadable request: {e}")
                why = "unreadable request"                                # (this PC's words stay here)
            self.answers[i] = why, kind, names
            if why:
                self.refused += 1
                say(f"REFUSED: {why}")
        why, kind, names = self.answers[i]
        req, resp = f"{self.c['relay']}/req/{i}", f"{self.c['relay']}/resp/{i}"
        if not why:
            try:
                if kind == "authenticode":  # only the changed bytes travel: the machine still has the unsigned file
                    self.m.rsync("-r", "--inplace", "--no-whole-file", os.path.join(d, "files") + "/", f"{self.m.host}:{req}/files/")
                else:
                    self.m.rsync(os.path.join(d, "sig"), f"{self.m.host}:{req}/sig")
            except ValueError as e:
                say(f"the machine does not take the signed files: {e}")
                why = "the signed files cannot be written there"
        end = "failed" if why else "done"
        self.m.run(f"cat >{resp}.part && mv {resp}.part {resp}.{end} && rm -f {req}.ready", data=why.encode())
        del self.answers[i]
        shutil.rmtree(d, ignore_errors=True)
        if not why:
            say(f"signed ({kind}) {len(names)}: {' '.join(names[:4])}{' ...' if len(names) > 4 else ''}")

    def judge(self, i, d):
        """(kind, names, why not). What is signed is in d/files/N or d/sig then."""
        req = f"{self.c['relay']}/req/{i}"
        self.m.fetch(req, ["kind", "paths", "sha256"], d, 1 << 20)
        kind = open(os.path.join(d, "kind")).read().strip()
        paths = open(os.path.join(d, "paths")).read().split("\n")[:-1]
        names = [os.path.basename(p) for p in paths]
        if kind == "authenticode":
            return kind, names, self.pol.names(paths) or self.authenticode(req, d, paths)
        if kind == "updater":
            if len(paths) != 1 or paths[0] not in self.updater:
                return kind, names, f"{' '.join(paths)}: not a file the updater key signs"
            return kind, names, self.updater_sign(d, paths[0], self.updater[paths[0]])
        return kind, names, f"unknown request {kind[:40]!r}"

    def record(self, **row):
        self.log.write(json.dumps({"t": time.strftime("%FT%T%z"), **row}) + "\n")

    def authenticode(self, req, d, paths):
        numbers = [str(n) for n in range(len(paths))]
        self.m.fetch(req + "/files", numbers, os.path.join(d, "files"), PE_MAX)
        files, before = [os.path.join(d, "files", n) for n in numbers], []
        others = {p: "" for p in paths if self.pol.limit(p)[1] == "foreign"}
        for p, f in zip(paths, files):
            data = open(f, "rb").read()
            why = self.pol.check(p, data)
            if why:
                return why
            before.append(sha(data))
            if p in others:
                others[p] = sha(content(data))
        # jsign wants a name with an ending; the file's own, in a folder of its own
        named = []
        for n, p, f in zip(numbers, paths, files):
            b = os.path.basename(p)
            t = os.path.join(d, "s", n, b if b.lower().endswith((".dll", ".exe")) else b + ".exe")
            os.makedirs(os.path.dirname(t))
            os.rename(f, t)
            named.append(t)
        signer = self.c.get("signer_once") if len(others) == len(paths) else None
        r = subprocess.run([*(signer or self.c["signer"]), *named], stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
        if r.returncode:  # the signer's own words stay here
            say(f"the signer: {r.stderr.decode(errors='replace').strip()[-600:]}")
            return "signing failed on the PC"
        after = [open(t, "rb").read() for t in named]
        for p, data in zip(paths, after):
            if not has_signature(data):
                return f"{p}: no signature after signing"
            if p in others and sha(content(data)) != others[p]:
                return f"{p}: another file after signing"
        for p, t, f, b, data in zip(paths, named, files, before, after):
            self.pol.made[sha(data)] = p
            self.record(path=p, **{"in": b}, out=sha(data))
            os.rename(t, f)
        return ""

    def updater_sign(self, d, p, sub):
        c, name = self.c, os.path.basename(p)
        local, here = os.path.join(d, name), os.path.join(c["out"], sub, name)
        data, asked = b"", ""
        if os.path.isfile(os.path.join(d, "sha256")):
            asked = open(os.path.join(d, "sha256")).read().strip()
        if not re.fullmatch("[0-9a-f]{64}", asked):
            return f"{p}: asked for without its sha256"
        if c.get("early") and os.path.isfile(here):
            data = open(here, "rb").read()
            if asked == sha(data):
                with open(local, "wb") as f:   # what is signed is this copy, whatever happens to the file meanwhile
                    f.write(data)
            else:
                data = b""
        if not data:
            self.m.fetch(os.path.dirname(p), [name], d, PE_MAX)
            data = open(local, "rb").read()
            if asked != sha(data):
                return f"{p}: not the file any more that was asked for"
        why = self.pol.check_updater(sub, p, data)
        if why:
            return why
        env = dict(os.environ, TAURI_SIGNING_PRIVATE_KEY_PASSWORD=open(c["key"] + ".password").read().rstrip("\n"))
        r = subprocess.run([*c["tauri"], "signer", "sign", "-f", c["key"], "--app-version", c["build_id"], local],
                           stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, env=env)
        if r.returncode or not os.path.exists(local + ".sig"):
            return f"{p}: the updater key did not sign it"
        self.record(path=p, updater=sha(data))
        os.rename(local + ".sig", os.path.join(d, "sig"))
        if c.get("early"):   # the folder is lib/early_files.py's then
            return ""
        keep = os.path.join(c["out"], sub)  # the folder's fetch then finds these big files here
        os.makedirs(keep, exist_ok=True)
        shutil.move(local, os.path.join(keep, name))
        return ""


def foreign_files(c):
    out = set()
    for z in c["foreign_zips"]:
        with zipfile.ZipFile(z) as f:
            out |= {sha(content(b)) for b in map(f.read, f.namelist()) if is_pe(b)}
    for root in c["foreign_dirs"]:
        for d, _, files in os.walk(root):
            for n in files:
                if n.lower().endswith((".dll", ".exe")):
                    b = open(os.path.join(d, n), "rb").read()
                    if is_pe(b):
                        out.add(sha(content(b)))
    return out


def unzstd(b):
    return subprocess.run(["zstd", "-dcq"], input=b, stdout=subprocess.PIPE, check=True).stdout


def audit(folder, log):
    rows = [json.loads(l) for l in open(log)]
    ours = {r["out"] for r in rows if "out" in r}
    updater = {r["updater"] for r in rows if "updater" in r}
    seen, bad = 0, []

    def look(name, b, dotnet=False):
        nonlocal seen
        if is_pe(b) and has_signature(b) and not dotnet:
            seen += 1
            if sha(b) not in ours:
                bad.append(f"signed, but not by this run's relay: {name}")
        if name.lower().endswith(".tar.zst"):  # the same runtime, as the direct launchers download it
            with tarfile.open(fileobj=io.BytesIO(unzstd(b))) as t:
                for m in t:
                    if m.isfile() and m.name.lower().endswith((".dll", ".exe")):
                        look(f"{name}!{m.name}", t.extractfile(m).read(), m.name.startswith("kiln/dotnet/"))
        if name.lower().endswith(".zip"):
            with zipfile.ZipFile(io.BytesIO(b)) as z:
                for n in z.namelist():
                    if n.lower().endswith((".dll", ".exe")):  # kiln/dotnet: the .NET runtime, with Microsoft's signatures
                        look(f"{name}!{n}", z.read(n), n.startswith("kiln/dotnet/"))
    for d, _, files in os.walk(folder):
        for n in files:
            p = os.path.join(d, n)
            rel = os.path.relpath(p, folder)
            if n.lower().endswith((".dll", ".exe", ".zip", ".tar.zst")) and not rel.startswith("sdk/api/"):
                look(rel, open(p, "rb").read())
            if n.endswith(".sig") and (not os.path.exists(p[:-4]) or sha(open(p[:-4], "rb").read()) not in updater):
                bad.append(f"has an updater signature, but not from this run's relay: {rel[:-4]}")
            if n.lower().endswith("-setup.exe") and not has_signature(open(p, "rb").read()):
                bad.append(f"not signed: {rel}")
    for b in bad:
        print(clean(b))
    print(f"{seen} signed PE files in the folder, {len(bad)} problem(s)")
    return 1 if bad or not seen else 0


if __name__ == "__main__":
    if len(sys.argv) == 3 and sys.argv[1] == "serve":
        sys.exit(serve(sys.argv[2]))
    if len(sys.argv) == 4 and sys.argv[1] == "audit":
        sys.exit(audit(sys.argv[2], sys.argv[3]))
    if len(sys.argv) >= 4 and sys.argv[1] == "new-files":
        sys.exit(new_files(sys.argv[2], sys.argv[3], sys.argv[4:]) or 0)
    sys.exit(__doc__)
