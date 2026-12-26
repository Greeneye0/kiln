#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""steady-nupkg.py FILE...: NuGet's packages with one time ($SOURCE_DATE_EPOCH), their files in one order, and a name for the core properties that
comes from their bytes. NuGet writes the time of the packing and a random name, so the same SDK would be other packages at every run."""
import hashlib
import io
import os
import re
import sys
import time
import zipfile

RELS, TYPES, CORE = "_rels/.rels", "[Content_Types].xml", "package/services/metadata/core-properties/"


def steady(data, when, label="the package"):
    with zipfile.ZipFile(io.BytesIO(data)) as z:
        names = [i.filename for i in z.infolist()]
        files = {i.filename: (i, z.read(i)) for i in z.infolist()}
    core = [n for n in names if n.startswith(CORE)]
    if len(files) != len(names) or RELS not in files or TYPES not in files or len(core) != 1:
        sys.exit(f"steady-nupkg: {label} is not a package as NuGet has written them so far (one {RELS}, one {TYPES}, one file in {CORE})")
    if ".signature.p7s" in files:
        sys.exit(f"steady-nupkg: {label} is signed: nothing in it may change any more")
    info, body = files.pop(core[0])
    new = CORE + hashlib.sha256(body).hexdigest()[:32] + ".psmdcp"
    files[new] = (info, body)
    info, rels = files[RELS]
    line = re.compile(rb'(Target="/)' + re.escape(core[0].encode()) + rb'(" Id=")[^"]*"')
    rels, n = line.subn(lambda m: m[1] + new.encode() + m[2] + b"R" + hashlib.sha256(new.encode()).hexdigest()[:16].upper().encode() + b'"', rels)
    if n != 1:
        sys.exit(f"steady-nupkg: {RELS} of {label} names {core[0]} {n} times, not once")
    files[RELS] = (info, rels)
    info, types = files[TYPES]     # one line for each kind of file, as NuGet met them
    lines = types.split(b"\n")
    kinds = [i for i, text in enumerate(lines) if text.lstrip().startswith(b"<Default ")]
    for i, text in zip(kinds, sorted(lines[i] for i in kinds)):
        lines[i] = text
    files[TYPES] = (info, b"\n".join(lines))
    out = io.BytesIO()
    with zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED, compresslevel=6) as z:
        for name in sorted(files, key=lambda n: (n != RELS, "/" in n or not n.endswith(".nuspec"), n in (TYPES, new), n)):   # NuGet's order, sorted within
            old, body = files[name]
            i = zipfile.ZipInfo(name, time.gmtime(when)[:6])
            i.compress_type, i.create_system, i.external_attr = zipfile.ZIP_DEFLATED, 3, old.external_attr
            z.writestr(i, body)
    return out.getvalue()


if __name__ == "__main__":
    if len(sys.argv) < 2:
        sys.exit(__doc__)
    for path in sys.argv[1:]:
        with open(path, "rb") as f:
            raw = f.read()
        with open(path, "wb") as f:
            f.write(steady(raw, int(os.environ["SOURCE_DATE_EPOCH"]), os.path.basename(path)))
