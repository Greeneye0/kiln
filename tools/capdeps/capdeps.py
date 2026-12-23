#!/usr/bin/env python3
"""capdeps: check the capability dependency manifest (sigdb/capabilities/*.json, sigdb/capabilities/README.md).

    python3 -I tools/capdeps/capdeps.py [--root <repo>] [--caps-json <capabilities.json> ...] [--quiet] [--fix] [--anchor]

  --fix     rewrite every citation whose anchor moved (one place it is now, the code moved as a block) in the manifest
            and its anchors file, then check.
  --anchor  give every citation with no anchor one: the citation first follows its code from the commit that wrote it
            into its manifest line (git blame, past commits that only edited the rest of the line) to the working tree,
            so it is safe after a merge that moved the code; a citation not committed yet is taken as written against
            the working tree. Then the anchors of citations no manifest has any more go, and the check runs.

Errors (exit 1), each one line "capdeps: ERROR <file>: <entry>: <what>":
  - a manifest file or entry that breaks the format (schema/capability-deps.schema.json);
  - a class outside 1-4, a class-2 row with a steering hook, a class-1 row with a hook or a write;
  - a "game": false row (always on) that names a game input, a write or a hook on a sigdb symbol, or whose sigdb
    feature lists symbols or constants;
  - a sigdb feature, symbol or constant the entry cites that sigdb does not declare (on the entry's sides; a side's sigdb
    is <side>.json plus its .d as the core loads it, the client's composed from server.d: side_docs);
  - a sigdb-feature entry whose sides leave out a side that declares the feature (the core reports it there too);
  - a regmap row (registry.field) that regmap/common does not have, an engine profile section no profile has;
  - a capability edge to a name with no manifest entry, or a cycle in the capability -> capability edges (sigdb's own
    feature "requires" edges included);
  - an entry whose name is no capability row: not a sigdb feature, not a service, not a core row, and not a string
    literal anywhere in Kiln's native or managed sources;
  - an evidence "<file>:<line>" whose file is missing or shorter than the line;
  - a citation (evidence, hooks[].at, writes[].at, the <file>:<line> of a literal) whose anchor
    (sigdb/capabilities/anchors/<area>.json) is not at its place in the cited lines any more: the code moved (the error
    names the lines it is on now; --fix rewrites them), changed (the anchor is in no line), or is ambiguous; an anchors
    file that breaks its format (schema/capability-anchors.schema.json).
Warnings (exit 0), "capdeps: WARN ...":
  - a citation with no anchor (--anchor gives it one), an anchor of a citation the manifest does not have;
  - a capability row found in the code with no manifest entry: every sigdb feature, every service (#define
    KILN_*_SERVICE), every core row of caps.cpp, every gate name (native/core/gates), and every row-shaped string literal
    in a source that reports capabilities, unless sigdb/capabilities/not-rows.json lists it;
  - with --caps-json: a row a real run wrote with no entry (registry.* and sig/* rows are families);
  - a kiln.types name whose type is in a committed type dump (sigdb/types) without that member.
The last line is "capdeps: OK: ..." or "capdeps: FAILED: ...". Exit 0 ok (warnings allowed), 1 errors, 2 usage.
"""
import argparse
import bisect
import difflib
import fnmatch
import glob
import json
import os
import re
import subprocess
import sys

KINDS = ("sigdb-feature", "core", "service", "service-row", "managed-row", "boot-row", "family")
SIDES = ("server", "client")
CONFIDENCE = ("checked", "guess")
HOOK_MODES = ("observe", "steer")
INPUT_KEYS = ("features", "symbols", "constants", "enums", "layouts", "regmap", "engineProfile", "capabilities", "literals")
WRITE_KEYS = ("what", "via", "constants", "layouts", "enums", "literals", "engineProfile", "at")
ENTRY_KEYS = ("kind", "sides", "producer", "class", "game", "inputs", "hooks", "writes", "api", "evidence",
              "confidence", "note", "pattern")
ROW_NAME = re.compile(r"^[A-Za-z0-9._/\-*]{1,96}$")
ROW_LIKE = re.compile(r"^[a-z][a-z0-9_\-]*(\.[a-z0-9_\-]+)+$")
FILE_LIKE = re.compile(r"\.(h|hpp|hxx|c|cc|cpp|cs|inc|json|lock|txt|ini|dll|exe|ttf|kfc|md|toml|yaml|yml|png|py|sh|"
                       r"rs|ledger|saved|verified|program|off|lab)$")
TYPE_NAME = re.compile(r"^[A-Za-z_][\w:<>, ]*(\.[A-Za-z_]\w*|@size)$")
ENUM_NAME = re.compile(r"^[A-Za-z_][\w:<>, ]*\.[A-Za-z_]\w*$")
EVIDENCE = re.compile(r"^(?P<file>[^:\s]+):(?P<line>\d+)(-(?P<end>\d+))?$")
LITERAL = re.compile(r'"([^"\\\n]{2,96})"')
REPORTS = re.compile(r"->report\(|Capabilities\.Report|ReportService\(|ServiceCaps|Capability\s*=\s*\"|"
                     r"const string \w*(Cap|Capability|Row)\w* = \"")
STRUCT_KIND = 18  # KilnTypeKind of a struct in the dumps (sigdb/types); its "inner" is its base class
SRC_DIRS = ("native/core/src", "native/core/abi", "native/services", "native/plugins", "managed", "crates/sfi/kiln-sfi/src")
SRC_EXT = (".cpp", ".h", ".hpp", ".inc", ".c", ".cs", ".rs")
SKIP_DIRS = {"tests", "third_party", "bin", "obj", "spikes", "Generated", "examples", "node_modules", "Kiln.TestKit",
             "Kiln.Testing"}


class Report:
    def __init__(self, quiet=False):
        self.errors, self.warns, self.quiet = [], [], quiet

    def error(self, where, what):
        self.errors.append(f"capdeps: ERROR {where}: {what}")

    def warn(self, where, what):
        self.warns.append(f"capdeps: WARN {where}: {what}")


# ---- what the repository declares ----
CAPTURE = re.compile(r"\{([^{}:\s]+):([a-z0-9_]+)\}")


def pattern_captures(node):
    """(name, kind) of every {name:kind} hole in every "pattern" string under a sigdb JSON node."""
    if isinstance(node, dict):
        for k, v in node.items():
            if k == "pattern" and isinstance(v, str):
                yield from ((m.group(1), m.group(2)) for m in CAPTURE.finditer(v))
            else:
                yield from pattern_captures(v)
    elif isinstance(node, list):
        for v in node:
            yield from pattern_captures(v)


SIGDB_SECTIONS = ("symbols", "constants", "features")


def side_docs(root, side):
    """The sigdb documents the core loads on a side: <side>.json and <side>.d as tools/sigport/sides.py composes it. The
    client's .d is server.d with client.d over it: a server.d file without a client.d twin is shared as is, a client.d file
    with "extends" replaces the base's entries of the same name and drops its "remove" lists, one without replaces the
    server.d file whole."""
    base = os.path.join(root, "sigdb/symbols")

    def load(p):
        with open(p, encoding="utf-8") as fh:
            return json.load(fh)

    docs = [load(os.path.join(base, f"{side}.json"))] if os.path.isfile(os.path.join(base, f"{side}.json")) else []
    own = {os.path.basename(p): p for p in glob.glob(os.path.join(base, f"{side}.d/*.json"))}
    shared = {} if side == "server" else {os.path.basename(p): p for p in glob.glob(os.path.join(base, "server.d/*.json"))}
    for name in sorted(set(own) | set(shared)):
        if name not in own:
            docs.append(load(shared[name]))
            continue
        d = load(own[name])
        ext = d.get("extends")
        if ext and os.path.isfile(os.path.join(base, ext)):
            out = load(os.path.join(base, ext))
            for sec in SIGDB_SECTIONS:
                dst = out.setdefault(sec, {})
                dst.update(d.get(sec, {}))
                for k in d.get("remove", {}).get(sec, []):
                    dst.pop(k, None)
            d = out
        docs.append(d)
    return docs


