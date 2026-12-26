#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Writes a build record sigdb/builds/<side>/<sha256>.json from an offline resolve of <side>.json (+ its .d set).

The core's policy "verified-only" installs hooks only when the record for the running exe says "verified": true, so a
new record starts unverified; flip it with --verified only after the runtime checks passed (docs/kiln/client.md).
The record lists every name sigdb declares, per service, each with a level (sigdb/builds/README.md).

    python3 tools/sigport/build_record.py client <enshrouded.exe> --steam-build 26404966 [--svn N]
    python3 tools/sigport/build_record.py client <enshrouded.exe> --verified --note "lab-verified ...: ..."
    python3 tools/sigport/build_record.py server <exe> --refresh --hold feature:tools.build_area="..." \
        --hold capability:ai.target="..." --unhold feature:queries.path      # holds (docs/kiln/sigport.md "Holds")
    python3 tools/sigport/build_record.py qualify server <sha256> tools.presentation --level lab --evidence "..." \
        [--with <client exe>/<catalog>] [--drop NAME]       # what is qualified (sigport.md "Qualified on this build")
"""
import argparse
import datetime
import hashlib
import re
import json
import struct
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from peimg import Image  # noqa: E402
from sides import SECTIONS, compose, merged  # noqa: E402
from sigdb_check import HOLE, Resolver  # noqa: E402
import must_port  # noqa: E402

REPO = Path(__file__).resolve().parents[2]
SYMBOLS = REPO / "sigdb" / "symbols"
BUILDS = REPO / "sigdb" / "builds"
RECORD = 2
LEVELS = ("static", "lab", "seen")              # what a service's names rest on, weakest first
NAME_LEVELS = LEVELS + ("unresolved",)          # a declared name that does not match this exe
CORE = "core"                                   # the service key of sigdb/symbols/<side>.json


def codeview(raw):
    pe = struct.unpack_from("<I", raw, 0x3C)[0]
    opt = pe + 24
    dbg_va, dbg_size = struct.unpack_from("<II", raw, opt + 112 + 6 * 8)
    nsec = struct.unpack_from("<H", raw, pe + 6)[0]
    optsz = struct.unpack_from("<H", raw, pe + 20)[0]
    off = opt + optsz
    for _ in range(nsec):
        vsz, va, rsz, ptr = struct.unpack_from("<IIII", raw, off + 8)
        if va <= dbg_va < va + max(vsz, rsz):
            base = ptr + dbg_va - va
            for i in range(dbg_size // 28):
                typ, size, _rva, data = struct.unpack_from("<IIII", raw, base + i * 28 + 12)
                if typ == 2 and raw[data:data + 4] == b"RSDS":
                    g = raw[data + 4:data + 20]
                    d1, d2, d3 = struct.unpack_from("<IHH", g)
                    age = struct.unpack_from("<I", raw, data + 20)[0]
                    pdb = raw[data + 24:data + size].split(b"\0")[0].decode(errors="replace")
                    return f"{d1:08X}{d2:04X}{d3:04X}{g[8:].hex().upper()}-{age}", pdb.replace("\\", "/").split("/")[-1]
        off += 40
    return "", ""


# ---- what sigdb declares ----

def definition_files(side, symbols_dir=SYMBOLS):
    """[(service, doc)] in the core's load order: <side>.json as "core", then each composed <side>.d file by stem."""
    symbols_dir = Path(symbols_dir)
    files = [(CORE, json.loads((symbols_dir / f"{side}.json").read_text(encoding="utf-8")))]
    files += [(Path(name).stem, doc) for name, doc, _src in compose(side, symbols_dir)]
    return files


def declared(side, symbols_dir=SYMBOLS):
    """{section: {name: service}}: every declared name once, under the file that declares it.

    A key under symbols/constants/features declares a name; the first file (core, then the .d files by name) with the
    key owns it. A name captured by a pattern hole ({name:rel32} a symbol, {name:d8|d16|d32|s32} a constant) and not a
    key anywhere belongs to the first file whose pattern captures it."""
    return declared_split(side, symbols_dir)[0]


def declared_split(side, symbols_dir=SYMBOLS):
    """(declarer, captured): declarer as declared(); captured = {section: names declared only by a pattern hole}."""
    files = definition_files(side, symbols_dir)
    declarer = {s: {} for s in SECTIONS}
    for svc, doc in files:
        for section in SECTIONS:
            for name in doc.get(section, {}):
                declarer[section].setdefault(name, svc)
    captured = {s: set() for s in SECTIONS}
    for svc, doc in files:
        for defn in doc.get("symbols", {}).values():
            for f in defn.get("find", []):
                for m in HOLE.finditer(f.get("pattern", "")):
                    section = "symbols" if m.group(2) == "rel32" else "constants"
                    if m.group(1) not in declarer[section]:
                        declarer[section][m.group(1)] = svc
                        captured[section].add(m.group(1))
    return declarer, captured


def declared_counts(declarer):
    return {s: len(declarer[s]) for s in SECTIONS}


def count_text(declarer, captured, section, listed=None):
    """'447 symbols (355 defined, 92 captured)', or with listed: '447 of 447 symbols listed (...)'."""
    n, c = len(declarer[section]), len(captured[section])
    head = f"{n} {section}" if listed is None else f"{listed} of {n} {section} listed"
    return head + (f" ({n - c} defined, {c} captured)" if c else "")


# ---- the offline resolve ----

def resolve(side, exe, symbols_dir=SYMBOLS):
    """(syms, consts, feats, doc) of the offline resolver over <side>.json + its composed .d set."""
    doc = merged(Path(symbols_dir) / f"{side}.json")
    syms, consts, feats = Resolver(Image(str(exe)), doc).run()
    return syms, consts, feats, doc


def flat_maps(syms, consts, feats):
    """The format-1 maps the core and tools read: named resolved symbols (rva), resolved constants, every feature."""
    return ({k: bool(v) for k, v in sorted(feats.items())},
            {k: hex(v["rva"]) for k, v in sorted(syms.items()) if not k.startswith("@") and v.get("ok")},
            {k: hex(v["value"]) for k, v in sorted(consts.items()) if v.get("ok")})


def offline_state(declarer, syms, consts, feats, doc):
    """{(section, name): (resolved, why)} for every declared name."""
    out = {}
    for name in declarer["symbols"]:
        r = syms.get(name)
        if r is None:
            out[("symbols", name)] = (False, "not captured: no pattern that captures it matched")
        else:
            out[("symbols", name)] = (bool(r.get("ok")), r.get("error") or "no match")
    for name in declarer["constants"]:
        r = consts.get(name)
        if r is None:
            out[("constants", name)] = (False, "not captured: no pattern that captures it matched")
        else:
            out[("constants", name)] = (bool(r.get("ok")), r.get("error") or "no match")
    for name in declarer["features"]:
        f = doc.get("features", {}).get(name, {})
        need = [s for s in f.get("symbols", []) if not syms.get(s, {}).get("ok")]
        need += [c for c in f.get("constants", []) if not consts.get(c, {}).get("ok")]
        out[("features", name)] = (bool(feats.get(name)), "needs " + ", ".join(need) if need else "off")
    return out


def services_static(declarer, state, date, evidence):
    """The services map of a fresh record: every resolved name at "static", the rest "unresolved" with the reason."""
    svcs = {}
    for section in SECTIONS:
        for name, svc in declarer[section].items():
            e = svcs.setdefault(svc, {})
            ok, why = state[(section, name)]
            e.setdefault(section, {})[name] = "static" if ok else "unresolved"
            if not ok:
                e.setdefault("unresolved", {})[name] = why
    return {svc: service_entry("static", date, evidence, svcs[svc]) for svc in order_services(svcs)}


def order_services(svcs):
    return sorted(svcs, key=lambda s: (s != CORE, s))


def service_entry(level, date, evidence, names):
    e = {"level": level, "date": date, "evidence": evidence}
    for section in SECTIONS:
        e[section] = dict(sorted(names.get(section, {}).items()))
    if names.get("unresolved"):
        e["unresolved"] = dict(sorted(names["unresolved"].items()))
    return e


def today():
    return datetime.date.today().isoformat()


def write(path, rec):
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(rec, indent=2) + "\n")


def fresh(side, exe, steam_build=None, svn=None, verified=False, note="", symbols_dir=SYMBOLS, date=None):
    """A new format-2 record: every declared name at static (or unresolved)."""
    raw = Path(exe).read_bytes()
    sha = hashlib.sha256(raw).hexdigest()
    cv, pdb = codeview(raw)
    declarer = declared(side, symbols_dir)
    syms, consts, feats, doc = resolve(side, exe, symbols_dir)
    f, s, c = flat_maps(syms, consts, feats)
    rec = {"sha256": sha, "side": side, "record": RECORD, "codeview": cv, "pdb": pdb}
    if steam_build:
        rec["steam_build"] = steam_build
    if svn:
        rec["svn"] = svn
    rec["verified"] = bool(verified)
    rec["note"] = note or ("offline resolve only (tools/sigport/build_record.py); not verified at runtime"
                           if not verified else "")
    rec["declared"] = declared_counts(declarer)
    rec["features"], rec["symbols"], rec["constants"] = f, s, c
    rec["services"] = services_static(declarer, offline_state(declarer, syms, consts, feats, doc), date or today(),
                                      "resolved offline (tools/sigport/build_record.py)")
    return rec




# ---- refresh ----

def _norm(v):
    """A hex string of the record or the core's report -> int (the core prints negatives as 64-bit unsigned)."""
    return int(v, 16) & 0xFFFFFFFFFFFFFFFF


def name_levels(rec):
    """{(section, name): (service, level)} of a format-2 record ({} for format 1)."""
    out = {}
    for svc, e in rec.get("services", {}).items():
        for section in SECTIONS:
            for name, level in e.get(section, {}).items():
                out.setdefault((section, name), (svc, level))
    return out


