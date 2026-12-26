#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""THIRD-PARTY-NOTICES.txt for a Kiln release, from what the build actually uses:

  - Rust crates: the normal (not build or dev) dependency graph of kiln-launcher, kilnctl and kiln-cli for Linux and
    Windows (cargo metadata), with each crate's own licence files;
  - npm: the production dependencies of the launcher and the VS Code extension (from their node_modules);
  - NuGet: the packages the shipped .NET projects reference (from their nuspec);
  - the .NET runtime Kiln ships (its LICENSE.txt and ThirdPartyNotices.txt);
  - vendored code (native/third_party), the fonts, licenses/ (CREDITS.md);
  - Enshwick's loader and its Windows crates (--enshwick-src: the pinned checkout the runtime's enshwick.dll is from);
  - kiln-shroudlink.dll (native/plugins/shroudlink, its own workspace) and the crates of its Windows build;
  - kiln-sfi.dll (crates/sfi, its own workspace) and the crates of its Windows build;
  - optionally the system libraries bundled into the Linux AppImage (--appimage-root: the unpacked AppImage; owners
    and licences from the system package manager, pacman or dpkg).

  notices.py --src <export> --out FILE [--dotnet-root DIR] [--python-root DIR] [--appimage-root DIR] [--nuget-assets FILE]... [--enshwick-src DIR]
"""
import argparse
import glob
import hashlib
import json
import os
import re
import subprocess
import sys

LICENSE_FILE = re.compile(r"(?i)^(licen[cs]e|copying|notice|copyright|unlicense|authors)([-._].*)?(\.(md|txt|rst|mit|apache|bsd))?$")
TARGETS = ["x86_64-unknown-linux-gnu", "x86_64-pc-windows-msvc"]
ROOTS = ["kiln-launcher", "kilnctl", "kiln-cli"]
SPDX = os.environ.get("KILN_SPDX_TEXTS") or "/usr/share/licenses/spdx"  # the standard texts, one file per licence
# Build dependencies whose C sources are compiled into the binary that uses them (mlua's "vendored" Lua): listed with
# the normal dependencies, unlike other build tools.
COMPILED_IN = {"lua-src", "luajit-src"}


def shipped_deps(node):
    """The dependencies of a resolve node that end up in the built binary: normal ones and COMPILED_IN build ones."""
    return [d["pkg"] for d in node["deps"]
            if any(k["kind"] is None for k in d["dep_kinds"])
            or (d["name"].replace("_", "-") in COMPILED_IN and any(k["kind"] == "build" for k in d["dep_kinds"]))]


def own_crate(src, pkg):
    """A path crate of this repository outside the workspace in question (crates/sfi's, for kiln-manage's sfi-scan):
    Kiln's own code under Kiln's licence, not a third party."""
    return pkg.get("source") is None and os.path.commonpath([os.path.realpath(src), os.path.realpath(pkg["manifest_path"])]) == os.path.realpath(src)


def read(p):
    with open(p, encoding="utf-8", errors="replace") as f:
        return f.read().replace("\r\n", "\n").strip()


def license_files(d, depth=0):
    out = []
    try:
        names = sorted(os.listdir(d))
    except OSError:
        return out
    for n in names:
        p = os.path.join(d, n)
        if os.path.isfile(p) and LICENSE_FILE.match(n):
            out.append(p)
    return out


def spdx_texts(expr):
    """Standard texts for the SPDX ids in a licence expression, where the system has them."""
    out = []
    for i in re.split(r"[\s/()]+|\bOR\b|\bAND\b|\bWITH\b", expr or ""):
        p = f"{SPDX}/{i}.txt"
        if i == "MIT":
            out.append(("MIT.txt", MIT))
        elif i and os.path.isfile(p) and (f"{i}.txt", read(p)) not in out:
            out.append((f"{i}.txt", read(p)))
    return out


MIT = """MIT License

