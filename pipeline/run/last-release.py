#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The last released Kiln, which a new one is held against (pipeline/checks/gate.toml): its files as fetch steps.

last-release.py                 exit 1 unless pipeline/checks/last-release.toml brings the files of the newest release in
                                tools/release/roadmap/roadmap.json, as this script writes them
last-release.py --set FOLDER    writes that file anew from the SHA256SUMS of a finished release folder
last-release.py --set VERSION   the same, with the SHA256SUMS from the release's downloads
"""
import json
import os
import re
import sys
import urllib.request

STEPS, ROADMAP = "pipeline/checks/last-release.toml", "tools/release/roadmap/roadmap.json"
URL = "https://frostdev.io/kiln/downloads/{0}/{1}"
FILES = {   # step: (its path in a release folder, what it is)
    "server": ("runtime/kiln-server-{0}.zip", "the server pack"),
    "runtime": ("runtime/kiln-runtime-{0}.zip", "the runtime"),
    "source": ("source/kiln-{0}-src.tar.gz", "the sources"),
    "kilnctl": ("runtime/kilnctl", "kilnctl for Linux"),
    "kilnctl-exe": ("runtime/kilnctl.exe", "kilnctl for Windows"),
    "appimage": ("linux/kiln-launcher_{0}_amd64.AppImage", "the launcher for Linux"),
    "setup": ("windows/kiln-launcher_{0}_x64-setup.exe", "the setup of the launcher for Windows"),
}
HEAD = """\
# The files of the last released Kiln. Written by pipeline/run/last-release.py, not by hand; after a release:
#   pipeline/run/last-release.py --set FOLDER
schema = 1
"""
STEP = """
[step.fetch-last-{step}]
kind   = "fetch"
run    = "pipeline/run/fetch.py file {url}"
net    = true
sha256 = "{sha}"
out    = ["*"]
ram_gb = 1
est_s  = 10
why    = "{what} of the last release"
"""
VERSION = re.compile(r"\d+\.\d+\.\d+(-dev(\.\d+)+)?")


def sums(text):
    """{path: SHA-256} of a release's SHA256SUMS."""
    return {path: sha for sha, path in re.findall(r"(?m)^([0-9a-f]{64}) [ *](.+)$", text)}


def version_of(have):
    found = [m[1] for p in have if (m := re.fullmatch(r"runtime/kiln-runtime-(.+)\.zip", p))]
    if len(found) != 1 or not VERSION.fullmatch(found[0]):
        raise SystemExit(f"last-release: the SHA256SUMS name {len(found)} files runtime/kiln-runtime-VERSION.zip of a release, not one")
    return found[0]


def text_of(version, shas):
    """The whole file. shas: {step: SHA-256}"""
    return HEAD + "".join(STEP.format(step=s, url=URL.format(version, path.format(version)), sha=shas[s], what=what) for s, (path, what) in FILES.items())


def made_from(listed):
    have = sums(listed)
    version = version_of(have)
    shas = {s: have.get(path.format(version)) for s, (path, _) in FILES.items()}
    if missing := [FILES[s][0].format(version) for s, sha in shas.items() if not sha]:
        raise SystemExit(f"last-release: the SHA256SUMS of {version} do not name {', '.join(missing)}")
    return version, text_of(version, shas)


def wrong_with(text, last):
    """Why the file is not the last release's, or ""."""
    found = {m[1]: (m[2], m[3]) for m in re.finditer(r'(?m)^\[step\.fetch-last-(\S+)\]\n(?:.+\n)*?run    = "pipeline/run/fetch\.py file (\S+)"\n(?:.+\n)*?sha256 = "([0-9a-f]{64})"$', text)}
    if set(found) != set(FILES) or text != text_of(last, {s: sha for s, (_, sha) in found.items()}):
        named = sorted({m[1] for m in re.finditer(r"/downloads/([^/]+)/", text)})
        return (f"{STEPS} brings {', '.join(named) or 'no release'}, but the last release is {last} ({ROADMAP})" if named != [last]
                else f"{STEPS} is not as last-release.py writes it")
    return ""


def main(argv):
    if argv[:1] == ["--set"] and len(argv) == 2:
        if os.path.isdir(argv[1]):
            with open(f"{argv[1]}/SHA256SUMS", encoding="utf-8") as f:
                listed = f.read()
        elif VERSION.fullmatch(argv[1]):
            with urllib.request.urlopen(urllib.request.Request(URL.format(argv[1], "SHA256SUMS"), headers={"User-Agent": "kiln-build"}), timeout=60) as r:
                listed = r.read().decode("utf-8")
        else:
            raise SystemExit(f"last-release: {argv[1]} is neither a release folder nor a version")
        version, text = made_from(listed)
        if VERSION.fullmatch(argv[1]) and version != argv[1]:
            raise SystemExit(f"last-release: the downloads of {argv[1]} are those of {version}")
        with open(STEPS, "w", encoding="utf-8") as f:
            f.write(text)
        print(f"last-release: {version}: commit {STEPS}")
        return 0
    if argv:
        print(__doc__, file=sys.stderr)
        return 2
    with open(ROADMAP, encoding="utf-8") as f:
        last = json.load(f)["released"][0]["version"]
    with open(STEPS, encoding="utf-8") as f:
        why = wrong_with(f.read(), last)
    if why:
        print(why)
        print(f"run pipeline/run/last-release.py --set {last}, then commit {STEPS}")
        return 1
    print(f"a new Kiln is held against {last}, the last release")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
