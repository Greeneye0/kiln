#!/usr/bin/env python3
"""capdeps: check the capability dependency manifest (sigdb/capabilities/*.json, sigdb/capabilities/README.md).

    python3 -I tools/capdeps/capdeps.py [--root <repo>] [--caps-json <capabilities.json> ...] [--quiet]
    python3 -I tools/capdeps/capdeps.py --fix | --accept <citation> ...

  --fix     write what can be written without judgement: a citation of a line becomes one of the function around it, a
            citation of a function that was renamed gets the new name, a citation without a snippet gets one, and snippets
            no citation needs go. What needs a person is listed ("capdeps: LEFT"). A branch with line citations runs it
            before it merges (every branch gets the same names, so few conflicts are left) or after: resolve the
            manifests, leave the anchors files as the merge made them, then --fix. It reads both sides' snippets from git.
  --accept  the cited code changed and the entry still holds: the citation's lost snippets are replaced by what is there now.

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
  - a citation (evidence, hooks[].at, writes[].at, the first word of a literal) that names a line, a file that is not
    there, or a function, type, key or heading its file does not have (tools/capdeps/scopes.py finds them);
  - a citation whose snippet (sigdb/capabilities/anchors/<area>.json) is no longer in the function it names: the code
    changed or went elsewhere; an anchors file that breaks its format (schema/capability-anchors.schema.json).
Warnings (exit 0), "capdeps: WARN ...":
  - snippets of a citation the manifest does not have;
  - a capability row found in the code with no manifest entry: every sigdb feature, every service (#define
    KILN_*_SERVICE), every core row of caps.cpp, every gate name (native/core/gates), and every row-shaped string literal
    in a source that reports capabilities, unless sigdb/capabilities/not-rows.json lists it;
  - with --caps-json: a row a real run wrote with no entry (registry.* and sig/* rows are families);
  - a kiln.types name whose type is in a committed type dump (sigdb/types) without that member.
The last line is "capdeps: OK: ..." or "capdeps: FAILED: ...". Exit 0 ok (warnings allowed), 1 errors, 2 usage.
"""
import argparse
import bisect
import fnmatch
import glob
import json
import os
import re
import subprocess
import sys

sys.path.insert(0, os.path.dirname(os.path.realpath(__file__)))
import scopes  # noqa: E402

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
CITE = re.compile(r'^(?P<file>[^#:\s]+)(?:#(?P<name>[^\s"\\]+))?$')
LINE_CITE = re.compile(r"^(?P<file>[^#:\s]+):(?P<line>\d+)(-(?P<end>\d+))?$")   # what --fix still reads
COMMENT = re.compile(r"//|/\*|\*(?:[\s/]|$)|#(?:\s|$)|<!--")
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


def check_sigdb_formats(root, rep):
    """The core loads no document without "format": 1 (sigdb.cpp), so what only such a file declares is off at run time."""
    for p in sorted(glob.glob(os.path.join(root, "sigdb/symbols/*.json")) + glob.glob(os.path.join(root, "sigdb/symbols/*.d/*.json"))):
        with open(p, encoding="utf-8") as fh:
            if json.load(fh).get("format") != 1:
                rep.error(os.path.relpath(p, root), 'needs "format": 1, or the core does not load the file')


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
            rows.setdefault(m.group(1), f"{rel}:{t.count(chr(10), 0, m.start()) + 1}")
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
        rep.error(w, 'confidence "checked" needs evidence (a function a reviewer can open)')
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
                     '"mode": "observe"|"steer", "at": "<file>#<function>"}')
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
    cite, _, value = lit.partition(" ")
    if not value.strip():
        rep.error(w, f'literal "{lit}": "<file>#<function> <the game value compiled in>"')
    else:
        check_evidence(w, cite, ctx, rep)


def check_evidence(w, ev, ctx, rep):
    line, m = LINE_CITE.match(ev), CITE.match(ev)
    if line:
        rep.error(w, f"{ev} names a line, and lines move: cite the function, type, key or heading ({FIX} does it)")
    elif not m:
        rep.error(w, f'evidence "{ev}": "<repo path>#<function, type, key or heading>", or "<repo path>" for a whole file')
    elif ctx["source"](m["file"]) is None:
        rep.error(w, f"evidence {ev}: no such file")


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