def same_value(old, new, section, name):
    """Does the name hold the same offline result in both records? Named symbols and constants compare their values,
    probes and features compare that they resolved (the level is not unresolved)."""
    if section == "features":
        return bool(old["features"].get(name)) and bool(new["features"].get(name))
    if section == "symbols" and name.startswith("@"):
        return True  # the caller has checked that it still resolves
    a, b = old.get(section, {}).get(name), new.get(section, {}).get(name)
    return a is not None and b is not None and _norm(a) == _norm(b)


def refresh(old, side, exe, symbols_dir=SYMBOLS, demote_changed=False, date=None):
    """(record, report): `old` updated from the exe and today's sigdb. Levels move only where the facts moved: a new
    name enters at static (or unresolved), a dropped name leaves; verified, note, every service's level, date and
    evidence stay. A name at lab or seen whose service, value or resolve changed keeps nothing it proved: without
    demote_changed the refresh refuses (report["refused"]), with it the name drops to static (or unresolved)."""
    new = fresh(side, exe, symbols_dir=symbols_dir, date=date)
    if old.get("sha256") != new["sha256"]:
        raise SystemExit(f"refresh: the record is for {old.get('sha256')}, the exe is {new['sha256']}")
    if old.get("side", side) != side:
        raise SystemExit(f"refresh: the record is a {old.get('side')} record, not {side}")
    rec = {}
    for k in ("sha256", "side", "record", "codeview", "pdb"):
        rec[k] = new[k]
    for k in ("steam_build", "svn"):
        if k in old:
            rec[k] = old[k]
    rec["verified"] = old.get("verified", False)
    rec["note"] = old.get("note", "")
    if "holds" in old:  # kept as they are; check (and main's warnings) say when one no longer fits
        rec["holds"] = old["holds"]
    if "qualified" in old:  # kept as they are: a claim about this exe, not a result of the resolve
        rec["qualified"] = old["qualified"]
    for k in ("declared", "features", "symbols", "constants"):
        rec[k] = new[k]
    report = {"added": [], "dropped": [], "changed": [], "services_added": [], "services_dropped": [],
              "refused": False, "format1": "record" not in old}
    before = name_levels(old)
    after = name_levels(new)
    names = {}
    for (section, name), (svc, level) in after.items():
        if (section, name) not in before:
            if not report["format1"]:
                report["added"].append(f"{svc}: {section[:-1]} {name} ({level})")
            names[(section, name)] = level
            continue
        osvc, olevel = before[(section, name)]
        if olevel in ("lab", "seen"):
            if osvc == svc and level != "unresolved" and same_value(old, new, section, name):
                level = olevel
            else:
                why = (f"was {olevel} under {osvc}, now declared by {svc}" if osvc != svc else
                       f"was {olevel}, now {level}" if level == "unresolved" else
                       f"was {olevel} at {old.get(section, {}).get(name, 'resolved')}, now "
                       f"{new.get(section, {}).get(name, 'resolved')}")
                report["changed"].append(f"{svc}: {section[:-1]} {name}: {why}")
        names[(section, name)] = level
    for (section, name), (svc, level) in before.items():
        if (section, name) not in after:
            report["dropped"].append(f"{svc}: {section[:-1]} {name} ({level})")
    if report["format1"]:
        for section in SECTIONS:
            for name in old.get(section, {}):
                if (section, name) not in after:
                    report["dropped"].append(f"{section[:-1]} {name}")
    if report["changed"] and not demote_changed:
        report["refused"] = True
    services = {}
    for svc, e in new["services"].items():
        o = old.get("services", {}).get(svc)
        if o is None:
            report["services_added"].append(svc)
            head = {"level": e["level"], "date": e["date"], "evidence": e["evidence"]}
        else:
            head = {"level": o["level"], "date": o["date"], "evidence": o["evidence"]}
        lv = {s: {n: names[(s, n)] for n in e.get(s, {})} for s in SECTIONS}
        if e.get("unresolved"):
            lv["unresolved"] = e["unresolved"]
        services[svc] = service_entry(head["level"], head["date"], head["evidence"], lv)
    for svc in old.get("services", {}):
        if svc not in services:
            report["services_dropped"].append(svc)
    rec["services"] = services
    return rec, report


# ---- lab results ----

# How a boot's kiln.log shows that the service of a sigdb file loaded. Default: "service kiln.<file> vN published".
LOADED = {
    CORE: [r"\] boot complete"],
    "emf": [r"\] plugin kiln-emf\.dll loaded"],
    "quests": [r"\] service kiln\.knowledge v\d+ published", r"\] service kiln\.quests v\d+ published"],
}
SUMMARY = [re.compile(r"(\d+) PASS, (\d+) FAIL"), re.compile(r"(\d+) passed, (\d+) failed"),
           re.compile(r"\bPASS (\d+),? FAIL (\d+)")]
DONE = re.compile(r"(^|: )done\.?$")   # a mod that ends with a bare "done" line and counts nothing itself


def loaded_line(log, svc):
    for rx in LOADED.get(svc, [rf"\] service kiln\.{re.escape(svc)} v\d+ published"]):
        m = re.search(r"^.*" + rx + r".*$", log, re.M)
        if m:
            return m.group(0).strip()
    return ""


def test_result(kiln_dir, log, mod):
    """{passed, failed, skipped, finished, fails} of one test mod. A Kiln.Testing mod: logs/tests/<mod>.json. Else
    kiln.log: passed and failed count the mod's PASS and FAIL lines, so the logs of several boots of one run add up
    (error lines are not failures: tests provoke them on purpose); finished means the mod wrote a summary line ("N PASS, M FAIL" or "N passed, M
    failed" or "PASS N FAIL M", or a bare "done"), the last of which is kept, and a failure it reports counts even when no FAIL line shows it."""
    j = Path(kiln_dir) / "logs" / "tests" / f"{mod}.json"
    if j.is_file():
        d = json.loads(j.read_text(encoding="utf-8-sig"))
        fails = [f"{r.get('name')}: {r.get('outcome')}: {r.get('message', '')}".strip()
                 for r in d.get("results", []) if r.get("outcome") in ("fail", "timeout")]
        return {"passed": d.get("passed", 0), "failed": d.get("failed", 0), "skipped": d.get("skipped", 0),
                "finished": True, "source": f"logs/tests/{mod}.json", "fails": fails[:20]}
    tag = f"[mod:{mod}]"
    passed, fails, last = 0, [], None
    for ln in log.splitlines():
        if tag not in ln:
            continue
        text = ln.split(tag, 1)[1].strip()
        m = next((m for m in (rx.search(text) for rx in SUMMARY) if m), None)
        if m:
            last = (int(m.group(1)), int(m.group(2)), text)
        elif DONE.search(text):
            last = (None, 0, text)
        elif re.search(r"\bFAIL\b", text):
            fails.append(text)
        elif re.search(r"\bPASS\b", text):
            passed += 1
    out = {"passed": passed, "failed": len(fails), "skipped": 0, "finished": last is not None, "source": "kiln.log",
           "fails": fails[:20]}
    if last is None:
        out["fails"] = (fails or ["no summary line in kiln.log"])[:20]
    else:
        out["summary"] = last[2]
        out["failed"] = max(len(fails), last[1])
        if last[1] and not fails:
            out["fails"] = [f"the summary reports {last[1]} failure(s): {last[2]}"]
    return out


def collect(server_dir, boot, services, lab="", date=None, earlier_logs=()):
    """A boot's result file (dict) from a stopped server folder: what the core resolved (logs/sigdb-report.json), which
    services loaded (kiln.log) and how each service's test mods ended. services: {sigdb file stem: [test mod ids]}.
    earlier_logs: the kiln.log of the earlier boots of a test that runs over several boots, read first."""
    k = Path(server_dir) / "kiln"
    rep = json.loads((k / "logs" / "sigdb-report.json").read_text(encoding="utf-8"))
    def read(p):
        return Path(p).read_text(encoding="utf-8", errors="replace").replace("\r", "")
    log = "".join(read(p) for p in earlier_logs) + read(k / "logs" / "kiln.log")
    cfg = {}
    if (k / "kiln.json").is_file():
        cfg = json.loads((k / "kiln.json").read_text(encoding="utf-8"))
    side = "client" if "enshrouded.pdb" in log and "enshrouded_server.pdb" not in log else "server"
    m = re.search(r"side: (server|client)", log)
    if m:
        side = m.group(1)
    values = {"symbols": {}, "constants": {}, "features": {}}
    for n, r in rep.get("symbols", {}).items():
        values["symbols"][n] = (r.get("rva") or True) if r.get("ok") else False
    for n, r in rep.get("constants", {}).items():
        values["constants"][n] = r.get("value") if r.get("ok") else False
    for n, ok in rep.get("features", {}).items():
        values["features"][n] = bool(ok)
    errs = [ln.strip() for ln in log.splitlines() if ln.startswith("[E") and ("[kiln]" in ln or "[service:" in ln)]
    out = {"result": 1, "kind": "lab", "side": side, "sha256": rep.get("exe_sha256", ""), "kiln": rep.get("kiln", ""),
           "date": date or today(), "boot": boot, "boots": 1 + len(earlier_logs), "lab": lab,
           "policy": cfg.get("policy", ""),
           "boot_complete": bool(re.search(r"\] boot complete", log)), "core_errors": errs[:20],
           "values": values, "services": {}}
    for svc, mods in services.items():
        line = loaded_line(log, svc)
        out["services"][svc] = {"loaded": bool(line), "loaded_line": line,
                                "tests": {mod: test_result(k, log, mod) for mod in mods}}
    return out


def carry(old_rec, date, evidence, level="lab"):
    """A result file that carries the levels an earlier record of this exe proved (its format-1 maps, e.g. from git
    history) to the names that still resolve to the same values."""
    return {"result": 1, "kind": "carry", "side": old_rec.get("side", ""), "sha256": old_rec["sha256"], "date": date,
            "level": level, "evidence": evidence,
            "values": {s: dict(old_rec.get(s, {})) for s in SECTIONS}}


