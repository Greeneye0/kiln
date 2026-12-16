#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Build a named example or describe a set of freshly built archives for offline review."""
import argparse
import hashlib
import json
from pathlib import Path
import subprocess
import sys
import zipfile

HERE = Path(__file__).resolve().parent
GROUPS = {
    # Build a consumer before its provider. All references are JSON pins.
    "quotes": ("server", ["Shop", "Market", "Guild", "Loyalty", "Ledger"]),
    "travel": ("server", ["Dungeon", "Timetable", "Travel"]),
    "clock": ("client", ["Chime", "Clockbook"]),
    "listeners": ("hosted", ["FirstQuote", "QuoteReminder", "Shop", "Market"]),
    "prices": ("server", ["Guild", "Rates", "MarketPrices", "Shop"]),
    "mint": ("server", ["Amber", "Market", "Shop", "Loyalty", "Guild", "Mint", "MintShop"]),
    "weather": ("server", ["Almanac", "Cloudwatch", "Weatherlog", "Barometer", "Skytime"]),
    "blocks": ("server", ["Wick", "CampLights"]),
    "orchard": ("server", ["Harvester", "Fertilizer", "FrostGuard", "CiderPress", "Tally", "Orchard"]),
}


def package_identity(project):
    manifest = json.loads((HERE / project / "kiln.mod.json").read_bytes())
    return manifest["id"], manifest["version"]


def selection(file, mode, projects):
    rows = []
    for project in projects:
        owner, version = package_identity(project)
        archive = file.parent / f"{owner}-{version}.kiln"
        with archive.open("rb") as stream:
            with zipfile.ZipFile(stream) as package:
                packed = json.loads(package.read("kiln.mod.json"))
                if (packed["id"], packed["version"]) != (owner, version):
                    raise ValueError(f"Unexpected package for {project}")
            stream.seek(0)
            digest = hashlib.sha256(stream.read()).hexdigest()
        row = dict(label=owner, origin="file", id=owner, version=version, path=archive.name, sha256=digest)
        if project == "Amber":
            row["registryInput"] = dict(kind="declaration", provider="mint")
        elif project == "Rates":
            row["registryInput"] = dict(kind="contributor", provider="market")
        rows.append(row)
    if not rows or len(set(row["id"] for row in rows)) != len(rows):
        raise ValueError("Choose one archive per owner")
    with file.open("x", encoding="utf8") as output:
        json.dump(dict(format=1, mode=mode, sources=rows), output, indent=2)
        output.write("\n")
    print(f"Review {file} ({mode})", " ".join("--source " + row["label"] for row in rows))


def build(group, output):
    """Build into a new directory only. Never write to a profile or start the game."""
    mode, projects = GROUPS[group]
    output.mkdir(parents=True)
    for project in projects:
        root = HERE / project
        if project == "Amber":
            owner, version = package_identity(project)
            with zipfile.ZipFile(output / f"{owner}-{version}.kiln", "x", zipfile.ZIP_DEFLATED) as archive:
                for name in ("kiln.mod.json", "registries/currencies.json"):
                    archive.write(root / name, name)
        else:
            print(f"Pack {project}", flush=True)
            subprocess.run(["dotnet", "build", f"{project}.csproj", "-c", "Release", "-t:KilnPack",
                            "-m:2", "-nologo", "-v", "quiet", f"-p:KilnPackageOutputPath={output}"],
                           check=True, cwd=root)
    selection(output / "libraries.lock.json", mode, projects)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    if sys.argv[1:2] == ["build"]:
        parser.add_argument("group", choices=[*GROUPS, "all"])
        parser.add_argument("output", type=Path)
        args = parser.parse_args(sys.argv[2:])
        target = args.output.resolve()
        if target.exists():
            parser.error("Choose a new output directory")
        if args.group == "all":
            target.mkdir(parents=True)
            for group in GROUPS:
                build(group, target / group)
        else:
            build(args.group, target)
    else:
        parser.add_argument("file", type=Path)
        parser.add_argument("mode", choices=["server", "hosted", "client"])
        parser.add_argument("projects", nargs="+")
        args = parser.parse_args()
        selection(args.file, args.mode, args.projects)