# ---- citations and their snippets ----
# A citation "<file>#<name>" names a function, a type, a key or a heading (scopes.py); "<file>" alone the whole file. Its
# snippets (sigdb/capabilities/anchors/<area>.json) are lines of the code it was written for: they must still be inside.
# So code may move and lines may shift, and a cited function that loses what was cited is an error.
FIX = "pipe fix capdeps, or capdeps.py --fix,"
ANCHOR_DIR = "sigdb/capabilities/anchors"
ANCHOR_KEYS = ("format", "area", "comment", "anchors")   # an anchors file's keys (schema/capability-anchors.schema.json)
ANCHOR_MIN = 20                            # a snippet is a line's shortest prefix of whole tokens this long that is unique
ANCHOR_SPAN = 6                            # at most this many whole lines in a snippet of several
SMALL_TYPE = 40                            # lines: a longer type is cited by the member that holds the snippet
TRIVIAL = re.compile(r"^[\W_]*$")          # no letter or digit (blank, a brace, "});"): no snippet of its own
HEADER = re.compile(r"^(#!|(//|#|/\*|<!--) ?SPDX-)")  # a file's first line, cited to mean the file
TOKEN = re.compile(r"\w+|[^\w\s]+|\s+")
RAW_CITE = re.compile(r'"(?P<cite>[^"\s#:]+(?::\d+(?:-\d+)?|#[^"\s]+))(?=["\s])')   # a citation as the manifest's text has it


def collapse(s):
    return " ".join(s.split())


def text_lines(text):
    """The lines of a text as reading the file line by line counts them (no empty line after the last newline)."""
    lines = text.replace("\r\n", "\n").replace("\r", "\n").split("\n")
    if lines and lines[-1] == "":
        lines.pop()
    return lines


class Source:
    """A cited file's lines with their whitespace collapsed (a snippet survives re-indenting), and what they belong to."""

    def __init__(self, path, text):
        self.path, self.raw = path, text
        self.flat = [collapse(x) for x in text_lines(text)]
        self.text = "\n".join(self.flat)
        self.starts, at = [], 0
        for x in self.flat:
            self.starts.append(at)
            at += len(x) + 1

    def __len__(self):
        return len(self.flat)

    def scopes(self):
        """What the file names, the smallest first."""
        if not hasattr(self, "_scopes"):
            self._scopes = sorted(scopes.scopes(self.path, self.raw), key=lambda s: (s.last - s.first, s.first))
        return self._scopes

    def ranges(self, name):
        """The (first, last) lines a citation's name stands for; the whole file without a name."""
        return [(s.first, s.last) for s in self.scopes() if s.name == name] if name else [(1, len(self))]

    def lines_with(self, snippet):
        """The lines (1-based) that hold the snippet: one line of it anywhere in a line, several from the start of the first."""
        out, i, several = [], self.text.find(snippet), "\n" in snippet
        while i >= 0:
            ln = bisect.bisect_right(self.starts, i)
            if (not several or self.starts[ln - 1] == i) and (not out or out[-1] != ln):
                out.append(ln)
            i = self.text.find(snippet, i + 1)
        return out

    def inside(self, snippet, ranges):
        more = snippet.count("\n")
        return any(a <= ln and ln + more <= b for ln in self.lines_with(snippet) for a, b in ranges)

    def named(self, a, b, line):
        """What lines a-b belong to; "" for the file. A long type stands for one line's member, line being the one that matters most.
        When a-b reach over several: the file if they are half of it, else what holds half of them, else the type around them; with no type
        around, what holds a quarter of them, else the file."""
        def held(s):
            return min(b, s.last) - max(a, s.first) + 1

        def long(s):
            return s.whole and s.last - s.first >= SMALL_TYPE
        around = [s for s in self.scopes() if s.first <= a and b <= s.last]
        if around and not long(around[0]):
            return around[0].name
        if a == b:
            return next((s.name for s in self.scopes() if s.first <= line <= s.last), "")
        if 2 * (b - a + 1) >= len(self):
            return ""
        best = max((s for s in self.scopes() if held(s) > 0 and not long(s)), key=lambda s: (held(s), s.first <= line <= s.last), default=None)
        if best and held(best) * (2 if around else 4) >= b - a + 1:
            return best.name
        return around[0].name if around else ""

    def home(self, snippets):
        """The one name whose lines hold all the snippets now, or None."""
        names = None
        for t in snippets:
            here = {self.named(ln, ln + t.count("\n"), ln) for ln in self.lines_with(t)}
            names = here if names is None else names & here
        return names.pop() if names and len(names) == 1 else None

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
        """(snippet, line) for lines a-b: the first line, code before comments, a unique snippet can name; else whole lines from line a on, as
        many as make them unique (at most ANCHOR_SPAN, though the file may have those twice)."""
        lines = range(a, min(b, len(self.flat)) + 1)
        for line in [n for n in lines if not COMMENT.match(self.flat[n - 1])] + [n for n in lines if COMMENT.match(self.flat[n - 1])]:
            s = self.snippet(line)
            if s:
                return s, line
        several = self.flat[a - 1]
        for n in range(2, ANCHOR_SPAN + 1):
            if a - 1 + n > len(self.flat):
                break
            several = "\n".join(self.flat[a - 1:a - 1 + n])
            if self.text.count(several) == 1 and not TRIVIAL.match(several):
                break
        return (several, a) if several.strip() else None


