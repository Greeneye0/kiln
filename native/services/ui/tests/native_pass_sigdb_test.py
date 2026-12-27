#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Static sigdb verification for kiln.ui.native (sigdb/symbols/client.d/ui-native-pass.json) on read-only
client exes; nothing is launched and no file is modified.

    python3 -I native/services/ui/tests/native_pass_sigdb_test.py [client.exe ...]
"""
import copy
import hashlib
import json
import os
import re
import sys
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools/sigport"))
from peimg import Image  # noqa: E402
from sides import merged  # noqa: E402
from sigdb_check import HOLE, Resolver  # noqa: E402

KNOWN = {
    "5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77": 26430625,
    "9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c": 27054636,
    "20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d": 27063612,
    "12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33": 27093864,
    "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6": 27234833,
    "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478": 27410447,
}
checks = 0


def check(ok: bool, msg: str) -> None:
    global checks
    checks += 1
    if not ok:
        print(f"FAIL native_pass_sigdb: {msg}", file=sys.stderr, flush=True)
        sys.exit(1)
    print(f"PASS {msg}", flush=True)


def check_shape(doc: dict) -> None:
    backend = (ROOT / "native/services/ui/native_pass.cpp").read_text()
    # Publication lies between entry and the screen switch. Teardown precedes return.
    # Neither function boundary has a live frame for game widget calls.
    check("gameUiFrame::tap_screenBegin::observe" in backend and
          "gameUiFrame::tap_confirmInsert::observe" in backend,
          "menu and loading draw only inside the live UI frame")
    check("offset_out" not in backend and "stateIsNew::call" in backend,
          "scroll offset read back during begin, never via a saved caller pointer")
    check("kDialogMaxLength" in backend and "kDialogPassword" in backend,
          "modal field publishes its buffer limit and masking flag")
    check("gf::skills::uiLayerEnd::is_resolved" in backend,
          "layer close resolved before opening")
    check("scale_now(" in backend, "pass uses the game's canvas snapshot")
    check("&g_orig_dialog_row_end" in backend and "&g_orig_airborne_cancel" in backend,
          "named calls publish the next link before the game can reach a wrapper")
    check("drawing_own_dialog" in backend and "forget_edit" in backend,
          "editor capture limited to a mod field and its callback")
    check("ui.native_pass" in doc.get("features", {}), "ui-native-pass.json defines feature ui.native_pass")
    check("ui.native_pass.option" in doc.get("features", {}), "ui-native-pass.json defines feature ui.native_pass.option")
    feat = doc["features"]["ui.native_pass"]
    for c in ("ui/hint.entry", "ui/hint.list", "ui/hint.count", "ui/ctx.draw_key", "ui/dl.draw_key"):
        check(c in feat["constants"], f"ui.native_pass declares constant {c}")


def build_minimal_doc() -> dict:
    """Slice merged client definitions down to ui.native_pass, ui.native_pass.option and their transitive deps."""
    full = merged(ROOT / "sigdb/symbols/client.json")
    # Match sigdb_check.py: move descriptor-only entries ("sig" without "find") out of "symbols" so captured names
    # are resolved by their capturing patterns instead of marked failed by an empty find list.
    for name in [n for n, d in full.get("symbols", {}).items() if isinstance(d, dict) and "sig" in d and "find" not in d]:
        full.setdefault("sigs", {})[name] = full["symbols"].pop(name)["sig"]

    need_feats = ("ui.native_pass", "ui.native_pass.option", "ui.native_pass.measure")
    need_syms = set()
    need_consts = set()
    for fn in need_feats:
        f = full["features"][fn]
        need_syms.update(f.get("symbols", []))
        need_consts.update(f.get("constants", []))

    def walk_refs(node) -> None:
        nonlocal changed
        if isinstance(node, str):
            if node in full["symbols"] and node not in need_syms:
                need_syms.add(node)
                changed = True
        elif isinstance(node, dict):
            if "symbol" in node and isinstance(node["symbol"], str) and node["symbol"] not in need_syms:
                need_syms.add(node["symbol"])
                changed = True
            for v in node.values():
                walk_refs(v)
        elif isinstance(node, list):
            for v in node:
                walk_refs(v)

    # Include any symbol whose pattern captures a needed constant or a needed symbol (e.g. @ui/SettingOptionBool.call)
    # as well as any scoped/referenced symbol (e.g. scope.symbol = ui/MainMenuFooter for ui/MainMenuFooterBuildLine).
    changed = True
    while changed:
        changed = False
        for sname, sdef in full["symbols"].items():
            if sname in need_syms:
                walk_refs(sdef.get("find", []))
                continue
            for st in sdef.get("find", []):
                pat = st.get("pattern", "")
                for cap_name, _ in HOLE.findall(pat):
                    if cap_name in need_consts or cap_name in need_syms:
                        need_syms.add(sname)
                        changed = True
                        break
                if sname in need_syms:
                    break

    return {
        "symbols": {k: full["symbols"][k] for k in sorted(need_syms) if k in full["symbols"]},
        "constants": {k: full["constants"][k] for k in sorted(need_consts) if k in full["constants"]},
        "features": {k: full["features"][k] for k in need_feats if k in full["features"]},
    }


def run_exe(exe: str, minimal_doc: dict) -> None:
    raw = Path(exe).read_bytes()
    sha = hashlib.sha256(raw).hexdigest()
    build = KNOWN.get(sha, 0)
    label = f"client {build}" if build else f"client {sha[:8]}"
    image = Image(exe)
    found, consts, feats = Resolver(image, copy.deepcopy(minimal_doc)).run()

    ok_pass = bool(feats.get("ui.native_pass"))
    if build in (27234833, 27410447):
        check(feats.get("ui.native_pass.measure"), f"{label}: native text layout and label extents")
        check([consts[k]["value"] for k in ("ui/text.options", "ui/layout.width", "ui/layout.height")] ==
              [0x28, 0x18, 0x1c], f"{label}: options and result offsets match the draw path")
    ok_opt = bool(feats.get("ui.native_pass.option"))
    h_list = consts.get("ui/hint.list", {}).get("value")
    h_count = consts.get("ui/hint.count", {}).get("value")
    h_entry = consts.get("ui/hint.entry", {}).get("value")
    h_max = consts.get("ui/hint.max", {}).get("value", 16)
    opt_rva = found.get("ui/SettingOptionBool", {}).get("rva")
    invariant = (
        h_list is not None
        and h_count is not None
        and h_entry is not None
        and h_count == h_list + h_max * h_entry
    )
    print(
        f"INFO {label} ({sha[:8]}): ui.native_pass={ok_pass} option={ok_opt} "
        f"hint(list={hex(h_list) if h_list is not None else None}, "
        f"count={hex(h_count) if h_count is not None else None}, "
        f"entry={hex(h_entry) if h_entry is not None else None}, invariant={invariant}) "
        f"SettingOptionBool={hex(opt_rva) if opt_rva is not None else None}",
        flush=True,
    )
    if not ok_pass or not ok_opt:
        for fn in ("ui.native_pass", "ui.native_pass.option"):
            f = minimal_doc["features"][fn]
            ms = [s for s in f.get("symbols", []) if not found.get(s, {}).get("ok")]
            mc = [c for c in f.get("constants", []) if not consts.get(c, {}).get("ok")]
            if ms or mc:
                print(f"  DETAIL {label} {fn}: missing syms={ms} consts={mc}", flush=True)
    if ok_pass:
        check(invariant, f"{label}: ui/hint.count == ui/hint.list + {h_max} * ui/hint.entry")
    if build == 27410447:
        check(ok_pass, f"{label}: ui.native_pass resolves on newest client 27410447")
        check(invariant, f"{label}: hint list invariant holds on 27410447")
        check(ok_opt and opt_rva is not None, f"{label}: ui/SettingOptionBool resolves on 27410447")


def main() -> int:
    doc = json.loads((ROOT / "sigdb/symbols/client.d/ui-native-pass.json").read_text())
    check_shape(doc)
    exes = list(sys.argv[1:])
    if not exes:
        for p in os.environ.get("KILN_CLIENT_EXES", "").split(":"):
            if p and Path(p).is_file() and p not in exes:
                exes.append(p)
        for var in ("KILN_CLIENT_EXE", "KILN_CLIENT_NEW_EXE"):
            val = os.environ.get(var)
            if val and Path(val).is_file() and val not in exes:
                exes.append(val)
        exe_dir = os.environ.get("KILN_CLIENT_EXE_DIR")
        if exe_dir:
            base = Path(exe_dir)
            for build in sorted(KNOWN.values()):
                p = base / f"client-{build}" / "enshrouded.exe"
                if p.is_file() and str(p) not in exes:
                    exes.append(str(p))
    if not exes:
        print(f"PASS native_pass_sigdb: {checks} shape checks passed (no client exe supplied)", flush=True)
        return 0
    minimal = build_minimal_doc()
    print(f"INFO minimal sigdb slice: {len(minimal['symbols'])} symbols, {len(minimal['constants'])} constants", flush=True)
    for exe in exes:
        run_exe(exe, minimal)
    print(f"PASS native_pass_sigdb: {checks} checks passed across {len(exes)} client exe(s)", flush=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
