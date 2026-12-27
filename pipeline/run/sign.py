#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The signatures of a release, on the one machine that has the keys. No other step knows where they are.

    sign.py KIND            signs what the steps before made
    sign.py KIND --verify   what is there now is that, signed, and nothing else

KIND is a line of FILES below, or "updater". What a step before gives lies in $PIPE_DEP; each file's name is one that the release's list
knows: tools/release/lib/sign_relay.py, Policy, the same list and the same reasons to refuse as for a release from release.sh. A file that is
not on it is not signed, and neither is anything beside it.

A file is signed once per content: tools/release/authenticode.sh sign-once keeps each signed file and gives it back as long as the unsigned
bytes are the same. So a step that is started again gives the same bytes, and nothing that stands on them is built again.

The private file (KILN_RELEASE_PRIVATE) says where the keys are, never what they are: sign.updater, sign.kept, home. Each step leaves
signed.jsonl, the lines that `sign_relay.py audit` holds against the finished folder."""
import contextlib
import glob
import json
import os
import re
import shutil
import subprocess
import sys
import tarfile
import tempfile
import time
import zipfile

sys.path[:0] = ["tools/pipe", "tools/release/lib"]   # both have a release.py: here it is pipe's
import release  # noqa: E402
import sign_relay as relay  # noqa: E402
from formats import PipeError  # noqa: E402

WORK, OUT = "/w", "/o"   # the folders of a release as the list names them; nothing lies there
CARGO = f"{WORK}/cargo/x86_64-pc-windows-msvc/release"
PLUGINS = f"{CARGO}/nsis/x64/Plugins/x86-unicode"
PYTHON = f"{WORK}/src/.cache/python-win-x64/root"
NAMES = "pipeline/run/signed-names.txt"
KEPT_DAYS = 30           # what no release asked for in this time is not kept any longer
WORDS = 100              # logs of the signer that are kept

# KIND: [(a file or a folder in $PIPE_DEP, what the list calls it, the same in $PIPE_OUT)]. {V} is the release.
FILES = {
    "cook-helper": [("cook-helper/cook-helpers/kiln-soundcook.exe", f"{WORK}/cook-helpers/kiln-soundcook.exe", "cook-helpers/kiln-soundcook.exe")],
    "programs": [("rust-stamped-windows-signed/cli/kilnctl.exe", f"{WORK}/win-bin/kilnctl.exe", "release/runtime/kilnctl.exe"),
                 ("rust-stamped-windows-signed/cli/kiln.exe", f"{WORK}/win-bin/kiln.exe", "release/sdk/kiln.exe")],
    "runtime": [("release-stage/unsigned", f"{WORK}/stage", "signed")],
    "library-check": [("library-check/unsigned", f"{OUT}/sdk/library-check", "signed")],
    "setup-parts": [("setup-parts/unsigned/plugins", PLUGINS, "signed/plugins"),
                    ("setup-parts/unsigned/python", PYTHON, "signed/python")],
    "setup-files": [("setup-programs/unsigned/direct/kiln-launcher.exe", f"{CARGO}/kiln-launcher.exe", "signed/direct/kiln-launcher.exe"),
                    ("setup-programs/unsigned/nexus/kiln-launcher.exe", f"{CARGO}/kiln-launcher.exe", "signed/nexus/kiln-launcher.exe"),
                    ("setup-uninstallers/unsigned/direct/uninstall.exe", "/tmp/makensisDirect", "signed/direct/uninstall.exe"),
                    ("setup-uninstallers/unsigned/nexus/uninstall.exe", "/tmp/makensisNexusM", "signed/nexus/uninstall.exe")],
    "setup-direct": [("setup-direct/setup.exe", f"{CARGO}/bundle/nsis/Kiln Launcher_{{V}}_x64-setup.exe", "release/windows/kiln-launcher_{V}_x64-setup.exe")],
    "setup-nexus": [("setup-nexus/setup.exe", f"{CARGO}/bundle/nsis/Kiln Launcher_{{V}}_x64-setup.exe", "release/nexus/windows/kiln-launcher_{V}_x64-setup.exe")],
}
UPDATER = [("launcher-appimage/release/linux/kiln-launcher_{V}_amd64.AppImage", "linux"),
           ("sign-setup-direct/release/windows/kiln-launcher_{V}_x64-setup.exe", "windows")]


def stop(text):
    sys.exit(f"sign: {text}")


def read(path):
    with open(path, "rb") as f:
        return f.read()


def write(path, data):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "wb") as f:
        f.write(data)


def files_of(kind, version):
    """[(the file here, what the list calls it, its place in $PIPE_OUT)]"""
    out, dep = [], os.environ["PIPE_DEP"]
    for here, listed, to in FILES[kind]:
        path = f"{dep}/{here}"
        if os.path.isdir(path):
            inside = sorted(os.path.relpath(os.path.join(d, n), path) for d, _, names in os.walk(path) for n in names)
            out += [(f"{path}/{n}", f"{listed}/{n}", f"{to}/{n}") for n in inside]
        elif os.path.isfile(path):
            out.append((path, listed.replace("{V}", version), to.replace("{V}", version)))
        else:
            stop(f"there is no {here}: the step {here.split('/')[0]} did not leave it")
    return out or stop(f"nothing to sign for {kind}")


def others():
    """Files of other people: Python's and NSIS's, as the fetch steps got them, by the pinned sums of their archives. {sha256 of content}"""
    out, dep = set(), os.environ["PIPE_DEP"]

    def take(name, data):
        if name.lower().endswith((".dll", ".exe")) and relay.is_pe(data):
            out.add(relay.sha(relay.content(data)))

    def archive(f):
        with zipfile.ZipFile(f) as z:
            for n in z.namelist():
                take(n, z.read(n))
    for path in glob.glob(f"{dep}/fetch-python-win/*"):
        archive(path)
    with tarfile.open(f"{dep}/fetch-pack-tools/files.tar") as t:
        for m in t:
            if m.name.endswith(".zip"):
                archive(t.extractfile(m))
            else:
                take(m.name, t.extractfile(m).read())
    return out


def policy(kind, version):
    names = [x for x in read(NAMES).decode().split("\n") if x and not x.startswith("#")] if kind == "runtime" else []
    return relay.Policy(WORK, OUT, version, names, others() if kind == "setup-parts" else ())


def asked(kind, version):
    """[(what the list calls it, its place, its bytes)] of all that is to be signed, judged as one request: all of it or nothing"""
    rows, pol = files_of(kind, version), policy(kind, version)
    why = pol.names([listed for _, listed, _ in rows])
    if kind == "runtime" and "not on the list" in why:
        why += f"\n  If the runtime has a new file of ours, it needs its line in {NAMES}."
    out = []
    for path, listed, to in rows if not why else ():
        data = read(path)
        why = why or pol.check(listed, data)
        out.append((listed, to, data))
    if why:
        stop(f"REFUSED, nothing is signed: {why}")
    return out


def signer(p, what, *files):
    """Runs the private file's command, or authenticode.sh with this word. Returns "", or where its words are if it failed. They stay on this
    machine: the log of this step goes to the one that builds, and an account's name or an address of the signing service is not for it."""
    env = dict(os.environ)
    if p.get("home"):
        env["HOME"] = p["home"]
    env["KILN_RELEASE_CACHE"] = kept(p)
    key, word = {"sign": ("sign.command", "sign-once"), "verify": ("sign.check", "verify")}[what]
    words = f"{p['state']}/signer"
    os.makedirs(words, mode=0o700, exist_ok=True)
    for old in sorted(glob.glob(f"{glob.escape(words)}/*.log"), key=os.path.basename)[:-WORDS]:
        with contextlib.suppress(FileNotFoundError):   # another signing step tidies too
            os.remove(old)
    said = f"{words}/{time.strftime('%Y%m%d-%H%M%S')}-{what}-{os.getpid()}.log"
    # authenticode.sh keeps its pass for the signing service there: of this call alone, two steps that sign side by side must not write one file
    room = f"/run/user/{os.getuid()}"
    with open(said, "ab") as log, tempfile.TemporaryDirectory(prefix="kiln-sign-", dir=room if os.access(room, os.W_OK) else os.environ["TMPDIR"]) as alone:
        done = subprocess.run([*(p.get(key) or ["tools/release/authenticode.sh", word]), *files], env={**env, "XDG_RUNTIME_DIR": alone},
                              stdin=subprocess.DEVNULL, stdout=log, stderr=log)
    return f"on the machine with the keys, in {said}" if done.returncode else ""


