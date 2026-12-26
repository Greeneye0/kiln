#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The game's data as the compiler of the sample mods reads it (Kiln.GameIds, docs/kiln/modding/catalogs.md): client.json and server.json of the
folder that the private file names (build.catalog). `kiln catalog build` writes them from an installed game, so a machine that only builds has
none, and a sample that uses the game's ids does not compile there.

    game-catalog.py             brings them: catalog/client.json, catalog/server.json
    game-catalog.py --verify    they are that folder's files"""
import filecmp
import json
import os
import shutil
import sys

sys.path.insert(0, "tools/pipe")
import release  # noqa: E402
from formats import PipeError  # noqa: E402


def main(args):
    if args not in ([], ["--verify"]):
        sys.exit(__doc__)
    at, out = release.private()["build.catalog"], f"{os.environ['PIPE_OUT']}/catalog"
    for name in ("client.json", "server.json"):
        if not os.path.isfile(f"{at}/{name}"):
            raise PipeError(f"game-catalog: build.catalog has no {name}: `kiln catalog build` writes it, on a machine with the game", "INFRA")
        if not args:
            os.makedirs(out, exist_ok=True)
            shutil.copyfile(f"{at}/{name}", f"{out}/{name}")
        elif not os.path.isfile(f"{out}/{name}") or not filecmp.cmp(f"{at}/{name}", f"{out}/{name}", shallow=False):
            sys.exit(f"game-catalog: {name} is not the one in build.catalog")
        try:
            with open(f"{out}/{name}", encoding="utf-8") as f:
                doc = json.load(f)
            kind, items = doc["kind"], doc["counts"]["items"]
        except (ValueError, KeyError, TypeError):
            kind = items = None
        if kind != "kiln.catalog" or not items:
            sys.exit(f"game-catalog: {name} in build.catalog is no catalog of the game: write it anew with `kiln catalog build --force`")
        print(f"{name}: {items} items, written by {doc.get('generator')} at {doc.get('generated')}")


if __name__ == "__main__":
    try:
        main(sys.argv[1:])
    except PipeError as e:
        release.report(e.verdict, str(e))
        sys.exit(str(e))
