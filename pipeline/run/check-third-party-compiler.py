#!/usr/bin/env python3
"""Every Rust program that a release ships was built with the Rust that its own part pins (third-party-compiler.py, which compares).

Looks at each file of the runtime zip, at kilnctl and kiln, and into every launcher build (AppImage, deb, rpm, setup). A file made by rustc
holds the compiler's commit; its part follows from what it is: Enshwick's DLL is the part enshwick, every other Windows file the part
windows, every Linux one the part linux. The files in ALWAYS and the launcher's program in each build must be there and hold a commit, so a
Rust file that lost it, or that a release forgot, is red and not skipped. The runtime inside a launcher is the one in runtime/, byte for
byte, and not looked at twice; another one is looked into like it."""
import concurrent.futures
import io
import os
import pathlib
import re
import subprocess
import sys
import tempfile
import zipfile

sys.path.insert(0, "tools/release/lib")
import release as files  # noqa: E402

COMMIT = re.compile(rb"rustc[/\\][0-9a-f]{40}")
ENSHWICK = "kiln/plugins/enshwick/enshwick.dll"
ALWAYS = [ENSHWICK, "kiln/plugins/kiln-eml.dll", "kiln/plugins/kiln-sfi.dll", "kiln/plugins/kiln-shroudlink.dll",
          "kiln/plugins/shroudforge/shroudforge-runtime.dll", "kiln/tools/eml-inspect/linux-x86_64/kiln-eml-inspect",
          "kiln/tools/eml-inspect/windows-x86_64/kiln-eml-inspect.exe"]
PROGRAMS = ["runtime/kilnctl", "runtime/kilnctl.exe", "sdk/kiln", "sdk/kiln.exe"]
BUILDS = ("*.AppImage", "*.deb", "*.rpm", "*-setup.exe")


def part(name, data):
    if name.endswith("/" + ENSHWICK):
        return "enshwick"
    return "windows" if data[:2] == b"MZ" else "linux"


class Found:
    def __init__(self, base):
        self.base, self.words = base, {}

    def take(self, name, data):
        to = self.base / name
        to.parent.mkdir(parents=True, exist_ok=True)
        to.write_bytes(data)
        self.words[name] = f"{part(name, data)}={name}"

    def missing(self, name, of):  # it is in no list of files: the comparison says that it is not there
        self.words.setdefault(name, f"{of}={name}")

    def runtime(self, name, z):
        for i in z.infolist():
            data = z.read(i)
            if i.filename in ALWAYS or COMMIT.search(data):
                self.take(f"{name}/{i.filename}", data)
        for x in ALWAYS:
            self.missing(f"{name}/{x}", "enshwick" if x == ENSHWICK else "linux" if "linux" in x else "windows")

    def launcher(self, build, name, runtime):
        with tempfile.TemporaryDirectory(dir=os.environ["TMPDIR"]) as tmp:
            files.extract(files.archive_kind(str(build), build.read_bytes()), str(build), tmp)
            launchers = 0
            for p in sorted(pathlib.Path(tmp).rglob("*")):
                if p.is_symlink() or not p.is_file():
                    continue
                data, inside = p.read_bytes(), f"{name}/{p.relative_to(tmp).as_posix()}"
                is_launcher = p.name in files.LAUNCHER_BINARIES and (data[:4] == b"\x7fELF" or data[:2] == b"MZ")
                launchers += is_launcher
                if is_launcher or COMMIT.search(data):
                    self.take(inside, data)
                elif p.name == "kiln-runtime.zip" and data != runtime:
                    self.runtime(inside, zipfile.ZipFile(io.BytesIO(data)))
            if not launchers:
                self.missing(f"{name}/{'kiln-launcher.exe' if build.suffix == '.exe' else 'kiln-launcher'}", "windows" if build.suffix == ".exe" else "linux")


def main():
    release, found = pathlib.Path(os.environ["PIPE_IN"], "release"), Found(pathlib.Path(os.environ["TMPDIR"], "rust"))
    zips = sorted(release.glob("runtime/kiln-runtime-*.zip"))
    if len(zips) != 1:
        sys.exit(f"runtime/ must hold exactly one kiln-runtime-*.zip; it holds {len(zips)}")
    with zipfile.ZipFile(zips[0]) as z:
        found.runtime("runtime", z)
    for name in PROGRAMS:
        found.take(name, (release / name).read_bytes())
    builds = sorted(p for d in ("linux", "windows", "nexus") for b in BUILDS for p in (release / d).rglob(b))
    if not builds:
        sys.exit("no launcher build in linux/, windows/ and nexus/")
    runtime = zips[0].read_bytes()
    with concurrent.futures.ThreadPoolExecutor(int(os.environ.get("PIPE_CORES", "1"))) as pool:
        for done in [pool.submit(found.launcher, p, p.relative_to(release).as_posix(), runtime) for p in builds]:
            done.result()
    return subprocess.run([sys.executable, pathlib.Path(__file__).with_name("third-party-compiler.py"), *(found.words[n] for n in sorted(found.words))],
                          env={**os.environ, "PIPE_DEP": str(found.base)}).returncode


if __name__ == "__main__":
    sys.exit(main())
