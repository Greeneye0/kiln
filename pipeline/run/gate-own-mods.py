#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Our published mods as an owner puts them into a server's folder: $PIPE_OUT/own-mods/kiln/mods/. From the zips of the fetch-mod-* steps: each
holds one .kiln package, or the mod's folder."""
import glob
import json
import os
import sys
import zipfile


def lay(path, to):
    """Puts the mod of one zip into the folder. Returns its id."""
    with zipfile.ZipFile(path) as z:
        files = [n for n in z.namelist() if not n.endswith("/")]
        packages = [n for n in files if n.endswith(".kiln")]
        folders = {n.rpartition("/")[0] for n in files if n.rpartition("/")[2] == "kiln.mod.json"}
        if len(packages) == 1:
            name = os.path.basename(packages[0])
            with open(f"{to}/{name}", "xb") as f:
                f.write(z.read(packages[0]))
            with zipfile.ZipFile(f"{to}/{name}") as inner:
                return json.loads(inner.read("kiln.mod.json").decode("utf-8-sig"))["id"]
        if not packages and len(folders) == 1 and (folder := folders.pop()) and "/" not in folder:
            z.extractall(to, [n for n in files if n.startswith(folder + "/")])
            return json.loads(z.read(f"{folder}/kiln.mod.json").decode("utf-8-sig"))["id"]
    sys.exit(f"gate-own-mods: {os.path.basename(path)} holds neither one .kiln package nor one mod's folder")


def main():
    to = f"{os.environ['PIPE_OUT']}/own-mods/kiln/mods"
    os.makedirs(to)
    zips = sorted(glob.glob(f"{os.environ['PIPE_DEP']}/fetch-mod-*/*.zip"))
    ids = [lay(z, to) for z in zips]
    if not ids or len(set(ids)) != len(ids):
        sys.exit(f"gate-own-mods: {len(zips)} zips with the mods {', '.join(ids) or 'none'}")
    print(f"{len(ids)} mods: " + ", ".join(f"{i} ({os.path.basename(z)})" for i, z in zip(ids, zips)))


if __name__ == "__main__":
    main()
