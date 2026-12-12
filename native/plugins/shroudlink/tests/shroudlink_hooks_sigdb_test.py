#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""kiln-shroudlink's hook points as sigdb names (since 0.2.0-dev.32.16), against explicit static executable copies.

    python3 -I native/plugins/shroudlink/tests/shroudlink_hooks_sigdb_test.py --exe <enshrouded_server.exe> --exe ...

Never runs the game. Per exe (servers and clients: shroudlink also runs in the game client's singleplayer host):
  - every hook point resolves where the signatures upstream/server/src/hooks.rs compiled in until 0.2.0-dev.32.13
    found it (HISTORICAL below, the old lookup: its own signature, else its alternatives in order, each one unique
    match in .text), or stays unresolved where they found nothing, so every shroudlink feature is on or off as before;
  - on the builds Kiln has a record of (the 9 exes) all 16 historical points resolve;
  - the loot boost's probes (@shroudlink/*, inside loot_gen_init and loot_slot) resolve wherever both hook points do,
    and capture every shroudlink/loot.* constant, the rarity weights as 5 f32 in a row (kiln_loot.rs checks the same);
  - shroudlink/* and @shroudlink/* are no input of any sigdb feature: losing one changes no feature (shroudlink then
    turns off the shroudlink feature of that hook point alone, hooks.rs `problem`);
  - the 3 hook points Kiln's build added with shroudlink 0.9.0's attributes (ADDED: upstream's signatures, unchanged)
    resolve where those signatures find their one .text match, on every server exe given; attr_lookup is Kiln's
    combat/AttrFind, and each setter's calls are combat/AttrFind, then its group's typed recompute
    (players/AttrRecompute: u32, preview/AttrRecalc: float). Client 27234833 must resolve all three,
    and older clients must match wherever they resolve;
  - Kiln's build of hooks.rs compiles in no signature: each one is upstream's standalone build's
    (`#[cfg(not(feature = "kiln"))]`), and the kiln build asks KilnApi.symbol for "shroudlink/<name>".
"""
import argparse
import copy
import json
import re
import struct
import sys
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools/sigport"))
from peimg import Image  # noqa: E402
from sides import merged  # noqa: E402
from sigdb_check import Resolver, parse  # noqa: E402

# hooks.rs POINTS at 0.2.0-dev.32.13 (shroudlink v0.8.0): name -> (feature, signature)
HISTORICAL = {
    "set_string": ("Channel", "48 89 5C 24 10 55 56 57 41 54 41 57 48 83 EC 30"),
    "next_pending": ("Channel", "48 89 5C 24 08 48 89 6C 24 10 48 89 74 24 18 57 41 54 41 55 41 56 41 57 48 83 EC 20 8B 7C 24 70"),
    "mark_sent": ("Channel", "48 89 74 24 20 57 48 83 EC 20 83 B9 E4 01 00 00 00"),
    "quick_stack": ("Inventory", "48 89 5C 24 18 48 89 4C 24 08 55 56 57 41 54 41 55 41 56 41 57 48 8D AC 24 20 FE FF FF 48 81 EC E0 02 00 00 48 8B 72 18"),
    "area_deposit": ("Inventory", "48 89 5C 24 18 48 89 4C 24 08 55 56 57 41 54 41 55 41 56 41 57 48 8D AC 24 20 FE FF FF 48 81 EC E0 02 00 00 4C 8B FA"),
    "move_all": ("MoveAll", "48 89 4C 24 08 55 53 56 57 41 54 41 56 48 8D AC 24 A8 FC FF FF"),
    "boot_system": ("WorldContext", "48 89 5C 24 18 55 56 57 41 56 41 57 48 8D AC 24 30 8E FF FF"),
    "build_ctx": ("WorldContext", "C6 81 A8 71 00 00 00 48 8B 42 08 48 89 01"),
    "dispatch_events": ("GameEvents", "40 56 41 55 41 56 48 83 EC 40 48 8B 31 45 33 ED 4C 8B F1 4C 39 A9"),
    "impact_get_self": ("Buffs", "40 57 48 83 EC 20 48 8B 02 48 8B F9 4D 8B 08 8B 08 85 C9 74 ?? 0F B7 C1 49 8B 48 30 48 89 5C 24 38"),
    "impact_apply_buff": ("Buffs", "4C 89 44 24 18 55 56 57 41 54 41 55 41 56 41 57 48 8D 6C 24 80"),
    "give_items": ("Items", "4C 89 4C 24 20 48 89 54 24 10 48 89 4C 24 08 55 53 56 57 41 54 41 55 41 56 48 8D AC 24 60 FF FF FF"),
    "take_items": ("Items", "40 53 55 57 41 54 41 56 48 83 EC 60"),
    "init_ctx": ("WorldContext", "33 D2 33 C0 48 89 11 48 89 51 08 48 89 51 10 48 89 51 18 48 89 51 20 48 89 51 28 48 89 51 30 48 89 51 38 48 89 51 40 48 89 51 48 48 89 51 50 48 89 51 58 48 89 51 60 48 89 51 68 48 89 51 70 48 89 51 78 48 89 81 80 00 00 00"),
    # shroudlink v0.9.0's loot boost (Kiln's build since its port, kiln_loot.rs)
    "loot_slot": ("Loot", "48 89 5C 24 08 48 89 6C 24 10 48 89 74 24 18 57 41 54 41 55 41 56 41 57 48 83 EC 30 4D 8B 58 10"),
    "loot_gen_init": ("Loot", "48 89 5C 24 08 48 89 6C 24 10 48 89 74 24 18 57 41 56 41 57 48 83 EC 20 48 8B 7C 24 60"),
}
# the loot boost's probes: each scoped inside its hook point, capturing these constants
PROBES = {
    "@shroudlink/loot_gen_init.weights": ("shroudlink/loot_gen_init", ["shroudlink/loot.gen.weights", "shroudlink/loot.gen.weights_last"]),
    "@shroudlink/loot_slot.level": ("shroudlink/loot_slot", ["shroudlink/loot.slot.level", "shroudlink/loot.slot.count", "shroudlink/loot.slot.rarity"]),
}
CONSTANTS = {c for _, cs in PROBES.values() for c in cs}
# hooks.rs ALTERNATIVES at 0.2.0-dev.32.13: tried in order after the own signature
ALTERNATIVES = [
    ("init_ctx", "33 D2 48 8D 81 18 01 00 00 88 91 8C 00 00 00 88 91 B0 00 00 00 48 89 91 E0 00 00 00 48 89 11 48 89 51 08 48 89 51 10 48 89 51 18 48 89 51 20 48 89 51 28 48 89 51 30 48 89 51 38 48 89 51 40 48 89 51 48 48 89 51 50 48 89 51 58 48 89 51 60 48 89 51 68 48 89 51 70 48 89 51 78"),
]
# hooks.rs POINTS Kiln's build added with shroudlink 0.9.0's attributes (kiln_attributes.rs): upstream's signatures
ADDED = {
    "attr_lookup": ("Attributes", "89 54 24 10 53 48 83 EC 20 48 8B D9 48 8D 54 24 38 49 8D 48 68"),
    "attr_set_u32": ("Attributes", "48 89 5C 24 08 48 89 74 24 10 57 48 83 EC 30 41 8B F0 48 8B FA 4C 8B C2 48 8B D9 41 8B D1 48 8D 4C 24 20 E8 ?? ?? ?? ?? 0F B6 4C 24 20 84 C9 74 ?? 33 C0 84 C9 75 ?? EB ?? 48 8B 44 24 28 0F B7 40 0C 0F B7 D0 48 85 DB 74 ?? F6 43 06 01 74 ?? 0F B7 4B 04 48 03 CB 89 34 91"),
    "attr_set_f32": ("Attributes", "48 89 5C 24 08 57 48 83 EC 40 48 8B FA 0F 29 74 24 30 48 8B D9 4C 8B C2 41 8B D1 48 8D 4C 24 20 0F 28 F2 E8 ?? ?? ?? ?? 0F B6 4C 24 20 84 C9 74 ?? 33 C0 84 C9 75 ?? EB ?? 48 8B 44 24 28 0F B7 40 0C 0F B7 D0 48 85 DB 74 ?? F6 43 06 01 74 ?? 0F B7 4B 04 48 03 CB F3 0F 11 34 91"),
}
# Kiln's own names for what an added point is (attr_lookup) or calls, in order, in its first CALL_SPAN bytes
ADDED_IS = {"attr_lookup": "combat/AttrFind"}
ADDED_CALLS = {"attr_set_u32": ("combat/AttrFind", "players/AttrRecompute"),
               "attr_set_f32": ("combat/AttrFind", "preview/AttrRecalc")}
CALL_SPAN = 0x80
POINTS = {**HISTORICAL, **ADDED}
KNOWN = {"client-26430625", "client-27054636", "client-27063612", "client-27093864", "server-26430253", "server-27054986",
         "server-27094742", "server-27235125", "client-27234833"}
HOOKS = ROOT / "native/plugins/shroudlink/upstream/server/src/hooks.rs"
SIGDB = ROOT / "sigdb/symbols/server.d/shroudlink.json"


def historical(image, name):
    """hooks.rs' old find_point: the own signature's one .text match, else each alternative's, else None."""
    for sig in [HISTORICAL[name][1]] + [s for n, s in ALTERNATIVES if n == name]:
        hits = [m.start() for m in parse(sig)[0].finditer(image.text)]
        if len(hits) == 1:
            return image.text_va + hits[0]
    return None


def calls(image, rva):
    """rel32 targets inside .text of every E8 byte in the first CALL_SPAN bytes at rva (the setters are short and
    straight-line, so no decoder is needed)."""
    out = []
    for o in range(CALL_SPAN - 4):
        if image.img[rva + o] == 0xE8:
            t = rva + o + 5 + struct.unpack_from("<i", image.img, rva + o + 1)[0]
            if image.text_va <= t < image.text_va + len(image.text):
                out.append(t)
    return out


def static_source():
    """sigdb holds the old signatures in the old order; Kiln's build of hooks.rs compiles in none of them."""
    whole = json.loads(SIGDB.read_text(encoding="utf-8"))
    doc = whole["symbols"]
    assert set(doc) == {f"shroudlink/{n}" for n in POINTS} | set(PROBES), f"shroudlink.json names: {sorted(doc)}"
    for probe, (scope, consts) in PROBES.items():
        finds = doc[probe]["find"]
        assert all(f.get("scope", {}).get("symbol") == scope for f in finds), f"{probe} is not scoped inside {scope}"
        assert all("{" + c + ":" in "".join(f["pattern"] for f in finds) for c in consts), f"{probe} does not capture {consts}"
    assert set(whole["constants"]) == CONSTANTS and all("value" not in d for d in whole["constants"].values()), \
        f"shroudlink.json constants: {sorted(whole['constants'])} (captured only, never fixed)"
    assert not whole["features"], "shroudlink.json lists a feature: shroudlink/* are no feature input"
    for name, (_feature, sig) in POINTS.items():
        want = [sig] + [s for n, s in ALTERNATIVES if n == name]
        got = [f["pattern"] for f in doc[f"shroudlink/{name}"]["find"]]
        assert got == want and all("scope" not in f and "offset" not in f for f in doc[f"shroudlink/{name}"]["find"]), \
            f"shroudlink/{name}: {got} != the old signatures {want}"
    src = HOOKS.read_text(encoding="utf-8")
    order = [n for n in re.findall(r'HookPoint \{ name: "(\w+)"', src) if n in POINTS]
    assert [f"shroudlink/{n}" for n in order] == [n for n in doc if not n.startswith("@")], f"shroudlink.json is not in hooks.rs' order: {list(doc)}"
    for name, (feature, sig) in POINTS.items():
        row = re.search(r'HookPoint \{ name: "' + name + r'", feature: Feature::' + feature + r', (.*?) \}', src)
        assert row, f"hooks.rs has no {name} row"
        assert row.group(1) == f'#[cfg(not(feature = "kiln"))] signature: "{sig}"', \
            f"hooks.rs {name}: the signature is not upstream's standalone build's alone: {row.group(1)!r}"
    alts = src.index("pub const ALTERNATIVES")
    assert src[:alts].rstrip().endswith('#[cfg(not(feature = "kiln"))]'), "ALTERNATIVES is compiled into Kiln's build"
    assert 'format!("shroudlink/{}", point.name)' in src, "the kiln build does not ask sigdb for shroudlink/<name>"
    return 1


def main():
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--exe", type=Path, action="append", required=True)
    args = ap.parse_args()
    checks = static_source()
    names = {f"shroudlink/{n}" for n in POINTS}
    layer = names | set(PROBES)  # what shroudlink adds to the sigdb
    for exe in args.exe:
        build = exe.parent.name
        side = "server" if "server" in exe.name else "client"
        doc = merged(ROOT / f"sigdb/symbols/{side}.json")
        image = Image(exe)
        full = Resolver(image, doc)
        syms, consts, feats = full.run()
        assert names == {n for n in doc["symbols"] if n.startswith("shroudlink/")}, f"{build}: shroudlink/* differ"
        assert set(PROBES) == {n for n in doc["symbols"] if n.startswith("@shroudlink/")}, f"{build}: @shroudlink/* differ"
        assert CONSTANTS == {n for n in doc.get("constants", {}) if n.startswith("shroudlink/")}, f"{build}: shroudlink/* constants differ"
        for name in HISTORICAL:
            old = historical(image, name)
            got = syms.get(f"shroudlink/{name}", {})
            new = got["rva"] if got.get("ok") else None
            assert new == old, f"{build}: {name}: sigdb {got} != the old lookup's {old}"
            if build in KNOWN:
                assert new is not None, f"{build}: {name} does not resolve"
            checks += 1
        for probe, (scope, captured) in PROBES.items():
            ok = syms.get(probe, {}).get("ok", False)
            assert ok == syms.get(scope, {}).get("ok", False), f"{build}: {probe} {syms.get(probe)} while {scope} {syms.get(scope)}"
            assert all(consts.get(c, {}).get("ok") for c in captured) == ok, f"{build}: {probe}: {[consts.get(c) for c in captured]}"
            if build in KNOWN:
                assert ok, f"{build}: {probe} does not resolve"
            checks += 1
        weights = [consts.get(f"shroudlink/loot.gen.{c}", {}) for c in ("weights", "weights_last")]
        if all(w.get("ok") for w in weights):
            assert weights[1]["value"] == weights[0]["value"] + 4 * 4, f"{build}: the rarity weights are not 5 f32 in a row: {weights}"
            checks += 1
        for name, (_feature, sig) in ADDED.items():
            hits = [m.start() for m in parse(sig)[0].finditer(image.text)]
            old = image.text_va + hits[0] if len(hits) == 1 else None
            got = syms.get(f"shroudlink/{name}", {})
            new = got["rva"] if got.get("ok") else None
            assert new == old, f"{build}: {name}: sigdb {got} != upstream's signature's one match {old}"
            if side == "server" or build == "client-27234833":
                assert new is not None, f"{build}: {name} does not resolve"
            if new is not None:
                rva = lambda n: syms[n]["rva"] if syms.get(n, {}).get("ok") else None  # noqa: E731
                if name in ADDED_IS:
                    assert new == rva(ADDED_IS[name]), f"{build}: {name} +{new:#x} is not {ADDED_IS[name]} {rva(ADDED_IS[name])}"
                if name in ADDED_CALLS:
                    want = [rva(n) for n in ADDED_CALLS[name]]
                    assert calls(image, new) == want, \
                        f"{build}: {name} calls {[hex(c) for c in calls(image, new)]}, not {ADDED_CALLS[name]} {want}"
            checks += 1
        for feature, f in doc["features"].items():
            assert not layer & set(f.get("symbols", [])), f"{feature} lists a shroudlink/* name: they are no feature input"
            assert not CONSTANTS & set(f.get("constants", [])), f"{feature} lists a shroudlink/* constant: they are no feature input"

        def layered(lost=None):
            """Every feature with the shroudlink layer resolved again (one name lost), the rest as resolved."""
            changed = copy.deepcopy(doc)
            if lost:
                changed["symbols"][lost]["find"] = [{"pattern": "DE AD BE EF 11 22 33 44 55 66 77 88"}]
            again = Resolver(image, changed)
            for n, r in syms.items():  # no whole-exe rescans for the unchanged names
                if n not in layer:
                    again.symbols[n], again.state[n] = r, 2
            # the layer's probes capture the shroudlink/* constants (resolved again); nothing else of the layer captures
            again.const_votes = {n: list(v) for n, v in full.const_votes.items() if n not in CONSTANTS}
            again.sym_votes = copy.deepcopy(full.sym_votes)
            return again.run()[2]

        assert layered() == feats, f"{build}: the layered baseline differs from the full resolution"
        for name in sorted(layer):
            moved = {n for n, on in layered(name).items() if on != feats.get(n)}
            assert not moved, f"{build}: losing {name} changed {sorted(moved)}"
            checks += 1
        print(f"PASS {build}: shroudlink's hook points resolve where its compiled-in signatures did, the attribute points "
              f"are Kiln's AttrFind and call it and the typed recomputes; no feature reads them; "
              f"loot weights {consts.get('shroudlink/loot.gen.weights', {}).get('value')}, slot level "
              f"{consts.get('shroudlink/loot.slot.level', {}).get('value')}", flush=True)
    print(f"shroudlink hooks sigdb: {checks} checks passed across {len(args.exe)} static exes")


if __name__ == "__main__":
    main()