Copyright (c) the package's authors (see its source)

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
documentation files (the "Software"), to deal in the Software without restriction, including without limitation the
rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit
persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the
Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE
WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE."""


class Notices:
    def __init__(self):
        self.sections = []  # (title, [entries]); entry = (name, version, license, url, texts[(file, text)])
        self.texts = {}  # sha -> text (shared licence texts are printed once)

    def add(self, title, entries):
        self.sections.append((title, entries))

    def render(self, header):
        out = [header.rstrip(), ""]
        for title, entries in self.sections:
            if not entries:
                continue
            out += ["=" * 100, title, "=" * 100, ""]
            for name, version, lic, url, texts in entries:
                head = f"{name} {version}".strip()
                out.append(f"--- {head}")
                if lic:
                    out.append(f"License: {lic}")
                if url:
                    out.append(f"Source: {url}")
                for fname, text in texts:
                    sha = hashlib.sha256(text.encode()).hexdigest()[:12]
                    if sha in self.texts:
                        out.append(f"({fname}: the text of [{sha}] above)")
                    else:
                        self.texts[sha] = text
                        out += [f"[{sha}] {fname}:", "", text, ""]
                if not texts:
                    std = spdx_texts(lic)
                    out.append("(no licence file in the package; the licence named above applies"
                               + (", standard text below)" if std else ")"))
                    for fname, text in std:
                        sha = hashlib.sha256(text.encode()).hexdigest()[:12]
                        if sha in self.texts:
                            out.append(f"({fname}: the text of [{sha}] above)")
                        else:
                            self.texts[sha] = text
                            out += [f"[{sha}] {fname}:", "", text, ""]
                out.append("")
        return "\n".join(out).rstrip() + "\n"


def cargo_crates(src):
    pkgs = {}
    for target in TARGETS:
        seen = set()
        meta = json.loads(subprocess.check_output(
            ["cargo", "metadata", "--format-version", "1", "--locked", "--filter-platform", target],
            cwd=src, stderr=subprocess.DEVNULL))
        by_id = {p["id"]: p for p in meta["packages"]}
        nodes = {n["id"]: n for n in meta["resolve"]["nodes"]}
        members = set(meta["workspace_members"])
        stack = [i for i in members if by_id[i]["name"] in ROOTS]
        while stack:
            i = stack.pop()
            if i in seen:
                continue
            seen.add(i)
            for d in nodes[i]["deps"]:
                if any(k["kind"] is None for k in d["dep_kinds"]):
                    stack.append(d["pkg"])
        for i in seen:
            if i not in members and not own_crate(src, by_id[i]):
                pkgs[i] = by_id[i]
    entries = []
    for p in sorted(pkgs.values(), key=lambda p: (p["name"], p["version"])):
        d = os.path.dirname(p["manifest_path"])
        files = license_files(d)
        if p.get("license_file"):
            lf = os.path.join(d, p["license_file"])
            if os.path.isfile(lf) and lf not in files:
                files.append(lf)
        entries.append((p["name"], p["version"], p.get("license") or "see the licence file", p.get("repository") or "",
                        [(os.path.basename(f), read(f)) for f in files]))
    return entries


def npm_closure(pkg_dir):
    root = json.load(open(os.path.join(pkg_dir, "package.json")))
    found = {}

    def resolve(name, frm):
        d = frm
        while True:
            cand = os.path.join(d, "node_modules", name)
            if os.path.isfile(os.path.join(cand, "package.json")):
                return cand
            if os.path.abspath(d) == os.path.abspath(pkg_dir):
                return None
            parent = os.path.dirname(d)
            # walk up node_modules/<pkg>/node_modules/... towards the root
            d = parent if os.path.basename(parent) != "node_modules" else os.path.dirname(parent)
            if not d.startswith(os.path.abspath(pkg_dir)):
                return None

    stack = [(n, os.path.abspath(pkg_dir)) for n in (root.get("dependencies") or {})]
    while stack:
        name, frm = stack.pop()
        p = resolve(name, frm)
        if not p or p in found:
            continue
        pj = json.load(open(os.path.join(p, "package.json")))
        found[p] = pj
        for n in list((pj.get("dependencies") or {})) + list((pj.get("optionalDependencies") or {})):
            stack.append((n, p))
    entries = []
    for p, pj in sorted(found.items(), key=lambda kv: (kv[1].get("name", ""), kv[1].get("version", ""))):
        lic = pj.get("license")
        if isinstance(lic, dict):
            lic = lic.get("type")
        repo = pj.get("repository")
        if isinstance(repo, dict):
            repo = repo.get("url")
        entries.append((pj.get("name", os.path.basename(p)), pj.get("version", ""), lic or "", repo or pj.get("homepage", ""),
                        [(os.path.basename(f), read(f)) for f in license_files(p)]))
    return entries


def nuget_entries(assets_files):
    cache = os.environ.get("NUGET_PACKAGES") or os.path.expanduser("~/.nuget/packages")
    libs = {}
    for a in assets_files:
        try:
            data = json.load(open(a))
        except (OSError, ValueError):
            continue
        for key, lib in (data.get("libraries") or {}).items():
            if lib.get("type") == "package":
                libs[key] = lib
    entries = []
    for key in sorted(libs):
        name, ver = key.split("/", 1)
        d = os.path.join(cache, name.lower(), ver.lower())
        nuspec = next(iter(glob.glob(os.path.join(d, "*.nuspec"))), None)
        lic, url, texts = "", "", []
        if nuspec:
            x = read(nuspec)
            m = re.search(r"<license type=\"expression\">([^<]+)</license>", x)
            if m:
                lic = m.group(1)
            m = re.search(r"<license type=\"file\">([^<]+)</license>", x)
            if m and os.path.isfile(os.path.join(d, m.group(1))):
                texts.append((m.group(1), read(os.path.join(d, m.group(1)))))
            m = re.search(r"<projectUrl>([^<]+)</projectUrl>", x)
            url = m.group(1) if m else ""
            if not lic:
                m = re.search(r"<licenseUrl>([^<]+)</licenseUrl>", x)
                lic = m.group(1) if m else ""
        for f in license_files(d):
            if os.path.basename(f) not in [t[0] for t in texts]:
                texts.append((os.path.basename(f), read(f)))
        entries.append((name, ver, lic, url, texts))
    return entries


def gpl_plugins(src):
    """GPL plugins: gpl/<name>/ is its own Cargo workspace with its own LICENSE and NOTICE.txt, shipped as
    kiln/plugins/<name>.dll (docs/kiln/eml.md). One entry for the plugin (its licence and notice: the plugin and the
    vendored GPL crates it is built from), then the crates.io crates of its Windows build. kiln-eml's archive inspector
    (kiln-eml-inspect, a separate program shipped for Windows and Linux in kiln/tools/eml-inspect/) is built from the
    same crate: it is named in the entry, and the crates of its Linux build are listed too."""
    entries = []
    for ws in sorted(glob.glob(os.path.join(src, "gpl", "*", "Cargo.toml"))):
        d = os.path.dirname(ws)
        name = os.path.basename(d)
        texts = [(f, read(os.path.join(d, f))) for f in ("NOTICE.txt", "LICENSE") if os.path.isfile(os.path.join(d, f))]
        inspector = os.path.isfile(os.path.join(d, name, "src", "kiln_eml_inspect.rs"))
        what = f"{name}.dll" + (" and its archive inspector kiln-eml-inspect (kiln/tools/eml-inspect/)" if inspector else "")
        entries.append((f"{what} (gpl/{name}, built from its own source in that folder)", "", "GPL-3.0-or-later",
                        "https://github.com/frostdev-ops/kiln/tree/main/gpl/" + name, texts))
        found = {}
        for target in (TARGETS[1], TARGETS[0]) if inspector else (TARGETS[1],):
            try:
                meta = json.loads(subprocess.check_output(
                    ["cargo", "metadata", "--format-version", "1", "--locked", "--filter-platform", target],
                    cwd=d, stderr=subprocess.DEVNULL))
            except (OSError, subprocess.CalledProcessError) as e:
                raise RuntimeError(f"notices: cannot enumerate GPL component gpl/{name}") from e
            by_id = {p["id"]: p for p in meta["packages"]}
            nodes = {n["id"]: n for n in meta["resolve"]["nodes"]}
            members = set(meta["workspace_members"])
            seen, stack = set(), [i for i in members if by_id[i]["name"] == name]
            while stack:
                i = stack.pop()
                if i in seen:
                    continue
                seen.add(i)
                stack += shipped_deps(nodes[i])
            found.update((i, by_id[i]) for i in seen if i not in members and not own_crate(src, by_id[i]))
        for p in sorted(found.values(), key=lambda p: (p["name"], p["version"])):
            pd = os.path.dirname(p["manifest_path"])
            files = license_files(pd)
            if p.get("license_file") and os.path.isfile(os.path.join(pd, p["license_file"])):
                files.append(os.path.join(pd, p["license_file"]))
            entries.append((p["name"], p["version"], p.get("license") or "see the licence file", p.get("repository") or "",
                            [(os.path.basename(f), read(f)) for f in sorted(set(files))]))
    return entries


def sfi_crates(src):
    """kiln-sfi.dll (component sfi, kiln/plugins/kiln-sfi.dll): Kiln's interpreter for ShroudForge mods, MIT, built from
    crates/sfi (its own Cargo workspace and lock), with parts adapted from ShroudForge (bonsaibauer, MIT). One entry for
    the DLL (Kiln's licence and ShroudForge's), then the crates of its Windows build (Lua included: mlua builds it in)."""
    root = os.path.join(src, "crates", "sfi")
    if not os.path.isfile(os.path.join(root, "kiln-sfi", "Cargo.toml")):
        return []
    texts = [("LICENSE", read(os.path.join(root, "LICENSE")))]
    sf = os.path.join(src, "licenses", "ShroudForge-LICENSE.txt")
    if os.path.isfile(sf):
        texts.append(("ShroudForge-LICENSE.txt", read(sf)))
    entries = [("kiln-sfi.dll (crates/sfi; Kiln's interpreter for ShroudForge mods. Adapted from ShroudForge by bonsaibauer, MIT)",
                "", "MIT", "https://github.com/frostdev-ops/kiln/tree/main/crates/sfi", texts)]
    try:
        meta = json.loads(subprocess.check_output(
            ["cargo", "metadata", "--format-version", "1", "--locked", "--filter-platform", TARGETS[1]],
            cwd=root, stderr=subprocess.DEVNULL))
    except (OSError, subprocess.CalledProcessError) as e:
        raise RuntimeError("notices: cannot enumerate kiln-sfi's crates (crates/sfi)") from e
    by_id = {p["id"]: p for p in meta["packages"]}
    nodes = {n["id"]: n for n in meta["resolve"]["nodes"]}
    members = set(meta["workspace_members"])
    seen, stack = set(), [i for i in members if by_id[i]["name"] == "kiln-sfi"]
    if not stack:
        raise RuntimeError("notices: kiln-sfi is not in crates/sfi's cargo metadata")
    while stack:
        i = stack.pop()
        if i in seen:
            continue
        seen.add(i)
        stack += shipped_deps(nodes[i])
    for p in sorted((by_id[i] for i in seen if i not in members and not own_crate(src, by_id[i])),
                    key=lambda p: (p["name"], p["version"])):
        pd = os.path.dirname(p["manifest_path"])
        files = license_files(pd)
        if p.get("license_file") and os.path.isfile(os.path.join(pd, p["license_file"])):
            files.append(os.path.join(pd, p["license_file"]))
        entries.append((p["name"], p["version"], p.get("license") or "see the licence file", p.get("repository") or "",
                        [(os.path.basename(f), read(f)) for f in sorted(set(files))]))
    return entries


def shroudlink_crates(src):
    """The shipped shroudlink server plugin, excluding the source-only client bridge and build tools."""
    root = os.path.join(src, "native", "plugins", "shroudlink")
    if not os.path.isfile(os.path.join(root, "Cargo.toml")):
        return []
    # The DLL was already built with this lock and feature set. No network or lockfile updates here.
    meta = json.loads(subprocess.check_output(
        ["cargo", "metadata", "--format-version", "1", "--locked", "--offline", "--filter-platform", TARGETS[1],
         "--features", "shroudlink-server/kiln"], cwd=root))
    packages = {p["id"]: p for p in meta["packages"]}
    nodes = {n["id"]: n for n in meta["resolve"]["nodes"]}
    members = set(meta["workspace_members"])
    stack = [i for i in members if packages[i]["name"] == "shroudlink-server"]
    if len(stack) != 1:
        raise RuntimeError("notices: missing or ambiguous shroudlink-server in cargo metadata")
    server = packages[stack[0]]
    entries = [("kiln-shroudlink.dll", server["version"], server["license"], "https://github.com/bjck/shroudlink",
                [("LICENSE", read(os.path.join(root, "upstream", "LICENSE")))])]
    seen = set()
    while stack:
        i = stack.pop()
        if i not in seen:
            seen.add(i)
            stack += shipped_deps(nodes[i])
    for p in sorted((packages[i] for i in seen - members), key=lambda p: (p["name"], p["version"])):
        directory = os.path.dirname(p["manifest_path"])
        files = license_files(directory)
        if p.get("license_file"):
            other = os.path.join(directory, p["license_file"])
            if os.path.isfile(other) and other not in files:
                files.append(other)
        texts = [(os.path.basename(f), read(f)) for f in files]
        if not texts and p.get("license") == "MIT":
            # These crates publish SPDX metadata without a licence file. iced-x86 carries the notice
            # in its Rust source, the other crates name the authors in their package metadata.
            authors = ", ".join(name.split(" <")[0] for name in p.get("authors", []))
            copyright_line = "Copyright (c) " + authors if authors else ""
            if p["name"] == "iced-x86":
                header = read(os.path.join(directory, "src", "lib.rs")).splitlines()[:10]
                copyright_line = next((line[3:] for line in header if line.startswith("// Copyright")), copyright_line)
            if copyright_line:
                texts.append(("MIT.txt", MIT.replace("Copyright (c) the package's authors (see its source)", copyright_line)))
        entries.append((p["name"], p["version"], p.get("license") or "see the licence file", p.get("repository") or "", texts))
        if p["name"] == "libudis86-sys":
            # The MIT Rust wrapper's build.rs compiles the BSD C sources in its libudis86/ subdirectory.
            entries.append(("libudis86 (bundled in libudis86-sys)", p["version"], "BSD-2-Clause", p["repository"],
                            [("libudis86-LICENSE.txt", read(os.path.join(root, "libudis86-LICENSE.txt")))]))
    return entries


def sf_crates(src):
    """Normal Windows dependencies, including local MIT modules and the GPL kfc-parser crates."""
    root = os.path.join(src, "third_party", "shroudforge")
    if not os.path.isfile(os.path.join(root, "Cargo.toml")):
        return []
    meta = json.loads(subprocess.check_output(
        ["cargo", "metadata", "--format-version", "1", "--locked", "--filter-platform", TARGETS[1]], cwd=root))
    packages = {p["id"]: p for p in meta["packages"]}
    nodes = {n["id"]: n for n in meta["resolve"]["nodes"]}
    stack = [p["id"] for p in meta["packages"] if p["name"] == "shroudforge-modloader"]
    if not stack:
        raise RuntimeError("ShroudForge runtime is absent from cargo metadata")
    seen = set()
    while stack:
        key = stack.pop()
        if key in seen:
            continue
        seen.add(key)
        for dep in nodes[key]["deps"]:
            if any(k["kind"] is None for k in dep["dep_kinds"]):
                stack.append(dep["pkg"])
    result = []
    for pkg in sorted((packages[k] for k in seen), key=lambda p: (p["name"], p["version"])):
        directory = os.path.dirname(pkg["manifest_path"])
        files = license_files(directory)
        if pkg.get("license_file"):
            files.append(os.path.join(directory, pkg["license_file"]))
        if not files and os.path.commonpath([root, directory]) == root:
            # Workspace modules share their repository's licence. kfc-parser has its own GPL licence at its root.
            parent = directory
            while os.path.commonpath([root, parent]) == root:
                files = license_files(parent)
                if files or parent == root:
                    break
                parent = os.path.dirname(parent)
        result.append((pkg["name"], pkg["version"], pkg.get("license") or "see licence text", pkg.get("repository") or "",
                       [(os.path.basename(f), read(f)) for f in sorted(set(files))]))
    return result


def enshwick_entries(root):
    """Enshwick's loader (component enshwick, kiln/plugins/enshwick/enshwick.dll, MIT), built from the pinned checkout
    native/plugins/enshwick/tools/build-runtime.sh made: one entry for the loader (its LICENSE, tag and commit), then
    all normal crates of its Windows build, including its workspace crates."""
    if not os.path.isdir(os.path.join(root, ".git")) or not os.path.isfile(os.path.join(root, "LICENSE")):
        raise RuntimeError(f"notices: no Enshwick checkout with a LICENSE at {root}")
    if not read(os.path.join(root, "LICENSE")):
        raise RuntimeError(f"notices: Enshwick has an empty licence at {root}")
    try:
        version = subprocess.check_output(["git", "-C", root, "rev-parse", "HEAD"], text=True, stderr=subprocess.DEVNULL).strip()
    except (OSError, subprocess.CalledProcessError) as e:
        raise RuntimeError(f"notices: {root} is not a git checkout") from e
    meta = json.loads(subprocess.check_output(
        ["cargo", "metadata", "--format-version", "1", "--locked", "--filter-platform", TARGETS[1]], cwd=root))
    packages = {p["id"]: p for p in meta["packages"]}
    nodes = {n["id"]: n for n in meta["resolve"]["nodes"]}
    members = set(meta["workspace_members"])
    stack = [p["id"] for p in meta["packages"] if p["name"] == "enshwick-loader"]
    if not stack:
        raise RuntimeError("notices: enshwick-loader is absent from Enshwick's cargo metadata")
    loader = packages[stack[0]]
    entries = [(f"Enshwick loader (enshwick.dll, component \"enshwick\", kiln/plugins/enshwick/)",
                f"{loader['version']} (commit {version})", loader.get("license") or "MIT",
                "https://github.com/enshwick/enshwick", [("LICENSE", read(os.path.join(root, "LICENSE")))])]
    seen = set()
    while stack:
        key = stack.pop()
        if key in seen:
            continue
        seen.add(key)
        for dep in nodes[key]["deps"]:
            if any(k["kind"] is None for k in dep["dep_kinds"]):
                stack.append(dep["pkg"])
    for pkg in sorted((packages[k] for k in seen if k != loader["id"]), key=lambda p: (p["name"], p["version"])):
        directory = os.path.dirname(pkg["manifest_path"])
        files = license_files(directory)
        if pkg.get("license_file") and os.path.isfile(os.path.join(directory, pkg["license_file"])):
            files.append(os.path.join(directory, pkg["license_file"]))
        if not files and pkg["id"] in members:
            files = license_files(root)  # workspace crates share the repository's licence unless they provide one
        if not files or not any(read(f) for f in files):
            # Like Kiln's own crates: a crate published without a licence file gets the standard text of the licence it
            # declares (the renderer marks it as such). Refused only when there is neither a file nor a known licence.
            if not spdx_texts(pkg.get("license")):
                raise RuntimeError(f"notices: Enshwick dependency {pkg['name']} has no licence text in {directory} "
                                   f"and no standard text for its licence {pkg.get('license')!r}")
            files = []
        entries.append((pkg["name"], pkg["version"], pkg.get("license") or "see the licence file", pkg.get("repository") or "",
                        [(os.path.basename(f), read(f)) for f in sorted(set(files))]))
    return entries


def tree_entries(items):
    """items: (name, version, license, url, [paths])"""
    return [(n, v, l, u, [(os.path.basename(p), read(p)) for p in ps if os.path.isfile(p)]) for n, v, l, u, ps in items]


def appimage_libs(root):
    libs = sorted(set(os.path.realpath(p) for p in glob.glob(os.path.join(root, "usr", "lib", "**", "*.so*"), recursive=True)
                      if os.path.isfile(p)))
    owners = {}
    system = {}  # basename -> path under /usr/lib (one walk, not one search per library)
    for d, _, files in os.walk("/usr/lib"):
        for n in files:
            system.setdefault(n, os.path.join(d, n))
    for lib in libs:
        base = os.path.basename(lib)
        sys_path = system.get(base)
        pkg = None
        if sys_path:
            # dpkg: Ubuntu 22.04's packages may list a file under /lib (merged /usr), so both spellings are asked
            for cmd in (["pacman", "-Qqo", sys_path], ["dpkg", "-S", sys_path], ["dpkg", "-S", re.sub(r"^/usr/lib/", "/lib/", sys_path)]):
                try:
                    out = subprocess.check_output(cmd, stderr=subprocess.DEVNULL, text=True).strip()
                    # Keep the multiarch qualifier for dpkg-query (libfoo:amd64: /path).
                    pkg = out.splitlines()[0].rsplit(": ", 1)[0].strip() if cmd[0] == "dpkg" else out.splitlines()[0]
                    break
                except (OSError, subprocess.CalledProcessError):
                    continue
        owners.setdefault(pkg or "(unknown package)", []).append(base)
    entries = []
    for pkg, files in sorted(owners.items()):
        ver, lic, url, texts = "", "", "", []
        if not pkg.startswith("("):
            try:
                info = subprocess.check_output(["pacman", "-Qi", pkg], stderr=subprocess.DEVNULL, text=True)
                f = dict((l.split(":", 1)[0].strip(), l.split(":", 1)[1].strip()) for l in info.splitlines() if ":" in l)
                ver, lic, url = f.get("Version", ""), f.get("Licenses", ""), f.get("URL", "")
            except (OSError, subprocess.CalledProcessError):
                try:  # dpkg (the release build container): no licence field; the texts are /usr/share/doc/<pkg>/copyright
                    out = subprocess.check_output(["dpkg-query", "-W", "-f", "${Version}\t${Homepage}", pkg], stderr=subprocess.DEVNULL, text=True)
                    ver, url = (out.split("\t", 1) + [""])[:2]
                except (OSError, subprocess.CalledProcessError):
                    pass
            for d in (f"/usr/share/licenses/{pkg}", f"/usr/share/doc/{pkg.split(':')[0]}"):
                for p in license_files(d):
                    texts.append((os.path.basename(p), read(p)))
            for spdx in re.split(r"[ ,()]+", lic):
                p = f"{SPDX}/{spdx}.txt"
                if spdx and os.path.isfile(p) and len(texts) < 6:
                    texts.append((f"{spdx}.txt", read(p)))
        entries.append((pkg, ver, lic, url, [("files", "Bundled: " + ", ".join(files))] + texts))
    return entries


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--src", required=True)
    ap.add_argument("--out", required=True)
    ap.add_argument("--version", default="")
    ap.add_argument("--dotnet-root")
    ap.add_argument("--python-root", help="the unpacked embeddable Python the Windows launcher ships (tools/package/fetch-python.sh)")
    ap.add_argument("--appimage-root")
    ap.add_argument("--append-appimage", action="store_true", help="append only the bundled system libraries to existing host notices")
    ap.add_argument("--nuget-assets", action="append", default=[])
    ap.add_argument("--enshwick-src", help="Enshwick's pinned checkout (build-runtime.sh), when the runtime ships its loader")
    a = ap.parse_args()
    if a.append_appimage:
        if not a.appimage_root or not os.path.isfile(a.out):
            ap.error("--append-appimage needs --appimage-root and an existing --out")
        n = Notices()
        n.add("System libraries bundled in the Linux AppImage", appimage_libs(a.appimage_root))
        with open(a.out, "a", encoding="utf-8") as f:
            f.write("\n" + n.render(""))
        print(f"notices: appended AppImage libraries to {a.out}")
        return
    src = os.path.abspath(a.src)
    n = Notices()
    n.add("Rust crates (the launcher, kilnctl and the kiln CLI; Linux and Windows)", cargo_crates(src))
    n.add("Shroudlink server plugin and its Rust dependencies (Windows)", shroudlink_crates(src))
    n.add("ShroudForge runtime Rust dependencies (Windows)", sf_crates(src))
    sf_ui = os.path.join(src, "third_party", "shroudforge", "modules", "modloader", "ui")
    if os.path.isdir(os.path.join(sf_ui, "node_modules")):
        n.add("ShroudForge embedded UI dependencies", npm_closure(sf_ui))
    if os.path.isdir(os.path.join(src, "launcher", "node_modules")):
        n.add("npm packages (the launcher's user interface)", npm_closure(os.path.join(src, "launcher")))
    if os.path.isdir(os.path.join(src, "tools", "vscode", "node_modules")):
        n.add("npm packages (the VS Code extension)", npm_closure(os.path.join(src, "tools", "vscode")))
    n.add("NuGet packages (referenced by the Kiln SDK and the runtime's .NET projects)", nuget_entries(a.nuget_assets))
    tp = os.path.join(src, "native", "third_party")
    n.add("Vendored code (native/third_party, compiled into Kiln's DLLs and into the cook tools' sound helper)", tree_entries(
        [(d, "", "", "", sorted(license_files(os.path.join(tp, d)))) for d in sorted(os.listdir(tp)) if os.path.isdir(os.path.join(tp, d))]))
    fonts = os.path.join(src, "launcher", "src", "assets", "fonts")
    n.add("Fonts (the launcher)", tree_entries(
        [(os.path.basename(p)[:-8], "", "OFL-1.1", "https://github.com/google/fonts", [p]) for p in sorted(glob.glob(os.path.join(fonts, "*-OFL.txt")))]))
    lic = os.path.join(src, "licenses")
    n.add("Credited projects (CREDITS.md; netcoredbg ships in the VS Code extension)", tree_entries(
        [(os.path.basename(p).rsplit(".", 1)[0], "", "", "", [p]) for p in sorted(glob.glob(os.path.join(lic, "*")))]))
    n.add("Kiln's interpreter for ShroudForge mods (kiln-sfi.dll, component sfi; MIT) and its Rust dependencies (Windows)", sfi_crates(src))
    if glob.glob(os.path.join(src, "gpl", "*", "Cargo.toml")):
        n.add("GPL plugins (separate programs under GPL-3.0-or-later, source in gpl/: kiln-eml runs EML mods)", gpl_plugins(src))
    if a.enshwick_src:
        n.add("Enshwick's loader (MIT, built from its pinned tag; kiln-enshwick runs it) and its Rust dependencies (Windows)",
              enshwick_entries(os.path.abspath(a.enshwick_src)))
    if a.dotnet_root:
        n.add(".NET runtime (kiln/dotnet in the runtime)", tree_entries(
            [(".NET runtime", "", "MIT", "https://github.com/dotnet/runtime",
              [os.path.join(a.dotnet_root, "LICENSE.txt"), os.path.join(a.dotnet_root, "ThirdPartyNotices.txt")])]))
    if a.python_root:
        n.add("Python (python/ in the Windows launcher: runs the cook tools; python.org's embeddable package, unchanged)", tree_entries(
            [("Python", "", "PSF-2.0", "https://www.python.org", [os.path.join(a.python_root, "LICENSE.txt")])]))
    if a.appimage_root:
        n.add("System libraries bundled into the Linux AppImage (from the build machine's packages; LGPL libraries can be "
              "replaced: extract the AppImage with --appimage-extract and swap the .so files in usr/lib)", appimage_libs(a.appimage_root))
    n.add("Installer", [("NSIS (Nullsoft Scriptable Install System)", "", "zlib/libpng; parts bzip2", "https://nsis.sourceforge.io",
                         [("note", "The Windows setup program is built with NSIS through Tauri's bundler.")])])
    header = f"""Kiln {a.version} third-party notices

Kiln is MIT licensed (LICENSE). It includes or is built with the third-party software below, each under its own
licence. A licence text shared by several packages is printed once, at its first use, and referred to by its [id]
after that. CREDITS.md says what each credited project is used for."""
    text = n.render(header)
    os.makedirs(os.path.dirname(os.path.abspath(a.out)), exist_ok=True)
    with open(a.out, "w", encoding="utf-8") as f:
        f.write(text)
    counts = ", ".join(f"{len(e)} {t.split(' (')[0]}" for t, e in n.sections if e)
    print(f"notices: {a.out}: {counts}; {len(n.texts)} licence texts")


if __name__ == "__main__":
    main()
