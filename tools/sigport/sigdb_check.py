#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Offline twin of kiln-core's sigdb resolver (native/core/src/sigdb.cpp).

Resolves sigdb/symbols/<side>.json against an executable on disk and prints symbols, constants and features, so a
definition change can be checked against several game builds before it ships. When a symbol has several strategies,
every one that matches must name the same address (Resolver.disagreeing; the core has the same rule since
0.2.0-dev.32.15, Resolver::check_agreement).

    python3 tools/sigport/sigdb_check.py sigdb/symbols/server.json <enshrouded_server.exe> [--json out.json]
    python3 tools/sigport/sigdb_check.py sigdb/symbols/client.json <enshrouded.exe> [--json out.json]

A must-port name (tools/sigport/must_port.json) of the side that the definitions declare and the exe does not resolve
gets a line of its own, "FAIL  must-port <section> <name>: ...", with what Kiln falls back to without it ("WARN  ..."
for a warn-level name).

A function of tools/sigport/one_call.json (reached by one call when its names were given) gets a "one-call" line;
"FAIL  one-call ..." when the exe now has another number of places that reach it (one_call.py says what to do).

Mid-link site contracts (since 0.2.0-dev.32.15; docs/kiln/sigport.md "Site contracts of mid links"): every symbol with
a site block ("site" in its entry or the file's "sites" section) gets a line. With --fptool the contract is compared with the code
around the site by the core's own pass ("ok  site <name>: match: ..."); without it only the resolution is checked. The
pins rule runs either way: a "??" in a strategy's pattern over the encoding of an operand the contract names (a register
in an instruction's prefix/opcode/ModRM/SIB bytes, a [register+offset] slot's displacement) fails the check,
"FAIL  pin <name>: ...". A typed hole is a capture, not a wildcard (the service checks what it captured). A site block's
"wildcards" ({"<operand>": "<why it is safe>"}) accepts the rule's findings for an operand: "ok  pin <name>: ... (why)".
"""
import argparse
import json
import re
import struct
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from peimg import Image  # noqa: E402
import must_port  # noqa: E402
import one_call  # noqa: E402

HOLE = re.compile(r"\{([^}:]+):(d8|d16|d32|s32|rel32)\}")
WIDTH = {"d8": 1, "d16": 2, "d32": 4, "s32": 4, "rel32": 4}


# regex bytes -> (offset, the longest run of fixed bytes, the pattern's length), filled by parse() and used by Resolver.scan
ANCHORS = {}


def parse(pattern):
    """-> (regex bytes, holes [(name, kind, offset)], length)"""
    out, holes, n = b"", [], 0
    run, best = bytearray(), (0, b"")
    for tok in re.findall(r"\{[^}]+\}|\?\?|\?|[0-9A-Fa-f]{2}", pattern):
        m = HOLE.fullmatch(tok)
        fixed = not m and not tok.startswith("?")
        if fixed:
            run.append(int(tok, 16))
            if len(run) > len(best[1]):
                best = (n + 1 - len(run), bytes(run))
        else:
            run = bytearray()
        if m:
            w = WIDTH[m.group(2)]
            holes.append((m.group(1), m.group(2), n))
            out += b"." * w
            n += w
        elif tok.startswith("?"):
            out += b"."
            n += 1
        else:
            out += re.escape(bytes([int(tok, 16)]))
            n += 1
    if len(best[1]) >= 2:
        ANCHORS[out] = (best[0], best[1], n)
    return re.compile(out, re.S), holes, n


def operand_value(image, at, kind):
    if kind == "rel32":
        return at + 4 + struct.unpack_from("<i", image.img, at)[0]
    return struct.unpack_from({"d8": "<B", "d16": "<H", "d32": "<I", "s32": "<i"}[kind], image.img, at)[0]


class Resolver:
    def __init__(self, image, doc, parent_symbols=None):
        self.img, self.doc = image, doc
        self.text_lo = image.text_va
        self.text_hi = image.text_va + len(image.text)
        self.parent_symbols = parent_symbols or {}
        self.symbols, self.state = {}, {}
        self.const_votes, self.sym_votes = {}, {}
        self.captured = set()

    def scan(self, rx, lo, hi, limit=2):
        """Where rx (from parse) matches wholly inside [lo, hi), overlapping matches too, like the core's scanner: the first
        `limit` of them. Python's regex search tries a pattern with wildcards at almost every byte; here bytes.find jumps to
        the pattern's longest run of fixed bytes (which every match holds at the same place) and rx only confirms. The same
        matches (tools/sigport/tests/test_scan.py), in a small part of the time."""
        hits = []
        data = self.img.img
        anchor = ANCHORS.get(rx.pattern)
        if anchor is None:  # no two fixed bytes in a row: the regex on its own
            i = lo
            while len(hits) < limit:
                m = rx.search(data, i, hi)
                if not m:
                    break
                hits.append(m.start())
                i = m.start() + 1
            return hits
        offset, run, n = anchor
        i, end = max(lo, 0) + offset, min(hi, len(data)) - n + offset + len(run)
        while len(hits) < limit:
            at = data.find(run, i, max(end, 0))
            if at < 0:
                break
            if rx.match(data, at - offset, hi):
                hits.append(at - offset)
            i = at + 1
        return hits

    def capture(self, holes, at, source):
        if source in self.captured:
            return
        self.captured.add(source)
        for name, kind, off in holes:
            votes = self.sym_votes if kind == "rel32" else self.const_votes
            votes.setdefault(name, []).append((operand_value(self.img, at + off, kind), source))

    def resolve(self, name):
        st = self.state.get(name)
        if st == 2:
            return self.symbols[name]["ok"]
        if st == 1:
            self.symbols[name] = {"ok": False, "error": "dependency cycle"}
            return False
        self.state[name] = 1
        defn = self.doc["symbols"].get(name)
        r = {"ok": False, "error": ""}
        if defn is None:
            r["error"] = "no definition"
        else:
            probe = name.startswith("@")
            unique = 0
            for i, f in enumerate(defn["find"]):
                tag = f"{name}.find[{i}]"
                lo, hi = self.text_lo, self.text_hi
                if "scope" in f:
                    s = f["scope"]["symbol"]
                    scoped = self.symbols[s] if self.resolve(s) else self.parent_symbols.get(s, {})
                    if not scoped.get("ok") or not self.text_lo <= scoped.get("rva", -1) < self.text_hi:
                        r["error"] += f"; {tag}: scope {s} unresolved"
                        continue
                    lo = scoped["rva"]
                    hi = min(self.text_hi, lo + f["scope"]["size"])
                rx, holes, _ = parse(f["pattern"])
                hits = self.scan(rx, lo, hi)
                if len(hits) != 1:
                    r["error"] += f"; {tag}: {len(hits)}{'+' if len(hits) > 1 else ''} matches"
                    continue
                unique += 1
                self.capture(holes, hits[0], tag)
                if not probe:
                    r = {"ok": True, "rva": hits[0] + f.get("offset", 0), "source": tag}
                    break
            if probe:
                r = {"ok": unique == len(defn["find"]), "source": f"{unique}/{len(defn['find'])} strategies matched"}
        r["error"] = r.get("error", "").lstrip("; ")
        self.symbols[name] = r
        self.state[name] = 2
        return r["ok"]

    def disagreeing(self, name, defn, rva):
        """The resolve takes the first strategy that matches once; here every strategy of a resolved symbol that
        matches once must name the symbol's address, else the symbol fails (the core: Resolver::check_agreement, since
        0.2.0-dev.32.15, with these words). A later strategy is the one in use when the first cannot match (another engine's hook on the function's
        first bytes while the core scans live code), so a stale offset in it would show only there, as a hook in the
        wrong place: a pattern anchored in a function's body keeps matching when a game update changes the length of
        the code before it. run() asks this last, when every symbol and capture is settled: a scoped strategy is then
        judged whatever the order of the definitions, and no capture brings a failed symbol back. Nothing is captured
        or resolved from here."""
        for j, f in enumerate(defn["find"]):
            lo, hi = self.text_lo, self.text_hi
            if "scope" in f:
                base = f["scope"]["symbol"]
                scope = self.symbols.get(base, {})
                if not scope.get("ok"):
                    scope = self.parent_symbols.get(base, {})
                lo = scope.get("rva", -1)
                if not scope.get("ok") or not self.text_lo <= lo < self.text_hi:
                    continue
                hi = min(self.text_hi, lo + f["scope"]["size"])
            hits = self.scan(parse(f["pattern"])[0], lo, hi)
            if len(hits) == 1 and hits[0] + f.get("offset", 0) != rva:
                return f"strategies disagree: {name} is {rva:#x}, {name}.find[{j}] gives {hits[0] + f.get('offset', 0):#x}"
        return ""

    def run(self):
        # Like the core (sigdb.cpp): a symbol captured by a rel32 hole may be another strategy's scope, so resolve,
        # promote the captured symbols and retry the failed definitions until nothing new resolves.
        while True:
            for name in self.doc["symbols"]:
                self.resolve(name)
            new = {}
            for name, votes in self.sym_votes.items():
                if self.symbols.get(name, {}).get("ok"):
                    continue
                vals = {v for v, _ in votes}
                if len(vals) == 1:
                    new[name] = {"ok": True, "rva": votes[0][0], "source": "captured by " + votes[0][1]}
            if not new:
                break
            self.symbols.update(new)
            for name in new:
                self.state[name] = 2
            for name in self.doc["symbols"]:
                if not self.symbols.get(name, {}).get("ok"):
                    self.state.pop(name, None)
                    self.symbols.pop(name, None)
        for name, votes in self.sym_votes.items():
            r = self.symbols.get(name, {"ok": False})
            vals = {v for v, _ in votes}
            if len(vals) != 1:
                r = {"ok": False, "error": "captures disagree"}
            elif r.get("ok") and r["rva"] != votes[0][0]:
                r = {"ok": False, "error": f"pattern {r['rva']:#x} vs captured {votes[0][0]:#x}"}
            elif not r.get("ok"):
                r = {"ok": True, "rva": votes[0][0], "source": "captured by " + votes[0][1]}
            self.symbols[name] = r
        # The agreement rule, last (see disagreeing; the core's check_agreement runs at the same point). Every symbol is judged against the addresses as
        # resolved, and the failures are applied together: a scope symbol that fails must not take its address away
        # from the judging of a symbol whose strategy looks inside it.
        failed = {}
        for name, defn in self.doc["symbols"].items():
            r = self.symbols.get(name, {})
            if name.startswith("@") or not r.get("ok") or len(defn["find"]) < 2:
                continue
            error = self.disagreeing(name, defn, r["rva"])
            if error:
                failed[name] = {"ok": False, "error": error}
        self.symbols.update(failed)
        consts = {}
        defs = dict(self.doc.get("constants", {}))
        for name in self.const_votes:
            defs.setdefault(name, {})
        for name, d in defs.items():
            votes = self.const_votes.get(name, [])
            vals = {v for v, _ in votes}
            if len(vals) > 1:
                consts[name] = {"ok": False, "error": "captures disagree: " + ", ".join(f"{v:#x}@{s}" for v, s in votes)}
            elif "value" in d:
                ok = not vals or d["value"] in vals
                consts[name] = {"ok": ok, "value": d["value"], "source": "fixed" + (f", {len(votes)} captures" if votes else "")}
            elif not votes or len(votes) < d.get("min_votes", 1):
                consts[name] = {"ok": False, "error": f"{len(votes)} captures, need {d.get('min_votes', 1)}"}
            else:
                consts[name] = {"ok": True, "value": votes[0][0], "source": f"{len(votes)} captures agree"}
        feats = {}
        for name, f in self.doc.get("features", {}).items():
            feats[name] = all(self.symbols.get(s, {}).get("ok") for s in f.get("symbols", [])) and all(
                consts.get(c, {}).get("ok") for c in f.get("constants", []))
        return self.symbols, consts, feats


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("definitions")
    ap.add_argument("exe")
    ap.add_argument("--json")
    ap.add_argument("--fptool", help="kiln-fptool (tools/sigport/fptool/build.sh): also check every sig block against "
                                     "the function's code, as the core does at load")
    ap.add_argument("--must-port", default=str(must_port.LIST), help=argparse.SUPPRESS)
    a = ap.parse_args()
    try:
        must_entries = must_port.load(a.must_port)
    except must_port.ListError as e:
        print(f"sigdb_check: {e}", file=sys.stderr)
        return 2
    # <side>.json + the per-service files the core would see in kiln/sigdb/<side>.d/ (duplicates are errors). The
    # client's .d set is composed from server.d + client.d overlays like the deploy does (tools/sigport/sides.py).
    from sides import merged  # noqa: E402
    doc = merged(a.definitions)
    # An entry that holds only a descriptor ("sig", no "find") names a symbol other patterns capture: the core keeps
    # the descriptor and leaves the name to its captures. Move such descriptors to "sigs" so the resolver sees none.
    for name in [n for n, d in doc.get("symbols", {}).items() if isinstance(d, dict) and "sig" in d and "find" not in d]:
        doc.setdefault("sigs", {})[name] = doc["symbols"].pop(name)["sig"]
    img = Image(a.exe)
    res = Resolver(img, doc)
    syms, consts, feats = res.run()
    bad = 0
    for n, r in syms.items():
        if r["ok"]:
            print(f"  ok  {n:24s} {('%#x' % r['rva']) if 'rva' in r else '':10s} {r.get('source', '')}")
        else:
            bad += not n.startswith("@")
            print(f"FAIL  {n:24s} {r.get('error', '')}")
    for n, r in consts.items():
        print(f"  {'ok' if r['ok'] else 'FAIL'}  {n:24s} {('%#x' % r['value']) if r.get('ok') else r.get('error', '')}  {r.get('source', '')}")
        bad += not r["ok"]
    print("features: " + ", ".join(f"{n}={'on' if ok else 'OFF'}" for n, ok in feats.items()))
    # must-port names the definitions declare (a mod's own fragment declares none of Kiln's): an unresolved symbol or
    # constant already fails the check above, a feature that is off fails it here. A warn-level name gets a WARN line
    # and fails nothing of its own (an unresolved symbol still fails the check above, as any unresolved name does).
    side = Path(a.definitions).stem
    for e in must_port.for_side(must_entries, side) if side in must_port.SIDES else []:
        tag = "WARN" if must_port.warns(e) else "FAIL"
        if e["section"] == "features":
            if e["name"] in feats and not feats[e["name"]]:
                print(f"{tag}  must-port {must_port.label(e)}: off on this exe. {e['why']}")
                bad += not must_port.warns(e)
            continue
        r = (syms if e["section"] == "symbols" else consts).get(e["name"])
        if r is not None and not r["ok"]:
            print(f"{tag}  must-port {must_port.label(e)}: does not resolve on this exe ({r.get('error') or 'no match'}). "
                  f"{e['why']}")
    if side in one_call.load():
        for ok, line in one_call.check(img, side, syms):
            print(line)
            bad += not ok
    sigs, sig_bad = check_sigs(doc, syms, a.exe, a.fptool)
    bad += sig_bad
    sites, site_bad = check_sites(doc, res, syms, consts, a.exe, a.fptool)
    bad += site_bad
    if a.json:
        Path(a.json).write_text(json.dumps({"symbols": syms, "constants": consts, "features": feats, "sigs": sigs,
                                            "sites": sites}, indent=2))
    return 1 if bad else 0


def sig_blocks(doc):
    """symbol -> its sig block: "sig" in the symbol's entry, or the file's "sigs" section. A name in both is an error."""
    out, twice = {}, []
    for name, d in doc.get("symbols", {}).items():
        if isinstance(d, dict) and "sig" in d:
            out[name] = d["sig"]
    for name, sig in doc.get("sigs", {}).items():
        if name in out:
            twice.append(name)
        out[name] = sig
    return out, twice


def check_sigs(doc, syms, exe, fptool):
    """Prints one line per described symbol. Without --fptool only the symbol's resolution is checked; with it the
    descriptor is compared with the function's code by the core's own pass. Returns (results, number of failures)."""
    blocks, twice = sig_blocks(doc)
    bad = len(twice)
    for name in twice:
        print(f"FAIL  sig {name}: two sig blocks")
    results = {}
    if not blocks:
        return results, bad
    request = {"structs": doc.get("structs", {}), "sigs": {}}
    for name, sig in blocks.items():
        r = syms.get(name)
        if not r or not r.get("ok") or "rva" not in r:
            results[name] = {"verdict": "unresolved"}
            print(f"FAIL  sig {name}: the symbol is not resolved")
            bad += 1
            continue
        request["sigs"][name] = {"rva": r["rva"], "sig": sig}
    if not fptool:
        for name in request["sigs"]:
            results[name] = {"verdict": "not checked"}
            print(f"  --  sig {name}: resolved; not compared with the code (no --fptool)")
        return results, bad
    import subprocess
    import tempfile
    with tempfile.NamedTemporaryFile("w", suffix=".json") as f:
        json.dump(request, f)
        f.flush()
        done = subprocess.run([fptool, exe, f.name], capture_output=True, text=True)
    if done.returncode != 0:
        print(f"FAIL  kiln-fptool: {done.stderr.strip()}")
        return results, bad + 1
    for name, r in json.loads(done.stdout)["sigs"].items():
        results[name] = r
        ok = r["verdict"] == "match"
        bad += not ok
        fpr = r.get("fingerprint", {})
        print(f"  {'ok' if ok else 'FAIL'}  sig {name}: {r['verdict']}: {r.get('text', '')}"
              + (f"  [passes {','.join(fpr.get('passes', []))}; ret {fpr.get('ret')}; {fpr.get('insns')} insns]" if fpr else ""))
    return results, bad


SITE_OPERAND = re.compile(r"\[(r[a-z0-9]+)([+-])(?:0x([0-9a-fA-F]+)|\{([^{}\[\]: ]+)(?::s(8|32))?\})\]")
GPRS = ("rax", "rcx", "rdx", "rbx", "rsp", "rbp", "rsi", "rdi", "r8", "r9", "r10", "r11", "r12", "r13", "r14", "r15")


def site_blocks(doc):
    """symbol -> its site block: "site" in the symbol's entry, or the file's "sites" section. A name in both is an
    error."""
    out, twice = {}, []
    for name, d in doc.get("symbols", {}).items():
        if isinstance(d, dict) and "site" in d:
            out[name] = d["site"]
    for name, site in doc.get("sites", {}).items():
        if name in out:
            twice.append(name)
        out[name] = site
    return out, twice


def site_operands(block):
    """Every operand a site block names: reads, writes and pins, in order, once each."""
    out = []
    for key in ("reads", "writes", "pins"):
        sec = block.get(key, {})
        for name in (sec if isinstance(sec, list) else list(sec)):
            if name not in out:
                out.append(name)
    return out


def site_constants(block):
    return sorted({m.group(4) for op in site_operands(block) for m in [SITE_OPERAND.fullmatch(op)] if m and m.group(4)})


class Pdata:
    """The exe's exception table: rva -> the begin of the entry that holds it (the site pass's anchor, like the core's
    hooks::fp::pdata_part)."""

    def __init__(self, img):
        import bisect
        self.bisect = bisect
        va, size = img.sections.get(".pdata", (0, 0))
        rows = [struct.unpack_from("<III", img.img, va + i) for i in range(0, size - 11, 12)]
        self.rows = sorted((b, e) for b, e, _u in rows if b and e > b)
        self.begins = [b for b, _e in self.rows]

    def begin(self, rva):
        i = self.bisect.bisect_right(self.begins, rva) - 1
        if i >= 0 and self.rows[i][0] <= rva < self.rows[i][1]:
            return self.rows[i][0]
        return None


def _md():
    import capstone
    md = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64)
    md.detail = True
    return md


def _reg64(md, reg):
    """capstone register id -> its 64-bit GPR name or xmmN (ymm/zmm count as their xmm), else None."""
    if not reg:
        return None
    n = md.reg_name(reg)
    for g in GPRS:
        if n == g:
            return g
    alias = {"eax": "rax", "ax": "rax", "al": "rax", "ah": "rax", "ecx": "rcx", "cx": "rcx", "cl": "rcx", "ch": "rcx",
             "edx": "rdx", "dx": "rdx", "dl": "rdx", "dh": "rdx", "ebx": "rbx", "bx": "rbx", "bl": "rbx", "bh": "rbx",
             "esp": "rsp", "sp": "rsp", "spl": "rsp", "ebp": "rbp", "bp": "rbp", "bpl": "rbp", "esi": "rsi",
             "si": "rsi", "sil": "rsi", "edi": "rdi", "di": "rdi", "dil": "rdi"}
    if n in alias:
        return alias[n]
    m = re.fullmatch(r"(r(?:8|9|1[0-5]))[dwb]?", n)
    if m:
        return m.group(1)
    m = re.fullmatch(r"[xyz]mm(\d+)", n)
    if m and int(m.group(1)) < 16:
        return f"xmm{m.group(1)}"
    return None


def pin_violations(img, pdata, res, name, block, consts, with_operand=False):
    """The pins rule for one site block on this exe: for every strategy of the symbol whose pattern matches once, the
    instructions inside the match that use a pinned operand (every operand of the block: reads, writes, pins) must have
    no "??" over that operand's encoding. -> [text]"""
    import capstone
    from capstone import x86 as X
    pins = {}
    for op in site_operands(block):
        if op == "flags":
            continue
        m = SITE_OPERAND.fullmatch(op)
        if m:
            if m.group(4):
                c = consts.get(m.group(4), {})
                if not c.get("ok"):
                    continue
                disp = c["value"]
                bits = int(m.group(5) or 0)
                if bits:
                    disp &= (1 << bits) - 1
                    disp -= (1 << bits) if disp >> (bits - 1) else 0
            else:
                disp = int(m.group(3), 16)
            pins[op] = ("slot", m.group(1), -disp if m.group(2) == "-" else disp, m.group(4))
        else:
            pins[op] = ("reg", op, None, None)
    defn = res.doc["symbols"].get(name)
    if not pins or not isinstance(defn, dict):
        return []
    md = _md()
    out = []
    for i, f in enumerate(defn.get("find", [])):
        lo, hi = res.text_lo, res.text_hi
        if "scope" in f:
            scope = res.symbols.get(f["scope"]["symbol"], {})
            if not scope.get("ok"):
                continue
            lo = scope["rva"]
            hi = min(res.text_hi, lo + f["scope"]["size"])
        rx, holes, length = parse(f["pattern"])
        hits = res.scan(rx, lo, hi)
        if len(hits) != 1:
            continue
        at = hits[0]
        # what each pattern byte is: a literal, "??" or a typed hole (its name)
        kinds = []
        for tok in re.findall(r"\{[^}]+\}|\?\?|\?|[0-9A-Fa-f]{2}", f["pattern"]):
            h = HOLE.fullmatch(tok)
            if h:
                kinds.extend([("hole", h.group(1))] * WIDTH[h.group(2)])
            elif tok.startswith("?"):
                kinds.append(("wild", None))
            else:
                kinds.append(("lit", None))
        anchor = pdata.begin(at)
        if anchor is None or at - anchor > 0x10000:
            anchor = at
        a, end = anchor, at + length
        while a < end:
            ins = next(md.disasm(bytes(img.img[a:a + 16]), a, 1), None)
            if ins is None:
                break
            if a >= at and a + ins.size <= end and ins.mnemonic != "nop":  # a multi-byte nop's operands are padding
                disp_off = ins.disp_offset or 0
                imm_off = ins.imm_offset or 0
                head = disp_off or imm_off or ins.size            # prefixes, REX, opcode, ModRM, SIB
                disp_end = (imm_off or ins.size) if disp_off else 0
                used = {}
                for o in ins.operands:
                    if o.type == X.X86_OP_REG:
                        r = _reg64(md, o.reg)
                        if r:
                            used.setdefault(("reg", r), []).append("reg")
                    elif o.type == X.X86_OP_MEM:
                        b, ix = _reg64(md, o.mem.base), _reg64(md, o.mem.index)
                        for r in (b, ix):
                            if r:
                                used.setdefault(("reg", r), []).append("mem")
                        if b and not ix:
                            used.setdefault(("slot", b, o.mem.disp), []).append("slot")
                for op, (kind, reg, disp, _const) in pins.items():
                    if kind == "reg" and ("reg", reg) in used:
                        idx = range(0, head)
                    elif kind == "slot" and ("slot", reg, disp) in used:
                        idx = list(range(0, head)) + list(range(disp_off, disp_end))
                    else:
                        continue
                    bad = []
                    for k in idx:
                        pk = a - at + k
                        # "??" only: a typed hole is a capture, the service gets the value and checks what it relies on
                        if pk < len(kinds) and kinds[pk][0] == "wild":
                            bad.append(k)
                    if bad:
                        text = f"{ins.mnemonic} {ins.op_str}".strip()
                        v = (f"{name}.find[{i}] has a wildcard over {op} in `{text}` (rva {a:#x}, pattern bytes "
                             f"{', '.join(str(a - at + k) for k in bad)})")
                        out.append((v, op) if with_operand else v)
            a += ins.size
    return out