def _core_agrees(rec, res, svc):
    """[mismatches] between the offline resolve in the record and what the running core resolved, for one service."""
    bad = []
    e = rec["services"][svc]
    vals = res["values"]
    for section in SECTIONS:
        for name, level in e.get(section, {}).items():
            ok = level != "unresolved"
            core = vals.get(section, {}).get(name)
            if core is None:
                bad.append(f"{section[:-1]} {name}: not in the core's report")
            elif section == "features" or (section == "symbols" and name.startswith("@")):
                if bool(core) != ok:
                    bad.append(f"{section[:-1]} {name}: core {'on' if core else 'off'}, offline "
                               f"{'resolved' if ok else 'unresolved'}")
            elif not ok:
                if core is not False:
                    bad.append(f"{section[:-1]} {name}: core resolved {core}, offline unresolved")
            elif core is False:
                bad.append(f"{section[:-1]} {name}: core unresolved, offline {rec[section].get(name)}")
            elif isinstance(core, str) and _norm(core) != _norm(rec[section][name]):
                bad.append(f"{section[:-1]} {name}: core {core}, offline {rec[section][name]}")
    return bad


def _raise(e, level, date, evidence, only=None):
    """Raise a service and its resolved names to `level` (never lowers: seen stays seen)."""
    rank = {lv: i for i, lv in enumerate(LEVELS)}
    n = 0
    for section in SECTIONS:
        for name, cur in e.get(section, {}).items():
            if cur == "unresolved" or (only is not None and (section, name) not in only):
                continue
            if rank[cur] < rank[level]:
                e[section][name] = level
                n += 1
    if rank[e["level"]] <= rank[level]:
        e["level"], e["date"], e["evidence"] = level, date, evidence
    return n


def lab_evidence(results, svc, passed=True):
    parts = []
    for r in results:
        s = r["services"][svc]
        tests = ", ".join(f"{m} {t['passed']}/{t['failed']}" for m, t in s["tests"].items())
        n = r.get("boots", 1)
        where = f"boot {r['boot']}" if n == 1 else f"{n} boots of {r['boot']}"
        parts.append(f"{tests} ({where})")
    labs = sorted({r["lab"] for r in results if r.get("lab")})
    pol = sorted({r["policy"] for r in results if r.get("policy")})
    n = sum(r.get("boots", 1) for r in results)
    return (f"lab {', '.join(labs) or '?'}, policy {', '.join(pol) or '?'}, {n} boot{'s' if n > 1 else ''}, "
            f"Kiln {results[-1].get('kiln', '?')}, {max(r['date'] for r in results)}: " + "; ".join(parts) +
            " (passed/failed)" + ("; the core resolved the same values as the offline resolve" if passed else ""))


def apply(rec, results):
    """Record lab results into a format-2 record. -> (applied lines, failure lines). A service rises to lab only when
    every result that names it shows it loaded, every listed test mod finished with no failure, and the core resolved
    the same value for each of its names; else nothing about it changes."""
    if rec.get("record") != RECORD:
        raise SystemExit("apply: the record is format 1; run --refresh first")
    done, failed = [], []
    by_svc = {}
    for res in results:
        if res.get("result") != 1:
            raise SystemExit("apply: not a result file (result: 1)")
        if res.get("sha256") != rec["sha256"]:
            raise SystemExit(f"apply: result for {res.get('sha256')}, record for {rec['sha256']}")
        if res.get("kind") == "carry":
            only = set()
            for section in SECTIONS:
                for name, v in res["values"].get(section, {}).items():
                    if section == "features":
                        if v and rec["features"].get(name):
                            only.add((section, name))
                    elif name in rec.get(section, {}) and _norm(v) == _norm(rec[section][name]):
                        only.add((section, name))
            for svc, e in rec["services"].items():
                mine = {(s, n) for s in SECTIONS for n in e.get(s, {})} & only
                if mine:
                    n = _raise(e, res["level"], res["date"], res["evidence"], only=mine)
                    done.append(f"{svc}: {n} name(s) to {res['level']} (carried, {len(mine)} with the same value)")
            continue
        for svc in res.get("services", {}):
            by_svc.setdefault(svc, []).append(res)
    for svc, rs in by_svc.items():
        if svc not in rec["services"]:
            failed.append(f"{svc}: no such service in the record")
            continue
        why = []
        for r in rs:
            s = r["services"][svc]
            if not r.get("boot_complete"):
                why.append(f"boot {r['boot']}: boot did not complete")
            if not s.get("loaded"):
                why.append(f"boot {r['boot']}: the service did not load")
            if not s.get("tests"):
                why.append(f"boot {r['boot']}: no test mod")
            for mod, t in s.get("tests", {}).items():
                if not t.get("finished"):
                    why.append(f"boot {r['boot']}: {mod} did not finish: " + "; ".join(t.get("fails", [])[:3]))
                elif t.get("failed"):
                    why.append(f"boot {r['boot']}: {mod} {t['passed']}/{t['failed']}: " + "; ".join(t.get("fails", [])[:5]))
            for b in _core_agrees(rec, r, svc):
                why.append(f"boot {r['boot']}: {b}")
        if why:
            e = rec["services"][svc]
            failed.append(f"{svc}: stays {e['level']}: " + " | ".join(why))
            if e["level"] == "static":  # say what ran; the level and its date stay those of the offline resolve
                e["evidence"] = ("resolved offline; not lab: " + lab_evidence(rs, svc, passed=False) + "; failed: " +
                                 " | ".join(why))[:2000]
            continue
        e = rec["services"][svc]
        n = _raise(e, "lab", max(r["date"] for r in rs), lab_evidence(rs, svc))
        done.append(f"{svc}: lab, {n} name(s) raised ({e['evidence']})")
    return done, failed


# ---- holds ----
# A record's "holds" (docs/kiln/sigport.md "Holds", since 0.2.0-dev.32.5): what the core keeps off on that exe although
# its names resolve. [{"feature": NAME, "reason": R} | {"capability": NAME, "reason": R}, ...], sorted by name, each
# name once; absent means none. A feature hold names a sigdb feature of the side (native/core/src/sigdb.cpp: off in
# sigdb, its kiln.caps row held); a capability hold a kiln.caps row that is no sigdb feature (a service's own row, a
# managed row: the row held, KilnApi.feature() and kiln_caps_held() say so to its service).

HOLD_KINDS = ("feature", "capability")
CAP_NAME = re.compile(r"[A-Za-z0-9._/-]{1,96}")       # kiln.caps' name rule (caps.cpp name_ok)
CAP_ROOTS = (REPO / "native", REPO / "managed", REPO / "docs" / "kiln")
CAP_SUFFIXES = {".cpp", ".h", ".hpp", ".c", ".inl", ".inc", ".cs", ".md"}
CAP_SKIP = {"tests", "test", "build", "bin", "obj", "node_modules", "third_party"}


def holdable_features(side, symbols_dir=SYMBOLS):
    """Every name a feature hold may name on `side`, as the core's resolver has them (sigdb.cpp feature_names): the
    features of <side>.json and its composed .d set, and "sig/<symbol>" of every described symbol."""
    names = set()
    for _svc, doc in definition_files(side, symbols_dir):
        names.update(doc.get("features", {}))
        names.update(f"sig/{n}" for n, d in doc.get("symbols", {}).items() if isinstance(d, dict) and "sig" in d)
        names.update(f"sig/{n}" for n in doc.get("sigs", {}))
    return names


class CapabilityNames:
    """Whether Kiln names a capability row: a string literal "<name>" in its native or managed code outside tests, or
    `<name>` in its docs. Catches a misspelt hold; a row in neither place should get its line in
    docs/kiln/services/caps.md. The files are read once, at the first question."""

    def __init__(self, roots=None):
        self.roots = [Path(r) for r in (roots or CAP_ROOTS)]
        self.texts = None
        self.code = None

    def _read(self):
        if self.texts is None:
            self.texts, self.code = [], []
            for root in self.roots:
                for p in sorted(root.rglob("*")):
                    rel = p.relative_to(root).parts
                    if (p.suffix in CAP_SUFFIXES and p.is_file() and
                            not any(x in CAP_SKIP or x.endswith("Tests") or ".Tests" in x for x in rel[:-1])):
                        text = p.read_text(encoding="utf-8", errors="replace")
                        self.texts.append(text)
                        if p.suffix != ".md":
                            self.code.append(text)

    def known(self, name):
        self._read()
        return any(f'"{name}"' in t or f"`{name}`" in t for t in self.texts)

    def asked(self, name):
        """Kiln's code (not a test, not a doc) asks for the qualification `name`: the string literal "qualified/<name>",
        or a "qualified/<name>/... literal a service completes with a value (KilnApi.feature)."""
        self._read()
        return any(f'"qualified/{name}"' in t or f'"qualified/{name}/' in t for t in self.code)


def hold_name_problem(kind, name, features, caps):
    """Why `name` cannot be held as `kind` on a side whose holdable features are `features`, or None."""
    if kind == "feature":
        return None if name in features else "no feature of this side (a capability row is held as capability:NAME)"
    if not CAP_NAME.fullmatch(name):
        return "not a capability name (1 to 96 bytes of A-Z a-z 0-9 . _ / -)"
    if name in features:
        return f"a sigdb feature of this side; hold it as feature:{name}"
    if not caps.known(name):
        return ("no row of that name in Kiln's sources or docs (a typo? a real row gets its line in "
                "docs/kiln/services/caps.md)")
    return None


def hold_entry(h):
    """(kind, name) of a well-formed hold entry, else None."""
    if not isinstance(h, dict):
        return None
    kinds = [k for k in HOLD_KINDS if k in h]
    return (kinds[0], h[kinds[0]]) if len(kinds) == 1 and isinstance(h[kinds[0]], str) and h[kinds[0]] else None