def cite(path, name):
    return f"{path}#{name}" if name else path


def parse_cite(s):
    """(file, name) of a citation, "" for a whole file; None for a line citation or something else."""
    m = CITE.match(s) if isinstance(s, str) else None
    return (m["file"], m["name"] or "") if m else None


def citations(e):
    """(what, citation) for every citation of an entry: evidence, hooks[].at, writes[].at and the first word of a literal
    (inputs.literals, writes[].literals). Malformed parts are check_entry's to report."""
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


def good_snippet(t):
    return isinstance(t, str) and bool(t.strip()) and all(x == collapse(x) for x in t.split("\n"))


def load_anchors(root, rep, areas):
    """area -> {citation: [snippet]} from sigdb/capabilities/anchors/<area>.json."""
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
        if isinstance(d, dict) and d.get("format") == 1:
            rep.error(rel, f"it is from the time of line citations: {FIX} rewrites it")
            continue
        if not isinstance(d, dict) or d.get("format") != 2 or not isinstance(d.get("anchors"), dict):
            rep.error(rel, 'needs {"format": 2, "area": ..., "anchors": {"<file>#<name>": ["<snippet>", ...], ...}}')
            continue
        extra = set(d) - set(ANCHOR_KEYS)
        if extra:
            rep.error(rel, f"unknown top-level keys {sorted(extra)}")
        if d.get("area") != area:
            rep.error(rel, f'"area" must be the file stem "{area}"')
        if area not in areas:
            rep.error(rel, f"no manifest sigdb/capabilities/{area}.json")
        got = out.setdefault(area, {})
        for c, v in d["anchors"].items():
            if not parse_cite(c) or not isinstance(v, list) or not v or not all(good_snippet(t) for t in v):
                rep.error(rel, f'{c}: "<file>#<name>": a list of snippets, each a piece of a line (or whole lines) with its '
                               f'whitespace collapsed')
                continue
            got[c] = v
    return out


def area_of(where):
    return os.path.basename(where)[:-5]


def quoted(t):
    return json.dumps(t, ensure_ascii=False)


def check_anchors(entries, anchors, source, rep):
    """Every citation's name is in its file and its snippets are inside: once per (manifest, citation), naming the entries."""
    users = {}
    for name, (where, e) in sorted(entries.items()):
        for what, c in citations(e):
            users.setdefault((where, c), (what, []))[1].append(name)
    cited = {}
    for (where, c), (what, names) in sorted(users.items()):
        area = area_of(where)
        cited.setdefault(area, set()).add(c)
        p = parse_cite(c)
        src = source(p[0]) if p else None
        if src is None:
            continue  # check_evidence reports a malformed citation and a missing file
        w = f"{where}: {names[0]}" + (f" (and {len(names) - 1} more)" if len(names) > 1 else "")
        have, ranges = anchors.get(area, {}).get(c, []), src.ranges(p[1])
        gone = [t for t in have if not src.inside(t, ranges)]
        if gone or not ranges:
            now = src.home(have if not ranges else gone) if have else None
            now = f"; that code is in {cite(p[0], now)} now" if now is not None and now != p[1] else ""
            if now and len(gone) == len(have):
                now += f" ({FIX} follows it)"
            if not ranges:
                rep.error(w, f"{what} {c}: {p[0]} names nothing {p[1]}{now}")
            else:
                rep.error(w, f"{what} {c}: the cited code changed, {quoted(gone[0])}"
                             f"{f' and {len(gone) - 1} more' if gone[1:] else ''} is no longer in it{now}. Look whether the entry still "
                             f"holds, correct it if not, then capdeps.py --accept '{c}'")
        elif p[1] and not have:
            rep.error(w, f"{what} {c} has no snippet of the code it means: {FIX} gives it one")
    for area, have in sorted(anchors.items()):
        for c in sorted(set(have) - cited.get(area, set())):
            rep.warn(f"{ANCHOR_DIR}/{area}.json", f"{c}: snippets of a citation the manifest does not have ({FIX} drops them)")