def kept(p):
    return p.get("sign.kept") or f"{p['state']}/signed-files"


def tidy(p, used):
    """Of the kept files, those that were used now are young again, and those that nobody used for long go."""
    now = time.time()
    for path in glob.glob(f"{glob.escape(kept(p))}/signed/*/*.*"):
        if not re.fullmatch(r"[0-9a-f]{64}\.[0-9a-f]{64}", os.path.basename(path)):
            continue
        try:
            if os.path.basename(path) in used:
                os.utime(path)
            elif now - os.stat(path).st_mtime > KEPT_DAYS * 86400:
                os.remove(path)
        except FileNotFoundError:   # another signing step tidies too
            pass


def record(rows):
    now = time.strftime("%FT%T%z")
    write(f"{os.environ['PIPE_OUT']}/signed.jsonl", "".join(json.dumps({"t": now, **r}) + "\n" for r in rows).encode())


def sign(kind, version):
    p, todo, copies = release.private(), asked(kind, version), []
    for i, (_, to, data) in enumerate(todo):   # the signer wants names that end as a program's; each in a folder of its own
        copies.append(f"{os.environ['TMPDIR']}/sign/{i}/{os.path.basename(to)}")
        write(copies[-1], data)
    words = signer(p, "sign", *copies)
    if words:
        stop(f"the signer did not sign these {len(todo)} file(s). What it said is {words}. Nothing was given out; start the run again when it can")
    rows, used = [], set()
    for (listed, to, data), copy in zip(todo, copies):
        after = read(copy)
        rows.append({"path": listed, "in": relay.sha(data), "out": relay.sha(after)})
        used.add(f"{rows[-1]['in']}.{rows[-1]['out']}")
        write(f"{os.environ['PIPE_OUT']}/{to}", after)
    record(rows)
    tidy(p, used)
    print(f"{len(rows)} file(s) signed for {kind}")


