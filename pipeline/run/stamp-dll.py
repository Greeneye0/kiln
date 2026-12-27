#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Writes a text into a finished DLL, in the place of one that was compiled in for it.

    stamp-dll.py IN OUT PLACE TEXT

PLACE stands in the DLL exactly once, with a zero byte behind it, and TEXT is not longer. What is left of the place becomes zeros."""
import os
import sys


def main(given, made, place, text):
    with open(given, "rb") as f:
        data = f.read()
    old, new = place.encode("ascii") + b"\0", text.encode("ascii")
    if data.count(old[:-1]) != 1 or data.count(old) != 1:
        sys.exit(f"stamp-dll: {given} has {data.count(old)} places for a stamp ({place[:40]}…), not one")
    if not new or b"\0" in new or len(new) >= len(old):
        sys.exit(f"stamp-dll: a stamp has 1 to {len(old) - 1} characters, this one has {len(new)}: {text!r}")
    with open(made, "wb") as f:
        f.write(data.replace(old, new.ljust(len(old), b"\0")))
    os.chmod(made, os.stat(given).st_mode & 0o777 | 0o200)
    print(f"stamp-dll: {made}: {text}")


if __name__ == "__main__":
    if len(sys.argv) != 5:
        sys.exit(__doc__)
    main(*sys.argv[1:])