def dump_anchors(area, anchors):
    lines = ["{", '  "format": 2,', f'  "area": {json.dumps(area)},',
             '  "comment": "Written by tools/capdeps/capdeps.py --fix. Each citation of sigdb/capabilities/' + area +
             '.json -> snippets of the code it was written for, which must still be inside what it names. '
             'sigdb/capabilities/README.md, Snippets.",',
             '  "anchors": {']
    keys = sorted(k for k in anchors if anchors[k])
    for i, k in enumerate(keys):
        some = ["      " + quoted(t) for t in anchors[k]]
        lines.append(f"    {quoted(k)}: [\n" + ",\n".join(some) + "\n    ]" + ("," if i + 1 < len(keys) else ""))
    return "\n".join(lines + ["  }", "}", ""])


def write_anchors(root, area, anchors):
    p = anchor_path(root, area)
    if not any(anchors.values()):
        if os.path.isfile(p):
            os.remove(p)
        return
    text = dump_anchors(area, anchors)
    if os.path.isfile(p):
        with open(p, encoding="utf-8") as fh:
            if fh.read() == text:
                return
    os.makedirs(os.path.dirname(p), exist_ok=True)
    with open(p, "w", encoding="utf-8", newline="\n") as fh:
        fh.write(text)


def strip_cites(node, key=None):
    """The manifest without its citations: what a rewrite must leave as it was."""
    if key == "at":
        return "<cite>"
    if key == "evidence" and isinstance(node, list):
        return bool(node)
    if key == "literals" and isinstance(node, list):
        return [x.partition(" ")[2] if isinstance(x, str) else x for x in node]
    if isinstance(node, dict):
        return {k: strip_cites(v, k) for k, v in node.items()}
    if isinstance(node, list):
        return [strip_cites(v) for v in node]
    return node


def once(text):
    """The manifest's text with every evidence list naming a function once: two lines of one function became the same."""
    out, at = [], 0
    for m in re.finditer(r'"evidence"\s*:\s*(?=\[)', text):
        _, end = json.JSONDecoder().raw_decode(text, m.end())
        words = list(re.finditer(r'"(?:[^"\\]|\\.)*"', text[m.end():end]))
        seen, new = set(), []
        for i, x in enumerate(words):
            if x[0] in seen:
                continue
            seen.add(x[0])
            new.append((text[m.end() + words[i - 1].end():m.end() + x.start()] if new else text[m.end():m.end() + x.start()]) + x[0])
        if words:
            out += [text[at:m.end()], *new]
            at = m.end() + words[-1].end()
    return "".join(out) + text[at:]


def rewrite_manifest(path, change):
    """Rewrite citations in a manifest's text in place, nothing else: change is {citation: the new one}."""
    with open(path, encoding="utf-8") as fh:
        text = fh.read()
    new = once(RAW_CITE.sub(lambda m: '"' + change.get(m["cite"], m["cite"]), text))
    if new == text:
        return
    if strip_cites(json.loads(new)) != strip_cites(json.loads(text)):
        raise SystemExit(f"capdeps: {path}: a rewrite would change more than citations; nothing written")
    with open(path, "w", encoding="utf-8", newline="\n") as fh:
        fh.write(new)


def manifests(root, bad=None):
    """(area, path, parsed) of every manifest that parses. The check reports the rest; bad gets a line for each."""
    for f in sorted(glob.glob(os.path.join(root, "sigdb/capabilities/*.json"))):
        if os.path.basename(f) == "not-rows.json":
            continue
        try:
            with open(f, encoding="utf-8") as fh:
                d = json.load(fh)
        except (OSError, ValueError) as e:
            if bad is not None:
                bad.append(f"{repo_path(f, root)}: not JSON ({e}). Marks of a merge? Resolve them first")
            continue
        if isinstance(d, dict) and isinstance(d.get("capabilities"), dict):
            yield os.path.basename(f)[:-5], f, d


def committed(root, area, places):
    """An area's anchors file at each of these places of git that has one (":2:" and ":3:" are the sides of a merge that is not
    finished). None without git: pipe fix works on a copy of the files."""
    out = []
    for at in places:
        try:
            r = subprocess.run(["git", "-C", root, "show", f"{at}./{ANCHOR_DIR}/{area}.json"], capture_output=True)
            d = json.loads(r.stdout) if r.returncode == 0 else None
        except (OSError, ValueError):
            continue
        if isinstance(d, dict):
            out.append(d)
    return out


