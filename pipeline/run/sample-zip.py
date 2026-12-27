#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""sample-zip.py TO FOLDER...: each sample mod's output folder as a mod to install, TO/<id>-<version>.zip holding <id>/, the way KilnPack does it: without
the shared Kiln.* assemblies, *.deps.json and cooked game files. (Moved from tools/release/release.sh, "sample mods".)

A folder without a kiln.mod.json is a library or a test project of a sample: said, not zipped. Test assemblies in a mod are a mistake of its build
and end the step. Every time in a zip, and the one a mod's manifest gives for its build, is the commit's ($SOURCE_DATE_EPOCH)."""
import json
import os
import re
import sys
import time
import zipfile

TESTS = re.compile(r"(xunit|Microsoft\.TestPlatform|Microsoft\.VisualStudio\.TestPlatform|Kiln\.TestKit|testhost)", re.I)


def manifest(folder):
    with open(os.path.join(folder, "kiln.mod.json"), encoding="utf-8") as f:
        text = re.sub(r"^\s*//.*$", "", f.read(), flags=re.M)
    return json.loads(re.sub(r",(\s*[}\]])", r"\1", text))


def pack(folder, to, when):
    """The zip's name"""
    m = manifest(folder)
    files = sorted(os.path.relpath(os.path.join(d, n), folder).replace(os.sep, "/") for d, _, names in os.walk(folder) for n in names)
    tests = [f for f in files if TESTS.match(os.path.basename(f))]
    if tests:
        sys.exit(f"sample-zip: sample {m['id']}: test assemblies in its output: {' '.join(tests)}")
    name = f"{m['id']}-{m.get('version', '0.0.0')}.zip"
    with zipfile.ZipFile(os.path.join(to, name), "x", zipfile.ZIP_DEFLATED) as z:
        for f in files:
            base = os.path.basename(f)
            if (base.startswith("Kiln.") and base != "Kiln.Admin.dll") or base.endswith((".deps.json", ".runtimeconfig.json")) or f.startswith("assets/cooked/"):
                continue
            path = os.path.join(folder, f)
            with open(path, "rb") as h:
                data = h.read()
            if f == "kiln.mod.json":
                data = re.sub(rb'("built"\s*:\s*")[^"]*', lambda x: x[1] + time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(when)).encode(), data)
            entry = zipfile.ZipInfo(f"{m['id']}/{f}", time.gmtime(when)[:6])
            entry.compress_type, entry.external_attr = zipfile.ZIP_DEFLATED, os.stat(path).st_mode << 16
            z.writestr(entry, data)
    return name


def main(to, *folders):
    when, zips, others = int(os.environ["SOURCE_DATE_EPOCH"]), [], []
    for folder in map(lambda f: f.rstrip("/"), folders):
        if os.path.isfile(os.path.join(folder, "kiln.mod.json")):
            zips.append(pack(folder, to, when))
        elif os.path.isdir(folder):
            others.append(folder.split("/bin/")[-1].split("/")[0])
        else:
            sys.exit(f"sample-zip: there is no {folder}: the sample was not built")
    if not zips:
        sys.exit("sample-zip: not one of these folders is a mod")
    print(f"sample mods: {len(zips)} zips")
    if others:
        print("sample projects that are no mod (no kiln.mod.json, not zipped): " + " ".join(others))


if __name__ == "__main__":
    if len(sys.argv) < 3:
        sys.exit(__doc__)
    main(*sys.argv[1:])