def load_sigdb(root):
    """side -> {"symbols": set, "constants": set, "features": {name: requires}, "uses": {feature: its own names}}, over
    the side's composed documents
    (side_docs: the client's include the shared server.d files).

    A name is declared by a top-level "symbols"/"constants" key, by a {name:kind} capture in a pattern (a rel32 hole
    names a symbol, d8/d16/d32/s32 and the rest a constant: the loader resolves both), or by a feature's own
    "symbols"/"constants" list."""
    out = {}
    for side in SIDES:
        s = {"symbols": set(), "constants": set(), "features": {}, "uses": {}}
        for d in side_docs(root, side):
            s["symbols"].update(d.get("symbols", {}))
            s["constants"].update(d.get("constants", {}))
            for name, kind in pattern_captures(d):
                s["symbols" if kind == "rel32" else "constants"].add(name)
            for k, v in d.get("features", {}).items():
                s["features"].setdefault(k, set()).update(v.get("requires", []))
                s["uses"].setdefault(k, set()).update(v.get("symbols", []), v.get("constants", []))
                s["symbols"].update(v.get("symbols", []))
                s["constants"].update(v.get("constants", []))
        out[side] = s
    return out


def load_regmap(root):
    rows = set()
    for f in glob.glob(os.path.join(root, "regmap/common/*.json")):
        with open(f, encoding="utf-8") as fh:
            d = json.load(fh)
        reg = d.get("registry") or os.path.splitext(os.path.basename(f))[0]
        rows.add(reg)
        rows.update(f"{reg}.{r}" for r in d.get("rows", {}))
    return rows


def load_engine_sections(root):
    secs = set()
    for f in glob.glob(os.path.join(root, "sigdb/engine/*/*.json")):
        with open(f, encoding="utf-8") as fh:
            secs.update(json.load(fh))
    return secs


def load_types(root):
    """qualified type name -> set of field and enum value names, from the committed type dumps (partial). A struct's
    members include its base classes' (the dump's "inner" of a struct is its base): keen::ecs::Actor.currentState is
    keen::ecs::BaseActor's. A base chain that leaves the dumps makes the type's members unknown (None: no warning)."""
    own, base = {}, {}
    for f in glob.glob(os.path.join(root, "sigdb/types/*/*.json")):
        with open(f, encoding="utf-8") as fh:
            d = json.load(fh)
        for t in d.get("types", []):
            q = t.get("qualifiedName") or t.get("name")
            m = own.setdefault(q, set())
            m.update(x.get("name") for x in t.get("fields", []) or [] if isinstance(x, dict))
            m.update(x.get("name") for x in t.get("values", []) or [] if isinstance(x, dict))
            if t.get("kind") == STRUCT_KIND and isinstance(t.get("inner"), str) and t["inner"]:
                base[q] = t["inner"]
    types = {}
    for q in own:
        members, seen, cur = set(own[q]), {q}, q
        while cur in base:
            cur = base[cur]
            if cur in seen:
                break
            seen.add(cur)
            if cur not in own:
                members = None
                break
            members |= own[cur]
        types[q] = members
    return types


def repo_path(path, root):
    """path relative to root with forward slashes on every system: citations, messages and git take that form."""
    return os.path.relpath(path, root).replace("\\", "/")


def source_files(root):
    for d in SRC_DIRS:
        for dp, dn, fn in os.walk(os.path.join(root, d)):
            dn[:] = sorted(x for x in dn if x not in SKIP_DIRS and not x.endswith(".Tests"))
            for x in sorted(fn):
                if x.endswith(SRC_EXT) and "_test" not in x and not x.endswith("Tests.cs"):
                    yield os.path.join(dp, x)


def scan_code(root):
    """(every string literal in the sources, row-shaped literals of sources that report capabilities -> first site)"""
    literals, reported = set(), {}
    for f in source_files(root):
        try:
            with open(f, encoding="utf-8", errors="replace") as fh:
                text = fh.read()
        except OSError:
            continue
        lits = LITERAL.findall(text)
        literals.update(lits)
        if REPORTS.search(text):
            for i, ln in enumerate(text.split("\n"), 1):
                for s in LITERAL.findall(ln):
                    if ROW_LIKE.match(s) and not FILE_LIKE.search(s):
                        reported.setdefault(s, f"{repo_path(f, root)}:{i}")
    return literals, reported


def code_rows(root):
    """name -> where, for the rows the code declares outright: services, caps.cpp's core rows, gate names."""
    rows = {}
    for f in sorted(glob.glob(os.path.join(root, "native/**/*.h"), recursive=True)):
        rel = repo_path(f, root)
        if "/tests/" in rel or "third_party" in rel:
            continue
        with open(f, encoding="utf-8", errors="replace") as fh:
            t = fh.read()
        for m in re.finditer(r'#define\s+KILN_\w+_SERVICE\s+"([^"]+)"', t):
            rows.setdefault(m.group(1), f"{repo_path(f, root)}:{t.count(chr(10), 0, m.start()) + 1}")
    caps = os.path.join(root, "native/core/src/services/caps.cpp")
    if os.path.isfile(caps):
        with open(caps, encoding="utf-8") as fh:
            t = fh.read()
        pats = [r'set_core_locked\("([^"]+)"', r'kDrainRow\[[^\]]*\]\s*=\s*\{([^}]*)\}', r'for \(const char\* name : \{([^}]*)\}']
        for p in pats:
            for m in re.finditer(p, t):
                for n in re.findall(r'"([^"]+)"', m.group(0)) if "{" in m.group(0) else [m.group(1)]:
                    rows.setdefault(n, f"native/core/src/services/caps.cpp:{t.count(chr(10), 0, m.start()) + 1}")
    for f in sorted(glob.glob(os.path.join(root, "native/core/gates/*.json"))):
        with open(f, encoding="utf-8") as fh:
            t = fh.read()
        for m in re.finditer(r'"name"\s*:\s*"([^"]+)"', t):
            rows.setdefault(m.group(1), f"{repo_path(f, root)}:{t.count(chr(10), 0, m.start()) + 1}")
    return rows