def hold_problems(holds, features, caps):
    """[problem] of a record's "holds" (check's lines, without the record's tag)."""
    if not isinstance(holds, list):
        return ["holds is not a list"]
    out, seen = [], set()
    for i, h in enumerate(holds):
        if not isinstance(h, dict):
            out.append(f"holds[{i}] is not an object")
            continue
        kinds = [k for k in HOLD_KINDS if k in h]
        if not kinds:
            out.append(f"holds[{i}] names neither a feature nor a capability")
            continue
        if len(kinds) > 1:
            out.append(f"holds[{i}] names a feature and a capability (one per entry)")
            continue
        kind, name = kinds[0], h[kinds[0]]
        if not isinstance(name, str):
            out.append(f"holds[{i}]: {kind} is not a string")
            continue
        if not name:
            out.append(f"holds[{i}]: {kind} is empty")
            continue
        tag = f"hold {kind} {name}"
        out += [f"{tag}: unknown key {k}" for k in sorted(set(h) - {kind, "reason"})]
        if not isinstance(h.get("reason"), str) or not h["reason"].strip():
            out.append(f"{tag}: no reason (the player-facing why)")
        why = hold_name_problem(kind, name, features, caps)
        if why:
            out.append(f"{tag}: {why}")
        if name in seen:
            out.append(f"hold {name}: held twice")
        seen.add(name)
    return out


def hold_text(holds):
    """'2 holds (capability ai.target, feature tools.build_area)', '' for none."""
    names = [f"{e[0]} {e[1]}" for e in (hold_entry(h) for h in holds or []) if e]
    return f"{len(names)} hold{'s' if len(names) != 1 else ''} ({', '.join(names)})" if names else ""


def with_holds(rec, holds):
    """`rec` with "holds" right after "note" (sorted by name), or without the key when there are none."""
    out = {}
    for k, v in rec.items():
        if k == "holds":
            continue
        out[k] = v
        if k == "note" and holds:
            out["holds"] = sorted(holds, key=lambda h: (hold_entry(h) or ("", ""))[1])
    if holds and "holds" not in out:
        out["holds"] = sorted(holds, key=lambda h: (hold_entry(h) or ("", ""))[1])
    return out


def parse_hold(spec):
    """'[feature:|capability:]NAME=REASON' -> (kind, name, reason); a bare NAME is a feature. ValueError on no '='."""
    name, eq, reason = spec.partition("=")
    if not eq:
        raise ValueError("is not [feature:|capability:]NAME=REASON")
    kind, colon, rest = name.partition(":")
    if colon and kind in HOLD_KINDS:
        return kind, rest, reason
    return "feature", name, reason


def parse_unhold(spec):
    """'[feature:|capability:]NAME' -> (kind or None, name)."""
    kind, colon, rest = spec.partition(":")
    return (kind, rest) if colon and kind in HOLD_KINDS else (None, spec)


def change_holds(holds, add, remove, features, caps):
    """(new holds, [log lines]) from --hold specs `add` and --unhold specs `remove`; ValueError names the first bad one."""
    holds = list(holds or [])
    lines = []
    names = {}
    for spec in add:
        kind, name, reason = parse_hold(spec)
        if not reason.strip():
            raise ValueError(f"--hold {kind} {name}: no reason (the player-facing why)")
        why = hold_name_problem(kind, name, features, caps)
        if why:
            raise ValueError(f"--hold {kind} {name}: {why}")
        if name in names:
            raise ValueError(f"--hold {name}: held twice in one call")
        names[name] = kind
        holds = [h for h in holds if (hold_entry(h) or ("", ""))[1] != name]
        holds.append({kind: name, "reason": reason})
        lines.append(f"hold     {kind} {name}: {reason}")
    for spec in remove:
        kind, name = parse_unhold(spec)
        if name in names:
            raise ValueError(f"--unhold {name}: both held and unheld in one call")
        match = [h for h in holds if hold_entry(h) and hold_entry(h)[1] == name and kind in (None, hold_entry(h)[0])]
        if not match:
            raise ValueError(f"--unhold: {kind or 'feature'} {name} is not held")
        holds = [h for h in holds if h not in match]
        lines.append(f"unhold   {hold_entry(match[0])[0]} {name}")
    return holds, lines


# ---- qualified ----
# A record's "qualified" (docs/kiln/sigport.md "Qualified on this build", since 0.2.0-dev.32.15): what Kiln qualified on
# that exe beyond its names resolving, by name, as data instead of an exe-hash list in a service. {NAME: {"level",
# "date", "evidence", "with"?}}, sorted by name, absent means none. The core answers KilnApi.feature("qualified/NAME")
# from it (native/core/src/sigdb.cpp), and "qualified/NAME/VALUE" for each value of "with" (a peer build and a digest).

QUAL_NAME = re.compile(r"[A-Za-z0-9._-]{1,96}")       # the core's rule (config.cpp build_qualifications): no '/'
QUAL_VALUE = re.compile(r"[A-Za-z0-9._:/-]{1,256}")
QUAL_KEYS = ("level", "date", "evidence", "with")


def qualified_problems(qualified, caps):
    """[problem] of a record's "qualified" (check's lines, without the record's tag)."""
    if not isinstance(qualified, dict):
        return ["qualified is not an object"]
    out = []
    for name, e in qualified.items():
        tag = f"qualified {name}"
        if not QUAL_NAME.fullmatch(name):
            out.append(f"{tag}: no qualification name (1 to 96 bytes of A-Z a-z 0-9 . _ -)")
            continue
        if not isinstance(e, dict):
            out.append(f"{tag}: not an object")
            continue
        out += [f"{tag}: unknown key {k}" for k in sorted(set(e) - set(QUAL_KEYS))]
        if e.get("level") not in LEVELS:
            out.append(f"{tag}: level {e.get('level')!r} is not one of {', '.join(LEVELS)}")
        if not re.fullmatch(r"\d{4}-\d\d-\d\d", str(e.get("date", ""))):
            out.append(f"{tag}: date {e.get('date')!r} is not YYYY-MM-DD")
        if not isinstance(e.get("evidence"), str) or not e["evidence"].strip():
            out.append(f"{tag}: no evidence line")
        if "with" in e:
            w = e["with"]
            if not isinstance(w, list) or not all(isinstance(v, str) and QUAL_VALUE.fullmatch(v) for v in w):
                out.append(f"{tag}: with is not a list of values (1 to 256 bytes of A-Z a-z 0-9 . _ - : /)")
            elif not w:
                out.append(f"{tag}: an empty with (leave the key out)")
            elif w != sorted(set(w)):
                out.append(f"{tag}: with is not sorted, or names a value twice")
        if not caps.asked(name):
            out.append(f"{tag}: not asked for in Kiln's code (no \"qualified/{name}\" outside tests: a typo?)")
    return out


def qualified_twice(text):
    """[problem] for a record's text that gives a "qualified" name, or "qualified" itself, twice: json keeps the last,
    the core qualifies none of them (native/core/src/config.cpp build_qualifications)."""
    twice = {}

    def hook(pairs):
        d = dict(pairs)
        if len(d) != len(pairs):
            seen = set()
            twice[id(d)] = sorted({k for k, _v in pairs if k in seen or seen.add(k)})
        return d

    rec = json.loads(text, object_pairs_hook=hook)
    if not isinstance(rec, dict):
        return []
    out = ["qualified is given twice"] if "qualified" in twice.get(id(rec), []) else []
    q = rec.get("qualified")
    return out + [f"qualified {n}: given twice" for n in twice.get(id(q), [])]


def qualified_text(qualified):
    """'2 qualified (markers.map_pair, tools.carve)', '' for none."""
    names = sorted(qualified or {}) if isinstance(qualified, dict) else []
    return f"{len(names)} qualified ({', '.join(names)})" if names else ""


def with_qualified(rec, qualified):
    """`rec` with "qualified" right after "holds" (or "note"), sorted by name, or without the key when there is none."""
    after = "holds" if "holds" in rec else "note"
    out = {}
    for k, v in rec.items():
        if k == "qualified":
            continue
        out[k] = v
        if k == after and qualified:
            out["qualified"] = {n: qualified[n] for n in sorted(qualified)}
    if qualified and "qualified" not in out:
        out["qualified"] = {n: qualified[n] for n in sorted(qualified)}
    return out


def main_qualify(argv):
    ap = argparse.ArgumentParser(
        prog="build_record.py qualify",
        description="add, replace or drop what a build record qualifies on its exe (docs/kiln/sigport.md "
                    "\"Qualified on this build\"); no exe needed, the record names it")
    ap.add_argument("side", choices=["server", "client"])
    ap.add_argument("sha256", help="the exe's sha256 (the record's file name)")
    ap.add_argument("name", nargs="?", help="what is qualified: the name its service asks for (\"qualified/NAME\")")
    ap.add_argument("--level", help="static, lab or seen: what the qualification rests on")
    ap.add_argument("--date", help="YYYY-MM-DD of that run (default today)")
    ap.add_argument("--evidence", help="one line: what was measured or run on this exe, and what it showed")
    ap.add_argument("--with", dest="values", action="append", default=[], metavar="VALUE",
                    help="a value it holds with (a peer build and a digest, <a>/<b>); repeat")
    ap.add_argument("--drop", action="append", default=[], metavar="NAME", help="drop an entry; repeat")
    ap.add_argument("--builds", default=str(BUILDS), help=argparse.SUPPRESS)
    ap.add_argument("--symbols", default=str(SYMBOLS), help=argparse.SUPPRESS)
    ap.add_argument("--capability-root", action="append", help=argparse.SUPPRESS)
    # intermixed: before Python 3.13 (Ubuntu 24.04 has 3.12) parse_args refuses the optional NAME after an option
    a = ap.parse_intermixed_args(argv)
    path = record_path(a.side, a.sha256, a.builds)
    if not path.is_file():
        ap.error(f"no record {path}")
    rec = json.loads(path.read_text(encoding="utf-8"))
    qualified = dict(rec.get("qualified") or {})
    lines = []
    if not a.name and not a.drop:
        ap.error("give a name or --drop NAME")
    if a.name:
        caps = CapabilityNames(a.capability_root)
        if not QUAL_NAME.fullmatch(a.name):
            ap.error(f"{a.name}: no qualification name (1 to 96 bytes of A-Z a-z 0-9 . _ -)")
        if not caps.asked(a.name):
            ap.error(f"{a.name}: not asked for in Kiln's code (no \"qualified/{a.name}\" outside tests: a typo?)")
        if a.level not in LEVELS:
            ap.error(f"--level {a.level}: one of {', '.join(LEVELS)}")
        if not (a.evidence or "").strip():
            ap.error("--evidence: one line saying what was measured or run on this exe")
        date = a.date or today()
        if not re.fullmatch(r"\d{4}-\d\d-\d\d", date):
            ap.error(f"--date {date}: not YYYY-MM-DD")
        for v in a.values:
            if not QUAL_VALUE.fullmatch(v):
                ap.error(f"--with {v}: not a value (1 to 256 bytes of A-Z a-z 0-9 . _ - : /)")
        if len(set(a.values)) != len(a.values):
            ap.error("--with: a value given twice")
        if a.name in a.drop:
            ap.error(f"{a.name}: both qualified and dropped in one call")
        entry = {"level": a.level, "date": date, "evidence": a.evidence.strip()}
        if a.values:
            entry["with"] = sorted(a.values)
        lines.append(f"{'replace ' if a.name in qualified else 'qualify '} {a.name} ({a.level})"
                     + (f" with {len(a.values)} value(s)" if a.values else ""))
        qualified[a.name] = entry
    for name in a.drop:
        if name not in qualified:
            ap.error(f"--drop: {name} is not qualified on this record")
        del qualified[name]
        lines.append(f"drop     {name}")
    rec = with_qualified(rec, qualified)
    write(path, rec)
    for ln in lines:
        print(ln)
    print(f"{path}: {qualified_text(rec.get('qualified')) or 'nothing qualified'}")
    return 0


