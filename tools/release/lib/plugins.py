#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The plugins a Kiln runtime must hold, and a check that a runtime holds them all (no silent omissions).

Kiln is the universal loader: every compatibility plugin ships in every release, installed by default on both sides.
The expected list comes from the source tree, so a new plugin is expected as soon as it exists:

  - kiln/plugins/kiln-<p>.dll for each native/plugins/<p>/CMakeLists.txt (component core; kiln-emf: emf; kiln-greeneye:
    greeneye, a default part players may leave out because some antivirus tools flag it), unless
    that CMakeLists.txt says "Builds no plugin" (native/plugins/compat: the plugins' shared code and host tests);
  - EMF's Lua host, manifest, source pointer and licenses (component emf, kiln/plugins/emf-lua/);
  - kiln/plugins/<name>.dll for each GPL plugin gpl/<name>/Cargo.toml (component eml for kiln-eml);
  - ShroudForge's runtime kiln/plugins/shroudforge/{shroudforge-runtime,kfc-runtime}.dll (component shroudforge),
    whenever its adapter is in the tree (an uninitialized submodule is an error, never an opt-out);
  - Enshwick's loader kiln/plugins/enshwick/enshwick.dll, its LICENSE.txt and enshwick.tag (component enshwick), which
    kiln-enshwick runs when the game has no copy of its own (needs native/plugins/enshwick).

Each must be in the runtime's manifest (kiln-runtime.json files[], or a staged component folder), non-empty, in the
expected component, and that component must be default and for both sides.

The same check holds the proxy and the core of a runtime zip to the runtime's Kiln version (0.2.0-dev.32.37):
`dinput8.dll`'s "KilnProxy/<abi> <version>" and `kiln/kiln-core.dll`'s "KilnCore/1 <version>"
(native/core/src/core_version.h) must both say the manifest's `kiln` (the bundle's `version` without its +build
metadata), so a stale core or proxy from an earlier build can never ship beside a new one (32.36's Runtime page showed
proxy 32.36 next to core 32.32; that was the last start's record, but nothing checked the files). A stage folder (no
`version` yet: kilnctl bundle create adds it) is not held to it; release.sh and checks.sh check the zip, and the server
pack and the Docker images are built from that zip's bytes (serverpack.py checks each file's sha256 against its
manifest).

  plugins.py check --src <tree> <runtime.zip | stage dir>
  plugins.py list --src <tree>