def verify(kind, version):
    out, bad = os.environ["PIPE_OUT"], []
    todo = asked(kind, version)
    rows = [json.loads(x) for x in read(f"{out}/signed.jsonl").splitlines()]
    if [r["path"] for r in rows] != [listed for listed, _, _ in todo]:
        stop("signed.jsonl does not name the files that were asked for")
    for (listed, to, data), row in zip(todo, rows):
        after = read(f"{out}/{to}")
        if not relay.is_pe(after) or not relay.has_signature(after):
            bad.append(f"{to} has no signature")
        elif relay.content(after) != relay.content(data):
            bad.append(f"{to} is another program than the one that was to be signed")
        elif (row["in"], row["out"]) != (relay.sha(data), relay.sha(after)):
            bad.append(f"signed.jsonl has another SHA-256 for {to}")
    have = {os.path.relpath(os.path.join(d, n), out) for d, _, names in os.walk(out) for n in names}
    bad += [f"{x} is here, and nobody asked for it" for x in sorted(have - {to for _, to, _ in todo} - {"signed.jsonl"})]
    p = release.private()
    if not bad and signer(p, "verify", *(f"{out}/{to}" for _, to, _ in todo)):   # which? one by one now
        bad = [f"{to}: its signature does not verify. What was said about it is {words}" for _, to, _ in todo if (words := signer(p, "verify", f"{out}/{to}"))] or \
              ["the signatures did not verify, and one by one they do: start the run again"]
    if bad:
        stop("\n  ".join(["the signed files are not what they must be:", *bad]))


# ---- the updater's key: every launcher installs what it signed

