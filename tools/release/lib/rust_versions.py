#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""rust_versions.py OLD.zip NEW.zip: is every Rust program in the runtime zip NEW built with the same Rust release as in OLD?
Exit 1 and the names when not (tools/release/remote-verify.sh: the machine a release is built on may choose another one)."""
import re, sys, zipfile
def v(p):
    z = zipfile.ZipFile(p); r = {}
    for i in z.namelist():
        if i.lower().endswith((".dll", ".exe")) or i.rsplit("/", 1)[-1] in ("kilnctl", "kiln-eml-inspect"):
            h = set(re.findall(rb"/rustc/([0-9a-f]{40})", z.read(i)))
            if h: r[i] = {x.decode()[:9] for x in h}
    return r
a, b = v(sys.argv[1]), v(sys.argv[2])
bad = [f"{i}: {a.get(i)} -> {b.get(i)}" for i in sorted(set(a) | set(b)) if a.get(i) != b.get(i)]
print(f"{len(b)} Rust files, {len(bad)} built with another Rust than before", *bad, sep="\n  "); sys.exit(bool(bad))
