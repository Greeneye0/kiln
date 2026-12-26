#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""lld-link for Windows Rust programs that come out the same every time, PDB included. With the build image's cargo-xwin:

    RUSTFLAGS="-C link-arg=/Brepro -C linker=$PIPE_SRC/pipeline/run/rust-link.py" cargo xwin build …

rustc hands the linker files from a folder with a random name (…/rustcXXXXXX/), lld writes that name into the PDB, and the PDB's
hash goes into the DLL. Here the linker gets the same folder under a fixed name. /Brepro puts a hash where the time would be.
cargo links several programs at once, in one folder: they take turns, or one would get the other's files."""
import fcntl
import os
import re
import subprocess
import sys

RANDOM = re.compile(r"((?:/[^/\s\":]+)+)/rustc[A-Za-z0-9]{6}(?=/)")


def main(args):
    links = {}

    def fixed(text):
        for m in RANDOM.finditer(text):
            links[f"{m[1]}/rustc-link"] = os.path.basename(m[0])
        return RANDOM.sub(r"\1/rustc-link", text)

    out = []
    for a in args:
        if a.startswith("@"):  # a long command line comes in a file, in UTF-16 for Microsoft's linker
            with open(a[1:], "rb") as f:
                data = f.read()
            code = "utf-16" if data[:2] in (b"\xff\xfe", b"\xfe\xff") else "utf-8"
            text = fixed(data.decode(code))
            with open(a[1:], "wb") as f:
                f.write(text.encode(code))
        out.append(fixed(a))
    for link, target in sorted(links.items()):
        fcntl.flock(os.open(os.path.dirname(link), os.O_RDONLY), fcntl.LOCK_EX)  # to the end of this program
        if os.path.lexists(link):
            os.unlink(link)
        os.symlink(target, link)
    try:
        return subprocess.run(["lld-link", *out]).returncode
    finally:
        for link in links:
            os.unlink(link)


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
