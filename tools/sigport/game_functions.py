#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Check gameFunctions.json against sigdb build records or an executable, and export to shared engine-map JSON.

    python3 -I tools/sigport/game_functions.py check [--root <repo>] [--side server|client|both] [--exe <path>] [--json]
    python3 -I tools/sigport/game_functions.py export-map [--root <repo>] [--side server|client|both] [--out <path>]
"""
import argparse
import json
import re
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import build_record  # noqa: E402

REPO = Path(__file__).resolve().parents[2]
SCHEMA_REL = Path("schema/registry/gameFunctions.json")
LOCK_REL = Path("schema/registry/ids.lock.json")


def _sides_for(side_spec):
    return ("server", "client") if side_spec == "both" else (side_spec,)


def _load_schema(root):
    p = Path(root) / SCHEMA_REL
    return json.loads(p.read_text(encoding="utf-8"))


def _load_stable_ids(root):
    p = Path(root) / LOCK_REL
    if not p.is_file():
        return {}
    try:
        lock = json.loads(p.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return {}
    lr = (lock.get("registries") or {}).get("gameFunctions")
    if not isinstance(lr, dict) or not isinstance(lr.get("id"), int):
        return {}
    reg_id = lr["id"]
    out = {}
    for eid, spec in (lr.get("fields") or {}).items():
        if isinstance(spec, dict) and isinstance(spec.get("id"), int):
            out[eid] = (reg_id << 16) | spec["id"]
    return out


def symbols_bound_in(source, root=REPO):
    """The sigdb symbols a C++ source reaches through the generated kiln::gate::functions bindings: <area>::<fn> (not
    followed by ::tap_) reaches the entry's symbol, <area>::<fn>::tap_<tap> the tap's. The sigport tests that check a
    service reads its feature's names accept these beside the quoted names a raw symbol() lookup gives."""
    out = set()
    for entry in _load_schema(root).get("entries") or []:
        area, fn = entry["id"].split(".", 1)
        base = r"\b" + re.escape(area) + r"::" + re.escape(fn) + r"\b"
        if re.search(base + r"(?!::tap_)", source):
            out.add(entry["symbol"])
        for tap in entry.get("taps") or []:
            if re.search(base + r"::tap_" + re.escape(tap["name"]) + r"\b", source):
                out.add(tap["symbol"])
    return out


def _newest_record(root, side):
    bdir = Path(root) / "sigdb" / "builds" / side
    files = sorted(bdir.glob("*.json")) if bdir.is_dir() else []
    if not files:
        return None, None
    recs = [(p, json.loads(p.read_text(encoding="utf-8"))) for p in files]
    return build_record.newest(recs)


def _find_service_and_reason(rec, side, symbol, declarer_cache, symbols_dir):
    for svc, sdata in (rec.get("services") or {}).items():
        if not isinstance(sdata, dict):
            continue
        if symbol in (sdata.get("symbols") or {}):
            reason = (sdata.get("unresolved") or {}).get(symbol, "unresolved in build record")
            return svc, reason
    if side not in declarer_cache:
        declarer_cache[side] = build_record.declared(side, symbols_dir)["symbols"] if symbols_dir.is_dir() else {}
    svc = declarer_cache[side].get(symbol, "undeclared")
    reason = "missing from build record" if svc != "undeclared" else "symbol not declared in sigdb/symbols/"
    return svc, reason


def _is_resolved_rva(val):
    if isinstance(val, int):
        return val > 0
    if isinstance(val, str) and val.lower().startswith("0x"):
        try:
            return int(val, 16) > 0
        except ValueError:
            return False
    return False


def _format_rva(val):
    if isinstance(val, int):
        return hex(val)
    return str(val)