# ---- the manifest ----
def load_manifest(root, rep):
    entries = {}  # name -> (file, entry, area)
    files = sorted(glob.glob(os.path.join(root, "sigdb/capabilities/*.json")))
    for f in files:
        base = os.path.basename(f)
        if base == "not-rows.json":
            continue
        rel = repo_path(f, root)
        try:
            with open(f, encoding="utf-8") as fh:
                d = json.load(fh)
        except (OSError, ValueError) as e:
            rep.error(rel, f"not JSON: {e}")
            continue
        if not isinstance(d, dict) or d.get("format") != 1 or not isinstance(d.get("capabilities"), dict):
            rep.error(rel, 'needs {"format": 1, "area": ..., "capabilities": {...}}')
            continue
        extra = set(d) - {"format", "area", "comment", "capabilities"}
        if extra:
            rep.error(rel, f"unknown top-level keys {sorted(extra)}")
        if d.get("area") != base[:-5]:
            rep.error(rel, f'"area" must be the file stem "{base[:-5]}"')
        for name, e in d["capabilities"].items():
            if name in entries:
                rep.error(rel, f"{name}: also in {entries[name][0]}")
                continue
            entries[name] = (rel, e)
    not_rows = {}
    nr = os.path.join(root, "sigdb/capabilities/not-rows.json")
    if os.path.isfile(nr):
        with open(nr, encoding="utf-8") as fh:
            d = json.load(fh)
        not_rows = d.get("notRows", {}) if isinstance(d, dict) else {}
        for k, v in not_rows.items():
            if not isinstance(v, str) or not v.strip():
                rep.error("sigdb/capabilities/not-rows.json", f"{k}: needs a reason")
    return entries, not_rows


def strs(v):
    return isinstance(v, list) and all(isinstance(x, str) and x for x in v)


def check_entry(name, e, where, ctx, rep):
    w = f"{where}: {name}"
    if not isinstance(e, dict):
        rep.error(w, "an entry is an object")
        return
    unknown = set(e) - set(ENTRY_KEYS)
    if unknown:
        rep.error(w, f"unknown keys {sorted(unknown)}")
    kind = e.get("kind")
    if kind not in KINDS:
        rep.error(w, f"kind must be one of {list(KINDS)}")
    if not ROW_NAME.match(name) or ("*" in name) != (kind == "family"):
        rep.error(w, "a row name is 1-96 bytes of [A-Za-z0-9._/-]; only a family's name has a '*'")
    sides = e.get("sides")
    if not strs(sides) or not sides or any(s not in SIDES for s in sides) or len(set(sides)) != len(sides):
        rep.error(w, 'sides: a non-empty list of "server", "client"')
        sides = list(SIDES)
    if not isinstance(e.get("producer"), str) or not e.get("producer"):
        rep.error(w, "producer: the service (or core) whose code decides the row")
    cls = e.get("class")
    if cls not in (1, 2, 3, 4) or isinstance(cls, bool):
        rep.error(w, "class must be 1 (read), 2 (observe hook), 3 (write or steering), 4 (layout-dependent write)")
    if "game" in e and not isinstance(e["game"], bool):
        rep.error(w, "game: true or false")
    if e.get("confidence") not in CONFIDENCE:
        rep.error(w, f"confidence must be one of {list(CONFIDENCE)}")
    if e.get("confidence") == "guess" and not (isinstance(e.get("note"), str) and e["note"].strip()):
        rep.error(w, 'confidence "guess" needs a note saying what is not known')
    for k in ("api", "evidence"):
        if k in e and not strs(e[k]):
            rep.error(w, f"{k}: a list of strings")
    if "note" in e and not isinstance(e["note"], str):
        rep.error(w, "note: a string")
    if e.get("confidence") == "checked" and not e.get("evidence"):
        rep.error(w, 'confidence "checked" needs evidence (file:line a reviewer can open)')
    for ev in e.get("evidence", []) if strs(e.get("evidence", [])) else []:
        check_evidence(w, ev, ctx, rep)
    if kind == "family" and not (isinstance(e.get("pattern"), str) and e["pattern"]):
        rep.error(w, "a family needs a pattern (fnmatch over row names)")

    # inputs
    inp = e.get("inputs", {})
    if not isinstance(inp, dict) or set(inp) - set(INPUT_KEYS) or any(not strs(v) for v in inp.values()):
        rep.error(w, f"inputs: an object of string lists, keys {list(INPUT_KEYS)}")
        inp = {}
    feats = list(inp.get("features", []))
    if kind == "sigdb-feature":
        for s in sides:
            if name not in ctx["sigdb"][s]["features"]:
                rep.error(w, f"no sigdb feature of this name on the {s} side")
        for s in SIDES:  # the core reports a feature's verdict on every side that declares it
            if s not in sides and name in ctx["sigdb"][s]["features"]:
                rep.error(w, f"sigdb declares this feature on the {s} side too: sides must name it")
    check_sigdb(w, sides, feats, inp.get("symbols", []), inp.get("constants", []), ctx, rep)
    for r in inp.get("regmap", []):
        if r not in ctx["regmap"]:
            rep.error(w, f"regmap row {r}: not in regmap/common")
    for s in inp.get("engineProfile", []):
        if s not in ctx["engine"]:
            rep.error(w, f"engine profile section {s}: no profile in sigdb/engine has it")
    for t in inp.get("layouts", []):
        check_type(w, t, TYPE_NAME, "layout", ctx, rep)
    for t in inp.get("enums", []):
        check_type(w, t, ENUM_NAME, "enum", ctx, rep)
    for lit in inp.get("literals", []):
        check_literal(w, lit, ctx, rep)

    # hooks and writes
    hooks = e.get("hooks", [])
    if not isinstance(hooks, list) or any(not isinstance(h, dict) or set(h) - {"symbol", "site", "mode", "at"} or
                                          h.get("mode") not in HOOK_MODES or
                                          ("symbol" in h) == ("site" in h) or
                                          not isinstance(h.get("symbol", h.get("site")), str)
                                          for h in hooks):
        rep.error(w, 'hooks: a list of {"symbol": <sigdb symbol> | "site": <a target sigdb does not name>, '
                     '"mode": "observe"|"steer", "at": "<file:line>"}')
        hooks = []
    check_sigdb(w, sides, [], [h["symbol"] for h in hooks if "symbol" in h], [], ctx, rep)
    for h in hooks:
        if "at" in h:
            check_evidence(w, h["at"], ctx, rep)
    writes = e.get("writes", [])
    if not isinstance(writes, list) or any(not isinstance(x, dict) or set(x) - set(WRITE_KEYS) or
                                           not isinstance(x.get("what"), str) or
                                           any(k in x and not strs(x[k]) for k in WRITE_KEYS[1:-1])
                                           for x in writes):
        rep.error(w, f"writes: a list of objects with a \"what\" and string lists {list(WRITE_KEYS[1:-1])}")
        writes = []
    for x in writes:
        check_sigdb(w, sides, [], x.get("via", []), x.get("constants", []), ctx, rep)
        for t in x.get("layouts", []):
            check_type(w, t, TYPE_NAME, "layout", ctx, rep)
        for t in x.get("enums", []):
            check_type(w, t, ENUM_NAME, "enum", ctx, rep)
        if "at" in x:
            check_evidence(w, x["at"], ctx, rep)
        for lit in x.get("literals", []):
            check_literal(w, lit, ctx, rep)
        for section in x.get("engineProfile", []):
            if section not in ctx["engine"]:
                rep.error(w, f"engine profile section {section}: no profile in sigdb/engine has it")
    if e.get("game") is False:  # always on (no proof level applies), so nothing of the game may hide behind it
        named = [k for k in INPUT_KEYS if k != "capabilities" and inp.get(k)]
        if kind == "sigdb-feature" and any(ctx["sigdb"][s]["uses"].get(name) for s in SIDES):
            named.append("its sigdb feature's symbols or constants")
        if writes:
            named.append("writes")
        if any("symbol" in h for h in hooks):
            named.append("a hook on a sigdb symbol")
        if named:
            rep.error(w, f"game false (always on) but it names game inputs: {', '.join(named)}")
    if cls == 1 and (hooks or writes):
        rep.error(w, "class 1 (read) has no hooks and no writes")
    if cls == 2 and (writes or any(h["mode"] != "observe" for h in hooks)):
        rep.error(w, "class 2 (observe hook) has only observe hooks and no writes")
    if cls == 2 and not hooks:
        rep.error(w, "class 2 (observe hook) names its hooks")
    if cls in (3, 4) and e.get("confidence") == "checked" and not writes and not any(h["mode"] == "steer" for h in hooks):
        rep.error(w, "a checked class 3/4 row names its writes or its steering hooks")
    if cls == 4 and e.get("confidence") == "checked" and not any(x.get("constants") or x.get("layouts") or
                                                               x.get("literals") or x.get("engineProfile") for x in writes):
        rep.error(w, "a checked class 4 row names the layout (constants, layouts, engineProfile or literals) its writes go through")
    return inp.get("capabilities", []), feats