def updater(version):
    p, dep, rows = release.private(), os.environ["PIPE_DEP"], []
    key, pol = p["sign.updater"], policy("updater", version)
    try:
        password = read(key + ".password").decode().rstrip("\n")
    except OSError as e:
        raise PipeError(f"sign: the password of the updater's key cannot be read, it is in the file sign.updater names, with .password behind it: {e.strerror}", "INFRA") from None
    for x in map(json.loads, read(f"{dep}/sign-setup-direct/signed.jsonl").splitlines()):   # only a setup that this run signed
        pol.made[x["out"]] = x["path"]
    tauri = f"{os.environ['TMPDIR']}/launcher"
    shutil.copytree("launcher", tauri, ignore=lambda d, names: [n for n in names if d == "launcher" and n not in ("package.json", "bun.lock", "bunfig.toml", "packages")])
    for d, _, _ in os.walk(tauri):   # a step's sources are read only, and the copy has their modes
        os.chmod(d, 0o755)
    if subprocess.run([sys.executable, "pipeline/run/bun-packages.py", "install", tauri, f"{dep}/fetch-launcher-bun/bun.tar"]).returncode:
        stop("the Tauri program that uses the key could not be unpacked")
    for name, system in UPDATER:
        name = name.replace("{V}", version)
        data = read(f"{dep}/{name}")
        why = pol.check_updater(system, name, data)
        if why:
            stop(f"REFUSED: {why}")
        local = f"{os.environ['TMPDIR']}/{os.path.basename(name)}"
        write(local, data)
        env = dict(os.environ, TAURI_SIGNING_PRIVATE_KEY_PASSWORD=password)
        r = subprocess.run([f"{tauri}/node_modules/.bin/tauri", "signer", "sign", "-f", key, "--app-version", release.build_id(version), local],
                           stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, env=env)
        if r.returncode or not os.path.exists(local + ".sig"):
            stop(f"the updater's key did not sign {os.path.basename(name)} (what Tauri says about it is not shown: it handles the key)")
        write(f"{os.environ['PIPE_OUT']}/{name.split('/', 1)[1]}.sig", read(local + ".sig"))
        rows.append({"path": f"{OUT}/{system}/{os.path.basename(name)}", "updater": relay.sha(data)})
    record(rows)
    write(f"{os.environ['PIPE_OUT']}/updater.pub", public_half(p))


def public_half(p):
    """The key that is built into the launcher. sign.updater_pub is for builds with a key made for a test, which no launcher outside takes."""
    if p.get("sign.updater_pub"):
        return read(p["sign.updater_pub"])
    return (json.loads(read("launcher/src-tauri/tauri.conf.json"))["plugins"]["updater"]["pubkey"] + "\n").encode()


def verify_updater(version):
    out, dep, files = os.environ["PIPE_OUT"], os.environ["PIPE_DEP"], []
    if read(f"{out}/updater.pub") != public_half(release.private()):
        stop("updater.pub is not the key that the launcher has")
    for name, _ in UPDATER:   # release.py looks for FILE.sig beside FILE
        name = name.replace("{V}", version)
        files.append(f"{os.environ['TMPDIR']}/check/{os.path.basename(name)}")
        os.makedirs(os.path.dirname(files[-1]), exist_ok=True)
        os.symlink(f"{dep}/{name}", files[-1])
        shutil.copyfile(f"{out}/{name.split('/', 1)[1]}.sig", files[-1] + ".sig")
    if subprocess.run([sys.executable, "-I", "tools/release/lib/release.py", "verify", "--pubkey", f"{out}/updater.pub",
                       "--version", release.build_id(version), *files]).returncode:
        stop("a launcher would refuse this update: the signature was not made with the key whose public half it has")


def main(args):
    version = os.environ.get("KILN_RELEASE_NAME") or stop("KILN_RELEASE_NAME is not set: `pipe run release` sets it from the release's data file")
    checks = args[1:] == ["--verify"]
    if not args or args[1:] and not checks or args[0] not in (*FILES, "updater"):
        sys.exit(__doc__)
    if args[0] == "updater":
        return (verify_updater if checks else updater)(version)
    (verify if checks else sign)(args[0], version)


if __name__ == "__main__":
    try:
        main(sys.argv[1:])
    except PipeError as e:   # the private file is not there, or has no such value
        release.report(e.verdict, str(e))
        sys.exit(str(e))
