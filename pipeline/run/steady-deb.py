#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""steady-deb.py FILE: Tauri's deb with one time ($SOURCE_DATE_EPOCH) and its files in one order. Tauri writes the time of the packing into it and
takes the files in a random order, in the list of their sums too, so the same launcher would be another file at every run, and no run could be held against another."""
import gzip
import io
import os
import sys
import tarfile


def members(data):
    """[(name, bytes)] of an ar archive"""
    if data[:8] != b"!<arch>\n":
        sys.exit("steady-deb: this is no deb")
    out, at = [], 8
    while at < len(data):
        head = data[at:at + 60]
        size = int(head[48:58])
        out.append((head[:16].decode().strip().rstrip("/"), data[at + 60:at + 60 + size]))
        at += 60 + size + size % 2
    return out


def steady_tar(data, when, sums=None):
    out = io.BytesIO()
    with tarfile.open(fileobj=io.BytesIO(data), mode="r:gz") as old, gzip.GzipFile(fileobj=out, mode="wb", compresslevel=6, mtime=0) as z, \
            tarfile.open(fileobj=z, mode="w", format=tarfile.GNU_FORMAT) as new:
        for m in sorted(old, key=lambda m: m.name.split("/")):   # a folder comes before what is in it
            m.mtime = when
            body = old.extractfile(m) if m.isreg() else None
            if m.name.removeprefix("./") == sums:
                body = io.BytesIO(b"".join(sorted(body.read().splitlines(True), key=lambda line: line.split(b"  ", 1)[-1])))   # the same lines: as long as before
            new.addfile(m, body)
    return out.getvalue()


def steady(data, when):
    parts = members(data)
    if [n for n, _ in parts] != ["debian-binary", "control.tar.gz", "data.tar.gz"]:
        sys.exit(f"steady-deb: this deb holds {', '.join(n for n, _ in parts)}, not what Tauri wrote so far")
    out = b"!<arch>\n"
    for name, body in parts:
        if name.endswith(".tar.gz"):
            body = steady_tar(body, when, "md5sums" if name.startswith("control.") else None)
        out += b"%-16s%-12d%-6d%-6d%-8s%-10d`\n" % (name.encode(), when, 0, 0, b"100644", len(body)) + body + b"\n" * (len(body) % 2)
    return out


if __name__ == "__main__":
    with open(sys.argv[1], "rb") as f:
        raw = f.read()
    with open(sys.argv[1], "wb") as f:
        f.write(steady(raw, int(os.environ["SOURCE_DATE_EPOCH"])))
