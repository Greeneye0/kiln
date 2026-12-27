#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Checks what the launcher downloads as its Kiln runtime (docs/kiln/launcher/releasing.md), knowing nothing of the
program that made it (crates/kiln-runtime-fetch/src/runtime_pack.rs): a second reader of the same files.

  check --pin kiln-runtime-pin.json --zip kiln-runtime-V.zip --pack kiln-runtime-V.tar.zst [--release NAME] [--version V]

The pin must name exactly these files (size, SHA-256) at the addresses they are published at, and the runtime by its whole
version, build metadata included. The .tar.zst must hold exactly the zip's files: the same paths, the same bytes, and
each one the size and SHA-256 that kiln-runtime.json lists for it, with nothing missing, extra or unlisted.
"""
import argparse
import hashlib
import json
import re
import subprocess
import sys
import tarfile
import zipfile

MANIFEST = "kiln-runtime.json"
PIN_KEYS = {"format", "release", "version", "manifest", "zip", "pack", "about"}


class Bad(Exception):
    pass


def need(ok, why):
    if not ok:
        raise Bad(why)


def file_id(path):
    h, n = hashlib.sha256(), 0
    with open(path, "rb") as f:
        while b := f.read(1 << 20):
            h.update(b)
            n += len(b)
    return n, h.hexdigest()


def urls(release, name):
    return [f"https://frostdev.io/kiln/downloads/{release}/runtime/{name}",
            f"https://github.com/frostdev-ops/kiln/releases/download/v{release}/{name}"]


def check_pin(pin, release=None, version=None):
    need(set(pin) == PIN_KEYS and pin["format"] == 1, "the pin is not format 1")
    m = re.fullmatch(r"([0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?)\+([0-9A-Za-z.-]+)", pin["version"])
    need(m, f"{pin['version']!r} is not a version with its build metadata")
    kiln = m[1]
    need(re.fullmatch(re.escape(kiln) + r"(-beta\.[0-9]+)?", pin["release"]), f"{pin['release']!r} is not a release of {kiln}")
    need(release in (None, pin["release"]), f"the pin is of release {pin['release']}, not {release}")
    need(version in (None, kiln), f"the pin is of Kiln {kiln}, not {version}")
    for part, ext in (("zip", "zip"), ("pack", "tar.zst")):
        name = f"kiln-runtime-{kiln}.{ext}"
        need(pin[part]["name"] == name, f"the pin's {part} is {pin[part]['name']!r}, not {name}")
        need(pin[part]["urls"] == urls(pin["release"], name), f"the pin's addresses of {name} are not where it is published")
    return kiln


class Counted:
    """Reads a stream and counts it."""

    def __init__(self, f):
        self.f, self.n = f, 0

    def read(self, size=-1):
        b = self.f.read(size)
        self.n += len(b)
        return b


def pack_files(path):
    """{path: bytes' (size, SHA-256)} of the .tar.zst, the manifest's bytes, and the size of the tar."""
    files, manifest = {}, None
    with subprocess.Popen(["zstd", "-dcq", "--", path], stdout=subprocess.PIPE) as z:
        out = Counted(z.stdout)
        with tarfile.open(fileobj=out, mode="r|") as t:
            for m in t:
                need(m.isreg(), f"{m.name} in the pack is not a plain file")
                need(m.name not in files, f"{m.name} is twice in the pack")
                parts = m.name.split("/")
                need(not (set(parts) & {"", ".", ".."}) and "\\" not in m.name and ":" not in m.name, f"{m.name!r} in the pack is not a safe path")
                h, f = hashlib.sha256(), t.extractfile(m)
                kept = b""
                while b := f.read(1 << 20):
                    h.update(b)
                    if m.name == MANIFEST:
                        kept += b
                files[m.name] = (m.size, h.hexdigest())
                if m.name == MANIFEST:
                    manifest = kept
        while out.read(1 << 20):
            pass
    need(z.returncode == 0, f"zstd cannot read the pack (exit {z.returncode})")
    need(manifest is not None, f"the pack has no {MANIFEST}")
    return files, manifest, out.n


def derive(zip_path, pack_path, release, version, output):
    """Recover the exact bytes embedded in a direct program, without the build's pin or its tool.
    The zip manifest was serialized by the same RuntimeManifest struct as about, in field order."""
    with zipfile.ZipFile(zip_path) as z:
        text = z.read(MANIFEST)
        entries = z.infolist()
    about = json.loads(text)
    about["files"] = []
    pin = {"format": 1, "release": release, "version": about["version"],
           "manifest": {"size": len(text), "sha256": hashlib.sha256(text).hexdigest()}}
    for part, ext, path in (("zip", "zip", zip_path), ("pack", "tar.zst", pack_path)):
        name = f"kiln-runtime-{version}.{ext}"
        size, sha = file_id(path)
        artifact = pin[part] = {"name": name, "size": size, "sha256": sha}
        if part == "pack":
            # One bounded pass below reads the tar itself and verifies this size.
            artifact["tarSize"] = 1024 + sum(512 + ((f.file_size + 511) // 512) * 512 for f in entries)
        artifact["urls"] = urls(release, name)
    pin["about"] = about
    check_pin(pin, release, version)
    with open(output, "w", encoding="utf-8", newline="\n") as f:
        json.dump(pin, f, indent=2, ensure_ascii=False)
        f.write("\n")


def check(pin_path, zip_path, pack_path, release=None, version=None):
    with open(pin_path, encoding="utf-8") as f:
        pin = json.load(f)
    check_pin(pin, release, version)
    for part, path in (("zip", zip_path), ("pack", pack_path)):
        size, sha = file_id(path)
        need((size, sha) == (pin[part]["size"], pin[part]["sha256"]), f"{path} is not the pinned file")
    packed, manifest, tar_size = pack_files(pack_path)
    need(tar_size == pin["pack"]["tarSize"], f"the pack's tar is {tar_size} bytes, not the pinned {pin['pack']['tarSize']}")
    need((len(manifest), hashlib.sha256(manifest).hexdigest()) == (pin["manifest"]["size"], pin["manifest"]["sha256"]),
         f"{MANIFEST} in the pack is not the pinned one")
    about = json.loads(manifest)
    need(about["version"] == pin["version"], f"the runtime is {about['version']}, the pin's is {pin['version']}")
    listed = {f["path"]: (f["size"], f["sha256"]) for f in about["files"]}
    need({**listed, MANIFEST: packed[MANIFEST]} == packed, f"the pack's files are not those {MANIFEST} lists")
    need({**about, "files": []} == pin["about"], "what the pin says about the runtime is not what the runtime says")
    zipped = {}
    with zipfile.ZipFile(zip_path) as z:
        for i in z.infolist():
            need(i.filename not in zipped, f"{i.filename} is twice in the zip")
            with z.open(i) as f:
                zipped[i.filename] = (i.file_size, hashlib.file_digest(f, "sha256").hexdigest())
    need(zipped == packed, "the zip and the pack do not hold the same files")
    return pin, packed


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = p.add_subparsers(dest="cmd", required=True)
    c = sub.add_parser("check")
    choice = c.add_mutually_exclusive_group(required=True)
    choice.add_argument("--pin")
    choice.add_argument("--derive", metavar="FILE", help="write the pin of a finished folder (needs --release and --version)")
    for a in ("--zip", "--pack"):
        c.add_argument(a, required=True)
    c.add_argument("--release", help="the release's name (X.Y.Z-dev.N, a test build's X.Y.Z-dev.N-beta.B)")
    c.add_argument("--version", help="the Kiln version (X.Y.Z-dev.N)")
    a = p.parse_args()
    try:
        if a.derive:
            if not a.release or not a.version:
                p.error("--derive needs --release and --version")
            derive(a.zip, a.pack, a.release, a.version, a.derive)
        pin, files = check(a.pin or a.derive, a.zip, a.pack, a.release, a.version)
    except (Bad, KeyError, TypeError, ValueError, OSError, zipfile.BadZipFile, tarfile.TarError) as e:
        sys.exit(f"runtimepack: {e}")
    print(f"runtimepack: Kiln {pin['version']} for release {pin['release']}: {len(files)} files, the same in the zip "
          f"({pin['zip']['size']} bytes) and the .tar.zst ({pin['pack']['size']} bytes)")


if __name__ == "__main__":
    main()
