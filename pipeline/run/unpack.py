#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Lays out what fetch.py brought, so that the tools of a build find it without the network.

    unpack.py crates DIR TAR…     the crates of crates.tar as folders below DIR, and a $HOME/.cargo/config.toml that takes them from there
    unpack.py npm TAR             the packages of npm.tar in npm's cache ($HOME/.npm): `npm ci --offline` finds them by their checksum
    unpack.py nuget DIR TAR       the packages of nuget.tar in DIR, and a $HOME/.nuget/NuGet/NuGet.Config that knows no other place
    unpack.py source DIR TAR      the files of source.tar below DIR"""
import concurrent.futures
import hashlib
import io
import json
import os
import subprocess
import sys
import tarfile
import tempfile


def members(tar):
    with tarfile.open(tar) as t:
        for m in t:
            yield m.name, t.extractfile(m).read()


def crate(to, name, data):
    with tarfile.open(fileobj=io.BytesIO(data), mode="r:gz") as t:
        t.extractall(to, filter="data")
    # cargo compares "package" with the lock file, and "files" only for the files it names
    with open(f"{to}/{name.removesuffix('.crate')}/.cargo-checksum.json", "w", encoding="ascii") as f:
        json.dump({"files": {}, "package": hashlib.sha256(data).hexdigest()}, f)


def crates(to, *tars):
    os.makedirs(to, exist_ok=True)
    with concurrent.futures.ProcessPoolExecutor(int(os.environ.get("PIPE_CORES", "4"))) as pool:
        for x in [pool.submit(crate, to, name, data) for tar in tars for name, data in members(tar)]:
            x.result()
    home = f"{os.environ['HOME']}/.cargo"
    os.makedirs(home, exist_ok=True)
    with open(f"{home}/config.toml", "w", encoding="utf-8") as f:
        f.write(f'[source.crates-io]\nreplace-with = "fetched"\n[source.fetched]\ndirectory = "{to}"\n[net]\noffline = true\n')


def npm(tar):
    with tempfile.TemporaryDirectory() as tmp:
        files = []
        for name, data in members(tar):
            files.append(f"{tmp}/{name}")
            with open(files[-1], "wb") as f:
                f.write(data)
        subprocess.run(["npm", "cache", "add", "--offline", *files], check=True, stdout=subprocess.DEVNULL)


def nuget(to, tar):
    os.makedirs(to, exist_ok=True)
    for name, data in members(tar):
        with open(f"{to}/{name}", "wb") as f:
            f.write(data)
    home = f"{os.environ['HOME']}/.nuget/NuGet"
    os.makedirs(home, exist_ok=True)
    with open(f"{home}/NuGet.Config", "w", encoding="utf-8") as f:
        f.write(f'<configuration><packageSources><clear /><add key="fetched" value="{to}" /></packageSources></configuration>\n')


def source(to, tar):
    os.makedirs(to, exist_ok=True)
    with tarfile.open(tar) as t:
        t.extractall(to, filter="data")


if __name__ == "__main__":
    what = {"crates": crates, "npm": npm, "nuget": nuget, "source": source}
    if len(sys.argv) < 3 or sys.argv[1] not in what:
        sys.exit(__doc__)
    what[sys.argv[1]](*sys.argv[2:])