# ---- check ----

def _steam_build_key(record):
    build = record.get("steam_build")
    return build if type(build) is int else 0


def newest(records):
    """The record of the newest build: highest steam_build (a record without one counts as oldest)."""
    return max(records, key=lambda r: (_steam_build_key(r[1]), r[0].name))


def lost_qualifications(verified):
    """Find even long-standing omissions, without claiming old evidence applies to a new executable."""
    if len(verified) < 2:
        return {}
    _, current = newest(verified)
    current_build = current.get("steam_build")
    names = current.get("qualified", {})
    if type(current_build) is not int or not isinstance(names, dict):
        return {}  # qualified_problems reports the malformed record.
    last = {}
    for _, record in verified:
        build = record.get("steam_build")
        prior = record.get("qualified", {})
        if type(build) is not int or build >= current_build or not isinstance(prior, dict):
            continue
        for name in prior.keys() - names.keys():
            last[name] = max(last.get(name, 0), build)
    return last


def vfx_catalog_problem(svn, catalog):
    """The managed VFX reader requires the running data build in the TSV header."""
    try:
        with catalog.open(encoding="utf-8-sig") as stream:
            header = next((line for line in stream if line.startswith("#")), "")
    except (OSError, UnicodeError) as e:
        return f"cannot read game VFX parameter catalog {catalog.name}: {e}"
    # Match VfxLayouts.DataBuildsOf, including the end of the list and Int32 range.
    marker = re.search(r"\bsvn=([0-9]+(?:,[0-9]+)*)(?=[;)\s]|$)", header)
    if (type(svn) is int and 0 < svn <= 2147483647 and marker
            and any(x.lstrip("0") == str(svn) for x in marker[1].split(","))):
        return None
    return (f"game VFX parameter catalog {catalog.name} does not cover data build {svn}. "
            "Regenerate with tools/kfc/kfc.py vfx-params using the matching client. "
            "Keep earlier builds only if all rows match.")


def _strip_cpp_comments(text):
    text = re.sub(r"/\*.*?\*/", "", text, flags=re.S)
    return re.sub(r"//[^\n]*", "", text)


def _held_names(record):
    holds = record.get("holds")
    if not isinstance(holds, list):
        return set()
    return {
        h[k]
        for h in holds
        if isinstance(h, dict)
        for k in HOLD_KINDS
        if isinstance(h.get(k), str)
    }


def _lifetime_qualified(side, record, symbols_dir):
    """True when world.entity_incarnation is qualified for `record` and not held."""
    if record.get("verified") is not True or "world.entity_incarnation" in _held_names(record):
        return False
    if record.get("features", {}).get("world.entity_incarnation") is False:
        return False
    if "world.entity_incarnation" in (record.get("qualified") or {}):
        return True
    if side != "server":
        return False
    frag = Path(symbols_dir) / "server.d" / "entity-lifetime.json"
    if not frag.is_file():
        return False
    try:
        doc = json.loads(frag.read_text(encoding="utf-8"))
    except (OSError, UnicodeError, json.JSONDecodeError):
        return False
    builds = doc.get("features", {}).get("world.entity_incarnation", {}).get("qualification", {}).get("builds", [])
    return any(b.get("exe_sha256") == record.get("sha256") for b in builds)


# The upload parser's result at +8 on each qualified build: isNewCharacter, or hasEntity where ParseUpload inverts it
# itself. Name a new build here only after reading both functions in its executable.
SERVER_CHARACTER_RESULTS = {26404334: 'IsNew', 26430253: 'IsNew', 27054986: 'IsNew', 27094742: 'IsNew',
                 27235125: 'HasEntity', 27410843: 'HasEntity'}


def server_character_upload_result_problem(sha, steam_build, wire_path, defs_path=None, require_sha=True):
    """native/services/characters/server_wire.h upload_result must classify verified server builds and keep Unknown refusal."""
    wire_path = Path(wire_path)
    try:
        src = wire_path.read_text(encoding="utf-8")
    except (OSError, UnicodeError) as e:
        return f"cannot read server character wire classifier {wire_path.name}: {e}"
    m = re.search(
        r"constexpr\s+UploadResult\s+upload_result\s*\(\s*std::string_view\s+sha\s*\)\s*\{(?P<body>.*?)\n\}",
        src,
        re.S,
    )
    if not m:
        return f"server character wire classifier {wire_path.name} is missing upload_result(std::string_view sha)."
    body = _strip_cpp_comments(m.group("body"))
    tail = re.search(r"return\s+UploadResult::Unknown\s*;\s*$", body)
    if not tail:
        return f"server character wire classifier {wire_path.name} upload_result must end with return UploadResult::Unknown."
    head = body[:tail.start()]
    branch_re = re.compile(
        r"if\s*\((?P<cond>[^)]+)\)\s*return\s+UploadResult::(?P<kind>HasEntity|IsNew)\s*;",
        re.S,
    )
    classified = {}
    pos = 0
    for branch in branch_re.finditer(head):
        if head[pos:branch.start()].strip():
            return (f"server character wire classifier {wire_path.name} upload_result must contain exact SHA-256 "
                    "classification branches followed only by return UploadResult::Unknown.")
        pos = branch.end()
        parts = [p.strip() for p in branch.group("cond").split("||")]
        if not parts or not all(re.fullmatch(r'sha\s*==\s*"([0-9a-f]{64})"', p) for p in parts):
            return (f"server character wire classifier {wire_path.name} upload_result {branch.group('kind')} "
                    "branch must list exact 64-hex SHA-256 matches only.")
        for part in parts:
            entry = re.search(r'"([0-9a-f]{64})"', part).group(1)
            if entry in classified:
                return f"server character wire classifier {wire_path.name} upload_result lists {entry[:12]}... twice."
            classified[entry] = branch.group("kind")
    if head[pos:].strip():
        return (f"server character wire classifier {wire_path.name} upload_result must contain exact SHA-256 "
                "classification branches followed only by return UploadResult::Unknown.")
    if require_sha:
        if not isinstance(sha, str) or len(sha) != 64 or sha not in classified:
            tag = f"{steam_build} ({sha[:12]}...)" if isinstance(sha, str) and len(sha) >= 12 else str(steam_build)
            return (f"server character upload_result allowlist (native/services/characters/server_wire.h) does not classify "
                    f"server build {tag}. Verify ParseUpload/Reassemble HasEntity vs IsNew semantics on the archived exe "
                    "and update upload_result, SERVER_CHARACTER_RESULTS in tools/sigport/build_record.py, and "
                    "native/services/characters/tests/server_characters_sigdb_test.py.")
        measured = SERVER_CHARACTER_RESULTS.get(steam_build)
        actual = classified[sha]
        if measured is None:
            return (f"server {steam_build}: no measured parser result. Check ParseUpload and Reassemble and add "
                    "the result to SERVER_CHARACTER_RESULTS in tools/sigport/build_record.py before qualifying this build.")
        if actual != measured:
            return (f"server {steam_build}: upload_result in {wire_path.name} returns {actual}, "
                    f"but ParseUpload and Reassemble require {measured}.")
    if defs_path is not None and Path(defs_path).is_file():
        try:
            doc = json.loads(Path(defs_path).read_text(encoding="utf-8"))
        except (OSError, UnicodeError, json.JSONDecodeError) as e:
            return f"cannot read {Path(defs_path).name}: {e}"
        builds = doc.get("features", {}).get("characters.server", {}).get("qualification", {}).get("builds", [])
        missing = [
            f"{b.get('steam_build', '?')} ({str(b.get('exe_sha256', ''))[:12]}...)"
            for b in builds
            if b.get("exe_sha256") not in classified
        ]
        if missing:
            return (f"server character upload_result allowlist (native/services/characters/server_wire.h) is missing "
                    f"qualified server build(s) {', '.join(missing)}. Verify ParseUpload/Reassemble semantics and "
                    "update upload_result, SERVER_CHARACTER_RESULTS in tools/sigport/build_record.py, and "
                    "native/services/characters/tests/server_characters_sigdb_test.py.")
        for b in builds:
            build = b.get("steam_build")
            measured = SERVER_CHARACTER_RESULTS.get(build)
            actual = classified[b["exe_sha256"]]
            if measured is None:
                return (f"server {build}: no measured parser result. Check ParseUpload and Reassemble and add "
                        "the result to SERVER_CHARACTER_RESULTS in tools/sigport/build_record.py before qualifying this build.")
            if actual != measured:
                return (f"server {build}: upload_result in {wire_path.name} returns {actual}, "
                        f"but ParseUpload and Reassemble require {measured}.")
    return None


