#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Brings what a build needs from the network, as one file that is the same every time. For steps of kind "fetch".

    fetch.py crates LOCK                          crates.tar: every crate of a Cargo.lock, each checked against the lock's checksum
                                                  (STEP/FILE.tar:PATH: a lock inside the tar of a step it depends on)
    fetch.py npm    LOCK                          npm.tar: every package of a package-lock.json that Linux x64 installs, checked likewise
    fetch.py nuget  LIST                          nuget.tar: the packages of a list with lines "id version sha256"
    fetch.py git    URL COMMIT                    source.tar: the files of a commit and of its submodules, as git's objects have them
    fetch.py fork   URL SUBMODULE.commit COMMIT   the same for the commit that a submodule of this repository is pinned to, with the notes about
                                                  it that tools/release/lib/sf-source.sh leaves in a source export (KILN-SOURCE-…).
                                                  COMMIT says which one the step's sha256 belongs to: another pin needs "update"
    fetch.py file   URL                           the file itself, under its own name
    fetch.py files  LIST                          files.tar: the files of a list with lines "name sha256 url"

    fetch.py update [STEP…]                       in a checkout: runs these fetch steps (all) and writes their new sha256 into
                                                  the step files (pipeline/steps.toml, pipeline/checks/). For after a lock file, a list or a pin changed.
    fetch.py pins                                 exit 1 when a submodule is pinned to another commit than its step names

The tar holds plain files, sorted, without times or owners. Its SHA-256 is in the step: other bytes end the step."""
import base64
import concurrent.futures
import glob
import hashlib
import io
import json
import os
import re
import subprocess
import sys
import tarfile
import tempfile
import time
import tomllib
import urllib.error
import urllib.request

AGENT = "kiln-build"
TRIES = 4


def stop(text):
    sys.exit(f"fetch: {text}")


def lost(text):
    """The network failed, or the server: the machine's trouble (INFRA), never a red step."""
    if os.environ.get("PIPE_REPORT"):
        with open(os.environ["PIPE_REPORT"], "w", encoding="utf-8") as f:
            json.dump({"verdict": "INFRA", "message": text}, f)
    stop(text)


def get(url):
    for n in range(TRIES):
        try:
            with urllib.request.urlopen(urllib.request.Request(url, headers={"User-Agent": AGENT}), timeout=60) as r:
                return r.read()
        except (OSError, urllib.error.URLError) as e:
            code = getattr(e, "code", 0)
            if 400 <= code < 500 and code not in (408, 429):
                stop(f"{url}: {e}")
            if n + 1 == TRIES:
                lost(f"{url} did not come: {e}")
            time.sleep(2 ** n)


def checked(name, url, kind, want):
    data = get(url)
    got = hashlib.new(kind, data).hexdigest()
    if got != want:
        stop(f"{name}: {url} has the {kind} {got}, not {want}")
    return name, data


def all_of(jobs):
    """[(name, url, hash kind, hex)] -> {name: bytes}"""
    with concurrent.futures.ThreadPoolExecutor(16) as pool:
        return dict(pool.map(lambda j: checked(*j), jobs))


def pack(path, files, comment=None):
    """files: {name: bytes or (bytes, mode) or (a link's target as str, mode)}. comment: a commit, for `git get-tar-commit-id`"""
    with open(path, "wb") as f, tarfile.open(fileobj=f, mode="w", format=tarfile.PAX_FORMAT, pax_headers={"comment": comment} if comment else {}) as tar:
        for name in sorted(files):
            data, mode = files[name] if isinstance(files[name], tuple) else (files[name], 0o644)
            info = tarfile.TarInfo(name)
            info.mode = mode
            if isinstance(data, str):
                info.type, info.linkname = tarfile.SYMTYPE, data
                tar.addfile(info)
            else:
                info.size = len(data)
                tar.addfile(info, io.BytesIO(data))


def text_of(where):
    """A file of the repository, or with STEP/FILE.tar:PATH one inside the tar of a dependency."""
    box, _, path = where.rpartition(":")
    if not box:
        with open(path, "rb") as f:
            return f.read()
    with tarfile.open(f"{os.environ['PIPE_DEP']}/{box}") as tar:
        return tar.extractfile(path).read()


def crates(out, where):
    rows = [p for p in tomllib.loads(text_of(where).decode())["package"] if "source" in p]
    for p in rows:
        if p["source"] != "registry+https://github.com/rust-lang/crates.io-index" or "checksum" not in p:
            stop(f"{where}: {p['name']} {p['version']} comes from {p['source']}: only crates.io with a checksum is taken")
    pack(f"{out}/crates.tar", all_of([(f"{p['name']}-{p['version']}.crate", f"https://static.crates.io/crates/{p['name']}/{p['name']}-{p['version']}.crate",
                                       "sha256", p["checksum"]) for p in rows]))