def check_literal(w, lit, ctx, rep):
    m = re.match(r"^(\S+:\d+(-\d+)?) \S", lit)
    if not m:
        rep.error(w, f'literal "{lit}": "<file>:<line> <the game value compiled in>"')
    else:
        check_evidence(w, m.group(1), ctx, rep)


def check_evidence(w, ev, ctx, rep):
    m = EVIDENCE.match(ev) if isinstance(ev, str) else None
    if not m:
        rep.error(w, f'evidence "{ev}": "<repo path>:<line>" or "<repo path>:<line>-<line>"')
        return
    lines = ctx["linecount"](m.group("file"))
    if lines is None:
        rep.error(w, f"evidence {ev}: no such file")
    elif int(m.group("end") or m.group("line")) > lines or int(m.group("line")) < 1:
        rep.error(w, f"evidence {ev}: the file has {lines} lines")


def check_sigdb(w, sides, feats, syms, consts, ctx, rep):
    for kind, names in (("features", feats), ("symbols", syms), ("constants", consts)):
        for n in names:
            have = [s for s in sides if (n in ctx["sigdb"][s]["features"] if kind == "features"
                                         else n in ctx["sigdb"][s][kind])]
            if not have:
                rep.error(w, f"sigdb {kind[:-1]} {n}: not declared on {'/'.join(sides)}")


def check_type(w, t, pat, what, ctx, rep):
    if not pat.match(t):
        rep.error(w, f'kiln.types {what} "{t}": "<qualified type>.<member>"' + (' or "<type>@size"' if what == "layout" else ""))
        return
    typ, _, member = t.rpartition("@" if t.endswith("@size") else ".")
    known = ctx["types"].get(typ)
    if known is not None and member != "size" and member not in known:  # None: not dumped, or a base outside the dumps
        rep.warn(w, f"kiln.types {what} {t}: the committed type dump of {typ} has no member {member}")


def find_cycle(graph):
    color, stack = {}, []

    def visit(n):
        color[n] = 1
        stack.append(n)
        for m in sorted(graph.get(n, ())):
            if color.get(m) == 1:
                return stack[stack.index(m):] + [m]
            if m not in color:
                c = visit(m)
                if c:
                    return c
        stack.pop()
        color[n] = 2
        return None

    for n in sorted(graph):
        if n not in color:
            c = visit(n)
            if c:
                return c
    return None


# ---- citations and their anchors ----
# A citation "<file>:<line>[-<line>]" names lines; its anchor (sigdb/capabilities/anchors/<area>.json) says what is on
# them: a snippet of one cited line that no other line of the file has, and that line's offset from the first cited line
# (0, the usual case, is written as the bare snippet). A citation holds while its anchor is on line <first> + <offset>.
# When a merge moves the code, the anchor is on another line, and that line names where the citation went. Cited lines
# none of which is unique (a brace, a blank line, a statement the file repeats) get a snippet of several whole lines
# from the first cited one on, as many as make it unique.
ANCHOR_DIR = "sigdb/capabilities/anchors"
ANCHOR_KEYS = ("format", "area", "comment", "anchors")   # an anchors file's keys (schema/capability-anchors.schema.json)
ANCHOR_MIN = 20                            # an anchor is a line's shortest prefix of whole tokens this long that is unique
ANCHOR_SPAN = 6                            # at most this many whole lines in a snippet of several
TRIVIAL = re.compile(r"^[\W_]*$")          # no letter or digit (blank, a brace, "});"): no snippet of its own
TOKEN = re.compile(r"\w+|[^\w\s]+|\s+")
RAW_CITE = re.compile(r'"(?P<cite>[^"\s:\\]+:\d+(?:-\d+)?)(?=["\s])')   # a citation as the manifest's JSON text has it
NO_COMMIT = "0" * 40                       # git blame's name for a line nobody committed yet


def collapse(s):
    return " ".join(s.split())


def text_lines(text):
    """The lines of a text as reading the file line by line counts them (no empty line after the last newline)."""
    lines = text.replace("\r\n", "\n").replace("\r", "\n").split("\n")
    if lines and lines[-1] == "":
        lines.pop()
    return lines


class Source:
    """A cited file's lines with their whitespace collapsed (an anchor survives re-indenting). A snippet of one line
    is found anywhere in a line; a snippet of several lines only from the start of its first line."""

    def __init__(self, text):
        self.flat = [collapse(x) for x in text_lines(text)]
        self.text = "\n".join(self.flat)
        self.starts, at = [], 0
        for x in self.flat:
            self.starts.append(at)
            at += len(x) + 1

    def __len__(self):
        return len(self.flat)

    def index(self):
        """collapsed line -> the lines (1-based) that are it."""
        if not hasattr(self, "_index"):
            self._index = {}
            for i, x in enumerate(self.flat, 1):
                self._index.setdefault(x, []).append(i)
        return self._index

    def holds(self, line, snippet):
        if not 1 <= line <= len(self.flat):
            return False
        if "\n" in snippet:
            return self.text.startswith(snippet, self.starts[line - 1])
        return snippet in self.flat[line - 1]

    def lines_with(self, snippet):
        """The lines (1-based) that hold the snippet."""
        out, i, several = [], self.text.find(snippet), "\n" in snippet
        while i >= 0:
            ln = bisect.bisect_right(self.starts, i)
            if (not several or self.starts[ln - 1] == i) and (not out or out[-1] != ln):
                out.append(ln)
            i = self.text.find(snippet, i + 1)
        return out

    def snippet(self, line):
        """The shortest prefix of whole tokens of a line, at least ANCHOR_MIN characters (or the whole line), that no
        other line of the file holds; None for a line with no letter or digit or one whose text is elsewhere too."""
        s = self.flat[line - 1]
        if TRIVIAL.match(s):
            return None
        pre = ""
        for tok in TOKEN.findall(s):
            pre += tok
            if tok.isspace() or (len(pre) < ANCHOR_MIN and pre != s):
                continue
            if self.text.count(pre) == 1:
                return pre
        return None

    def anchor(self, a, b):
        """(snippet, offset) for lines a-b: the first cited line a unique snippet can name; else whole lines from line
        a on, as many as make them unique (at most ANCHOR_SPAN: past that, those lines though the file has them twice:
        the citation is still checked at its place, but a move of it cannot be told from its twin)."""
        for line in range(a, min(b, len(self.flat)) + 1):
            s = self.snippet(line)
            if s:
                return s, line - a
        several = self.flat[a - 1]
        for n in range(2, ANCHOR_SPAN + 1):
            if a - 1 + n > len(self.flat):
                break
            several = "\n".join(self.flat[a - 1:a - 1 + n])
            if self.text.count(several) == 1 and not TRIVIAL.match(several):
                break
        return (several, 0) if several.strip() else None