def placement_origins_profile_problem(side, steam_build, source_path, require_build=True):
    """native/services/world/placement_origins.cpp profile_has_origins must list the verified build's exact profile."""
    if require_build and (side not in ("server", "client") or type(steam_build) is not int or steam_build <= 0):
        return f"invalid placement origins check target: {side} {steam_build!r}"
    source_path = Path(source_path)
    try:
        src = source_path.read_text(encoding="utf-8")
    except (OSError, UnicodeError) as e:
        return f"cannot read placement origin gate {source_path.name}: {e}"
    m = re.search(r"bool\s+profile_has_origins\s*\(\s*\)\s*\{(?P<body>.*?)\n\}", src, re.S)
    if not m:
        return f"placement origin gate {source_path.name} is missing profile_has_origins()."
    body = _strip_cpp_comments(m.group("body"))
    gate = re.search(
        r"return\s+engine->identity\(&image\)\s*==\s*KILN_OK\s*&&\s*image\.status\s*==\s*KILN_ENGINE_EXACT\s*&&\s*\((?P<cond>.*?)\)\s*;\s*$",
        body,
        re.S,
    )
    if not gate:
        return f"placement origin gate {source_path.name} profile_has_origins() must return behind KILN_ENGINE_EXACT."
    for ret in re.finditer(r"\breturn\s+([^;]+);", body[:gate.start()]):
        if ret.group(1).strip() != "false":
            return f"placement origin gate {source_path.name} profile_has_origins() must not return early except false."
    parts = [p.strip() for p in gate.group("cond").split("||")]
    exact = re.compile(
        r'std::strncmp\s*\(\s*image\.profile_id\s*,\s*"(enshrouded-(?:server|client)-\d+)"\s*,\s*sizeof\s+image\.profile_id\s*\)\s*==\s*0'
    )
    if not parts or not all(exact.fullmatch(p) for p in parts):
        return f"placement origin gate {source_path.name} profile_has_origins() must match exact profile IDs only."
    profiles = set()
    for p in parts:
        name = exact.fullmatch(p).group(1)
        if name in profiles:
            return f"placement origin gate {source_path.name} profile_has_origins() lists {name} twice."
        profiles.add(name)
    if require_build:
        want = f"enshrouded-{side}-{steam_build}"
        if want not in profiles:
            return (f"placement origins profile allowlist (native/services/world/placement_origins.cpp) does not list "
                    f"{want}. Verify ECS read layout, world constants and CurrentTransform on the archived exe and "
                    "update profile_has_origins() and placement_origins_boundary_test.cpp.")
    return None


def owned_entity_profile_problem(side, steam_build, source_path, require_build=True):
    """Check the exact server or hosted client profile used by owned transient spawns."""
    if require_build and (side not in ("server", "client") or type(steam_build) is not int or steam_build <= 0):
        return f"invalid owned entity profile check target: {side} {steam_build!r}"
    source_path = Path(source_path)
    try:
        src = source_path.read_text(encoding="utf-8")
    except (OSError, UnicodeError) as e:
        return f"cannot read owned entity qualification {source_path.name}: {e}"
    # A comment in the expression can itself contain a semicolon.
    src = _strip_cpp_comments(src)
    m = re.search(r"QualificationForProfile\s*\([^)]*\)\s*=>(?P<body>.*?);", src, re.S)
    if not m:
        return f"owned entity qualification {source_path.name} is missing QualificationForProfile."
    body = m.group("body")
    expr = re.fullmatch(r"\s*\((?P<cond>[^?]+)\)\s*\?.*:\s*OwnedSpawnQualification\.None\s*", body, re.S)
    if not expr:
        return (f"owned entity qualification {source_path.name} QualificationForProfile must guard exact profiles "
                "before '?' and fail closed to OwnedSpawnQualification.None.")
    parts = [p.strip() for p in expr.group("cond").split("||")]
    exact = re.compile(r'profile\.StartsWith\s*\(\s*"(enshrouded-(?:server|client)-\d+)\\0"u8\s*\)')
    if not parts or not all(exact.fullmatch(p) for p in parts):
        return (f"owned entity qualification {source_path.name} QualificationForProfile must match NUL-terminated "
                "exact server or client profile IDs only.")
    profiles = set()
    for p in parts:
        name = exact.fullmatch(p).group(1)
        if name in profiles:
            return f"owned entity qualification {source_path.name} QualificationForProfile lists {name} twice."
        profiles.add(name)
    if require_build:
        want = f"enshrouded-{side}-{steam_build}"
        if want not in profiles:
            return (f"owned entity transient-spawn profile allowlist (managed/services/Kiln.Saves/OwnedEntityRuntime.cs) "
                    f"does not list {want}. Verify CreateEntity, DestroyEntity and DoNotSave on the archived {side} exe, "
                    "confirm save exclusion across restarts and update QualificationForProfile() and OwnedRestoreClaimsTests.cs.")
    return None


def production_allowlist_problems(side, record, symbols_dir=SYMBOLS, repo=REPO):
    """Check hardcoded per-build production allowlists against the newest verified build record."""
    problems = []
    repo = Path(repo)
    held = _held_names(record)
    steam_build = record.get("steam_build")
    sha = record.get("sha256")
    if side == "server":
        require_sha = record.get("features", {}).get("characters.server") is True and "characters.server" not in held
        p = server_character_upload_result_problem(
            sha,
            steam_build,
            repo / "native/services/characters/server_wire.h",
            Path(symbols_dir) / "server.d/server-characters.json",
            require_sha=require_sha,
        )
        if p:
            problems.append(p)
    require_lifetime_build = (
        type(steam_build) is int
        and steam_build > 0
        and (repo / "sigdb" / "engine" / side / f"{steam_build}.json").is_file()
        and _lifetime_qualified(side, record, symbols_dir)
    )
    p = placement_origins_profile_problem(
        side,
        steam_build,
        repo / "native/services/world/placement_origins.cpp",
        require_build=require_lifetime_build,
    )
    if p:
        problems.append(p)
    p = owned_entity_profile_problem(
        side,
        steam_build,
        repo / "managed/services/Kiln.Saves/OwnedEntityRuntime.cs",
        require_build=require_lifetime_build,
    )
    if p:
        problems.append(p)
    return problems


# Non-feature "qualified/<name>" guards that native code asks for but are intentionally unqualified on current builds.
# Each entry names why it stays off; adding a new guard without qualifying it on the verified build fails check().
UNQUALIFIED_GUARDS = {
    "dllmod.binding": "its one binding is compiled for client 26430625's addresses, which no other build has",
}
_NATIVE_QUAL_SKIP = {"tests", "test", "third_party", "spikes", "build"}
_NATIVE_QUAL_EXTS = {".cpp", ".h", ".hpp", ".c", ".inl", ".inc"}
_QUAL_LITERAL_RE = re.compile(r'"qualified/([A-Za-z0-9._-]{1,96})(?:"|/)')
_QUAL_DYNAMIC_RE = re.compile(r'"qualified/(?:%s)?"')
_STR_LITERAL_RE = re.compile(r'"([A-Za-z0-9._-]{1,96})"')


def _native_asked_qualifications(repo, known_features):
    """{name: [rel_path, ...]} for every "qualified/<name>" asked in non-test native/ code (comments stripped)."""
    native_dir = Path(repo) / "native"
    if not native_dir.is_dir():
        return {}
    asked = {}
    for p in sorted(native_dir.rglob("*")):
        if not p.is_file() or p.suffix not in _NATIVE_QUAL_EXTS:
            continue
        rel = p.relative_to(native_dir)
        if any(part in _NATIVE_QUAL_SKIP for part in rel.parts[:-1]):
            continue
        txt = _strip_cpp_comments(p.read_text(encoding="utf-8", errors="replace"))
        rel_str = str(Path("native") / rel)
        for m in _QUAL_LITERAL_RE.finditer(txt):
            asked.setdefault(m.group(1), []).append(rel_str)
        # Outside core (sigdb.cpp/api.cpp), a file that formats "qualified/" dynamically (e.g. nightlight.cpp,
        # skills/look.cpp) asks for the sigdb features named as string literals in that file.
        if (not rel.parts or rel.parts[0] != "core") and _QUAL_DYNAMIC_RE.search(txt):
            for m in _STR_LITERAL_RE.finditer(txt):
                cand = m.group(1)
                if cand in known_features:
                    asked.setdefault(cand, []).append(rel_str)
    return {k: sorted(set(v)) for k, v in asked.items()}


def _inline_qualification_entry(feat_def, sha):
    """(has_qual, entry_or_none, malformed) matching native/core/src/sigdb.cpp parse_qualification."""
    if not isinstance(feat_def, dict) or "qualification" not in feat_def:
        return False, None, False
    q = feat_def["qualification"]
    if not isinstance(q, dict):
        return True, None, True
    raw_builds = q.get("builds") if "builds" in q else [q]
    if not isinstance(raw_builds, list) or not raw_builds:
        return True, None, True
    matched = None
    for b in raw_builds:
        if not isinstance(b, dict):
            return True, None, True
        bsha = b.get("exe_sha256")
        if not isinstance(bsha, str) or not re.fullmatch(r"[0-9a-f]{64}", bsha):
            return True, None, True
        consts = b.get("constants")
        if consts is not None and (
            not isinstance(consts, dict) or any(type(v) is not int for v in consts.values())
        ):
            return True, None, True
        if bsha == sha:
            matched = b
    return True, matched, False