def old_anchors(docs):
    """{line citation: (snippet, its line minus the first cited one)} of anchors files from the time of line citations."""
    out = {}
    for d in docs:
        if d.get("format") == 1 and isinstance(d.get("anchors"), dict):
            for c, v in d["anchors"].items():
                out.setdefault(c, (v, 0) if isinstance(v, str) else (v["text"], v["offset"]))
    return out


def kept(root, area, cites):
    """What is known of the code these citations were written for: ({citation: snippets}, old_anchors, whether two sides of a merge
    were read), or a text that says why nothing is."""
    p = anchor_path(root, area)
    try:
        with open(p, encoding="utf-8") as fh:
            docs = [json.load(fh)]
    except FileNotFoundError:
        docs = []
    except (OSError, ValueError) as e:
        docs = committed(root, area, (":2:", ":3:"))
        if len(docs) != 2:
            return f"{repo_path(p, root)}: not JSON ({e}), and git has no two sides of a merge for it: put back the last good one"
    docs = [d for d in docs if isinstance(d, dict)]
    have = {}
    for d in docs:
        if d.get("format") == 2 and isinstance(d.get("anchors"), dict):
            for c, v in d["anchors"].items():
                if parse_cite(c) and isinstance(v, list) and all(good_snippet(t) for t in v):
                    have[c] = list(dict.fromkeys([*have.get(c, ()), *v]))
    old, merge = old_anchors(docs), len(docs) == 2
    if any(LINE_CITE.match(c) and c not in old for c in cites):  # after a merge the other side's file is here, and the line is another one
        more = old_anchors([*docs, *committed(root, area, ("HEAD:", "MERGE_HEAD:", "HEAD^1:", "HEAD^2:"))])
        old, merge = more, merge or more != old
    return have, old, merge


def from_line(src, m, old):
    """A line citation -> (name, snippet), or a string that says why not. With an old snippet, the lines are where that is now."""
    a, b = int(m["line"]), int(m["end"] or m["line"])
    if old:
        text, offset = old
        hits = src.lines_with(text)
        if a + offset not in hits:
            if len(hits) != 1:
                return f"its code {quoted(text)} is " + ("nowhere in the file" if not hits else f"on lines {', '.join(map(str, hits[:8]))}")
            a, b = a + hits[0] - (a + offset), b + hits[0] - (a + offset)
        line = a + offset
    if not 1 <= a <= b <= len(src):
        return f"the file has {len(src)} lines"
    if not old:
        found = src.anchor(a, b)
        text, line = found or ("", a)
    name = src.named(a, b, line)
    if name and text and not src.inside(text, src.ranges(name)):   # it reached past the end of what the line is in
        first, last = max(src.ranges(name), key=lambda r: (r[0] <= line <= r[1], min(b, r[1]) - max(a, r[0])))
        line = min(max(line, first, a), last)
        text = next(filter(None, map(src.snippet, [*range(line, last + 1), *range(line - 1, first - 1, -1)])), None) or src.anchor(first, last)[0]
    return name, None if not text or (not name and (TRIVIAL.match(text) or HEADER.match(text))) else text


def fix(root, source):
    """--fix. -> (citations rewritten, snippets given, [what needs a person])"""
    rewritten = given = 0
    left = []
    for area, path, d in list(manifests(root, left)):
        cites = {c for e in d["capabilities"].values() for _, c in citations(e)}
        known = kept(root, area, cites)
        if isinstance(known, str):
            left.append(known)
            continue
        have, old, merge = known
        change, keep, stuck = {}, {}, False
        for c in sorted(cites, key=lambda c: (lambda m: (m["file"], int(m["line"]), c) if m else (c, 0, c))(LINE_CITE.match(c))):
            line, p = LINE_CITE.match(c), parse_cite(c)
            src = source(line["file"] if line else p[0]) if line or p else None
            if src is None:
                continue
            if line:
                got = from_line(src, line, old.get(c))
                if isinstance(got, str):
                    left.append(f"{repo_path(path, root)}: {c}: {got}")
                    stuck = True
                    continue
                new, some = cite(src.path, got[0]), [got[1]] if got[1] else []
            else:
                new, some, ranges = c, have.get(c, []), src.ranges(p[1])
                if some and not any(src.inside(t, ranges) for t in some):
                    now = src.home(some)
                    new = cite(src.path, now) if now else c
                elif ranges and p[1] and not some:
                    found = src.anchor(*ranges[0])
                    some = [found[0]] if found else []
                    given += 1
            if new != c:
                change[c] = new
            keep.setdefault(new, []).extend(t for t in some if t not in keep.get(new, []))
        if stuck:  # its old snippets are still needed: correct the citation by hand, then the area is converted as a whole
            continue
        if merge:  # one side changed the code and its own snippet, so the other side's older one goes
            for c, some in keep.items():
                p = parse_cite(c)
                src = source(p[0])
                here = [t for t in some if src.inside(t, src.ranges(p[1]))]
                if here and len(here) < len(some):
                    print(f"capdeps: FIX {area}: {c}: only one side's snippets are still in it, {quoted(here[0])}; the other's go")
                    keep[c] = here
        if change:
            rewrite_manifest(path, change)
            rewritten += len(change)
            for c, new in change.items():
                print(f"capdeps: FIX {repo_path(path, root)}: {c} -> {new}")
        write_anchors(root, area, keep)
    return rewritten, given, left


