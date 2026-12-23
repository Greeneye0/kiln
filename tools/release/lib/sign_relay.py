#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The PC's side of the signing relay of a release that is built on a rented machine (tools/release/remote-build.sh).

  sign_relay.py serve CONFIG.json     answers the machine's requests (lib/sign-relay.sh) until the build job ends
  sign_relay.py audit FOLDER LOG      every signed PE file in the finished folder is one that this relay signed

The keys are used here only and never sent. What is signed is a closed list, by the file's path on the machine:
  - Kiln's own files: soundcook's helper, kilnctl.exe, kiln.exe, the DLLs and programs the last release's runtime has at
    the same place (and the names in "allow_new"), the library checker's folder, the launcher, its setup and uninstaller;
  - other people's files that Tauri has signed too (Python, NSIS plugins): only when their bytes, without a signature, are
    those of the copy on this PC.
Each path is signed a fixed number of times per run. A file has to be a PE file. The updater key signs two files, whose names this
side makes itself; the setup only when it is byte for byte one that this run signed. Nothing is signed while another job
runs on the machine: serve holds every slot of it (jobs that run there are waited for, never stopped). Everything signed is a line in the log."""
import fcntl, hashlib, io, json, os, re, shutil, struct, subprocess, sys, tempfile, time, zipfile
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import pe_equiv

PE_MAX = 600 << 20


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
    """A PE file without its signature: also the zero bytes a signer puts before it (to a multiple of 8)."""
    u = pe_equiv.unsigned(b)
    return u + bytes(-len(u) % 8)


def runtime_names(zip_path):
    with zipfile.ZipFile(zip_path) as z:
        return {n for n in z.namelist() if n.lower().endswith((".dll", ".exe")) and not n.startswith("kiln/dotnet/")}


class Policy:
    """Which file at which path may be signed, and how often. check() returns the reason against it, or ''."""

    def __init__(self, work, out, version, runtime, foreign):
        self.work, self.out, self.version = work, out, version
        self.runtime, self.foreign = set(runtime), set(foreign)   # paths in the runtime zip; sha256 of content()
        self.count, self.made = {}, {}                            # path -> times; sha256 of a signed file -> path

    def limit(self, path):
        """(times, class) for a path on the machine, or None"""
        w = self.work + "/"
        if re.fullmatch(r"/tmp/makensis[A-Za-z0-9]{6}", path):
            return 1, "uninstaller"
        if path.startswith(self.out + "/sdk/library-check/"):
            rest = path[len(self.out) + 19:]
            ok = re.fullmatch(r"Kiln\.[A-Za-z]+\.dll|Kiln\.LibraryCheck\.exe", rest)
            return (1, "own") if ok else None
        if not path.startswith(w):
            return None
        rel = path[len(w):]
        if rel in ("cook-helpers/kiln-soundcook.exe", "win-bin/kilnctl.exe", "win-bin/kiln.exe"):
            return 1, "own"
        if rel.startswith("stage/"):
            part = rel.split("/", 2)
            return (1, "own") if len(part) == 3 and part[2] in self.runtime else None
        bundle = "cargo/x86_64-pc-windows-msvc/release/"
        if rel == bundle + "kiln-launcher.exe":
            return 2, "own"                                       # the direct build and the Nexus build
        if rel == f"{bundle}bundle/nsis/Kiln Launcher_{self.version}_x64-setup.exe":
            return 2, "setup"
        if re.fullmatch(re.escape(bundle) + r"nsis/x64/Plugins/x86-unicode/(additional/)?[A-Za-z_]+\.dll", rel):
            return 2, "foreign"
        if re.fullmatch(r"src/\.cache/python-win-x64/root/[A-Za-z0-9_-]+\.(dll|exe)", rel):
            return 2, "foreign"
        return None

    def check(self, path, data):
        if os.path.normpath(path) != path or not path.startswith("/"):
            return f"{path}: not a plain path"
        lim = self.limit(path)
        if lim is None:
            return f"{path}: not on the list of files a release signs"
        times, cls = lim
        if self.count.get(path, 0) >= times:
            return f"{path}: signed {times} time(s) in this run already"
        if cls == "uninstaller" and sum(1 for p in self.count if p.startswith("/tmp/makensis")) >= 2:
            return f"{path}: a third uninstaller"
        if len(data) > PE_MAX or not is_pe(data):
            return f"{path}: not a PE file"
        if cls == "foreign" and sha(content(data)) not in self.foreign:
            return f"{path}: not the file this PC has under that name"
        if cls in ("uninstaller", "setup") and b"Nullsoft" not in data[:1 << 20]:
            return f"{path}: not an NSIS program"
        if cls == "own" and has_signature(data) and sha(data) not in self.made:
            return f"{path}: has a signature that is not from this run"
        self.count[path] = self.count.get(path, 0) + 1
        return ""


class Machine:
    """The rented machine over one multiplexed SSH connection (its host key pinned by tools/hzN)."""

    def __init__(self, ssh, host):
        self.ssh, self.host = ssh, host

    def run(self, script, data=None, check=True):
        r = subprocess.run(self.ssh + [self.host, script], input=data, capture_output=True)
        if check and r.returncode:
            raise RuntimeError(f"ssh: {r.stderr.decode(errors='replace').strip()[-400:]}")
        return r.stdout.decode(errors="replace")

    def rsync(self, *args):
        e = " ".join(subprocess.list2cmdline([a]) if " " not in a else "'" + a + "'" for a in self.ssh)
        r = subprocess.run(["rsync", "-e", e, *args], capture_output=True)
        if r.returncode:
            raise RuntimeError(f"rsync: {r.stderr.decode(errors='replace').strip()[-400:]}")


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


def serve(cfg):
    c = json.load(open(cfg))
    m = Machine(c["ssh"], c["host"])
    pol = Policy(c["vm_work"], c["vm_out"], c["version"], runtime_names(c["last_runtime"]) | set(c.get("allow_new", [])),
                 foreign_files(c))
    slots = Slots(c["tools"], c["runner"], c["pid"])
    if os.path.exists(c["log"]):  # --resume: what the run before signed
        for l in map(json.loads, open(c["log"])):
            if "out" in l:
                pol.made[l["out"]] = l["path"]
    log = open(c["log"], "a", buffering=1)
    tmp = c["tmp"]
    names = {f"{c['vm_out']}/linux/kiln-launcher_{c['version']}_amd64.AppImage": "linux",
             f"{c['vm_out']}/windows/kiln-launcher_{c['version']}_x64-setup.exe": "windows"}
    say = lambda t: print(f"sign-relay: {t}", flush=True)
    relay, waiting, fails = c["relay"], "", 0
    alive = lambda: os.path.exists(f"/proc/{c['pid']}") and open(f"/proc/{c['pid']}/stat").read().split(") ")[1][0] != "Z"
    while alive():
        time.sleep(1)
        why = slots.alone()
        try:
            ids = [i for i in m.run(f"cd {relay}/req 2>/dev/null && ls -1 | sed -n 's/\\.ready$//p'", check=False).split()
                   if re.fullmatch(r"[0-9]+-[0-9]+", i)]
            if not ids:
                continue
            why = why or " ".join(m.run(OTHERS).split())
            if why:
                if why != waiting:
                    say(f"a request waits: {why}")
                waiting = why
                continue
            waiting = ""
            for i in ids:
                try:
                    one(c, m, pol, log, tmp, names, say, relay, i)
                except (OSError, ValueError, IndexError, struct.error) as e:  # a request that is not what it should be
                    answer(m, relay, i, f"unreadable request: {e}")
                    say(f"REFUSED: unreadable request: {e}")
            fails = 0
        except RuntimeError as e:  # the connection: the request is still there, asked again
            fails += 1
            say(f"{e} (try {fails})")
            if fails > 30:
                return 1
            time.sleep(3)
    return 0


def answer(m, relay, i, why):
    m.run(f"rm -f {relay}/req/{i}.ready; cat >{relay}/resp/{i}.{'failed' if why else 'done'}", data=why.encode())


def one(c, m, pol, log, tmp, names, say, relay, i):
    d = os.path.join(tmp, i)
    shutil.rmtree(d, ignore_errors=True)
    os.makedirs(d)
    req = f"{relay}/req/{i}"
    m.rsync("-r", "--no-links", "--max-size=600m", f"{m.host}:{req}/", d + "/")
    kind = open(os.path.join(d, "kind")).read().strip()
    paths = open(os.path.join(d, "paths")).read().splitlines()
    why, done = "", []
    if kind == "authenticode":
        files = [os.path.join(d, "files", str(n)) for n in range(len(paths))]
        before = []
        for p, f in zip(paths, files):
            data = open(f, "rb").read()
            why = pol.check(p, data)
            if why:
                break
            before.append(sha(data))
        if not why:
            # jsign wants a name with an ending; the file's own, in a folder of its own
            named = []
            for n, (p, f) in enumerate(zip(paths, files)):
                b = os.path.basename(p)
                t = os.path.join(d, "s", str(n), b if b.lower().endswith((".dll", ".exe")) else b + ".exe")
                os.makedirs(os.path.dirname(t))
                os.rename(f, t)
                named.append(t)
            r = subprocess.run([*c["signer"], *named], stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
            if r.returncode:  # the signer's own words stay here
                why = "signing failed on the PC"
                say(f"the signer: {r.stderr.decode(errors='replace').strip()[-600:]}")
            for p, t, f, b in zip(paths, named, files, before):
                if why:
                    break
                data = open(t, "rb").read()
                if not has_signature(data):
                    why = f"{p}: no signature after signing"
                    break
                pol.made[sha(data)] = p
                log.write(json.dumps({"t": time.strftime("%FT%T%z"), "path": p, "in": b, "out": sha(data)}) + "\n")
                os.rename(t, f)
            if not why:  # only the changed bytes travel: the machine still has the unsigned file
                m.rsync("-r", "--inplace", "--no-whole-file", os.path.join(d, "files") + "/", f"{m.host}:{req}/files/")
                done = [os.path.basename(p) for p in paths]
    elif kind == "updater":
        p = paths[0] if len(paths) == 1 else ""
        sub = names.get(p)
        if not sub:
            why = f"{p or paths}: not a file the updater key signs"
        else:
            local = os.path.join(c["out"], sub, os.path.basename(p))
            os.makedirs(os.path.dirname(local), exist_ok=True)
            m.rsync("--no-links", f"{m.host}:{p}", local)
            data = open(local, "rb").read()
            if sub == "windows" and sha(data) not in pol.made:
                why = f"{p}: not a setup this run signed"
            elif sub == "linux" and data[:4] != b"\x7fELF":
                why = f"{p}: not an AppImage"
            else:
                env = dict(os.environ, TAURI_SIGNING_PRIVATE_KEY_PASSWORD=open(c["key"] + ".password").read().rstrip("\n"))
                r = subprocess.run([*c["tauri"], "signer", "sign", "-f", c["key"], "--app-version", c["version"], local],
                                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, env=env)
                if r.returncode or not os.path.exists(local + ".sig"):
                    why = f"{p}: the updater key did not sign it"
                else:
                    log.write(json.dumps({"t": time.strftime("%FT%T%z"), "path": p, "updater": sha(data)}) + "\n")
                    m.rsync(local + ".sig", f"{m.host}:{req}/sig")
                    done = [os.path.basename(p)]
    else:
        why = f"unknown request {kind[:40]!r}"
    shutil.rmtree(d, ignore_errors=True)
    answer(m, relay, i, why)
    say(f"REFUSED: {why}" if why else f"signed ({kind}) {len(done)}: {' '.join(done[:4])}{' ...' if len(done) > 4 else ''}")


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


def audit(folder, log):
    ours = {json.loads(l).get("out") for l in open(log)}
    seen, bad = 0, []

    def look(name, b):
        nonlocal seen
        if is_pe(b) and has_signature(b) and "/kiln/dotnet/" not in "/" + name:
            seen += 1
            if sha(b) not in ours:
                bad.append(name)
        if name.lower().endswith(".zip"):
            with zipfile.ZipFile(io.BytesIO(b)) as z:
                for n in z.namelist():
                    if n.lower().endswith((".dll", ".exe")):
                        look(n if n.startswith("kiln/dotnet/") else f"{name}!{n}", z.read(n))
    for d, _, files in os.walk(folder):
        for n in files:
            if n.lower().endswith((".dll", ".exe", ".zip")) and "/sdk/api/" not in d + "/":
                p = os.path.join(d, n)
                look(os.path.relpath(p, folder), open(p, "rb").read())
    for b in bad:
        print(f"signed, but not by this run's relay: {b}")
    print(f"{seen} signed PE files in the folder, {len(bad)} of them unknown to the relay")
    return 1 if bad or not seen else 0


if __name__ == "__main__":
    if len(sys.argv) == 3 and sys.argv[1] == "serve":
        sys.exit(serve(sys.argv[2]))
    if len(sys.argv) == 4 and sys.argv[1] == "audit":
        sys.exit(audit(sys.argv[2], sys.argv[3]))
    sys.exit(__doc__)