"""
import argparse
import glob
import json
import os
import re
import sys
import zipfile

MANIFEST = "kiln-runtime.json"
SIDES = ("server", "client")
# the opt-out a native/plugins/<p>/CMakeLists.txt carries when the folder is no plugin (compat: shared code + tests)
NO_PLUGIN = "Builds no plugin"
# Kiln's own plugins that are a component of their own instead of core's (tools/package/stage.sh)
OWN_PART = {"emf": "emf", "greeneye": "greeneye"}


def expected(src):
    """[(path, component)] the runtime of the tree at src must hold."""
    out = []
    for cm in sorted(glob.glob(os.path.join(src, "native", "plugins", "*", "CMakeLists.txt"))):
        p = os.path.basename(os.path.dirname(cm))
        if NO_PLUGIN in open(cm, encoding="utf-8").read():
            continue  # shared code and host tests (native/plugins/compat)
        out.append((f"kiln/plugins/kiln-{p}.dll", OWN_PART.get(p, "core")))
    if ("kiln/plugins/kiln-emf.dll", "emf") in out:
        out += [(f"kiln/plugins/emf-lua/{name}", "emf") for name in
                ("lua.dll", "mod.json", "EMF-LICENSE.txt", "Lua-LICENSE.txt", "SOURCE.txt")]
    for ws in sorted(glob.glob(os.path.join(src, "gpl", "*", "Cargo.toml"))):
        name = os.path.basename(os.path.dirname(ws))
        out.append((f"kiln/plugins/{name}.dll", "eml" if name == "kiln-eml" else name))
    if (os.path.isdir(os.path.join(src, "native", "plugins", "shroudforge"))
            or os.path.isfile(os.path.join(src, "third_party", "shroudforge", "kiln", "build.sh"))):
        out += [("kiln/plugins/shroudforge/shroudforge-runtime.dll", "shroudforge"),
                ("kiln/plugins/shroudforge/kfc-runtime.dll", "shroudforge")]
        if os.path.isfile(os.path.join(src, "tools", "prepass", "native", "CMakeLists.txt")):
            out.append(("kiln/plugins/shroudforge/kiln-prepass.exe", "shroudforge"))
    if os.path.isdir(os.path.join(src, "native", "plugins", "enshwick")):
        out += [("kiln/plugins/enshwick/enshwick.dll", "enshwick"), ("kiln/plugins/enshwick/LICENSE.txt", "enshwick"),
                ("kiln/plugins/enshwick/enshwick.tag", "enshwick")]
    # Kiln's interpreter (component sfi, MIT), and kiln-eml's archive inspector for each
    # platform the launcher and kilnctl run on (component eml, GPL-3; tools/sfi/sfi_stage.py checks the rest of them)
    if os.path.isfile(os.path.join(src, "crates", "sfi", "kiln-sfi", "Cargo.toml")):
        out.append(("kiln/plugins/kiln-sfi.dll", "sfi"))
    if os.path.isfile(os.path.join(src, "gpl", "kiln-eml", "kiln-eml", "src", "kiln_eml_inspect.rs")):
        out += [("kiln/tools/eml-inspect/linux-x86_64/kiln-eml-inspect", "eml"),
                ("kiln/tools/eml-inspect/windows-x86_64/kiln-eml-inspect.exe", "eml")]
    return out


def from_zip(path):
    """(components, {path: (component, size)}) of a runtime zip's manifest."""
    with zipfile.ZipFile(path) as z:
        m = json.loads(z.read(MANIFEST))
    return m.get("components") or {}, {f["path"]: (f.get("component"), f.get("size", 0)) for f in m.get("files") or []}


def from_stage(stage):
    """(components, {path: (component, size)}) of a stage folder (tools/package/stage.sh)."""
    with open(os.path.join(stage, MANIFEST), encoding="utf-8") as f:
        m = json.load(f)
    files = {}
    for comp in sorted(os.listdir(stage)):
        root = os.path.join(stage, comp)
        if not os.path.isdir(root):
            continue
        for d, _, names in os.walk(root):
            for n in names:
                full = os.path.join(d, n)
                files[os.path.relpath(full, root).replace(os.sep, "/")] = (comp, os.path.getsize(full))
    return m.get("components") or {}, files


PROXY = "dinput8.dll"
CORE = "kiln/kiln-core.dll"
PROXY_MARKER = re.compile(rb"KilnProxy/[0-9]+ ([0-9A-Za-z.+-]{1,64})")
CORE_MARKER = re.compile(rb"KilnCore/1 ([0-9A-Za-z.+-]{1,64})")


def manifest_version(runtime):
    """The Kiln version a runtime zip's DLLs must carry: its manifest's `kiln`, else its `version` without +build
    metadata. None for a stage folder or a manifest without `version` (not a built bundle yet)."""
    if os.path.isdir(runtime):
        return None
    with zipfile.ZipFile(runtime) as z:
        m = json.loads(z.read(MANIFEST))
    if not m.get("version"):
        return None
    return m.get("kiln") or m["version"].split("+", 1)[0]


def shroudforge_source_present(src):
    """third_party/shroudforge is initialized in the source tree (its build script is there)."""
    return os.path.isfile(os.path.join(src, "third_party", "shroudforge", "kiln", "build.sh"))


