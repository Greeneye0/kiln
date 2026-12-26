#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Brings a built release to the machine that publishes it, whole or not at all: build.to/VERSION/{release,symbols,image,relay} of the private
file, where `pipe run release:VERSION` looks for it. That it is there says nothing about its checks: that command asks for those itself.

    deliver.py             what the steps before made, as one folder: release/ and symbols/ of each, image/ (server-image), relay/ (what was
                           signed: signed.jsonl of every sign-* step, and updater.pub)
    deliver.py --verify    the folder there is that, byte for byte, and SHA256SUMS names its files

Another build of the same version that lies there is kept beside it, as VERSION.before, until the next one comes. One that has gone public is
never replaced: what players have must stay the folder that its receipt speaks of. While `pipe run release:VERSION`, `pipe go` or another run's
deliver works on that version, this one waits, and then gives up."""
import filecmp
import json
import os
import shutil
import subprocess
import sys

sys.path.insert(0, "tools/pipe")
import release  # noqa: E402
from formats import PipeError  # noqa: E402

PARTS = ("release", "symbols")
WAIT_S = float(os.environ.get("KILN_DELIVER_WAIT_S", 120))
SPARE = 1 << 30   # what is left free on that disk


def stop(text):
    sys.exit(f"deliver: {text}")


def walk(root):
    return sorted(os.path.relpath(os.path.join(d, n), root) for d, _, names in os.walk(root) for n in names)


def wanted():
    """{path in the folder: the file here}, and the lines of relay/signed.jsonl"""
    dep, out, lines = os.environ["PIPE_DEP"], {}, []
    for step in sorted(os.listdir(dep)):
        for x in walk(f"{dep}/{step}"):
            if x.split("/")[0] in PARTS:
                to = x
            elif step == "server-image":
                to = f"image/{x}"
            elif x == "updater.pub":
                to = f"relay/{x}"
            else:
                if x == "signed.jsonl":
                    with open(f"{dep}/{step}/{x}", encoding="utf-8") as f:
                        lines += f.read().splitlines()
                continue
            if to in out:
                stop(f"{to} is made by two steps: {os.path.relpath(out[to], dep).split('/')[0]} and {step}")
            out[to] = f"{dep}/{step}/{x}"
    lacks = [x for x in ("release/SHA256SUMS", "relay/updater.pub", "image/image.tar") if x not in out]
    if lacks or not lines or not any(x.startswith("symbols/") for x in out):
        stop(f"the steps before left no {lacks[0] if lacks else 'signed.jsonl' if not lines else 'symbols/'}")
    return out, "".join(f"{x}\n" for x in lines)


def room(top, files):
    """Half a folder helps nobody, and a full disk stops everything else on this machine."""
    at = top
    while not os.path.isdir(at):
        at = os.path.dirname(at)
    v, need = os.statvfs(at), sum(os.path.getsize(x) for x in files.values()) + SPARE
    if v.f_bavail * v.f_frsize < need:
        raise PipeError(f"deliver: {top} has {v.f_bavail * v.f_frsize / 1e9:.1f} GB free, and this release needs {need / 1e9:.1f}: make room there (folders called "
                        "VERSION.before are builds that were replaced). Nothing was written", "INFRA")


def differs(at, files, lines):
    """What is not as it must be in the folder at, or "" """
    for x in sorted({*walk(at), "relay/signed.jsonl"} ^ {*files, "relay/signed.jsonl"}):
        return f"{x} is {'missing' if x in files else 'not of this build'}"
    for x, here in files.items():
        if os.path.islink(f"{at}/{x}") or not filecmp.cmp(here, f"{at}/{x}", shallow=False) or os.access(here, os.X_OK) != os.access(f"{at}/{x}", os.X_OK):
            return f"{x} is another file than the one that was built"
    if not os.path.isfile(f"{at}/relay/signed.jsonl"):
        return "relay/signed.jsonl is missing"
    with open(f"{at}/relay/signed.jsonl", encoding="utf-8") as f:   # the time in it is that of the signature: a repeated step signs again
        if [{**json.loads(x), "t": 0} for x in f] != [{**json.loads(x), "t": 0} for x in lines.splitlines()]:
            return "relay/signed.jsonl names other signatures"
    return ""


def against_the_last(top, version, files):
    """For a person: which files came and went since the release that was delivered before. Neither is a fault by itself."""
    others = [x for x in os.listdir(top) if x != version and os.path.isdir(f"{top}/{x}/release") and release.is_version(x)]
    if not others:
        return print(f"no other release lies in {top}: nothing says which files came and went")
    last = max(others, key=lambda x: os.stat(f"{top}/{x}").st_mtime)
    names = lambda paths, v: {x.replace(v, "VERSION") for x in paths}  # noqa: E731
    old, new = names(walk(f"{top}/{last}/release"), last), names([x.removeprefix("release/") for x in files if x.startswith("release/")], version)
    for what, some in (("gone", sorted(old - new)), ("new", sorted(new - old))):
        print(f"against {last}: {len(some)} files {what}" + "".join(f"\n  {x}" for x in some[:40]) + (f"\n  and {len(some) - 40} more" if len(some) > 40 else ""))


def main(args):
    if args not in ([], ["--verify"]):
        sys.exit(__doc__)
    version, p = os.environ.get("KILN_RELEASE_NAME") or stop("KILN_RELEASE_NAME is not set"), release.private()
    top = os.path.abspath(os.path.expanduser(p["build.to"]))
    at = f"{top}/{version}"
    files, lines = wanted()
    if args:
        why = differs(at, files, lines) if os.path.isdir(at) else "it is not there"
        if why:
            stop(f"{at}: {why}")
        if subprocess.run([sys.executable, "-I", "tools/release/lib/release.py", "sums", "--check", f"{at}/release"]).returncode:
            stop(f"{at}/release: SHA256SUMS does not name what is there")
        return print(f"{at}: {len(files) + 1} files")
    state = release.State(p["state"], version)
    with release.working(state, "the end of a build", wait=WAIT_S) as alone:
        if not alone:
            raise PipeError(f"deliver: another command works on {version} here right now, and may read the folder that this would replace: pipe status {version} "
                            "shows how far it is. Start the run again when it is done", "INFRA")
        bring(state, top, version, files, lines)


def bring(state, top, version, files, lines):
    at, new, before = f"{top}/{version}", f"{top}/.{version}.new", f"{top}/{version}.before"
    if os.path.isdir(at) and not differs(at, files, lines):
        return print(f"{at} has this build already")
    if os.path.isdir(at) and state.now()["ever_public"]:
        stop(f"{version} has been public, and this is another build of it: what is built anew gets a new number. {at} stays as it is")
    if os.path.lexists(new):   # of a try that was ended in the middle
        shutil.rmtree(new)
    room(top, files)
    try:
        for x, here in files.items():
            os.makedirs(os.path.dirname(f"{new}/{x}"), exist_ok=True)
            shutil.copyfile(here, f"{new}/{x}")   # never a link: the store's files are for reading only
            os.chmod(f"{new}/{x}", 0o755 if os.access(here, os.X_OK) else 0o644)
        with open(f"{new}/relay/signed.jsonl", "w", encoding="utf-8") as f:
            f.write(lines)
    except OSError as e:
        shutil.rmtree(new, ignore_errors=True)
        raise PipeError(f"deliver: it could not be written to {top}: {e.strerror}. Nothing of it is left there", "INFRA") from None
    if os.path.isdir(at):
        if os.path.isdir(before):
            shutil.rmtree(before)
        os.rename(at, before)
        print(f"another build of {version} lay there: it is {before} now")
    os.rename(new, at)
    print(f"{at}: {len(files) + 1} files")
    against_the_last(top, version, files)


if __name__ == "__main__":
    try:
        main(sys.argv[1:])
    except PipeError as e:
        release.report(e.verdict, str(e))
        sys.exit(str(e))
