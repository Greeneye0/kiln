#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The release's API gate: the public API record (managed/**/PublicAPI.Shipped.txt + PublicAPI.Unshipped.txt, kept by
Microsoft.CodeAnalysis.PublicApiAnalyzers, see managed/Directory.Build.props) and the mod API version
(Kiln.Mods.ApiVersion in managed/Kiln.Api/Mods.cs). Called by tools/release/api-gate.sh; release.sh calls that.

  apigate.py [--repo DIR] removed OLD [NEW|--worktree]      exit 1 when a shipped line is gone (each one named)
  apigate.py [--repo DIR] record [REV|--worktree]           exit 1 when an Unshipped.txt holds a *REMOVED* line that
                                                            the removal rule does not allow, a PublicAPI file a
                                                            merge conflict marker, or (the 1.0 rule) the API version
                                                            is not sound (no old tag needed)
  apigate.py [--repo DIR] pending [REV|--worktree]          the Unshipped.txt files that hold lines, with counts
  apigate.py [--repo DIR] version-rule OLD [NEW|--worktree] exit 1 when new API is pending and the API version is
                                                            still the one at OLD
  apigate.py [--repo DIR] promote [--if-same-as REV] [--release NAME]
                                                            moves Unshipped.txt lines into Shipped.txt (working tree)
                                                            and their rows into managed/api-history.tsv
  apigate.py [--repo DIR] api-version [REV|--worktree]      prints the API version in Mods.cs
  apigate.py [--repo DIR] bump-api [VERSION] [--major]      raises the API version in its three places (working tree)
  apigate.py [--repo DIR] history --seed|--check|--append [--release NAME] [--mod-api X.Y.Z]
                                                            the API history ledger managed/api-history.tsv (apihistory.py)

REV/OLD/NEW are git revisions (default NEW and REV: HEAD); --worktree reads the working tree instead (tracked and
untracked files that git does not ignore, as release.sh --worktree exports them). --repo defaults to the repository
this file is in.

What counts as shipped at a revision: the lines of its Shipped.txt, plus the additions in its Unshipped.txt, minus its
`*REMOVED*<line>` entries. A release is tagged at the commit it was built from and promote's moved lines are committed
after it, so at a tag the lines that release added are still in Unshipped.txt: they shipped all the same.

The removal rule (one function, removal_case, used by removed, record and promote): a removed line is allowed only
  - beside `[KILNX...]<line>` (an existing member made experimental), or
  - beside `<line> (forwarded, contained in <Assembly>)` (a type moved with a type forward), and then the project of
    <Assembly>, when it has a PublicAPI record, must record <line> in its Shipped.txt or Unshipped.txt, or
  - when the line is itself experimental (`[KILNX...]`: lab API is not part of the promise), or
  - when only the value of `const Kiln.Mods.ApiVersion = "..." -> string!` changes (the API version carrier).
"Beside" is the same Unshipped.txt for a `*REMOVED*` entry, the project's record for a line gone since a tag (after a
promote the pair sits in Shipped.txt). Everything else, a bare `*REMOVED*` included, is a refusal.

