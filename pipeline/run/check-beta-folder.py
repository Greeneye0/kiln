#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""A test build's folder: nothing for Nexus Mods, only the beta channel's manifests, each naming the build id and the number."""
import glob
import json
import os
import subprocess
import sys

name, folder = os.environ["KILN_RELEASE_NAME"], os.path.join(os.environ["PIPE_IN"], "release")
plain, _, beta = name.partition("-beta.")
bad = []
if not beta.isdigit():
    sys.exit(f"{name} is no test build (VERSION-beta.N)")
if os.path.lexists(f"{folder}/nexus"):
    bad.append("a test build has a nexus/ folder")
paths = sorted(os.path.relpath(p, folder) for p in glob.glob(f"{folder}/updates/**/latest.json", recursive=True))
bad += [f"a test build must not write {p}" for p in paths if p not in ("updates/frostdev.io/beta/latest.json", "updates/github/latest.json")]
bad += [f"there is no {p}" for p in ("updates/frostdev.io/beta/latest.json", "updates/github/latest.json") if p not in paths]
for p in paths:
    with open(f"{folder}/{p}", encoding="utf-8") as f:
        m = json.load(f)
    kiln = m.get("kiln", {})
    if (m.get("version"), kiln.get("channel"), kiln.get("beta")) != (f"{plain}+beta.{beta}", "beta", int(beta)):
        bad.append(f"{p} names {m.get('version')}, channel {kiln.get('channel')}, beta {kiln.get('beta')}; it must be {plain}+beta.{beta}, beta, {beta}")
if not bad and "-" not in plain:
    sys.exit(subprocess.call([sys.executable, "-I", "tools/release/lib/beta_sdk.py", "versions", folder, "--name", name]))
print("\n".join(bad) or f"beta manifests: {plain}+beta.{beta}")
sys.exit(bool(bad))