def place(src, a, b, text, offset):
    """Where an anchor is: ("ok",) at its place; ("moved", a2, b2, line) when exactly one line holds it and the cited
    lines fit the file with it at its place; ("gone",) in no line; ("ambiguous", lines) in several, none at its place."""
    at = a + offset
    if src.holds(at, text):
        return ("ok",)
    hits = src.lines_with(text)
    if len(hits) == 1:
        d = hits[0] - at
        if a + d >= 1 and b + d <= len(src):
            return ("moved", a + d, b + d, hits[0])
        return ("ambiguous", hits)
    return ("gone",) if not hits else ("ambiguous", hits)


def parse_cite(s):
    m = EVIDENCE.match(s) if isinstance(s, str) else None
    if not m:
        return None
    return m.group("file"), int(m.group("line")), int(m.group("end") or m.group("line"))


def format_cite(path, a, b):
    return f"{path}:{a}" if a == b else f"{path}:{a}-{b}"


def cite_order(s):
    p = parse_cite(s)
    return (p[0], p[1], p[2]) if p else (s, 0, 0)


def citations(e):
    """(what, citation) for every citation of an entry: evidence, hooks[].at, writes[].at and the <file>:<line> a
    literal starts with (inputs.literals, writes[].literals). Malformed parts are check_entry's to report."""
    if not isinstance(e, dict):
        return

    def items(v):
        return [x for x in v if isinstance(x, str)] if isinstance(v, list) else []

    for ev in items(e.get("evidence")):
        yield "evidence", ev
    for h in e.get("hooks") if isinstance(e.get("hooks"), list) else []:
        if isinstance(h, dict) and isinstance(h.get("at"), str):
            yield "hook", h["at"]
    inp = e.get("inputs") if isinstance(e.get("inputs"), dict) else {}
    for lit in items(inp.get("literals")):
        yield "literal", lit.split(" ", 1)[0]
    for x in e.get("writes") if isinstance(e.get("writes"), list) else []:
        if isinstance(x, dict):
            if isinstance(x.get("at"), str):
                yield "write", x["at"]
            for lit in items(x.get("literals")):
                yield "literal", lit.split(" ", 1)[0]


def anchor_path(root, area):
    return os.path.join(root, ANCHOR_DIR, f"{area}.json")


def load_anchors(root, rep, areas):
    """area -> {citation: (snippet, offset)} from sigdb/capabilities/anchors/<area>.json."""
    out = {}
    for f in sorted(glob.glob(os.path.join(root, ANCHOR_DIR, "*.json"))):
        rel = repo_path(f, root)
        area = os.path.basename(f)[:-5]
        try:
            with open(f, encoding="utf-8") as fh:
                d = json.load(fh)
        except (OSError, ValueError) as e:
            rep.error(rel, f"not JSON: {e}")
            continue
        if not isinstance(d, dict) or d.get("format") != 1 or not isinstance(d.get("anchors"), dict):
            rep.error(rel, 'needs {"format": 1, "area": ..., "anchors": {"<file>:<line>[-<line>]": <anchor>, ...}}')
            continue
        extra = set(d) - set(ANCHOR_KEYS)
        if extra:
            rep.error(rel, f"unknown top-level keys {sorted(extra)}")
        if d.get("area") != area:
            rep.error(rel, f'"area" must be the file stem "{area}"')
        if area not in areas:
            rep.error(rel, f"no manifest sigdb/capabilities/{area}.json")
        got = out.setdefault(area, {})
        for cite, v in d["anchors"].items():
            text, offset = (v, 0) if isinstance(v, str) else \
                (v.get("text"), v.get("offset")) if isinstance(v, dict) and set(v) == {"text", "offset"} else (None, None)
            if (not parse_cite(cite) or not isinstance(text, str) or not text.strip() or
                    any(x != collapse(x) for x in text.split("\n")) or
                    not isinstance(offset, int) or isinstance(offset, bool) or offset < 0):
                rep.error(rel, f'{cite}: an anchor is "<snippet>" or {{"text": "<snippet>", "offset": <line - first, 0 or '
                               f'more>}}, the snippet with its whitespace collapsed, for a "<file>:<line>[-<line>]"')
                continue
            if offset > parse_cite(cite)[2] - parse_cite(cite)[1]:
                rep.error(rel, f"{cite}: offset {offset} is past the cited lines")
                continue
            got[cite] = (text, offset)
    return out


def area_of(where):
    return os.path.basename(where)[:-5]


def check_anchors(entries, anchors, source, rep):
    """Every citation's anchor is at its place: once per (manifest, citation), naming the entries that cite it."""
    users = {}
    for name, (where, e) in sorted(entries.items()):
        for what, cite in citations(e):
            users.setdefault((where, cite), (what, []))[1].append(name)
    cited = {}
    for (where, cite), (what, names) in sorted(users.items()):
        area = area_of(where)
        cited.setdefault(area, set()).add(cite)
        p = parse_cite(cite)
        src = source(p[0]) if p else None
        if not p or src is None or p[1] < 1 or p[1] > p[2] or p[2] > len(src):
            continue  # check_evidence reports a malformed citation, a missing file and lines past its end
        w = f"{where}: {names[0]}" + (f" (and {len(names) - 1} more)" if len(names) > 1 else "")
        anc = anchors.get(area, {}).get(cite)
        if anc is None:
            rep.warn(w, f"{what} {cite} has no anchor: capdeps.py --anchor gives it one")
            continue
        text, offset = anc
        r = place(src, p[1], p[2], text, offset)
        q = json.dumps(text, ensure_ascii=False)
        if r[0] == "moved":
            rep.error(w, f"{what} {cite} no longer holds the code it cites: its anchor {q} is on line {r[3]} now, so the "
                         f"citation is {format_cite(p[0], r[1], r[2])} (capdeps.py --fix rewrites it)")
        elif r[0] == "gone":
            rep.error(w, f"{what} {cite}: its anchor {q} is in no line of {p[0]}: the cited code changed; check the "
                         f"citation, drop its anchor ({ANCHOR_DIR}/{area}.json) and run capdeps.py --anchor")
        elif r[0] == "ambiguous":
            rep.error(w, f"{what} {cite}: its anchor {q} is not on line {p[1] + offset} but on lines "
                         f"{', '.join(map(str, r[1][:8]))}: check the citation, drop its anchor and run capdeps.py --anchor")
    for area, have in sorted(anchors.items()):
        for cite in sorted(set(have) - cited.get(area, set()), key=cite_order):
            rep.warn(f"{ANCHOR_DIR}/{area}.json", f"{cite}: an anchor of a citation the manifest does not have "
                                                  f"(capdeps.py --anchor drops it)")


def dump_anchors(area, anchors):
    lines = ["{", '  "format": 1,', f'  "area": {json.dumps(area)},',
             '  "comment": "Written by tools/capdeps/capdeps.py --anchor. Each citation of sigdb/capabilities/' + area +
             '.json -> a snippet of the code it cites (on its first line; with an offset: that many lines below it). '
             'sigdb/capabilities/README.md, Anchors.",',
             '  "anchors": {']
    keys = sorted(anchors, key=cite_order)
    for i, k in enumerate(keys):
        text, offset = anchors[k]
        v = {"text": text, "offset": offset} if offset else text
        lines.append(f"    {json.dumps(k)}: {json.dumps(v, ensure_ascii=False)}" + ("," if i + 1 < len(keys) else ""))
    return "\n".join(lines + ["  }", "}", ""])


