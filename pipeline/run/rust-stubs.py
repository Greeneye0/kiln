#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Empty files in the place of sources that a step has not got, so that cargo can work with the manifests alone.

    rust-stubs.py write           for each package of Kiln that a manifest here names: its library, programs, build script and named
                                  tests, each only if the file is not there. An empty main() in a program and a build script,
                                  nothing in a library
    rust-stubs.py only [FILE...]  the same for these files and the named tests. Any other source that is not there is an error: a
                                  forgotten build script would otherwise be a program without its icon, and nobody would hear of it
    rust-stubs.py names           the names of Kiln's packages, one a line
    rust-stubs.py left FOLDER [PACKAGE...]
                                  an error if cargo's folder holds a file of these packages (of Kiln's, without one). What cargo made
                                  of an empty file must not stay: the real file is older, so cargo would take the empty program for it
    rust-stubs.py compiled LOG [PACKAGE=TIMES...]
                                  the step's report: how often cargo compiled each package of Kiln. With PACKAGE=TIMES an error if it was
                                  another number of times (`+`: at least once): a program that was not compiled here is an old one

Run in the folder of the workspace's Cargo.toml. Kiln's packages are the workspace's members and what they name by a path."""
import collections
import json
import os
import re
import sys
import tomllib


def packages(root="."):
    """[(folder, manifest)], the members first, then what they and the others name by a path."""
    with open(f"{root}/Cargo.toml", "rb") as f:
        todo = [os.path.normpath(f"{root}/{m}") for m in tomllib.load(f)["workspace"]["members"]]
    found = {}
    while todo:
        folder = todo.pop(0)
        if folder in found:
            continue
        with open(f"{folder}/Cargo.toml", "rb") as f:
            found[folder] = manifest = tomllib.load(f)
        for table in (manifest, *manifest.get("target", {}).values()):
            for kind in ("dependencies", "build-dependencies", "dev-dependencies"):
                todo += [os.path.normpath(f"{folder}/{d['path']}") for d in table.get(kind, {}).values() if isinstance(d, dict) and "path" in d]
    return list(found.items())


def tests(manifest):
    """The tests, examples and benches that a manifest names: never compiled here, but cargo asks for each of their files."""
    return {b.get("path", f"{folder}/{b['name']}.rs"): "fn main() {}\n"
            for kind, folder in (("test", "tests"), ("example", "examples"), ("bench", "benches")) for b in manifest.get(kind, ())}


def wanted(manifest):
    """{path in the package's folder: text}: what cargo compiles of it in a plain build."""
    out, package = {}, manifest["package"]
    if "lib" in manifest or package.get("autolib", True):
        out[manifest.get("lib", {}).get("path", "src/lib.rs")] = ""
    for b in manifest.get("bin", ()):
        out[b.get("path", "src/main.rs")] = "fn main() {}\n"
    # A build script without crates of its own changes nothing for the crates of others: it may stay away
    if manifest.get("build-dependencies") or isinstance(package.get("build"), str):
        out[package.get("build", "build.rs")] = "fn main() {}\n"
    return out


def write(root=".", only=None):
    """Writes the empty files, returns their paths. only: these alone, and the tests; a SystemExit names what else is not there."""
    made, missing = [], []
    for folder, manifest in packages(root):
        for path, text in {**tests(manifest), **wanted(manifest)}.items():
            file = os.path.normpath(f"{folder}/{path}")
            if os.path.lexists(file):
                continue
            if only is not None and path not in tests(manifest) and os.path.relpath(file, root) not in only:
                missing.append(os.path.relpath(file, root))
                continue
            os.makedirs(os.path.dirname(file), exist_ok=True)
            with open(file, "w", encoding="ascii") as f:
                f.write(text)
            made.append(file)
    if missing:
        sys.exit(f"rust-stubs: not among the sources of this step: {', '.join(missing)}")
    return made


def left(folder, only=(), root="."):
    """The files below cargo's folder that belong to these packages, by the names of both of cargo's layouts: deps/libNAME-HASH.rlib,
    .fingerprint/NAME-HASH/ up to 1.99, build/NAME/HASH/ since 1.100, and NAME itself beside them. Empty folders do not count."""
    names = set()
    for _, m in packages(root):
        name = m["package"]["name"]
        if not only or name in only:
            names |= {name, m.get("lib", {}).get("name", name), *(b["name"] for b in m.get("bin", ()))}
    if unknown := set(only) - names:
        sys.exit(f"rust-stubs: no package of Kiln: {', '.join(sorted(unknown))}")
    one = "|".join(re.escape(n.replace("-", "_")).replace("_", "[-_]") for n in sorted(names))
    theirs = re.compile(rf"(?:lib)?(?:{one})(?:-[0-9a-f]{{16}})?(?:\.[\w.]+)?")
    paths = (os.path.relpath(f"{d}/{f}", folder) for d, _, files in os.walk(folder) for f in files)
    return sorted(p for p in paths if any(theirs.fullmatch(part) for part in p.split("/")))


def compiled(log, must=(), root="."):
    """(the step's report, what is wrong, what is only slow) of cargo's own lines."""
    every = collections.Counter(re.findall(r"(?m)^ *Compiling (\S+) v", log))
    ours = {n: every.pop(n, 0) for n in sorted(m["package"]["name"] for _, m in packages(root))}
    wrong, slow = [], [f"{n} was compiled {k} times" for n, k in ours.items() if k > 2]
    must = dict(m.split("=") for m in must)
    for name, times in must.items():
        if name not in ours:
            sys.exit(f"rust-stubs: no package of Kiln: {name}")
        if (ours[name] < 1) if times == "+" else ours[name] != int(times):
            wrong.append(f"{name} was compiled {ours[name]} times here, not {'once or more' if times == '+' else times}")
    if must:
        slow += [f"{n} was compiled again, an earlier step has it" for n, k in ours.items() if k and n not in must]
        slow += [f"{sum(every.values())} crates of others were compiled again, rust-deps has them"] if every else []
    return {"facts": {"compiled": {"ours": {n: k for n, k in ours.items() if k}, "others": sum(every.values())}}}, wrong, slow


if __name__ == "__main__":
    if sys.argv[1:] == ["write"]:
        print("empty in place of a source:", *write())
    elif sys.argv[1:2] == ["only"]:
        print("empty in place of a source:", *write(only=sys.argv[2:]))
    elif sys.argv[1:] == ["names"]:
        print(*(m["package"]["name"] for _, m in packages()), sep="\n")
    elif sys.argv[1:2] == ["left"] and len(sys.argv) > 2:
        if found := left(sys.argv[2], sys.argv[3:]):
            sys.exit("rust-stubs: something of ours is left in cargo's folder:\n" + "\n".join(found[:20]))
    elif sys.argv[1:2] == ["compiled"] and len(sys.argv) > 2:
        with open(sys.argv[2], encoding="utf-8", errors="replace") as f:
            report, wrong, slow = compiled(f.read(), sys.argv[3:])
        print(json.dumps(report))
        for line in slow:
            print(f"rust: SLOW, not wrong: {line}", file=sys.stderr)
        if wrong:
            sys.exit(f"rust: {'; '.join(wrong)}: the programs of this step would not be new ones")
    else:
        sys.exit(__doc__)