def read_file(runtime, path, files):
    """The bytes of one runtime file (a zip entry, or <stage>/<component>/<path>), None when it is not there."""
    got = files.get(path)
    if got is None:
        return None
    if os.path.isdir(runtime):
        with open(os.path.join(runtime, got[0], path), "rb") as f:
            return f.read()
    with zipfile.ZipFile(runtime) as z:
        return z.read(path)


def version_problems(version, proxy, core):
    """The proxy's and the core's markers against the runtime's version (bytes None: the file is missing)."""
    out = []
    for path, data, marker, name in ((PROXY, proxy, PROXY_MARKER, "KilnProxy"), (CORE, core, CORE_MARKER, "KilnCore/1")):
        if data is None:
            out.append(f"{path}: missing (the runtime's version {version} cannot be checked)")
            continue
        m = marker.search(data)
        if m is None:
            out.append(f"{path}: no {name} version marker (built from a tree before 0.2.0-dev.32.37?)")
        elif m.group(1).decode() != version:
            out.append(f"{path}: says {m.group(1).decode()}, the runtime is {version} (a stale file from another build)")
    return out


def problems(exp, components, files):
    out = []
    for path, comp in exp:
        got = files.get(path)
        if got is None:
            out.append(f"{path}: missing (expected in component {comp})")
            continue
        if got[0] != comp:
            out.append(f"{path}: in component {got[0]}, expected {comp}")
        if not got[1]:
            out.append(f"{path}: empty")
        c = components.get(got[0])
        if c is None:
            out.append(f"{path}: component {got[0]} is not in the manifest")
            continue
        if not c.get("default", True):
            out.append(f"{path}: component {got[0]} is not installed by default")
        missing_sides = [s for s in SIDES if s not in (c.get("sides") or [])]
        optional = [s for s in missing_sides if s in (c.get("optionalSides") or [])]
        if optional:  # offered there, never installed by itself (0.2.0-dev.32.37)
            out.append(f"{path}: component {got[0]} is only optional on {', '.join(optional)}")
        if len(optional) < len(missing_sides):
            out.append(f"{path}: component {got[0]} is not for {', '.join(s for s in missing_sides if s not in optional)}")
    return out


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="cmd", required=True)
    c = sub.add_parser("check")
    c.add_argument("--src", required=True)
    c.add_argument("runtime", help="a runtime zip or a stage folder")
    ls = sub.add_parser("list")
    ls.add_argument("--src", required=True)
    a = ap.parse_args(argv)
    exp = expected(a.src)
    if a.cmd == "list":
        for path, comp in exp:
            print(f"{comp:<12} {path}")
        return 0
    if not exp:
        print(f"plugins: no plugins expected from {a.src} (not a Kiln tree?)", file=sys.stderr)
        return 1
    components, files = from_stage(a.runtime) if os.path.isdir(a.runtime) else from_zip(a.runtime)
    bad = problems(exp, components, files)
    version = manifest_version(a.runtime)
    if version:  # every real runtime has one (stage.sh, kilnctl bundle create)
        bad += version_problems(version, read_file(a.runtime, PROXY, files), read_file(a.runtime, CORE, files))
    if any(comp == "shroudforge" for _, comp in exp) and not shroudforge_source_present(a.src):
        bad.append("ShroudForge source is missing: initialize third_party/shroudforge (git submodule update --init --recursive)")
    for p in bad:
        print(f"plugins: {p}", file=sys.stderr)
    if bad:
        print(f"plugins: FAIL: {len(bad)} problem(s) in {a.runtime}", file=sys.stderr)
        return 1
    for path, comp in exp:
        print(f"  {comp:<12} {path:<52} {files[path][1]:>10}")
    print(f"plugins: OK: all {len(exp)} expected plugin files in {a.runtime}, in default components for both sides"
          + (f"; {PROXY} and {CORE} are {version}" if version else ""))
    return 0


if __name__ == "__main__":
    sys.exit(main())
