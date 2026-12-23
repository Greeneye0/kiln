#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Writes the numbered test mod for the larger VFX table (README.md) into a new directory outside the worktree.
Source only: it builds, installs, starts and overwrites nothing."""
from __future__ import annotations

import argparse
import json
from pathlib import Path
import xml.etree.ElementTree as ET

MOD = "vfx-cap-test"
GAME_VFX = 1611                  # the game's own effects, client 27410447
ROOM = 4096 - GAME_VFX           # mod effects that fit Kiln's table of 4,096
CASES = (437, 438, 2485, 2486)   # fills the game's own table; one past it; fills Kiln's; one past that
MARKED = {437: "#ff3030", 438: "#30ff50"}  # red, green
LAST = "#4070ff"                 # blue: the last effect, when it is neither of the two
OTHER = "#808080"


def name_of(number: int) -> str:
    return f"cap_{number:04d}"


def colour_of(number: int, count: int) -> str:
    return MARKED.get(number) or (LAST if number == count else OTHER)


def blocks(count: int) -> dict:
    # Kiln lists a mod's effects to the game in the file's order, so effect N is the Nth block.
    return {"format": 1, "vfx": {name_of(n): {"particles": [{
        "burst": 8, "lifetime": [1.0, 1.4], "speed": [1.5, 3.0], "gravity": 0, "size": 0.25,
        "color": colour_of(n, count), "alpha": {"linear": [1, 0]}, "blend": "additive",
    }]} for n in range(1, count + 1)}}


def encoded(value: dict) -> bytes:
    return (json.dumps(value, indent=1) + "\n").encode("utf-8")


def generate(count: int, output: Path) -> dict:
    source = Path(__file__).resolve().parent
    repo = source.parents[2]
    output = output.expanduser().resolve()
    if output == repo or repo in output.parents:
        raise ValueError("write the mod outside the worktree")
    if count not in CASES:
        raise ValueError(f"the cases are {', '.join(map(str, CASES))}")
    # No --force: a typo must not replace another mod, a save or a log.
    output.mkdir(parents=True, exist_ok=False)
    (output / "blocks").mkdir()
    (output / "blocks/vfx.json").write_bytes(encoded(blocks(count)))
    for name in ("README.md", "VfxCapacityFixture.cs"):
        (output / name).write_bytes((source / name).read_bytes())
    project = ET.parse(source / "VfxCapTest.csproj")
    for reference in project.findall(".//ProjectReference"):
        reference.set("Include", str((source / reference.attrib["Include"]).resolve()))
    project.write(output / "VfxCapTest.csproj", encoding="utf-8")
    # No "kiln" dependency: a build of Kiln from before the version was raised must still load it.
    (output / "kiln.mod.json").write_bytes(encoded({
        "id": MOD, "name": f"VFX room test ({count} effects)", "version": f"0.1.{count}", "apiVersion": "0.2",
        "entryAssembly": "VfxCapTest.dll", "side": "both", "clients": "mod",
        "description": "Numbered effects for Kiln's larger VFX table. Nothing plays by itself.",
    }))
    return {"count": count, "fits": count <= ROOM, "output": str(output)}


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--case", type=int, choices=CASES, required=True, help="how many effects the mod has")
    parser.add_argument("--output", type=Path, required=True, help="a new directory outside the worktree")
    args = parser.parse_args()
    try:
        result = generate(args.case, args.output)
    except (OSError, ValueError) as error:
        parser.error(str(error))
    print(json.dumps(result, indent=2))


if __name__ == "__main__":
    main()