def asked_qualification_problems(side, record, symbols_dir=SYMBOLS, repo=REPO):
    """Fail when non-test native/ code asks for "qualified/<name>" that is not qualified on `record` (newest verified)."""
    if record.get("verified") is not True:
        return []
    symbols_dir = Path(symbols_dir)
    repo = Path(repo)
    side_file = symbols_dir / f"{side}.json"
    if not side_file.is_file():
        return []
    doc = merged(side_file)
    side_features = doc.get("features", {})
    all_features = set(side_features)
    other = "server" if side == "client" else "client"
    other_file = symbols_dir / f"{other}.json"
    if other_file.is_file():
        all_features |= set(merged(other_file).get("features", {}))

    asked = _native_asked_qualifications(repo, side_features)
    if not asked:
        return []
    held = _held_names(record)
    sha = record.get("sha256", "")
    steam_build = record.get("steam_build", "?")
    rec_qual = record.get("qualified") if isinstance(record.get("qualified"), dict) else {}
    rec_features = record.get("features") if isinstance(record.get("features"), dict) else {}
    rec_consts = record.get("constants") if isinstance(record.get("constants"), dict) else {}
    check_guards = symbols_dir.resolve() == (repo / "sigdb" / "symbols").resolve()

    problems = []
    for name, files in sorted(asked.items()):
        if name in held:
            continue
        where = ", ".join(files)
        if name in side_features:
            if rec_features.get(name) is not True:
                continue
            has_q, entry, malformed = _inline_qualification_entry(side_features[name], sha)
            if malformed and name not in rec_qual:
                problems.append(
                    f"asked qualification {name} ({where}): malformed inline qualification for {side} {steam_build}"
                )
                continue
            if entry is not None:
                for cname, want in (entry.get("constants") or {}).items():
                    got = rec_consts.get(cname)
                    if got is None or _norm(got) != (want & 0xFFFFFFFFFFFFFFFF):
                        problems.append(
                            f"asked qualification {name} ({where}): constant {cname} on {side} {steam_build} is "
                            f"{got!r}, not the measured {hex(want)}"
                        )
            elif name not in rec_qual:
                problems.append(
                    f"asked qualification {name} ({where}): not qualified on {side} {steam_build} "
                    "(neither inline qualification nor build record qualified lists this build)"
                )
        elif name not in all_features and check_guards and name not in UNQUALIFIED_GUARDS:
            if name not in rec_qual:
                problems.append(
                    f"asked qualification {name} ({where}): non-feature guard not qualified on {side} {steam_build}"
                )
    return problems


def check(sides=("server", "client"), symbols_dir=SYMBOLS, builds_dir=BUILDS, must_port_list=must_port.LIST,
          capability_roots=None):
    """-> (ok, lines). The newest record of each side must list every declared name once, each with a valid level, and
    every fail-level must-port name of the side (tools/sigport/must_port.json) must be declared and resolved; a warn-level
    one that is not only adds a "  warning: must-port ..." line. A malformed must-port list raises must_port.ListError."""
    ok, lines = True, []
    entries = must_port.load(must_port_list)
    caps = CapabilityNames(capability_roots)
    for side in sides:
        files = sorted((Path(builds_dir) / side).glob("*.json"))
        if not files:
            lines.append(f"FAIL {side}: no build record in {Path(builds_dir) / side}")
            ok = False
            continue
        texts = {p: p.read_text(encoding="utf-8") for p in files}
        recs = [(p, json.loads(texts[p])) for p in files]
        top_path, top = newest(recs)
        # An offline port can be newer than the build players run. External build
        # directories do not have an associated catalog or production sources.
        verified = [(p, r) for p, r in recs if r.get("verified") is True]
        verified_path, verified_issues = None, []
        if Path(builds_dir).resolve() == BUILDS.resolve() and verified:
            verified_path, record = newest(verified)
            vfx_issue = vfx_catalog_problem(record.get("svn"), REPO / "managed/services/Kiln.Vfx/Data/game-vfx-params.tsv")
            if vfx_issue:
                verified_issues.append(vfx_issue)
            verified_issues.extend(production_allowlist_problems(side, record, symbols_dir, REPO))
            verified_issues.extend(asked_qualification_problems(side, record, symbols_dir, REPO))
        features = holdable_features(side, symbols_dir) if any("holds" in r for _p, r in recs) else set()
        for p, r in recs:
            if p != top_path:
                # the core applies the holds and the qualifications of whichever record matches the running exe: every
                # record's are checked
                hp = hold_problems(r["holds"], features, caps) if "holds" in r else []
                hp += qualified_problems(r["qualified"], caps) + qualified_twice(texts[p]) if "qualified" in r else []
                if p == verified_path:
                    hp.extend(verified_issues)
                lines.append(f"{'FAIL' if hp else '    '} {side} {p.stem[:8]}… (steam build {r.get('steam_build', '?')}): "
                             f"superseded by {top_path.stem[:8]}…, skipping symbol checks")
                lines += [f"  {x}" for x in hp]
                ok = ok and not hp
        tag = f"{side} {top_path.stem[:8]}… (steam build {top.get('steam_build', '?')})"
        bad = hold_problems(top["holds"], features, caps) if "holds" in top else []
        bad += qualified_problems(top["qualified"], caps) + qualified_twice(texts[top_path]) if "qualified" in top else []
        if top_path == verified_path:
            bad.extend(verified_issues)
        if top.get("record") != RECORD:
            bad.append(f"record format {top.get('record', 1)}, not {RECORD}: run build_record.py {side} <exe> --refresh")
        declarer, captured = declared_split(side, symbols_dir)
        listed = {s: {} for s in SECTIONS}
        levels = {}
        for svc, e in top.get("services", {}).items():
            if e.get("level") not in LEVELS:
                bad.append(f"{svc}: service level {e.get('level')!r} is not one of {', '.join(LEVELS)}")
            if not re.fullmatch(r"\d{4}-\d\d-\d\d", str(e.get("date", ""))):
                bad.append(f"{svc}: date {e.get('date')!r} is not YYYY-MM-DD")
            if not str(e.get("evidence", "")).strip():
                bad.append(f"{svc}: no evidence line")
            unres = e.get("unresolved", {})
            for section in SECTIONS:
                for name, level in e.get(section, {}).items():
                    if level not in NAME_LEVELS:
                        bad.append(f"{svc}: {section[:-1]} {name}: level {level!r} is not one of {', '.join(NAME_LEVELS)}")
                    levels[level] = levels.get(level, 0) + 1
                    if name in listed[section]:
                        bad.append(f"{section[:-1]} {name} is listed twice ({listed[section][name]}, {svc})")
                    listed[section].setdefault(name, svc)
                    if (level == "unresolved") != (name in unres):
                        bad.append(f"{svc}: {section[:-1]} {name}: " + ("unresolved without a reason"
                                   if level == "unresolved" else "has an unresolved reason but level " + level))
        for section in SECTIONS:
            for name, svc in declarer[section].items():
                if name not in listed[section]:
                    bad.append(f"missing: {section[:-1]} {name} (declared by {svc})")
                elif listed[section][name] != svc:
                    bad.append(f"{section[:-1]} {name} is listed under {listed[section][name]}, declared by {svc}")
            for name, svc in listed[section].items():
                if name not in declarer[section]:
                    bad.append(f"{section[:-1]} {name} is listed under {svc} but sigdb no longer declares it")
        must, must_warn = must_port.record_check(entries, side, declarer, top, tag)
        counts = "; ".join(count_text(declarer, captured, s, sum(1 for n in declarer[s] if n in listed[s])) for s in SECTIONS)
        lv = ", ".join(f"{k} {levels[k]}" for k in NAME_LEVELS if k in levels)
        if bad or must:
            ok = False
            lines.append(f"FAIL {tag}: {counts}; levels {lv or '-'}")
            lines += [f"  {b}" for b in bad + must]
            if any(b not in verified_issues and not b.startswith(("hold", "holds", "qualified")) for b in bad):
                lines.append(f"  fix: python3 tools/sigport/build_record.py {side} <exe> --refresh")
            if any(b.startswith(("hold", "holds")) for b in bad):
                lines.append(f"  fix: python3 tools/sigport/build_record.py {side} <exe> --refresh --hold/--unhold "
                             "(docs/kiln/sigport.md \"Holds\")")
            if any(b.startswith("qualified") for b in bad):
                lines.append(f"  fix: python3 tools/sigport/build_record.py qualify {side} <sha256> NAME ... / --drop NAME "
                             "(docs/kiln/sigport.md \"Qualified on this build\")")
            if must:
                lines.append("  fix: a must-port name (tools/sigport/must_port.json) must stay declared and resolve: port its "
                             "pattern to this build (tools/sigport/port.py), then refresh the record")
        else:
            n = len(must_port.for_side(entries, side))
            ht = hold_text(top.get("holds"))
            qt = qualified_text(top.get("qualified"))
            lines.append(f"ok   {tag}: {counts}; each once, levels {lv}; {n - len(must_warn)} of {n} must-port name(s) resolved"
                         + (f", {len(must_warn)} warn-level one(s) not (a warning, not a failure)" if must_warn else "")
                         + (f"; {ht}" if ht else "") + (f"; {qt}" if qt else ""))
        # a warn-level must-port name that is dropped or unresolved: said, never a failure
        lines += [f"  warning: {w}" for w in must_warn]
        # A missing qualification may be intentional. A static symbol match alone cannot restore it.
        losses = lost_qualifications(verified)
        if losses:
            _, current = newest(verified)
            for name, last in sorted(losses.items()):
                lines.append(f"  warning: qualification {name} absent on {side} {current['steam_build']}, "
                             f"last qualified on {last}. Verify this build before enabling it.")
    return ok, lines


# ---- command line ----

def summary(rec, symbols_dir=SYMBOLS):
    lv = {}
    for e in rec.get("services", {}).values():
        for section in SECTIONS:
            for v in e.get(section, {}).values():
                lv[v] = lv.get(v, 0) + 1
    declarer, captured = declared_split(rec["side"], symbols_dir)
    off = [k for k, v in rec["features"].items() if not v]
    return (f"{len(rec['symbols'])} named symbols, {len(rec['constants'])} constants, "
            f"{len(rec['features']) - len(off)}/{len(rec['features'])} features on (off: {', '.join(off) or '-'}); "
            "declared " + ", ".join(count_text(declarer, captured, s) for s in SECTIONS) +
            "; levels " + ", ".join(f"{k} {lv[k]}" for k in NAME_LEVELS if k in lv) + f"; verified={rec['verified']}"
            + (f"; {hold_text(rec.get('holds'))}" if hold_text(rec.get("holds")) else "")
            + (f"; {qualified_text(rec.get('qualified'))}" if qualified_text(rec.get("qualified")) else ""))


