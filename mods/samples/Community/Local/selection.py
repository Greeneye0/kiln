#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Describe a group of freshly built sample archives for offline review."""
import hashlib
import json
from pathlib import Path
import sys
import zipfile


def selection(file, mode, projects):
    rows = []
    for project in projects:
        manifest = json.loads((Path(__file__).parent / project / "kiln.mod.json").read_bytes())
        owner, version = manifest["id"], manifest["version"]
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


if __name__ == "__main__":
    selection(Path(sys.argv[1]), sys.argv[2], sys.argv[3:])
