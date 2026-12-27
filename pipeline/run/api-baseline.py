#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The package that the API is compared with is the one of the last release.

api-baseline.py                          exit 1 unless the step api-baseline (pipeline/checks/api.toml) brings Kiln.Api of the newest
                                         release in tools/release/roadmap/roadmap.json
api-baseline.py --set PACKAGE.nupkg      writes the package's version and SHA-256 into the step
api-baseline.py --set VERSION            the same, with the package from the release's page
"""
import hashlib
import json
import os
import re
import sys
import tempfile
import urllib.request
import zipfile

CHECKS, ROADMAP = "pipeline/checks/api.toml", "tools/release/roadmap/roadmap.json"
URL = "https://github.com/frostdev-ops/kiln/releases/download/v{0}/Kiln.Api.{0}.nupkg"
STEP = re.compile(r'(?m)(?P<head>^\[step\.api-baseline\]\n(?:.*\n)*?run += "pipeline/run/fetch\.py file )(?P<url>\S+?)(?P<mid>"\n(?:.*\n)*?sha256 += ")(?P<sha>[0-9a-f]{64})')


def url_of(version):
    return URL.format(version)


def step(text):
    m = STEP.search(text)
    if not m:
        raise SystemExit(f"api-baseline: {CHECKS} has no [step.api-baseline] with run = \"pipeline/run/fetch.py file URL\" and sha256")
    return m


def pinned(text):
    """The version the step brings, or None when its address is none of a release."""
    m = step(text)
    version = re.search(r"/v([^/]+)/", m["url"])
    return version[1] if version and m["url"] == url_of(version[1]) else None


def pin(text, version, sha):
    return STEP.sub(lambda m: f"{m['head']}{url_of(version)}{m['mid']}{sha}", text, count=1)


def package(path):
    """(version, SHA-256) of a Kiln.Api package."""
    with zipfile.ZipFile(path) as z:
        spec = z.read(next(n for n in z.namelist() if n.endswith(".nuspec") and "/" not in n)).decode("utf-8-sig")
    name, version = (re.search(f"<{k}>([^<]+)</{k}>", spec)[1] for k in ("id", "version"))
    if name != "Kiln.Api":
        raise SystemExit(f"api-baseline: {path} is the package {name}, not Kiln.Api")
    with open(path, "rb") as f:
        return version, hashlib.file_digest(f, "sha256").hexdigest()


def main(argv):
    with open(CHECKS, encoding="utf-8") as f:
        text = f.read()
    if argv[:1] == ["--set"] and len(argv) == 2:
        with tempfile.TemporaryDirectory() as folder:
            path = argv[1]
            if not os.path.isfile(path):
                path = f"{folder}/Kiln.Api.nupkg"
                urllib.request.urlretrieve(url_of(argv[1]), path)
            version, sha = package(path)
        with open(CHECKS, "w", encoding="utf-8") as f:
            f.write(pin(text, version, sha))
        print(f"api-baseline: {version}, SHA-256 {sha}: commit {CHECKS}")
        return 0
    if argv:
        print(__doc__, file=sys.stderr)
        return 2
    with open(ROADMAP, encoding="utf-8") as f:
        last = json.load(f)["released"][0]["version"]
    if pinned(text) != last:
        print(f"{CHECKS}: the API is compared with Kiln.Api {pinned(text)}, but the last release is {last} ({ROADMAP})")
        print(f"run pipeline/run/api-baseline.py --set {last}, then commit {CHECKS}")
        return 1
    print(f"the API is compared with Kiln.Api {last}, the last release")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