def accept(root, source, cites):
    """--accept: the snippets a citation lost are replaced by one of what it names now. -> the citations no manifest has"""
    unknown = set(cites)
    for area, _, d in list(manifests(root)):
        mine = set(cites) & {c for e in d["capabilities"].values() for _, c in citations(e)}
        if not mine:
            continue
        known = kept(root, area, mine)
        if isinstance(known, str) or known[1]:  # writing it now would lose the snippets of every other citation
            raise SystemExit(f"capdeps: {known if isinstance(known, str) else f'{area}: its snippets are for citations of lines: --fix first'}")
        have = known[0]
        for c in sorted(mine):
            unknown.discard(c)
            p = parse_cite(c)
            src = source(p[0]) if p else None
            ranges = src.ranges(p[1]) if src else []
            if ranges:
                still = [t for t in have.get(c, []) if src.inside(t, ranges)]
                found = None if still else src.anchor(*ranges[0])
                have[c] = still or ([found[0]] if found else [])
        write_anchors(root, area, have)
    return sorted(unknown)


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
                    cache[p] = Source(p, fh.read())
        return cache[p]
    return source


def manifest_areas(root):
    return {os.path.basename(f)[:-5] for f in glob.glob(os.path.join(root, "sigdb/capabilities/*.json"))} - {"not-rows"}


def run(root, caps_json=(), quiet=False):
    rep = Report(quiet)
    source = source_cache(root)
    check_sigdb_formats(root, rep)
    ctx = {"sigdb": load_sigdb(root), "regmap": load_regmap(root), "engine": load_engine_sections(root),
           "types": load_types(root), "source": source}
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
    held = sum(len(v) for have in anchors.values() for v in have.values())
    summary = (f"{len(entries)} entries (class 1: {classes.get(1, 0)}, 2: {classes.get(2, 0)}, 3: {classes.get(3, 0)}, "
               f"4: {classes.get(4, 0)}), {len(cites)} citations ({held} snippets), {len(rep.errors)} errors, "
               f"{len(rep.warns)} warnings")
    print(f"capdeps: {'FAILED' if rep.errors else 'OK'}: {summary}")
    return 1 if rep.errors else 0


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--root", default=os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__)))))
    ap.add_argument("--caps-json", action="append", default=[], help="a capabilities.json a real run wrote")
    ap.add_argument("--quiet", action="store_true", help="errors and the summary only")
    ap.add_argument("--fix", action="store_true", help="write what needs no judgement: names for lines, new names, snippets")
    ap.add_argument("--accept", action="append", default=[], metavar="CITATION", help="its code changed and the entry still holds")
    a = ap.parse_args(argv)
    if not os.path.isdir(os.path.join(a.root, "sigdb")):
        print(f"capdeps: {a.root} is not a Kiln repository", file=sys.stderr)
        return 2
    if a.fix:
        rewritten, given, left = fix(a.root, source_cache(a.root))
        for x in left:
            print(f"capdeps: LEFT {x}")
        print(f"capdeps: --fix: {rewritten} citations rewritten, {given} given a snippet, {len(left)} left for a person")
        return 0
    if a.accept:
        unknown = accept(a.root, source_cache(a.root), a.accept)
        for c in unknown:
            print(f"capdeps: no manifest cites {c}", file=sys.stderr)
        if unknown:
            return 2
    return run(a.root, a.caps_json, a.quiet)


if __name__ == "__main__":
    sys.exit(main())
