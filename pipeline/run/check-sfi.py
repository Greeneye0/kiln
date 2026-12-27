#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Component sfi and kiln-eml's archive inspectors in the runtime zip are complete, and each version.json names the helper as it ships.

tools/sfi/sfi_stage.py checks a stage folder (<component>/<path>, kiln-runtime.json). The zip has the same files under their paths, and
its manifest says each one's component, so the folder is laid out again from the zip: what is checked is what ships."""
import json
import os
import shutil
import stat
import subprocess
import sys
import zipfile

SOURCES = ["gpl/kiln-eml/LICENSE", "gpl/kiln-eml/NOTICE.txt", "gpl/kiln-eml/kiln-eml/Cargo.toml", "gpl/kiln-eml/kiln-eml/src/inspection.rs",
           "gpl/kiln-eml/kiln-eml/schema/archive-inspection.schema.json"]


def lay_out(runtime, stage):
    with zipfile.ZipFile(runtime) as z:
        names = {i.filename: i for i in z.infolist() if not i.is_dir()}
        manifest = json.loads(z.read("kiln-runtime.json"))
        for f in manifest["files"]:
            info = names.get(f["path"])
            if info is None:
                sys.exit(f"{f['path']}: in the manifest, not in the zip")
            if f["path"].startswith("/") or ".." in f["path"].split("/") or "/" in f["component"] or f["component"].startswith("."):
                sys.exit(f"{f['path']}: not a path inside a component")
            to = os.path.join(stage, f["component"], f["path"])
            os.makedirs(os.path.dirname(to), exist_ok=True)
            with z.open(info) as src, open(to, "wb") as out:
                shutil.copyfileobj(src, out)
            os.chmod(to, stat.S_IMODE(info.external_attr >> 16) or 0o644)
    with open(os.path.join(stage, "kiln-runtime.json"), "w", encoding="utf-8") as f:
        json.dump(manifest, f)


def main():
    folder = os.path.join(os.environ["PIPE_IN"], "release", "runtime")
    runtime, = (n for n in os.listdir(folder) if n.startswith("kiln-runtime-") and n.endswith(".zip"))
    stage, repo = (os.path.join(os.environ["TMPDIR"], n) for n in ("stage", "repo"))
    os.mkdir(stage)
    lay_out(os.path.join(folder, runtime), stage)
    for p in SOURCES:
        os.makedirs(os.path.dirname(os.path.join(repo, p)), exist_ok=True)
        shutil.copy(p, os.path.join(repo, p))
    os.makedirs(os.path.join(repo, "native", "plugins", "shroudforge"))  # its runtime is the default backend: expected
    with open(os.path.join(repo, "VERSION"), "w", encoding="utf-8") as f:  # a release's sources carry its version
        f.write(runtime.removeprefix("kiln-runtime-").removesuffix(".zip") + "\n")
    return subprocess.run([sys.executable, "-I", "tools/sfi/sfi_stage.py", "check", repo, stage]).returncode


if __name__ == "__main__":
    sys.exit(main())