def check_sites(doc, res, syms, consts, exe, fptool):
    """Prints one line per site contract and one per pins-rule failure. Without --fptool only the symbol's resolution
    is checked; with it the contract is compared with the code around the site by the core's own pass. Returns
    (results, number of failures)."""
    blocks, twice = site_blocks(doc)
    bad = len(twice)
    for name in twice:
        print(f"FAIL  site {name}: two site blocks")
    results = {}
    if not blocks:
        return results, bad
    pdata = Pdata(res.img)
    request = {"sites": {}}
    for name, block in blocks.items():
        r = syms.get(name)
        if not r or not r.get("ok") or "rva" not in r:
            results[name] = {"verdict": "unresolved"}
            print(f"  --  site {name}: the symbol is not resolved on this exe (counted above)")
            continue
        accepted = block.get("wildcards", {}) if isinstance(block.get("wildcards"), dict) else {}
        for v, op in pin_violations(res.img, pdata, res, name, block, consts, with_operand=True):
            if op in accepted:
                print(f"  ok  pin {v} (accepted: {accepted[op]})")
                continue
            print(f"FAIL  pin {v}")
            results.setdefault(name, {}).setdefault("pins", []).append(v)
            bad += 1
        values = {c: consts[c]["value"] for c in site_constants(block) if consts.get(c, {}).get("ok")}
        request["sites"][name] = {"rva": r["rva"], "site": block, "constants": values}
    if not fptool:
        for name in request["sites"]:
            results.setdefault(name, {})["verdict"] = "not checked"
            print(f"  --  site {name}: resolved; not compared with the code (no --fptool)")
        return results, bad
    import subprocess
    import tempfile
    with tempfile.NamedTemporaryFile("w", suffix=".json") as f:
        json.dump(request, f)
        f.flush()
        done = subprocess.run([fptool, exe, f.name], capture_output=True, text=True)
    if done.returncode != 0:
        print(f"FAIL  kiln-fptool: {done.stderr.strip()}")
        return results, bad + 1
    for name, r in json.loads(done.stdout).get("sites", {}).items():
        results.setdefault(name, {}).update(r)
        ok = r["verdict"] == "match"
        bad += not ok
        print(f"  {'ok' if ok else 'FAIL'}  site {name}: {r['verdict']}: {r.get('text', '')}")
    return results, bad


if __name__ == "__main__":
    sys.exit(main())
