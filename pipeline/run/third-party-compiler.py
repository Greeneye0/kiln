#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Was each Rust file built with the Rust of its own part?

    third-party-compiler.py PART=PATH [PART=PATH...]      PATH: a file or a folder, below $PIPE_DEP if that is set

rustc leaves its commit in every program ("/rustc/<commit>" in the texts of a panic). The one in a file must be the commit that
pipeline/image/lock.toml names for the part ([[rust.part]]), and no other may be in it. One Rust for everything is not an answer: Enshwick
wants another one than the rest, and a release once shipped it from the wrong one. A named file without a commit is red, and so
is a folder in which no file has one: a check that found nothing to look at has not passed."""
import json
import os
import pathlib
import re
import sys
import tomllib

LOCK = pathlib.Path(__file__).resolve().parents[1] / "image" / "lock.toml"
COMMIT = re.compile(rb"rustc[/\\]([0-9a-f]{40})")


def look(parts, args, base):
    """(lines for people, findings) for the PART=PATH words."""
    lines, bad = [], []
    names = {p["commit"]: f"Rust {p['version']}" for p in parts.values()}
    for arg in args:
        part, _, path = arg.partition("=")
        if part not in parts or not path:
            raise SystemExit(f"third-party-compiler: {arg!r}: must be PART=PATH, parts: {', '.join(parts)}")
        want, top = parts[part], base / path
        if not top.exists():
            bad.append({"file": path, "message": f"{path} is not there"})
            continue
        found = 0
        for f in [top] if top.is_file() else sorted(p for p in top.rglob("*") if p.is_file()):
            have = {x.decode() for x in COMMIT.findall(f.read_bytes())}
            if not have and f != top:
                continue
            found += 1
            name = f.relative_to(base).as_posix()
            what = " and ".join(sorted(names.get(x, f"an unknown Rust ({x[:9]})") for x in have)) or "no Rust at all"
            lines.append(f"{'ok ' if have == {want['commit']} else 'BAD'}  {name}: {what}")
            if have != {want["commit"]}:
                bad.append({"file": name, "message": f"{name} was built with {what}; the part {part} wants Rust {want['version']} ({want['pinned_in']})"})
        if not found:
            bad.append({"file": path, "message": f"{path}: no file in it was built with Rust, so nothing was checked"})
    return lines, bad


def main(args):
    with open(LOCK, "rb") as f:
        parts = {p["name"]: p for p in tomllib.load(f)["rust"]["part"]}
    if not args:
        raise SystemExit(__doc__)
    lines, bad = look(parts, args, pathlib.Path(os.environ.get("PIPE_DEP") or "."))
    print(*lines, *(f"FAIL  {b['message']}" for b in bad), sep="\n")
    if os.environ.get("PIPE_REPORT"):
        with open(os.environ["PIPE_REPORT"], "w", encoding="utf-8") as f:
            json.dump({"verdict": "FAIL" if bad else "PASS", "message": bad[0]["message"] if bad else f"{len(lines)} files, each from its part's Rust",
                       "tests": {"run": len(lines), "skipped": 0}, "findings": bad}, f)
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