def write_anchors(root, area, anchors):
    p = anchor_path(root, area)
    if not anchors:
        if os.path.isfile(p):
            os.remove(p)
        return
    os.makedirs(os.path.dirname(p), exist_ok=True)
    with open(p, "w", encoding="utf-8", newline="\n") as fh:
        fh.write(dump_anchors(area, anchors))


def strip_cites(node):
    """The manifest with every citation's <file>:<line> blanked: what a rewrite must leave as it was."""
    if isinstance(node, dict):
        return {k: strip_cites(v) for k, v in node.items()}
    if isinstance(node, list):
        return [strip_cites(v) for v in node]
    if isinstance(node, str) and EVIDENCE.match(node.split(" ", 1)[0]):
        return "<cite>" + node[len(node.split(" ", 1)[0]):]
    return node


def rewrite_manifest(path, change):
    """Rewrite citations in a manifest's text in place, nothing else: change(line number, citation) -> the new citation
    or None. Returns the number of citations rewritten."""
    with open(path, encoding="utf-8") as fh:
        text = fh.read()
    out, n = [], 0
    for no, ln in enumerate(text.split("\n"), 1):
        def sub(m):
            nonlocal n
            new = change(no, m.group("cite"))
            if new is None or new == m.group("cite"):
                return m.group(0)
            n += 1
            return f'"{new}'
        out.append(RAW_CITE.sub(sub, ln))
    new_text = "\n".join(out)
    if n:
        if strip_cites(json.loads(new_text)) != strip_cites(json.loads(text)):
            raise SystemExit(f"capdeps: {path}: a rewrite would change more than citations; nothing written")
        with open(path, "w", encoding="utf-8", newline="\n") as fh:
            fh.write(new_text)
    return n


def manifests(root):
    """(area, path, parsed) of every manifest that parses (the check reports the rest)."""
    for f in sorted(glob.glob(os.path.join(root, "sigdb/capabilities/*.json"))):
        if os.path.basename(f) == "not-rows.json":
            continue
        try:
            with open(f, encoding="utf-8") as fh:
                d = json.load(fh)
        except (OSError, ValueError):
            continue
        if isinstance(d, dict) and isinstance(d.get("capabilities"), dict):
            yield os.path.basename(f)[:-5], f, d


def read_anchors_quiet(root, areas):
    return load_anchors(root, Report(), areas)


def fix(root, source):
    """--fix: every citation whose anchor is on exactly one other line moves with it. Returns the number rewritten."""
    found = list(manifests(root))
    anchors = read_anchors_quiet(root, {a for a, _, _ in found})
    total = 0
    for area, path, d in found:
        have = anchors.get(area, {})
        moves = {}
        for cite in sorted({c for e in d["capabilities"].values() for _, c in citations(e)}, key=cite_order):
            p, anc = parse_cite(cite), have.get(cite)
            src = source(p[0]) if p and anc else None
            if src is None or p[1] < 1 or p[1] > p[2]:
                continue
            r = place(src, p[1], p[2], *anc)
            if r[0] == "moved":
                moves[cite] = format_cite(p[0], r[1], r[2])
                print(f"capdeps: FIX {repo_path(path, root)}: {cite} -> {moves[cite]} "
                      f"(its anchor {json.dumps(anc[0], ensure_ascii=False)} is on line {r[3]})")
        if not moves:
            continue
        total += rewrite_manifest(path, lambda no, c: moves.get(c))
        rekeyed = {}
        for cite, anc in have.items():
            new = moves.get(cite, cite)
            if new not in rekeyed or new == cite:
                rekeyed[new] = anc
        write_anchors(root, area, rekeyed)
    return total