def check_functions(root, sides=("server", "client"), exe=None):
    """Check every gameFunctions entry and tap on the requested side(s).
    Returns dict: {ok, checked, builds, broken, affectedCapabilities, affectedServices}."""
    root = Path(root)
    schema = _load_schema(root)
    symbols_dir = root / "sigdb" / "symbols"
    declarer_cache = {}

    side_data = {}
    builds_meta = {}
    broken = []
    checked = 0

    for side in sides:
        if exe is not None:
            syms, _consts, _feats, _doc = build_record.resolve(side, exe, symbols_dir)
            # The resolver includes @ probes, which have no function address.
            _, resolved_map, _ = build_record.flat_maps(syms, {}, {})
            error_map = {k: (v.get("error") or "no match") for k, v in syms.items()
                         if isinstance(v, dict) and not v.get("ok")}
            side_data[side] = (resolved_map, None, error_map)
            builds_meta[side] = {"exe": str(exe)}
        else:
            path, rec = _newest_record(root, side)
            if rec is None:
                side_data[side] = ({}, None, {})
                builds_meta[side] = {"error": f"no build record in sigdb/builds/{side}"}
            else:
                side_data[side] = (rec.get("symbols") or {}, rec, {})
                builds_meta[side] = {
                    "sha256": rec.get("sha256", path.stem),
                    "steamBuild": rec.get("steam_build"),
                    "verified": bool(rec.get("verified", False)),
                }

    for entry in schema.get("entries") or []:
        eid = entry["id"]
        eside = entry["side"]
        ecap = entry.get("capability") or ""
        entry_sides = [s for s in _sides_for(eside) if s in side_data]

        # Check function entry symbol
        for s in entry_sides:
            checked += 1
            rmap, rec, emap = side_data[s]
            sym = entry["symbol"]
            if not _is_resolved_rva(rmap.get(sym)):
                if rec is not None:
                    svc, reason = _find_service_and_reason(rec, s, sym, declarer_cache, symbols_dir)
                else:
                    if s not in declarer_cache:
                        declarer_cache[s] = build_record.declared(s, symbols_dir)["symbols"] if symbols_dir.is_dir() else {}
                    svc = declarer_cache[s].get(sym, "undeclared")
                    reason = emap.get(sym, "no build record" if exe is None else "unresolved in exe")
                broken.append({
                    "entryId": eid,
                    "tap": None,
                    "target": eid,
                    "side": s,
                    "symbol": sym,
                    "capability": ecap,
                    "service": svc,
                    "reason": reason,
                })

        # Check taps
        for tap in entry.get("taps") or []:
            tname = tap["name"]
            tsym = tap["symbol"]
            tcap = tap.get("capability") or ecap
            for s in entry_sides:
                checked += 1
                rmap, rec, emap = side_data[s]
                if not _is_resolved_rva(rmap.get(tsym)):
                    if rec is not None:
                        svc, reason = _find_service_and_reason(rec, s, tsym, declarer_cache, symbols_dir)
                    else:
                        if s not in declarer_cache:
                            declarer_cache[s] = build_record.declared(s, symbols_dir)["symbols"] if symbols_dir.is_dir() else {}
                        svc = declarer_cache[s].get(tsym, "undeclared")
                        reason = emap.get(tsym, "no build record" if exe is None else "unresolved in exe")
                    broken.append({
                        "entryId": eid,
                        "tap": tname,
                        "target": f"{eid}.{tname}",
                        "side": s,
                        "symbol": tsym,
                        "capability": tcap,
                        "service": svc,
                        "reason": reason,
                    })

    affected_caps = sorted({b["capability"] for b in broken if b["capability"]})
    affected_svcs = sorted({b["service"] for b in broken if b["service"]})
    return {
        "ok": len(broken) == 0,
        "checked": checked,
        "builds": builds_meta,
        "broken": broken,
        "affectedCapabilities": affected_caps,
        "affectedServices": affected_svcs,
    }


def export_map(root, side="both"):
    """Export gameFunctions.json + resolved RVAs from newest build records into the shared engine-map JSON format."""
    root = Path(root)
    schema = _load_schema(root)
    stable_ids = _load_stable_ids(root)
    sides = _sides_for(side)

    builds_meta = {}
    sym_maps = {}
    for s in sides:
        path, rec = _newest_record(root, s)
        if rec is None:
            sym_maps[s] = {}
            builds_meta[s] = None
        else:
            sym_maps[s] = rec.get("symbols") or {}
            builds_meta[s] = {
                "steamBuild": rec.get("steam_build"),
                "sha256": rec.get("sha256", path.stem),
                "verified": bool(rec.get("verified", False)),
            }

    functions = []
    for entry in schema.get("entries") or []:
        entry_sides = [s for s in _sides_for(entry["side"]) if s in sides]
        if not entry_sides:
            continue
        eid = entry["id"]
        ecap = entry.get("capability") or ""
        rvas = {}
        for s in entry_sides:
            val = sym_maps[s].get(entry["symbol"])
            rvas[s] = _format_rva(val) if _is_resolved_rva(val) else None
        taps_out = []
        for tap in entry.get("taps") or []:
            trvas = {}
            for s in entry_sides:
                val = sym_maps[s].get(tap["symbol"])
                trvas[s] = _format_rva(val) if _is_resolved_rva(val) else None
            tap_item = {
                "name": tap["name"],
                "symbol": tap["symbol"],
                "mode": tap["mode"],
                "checked": bool(tap.get("checked", False)),
                "capability": tap.get("capability") or ecap,
                "reads": list(tap.get("reads") or []),
                "rva": trvas,
            }
            if tap.get("writes"):
                tap_item["writes"] = list(tap["writes"])
            if tap.get("mutatesMemory"):
                tap_item["mutatesMemory"] = True
            if tap.get("notes"):
                tap_item["notes"] = tap["notes"]
            taps_out.append(tap_item)

        fn_item = {
            "id": eid,
            "stableId": entry.get("stableId", stable_ids.get(eid)),
            "displayName": entry.get("displayName") or eid,
            "symbol": entry["symbol"],
            "side": entry["side"],
            "thread": entry["thread"],
            "stability": entry["stability"],
            "callingConvention": entry["callingConvention"],
            "capability": ecap,
            "modes": list(entry.get("modes") or []),
            "params": list(entry.get("params") or []),
            "returns": entry["returns"],
            "rva": rvas,
            "taps": taps_out,
        }
        if entry.get("sret"):
            fn_item["sret"] = True
        if "returnSize" in entry:
            fn_item["returnSize"] = entry["returnSize"]
        if "stackArgs" in entry:
            fn_item["stackArgs"] = entry["stackArgs"]
        if entry.get("doc"):
            fn_item["doc"] = entry["doc"]
        functions.append(fn_item)

    return {
        "schema": 1,
        "source": "kiln/gameFunctions",
        "registryVersion": schema.get("version", "0.0.0"),
        "builds": builds_meta,
        "functions": functions,
    }