The 1.0 rule (rule_for; the C# API freezes as API 1.0.0 and only grows after that): it binds when the mod API version
(Kiln.Mods.ApiVersion in Mods.cs, not the product version) is 1.0.0 or later at NEW, at OLD, or at a release of NEW's API
history ledger, so the move from the last 0.x release to 1.0.0 is held to it too. Under it a stable line stays stable:
  - "made experimental" is a refusal (a stable line marked [KILNX...] could go later as a lab line), in every form: the
    Unshipped.txt pair, the pair after promote (in Shipped.txt), the working tree, tag to tag;
  - a forward needs a target whose record ships the plain line (Shipped.txt, plus additions, minus its *REMOVED*
    entries): a target with no PublicAPI record in the tree (missing, ungated or outside), with the line only as
    experimental, or removing it itself, is a refusal;
  - the API version carrier may change only to Mods.cs's version, upward, and the record names that version once;
  - `removed`: a project compared still builds the assembly it built (its .csproj, <AssemblyName>);
  - the API version may not go down from a shipped 1.0.0 or later (OLD's, or the ledger's) and must be X.Y.Z then;
    `version-rule` also needs a readable X.Y.Z at OLD. An unreadable version (Mods.cs there, no X.Y.Z) applies the rule;
  - the final 0.x mod API (the 0.x bridge's cutoff, FINAL_ZERO: Kiln.Host ApiRequirement.cs, kiln-manage semver.rs,
    schema/fixtures/semver/api-requirement.json) is recorded and the same in its three places, the same as at an OLD of
    1.0.0 or later, and not below the API of a 0.x OLD (a tree with none of the three predates the bridge).
Still allowed under it: graduation (`*REMOVED*[KILNX...]<line>` with `<line>`), removing a line that is experimental at
OLD (lab, outside the promise; that includes lines made experimental by a 0.x release), a forward with a target that
records the plain line, a new assembly before its first release. 0.x trees (both sides below 1.0.0, or no Mods.cs at all)
keep the rules above unchanged.

`removed`: every line shipped at OLD that is not shipped at NEW. For a project without Shipped.txt at OLD, compare
with the commit that introduced its Shipped.txt, including when the file was deleted before NEW. This covers the first
release with the gate. `#nullable enable` and experimental lines are not removals. A removal the rule allows is listed
with its case. Deleting a Shipped.txt removes all its lines.

`record`: every `*REMOVED*` line of every Unshipped.txt, judged by the rule, and merge conflict markers (`<<<<<<<`,
`|||||||`, `=======`, `>>>>>>>`) in any PublicAPI file; without an old tag (tools/check.sh's first stage).

`version-rule`: new API means non-experimental lines shipped at NEW but not OLD, compared per project. For a project
without Shipped.txt at OLD, only its Unshipped.txt additions count. The API version at NEW must be higher than at OLD
(`bump-api` raises it). An OLD whose Mods.cs cannot be read: a warning, no refusal, except under the 1.0 rule.

`promote`: per project, additions go into Shipped.txt in ordinal order (UTF-16 code units, as the analyzer's code fix
sorts; `#nullable enable` stays first), `*REMOVED*<line>` deletes <line> from Shipped.txt when the rule allows it
(its pair in the same Unshipped.txt) and refuses otherwise, and Unshipped.txt keeps `#nullable enable` only. A
forwarded pair leaves the forwarded line in Shipped.txt in place of the old one: that is the record the analyzer
wants for a forwarded type. Nothing is written unless every project passes; a second run changes nothing.
--if-same-as REV: only when every PublicAPI.*.txt of the working tree is the one at REV (else exit 3, nothing written).
The API history ledger (managed/api-history.tsv, when the repository has one) gets a row for each line promote moves and
for each native table row (native/core/abi headers at REV, else the working tree) it has none for: the first release and
mod API version of every public entry, see apihistory.py. The release is --release NAME (release.sh gives it), else the
release tag on REV (HEAD without --if-same-as); no name is a refusal, nothing written. The mod API version is the one in
Mods.cs at REV (the working tree without it).

`history`: --seed writes the ledger from the release tags (rows of a release that has no tag yet stay); --check exits 1
when the ledger does not match the tags and the working tree's record (every difference named); --append adds the rows of
--release NAME for the Shipped.txt lines and native rows that have none (what promote does; a repair), with --mod-api
(default: the one in Mods.cs of the working tree).

`bump-api`: VERSION (X.Y.Z) default the next minor; it must be higher than the current one and keep the major unless
--major is given. It writes managed/Kiln.Api/Mods.cs (the const's text), managed/Kiln.Sdk/Sdk/Kiln.Version.props
(KilnModApiVersion: major.minor, or the full version when the patch is not 0) and crates/kiln-manage/src/profile.rs
(KILN_API), after checking that the three agree, and the const's exact record line in Kiln.Api's PublicAPI files.
It prints the doc lines that name the old version. Leaving 0.x (0.x to 1.x or later) also records the stamp it leaves as
the final 0.x mod API in the three FINAL_ZERO places (each there with one declaration, unset or naming it, in agreement);
a later bump needs it recorded, sound and as at HEAD (past the move). A 0.x bump does not read them. All of it is checked
before anything is written.

Exit codes: 0 fine, 1 refused (the reasons are printed), 2 usage or a revision/file that cannot be read, 3 promote
skipped by --if-same-as.
"""
import argparse
import json
import os
import re
import subprocess
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import apihistory  # noqa: E402  (the ledger of every entry's first release; no import of this file)

SHIPPED = "PublicAPI.Shipped.txt"
UNSHIPPED = "PublicAPI.Unshipped.txt"
NULLABLE = "#nullable enable"
REMOVED = "*REMOVED*"
# PublicApiAnalyzers writes the oblivious marker `~` before the experimental id: `~[KILNX001]override ...`.
EXPERIMENTAL = re.compile(r"^(~?)(\[KILNX[0-9A-Za-z_]*\])")
MERGE_MARKER = re.compile(r"^(<{7}|\|{7}|={7}|>{7})( |\r?$)")
# the analyzer's record of a type moved to another assembly with a type forward
FORWARDED = re.compile(r"^(?P<line>.+) \(forwarded, contained in (?P<asm>[A-Za-z0-9_.]+)\)$")
MODS_CS = "managed/Kiln.Api/Mods.cs"
VERSION_PROPS = "managed/Kiln.Sdk/Sdk/Kiln.Version.props"
PROFILE_RS = "crates/kiln-manage/src/profile.rs"
# the const's text, as tools/package/stage.sh and crates/kiln-manage/tests/profiles.rs read it
API_RE = re.compile(r'ApiVersion = "([^"]+)"')
CONST_RE = re.compile(r'(public const string ApiVersion = ")([^"]*)(")')
CONST_RECORD_RE = re.compile(r'const Kiln\.Mods\.ApiVersion = "[^"]*" -> string!')
PROPS_RE = re.compile(r"(<KilnModApiVersion>)([^<]*)(</KilnModApiVersion>)")
PROFILE_RE = re.compile(r'(pub const KILN_API: &str = ")([^"]*)(")')
DOC_HINT = re.compile(r"(?i)apiversion|kiln api|mod api|kiln\.api\b|api version|KILN_API")
SKIP_DOCS = ("docs/kiln/release-notes/",)
SHOW_MAX = 40
# the mod API version from which the shipped API is frozen (the 1.0 rule, see the module doc)
FREEZE = (1, 0, 0)
REFUSAL = "a shipped line may not be removed (the mod API is additive): allowed only next to its [KILNX...] or its " \
          "(forwarded, contained in ...) line"
STABLE_REFUSAL = "a shipped line may not be removed (from API 1.0.0 on the API only grows): keep it, mark it " \
                 "[Obsolete]; allowed only next to its (forwarded, contained in ...) line, with a target that records it"
# The final 0.x mod API: the cutoff of the 0.x bridge (a bare 0.x apiVersion up to it loads on a stable 1.x API; Kiln.Host
# ApiRequirement, kiln-manage semver.rs). Unset while the API is 0.x, recorded once by bump-api when the API leaves 0.x (the
# stamp it leaves), the same in three places, and never changed after: (path, its one declaration, group 2 the value
# token, group 3 the value, the token when unset, a value's token).
FINAL_ZERO = (
    ("managed/Kiln.Host/ApiRequirement.cs",
     re.compile(r'(public const string\? FinalZeroApi = )(null|"([^"\\\n]*)")(;)'), "null", '"{}"'),
    ("crates/kiln-manage/src/semver.rs",
     re.compile(r'(pub const FINAL_ZERO_API: Option<&str> = )(None|Some\("([^"\\\n]*)"\))(;)'), "None", 'Some("{}")'),
    ("schema/fixtures/semver/api-requirement.json",
     re.compile(r'("finalZeroApi"\s*:\s*)(null|"([^"\\\n]*)")()'), "null", '"{}"'),
)
FINAL_ZERO_PATHS = ", ".join(f[0] for f in FINAL_ZERO)


class Fail(Exception):
    """Exit 2: a revision or a file that cannot be read."""


def git(repo, *args, binary=False):
    r = subprocess.run(["git", "-C", repo, *args], capture_output=True)
    if r.returncode != 0:
        raise Fail(f"git {' '.join(args)}: {r.stderr.decode(errors='replace').strip()}")
    return r.stdout if binary else r.stdout.decode("utf-8")


class GitTree:
    def __init__(self, repo, rev):
        self.repo = repo
        self.rev = git(repo, "rev-parse", "--verify", "--quiet", f"{rev}^{{commit}}").strip()
        self.label = rev
        self._files = None

    def files(self):
        if self._files is None:
            out = git(self.repo, "ls-tree", "-r", "-z", "--name-only", self.rev, binary=True)
            self._files = sorted(p.decode("utf-8") for p in out.split(b"\0") if p)
            self._set = set(self._files)
        return self._files

    def read(self, path):
        self.files()
        if path not in self._set:
            return None
        return git(self.repo, "cat-file", "blob", f"{self.rev}:{path}", binary=True).decode("utf-8-sig")


class WorkTree:
    def __init__(self, repo):
        self.repo = repo
        self.label = "the working tree"
        self._files = None

    def files(self):
        if self._files is None:
            try:
                out = git(self.repo, "ls-files", "-z", "-co", "--exclude-standard", binary=True)
                names = [p.decode("utf-8") for p in out.split(b"\0") if p]
            except Fail:  # not a git checkout (an exported tree): every file but build output
                names = []
                for d, dirs, files in os.walk(self.repo):
                    dirs[:] = [x for x in dirs if x not in (".git", "bin", "obj", "node_modules")]
                    names += [os.path.relpath(os.path.join(d, n), self.repo).replace(os.sep, "/") for n in files]
            self._files = sorted({p for p in names if os.path.isfile(os.path.join(self.repo, p))})
        return self._files

    def read(self, path):
        full = os.path.join(self.repo, path)
        if not os.path.isfile(full):
            return None
        with open(full, encoding="utf-8-sig", newline="") as f:
            return f.read()


def tree(repo, rev, worktree):
    if worktree:
        return WorkTree(repo)
    try:
        return GitTree(repo, rev)
    except Fail:
        raise Fail(f"not a commit in {repo}: {rev}")


def api_files(t, name):
    return [p for p in t.files() if p.startswith("managed/") and p.rsplit("/", 1)[-1] == name]


def lines(text):
    """The entries of a PublicAPI file: no blank lines, no #nullable enable."""
    return [l.rstrip("\r") for l in (text or "").split("\n") if l.strip() and l.rstrip("\r") != NULLABLE]


def project(path):
    return path.rsplit("/", 1)[0]


def shipped_at(t, proj):
    """The lines shipped at t in project proj (see the module doc), or None when it has no Shipped.txt there."""
    s = t.read(f"{proj}/{SHIPPED}")
    if s is None:
        return None
    have = set(lines(s))
    for l in lines(t.read(f"{proj}/{UNSHIPPED}")):
        if l.startswith(REMOVED):
            have.discard(l[len(REMOVED):])
        else:
            have.add(l)
    return have


def unprefixed(line):
    """The line without its experimental id; an oblivious `~` stays: `~[KILNX001]x` -> `~x`."""
    return EXPERIMENTAL.sub(r"\1", line, count=1)


def csprojs(t):
    """The .csproj files of t (a list, for assemblies())."""
    return [f for f in t.files() if f.endswith(".csproj")]


def assemblies(t, proj, projects=None):
    """The names of the assemblies the .csproj files right in folder proj build (<AssemblyName>, else the file's name).
    projects: csprojs(t), when the caller has it."""
    out = set()
    for c in projects if projects is not None else csprojs(t):
        if c.startswith(proj + "/") and c.count("/") == proj.count("/") + 1:
            m = re.search(r"<AssemblyName>\s*([^<\s]+)\s*</AssemblyName>", t.read(c) or "")
            out.add(m.group(1) if m else c.rsplit("/", 1)[-1][: -len(".csproj")])
    return out


class Records:
    """The PublicAPI records of a tree by assembly name (a project's <AssemblyName>, else its .csproj's name)."""

    def __init__(self, t):
        self.t = t
        self._by_asm = None

    def lines(self, asm, effective=False):
        """Every line the assembly's project records (Shipped.txt and Unshipped.txt additions), or None without one.
        effective (the 1.0 rule): what ships there instead, shipped_at (its *REMOVED* entries taken off)."""
        if self._by_asm is None:
            self._by_asm = {}
            projects = csprojs(self.t)
            for s in api_files(self.t, SHIPPED):
                proj = project(s)
                for name in assemblies(self.t, proj, projects):
                    self._by_asm[name] = proj
        proj = self._by_asm.get(asm)
        if proj is None:
            return None
        if effective:
            return shipped_at(self.t, proj)
        return set(lines(self.t.read(f"{proj}/{SHIPPED}"))) | {
            l for l in lines(self.t.read(f"{proj}/{UNSHIPPED}")) if not l.startswith(REMOVED)}


class Rule:
    """The rule a check judges by (rule_for): stable (the 1.0 rule) or not; api, the mod API version text of the tree
    whose record is judged (the version carrier is bound to it); problems, refusals of the check whatever its lines (the
    API version gone down, or unreadable, after a 1.0 release; a record that names another API version); notes."""

    def __init__(self, stable=False, api=None, problems=(), notes=()):
        self.stable, self.api, self.problems, self.notes = stable, api, list(problems), list(notes)


LEGACY = Rule()


def version_text(v):
    return "%d.%d.%d" % v


def api_state(t):
    """(t has Mods.cs, the text of its ApiVersion const or None, that text as (x, y, z) or None when it is not X.Y.Z)."""
    text = t.read(MODS_CS)
    m = API_RE.search(text) if text is not None else None
    return text is not None, m.group(1) if m else None, parse_version(m.group(1) if m else None)


def unreadable(t, has, text):
    what = f"no {MODS_CS}" if not has else f'no ApiVersion = "..." in {MODS_CS}' if text is None else \
        f"{text!r} is not X.Y.Z"
    return f"cannot read the API version at {t.label} ({what})"


def ledger_top(t):
    """The highest mod API version of a release in t's API history ledger (apihistory.LEDGER), (x, y, z), or None (no
    ledger, no row with one). `<=0.2.1` counts as 0.2.1; a malformed row is for history --check to report."""
    top = None
    for row in (t.read(apihistory.LEDGER) or "").split("\n")[1:]:
        cells = row.rstrip("\r").split("\t")
        if len(cells) == len(apihistory.COLUMNS):
            v = parse_version(cells[-1][2:] if cells[-1].startswith("<=") else cells[-1])
            if v and (top is None or v > top):
                top = v
    return top


def carrier(version):
    return f'const Kiln.Mods.ApiVersion = "{version}" -> string!'


class Texts:
    """Files by path, read like a tree (read(path) -> text or None): bump-api's texts before they are written."""

    def __init__(self, texts):
        self.texts = texts

    def read(self, path):
        return self.texts.get(path)


def final_zero(t):
    """The final 0.x mod API in t's three places (FINAL_ZERO): (state, value, problems). state "absent" (none of the
    files: a tree from before the 0.x bridge), "unset" (all three unset), "set" (all three name value, a 0.x X.Y.Z), or
    None with the problems: a place missing (when another is there), not exactly one declaration, not JSON or not the
    top-level key, the three disagree, or a value that is not a 0.x release X.Y.Z."""
    found, missing, problems = {}, [], []
    for path, rx, _, _ in FINAL_ZERO:
        text = t.read(path)
        if text is None:
            missing.append(path)
            continue
        ms = list(rx.finditer(text))
        if len(ms) != 1:
            problems.append(f"{path}: {len(ms)} declarations of the final 0.x API, not one ({rx.pattern})")
            continue
        value = ms[0].group(3)
        if path.endswith(".json"):
            try:
                doc = json.loads(text.lstrip("\ufeff"))
            except ValueError as e:
                problems.append(f"{path}: not JSON ({e})")
                continue
            if not isinstance(doc, dict) or "finalZeroApi" not in doc or doc["finalZeroApi"] != value:
                problems.append(f"{path}: its top-level \"finalZeroApi\" is not the declaration found")
                continue
        found[path] = value
    if len(missing) == len(FINAL_ZERO):
        return "absent", None, []
    problems += [f"{p}: missing (the final 0.x API is kept in all of {FINAL_ZERO_PATHS})" for p in missing]
    if not problems and len(set(found.values())) > 1:
        problems.append("the three places of the final 0.x API disagree: "
                        + "; ".join(f"{p} {'unset' if v is None else v}" for p, v in found.items()))
    if problems:
        return None, None, problems
    value = next(iter(found.values()))
    if value is None:
        return "unset", None, []
    v = parse_version(value)
    if v is None or v[0] != 0:
        return None, None, [f"the recorded final 0.x API {value!r} is not a 0.x release X.Y.Z ({FINAL_ZERO_PATHS})"]
    return "set", value, []


def with_final_zero(texts, value):
    """{path: text} of the three places with value recorded (final_zero read them as sound)."""
    out = {}
    for path, rx, _, form in FINAL_ZERO:
        m = rx.search(texts[path])
        out[path] = texts[path][:m.start(2)] + form.format(value) + texts[path][m.end(2):]
    return out


def rule_for(new, old=None):
    """The Rule for a check of the record at new (against old: removed, version-rule; promote --if-same-as REV). The 1.0
    rule applies when the mod API version at new is 1.0.0 or later, or a shipped one is (old's, or a release in new's
    API history ledger), or when one cannot be read although there is a Mods.cs (fail closed: 0.x or 1.x is not
    known). After a shipped 1.0.0 or later, an API version at new that went down or cannot be read refuses the check,
    and under the rule the record's version carrier must name Mods.cs's version, once."""
    has_new, text_new, v_new = api_state(new)
    problems, notes, shipped = [], [], []
    stable = bool(v_new and v_new >= FREEZE)
    text_old = v_old = None
    if old is not None:
        has_old, text_old, v_old = api_state(old)
        if v_old:
            shipped.append((v_old, f"at {old.label}"))
        elif has_old:
            stable = True
            notes.append(unreadable(old, has_old, text_old) + ": the 1.0 rule applies (0.x or 1.x is not known)")
    top = ledger_top(new)
    if top:
        shipped.append((top, f"in {apihistory.LEDGER}"))
    floor, where = max(shipped) if shipped else (None, None)
    if floor and floor >= FREEZE:
        stable = True
        if v_new is None:
            problems.append(unreadable(new, has_new, text_new) + f", after API {version_text(floor)} shipped ({where}): "
                            "from API 1.0.0 on a release needs a readable X.Y.Z")
        elif v_new < floor:
            problems.append(f"the API version went down from {version_text(floor)} ({where}) to {text_new} at "
                            f"{new.label}: from API 1.0.0 on it only rises")
    elif v_new is None and has_new:
        stable = True
        notes.append(unreadable(new, has_new, text_new) + ": the 1.0 rule applies (0.x or 1.x is not known)")
    if stable and text_new is not None:
        found = sorted(l for l in shipped_at(new, project(MODS_CS)) or () if CONST_RECORD_RE.fullmatch(l))
        if found and found != [carrier(text_new)]:
            problems.append(f"the API version line of {project(MODS_CS)}'s record ({'; '.join(found)}) is not the one "
                            f"for {MODS_CS}'s {text_new}: from API 1.0.0 on the record names the real API version once "
                            "(bump-api writes both)")
    if stable:
        # the final 0.x API (FINAL_ZERO): recorded on the move out of 0.x, sound in its three places, kept after it, and
        # not below the last 0.x release's API; a tree with none of the places is from before the 0.x bridge
        state, value, why = final_zero(new)
        was = None
        if v_old and v_old >= FREEZE:
            o_state, o_value, _ = final_zero(old)
            was = o_value if o_state == "set" else None
        if why:
            problems += [f"the final 0.x API at {new.label}: {w}" for w in why]
        elif was and value != was:
            problems.append(f"the final 0.x API changed from {was} (at {old.label}) to {value or state or '?'} at "
                            f"{new.label}: recorded once, on the move out of 0.x, it stays ({FINAL_ZERO_PATHS})")
        elif state == "unset":
            problems.append(f"the final 0.x API is not recorded at {new.label} (mod API {text_new or '?'}): bump-api "
                            f"records it when the API leaves 0.x, in {FINAL_ZERO_PATHS}")
        elif state == "set" and v_old and v_old < FREEZE and parse_version(value) < v_old:
            problems.append(f"the final 0.x API {value} at {new.label} is below the API of {old.label} ({text_old}): "
                            "mods built for that API would no longer load on 1.x")
    if stable:
        notes.insert(0, f"the 1.0 rule applies (mod API {text_new or '?'} at {new.label}"
                        + (f"; shipped: {version_text(floor)} {where}" if floor else "") + "): a stable line stays stable")
    return Rule(stable, text_new, problems, notes)


def removal_case(line, beside, records, rule=LEGACY):
    """The one rule for a removed line (an Unshipped.txt `*REMOVED*<line>`, or a line gone since a tag): (case, None)
    when it is allowed, (None, why) when not. `beside`: the lines next to it (the same Unshipped.txt for an entry, the
    project's whole record for a line gone since a tag). Allowed only:
      experimental   `[KILNX...]<line>` beside it: an existing member made experimental (not under the 1.0 rule)
      forwarded      `<line> (forwarded, contained in <Assembly>)` beside it: a type moved with a type forward; the
                     project of <Assembly>, when it has a record, must record <line> (a forward to nowhere is a break);
                     under the 1.0 rule it must have a record, and ship <line> plain there
      lab            <line> is itself experimental (`[KILNX...]`): not part of the promise, it may go
      API version    only the value of the exact Mods.ApiVersion const record changes; under the 1.0 rule only to
                     Mods.cs's version (rule.api), upward
    rule: rule_for's Rule (default: the 0.x rule).
    """
    if CONST_RECORD_RE.fullmatch(line):
        others = [b for b in beside if b != line and CONST_RECORD_RE.fullmatch(b)]
        if others and not rule.stable:
            return "API version const value changed", None
        if others:
            m = API_RE.search(line)
            was, now = parse_version(m.group(1) if m else None), parse_version(rule.api)
            if now and others == [carrier(rule.api)] and was and was < now:
                return "API version const value changed", None
            return None, (f"the API version line may change only to {MODS_CS}'s version ({rule.api}), upward: "
                          f"{'; '.join(others)} in place of it")
    if EXPERIMENTAL.match(line):
        return "lab member removed: experimental, not part of the promise", None
    made = next((b for b in beside if EXPERIMENTAL.match(b) and unprefixed(b) == line), None)
    if made and not rule.stable:
        return f"made experimental ({EXPERIMENTAL.match(made).group(2)})", None
    for b in beside:
        m = FORWARDED.match(b)
        if m and m.group("line") == line:
            asm = m.group("asm")
            there = records.lines(asm, effective=rule.stable)
            if there is None:
                if not rule.stable:
                    return f"forwarded to {asm} (no PublicAPI record of {asm} to check)", None
                return None, (f"forwarded to {asm}, which has no PublicAPI record in this tree (a missing, ungated or "
                              "outside assembly): from API 1.0.0 on a forward needs a target whose record has the line")
            if line in there:
                return f"forwarded to {asm}", None
            lab = next((x for x in there if EXPERIMENTAL.match(x) and unprefixed(x) == line), None)
            if rule.stable and lab:
                return None, (f"forwarded to {asm}, whose record has it only as experimental "
                              f"({EXPERIMENTAL.match(lab).group(2)}): a stable line may not move into the lab")
            return None, f"forwarded to {asm}, whose PublicAPI record does not have it (a forward to nowhere)"
    if made:
        return None, (f"made experimental ({EXPERIMENTAL.match(made).group(2)}) at mod API {rule.api or '?'}: from API "
                      "1.0.0 on a stable line stays stable (the other way, [KILNX...] to plain, is fine)")
    return None, STABLE_REFUSAL if rule.stable else REFUSAL


def removals(old, new):
    """(problems, allowed, notes, compared): problems and allowed are (file, text)."""
    problems, allowed, notes = [], [], []
    rule = rule_for(new, old)
    notes.extend(rule.notes)
    problems.extend((MODS_CS, p) for p in rule.problems)
    baselines = {p: old for p in api_files(old, SHIPPED)}
    if not baselines:
        notes.append(f"no {SHIPPED} at {old.label}: comparing initial records (the first release with the gate)")
    rev = new.rev if isinstance(new, GitTree) else "HEAD"
    # Include records deleted before NEW too: removing a whole newly gated project must not bypass the gate.
    added = git(old.repo, "log", "--format=", "--name-only", "--diff-filter=A", f"{old.rev}..{rev}", "--",
                f":(glob)managed/**/{SHIPPED}").splitlines()
    old_files = old.files()
    for p in sorted(set(added) | set(api_files(new, SHIPPED))):
        if not p or p in baselines:
            continue
        if not any(f.startswith(project(p) + "/") for f in old_files):
            # an assembly that did not exist at OLD: nothing of it shipped, so its API may still change before its first release
            notes.append(f"{project(p)}: new since {old.label}: nothing of it has shipped, not compared")
            continue
        first = git(old.repo, "log", "--diff-filter=A", "--format=%H", "-1", rev, "--", p).strip()
        if first:
            baselines[p] = GitTree(old.repo, first)
            notes.append(f"{project(p)}: comparing its initial record at {first[:8]} (no {SHIPPED} at {old.label})")
        else:
            notes.append(f"WARNING: {project(p)}: no committed initial {SHIPPED}: not compared")
    records = Records(new)
    projects = {}  # tree -> its .csproj files (the 1.0 rule's assembly check)
    for p, baseline in sorted(baselines.items()):
        proj = project(p)
        before = shipped_at(baseline, proj)
        after = shipped_at(new, proj)
        kept = sorted(l for l in before if not EXPERIMENTAL.match(l))
        if after is None:
            problems.append((p, f"deleted at {new.label}: a removal of all its {len(kept)} shipped lines"))
            problems.extend((p, f"removed: {l}") for l in kept)
            continue
        if rule.stable:
            # the record stays but the assembly goes (its .csproj deleted, or renamed): mods bind to its name
            for t in (baseline, new):
                if t not in projects:
                    projects[t] = csprojs(t)
            now = assemblies(new, proj, projects[new])
            for asm in sorted(assemblies(baseline, proj, projects[baseline]) - now):
                problems.append((p, f"the assembly {asm} is gone at {new.label} ({proj} "
                                    + (f"builds {', '.join(sorted(now))}" if now else "has no .csproj")
                                    + "): from API 1.0.0 on a shipped assembly stays"))
        for l in kept:
            if l in after:
                continue
            case, why = removal_case(l, after, records, rule)
            if case:
                allowed.append((p, f"({case}): {l}"))
            else:
                where = f"{proj}/{UNSHIPPED}" if f"{REMOVED}{l}" in lines(new.read(f"{proj}/{UNSHIPPED}")) else p
                problems.append((where, f"removed: {l}" + ("" if why in (REFUSAL, STABLE_REFUSAL) else f" ({why})")))
    return problems, allowed, notes, len(baselines)


def record_problems(t, rule=None):
    """(problems, allowed): every `*REMOVED*` entry of every Unshipped.txt of t, judged by removal_case under rule
    (default rule_for(t)), and rule's own problems."""
    rule = rule or rule_for(t)
    problems = [(MODS_CS, "Kiln.Mods.ApiVersion", p) for p in rule.problems]
    allowed = []
    for f in api_files(t, SHIPPED) + api_files(t, UNSHIPPED):
        for i, l in enumerate((t.read(f) or "").split("\n"), 1):
            if MERGE_MARKER.match(l):
                problems.append((f, f"line {i}: {l.rstrip()}", "a merge conflict marker"))
    records = Records(t)
    for u in api_files(t, UNSHIPPED):
        entries = lines(t.read(u))
        beside = [l for l in entries if not l.startswith(REMOVED)]
        for l in entries:
            if l.startswith(REMOVED):
                case, why = removal_case(l[len(REMOVED):], beside, records, rule)
                (allowed if case else problems).append((u, l, case or why))
    return problems, allowed


def pending(t):
    """[(file, additions, experimental additions, removals)] for every Unshipped.txt holding lines."""
    out = []
    for p in api_files(t, UNSHIPPED):
        ls = lines(t.read(p))
        if not ls:
            continue
        rem = [l for l in ls if l.startswith(REMOVED)]
        exp = [l for l in ls if not l.startswith(REMOVED) and EXPERIMENTAL.match(l)]
        out.append((p, len(ls) - len(rem) - len(exp), len(exp), len(rem)))
    return out


def api_version(t):
    text = t.read(MODS_CS)
    m = API_RE.search(text) if text is not None else None
    return m.group(1) if m else None


def parse_version(v):
    m = re.fullmatch(r"(\d+)\.(\d+)\.(\d+)", v or "")
    return tuple(int(x) for x in m.groups()) if m else None


def ordinal(line):
    """Ordinal order of .NET strings: UTF-16 code units."""
    return line.encode("utf-16-be")


# ---------------------------------------------------------------- commands


def cmd_removed(a):
    old = tree(a.repo, a.old, False)
    new = tree(a.repo, a.new or "HEAD", a.worktree)
    problems, allowed, notes, compared = removals(old, new)
    for n in notes:
        print(f"api-gate: {n}")
    for f, what in allowed:
        print(f"api-gate: {f}: allowed {what}")
    if problems:
        n = len([x for x in problems if x[1].startswith("removed: ")])
        print(f"api-gate: {n} shipped API line(s) removed since {old.label} (the mod API is additive: keep the member, "
              f"mark it [Obsolete]):" if n else f"api-gate: the API at {new.label} is refused against {old.label}:",
              file=sys.stderr)
        for f, what in problems[:SHOW_MAX * 5]:
            print(f"  {f}: {what}", file=sys.stderr)
        if len(problems) > SHOW_MAX * 5:
            print(f"  ... {len(problems) - SHOW_MAX * 5} more", file=sys.stderr)
        return 1
    print(f"api-gate: no shipped API removed since {old.label} ({compared} projects compared)")
    return 0


def cmd_record(a):
    t = tree(a.repo, a.rev or "HEAD", a.worktree)
    rule = rule_for(t)
    for n in rule.notes:
        print(f"api-gate: {n}")
    problems, allowed = record_problems(t, rule)
    for u, l, case in allowed:
        print(f"api-gate: {u}: allowed ({case}): {l}")
    if problems:
        print(f"api-gate: the API record of {t.label} is not sound ({len(problems)} line(s)):", file=sys.stderr)
        for u, l, why in problems:
            print(f"  {u}: {l}: {why}", file=sys.stderr)
        return 1
    print(f"api-gate: the API record of {t.label} is sound ({len(api_files(t, UNSHIPPED))} {UNSHIPPED} files, "
          f"{len(allowed)} *REMOVED* lines, each beside its experimental or forwarded line)")
    return 0


def cmd_pending(a):
    t = tree(a.repo, a.rev or "HEAD", a.worktree)
    rows = pending(t)
    if not rows:
        print(f"api-gate: no pending API at {t.label} (every {UNSHIPPED} holds only {NULLABLE})")
        return 0
    for p, add, exp, rem in rows:
        print(f"{p}: {add + exp + rem} lines ({add} added, {exp} experimental, {rem} *REMOVED*)")
    return 0


def cmd_api_version(a):
    t = tree(a.repo, a.rev or "HEAD", a.worktree)
    v = api_version(t)
    if v is None:
        raise Fail(f"no ApiVersion = \"...\" in {MODS_CS} at {t.label}")
    print(v)
    return 0


def cmd_version_rule(a):
    old = tree(a.repo, a.old, False)
    new = tree(a.repo, a.new or "HEAD", a.worktree)
    rule = rule_for(new, old)
    for n in rule.notes:
        print(f"api-gate: {n}")
    refused = list(rule.problems)
    if rule.stable:
        # the 1.0 rule: no skipping the rule on an unreadable version, at either side, new API or not
        for t in (new, old):
            has, text, v = api_state(t)
            why = unreadable(t, has, text)
            if v is None and not any(r.startswith(why) for r in refused):
                refused.append(why + ": from API 1.0.0 on the API version rule needs X.Y.Z at both sides")
    if refused:
        print(f"api-gate: the API version rule refuses {new.label} against {old.label}:", file=sys.stderr)
        for r in refused:
            print(f"  {r}", file=sys.stderr)
        return 1
    added = []
    for p in sorted(set(api_files(new, SHIPPED) + api_files(new, UNSHIPPED))):
        proj = project(p)
        before = shipped_at(old, proj)
        if before is None:
            # A newly gated project's Shipped.txt is its initial baseline, not newly added API.
            if not p.endswith("/" + UNSHIPPED):
                continue
            additions = {l for l in lines(new.read(p)) if not l.startswith(REMOVED)}
        else:
            if not p.endswith("/" + SHIPPED):
                continue
            additions = (shipped_at(new, proj) or set()) - before
        n = sum(not EXPERIMENTAL.match(l) for l in additions)
        if n:
            added.append((p, n))
    total = sum(n for _, n in added)
    if not added:
        print(f"api-gate: no new API since {old.label} at {new.label}: the API version may stay")
        return 0
    v_old, v_new = api_version(old), api_version(new)
    if v_new is None:
        raise Fail(f"no ApiVersion = \"...\" in {MODS_CS} at {new.label}")
    if v_old is None or parse_version(v_old) is None:
        print(f"api-gate: WARNING: cannot read the API version in {MODS_CS} at {old.label}: the API version rule is not "
              f"applied ({total} new API lines pending)", file=sys.stderr)
        return 0
    if parse_version(v_new) is None:
        raise Fail(f"the API version at {new.label} is not X.Y.Z: {v_new}")
    if parse_version(v_new) > parse_version(v_old):
        print(f"api-gate: {total} new API lines, API version {v_old} at {old.label} -> {v_new}: fine")
        return 0
    why = "is still" if v_new == v_old else "went down from " + v_old + " to"
    print(f"api-gate: {total} new API lines are pending, and the API version {why} {v_new} (at {old.label}: {v_old}):",
          file=sys.stderr)
    for p, n in added:
        print(f"  {p}: {n} added", file=sys.stderr)
    print("  Raise it so a mod can ask for the new API: tools/release/api-gate.sh bump-api <version> (default: the next\n"
          "  minor), fix the doc lines it prints, commit, and release again.", file=sys.stderr)
    return 1


def api_record(t):
    return {p: t.read(p) for p in t.files() if p.startswith("managed/") and p.rsplit("/", 1)[-1] in (SHIPPED, UNSHIPPED)}


def write(path, text):
    with open(path, "w", encoding="utf-8", newline="") as f:
        f.write(text)


def cmd_promote(a):
    wt = WorkTree(a.repo)
    at = None
    if a.if_same_as:
        at = tree(a.repo, a.if_same_as, False)
        mine, theirs = api_record(wt), api_record(at)
        differ = sorted(p for p in set(mine) | set(theirs) if mine.get(p) != theirs.get(p))
        if differ:
            print(f"api-gate: promote skipped: the working tree's API files are not the ones at {a.if_same_as}:")
            for p in differ[:SHOW_MAX]:
                print(f"  {p}")
            print("  When the working tree holds the released API files, run: tools/release/api-gate.sh promote")
            return 3
    rule = rule_for(wt, at)
    for n in rule.notes:
        print(f"api-gate: promote: {n}")
    plans, problems, promoted = [], list(rule.problems), []
    records = Records(wt)
    for u in api_files(wt, UNSHIPPED):
        proj = project(u)
        s_path = f"{proj}/{SHIPPED}"
        u_text = wt.read(u)
        entries = lines(u_text)
        if not entries:
            continue
        s_text = wt.read(s_path)
        if s_text is None:
            problems.append(f"{u}: holds lines, but there is no {SHIPPED} next to it")
            continue
        shipped = lines(s_text)
        has = set(shipped)
        adds = [l for l in entries if not l.startswith(REMOVED)]
        drop = set()
        for l in entries:
            if not l.startswith(REMOVED):
                continue
            x = l[len(REMOVED):]
            case, why = removal_case(x, adds, records, rule)
            if x not in has:
                problems.append(f"{u}: {l}: not in {SHIPPED}")
            elif case:
                drop.add(x)
            else:
                problems.append(f"{u}: {l}: {why}")
        s_nullable = NULLABLE in s_text.replace("\r", "").split("\n")
        u_nullable = NULLABLE in (u_text or "").replace("\r", "").split("\n")
        if u_nullable and not s_nullable and shipped:
            problems.append(f"{s_path}: has no {NULLABLE}, {u} has: move the lines by hand")
            continue
        nl = "\r\n" if "\r\n" in s_text else "\n"
        body = sorted((has | set(adds)) - drop, key=ordinal)
        head = [NULLABLE] if (s_nullable or u_nullable) else []
        plans.append((proj, s_path, nl.join(head + body) + nl, u, NULLABLE + nl, len(set(adds) - has), len(drop)))
        promoted.extend((proj.rsplit("/", 1)[-1], l) for l in set(adds) - has)
    led = ledger_plan(a, wt, promoted, problems)
    if problems:
        print("api-gate: promote refused, nothing written:", file=sys.stderr)
        for p in problems:
            print(f"  {p}", file=sys.stderr)
        return 1
    if not plans and not led:
        print("api-gate: promote: nothing pending")
        return 0
    for proj, s_path, s_new, u, u_new, n_add, n_drop in plans:
        write(os.path.join(a.repo, s_path), s_new)
        write(os.path.join(a.repo, u), u_new)
        print(f"api-gate: promote: {proj}: {n_add} added, {n_drop} removed")
    if led:
        text, n_managed, n_native, release, api = led
        write(os.path.join(a.repo, apihistory.LEDGER), text)
        print(f"api-gate: promote: {apihistory.LEDGER}: {n_managed} managed and {n_native} native rows for {release} "
              f"(mod API {api})")
    print("api-gate: promote: commit the moved lines (git add managed; git commit)")
    return 0


def ledger_plan(a, wt, promoted, problems):
    """promote's rows for the API history ledger: (new text, managed rows, native rows, release, mod API), or None when
    the repository has no ledger or has nothing to add. Why it cannot is added to problems. The lines are the ones
    promote moves (project name, line); the native rows and the mod API version are the ones of the released commit
    (--if-same-as REV), else of the working tree."""
    text = wt.read(apihistory.LEDGER)
    if text is None:
        print(f"api-gate: promote: no {apihistory.LEDGER} in this repository: the API history ledger is not updated")
        return None
    src = tree(a.repo, a.if_same_as, False) if a.if_same_as else wt
    try:
        _, bad = apihistory.parse(text)
        if bad:
            problems.append(f"{apihistory.LEDGER} is not sound ({bad[0]}): tools/release/api-gate.sh history --check")
            return None
        managed, native = apihistory.fresh(text, promoted, apihistory.native_rows(src))
        if not managed and not native:
            return None
        release = apihistory.release_name(a.release) if a.release else apihistory.release_at(a.repo, a.if_same_as or "HEAD")
        api = api_version(src)
        if release is None:
            problems.append(f"{apihistory.LEDGER}: the release's name is needed for {len(managed) + len(native)} new rows, "
                            f"and no release tag points at {a.if_same_as or 'HEAD'}: give --release NAME")
        elif api is None:
            problems.append(f"{apihistory.LEDGER}: no ApiVersion = \"...\" in {MODS_CS} at {src.label}")
        else:
            return (*apihistory.appended(text, release, api, managed, native), release, api)
    except apihistory.HistoryError as e:
        problems.append(f"{apihistory.LEDGER}: {e}")
    return None


def cmd_history(a):
    wt = WorkTree(a.repo)
    path = os.path.join(a.repo, apihistory.LEDGER)
    try:
        if a.seed:
            text, c = apihistory.seed(a.repo, wt)
            write(path, text)
            print(f"api-gate: history: {apihistory.LEDGER}: {c['managed']} managed and {c['native']} native rows from "
                  f"{c['tags']} release tags" + (f", {c['kept']} rows of a release without a tag kept" if c["kept"] else ""))
            return 0
        if a.check:
            problems, notes, c = apihistory.check(a.repo, wt)
            for n in notes:
                print(f"api-gate: history: {n}")
            if problems:
                print(f"api-gate: history: {apihistory.LEDGER} does not match the release tags and the API record "
                      f"({len(problems)} problems; tools/release/api-gate.sh history --seed rewrites it from the tags):",
                      file=sys.stderr)
                for p in apihistory.describe(problems):
                    print(f"  {p}", file=sys.stderr)
                return 1
            print(f"api-gate: history: {apihistory.LEDGER} is sound ({c['managed']} managed and {c['native']} native rows, "
                  f"{c['tags']} release tags, every Shipped.txt line has its row)")
            return 0
        if not a.release:
            print("api-gate: history --append needs --release NAME", file=sys.stderr)
            return 2
        api = a.mod_api or api_version(wt)
        managed, native = apihistory.missing_rows(wt)
        if not managed and not native:
            print(f"api-gate: history: nothing to append: every Shipped.txt line and native row has its row")
            return 0
        text, n_managed, n_native = apihistory.appended(wt.read(apihistory.LEDGER), a.release, api, managed, native)
        write(path, text)
        print(f"api-gate: history: {apihistory.LEDGER}: {n_managed} managed and {n_native} native rows appended for "
              f"{apihistory.release_name(a.release)} (mod API {api})")
        return 0
    except apihistory.HistoryError as e:
        raise Fail(str(e))


def doc_lines(repo, old):
    """Lines in docs/ and templates that name the API version (old X.Y.Z or X.Y as a whole token)."""
    maj_min = ".".join(old.split(".")[:2])
    rx = re.compile(r"(?<![\w.])(" + re.escape(old) + "|" + re.escape(maj_min) + r")(?![\w-]|\.\d)")
    out = []
    t = WorkTree(repo)
    for p in t.files():
        if not (p.startswith("docs/") or p.startswith("templates/") or p.startswith("managed/Kiln.Sdk/templates/")
                or p == "README.md") or p.startswith(SKIP_DOCS):
            continue
        if not p.endswith((".md", ".json", ".txt", ".csproj", ".props")):
            continue
        text = t.read(p) or ""
        for i, l in enumerate(text.split("\n"), 1):
            if rx.search(l) and DOC_HINT.search(l):
                out.append(f"{p}:{i}: {l.strip()}")
    return out


def final_zero_bump(a, cur, new):
    """bump-api's part for the final 0.x API (FINAL_ZERO), checked before anything is written: {path: new text} to write
    (empty: nothing to change), or an exit code. A 0.x bump does not look at it (checkouts from before the 0.x bridge
    bump as before). Leaving 0.x (cur 0.x, new 1.x or later) records the stamp it leaves, cur, in all three places: each
    must be there with one declaration, unset (or naming cur already) and in agreement. A later bump (cur 1.x or later)
    needs it recorded and sound, and the same as at HEAD when HEAD is past the move (bump-api's baseline; the release gate
    holds it against the last release)."""
    if cur[0] == 0 and new[0] == 0:
        return {}
    stamp = version_text(cur)
    texts = {}
    for path, *_ in FINAL_ZERO:
        p = os.path.join(a.repo, path)
        if os.path.isfile(p):
            with open(p, encoding="utf-8", newline="") as f:
                texts[path] = f.read()
    state, value, why = final_zero(Texts(texts))
    if state == "absent":
        why = [f"none of {FINAL_ZERO_PATHS} is here"]

    def refuse(lines):
        print(f"api-gate: bump-api refused, nothing written: the final 0.x API (the 0.x bridge's cutoff) "
              + ("cannot be recorded on the move out of 0.x:" if cur[0] == 0 else f"is not kept at API {stamp}:"),
              file=sys.stderr)
        for l in lines:
            print(f"  {l}", file=sys.stderr)
        return 1

    if why:
        return refuse(why)
    if cur[0] == 0:
        if state == "set" and value != stamp:
            return refuse([f"it already names {value}, and the API being left is {stamp}"])
        out = with_final_zero(texts, stamp)
        if final_zero(Texts(out)) != ("set", stamp, []):  # the writes as the readers will read them
            return refuse([f"recording {stamp} would not read back as it"])
        print(f"api-gate: the final 0.x API {stamp} (the last 0.x mod API; a bare 0.x apiVersion up to it loads on "
              f"API 1.x): {FINAL_ZERO_PATHS}")
        return {k: t for k, t in out.items() if t != texts[k]}
    if state != "set":
        return refuse([f"it is not recorded ({FINAL_ZERO_PATHS} unset): it is recorded when the API leaves 0.x"])
    try:
        head = GitTree(a.repo, "HEAD")
    except Fail:
        print(f"api-gate: bump-api: no HEAD to compare the final 0.x API {value} with")
        return {}
    h_api = parse_version(api_version(head))
    if h_api is None or h_api[0] >= 1:
        h_state, h_value, h_why = final_zero(head)
        if h_why or h_state != "set" or h_value != value:
            return refuse([f"HEAD has {h_value or h_state or '; '.join(h_why)}, the working tree {value}: recorded once, "
                           "it stays"])
    return {}


def cmd_bump_api(a):
    paths = {k: os.path.join(a.repo, k) for k in (MODS_CS, VERSION_PROPS, PROFILE_RS)}
    texts = {}
    for k, p in paths.items():
        if not os.path.isfile(p):
            raise Fail(f"bump-api: {k} is missing")
        with open(p, encoding="utf-8", newline="") as f:
            texts[k] = f.read()
    found = {}
    for k, rx in ((MODS_CS, CONST_RE), (VERSION_PROPS, PROPS_RE), (PROFILE_RS, PROFILE_RE)):
        ms = rx.findall(texts[k])
        if len(ms) != 1:
            raise Fail(f"bump-api: {k}: expected one {rx.pattern!r}, found {len(ms)}")
        found[k] = ms[0][1]
    cur = parse_version(found[MODS_CS])
    if cur is None:
        raise Fail(f"bump-api: the API version in {MODS_CS} is not X.Y.Z: {found[MODS_CS]}")

    def props_form(v):
        return f"{v[0]}.{v[1]}" if v[2] == 0 else f"{v[0]}.{v[1]}.{v[2]}"

    if found[PROFILE_RS] != found[MODS_CS] or found[VERSION_PROPS] != props_form(cur):
        print(f"api-gate: bump-api refused: the three places disagree: {MODS_CS} {found[MODS_CS]}, "
              f"{VERSION_PROPS} KilnModApiVersion {found[VERSION_PROPS]}, {PROFILE_RS} KILN_API {found[PROFILE_RS]}",
              file=sys.stderr)
        return 1
    if a.version:
        new = parse_version(a.version)
        if new is None:
            print(f"api-gate: bump-api: the API version is X.Y.Z (no pre-release part), not {a.version}", file=sys.stderr)
            return 2
    else:
        new = (cur[0] + 1, 0, 0) if a.major else (cur[0], cur[1] + 1, 0)
    text = "%d.%d.%d" % new
    if new <= cur:
        print(f"api-gate: bump-api refused: {text} is not higher than the current API version {found[MODS_CS]}",
              file=sys.stderr)
        return 1
    if new[0] != cur[0] and not a.major:
        print(f"api-gate: bump-api refused: {text} changes the major ({cur[0]} -> {new[0]}): pass --major if that is "
              f"meant. The API gate's removal rule holds across it (from API 1.0.0 on, the 1.0 rule), and whether a mod "
              f"that names API {cur[0]}.x still loads is the host's API requirement rule (Kiln.Host), not this tool's",
              file=sys.stderr)
        return 1
    old = found[MODS_CS]
    final = final_zero_bump(a, cur, new)
    if isinstance(final, int):
        return final
    for k, t in final.items():
        paths[k], texts[k] = os.path.join(a.repo, k), t
    texts[MODS_CS] = CONST_RE.sub(lambda m: m.group(1) + text + m.group(3), texts[MODS_CS])
    texts[VERSION_PROPS] = PROPS_RE.sub(lambda m: m.group(1) + props_form(new) + m.group(3), texts[VERSION_PROPS])
    texts[PROFILE_RS] = PROFILE_RE.sub(lambda m: m.group(1) + text + m.group(3), texts[PROFILE_RS])
    # This exact record line carries the API version, not a removed member. Keep its location and newline style.
    for name in (SHIPPED, UNSHIPPED):
        k = f"{project(MODS_CS)}/{name}"
        p = os.path.join(a.repo, k)
        if os.path.isfile(p):
            with open(p, encoding="utf-8", newline="") as f:
                record = f.read()
            updated = "".join(l.replace(f'"{old}"', f'"{text}"', 1)
                              if CONST_RECORD_RE.fullmatch(l.rstrip("\r\n")) else l
                              for l in record.splitlines(keepends=True))
            if updated != record:
                paths[k], texts[k] = p, updated
    for k, p in paths.items():
        write(p, texts[k])
    print(f"api-gate: API version {old} -> {text}: {MODS_CS}, {VERSION_PROPS} (KilnModApiVersion {props_form(new)}), "
          f"{PROFILE_RS}")
    print(f"api-gate: then regenerate the agent API index (python3 -I tools/docs-site/api_index.py: its titles and the "
          f"Unshipped lines carry the mod API) and give agent/skills/kiln-modding/references/versions.md a row for {text}; "
          f"until both are committed tools/check.sh fails (stages index, drift) and release.sh stops at its index step")
    docs = doc_lines(a.repo, old)
    if docs:
        print(f"api-gate: lines that may name the old API version ({old}); fix the ones about Kiln's API by hand:")
        for d in docs:
            print(f"  {d}")
    return 0


def main(argv=None):
    p = argparse.ArgumentParser(prog="api-gate.sh", description=__doc__,
                                formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--repo", default=os.path.normpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), "../../..")))
    sub = p.add_subparsers(dest="cmd", required=True)

    def side(s, name, default_help):
        s.add_argument(name, nargs="?", help=default_help)
        s.add_argument("--worktree", action="store_true", help="read the working tree")

    s = sub.add_parser("removed", help="shipped API lines removed since OLD")
    s.add_argument("old")
    side(s, "new", "default HEAD")
    s.set_defaults(fn=cmd_removed)
    s = sub.add_parser("record", help="every *REMOVED* line of every Unshipped.txt beside its experimental/forwarded line")
    side(s, "rev", "default HEAD")
    s.set_defaults(fn=cmd_record)
    s = sub.add_parser("pending", help="Unshipped.txt files that hold lines")
    side(s, "rev", "default HEAD")
    s.set_defaults(fn=cmd_pending)
    s = sub.add_parser("version-rule", help="new API needs a higher API version than at OLD")
    s.add_argument("old")
    side(s, "new", "default HEAD")
    s.set_defaults(fn=cmd_version_rule)
    s = sub.add_parser("promote", help="move Unshipped.txt lines into Shipped.txt in the working tree")
    s.add_argument("--if-same-as", metavar="REV")
    s.add_argument("--release", metavar="NAME", help="the release's name for the history ledger (default: the release tag "
                                                     "on REV, or on HEAD)")
    s.set_defaults(fn=cmd_promote)
    s = sub.add_parser("api-version", help="the API version in Mods.cs")
    side(s, "rev", "default HEAD")
    s.set_defaults(fn=cmd_api_version)
    s = sub.add_parser("bump-api", help="raise the API version (default: the next minor) in the working tree")
    s.add_argument("version", nargs="?")
    s.add_argument("--major", action="store_true", help="allow a new major")
    s.set_defaults(fn=cmd_bump_api)
    s = sub.add_parser("history", help="the API history ledger managed/api-history.tsv")
    g = s.add_mutually_exclusive_group(required=True)
    g.add_argument("--seed", action="store_true", help="write it from the release tags")
    g.add_argument("--check", action="store_true", help="exit 1 when it does not match the tags and the API record")
    g.add_argument("--append", action="store_true", help="add the rows of --release for entries that have none")
    s.add_argument("--release", metavar="NAME", help="--append: the release's name (0.2.0-dev.30.6)")
    s.add_argument("--mod-api", metavar="X.Y.Z", help="--append: the release's mod API version (default: Mods.cs)")
    s.set_defaults(fn=cmd_history)
    a = p.parse_args(argv)
    for name in ("new", "rev"):
        if getattr(a, "worktree", False) and getattr(a, name, None):
            p.error(f"give {name.upper()} or --worktree, not both")
    a.repo = os.path.abspath(a.repo)
    try:
        return a.fn(a)
    except Fail as e:
        print(f"api-gate: {e}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
