#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Kiln as its server pack leaves it in a server's folder, for the labs of the release gate: $PIPE_OUT/server.

    gate-kiln.py this    the pack that tools/release/lib/serverpack.py makes of the release's runtime zip. The zip is there long before the
                         release's own pack, and check-server-pack holds that one to the same bytes
    gate-kiln.py last    the last release's pack, as it was downloaded"""
import datetime
import glob
import json
import os
import sys
import zipfile

sys.path.insert(0, "tools/release/lib")


def one(pattern):
    found = glob.glob(pattern)
    if len(found) != 1:
        sys.exit(f"gate-kiln: {len(found)} files {os.path.basename(pattern)}, not one")
    return found[0]


def main(which):
    if which == "this":
        import serverpack
        runtime = one(f"{os.environ['PIPE_IN']}/release/runtime/kiln-runtime-*.zip")
        with zipfile.ZipFile(runtime) as z:
            about = json.loads(z.read("kiln-runtime.json"))
        pack = f"{os.environ['TMPDIR']}/kiln-server.zip"
        with open("tools/release/templates/KILN-SERVER-README.txt", encoding="utf-8") as f:
            serverpack.build(runtime, pack, f.read(), about["kiln"], int(datetime.datetime.fromisoformat(about["created"]).timestamp()))
        print(f"Kiln {about['version']}, from {os.path.basename(runtime)}")
    elif which == "last":
        pack = one(f"{os.environ['PIPE_DEP']}/fetch-last-server/kiln-server-*.zip")
        print(f"the last release, from {os.path.basename(pack)}")
    else:
        sys.exit(__doc__)
    to = f"{os.environ['PIPE_OUT']}/server"
    with zipfile.ZipFile(pack) as z:
        z.extractall(to)
    if not os.path.isfile(f"{to}/dinput8.dll") or not os.path.isdir(f"{to}/kiln"):
        sys.exit("gate-kiln: the pack has no dinput8.dll or no kiln/")


if __name__ == "__main__":
    main(*sys.argv[1:2] or [""])