def _format_check_text(report):
    lines = []
    if report["ok"]:
        bdesc = ", ".join(
            f"{s}={m.get('steamBuild') or m.get('exe') or '?'}" for s, m in report["builds"].items()
        )
        lines.append(f"gameFunctions: OK ({report['checked']} symbol checks resolved; {bdesc})")
        return "\n".join(lines)

    lines.append(f"gameFunctions: FAIL ({len(report['broken'])} of {report['checked']} symbol checks broken)")
    by_side = {}
    for b in report["broken"]:
        by_side.setdefault(b["side"], []).append(b)
    for s in sorted(by_side):
        lines.append(f"  side {s}:")
        for b in by_side[s]:
            cap = b["capability"] or "-"
            lines.append(
                f"    FAIL {b['target']}  symbol={b['symbol']}  capability={cap}  service={b['service']}  ({b['reason']})"
            )
    if report["affectedCapabilities"]:
        lines.append("  affected capabilities: " + ", ".join(report["affectedCapabilities"]))
    if report["affectedServices"]:
        lines.append("  affected services: " + ", ".join(report["affectedServices"]))
    return "\n".join(lines)


def main(argv=None):
    ap = argparse.ArgumentParser(description="Check and export Kiln's gameFunctions registry.")
    sub = ap.add_subparsers(dest="cmd", required=True)

    p_chk = sub.add_parser("check", help="Report broken gameFunctions entries and taps against build records or an exe.")
    p_chk.add_argument("--root", default=str(REPO), help="Repository root.")
    p_chk.add_argument("--side", choices=("server", "client", "both"), default="both")
    p_chk.add_argument("--exe", default=None, help="Optional executable to resolve directly (requires --side server|client).")
    p_chk.add_argument("--json", action="store_true", help="Emit machine-readable JSON.")

    p_exp = sub.add_parser("export-map", help="Export gameFunctions.json + resolved RVAs to shared engine-map JSON.")
    p_exp.add_argument("--root", default=str(REPO), help="Repository root.")
    p_exp.add_argument("--side", choices=("server", "client", "both"), default="both")
    p_exp.add_argument("--out", default=None, help="Output JSON path (stdout if omitted).")

    args = ap.parse_args(argv)
    if args.cmd == "check":
        if args.exe and args.side == "both":
            print("game_functions: --exe requires --side server or --side client", file=sys.stderr)
            return 2
        sides = _sides_for(args.side)
        report = check_functions(args.root, sides=sides, exe=args.exe)
        if args.json:
            print(json.dumps(report, indent=2))
        else:
            print(_format_check_text(report))
        return 0 if report["ok"] else 1

    if args.cmd == "export-map":
        doc = export_map(args.root, side=args.side)
        text = json.dumps(doc, indent=2) + "\n"
        if args.out:
            out_path = Path(args.out)
            out_path.parent.mkdir(parents=True, exist_ok=True)
            out_path.write_text(text, encoding="utf-8")
        else:
            sys.stdout.write(text)
        return 0

    return 2


if __name__ == "__main__":
    sys.exit(main())
