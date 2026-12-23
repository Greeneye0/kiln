#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""names.json: Kiln's own names, the only ones the launcher's usage counts ever send (launcher/src-tauri/usage/names.json;
docs/kiln/launcher/app.md, "What the launcher sends": hooks, game functions and registries; the events and API areas are
listed for the wider message, which is off: WIDER in crates/kiln-manage/src/usage_counts/mod.rs).

  python3 -I tools/launcher/usage_names.py [--tree DIR] [--out FILE]   write it
  python3 -I tools/launcher/usage_names.py --check                     exit 1 when the committed file is stale

Read: sigdb/symbols and schema/registry (hooks, game functions, registries) and the public API records in managed/
(events, API areas). No mod is ever read, and the names Kiln keeps for another project's loader or mod
(emf/, set/, shroudlink/) are left out. Same sources, same bytes. The receiving site holds a copy of the file and counts
only the names it knows, so it is handed over with each release.
Tests: python3 -I tools/launcher/test_usage_names.py
"""
import argparse
import json
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tools" / "docs-site"))
from api_index import Tree, parse_api_line  # noqa: E402

OUT = "launcher/src-tauri/usage/names.json"
OTHERS = ("emf", "set", "shroudlink")  # names Kiln keeps for another project's loader or mod
INTERFACE = re.compile(r"I[A-Z]")

def load(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def functions(root):
    """The game functions Kiln names, without those it keeps for another project."""
    return [e for e in load(root / "schema" / "registry" / "gameFunctions.json")["entries"]
            if e["id"].split(".")[0] not in OTHERS and str(e.get("symbol", "")).split("/")[0] not in OTHERS]


def hooks(root):
    """Every name a hook can be reported by: sigdb's symbols, typed descriptors and sites, and the game functions'
    symbols."""
    names = {e["symbol"] for e in functions(root) if e.get("symbol")}
    for f in (root / "sigdb" / "symbols").rglob("*.json"):
        doc = load(f)
        for section in ("symbols", "sigs", "sites"):
            names.update(doc.get(section, {}))
    return {n for n in names if not n.startswith("@") and n.split("/")[0] not in OTHERS}


def game_functions(root):
    return {e["id"] for e in functions(root)}


def registries(root):
    reg = root / "schema" / "registry"
    return set(load(reg / "ids.lock.json")["registries"]) | {load(f)["registry"] for f in (reg / "kiln").glob("*.json")}


def events_and_areas(root):
    """The public types of Kiln's assemblies named ...Event (interfaces apart), and the assemblies' names."""
    tree = Tree(root)
    projects = tree.projects()
    events = set()
    for _, folder in projects:
        for line, _ in tree.record(folder):
            entry = parse_api_line(line)
            if entry.kind == "type":
                name = entry.type_text.split("<")[0]
                last = name.rsplit(".", 1)[-1]
                if last.endswith("Event") and not INTERFACE.match(last):
                    events.add(name)
    return events, {asm for asm, _ in projects}


def generate(root):
    root = Path(root)
    events, areas = events_and_areas(root)
    doc = {"v": 1, "hooks": sorted(hooks(root)), "gameFunctions": sorted(game_functions(root)),
           "registries": sorted(registries(root)), "events": sorted(events), "api": sorted(areas)}
    return json.dumps(doc, indent=0) + "\n"


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("--tree", default=ROOT, type=Path)
    ap.add_argument("--out", type=Path)
    ap.add_argument("--check", action="store_true")
    a = ap.parse_args(argv)
    out = a.out or Path(a.tree) / OUT
    want = generate(a.tree)
    if not a.check:
        out.parent.mkdir(parents=True, exist_ok=True)
        out.write_text(want, encoding="utf-8", newline="\n")
        return 0
    have = out.read_text(encoding="utf-8") if out.is_file() else ""
    if have == want:
        return 0
    old, new = (set(have.splitlines()), set(want.splitlines()))
    print(f"{out} is stale: python3 -I tools/launcher/usage_names.py")
    for sign, lines in (("+", new - old), ("-", old - new)):
        for line in sorted(lines)[:20]:
            print(f"  {sign} {line.rstrip(',')}")
    return 1


if __name__ == "__main__":
    sys.exit(main())
