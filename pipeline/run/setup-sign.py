#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The sign command that Tauri gets for a setup (setup.sh). It has no key: it puts a file that the release's signing steps have signed in the
place of the same file without a signature.

    setup-sign.py mark PROGRAM OUT     the launcher as a setup holds it: Tauri writes the kind of package over a free mark, before it signs
    setup-sign.py uninstaller FILE     for the setup that is made only for its uninstaller: plugins and Python get their signature, the
                                       uninstaller is kept ($KILN_SETUP_UNINSTALLER), an empty file stays as it is
    setup-sign.py setup FILE           for the real setup: every file has its signed one, but the setup itself, which is signed later
    setup-sign.py all direct|nexus     after it: every signed file for this setup is in it
    setup-sign.py makensis REAL ARG... stands before NSIS's makensis: Tauri writes the lines that make the folders in another order every time

A file is known by its bytes: it is the same program as one that the steps sign-setup-* (sign.py) have signed, but for the signature. (Their
signed.jsonl says so too, but it holds the time, and a setup's step would never be the same again.) Whatever has no signed one ends the build: an
unsigned program in a signed setup is what Windows warns about, and nobody would hear of it before.
Two files with the same bytes are signed one by one, and a real signature holds the time: what both setups have comes back as two files, and
$KILN_SETUP_KIND (direct|nexus) says whose one a setup takes."""
import glob
import hashlib
import os
import re
import sys

FREE, SETUP = b"__TAURI_BUNDLE_TYPE_VAR_UNK", b"__TAURI_BUNDLE_TYPE_VAR_NSS"


def stop(text):
    sys.exit(f"setup-sign: {text}")


def read(path):
    with open(path, "rb") as f:
        return f.read()


def sha(data):
    return hashlib.sha256(data).hexdigest()


def write(path, data):
    os.makedirs(os.path.dirname(path) or ".", exist_ok=True)
    with open(path, "wb") as f:
        f.write(data)


def bare(data):
    """The SHA-256 of a program without its signature; "" for what is no program."""
    sys.path.insert(0, os.path.join(os.path.dirname(os.path.realpath(__file__)), "../../tools/release/lib"))
    import sign_relay   # here: `mark` does without it
    return sha(sign_relay.content(data)) if sign_relay.is_pe(data) else ""


OTHER = {"direct": "nexus", "nexus": "direct"}


def signed(kind=""):
    """[(SHA-256 without signature, the signed file, its SHA-256)] of all signing steps before this one, without the files of the other setup"""
    out, dep = [], os.environ["KILN_SETUP_SIGNED"]
    for step in glob.glob(f"{glob.escape(dep)}/sign-setup-*"):
        for path in sorted(f"{d}/{n}" for d, _, names in os.walk(f"{step}/signed") for n in names):
            data = read(path)
            out.append((bare(data) or stop(f"{path} is not a program"), path, sha(data)))
    return [x for x in out if not kind or f"/signed/{OTHER[kind]}/" not in x[1]] or stop(f"no signing step before this one: there is no sign-setup-*/signed in {dep}")


def mark(program, to):
    data = read(program)
    if data.count(FREE) != 1:
        stop(f"{program} has the free mark for the kind of package {data.count(FREE)} times, not once: it is not a launcher as it was compiled")
    write(to, data.replace(FREE, SETUP))


def sign(word, path):
    data, known = read(path), {b: (p, out) for b, p, out in signed(os.environ.get("KILN_SETUP_KIND", ""))}
    name = os.path.basename(path)
    if sha(data) in {out for _, out in known.values()}:   # a file of Python, when setup.sh packs a second time
        said = sha(data)
    elif bare(data) in known:
        source, said = known[bare(data)]
        write(path, read(source))
        os.utime(path, (int(os.environ["SOURCE_DATE_EPOCH"]),) * 2)   # NSIS keeps the times of files
    elif name.endswith("-setup.exe"):
        said = "the setup, signed later"
    elif word == "uninstaller" and re.fullmatch(r"makensis\w{6}", name):   # NSIS's own name for it
        write(os.environ["KILN_SETUP_UNINSTALLER"], data)
        said = "the uninstaller, kept"
    elif word == "uninstaller" and name == "kiln-launcher.exe":
        said = "stands for the launcher"
    else:
        stop(f"REFUSED: Tauri wants a signature for {path} (SHA-256 {sha(data)}), and no signing step has signed these bytes.\n"
             "  A plugin or a file of Python: setup.sh parts does not know it yet. The uninstaller (makensis……): it depends on something that differs\n"
             "  between setup.sh uninstallers and this setup. The launcher: Tauri marks it in another way than setup-sign.py mark.")
    with open(os.environ["KILN_SETUP_LOG"], "a", encoding="utf-8") as f:
        f.write(f"{said} {path}\n")


def all_of(kind):
    """Nothing that was signed for this setup is missing in it."""
    done = set(re.findall(r"(?m)^[0-9a-f]{64}(?= )", read(os.environ["KILN_SETUP_LOG"]).decode()))
    # every file by its name: the two setups may have an uninstaller in common, and then the other setup's must not stand for this one's
    missing = sorted(path for _, path, out in signed(kind) if out not in done)
    if missing:
        stop("Tauri did not ask for these signed files, so they are in the setup without a signature or not at all: " + ", ".join(missing))
    print(f"{len(done)} signed files are in the {kind} setup")


def in_order(script):
    return re.sub(r"(?m)(?:^[ \t]*CreateDirectory [^\n]*\n){2,}", lambda m: "".join(sorted(m[0].splitlines(True))), script)


def makensis(real, *args):
    for path in [a for a in args if a.endswith(".nsi")]:
        write(path, in_order(read(path).decode()).encode())
    os.execv(real, [real, *args])


if __name__ == "__main__":
    a = sys.argv[1:]
    if len(a) == 3 and a[0] == "mark":
        mark(*a[1:])
    elif len(a) == 2 and a[0] in ("uninstaller", "setup"):
        sign(*a)
    elif len(a) == 2 and a[0] == "all":
        all_of(a[1])
    elif len(a) > 2 and a[0] == "makensis":
        makensis(*a[1:])
    else:
        sys.exit(__doc__)