def npm(out, where):
    def fits(p):
        return all(not p.get(k) or v in p[k] or (any(x.startswith("!") for x in p[k]) and f"!{v}" not in p[k])
                   for k, v in (("os", "linux"), ("cpu", "x64"), ("libc", "glibc")))
    jobs = {}
    for path, p in json.loads(text_of(where))["packages"].items():
        if p.get("resolved") and not p.get("link") and fits(p):
            kind, _, sum_ = p["integrity"].split()[0].partition("-")
            name = re.sub(r"^https://registry\.npmjs\.org/", "", p["resolved"])
            if name == p["resolved"]:
                stop(f"{where}: {path} comes from {p['resolved']}: only registry.npmjs.org is taken")
            jobs[name.replace("/", "~")] = (p["resolved"], kind, base64.b64decode(sum_).hex())
    pack(f"{out}/npm.tar", all_of([(name, *job) for name, job in jobs.items()]))


def nuget(out, where):
    rows = [line.split() for line in text_of(where).decode().splitlines() if line.strip() and not line.startswith("#")]
    pack(f"{out}/nuget.tar", all_of([(f"{i.lower()}.{v}.nupkg", f"https://api.nuget.org/v3-flatcontainer/{i.lower()}/{v}/{i.lower()}.{v}.nupkg", "sha256", s)
                                     for i, v, s in rows]))


def git(out, url, commit, notes=None):
    """notes: a function of (the commit's time, {path of a submodule: its commit}) that gives more files."""
    if not re.fullmatch(r"[0-9a-f]{40}", commit):
        stop(f"{commit} is not a full commit id")
    env = {**{k: v for k, v in os.environ.items() if not k.startswith("GIT_")}, "GIT_CONFIG_GLOBAL": "/dev/null", "GIT_CONFIG_SYSTEM": "/dev/null",
           "GIT_TERMINAL_PROMPT": "0", "GIT_NO_REPLACE_OBJECTS": "1"}

    def run(repo, *args):
        r = subprocess.run(["git", "-C", repo, *args], env=env, stdout=subprocess.PIPE)
        if r.returncode:
            stop(f"git {' '.join(args)[:100]} failed")
        return r.stdout

    files, inside, when = {}, {}, []

    def take(url, commit, below):
        with tempfile.TemporaryDirectory() as repo:
            run(repo, "init", "--quiet", "--bare")
            for n in range(TRIES):
                if subprocess.run(["git", "-C", repo, "fetch", "--quiet", "--no-tags", "--depth", "1", url, commit], env=env).returncode == 0:
                    break
                time.sleep(2 ** n)
            run(repo, "fsck", "--full", "--no-reflogs", "--no-dangling")  # every object hashes to its name, the commit's down to each file
            when.append(int(run(repo, "show", "-s", "--format=%ct", commit)))
            rows = [r.split(b"\t", 1) for r in run(repo, "ls-tree", "-rz", commit).split(b"\0") if r]
            modules = {}
            for meta, raw in rows:
                mode, _, blob = meta.decode().split()
                path = raw.decode()
                if mode == "160000":
                    modules[path] = inside[below + path] = blob
                    continue
                data = run(repo, "cat-file", "blob", blob)
                if path.rpartition("/")[2] == ".gitattributes" and b"filter=lfs" in data:
                    stop(f"{url}: {below}{path} keeps files in LFS: they would be missing")
                files[below + path] = (data.decode(), 0o777) if mode == "120000" else (data, 0o755 if mode == "100755" else 0o644)
            if modules:
                said = subprocess.run(["git", "config", "--file", "-", "--get-regexp", r"^submodule\..*\.(path|url)$"], input=files[below + ".gitmodules"][0],
                                      env=env, stdout=subprocess.PIPE, check=True).stdout.decode()
                named = {}
                for line in said.splitlines():
                    key, _, value = line.partition(" ")
                    named.setdefault(key.rpartition(".")[0], {})[key.rpartition(".")[2]] = value
                urls = {m["path"]: m["url"] for m in named.values()}
        for path, sub in modules.items():
            take(urls[path], sub, f"{below}{path}/")

    take(url, commit, "")
    files.update(notes(when[0], inside) if notes else {})
    pack(f"{out}/source.tar", files, commit)


def pinned(pin):
    if os.path.exists(pin):
        with open(pin, encoding="ascii") as f:
            return f.read().strip()
    # that file is there only for a step; in a checkout git has the pin
    said = subprocess.run(["git", "ls-files", "-s", "--", pin.removesuffix(".commit")], stdout=subprocess.PIPE, text=True, check=True).stdout.split()
    return said[1] if said[:1] == ["160000"] else stop(f"{pin}: {pin.removesuffix('.commit')} is no submodule here")


