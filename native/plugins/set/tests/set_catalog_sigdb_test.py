#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""SET's rule catalog targets as sigdb names (since 0.2.0-dev.32.16), against explicit static executable copies.

    python3 -I native/plugins/set/tests/set_catalog_sigdb_test.py --exe <enshrouded.exe> --exe <enshrouded_server.exe> ...

Never runs the game. Per exe:
  - every catalog entry finds the same function and the same anchors as the patterns and anchor bytes contracts.cpp
    compiled in until 0.2.0-dev.32.13 (HISTORICAL below, checked here byte by byte the old way: one .text match, each
    anchor's bytes at its exact offset), so each entry checks out or fails exactly as before, on every build;
  - set/* are no input of any sigdb feature: losing one changes no feature (contracts.cpp then turns off that entry
    alone, with "Pattern: ..." or "Anchor N differs": tests/rules_review_test.cpp);
  - contracts.cpp compiles in no pattern and no anchor bytes, only the names and the anchors' offsets and sizes (each
    anchor's live code is checked through kiln.hooks code_state: the exe file's bytes, as SET compared live memory with
    its anchor bytes); set.json holds the old patterns and anchor bytes, unchanged.
"""
import argparse
import copy
import json
import re
import sys
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools/sigport"))
from peimg import Image  # noqa: E402
from sides import merged  # noqa: E402
from sigdb_check import Resolver, parse  # noqa: E402

# contracts.cpp's catalog: name -> (pattern, [(accepted anchor offsets, anchor bytes)])
HISTORICAL = {
    "combat_xp": (
        "4C 8B 54 24 28 0F 28 E2 4D 8B 42 20 4D 85 C0 75 03 33 C0 C3 80 7A 04 00 74 04 8B 02 EB 02 "
        "8B C1 F3 0F 10 1D ?? ?? ?? ?? 0F 57 C9 F3 41 0F 10 90 A4 00 00 00",
        [((0x14,), "80 7A 04 00"), ((0x1A,), "8B 02"), ((0xEC,), "C3 CC")]),
    "hit": (
        "4C 89 44 24 18 48 89 54 24 10 55 57 41 54 41 55 41 56 41 57 48 8D AC 24 ?? ?? ?? ?? 48 81 "
        "EC ?? ?? ?? ?? 49 8B 38 4C 8B E1 49 8B 48 38 4D 8B E9 48 89 7C 24 ?? 4D 8B F8 4C 8B F2 E8 "
        "?? ?? ?? ?? 84 C0 75",
        [((0x3E7,), "41 8B B5 BC 00 00 00"), ((0x861,), "BA E0 57 0D CC 41 B8 F8 00 00 00"),
         ((0x94F, 0x97F), "89 B3 BC 00 00 00")]),
}
# the sigdb names contracts.cpp asks for: entry -> (function, [anchor names in the entry's anchor order])
NAMES = {
    "combat_xp": ("set/CombatXp", ["set/CombatXp.is_set", "set/CombatXp.level", "set/CombatXp.ret"]),
    "hit": ("set/Hit", ["set/Hit.health_read", "set/Hit.event_post", "set/Hit.health_copy"]),
}
# what the check gives on each build Kiln has a record of: the function's RVA and whether every anchor held.
# Builds 27054636+ / 27054986+ unrolled the HitEvent copy with movups, shifting mov [rbx+0xbc],esi by +0x30 to +0x97F.
WANT = {
    "client-26430625": {"combat_xp": (0xE90130, True), "hit": (0x3EFD10, True)},
    "client-27054636": {"combat_xp": (0xEAFB10, True), "hit": (0x3F4E50, True)},
    "client-27063612": {"combat_xp": (0xEB05F0, True), "hit": (0x3F4E50, True)},
    "client-27093864": {"combat_xp": (0xEB0C80, True), "hit": (0x3F4F80, True)},
    "server-26430253": {"combat_xp": (0x937270, True), "hit": (0x190FB0, True)},
    "server-27054986": {"combat_xp": (0x948570, True), "hit": (0x194190, True)},
    "server-27094742": {"combat_xp": (0x948B00, True), "hit": (0x194190, True)},
    "client-27234833": {"combat_xp": (0xEB0FB0, True), "hit": (0x3F50E0, True)},
    "server-27235125": {"combat_xp": (0x948990, True), "hit": (0x194180, True)},
    "client-27410447": {"combat_xp": (0xEB1080, True), "hit": (0x3F50E0, True)},
    "server-27410843": {"combat_xp": (0x948B70, True), "hit": (0x1941D0, True)},
}


def historical(image, pattern, anchors):
    """contracts.cpp's check: (function RVA or None, [anchor held]) from one unique .text match."""
    rx = parse(pattern)[0]
    hits = [m.start() for m in rx.finditer(image.text)]
    if len(hits) != 1:
        return None, []
    fn = image.text_va + hits[0]
    held = []
    for offsets, text in anchors:
        n = len(text.split())
        arx = parse(text)[0]
        held.append(any(bool(arx.fullmatch(bytes(image.img[fn + off:fn + off + n]))) for off in offsets))
    return fn, held


def static_source():
    src = (ROOT / "native/plugins/set/src/contracts.cpp").read_text(encoding="utf-8")
    code = re.sub(r"//[^\n]*", "", src)
    # no byte pattern: four or more hex bytes in a row, or ?? wildcards, in any string literal
    for lit in re.findall(r'"([^"\n]*)"', code):
        assert not re.search(r"(?:\b[0-9A-Fa-f]{2}\b[ ]+){3}\b[0-9A-Fa-f]{2}\b|\?\?", lit), f"contracts.cpp compiles in bytes: {lit!r}"
    sigdb = json.loads((ROOT / "sigdb/symbols/server.d/set.json").read_text(encoding="utf-8"))["symbols"]
    for entry, (fn, anchors) in NAMES.items():
        assert f'"{fn}"' in code, f"contracts.cpp: {entry} does not name {fn}"
        for (offsets, text), a in zip(HISTORICAL[entry][1], anchors):
            # {offset, size, symbol[, altOffset]}: the anchor's accepted offsets and live-byte width
            m = re.search(
                r'\{\s*(0x[0-9A-Fa-f]+)\s*,\s*(\d+)\s*,\s*"' + re.escape(a) + r'"(?:\s*,\s*(0x[0-9A-Fa-f]+))?\s*\}',
                code,
            )
            assert m, f"contracts.cpp: {entry} does not name its anchor {a} with its offset and size"
            got_offsets = (int(m.group(1), 16),) + ((int(m.group(3), 16),) if m.group(3) else ())
            assert (got_offsets, int(m.group(2))) == (offsets, len(text.split())), f"{a}: {m.groups()} != {offsets}, {text}"
            assert sigdb[a]["find"][0]["pattern"] == text, f"set.json {a} is not the old anchor bytes {text}"
        assert sigdb[fn]["find"][0]["pattern"] == HISTORICAL[entry][0], f"set.json {fn} is not the old pattern"
    return 1


def main():
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--exe", type=Path, action="append", required=True)
    args = ap.parse_args()
    checks = static_source()
    for exe in args.exe:
        build = exe.parent.name
        side = "server" if "server" in exe.name else "client"
        doc = merged(ROOT / f"sigdb/symbols/{side}.json")
        image = Image(exe)
        full = Resolver(image, doc)
        syms, consts, feats = full.run()
        names = {n for fn, anchors in NAMES.values() for n in [fn, *anchors]}
        assert names == {n for n in doc["symbols"] if n.startswith("set/")}, f"{build}: set/* names differ from NAMES"
        for entry, (pattern, anchors) in HISTORICAL.items():
            old_fn, old_held = historical(image, pattern, anchors)
            if build in WANT:
                assert (old_fn, all(old_held)) == WANT[build][entry], f"{build}: {entry}: the old check gives {old_fn}, {old_held}"
            fn_name, anchor_names = NAMES[entry]
            got = syms.get(fn_name, {})
            new_fn = got["rva"] if got.get("ok") else None
            assert new_fn == old_fn, f"{build}: {entry}: sigdb {fn_name} {got} != the old pattern's {old_fn}"
            for (offsets, _), name, held in zip(anchors, anchor_names, old_held):
                a = syms.get(name, {})
                at_offset = bool(a.get("ok")) and any(a["rva"] == new_fn + off for off in offsets)
                assert at_offset == held, f"{build}: {entry}: {name} {a} at {offsets}: {at_offset}, expected {held}"
                checks += 1
            checks += 1
        # no feature reads a set/* name: losing each one changes no feature
        for name in sorted(names):
            for feature, f in doc["features"].items():
                assert name not in f.get("symbols", []), f"{feature} lists {name}: SET's names are no feature input"

        def layered(lost=None):
            """Every feature with the set/* layer resolved again (one name lost), the rest of the exe as resolved."""
            changed = copy.deepcopy(doc)
            if lost:
                changed["symbols"][lost]["find"] = [{"pattern": "DE AD BE EF 11 22 33 44 55 66 77 88"}]
            again = Resolver(image, changed)
            for n, r in syms.items():  # no whole-exe rescans for the unchanged names
                if not n.startswith("set/"):
                    again.symbols[n], again.state[n] = r, 2
            # the captures as the full resolution counted them (set/* capture nothing)
            again.const_votes = copy.deepcopy(full.const_votes)
            again.sym_votes = copy.deepcopy(full.sym_votes)
            return again.run()[2]

        assert layered() == feats, f"{build}: the layered baseline differs from the full resolution"
        for name in sorted(names):
            moved = {n for n, on in layered(name).items() if on != feats.get(n)}
            assert not moved, f"{build}: losing {name} changed {sorted(moved)}"
            checks += 1
        print(f"PASS {build}: SET's catalog finds what its compiled-in patterns found; no feature reads set/*", flush=True)
    print(f"set catalog sigdb: {checks} checks passed across {len(args.exe)} static exes")


if __name__ == "__main__":
    main()
