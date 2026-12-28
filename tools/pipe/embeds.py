# SPDX-License-Identifier: MIT
"""Finds inputs that an entry forgot: a file that the code it compiles or tests names, and its `src` does not.

embeds.py FOLDER     exit 0: every entry has them; 1: the findings

Rust: include_str! and include_bytes! read a file while the crate is compiled. An entry with cargo that has the source file needs that file too,
or it is BROKEN the first time it runs, which for a release check is the release. EXCEPT holds what an entry has and does not compile.
.NET: a test that names a path of the repository in one string ("runtime/locales") reads it when it runs; its entry needs a file of it.
"""
import json
import os
import re
import sys
import tomllib

sys.path.insert(0, os.path.dirname(os.path.realpath(__file__)))
import complete  # noqa: E402
import graph  # noqa: E402
from formats import PipeError  # noqa: E402

RUST = re.compile(r'\binclude_(?:str|bytes)!\s*\(\s*(?:(concat!)\s*\(\s*env!\s*\(\s*"CARGO_MANIFEST_DIR"\s*\)\s*,\s*)?"([^"\n]+)"')
STRING = re.compile(r'(?<!\\)"([A-Za-z0-9_.][A-Za-z0-9_./-]*/[A-Za-z0-9_./-]+)"')
COMMENT = re.compile(r"^\s*//")
CARGO = {"cargo", "linux-build"}   # in `needs` or `cache`
SUBMODULE = "third_party/shroudforge.commit"
# entry or step -> {folder of sources, or the named file: why nothing there is compiled or read}
EXCEPT = {
    "one-library": {"": "asks cargo for its answer (cargo tree, cargo metadata) and compiles nothing"},
    "rust-sfi": {"crates/kiln-": "builds the workspace of crates/sfi alone", "gpl/": "builds the workspace of crates/sfi alone"},
    "crates-alone": {"crates/kiln-manage/src/doctor/": "cargo check --lib compiles no tests", "crates/sfi/": "neither crate uses sfi-core",
                     "launcher/": "has the launcher for the workspace's sake"},
    "relay-reports": {"crates/sfi/": "kiln-manage does not use sfi-core", "launcher/": "has the launcher for the workspace's sake"},
    "check-nexus-off-launcher": {"crates/kiln-manage/src/doctor/": "the launcher's tests compile kiln-manage without its own tests"},
    "managed-long/Kiln.Sdk.Tests": {"managed/services/Kiln.Blocks/Kiln.Blocks.csproj": "the end of a name it compares"},
    "managed-tests/Kiln.CreatureControl.Tests": {"native/core/abi/services/kiln_creature_control.h": "a name in the manifest, which is what it reads"},
}


def lines(text):
    """(number, line) of what is no comment."""
    return [(n, line) for n, line in enumerate(text.splitlines(), 1) if not COMMENT.match(line)]


def embedded(repo, path):
    """[(file, line)] that a Rust file reads while it is compiled. What is not in the repository is made by a build."""
    out, text = [], repo.text(path)
    if "include_" not in text:
        return out
    for m in RUST.finditer(text):
        start = text.rfind("\n", 0, m.start()) + 1
        if COMMENT.match(text[start:m.start() + 1]):
            continue
        base = os.path.dirname(path)
        while m[1] and base and f"{base}/Cargo.toml" not in repo.files.known:
            base = os.path.dirname(base)
        file = os.path.normpath(os.path.join(base, m[2].lstrip("/") if m[1] else m[2]))
        if file in repo.files.known:
            out.append((file, text.count("\n", 0, m.start()) + 1))
    return out


def findings(folder):
    repo = complete.Repo(folder)
    d = complete.declared(repo)
    modes = {p: "100755" if os.access(f"{folder}/{p}", os.X_OK) else "100644" for p in repo.files.paths}
    modes.setdefault(SUBMODULE, "100644")
    steps = graph.expand(d, modes, {name: [] for name in d.inputs}, repo.text).steps.values()
    rust = {p: e for p in repo.files.paths if p.endswith(".rs") and not complete.VENDORED.search(p) for e in [embedded(repo, p)] if e}
    missing, used, seen = {}, set(), set()

    def excused(name, path):
        rows = [f for f in EXCEPT.get(name, ()) if path.startswith(f)]
        used.update((name, f) for f in rows)
        return rows

    for s in steps:
        if (s.entry, s.src) in seen or not CARGO & {*s.needs, *s.cache}:
            continue
        seen.add((s.entry, s.src))
        have = set(s.src)
        for path in rust:
            if path not in have:
                continue
            for file, line in rust[path]:
                if file in have:
                    continue
                if not excused(s.entry, path):
                    missing.setdefault((s.where, s.entry, file), f"{path}:{line} is compiled with it")
    folders = {p[:i] for p in repo.files.paths for i, c in enumerate(p) if c == "/"}
    for s in steps:
        name_of = s.name.partition("@")[0]   # without the shard
        project = next((a for a in s.run if a.endswith("Tests")), "")
        home = next((p.rpartition("/")[0] for p in repo.files.paths if project and p.endswith(f"/{project}.csproj")), "")
        if not home or (s.entry, home) in seen:
            continue
        seen.add((s.entry, home))
        have = {*s.src}
        roots = {p[:i] for p in have for i, c in enumerate(p) if c == "/"}
        for path in repo.files.paths:
            if path.startswith(home + "/") and path.endswith(".cs") and "/Generated/" not in path:
                for n, line in lines(repo.text(path)):
                    for m in STRING.finditer(line):
                        name = m[1].rstrip("/")
                        if ((name in repo.files.known and name not in have) or (name in folders and name not in roots)) and not excused(name_of, name):
                            missing.setdefault((s.where, name_of, name), f"{path}:{n} names it")
    bad = [(where, f"[{entry}] does not name {file} in its src: {why}") for (where, entry, file), why in missing.items()]
    bad += [("tools/pipe/embeds.py", f"EXCEPT: {entry} needs no exception for {start or 'everything'} any more: remove the line")
            for entry, rows in EXCEPT.items() for start in rows if (entry, start) not in used]
    return bad, sum(map(len, rust.values()))


def main(argv):
    if len(argv) != 2:
        print("usage: embeds.py FOLDER", file=sys.stderr)
        return 2
    try:
        bad, count = findings(argv[1])
    except (PipeError, tomllib.TOMLDecodeError) as e:
        bad, count = [("pipeline", str(e))], 0
    for path, text in bad:
        print(f"{path}: {text}")
    print(f"{count} embedded files looked at; {len(bad)} findings")
    if os.environ.get("PIPE_REPORT"):
        with open(os.environ["PIPE_REPORT"], "w", encoding="utf-8") as f:
            json.dump({"findings": [{"file": p, "message": t} for p, t in bad[:200]]}, f)
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