def record_path(side, sha, builds_dir=BUILDS):
    return Path(builds_dir) / side / f"{sha}.json"


def main_check(argv):
    ap = argparse.ArgumentParser(prog="build_record.py check",
                                 description="the newest record of each side lists every declared name, once, with a level")
    ap.add_argument("sides", nargs="*", choices=["server", "client"], default=None)
    ap.add_argument("--symbols", default=str(SYMBOLS), help=argparse.SUPPRESS)
    ap.add_argument("--builds", default=str(BUILDS), help=argparse.SUPPRESS)
    ap.add_argument("--must-port", default=str(must_port.LIST), help=argparse.SUPPRESS)
    ap.add_argument("--capability-root", action="append", help=argparse.SUPPRESS)
    a = ap.parse_args(argv)
    try:
        ok, lines = check(a.sides or ("server", "client"), a.symbols, a.builds, a.must_port, a.capability_root)
    except must_port.ListError as e:
        print(f"build_record.py check: {e}", file=sys.stderr)
        return 2
    print("\n".join(lines))
    return 0 if ok else 1


def main_apply(argv):
    ap = argparse.ArgumentParser(prog="build_record.py apply",
                                 description="record lab results (files from collect or carry) into the build record")
    ap.add_argument("results", nargs="+")
    ap.add_argument("--record", help="default: sigdb/builds/<side>/<sha256>.json of the results")
    ap.add_argument("--builds", default=str(BUILDS), help=argparse.SUPPRESS)
    a = ap.parse_args(argv)
    results = [json.loads(Path(p).read_text(encoding="utf-8")) for p in a.results]
    path = Path(a.record) if a.record else record_path(results[0]["side"], results[0]["sha256"], a.builds)
    rec = json.loads(path.read_text(encoding="utf-8"))
    done, failed = apply(rec, results)
    write(path, rec)
    for ln in done:
        print(f"  ok  {ln}")
    for ln in failed:
        print(f"FAIL  {ln}")
    print(f"{path}: {len(done)} applied, {len(failed)} not")
    return 1 if failed else 0


def main_collect(argv):
    ap = argparse.ArgumentParser(prog="build_record.py collect",
                                 description="write the result file of one lab boot from the stopped server folder")
    ap.add_argument("server_dir")
    ap.add_argument("--boot", required=True, help="a name for this boot")
    ap.add_argument("--service", action="append", default=[], metavar="FILE=MOD[,MOD]",
                    help="a sigdb file stem (core for <side>.json) and its test mods; repeat per service")
    ap.add_argument("--lab", default="")
    ap.add_argument("--earlier-log", action="append", default=[], metavar="KILN_LOG",
                    help="kiln.log of an earlier boot of the same run (a test over several boots); repeat in order")
    ap.add_argument("-o", "--out", required=True)
    a = ap.parse_args(argv)
    services = {}
    for s in a.service:
        svc, _, mods = s.partition("=")
        services[svc] = [m for m in mods.split(",") if m]
    res = collect(a.server_dir, a.boot, services, a.lab, earlier_logs=a.earlier_log)
    write(a.out, res)
    for svc, s in res["services"].items():
        tests = ", ".join(f"{m} {t['passed']}/{t['failed']}{'' if t['finished'] else ' (no summary)'}"
                          for m, t in s["tests"].items())
        print(f"{svc:12s} {'loaded' if s['loaded'] else 'NOT LOADED'}  {tests}")
    print(f"{a.out}: boot {a.boot}, sha {res['sha256'][:8]}…, boot complete {res['boot_complete']}, "
          f"{len(res['core_errors'])} core/service error line(s)")
    return 0


def main_carry(argv):
    ap = argparse.ArgumentParser(prog="build_record.py carry",
                                 description="a result file from an earlier record of the same exe (its format-1 maps)")
    ap.add_argument("old_record")
    ap.add_argument("--date", required=True)
    ap.add_argument("--evidence", required=True)
    ap.add_argument("--level", default="lab", choices=["lab", "seen"])
    ap.add_argument("-o", "--out", required=True)
    a = ap.parse_args(argv)
    write(a.out, carry(json.loads(Path(a.old_record).read_text(encoding="utf-8")), a.date, a.evidence, a.level))
    print(f"{a.out}: carry {a.level} from {a.old_record}")
    return 0


def main(argv=None):
    argv = sys.argv[1:] if argv is None else argv
    sub = {"check": main_check, "apply": main_apply, "collect": main_collect, "carry": main_carry, "qualify": main_qualify}
    if argv and argv[0] in sub:
        return sub[argv[0]](argv[1:])
    ap = argparse.ArgumentParser(
        epilog="other commands: check [side...], collect <server dir> ..., apply <result.json>..., carry <old record> ..., "
               "qualify <side> <sha256> NAME --level L --evidence E [--with V] | --drop NAME")
    ap.add_argument("side", choices=["server", "client"])
    ap.add_argument("exe")
    ap.add_argument("--steam-build", type=int)
    ap.add_argument("--svn", type=int)
    ap.add_argument("--verified", action="store_true")
    ap.add_argument("--note", default="", help="with --refresh: replaces the note")
    ap.add_argument("--refresh", action="store_true",
                    help="update the existing record: new names at static, dropped names out, levels, verified, note "
                         "and evidence kept")
    ap.add_argument("--demote-changed", action="store_true",
                    help="with --refresh: a lab/seen name whose value changed drops to static instead of refusing")
    ap.add_argument("--hold", action="append", default=[], metavar="[feature:|capability:]NAME=REASON",
                    help="keep a sigdb feature (bare NAME too) or a capability row off on this exe, with the "
                         "player-facing reason; repeat (docs/kiln/sigport.md \"Holds\")")
    ap.add_argument("--unhold", action="append", default=[], metavar="[feature:|capability:]NAME",
                    help="with --refresh: drop a hold; repeat")
    ap.add_argument("--out", help="default: sigdb/builds/<side>/<sha256>.json")
    ap.add_argument("--symbols", default=str(SYMBOLS), help=argparse.SUPPRESS)
    ap.add_argument("--builds", default=str(BUILDS), help=argparse.SUPPRESS)
    ap.add_argument("--capability-root", action="append", help=argparse.SUPPRESS)
    a = ap.parse_args(argv)
    if a.unhold and not a.refresh:
        ap.error("--unhold works with --refresh only (a new record has no holds yet)")
    caps = CapabilityNames(a.capability_root)
    features = holdable_features(a.side, a.symbols) if (a.hold or a.unhold or a.refresh) else set()

    def holds_of(rec):
        try:
            holds, lines = change_holds(rec.get("holds"), a.hold, a.unhold, features, caps)
        except ValueError as e:
            ap.error(str(e))
        return with_holds(rec, holds), lines

    sha = hashlib.sha256(Path(a.exe).read_bytes()).hexdigest()
    out = Path(a.out) if a.out else record_path(a.side, sha, a.builds)
    if a.refresh:
        if a.verified:
            ap.error("--refresh never changes verified")
        if not out.is_file():
            ap.error(f"--refresh: no record {out}")
        old = json.loads(out.read_text(encoding="utf-8"))
        holds_of(old)  # a bad --hold or --unhold stops here, before anything is resolved or written
        rec, rep = refresh(old, a.side, a.exe, a.symbols, a.demote_changed)
        rec, hold_lines = holds_of(rec)
        for k in ("steam_build", "svn"):
            if getattr(a, k) and k not in rec:
                rec[k] = getattr(a, k)
        if a.note:
            rec["note"] = a.note
        for ln in rep["changed"]:
            print(f"changed  {ln}")
        if rep["refused"]:
            print(f"{out}: not written: {len(rep['changed'])} name(s) at lab or seen changed; run the lab sequence "
                  "for their services, or --demote-changed to put them back to static")
            return 1
        if rep["format1"]:
            print(f"format 1 record: every name enters at static (or unresolved)")
        for ln in rep["added"]:
            print(f"added    {ln}")
        for ln in rep["dropped"]:
            print(f"dropped  {ln}")
        for svc in rep["services_added"]:
            print(f"added    service {svc}")
        for svc in rep["services_dropped"]:
            print(f"dropped  service {svc}")
        for ln in hold_lines:
            print(ln)
        if "holds" in rec:
            for ln in hold_problems(rec["holds"], features, caps):
                print(f"warning: {ln}")
        text = json.dumps(rec, indent=2) + "\n"
        if out.read_text(encoding="utf-8") == text:
            print(f"{out}: unchanged; {summary(rec, a.symbols)}")
            return 0
        out.write_text(text)
        print(f"{out}: refreshed; {summary(rec, a.symbols)}")
        return 0
    if out.is_file() and any(lv in ("lab", "seen") for _s, lv in name_levels(json.loads(out.read_text(encoding="utf-8"))).values()):
        ap.error(f"{out} holds lab or seen levels: use --refresh (a new record would drop them)")
    if out.is_file() and json.loads(out.read_text(encoding="utf-8")).get("holds"):
        ap.error(f"{out} has holds: use --refresh (a new record would drop them and turn those features on)")
    if out.is_file() and json.loads(out.read_text(encoding="utf-8")).get("qualified"):
        ap.error(f"{out} has qualified entries: use --refresh (a new record would drop them and turn those off)")
    holds_of({})  # a bad --hold stops here, before anything is written
    rec, hold_lines = holds_of(fresh(a.side, a.exe, a.steam_build, a.svn, a.verified, a.note, a.symbols))
    for ln in hold_lines:
        print(ln)
    write(out, rec)
    print(f"{out}: {summary(rec, a.symbols)}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