class History:
    """The source a citation was written against: the cited file as of the commit that last wrote the citation's
    manifest line (git blame -w), or the working tree's for a line nobody committed or with no git.

    A lane sometimes commits its manifest before the code it cites is final (the citations fit the lane's later tree,
    not the commit's). So when the commit's file cannot be what its citations name (no such file, shorter than a
    citation, or a cited range of nothing but blank lines and braces), the lane's later commits of the file (up to the
    merge that ended the lane) are tried too, and the first that fits them best is taken."""

    def __init__(self, root):
        self.root, self.texts, self.maps, self.tips, self.first_parent = root, {}, {}, {}, None

    def git(self, *args):
        try:
            r = subprocess.run(["git", "-C", self.root, *args], capture_output=True)
        except OSError:
            return None
        return r.stdout.decode("utf-8", "replace") if r.returncode == 0 else None

    def blame(self, rel, rev=None, line=None):
        """line number of the manifest (at rev, else the working tree's) -> (the commit that last wrote it, the line's
        number and the file's path in that commit, (commit, path) of the line's earlier version or None);
        NO_COMMIT for a line nobody committed."""
        args = ["blame", "-w", "--porcelain"] + (["-L", f"{line},{line}"] if line else []) + ([rev] if rev else [])
        out = self.git(*args, "--", rel)
        lines, prev, name, cur = {}, {}, {}, None
        for ln in (out or "").split("\n"):
            m = re.match(r"^([0-9a-f]{40}) (\d+) (\d+)", ln)
            if m:
                cur = m.group(1)
                lines[int(m.group(3))] = (cur, int(m.group(2)))
            elif ln.startswith("previous ") and cur:
                sha, _, path = ln[9:].partition(" ")
                prev[cur] = (sha, path)
            elif ln.startswith("filename ") and cur:
                name[cur] = ln[9:]
        return {no: (c, o, name.get(c, rel), prev.get(c)) for no, (c, o) in lines.items()}

    def lines_at(self, commit, path):
        key = ("lines", commit, path)
        if key not in self.texts:
            text = self.git("show", f"{commit}:{path}")
            self.texts[key] = None if text is None else text.split("\n")
        return self.texts[key]

    def worktree_lines(self, path):
        key = ("worktree", path)
        if key not in self.texts:
            try:
                with open(os.path.join(self.root, path), encoding="utf-8") as fh:
                    self.texts[key] = fh.read().split("\n")
            except OSError:
                self.texts[key] = None
        return self.texts[key]

    def parents(self, commit):
        key = ("parents", commit)
        if key not in self.texts:
            self.texts[key] = (self.git("rev-list", "--parents", "-n1", commit) or "").split()[1:]
        return self.texts[key]

    def origin(self, no, cite, blamed):
        """The commit that wrote this citation into the manifest line: git blame names the last commit that changed
        the line, which may only have edited the rest of it (a comma when an item was added after it, a literal's
        words) or, a merge, taken it from one of its parents; while a parent's version of the line holds the same
        citation, blame goes on from there. A line edited but not committed has HEAD for its parent."""
        commit, orig, path, prev = blamed.get(no, (None, None, None, None))
        token = re.compile(r'"' + re.escape(cite) + r'(?=["\s])')
        for _ in range(64):  # each step is an older commit; the bound only guards against a loop
            if commit == NO_COMMIT:
                new, parents = self.worktree_lines(path), ["HEAD"]
            else:
                new, parents = (self.lines_at(commit, path), self.parents(commit)) if commit else (None, [])
            if not new:
                break
            step = None
            for parent in parents:
                ppath = prev[1] if prev else path
                old = self.lines_at(parent, ppath)
                if not old or not token.search("\n".join(old)):
                    continue
                key = ("pair", parent, ppath, commit, path)
                if key not in self.maps:
                    self.maps[key] = difflib.SequenceMatcher(None, old, new, autojunk=False).get_opcodes()
                for tag, i1, i2, j1, j2 in self.maps[key]:
                    if j1 < orig <= j2:
                        hits = [i1 + (orig - j1)] if tag == "equal" or (tag == "replace" and i2 - i1 == j2 - j1) else \
                            [i for i in range(i1 + 1, i2 + 1) if token.search(old[i - 1])] if tag == "replace" else []
                        if len(hits) == 1 and token.search(old[hits[0] - 1]):
                            step = (parent, ppath, hits[0])
                        break
                if step:
                    break
            again = self.blame(step[1], step[0], step[2]).get(step[2]) if step else None
            if not again:
                break
            commit, orig, path, prev = again
        return commit

    def at(self, commit, path):
        key = (commit, path)
        if key not in self.texts:
            text = self.git("show", f"{commit}:{path}")
            self.texts[key] = None if text is None else Source(text)
        return self.texts[key]

    def lane_tip(self, commit):
        """The last commit of the lane the commit was made on (the second parent of the merge that ended it), or None
        for a commit made on HEAD's first-parent line."""
        if commit not in self.tips:
            if self.first_parent is None:
                self.first_parent = set((self.git("rev-list", "--first-parent", "HEAD") or "").split())
            tip = None
            if commit not in self.first_parent:
                for m in (self.git("rev-list", "--ancestry-path", "--merges", "--reverse", f"{commit}..HEAD") or "").split():
                    parents = (self.git("rev-list", "--parents", "-n1", m) or "").split()
                    if len(parents) >= 3 and self.git("merge-base", "--is-ancestor", commit, parents[1]) is None:
                        tip = parents[2]
                        break
            self.tips[commit] = tip
        return self.tips[commit]

    @staticmethod
    def misfit(src, cites):
        """How badly a version of the file fits citations: no file at all, each one past its end (10), each range of
        nothing but blank lines and braces (1)."""
        if src is None:
            return float("inf")
        return sum(10 if b > len(src) else 1 if all(TRIVIAL.match(x) for x in src.flat[a - 1:b]) else 0
                   for a, b in cites)

    def reference(self, commit, path, cites):
        """(label, key, Source) of the file the citations (a, b) blamed to the commit were written against; None for
        the working tree's."""
        if commit in (None, NO_COMMIT):
            return None
        best = (self.misfit(self.at(commit, path), cites), commit)
        if best[0]:
            tip = self.lane_tip(commit)
            later = (self.git("rev-list", "--reverse", "--ancestry-path", f"{commit}..{tip}", "--", path) or ""
                     ).split() if tip else []
            if self.at(commit, path) is None and not later:  # code committed after the manifest, off any lane
                later = (self.git("rev-list", "--reverse", "--ancestry-path", f"{commit}..HEAD", "--", path) or ""
                         ).split()[:1]
            for c in later:
                score = self.misfit(self.at(c, path), cites)
                if score < best[0]:
                    best = (score, c)
        if self.at(best[1], path) is None:
            return None
        label = best[1][:8] if best[1] == commit else f"{best[1][:8]} (its lane, after {commit[:8]})"
        return label, best[1], self.at(best[1], path)

    def mapping(self, key, path, old, now):
        """old line -> line of now, for the lines difflib keeps and those of a block edited in place (replaced by as many
        lines)."""
        if (key, path) not in self.maps:
            m = {}
            for tag, i1, i2, j1, j2 in difflib.SequenceMatcher(None, old.flat, now.flat, autojunk=False).get_opcodes():
                if tag == "equal" or (tag == "replace" and i2 - i1 == j2 - j1):
                    m.update((i1 + k + 1, j1 + k + 1) for k in range(i2 - i1))
            self.maps[(key, path)] = m
        return self.maps[(key, path)]

    def follow(self, ref, path, a, b, now):
        """Where lines a-b of the cited file as written (ref, from reference()) are in the working tree's (now):
        (a2, b2, from, note), or None when none of the cited lines is there any more.
        1. The cited lines unchanged: where now has them, the one place, or of several the one nearest where difflib
           puts the first of them.
        2. Changed: from the first to the last cited line difflib keeps (lines with a letter or digit when there are
           any: a brace or a blank line matches anywhere), the lines around them kept. Should that more than double
           the citation (and by more than 10 lines), the cited lines went apart: it keeps its length from its first
           kept line and the note says so."""
        if ref is None:
            return a, b, None, None
        label, key, old = ref
        if old.flat == now.flat:
            return a, b, label, None
        if b > len(old):
            return None
        m = self.mapping(key, path, old, now)
        kept = [k for k in range(a, b + 1) if k in m]
        block, n = old.flat[a - 1:b], b - a + 1
        hits = [i for i in now.index().get(block[0], ()) if now.flat[i - 1:i - 1 + n] == block]
        if hits:
            near = m[kept[0]] - (kept[0] - a) if kept else None
            if len(hits) == 1 or near is not None:
                at = hits[0] if len(hits) == 1 else min(hits, key=lambda i: (abs(i - near), i))
                return at, at + n - 1, label, None
        if not kept:
            return None
        some = [k for k in kept if not TRIVIAL.match(old.flat[k - 1])] or kept
        lo, hi = some[0], some[-1]
        a2, b2, note = m[lo] - (lo - a), m[hi] + (b - hi), None
        if (b2 - a2) - (b - a) > max(10, n):
            b2, note = a2 + (b - a), f"its lines went apart (to {m[hi] + (b - hi)}): it keeps its length; check its end"
        a2, b2 = max(1, a2), min(len(now), b2)
        return (a2, b2, label, note) if a2 <= b2 else None


def anchor(root, source):
    """--anchor: every citation with no anchor follows its code from the commit that wrote it, then gets an anchor; the
    anchors of citations no manifest has go. Returns (anchored, rewritten, left, spread): left, the citations it could not
    follow (not anchored); spread, those whose cited lines went apart (anchored where their first kept line is)."""
    found = list(manifests(root))
    anchors = read_anchors_quiet(root, {a for a, _, _ in found})
    hist = History(root)
    anchored = rewritten = 0
    left, spread = [], []
    for area, path, d in found:
        rel = repo_path(path, root)
        have = dict(anchors.get(area, {}))
        todo = []          # (manifest line, citation, file, first, last) of every occurrence with no anchor
        with open(path, encoding="utf-8") as fh:
            for no, ln in enumerate(fh.read().split("\n"), 1):
                for m in RAW_CITE.finditer(ln):
                    cite = m.group("cite")
                    p = parse_cite(cite)
                    now = source(p[0]) if p else None
                    if cite not in have and now is not None and 1 <= p[1] <= p[2]:
                        todo.append((no, cite) + p)
        blamed = hist.blame(rel) if todo else {}
        written = {(no, cite): hist.origin(no, cite, blamed) for no, cite, _, _, _ in todo}
        groups = {}        # (commit, file) -> the cited ranges written in that commit: they choose its reference
        for no, cite, f, a, b in todo:
            groups.setdefault((written[(no, cite)], f), []).append((a, b))
        refs = {k: hist.reference(k[0], k[1], v) for k, v in groups.items()}
        moves = {}         # (manifest line, citation) -> the citation where its code is now
        unfollowed = set()  # citations an occurrence of which could not be followed: anchoring would bless them unseen
        for no, cite, f, a, b in todo:
            ref = refs[(written[(no, cite)], f)]
            r = hist.follow(ref, f, a, b, source(f))
            last = blamed.get(no, (None,))[0]
            if r is None and last != written[(no, cite)]:  # the line as its last commit left it, if that one follows
                r = hist.follow(hist.reference(last, f, [(a, b)]), f, a, b, source(f))
            if r is None:
                unfollowed.add(cite)
                left.append(f"{rel}:{no}: {cite}: none of its lines as of {ref[0]} is in {f} now")
                continue
            new = format_cite(f, r[0], r[1])
            if new != cite:
                moves[(no, cite)] = new
                print(f"capdeps: FOLLOW {rel}:{no}: {cite} -> {new} (as written in {r[2]})")
            if r[3]:
                spread.append(f"{rel}:{no}: {cite} -> {new}: {r[3]}")
        rewritten += rewrite_manifest(path, lambda no, c: moves.get((no, c)))
        with open(path, encoding="utf-8") as fh:
            d = json.load(fh)
        cites = {c for e in d["capabilities"].values() for _, c in citations(e)}
        for cite in sorted(cites - set(have) - unfollowed, key=cite_order):
            p = parse_cite(cite)
            now = source(p[0]) if p else None
            if now is None or p[1] < 1 or p[1] > p[2] or p[2] > len(now):
                continue
            got = now.anchor(p[1], p[2])
            if got is None:
                left.append(f"{rel}: {cite}: no cited line has text no other line of {p[0]} has")
                continue
            have[cite] = got
            anchored += 1
        for cite in set(have) - cites:
            del have[cite]
        if have != anchors.get(area, {}) or (have and not os.path.isfile(anchor_path(root, area))):
            write_anchors(root, area, have)
    return anchored, rewritten, left, spread