def moved(name, pin, commit):
    now = pinned(pin)
    return "" if now == commit else f"{pin.removesuffix('.commit')} is pinned to {now}, and the sha256 in {name} is the one of {commit}: pipeline/run/fetch.py update"


def pins():
    with open("pipeline/steps.toml", "rb") as f:
        runs = {n: s["run"].split() for n, s in tomllib.load(f)["step"].items() if s.get("run", "").startswith("pipeline/run/fetch.py fork ")}
    bad = [x for x in (moved(f"[step.{n}]", *run[3:5]) for n, run in runs.items()) if x]
    if bad or not runs:
        stop("\n".join(bad) or "pipeline/steps.toml has no step that runs fetch.py fork")


def fork(out, url, pin, commit):
    if why := moved("its step", pin, commit):
        stop(why)
    name = "/".join(url.removesuffix(".git").split("/")[-2:])
    git(out, url, commit, lambda when, inside: {
        "KILN-SOURCE-COMMIT": f"{name} {commit}\n".encode(), "KILN-SOURCE-EPOCH": f"{when}\n".encode(),
        "KILN-SOURCE-SUBMODULES.json": (json.dumps([{"path": p, "commit": c} for p, c in sorted(inside.items())], indent=2) + "\n").encode()})


def file(out, url):
    with open(f"{out}/{url.rpartition('/')[2]}", "wb") as f:
        f.write(get(url))


def files(out, where):
    rows = [line.split() for line in text_of(where).decode().splitlines() if line.strip() and not line.startswith("#")]
    if bad := [r for r in rows if len(r) != 3 or not re.fullmatch(r"[0-9a-f]{64}", r[1]) or not r[2].startswith("https://")]:
        stop(f"{where}: {' '.join(bad[0])} is no line of the form: name sha256 https://…")
    pack(f"{out}/files.tar", all_of([(name, url, "sha256", want) for name, want, url in rows]))


def update(names):
    texts, steps, place = {}, {}, {}
    for path in ("pipeline/steps.toml", *sorted(glob.glob("pipeline/checks/*.toml"))):
        with open(path, encoding="utf-8") as f:
            texts[path] = f.read()
        for n, s in tomllib.loads(texts[path]).get("step", {}).items():
            if s.get("kind") == "fetch":
                steps[n], place[n] = s, path
    for name in names or steps:
        if name not in steps:
            stop(f"{name} is no fetch step")
    # a step's dependencies first: they are fetched too, into the folder where it looks for them
    with tempfile.TemporaryDirectory() as tmp:
        done = {}

        def bring(name):
            if name in done:
                return
            for d in steps[name].get("deps", ()):
                bring(d)
            out = f"{tmp}/{name}"
            os.mkdir(out)
            run = steps[name]["run"].split()
            if run[1:2] == ["fork"]:
                run[4] = pinned(run[3])
                texts[place[name]] = texts[place[name]].replace(steps[name]["run"], " ".join(run))
            subprocess.run([sys.executable, *run], env={**os.environ, "PIPE_OUT": out, "PIPE_DEP": tmp}, check=True)
            (made,) = os.listdir(out)
            with open(f"{out}/{made}", "rb") as f:
                done[name] = hashlib.file_digest(f, "sha256").hexdigest()

        for name in names or steps:
            bring(name)
        for name, new in done.items():
            text, head = texts[place[name]], f"[step.{name}]\n"
            at = text.index(head) + len(head)
            end = text.find("\n[", at) + 1 or len(text)
            body, n = re.subn(r'(?m)^(sha256\s*=\s*)"[0-9a-f]*"', rf'\g<1>"{new}"', text[at:end])
            if n != 1:
                stop(f"[step.{name}] has no line sha256 = \"…\"")
            print(f"{name}: {new}{'' if new != steps[name].get('sha256') else ' (as before)'}")
            texts[place[name]] = text[:at] + body + text[end:]
    for path in {place[name] for name in done}:
        with open(path, "w", encoding="utf-8") as f:
            f.write(texts[path])


def main(argv):
    what = {"crates": crates, "npm": npm, "nuget": nuget, "git": git, "fork": fork, "file": file, "files": files}
    if argv[:1] == ["update"]:
        update(argv[1:])
    elif argv == ["pins"]:
        pins()
    elif argv and argv[0] in what:
        what[argv[0]](os.environ["PIPE_OUT"], *argv[1:])
    else:
        sys.exit(__doc__)


if __name__ == "__main__":
    main(sys.argv[1:])