def source_cache(root):
    """path -> Source of the repository file (None when there is none), each read once."""
    cache = {}

    def source(p):
        if p not in cache:
            fp = os.path.join(root, p)
            if not os.path.isfile(fp):
                cache[p] = None
            else:
                with open(fp, encoding="utf-8", errors="replace") as fh:
                    cache[p] = Source(fh.read())
        return cache[p]
    return source


def manifest_areas(root):
    return {os.path.basename(f)[:-5] for f in glob.glob(os.path.join(root, "sigdb/capabilities/*.json"))} - {"not-rows"}


def run(root, caps_json=(), quiet=False):
    rep = Report(quiet)
    source = source_cache(root)

    def linecount(p):
        s = source(p)
        return None if s is None else len(s)

    ctx = {"sigdb": load_sigdb(root), "regmap": load_regmap(root), "engine": load_engine_sections(root),
           "types": load_types(root), "linecount": linecount}
    entries, not_rows = load_manifest(root, rep)
    anchors = load_anchors(root, rep, manifest_areas(root))
    literals, reported = scan_code(root)
    declared = code_rows(root)
    features = set(ctx["sigdb"]["server"]["features"]) | set(ctx["sigdb"]["client"]["features"])
    families = {n: e for n, (_, e) in entries.items() if isinstance(e, dict) and e.get("kind") == "family"}

    graph = {}
    for name, (where, e) in sorted(entries.items()):
        r = check_entry(name, e, where, ctx, rep)
        if r is None:
            continue
        caps, feats = r
        if e.get("kind") != "family" and name not in features and name not in declared and name not in literals:
            rep.error(f"{where}: {name}", "no such capability row: not a sigdb feature, service, core row or a string "
                                          "literal in Kiln's sources")
        edges = set(caps) | {f for f in feats if f != name}
        for c in caps:
            if c not in entries and not any(fnmatch.fnmatchcase(c, f.get("pattern", "")) for f in families.values()):
                rep.error(f"{where}: {name}", f"capability {c}: no manifest entry")
        graph.setdefault(name, set()).update(edges)
    for side in SIDES:  # sigdb's own "requires" edges are capability edges too
        for f, req in ctx["sigdb"][side]["features"].items():
            graph.setdefault(f, set()).update(req)
    cyc = find_cycle(graph)
    if cyc:
        rep.error("sigdb/capabilities", "capability cycle: " + " -> ".join(cyc))

    def covered(n):
        return n in entries or n in not_rows or any(fnmatch.fnmatchcase(n, f.get("pattern", "")) for f in families.values())

    missing = {}
    for f in sorted(features):
        missing.setdefault(f, "sigdb feature")
    for n, at in declared.items():
        missing.setdefault(n, at)
    for n, at in reported.items():
        missing.setdefault(n, at)
    for n, at in sorted(missing.items()):
        if not covered(n):
            rep.warn(n, f"capability row with no manifest entry ({at})")
    for path in caps_json:
        with open(path, encoding="utf-8") as fh:
            rows = json.load(fh).get("capabilities", [])
        for r in rows:
            n = r.get("name", "")
            if not covered(n) and not n.startswith("sig/"):
                rep.warn(n, f"row of {os.path.basename(os.path.dirname(os.path.dirname(path)))} "
                            f"(source {r.get('source')}) has no manifest entry")
    for n in sorted(not_rows):
        if n in entries:
            rep.error("sigdb/capabilities/not-rows.json", f"{n}: has a manifest entry too")
    check_anchors(entries, anchors, source, rep)

    classes = {}
    for _, e in entries.values():
        if isinstance(e, dict) and e.get("class") in (1, 2, 3, 4):
            classes[e["class"]] = classes.get(e["class"], 0) + 1
    out = rep.errors + ([] if quiet else rep.warns)
    for ln in out:
        print(ln)
    cites = {(area_of(w), c) for w, e in entries.values() for _, c in citations(e)}
    held = sum(1 for area, c in cites if c in anchors.get(area, {}))
    summary = (f"{len(entries)} entries (class 1: {classes.get(1, 0)}, 2: {classes.get(2, 0)}, 3: {classes.get(3, 0)}, "
               f"4: {classes.get(4, 0)}), {len(cites)} citations ({held} anchored), {len(rep.errors)} errors, "
               f"{len(rep.warns)} warnings")
    print(f"capdeps: {'FAILED' if rep.errors else 'OK'}: {summary}")
    return 1 if rep.errors else 0


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--root", default=os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__)))))
    ap.add_argument("--caps-json", action="append", default=[], help="a capabilities.json a real run wrote")
    ap.add_argument("--quiet", action="store_true", help="errors and the summary only")
    ap.add_argument("--fix", action="store_true", help="move every citation whose anchor moved with it, then check")
    ap.add_argument("--anchor", action="store_true",
                    help="anchor every citation with no anchor (following its code from the commit that wrote it), "
                         "drop anchors no citation has, then check")
    a = ap.parse_args(argv)
    if not os.path.isdir(os.path.join(a.root, "sigdb")):
        print(f"capdeps: {a.root} is not a Kiln repository", file=sys.stderr)
        return 2
    if a.fix:
        print(f"capdeps: --fix: {fix(a.root, source_cache(a.root))} citations rewritten")
    if a.anchor:
        anchored, rewritten, left, spread = anchor(a.root, source_cache(a.root))
        for x in spread:
            print(f"capdeps: CHECK {x}")
        for x in left:
            print(f"capdeps: LEFT {x}")
        print(f"capdeps: --anchor: {anchored} citations anchored, {rewritten} followed their code ({len(spread)} to "
              f"check), {len(left)} left for a hand")
    return run(a.root, a.caps_json, a.quiet)


if __name__ == "__main__":
    sys.exit(main())
