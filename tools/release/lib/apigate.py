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
  - Every stable forward, including a promoted one, needs a single target whose record ships the plain line.
    Members and nested types move with their declaring type.
    If a type moves again, both earlier assemblies must resolve to the same plain declaration. Promotion applies
    removals last. An experimental entry or a removed line cannot serve as a target.
  - Every record needs both files and a project with a known assembly name. Both release checks compare the
    assembly names and stable lines against OLD and check pending removals before release.
  - The version must be a canonical X.Y.Z that both runtimes can read. The SDK, launcher and exactly one effective
    Kiln.Api carrier must agree with Mods.cs. Only an increase can replace the carrier. A missing or invalid stamp
    cannot undo a cutover evident in the other stamps, the record, the cutoff or the ledger.
  - The final 0.x mod API must be recorded in Kiln.Host ApiRequirement.cs, kiln-manage semver.rs and the parity
    fixture schema/fixtures/semver/api-requirement.json. The last 0.x release may already record its own API as
    the cutoff without activating the freeze. At cutover use that last 0.x release as OLD. Its API and Kiln.Api
    record must match the cutoff exactly. On subsequent releases the cutoff must still equal OLD's recorded
    value. In both cases it must cover the confirmed 0.x releases in history.
  - Worktree record and promote checks without a release revision also enforce a stable HEAD's version and cutoff.
Still allowed under it: graduation (`*REMOVED*[KILNX...]<line>` with `<line>`), removing a line that is experimental at
OLD (lab, outside the promise; that includes lines made experimental by a 0.x release), a forward with a target that
records the plain line, a new assembly before its first release. Historical 0.x releases keep their original rules.

`removed`: every line shipped at OLD that is not shipped at NEW. For a project without Shipped.txt at OLD, compare
with the commit that introduced its Shipped.txt, including when the file was deleted before NEW. This covers the first
release with the gate. `#nullable enable` and experimental lines are not removals. A removal the rule allows is listed
with its case. Deleting a Shipped.txt removes all its lines.

`record`: every `*REMOVED*` line of every Unshipped.txt, judged by the rule, and merge conflict markers (`<<<<<<<`,
`|||||||`, `=======`, `>>>>>>>`) in any PublicAPI file; without an old tag (tools/check.sh's first stage).

`version-rule`: new API means non-experimental lines shipped at NEW but not OLD, compared per project. For an existing
project without Shipped.txt at OLD, only its Unshipped.txt additions count in 0.x. From 1.0 a new assembly's entire
stable surface counts. An existing assembly newly under the gate keeps its first Shipped.txt as the baseline, so
early promotion cannot hide later additions. At this initial commit only Shipped.txt is evidence of prior releases.
Pending edits count as shipped at actual release tags. The API version at NEW must be higher than at OLD
(`bump-api` raises it). An OLD whose Mods.cs cannot be read: a warning, no refusal, except under the 1.0 rule.

`promote`: per project, additions go into Shipped.txt in ordinal order (UTF-16 code units, as the analyzer's code fix
sorts; `#nullable enable` stays first), `*REMOVED*<line>` deletes <line> from Shipped.txt when the rule allows it
(its pair in the same Unshipped.txt) and refuses otherwise, and Unshipped.txt keeps `#nullable enable` only. A
forwarded pair leaves the forwarded line in Shipped.txt in place of the old one: that is the record the analyzer
wants for a forwarded type. Nothing is written unless every project passes; a second run changes nothing.
--if-same-as REV: only when every PublicAPI.*.txt of the working tree is the one at REV (else exit 3, nothing written).
From 1.0 the version and the recorded projects' assembly names must also match REV.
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
a later bump checks the recorded value against HEAD when available. A 0.x bump leaves an unset cutoff alone and
keeps an explicitly recorded 0.x stamp in sync if the patch train continues. At cutover and
afterwards, the carrier must match both before and after the proposed edit. All validation precedes the first write.

Exit codes: 0 fine, 1 refused (the reasons are printed), 2 usage or a revision/file that cannot be read, 3 promote
skipped by --if-same-as.
"""
import argparse
import functools
import json
import os
import re
import subprocess
import sys
import xml.etree.ElementTree as ET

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
CONST_RE = re.compile(r'^([ \t]*public const string ApiVersion = ")([^"\r\n]*)(";)', re.M)
CONST_RECORD_RE = re.compile(r'const Kiln\.Mods\.ApiVersion = "([^"]*)" -> string!')
PROPS_RE = re.compile(r"(<KilnModApiVersion>)([^<]*)(</KilnModApiVersion>)")
PROFILE_RE = re.compile(r'^([ \t]*pub const KILN_API: &str = ")([^"\r\n]*)(";)', re.M)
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
# ApiRequirement, kiln-manage semver.rs). Unset or the current stamp while the API is 0.x. Frozen by bump-api when the API
# leaves 0.x (the stamp it leaves), the same in three places, and never changed after: (path, its one declaration, group 2 the value
# token, group 3 the value, the token when unset, a value's token).
FINAL_ZERO = (
    ("managed/Kiln.Host/ApiRequirement.cs",
     re.compile(r'^([ \t]*public const string\? FinalZeroApi = )(null|"([^"\\\n]*)")(;)', re.M), "null", '"{}"'),
    ("crates/kiln-manage/src/semver.rs",
     re.compile(r'^([ \t]*pub const FINAL_ZERO_API: Option<&str> = )(None|Some\("([^"\\\n]*)"\))(;)', re.M),
     "None", 'Some("{}")'),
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
        self._blobs = {}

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
        if path not in self._blobs:
            self._blobs[path] = git(self.repo, "cat-file", "blob", f"{self.rev}:{path}", binary=True).decode("utf-8-sig")
        return self._blobs[path]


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


def current_head(repo):
    """An export or a newly initialized fixture can have no HEAD."""
    try:
        return GitTree(repo, "HEAD")
    except Fail:
        return None


def api_files(t, name):
    return [p for p in t.files() if p.startswith("managed/") and p.rsplit("/", 1)[-1] == name]


def lines(text):
    """The entries of a PublicAPI file: no blank lines, no #nullable enable."""
    return [l.rstrip("\r") for l in (text or "").split("\n") if l.strip() and l.rstrip("\r") != NULLABLE]


def project(path):
    return path.rsplit("/", 1)[0]


def effective_lines(shipped, entries):
    """Promotion always applies removals last, regardless of the order in Unshipped.txt."""
    drop = {l[len(REMOVED):] for l in entries if l.startswith(REMOVED)}
    added = [l for l in entries if not l.startswith(REMOVED)]
    return [l for l in shipped + added if l not in drop]


def shipped_at(t, proj, *, stable=False):
    """The lines shipped at t in project proj (see the module doc), or None when it has no Shipped.txt there."""
    s = t.read(f"{proj}/{SHIPPED}")
    if s is None:
        return None
    entries = lines(t.read(f"{proj}/{UNSHIPPED}"))
    if stable:
        return set(effective_lines(lines(s), entries))
    # Preserve the 0.x comparison, including its order for conflicting add/remove pairs.
    have = set(lines(s))
    for l in entries:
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


def msbuild_property(src, name, default=None):
    """One unconditional literal. MSBuild treats differently cased property names as the same property."""
    try:
        root = ET.fromstring(src)
    except ET.ParseError:
        return None
    if root.tag.split("}")[-1] != "Project":
        return None
    nodes = [e for e in root.iter() if e.tag.split("}")[-1].lower() == name.lower()]
    if not nodes:
        return default
    if len(nodes) != 1 or len(nodes[0]) or nodes[0].attrib:
        return None
    # A conditional PropertyGroup, Target or Choose branch cannot establish the value on every build.
    if not any(g.tag.split("}")[-1] == "PropertyGroup" and nodes[0] in g
               and not any(k.lower() == "condition" for k in g.attrib) for g in root):
        return None
    value = (nodes[0].text or "").strip()
    return value if value and "$(" not in value else None


def assemblies(t, proj, projects=None, *, stable=False):
    """The names of the assemblies the .csproj files right in folder proj build (<AssemblyName>, else the file's name).
    projects: csprojs(t), when the caller has it."""
    out = set()
    for c in projects if projects is not None else csprojs(t):
        if c.startswith(proj + "/") and c.count("/") == proj.count("/") + 1:
            src = t.read(c) or ""
            default = c.rsplit("/", 1)[-1][: -len(".csproj")]
            if not stable:
                m = re.search(r"<AssemblyName>\s*([^<\s]+)\s*</AssemblyName>", src)
                out.add(m.group(1) if m else default)
                continue
            name = msbuild_property(src, "AssemblyName", default)
            if name:
                out.add(name)
    return out


class Records:
    """The PublicAPI records of a tree by assembly name (a project's <AssemblyName>, else its .csproj's name)."""

    def __init__(self, t, stable=False):
        self.t = t
        self.stable = stable
        self._by_asm = None
        self._effective = {}

    def lines(self, asm):
        """Every line the assembly's project records (Shipped.txt and Unshipped.txt additions), or None without one.
        Under the 1.0 rule, only the lines that will survive promotion count."""
        if self._by_asm is None:
            self._by_asm = {}
            projects = csprojs(self.t)
            for s in api_files(self.t, SHIPPED):
                proj = project(s)
                for name in assemblies(self.t, proj, projects, stable=self.stable):
                    self._by_asm[name] = None if self.stable and name in self._by_asm else proj
        proj = self._by_asm.get(asm)
        if proj is None:
            return None
        if self.stable:
            if proj not in self._effective:
                self._effective[proj] = shipped_at(self.t, proj, stable=True)
            return self._effective[proj]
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


@functools.lru_cache(maxsize=256)
def parse_version(v):
    """An X.Y.Z stamp whose components both the host and kiln-manage can parse."""
    parts = (v or "").split(".")
    if len(parts) != 3 or any(not re.fullmatch(r"0|[1-9][0-9]{0,9}", p) for p in parts):
        return None
    numbers = tuple(map(int, parts))
    return numbers if max(numbers) <= 2147483647 else None


def props_form(v):
    return f"{v[0]}.{v[1]}" if v[2] == 0 else version_text(v)


def disabled_or_conditional(text, match, *, rust):
    """Require the same literal for every build, including release builds without DEBUG or cfg(test)."""
    prefix = text[:match.start()]
    if prefix.rfind("/*") > prefix.rfind("*/"):
        return True
    if rust:
        # An outer cfg applies to the following item, across comments and other attributes.
        return bool(re.search(r"(?m)^[ \t]*#\s*\[\s*cfg(?:_attr)?\b[^\]]*\]\s*"
                              r"(?:(?://[^\n]*|#\s*\[[^\]]*\]|/\*(?:[^*]|\*(?!/))*\*/)\s*)*\Z", prefix))
    directives = re.findall(r"(?m)^[ \t]*#[ \t]*(if|endif)\b", prefix)
    return directives.count("if") != directives.count("endif")


def declaration(text, rx):
    """Require one active literal and agreement with the readers used by packaging and history."""
    matches = list(rx.finditer(text or ""))
    if len(matches) != 1:
        return None
    value = matches[0].group(2)
    if rx is PROPS_RE:
        if msbuild_property(text, "KilnModApiVersion") != value:
            return None
    elif disabled_or_conditional(text, matches[0], rust=rx is PROFILE_RE) or (
            rx is CONST_RE and API_RE.findall(text) != [value]):
        return None
    return value


def api_state(t):
    """(t has Mods.cs, the text of its ApiVersion const or None, that text as (x, y, z) or None when it is not X.Y.Z)."""
    text = t.read(MODS_CS)
    value = declaration(text, CONST_RE)
    return text is not None, value, parse_version(value)


def unreadable(t, has, text):
    what = f"no {MODS_CS}" if not has else f"missing or ambiguous ApiVersion in {MODS_CS}" if text is None else \
        f"{text!r} is not X.Y.Z"
    return f"cannot read the API version at {t.label} ({what})"


def ledger_top(t, *, exact_zero=False):
    """The highest mod API version of a release in t's API history ledger (apihistory.LEDGER), (x, y, z), or None (no
    ledger, no row with one). `<=0.2.1` counts as 0.2.1 except when looking for confirmed 0.x releases at
    cutover. A malformed row is for history --check to report."""
    top = None
    for row in (t.read(apihistory.LEDGER) or "").split("\n")[1:]:
        cells = row.rstrip("\r").split("\t")
        if len(cells) == len(apihistory.COLUMNS):
            if exact_zero and not cells[-1].startswith("0."):
                continue
            v = parse_version(cells[-1][2:] if cells[-1].startswith("<=") else cells[-1])
            if v and (top is None or v > top):
                top = v
    return top


def carrier(version):
    return f'const Kiln.Mods.ApiVersion = "{version}" -> string!'


def carrier_problem(t, version):
    """Check the two files before converting to a set. Equal duplicates are still two declarations."""
    proj = project(MODS_CS)
    s, u = (t.read(f"{proj}/{name}") for name in (SHIPPED, UNSHIPPED))
    if s is None or u is None:
        return f"missing {proj}/{SHIPPED if s is None else UNSHIPPED} for the API version line"
    found = [l for l in effective_lines(lines(s), lines(u)) if CONST_RECORD_RE.fullmatch(l)]
    if found != [carrier(version)]:
        return (f"the API version line of {proj}'s record ({'; '.join(found) or 'missing'}) must name "
                f"{MODS_CS}'s {version} exactly once (bump-api writes both)")


class Texts:
    """Files by path, read like a tree (read(path) -> text or None): bump-api's texts before they are written."""

    def __init__(self, texts):
        self.texts = texts

    def read(self, path):
        return self.texts.get(path)


def unique_cutoff(pairs):
    """Reject duplicate cutoff keys even when only one value matches the editable literal."""
    if sum(k == "finalZeroApi" for k, _ in pairs) > 1:
        raise ValueError("duplicate finalZeroApi")
    return dict(pairs)


def final_zero(t):
    """The final 0.x mod API in t's three places (FINAL_ZERO): (state, value, problems). state "absent" (a tree from
    before the 0.x bridge), "unset" (all three unset), "set" (all three name value, a 0.x X.Y.Z), or
    None with the problems: a place missing (when another is there), not exactly one declaration, not JSON or not the
    top-level key, the three disagree, or a value that is not a 0.x release X.Y.Z."""
    found, missing, problems = {}, [], []
    for path, rx, _, _ in FINAL_ZERO:
        text = t.read(path)
        # semver.rs predates both the bridge and the other two files.
        if text is None or (path.endswith(".rs") and "FINAL_ZERO_API" not in text):
            missing.append(path)
            continue
        ms = list(rx.finditer(text))
        if len(ms) != 1:
            problems.append(f"{path}: {len(ms)} declarations of the final 0.x API, not one ({rx.pattern})")
            continue
        value = ms[0].group(3)
        if path.endswith(".json"):
            try:
                doc = json.loads(text.lstrip("\ufeff"), object_pairs_hook=unique_cutoff)
            except ValueError as e:
                problems.append(f"{path}: not JSON ({e})")
                continue
            if not isinstance(doc, dict) or "finalZeroApi" not in doc or doc["finalZeroApi"] != value:
                problems.append(f"{path}: its top-level \"finalZeroApi\" is not the declaration found")
                continue
        elif disabled_or_conditional(text, ms[0], rust=path.endswith(".rs")):
            problems.append(f"{path}: the final 0.x API declaration is commented out or conditional")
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


def cutoff_problems(new, old, v_old):
    """The release baseline is the last 0.x API at cutover, then carries that same cutoff forever."""
    state, value, why = final_zero(new)
    if why:
        return [f"the final 0.x API at {new.label}: {w}" for w in why]
    if state != "set":
        return [f"the final 0.x API is not recorded at {new.label}: bump-api records it when the API leaves 0.x, "
                f"in {FINAL_ZERO_PATHS}"]
    if v_old and v_old < FREEZE:
        # A last 0.x release with conflicting stamps cannot establish the cutoff.
        for path, rx, expected in ((VERSION_PROPS, PROPS_RE, props_form(v_old)),
                                   (PROFILE_RS, PROFILE_RE, version_text(v_old))):
            if declaration(old.read(path), rx) != expected:
                return [f"cannot verify the final 0.x API at {old.label}: {path} must declare {expected}"]
        if parse_version(value) != v_old:
            direction = "below" if parse_version(value) < v_old else "above"
            return [f"the final 0.x API {value} at {new.label} is {direction} the API of {old.label} "
                    f"({version_text(v_old)}): use the last 0.x release as the baseline and record exactly its API"]
    elif v_old:
        state, was, why = final_zero(old)
        if state != "set":
            return [f"cannot verify the final 0.x API at {old.label}: {'; '.join(why) or state}"]
        if value != was:
            return [f"the final 0.x API changed from {was} (at {old.label}) to {value} at {new.label}: "
                    f"recorded once, on the move out of 0.x, it stays ({FINAL_ZERO_PATHS})"]
    # Restoring missing history can reveal a missed 0.x patch even after the cut.
    # Fail on the contradiction without ever raising the cutoff from the ledger.
    for t in (old, new):
        released = ledger_top(t, exact_zero=True) if t else None
        if released and parse_version(value) < released:
            return [f"the final 0.x API {value} is below {version_text(released)} in {apihistory.LEDGER} "
                    f"at {t.label}: verify the last 0.x release and its recorded cutoff"]
    return []


def rule_for(new, old=None):
    """Use the release baseline when supplied. A worktree-only check can still see a rollback past HEAD,
    even when a release with no new entries left no row in the API history ledger."""
    # Read the supplied release on its own too. A missing or partially rolled-back Mods.cs at OLD
    # must not hide stable stamps, an orphaned Unshipped.txt, or an unreadable assembly identity.
    baseline = rule_for(old) if old is not None else None
    if old is None and isinstance(new, WorkTree):
        head = current_head(new.repo)
        if head and (api_state(head)[2] or ()) >= FREEZE:
            old = head
    has_new, text_new, v_new = api_state(new)
    has_old, text_old, v_old = api_state(old) if old else (False, None, None)
    shipped = []
    if v_old:
        shipped.append((v_old, f"at {old.label}"))
    top = ledger_top(new)
    if top:
        shipped.append((top, f"in {apihistory.LEDGER}"))
    floor, where = max(shipped) if shipped else (None, None)
    sdk = declaration(new.read(VERSION_PROPS), PROPS_RE)
    rust = declaration(new.read(PROFILE_RS), PROFILE_RE)
    # A partial rollback of Mods.cs alone must not turn the guard off. Historical 0.x
    # trees without a bridge, a project record or even Mods.cs retain the old rule.
    sdk_version = parse_version(sdk + ".0" if sdk and sdk.count(".") == 1 else sdk)
    unreadable_stamp = ((has_new or has_old) and v_new is None) or (has_old and v_old is None)
    stamps = (v_new, floor, parse_version(rust), sdk_version)
    if not (baseline and baseline.stable) and not unreadable_stamp and not any(v and v >= FREEZE for v in stamps):
        record = shipped_at(new, project(MODS_CS)) or ()
        marked = any((parse_version(m.group(1)) or ()) >= FREEZE for l in record if (m := CONST_RECORD_RE.fullmatch(l)))
        state, cutoff, why = final_zero(new)
        if not marked and why:
            # A partial bridge is invalid even before cutover. Keep 0.x removal rules.
            return Rule(problems=[f"the final 0.x API at {new.label}: {w}" for w in why])
        # Both compatibility readers allow the final 0.x release to record its own stamp.
        # A cutoff alone cannot prove cutover when every API stamp still agrees with it.
        matches_zero = (v_new and cutoff == text_new == rust and sdk == props_form(v_new)
                        and not carrier_problem(new, text_new))
        if not marked and (state in ("absent", "unset") or matches_zero):
            return LEGACY

    notes = [f"the 1.0 rule applies (mod API {text_new or '?'} at {new.label}"
             + (f"; shipped: {version_text(floor)} {where}" if floor else "") + "): a stable line stays stable"]
    problems = []
    if baseline is not None:
        # A tag carries its pending removals. Validate them under that tag's own rules before
        # subtracting them. At cutover a valid 0.x demotion remains outside the freeze.
        if not baseline.stable:
            problems.extend(f"release baseline {old.label}: {why}" for why in stable_record_problems(old, baseline))
            # Kiln.Api carries the stamp. It cannot use the first-record exemption
            # for a newly gated assembly when both baseline files are missing.
            if v_old:
                why = carrier_problem(old, text_old)
                if why:
                    problems.append(f"release baseline {old.label}: {why}")
        bad, _ = record_problems(old, baseline)
        problems.extend(f"release baseline {old.label}: {p}: {line}: {why}" for p, line, why in bad)
    if old and v_old is None:
        problems.append(unreadable(old, has_old, text_old) + ": the release baseline needs X.Y.Z")
    if v_new is None:
        problems.append(unreadable(new, has_new, text_new) + ": the release needs X.Y.Z")
    else:
        if floor and floor >= FREEZE and v_new < floor:
            problems.append(f"the API version went down from {version_text(floor)} ({where}) to {text_new} at "
                            f"{new.label}: from API 1.0.0 on it only rises")
        elif v_new < FREEZE:
            problems.append(f"{MODS_CS} says {text_new} at {new.label} but the API stamps indicate a move out of 0.x")
        if sdk != props_form(v_new) or rust != text_new:
            problems.append(f"the API stamps disagree: {MODS_CS} {text_new}, {VERSION_PROPS} KilnModApiVersion "
                            f"{sdk or 'missing or ambiguous'}, {PROFILE_RS} KILN_API {rust or 'missing or ambiguous'}")
        why = carrier_problem(new, text_new)
        if why:
            problems.append(why)
    problems.extend(cutoff_problems(new, old, v_old))
    rule = Rule(True, text_new, problems, notes)
    rule.problems.extend(stable_record_problems(new, rule))
    return rule


def removal_case(line, beside, records, rule=LEGACY, *, proj=None):
    """The one rule for a removed line (an Unshipped.txt `*REMOVED*<line>`, or a line gone since a tag): (case, None)
    when it is allowed, (None, why) when not. `beside`: the lines next to it (the same Unshipped.txt for an entry, the
    project's whole record for a line gone since a tag). Allowed only:
      experimental   `[KILNX...]<line>` beside it: an existing member made experimental (not under the 1.0 rule)
      forwarded      `<line> (forwarded, contained in <Assembly>)` beside it: a type moved with a type forward; the
                     project of <Assembly>, when it has a record, must record <line> (a forward to nowhere is a break);
                     under the 1.0 rule it must have a record, and ship <line> plain there
      lab            <line> is itself experimental (`[KILNX...]`): not part of the promise, it may go
      API version    only the value of the exact Mods.ApiVersion const record changes; under the 1.0 rule only in the
                     Kiln.Api project and only to Mods.cs's version (rule.api), upward
    rule: rule_for's Rule (default: the 0.x rule).
    """
    if (version := CONST_RECORD_RE.fullmatch(line)) and (not rule.stable or proj == project(MODS_CS)):
        others = [b for b in beside if b != line and CONST_RECORD_RE.fullmatch(b)]
        if others and not rule.stable:
            return "API version const value changed", None
        if others:
            was, now = parse_version(version.group(1)), parse_version(rule.api)
            if now and others == [carrier(rule.api)] and was and was < now:
                return "API version const value changed", None
            return None, (f"the API version line may change only to {MODS_CS}'s version ({rule.api}), upward: "
                          f"{'; '.join(others)} in place of it")
    if EXPERIMENTAL.match(line):
        return "lab member removed: experimental, not part of the promise", None
    if rule.stable and (previous := FORWARDED.fullmatch(line)):
        # A second move changes the analyzer's destination suffix. The old target must forward
        # to the same declaration, including when the type moves back to this very project.
        source = previous.group("line")
        former = records.lines(previous.group("asm")) or ()
        if source in beside and proj:
            for asm in assemblies(records.t, proj, stable=True):
                if f"{source} (forwarded, contained in {asm})" in former:
                    return f"forwarded back to {asm}", None
        for b in beside:
            m = FORWARDED.fullmatch(b)
            if m and m.group("line") == source and b in former and source in (records.lines(m.group("asm")) or ()):
                return f"forwarded again to {m.group('asm')}", None
        return None, f"the previous forward to {previous.group('asm')} must still resolve to the same type"
    made = next((b for b in beside if EXPERIMENTAL.match(b) and unprefixed(b) == line), None)
    if made and not rule.stable:
        return f"made experimental ({EXPERIMENTAL.match(made).group(2)})", None
    for b in beside:
        m = FORWARDED.match(b)
        if m and m.group("line") == line:
            asm = m.group("asm")
            there = records.lines(asm)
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


def member_forward_problems(proj, destinations):
    """TypeForwardedTo moves a type as a whole. A copy of one member elsewhere is not a forward."""
    types = {line.lstrip("~"): asm for line, asm in destinations.items() if " -> " not in line}
    for line, asm in destinations.items():
        # Match the longest recorded type prefix, including generic and nested types.
        # Drop modifiers first, and ignore parameter, return and constant value text.
        name = re.sub(r"^(?:\w+ )*", "", line.lstrip("~"))
        name = re.split(r" -> | = |\(|\[", name, maxsplit=1)[0]
        while "." in name:
            name = name.rsplit(".", 1)[0]
            if name in types:
                break
        else:
            if " -> " not in line:  # top-level type, no enclosing type to follow
                continue
        if types.get(name) != asm:
            yield f"{proj}: member must move with its declaring type: {line}"


def stable_record_problems(t, rule):
    """Check both sides' project structure. Check stable forwards even after promotion."""
    records = Records(t, stable=True)
    projects = csprojs(t)
    shipped = {project(p) for p in api_files(t, SHIPPED)}
    pending = {project(p) for p in api_files(t, UNSHIPPED)}
    for proj in sorted(shipped | pending):
        if proj not in shipped or proj not in pending:
            yield f"{proj}: missing {SHIPPED if proj not in shipped else UNSHIPPED}"
            continue
        builds = [p for p in projects if project(p) == proj]
        names = assemblies(t, proj, builds, stable=True)
        if len(builds) != 1 or len(names) != 1:
            yield f"{proj}: the record needs one .csproj with an unambiguous assembly name"
        before = lines(t.read(f"{proj}/{SHIPPED}"))
        entries = lines(t.read(f"{proj}/{UNSHIPPED}"))
        have, pending_lines = set(before), set(entries)
        for name, body in ((SHIPPED, before), (UNSHIPPED, entries)):
            for l in body:
                if MERGE_MARKER.match(l):
                    yield f"{proj}/{name}: a merge conflict marker: {l}"
        for l in before:
            if l.startswith(REMOVED):
                yield f"{proj}/{SHIPPED}: removal markers belong in {UNSHIPPED}: {l}"
        for l in entries:
            if l.startswith(REMOVED):
                x = l[len(REMOVED):]
                if x not in have:
                    yield f"{proj}/{UNSHIPPED}: {l}: not in {SHIPPED}"
                if x in pending_lines:
                    yield f"{proj}/{UNSHIPPED}: both added and removed: {x}"
        if not rule.stable:  # the last 0.x tag can still contain a legal pre-freeze demotion
            continue
        symbols, destinations = {}, {}
        for l in effective_lines(before, entries):
            m = FORWARDED.match(l)
            symbol = unprefixed(m.group("line") if m else l)
            if symbols.setdefault(symbol, l) != l:
                yield f"{proj}: conflicting records for {symbol}: {symbols[symbol]} and {l}"
            if EXPERIMENTAL.match(l):
                continue
            destinations[symbol] = m.group("asm") if m else None
            if not m:
                continue
            if FORWARDED.fullmatch(m.group("line")):
                yield f"{proj}: a forward must name a plain line: {l}"
                continue
            if m.group("asm") in names:
                yield f"{proj}: cannot forward to itself: {l}"
                continue
            _, why = removal_case(m.group("line"), [l], records, rule, proj=proj)
            if why:
                yield f"{proj}: {l}: {why}"
        if any(destinations.values()):
            yield from member_forward_problems(proj, destinations)


def initial_record(old, rev, path, *, stable):
    """The first committed Shipped.txt for a newly gated project, or None for a worktree-only record."""
    # Deleting and restoring the file must not reset the baseline. Stay within this release interval
    # so an earlier occupant of the same path cannot become the initial record. Keep 0.x lookup intact.
    args = ("--no-renames", "--topo-order", "--reverse", f"{old.rev}..{rev}") if stable else ("-1", rev)
    commits = git(old.repo, "log", "--diff-filter=A", "--format=%H", *args, "--", path).splitlines()
    return GitTree(old.repo, commits[0]) if commits else None


def removals(old, new, rule=None):
    """(problems, allowed, notes, baselines): problems and allowed are (file, text), baselines maps file to tree."""
    problems, allowed, notes = [], [], []
    rule = rule or rule_for(new, old)
    notes.extend(rule.notes)
    if rule.stable or rule.problems:
        # The effective delta alone can hide a still-pending edit that promotion would refuse.
        bad, _ = record_problems(new, rule)
        problems.extend((p, f"{line}: {why}") for p, line, why in bad)
    baselines = {p: old for p in api_files(old, SHIPPED)}
    if not baselines:
        notes.append(f"no {SHIPPED} at {old.label}: comparing initial records (the first release with the gate)")
    rev = new.rev if isinstance(new, GitTree) else "HEAD"
    # Include records deleted before NEW too: removing a whole newly gated project must not bypass the gate.
    added = git(old.repo, "log", "--format=", "--name-only", "--diff-filter=A",
                *(["--no-renames"] if rule.stable else []), f"{old.rev}..{rev}", "--",
                f":(glob)managed/**/{SHIPPED}").splitlines()
    old_files = old.files()
    for p in sorted(set(added) | set(api_files(new, SHIPPED))):
        if not p or p in baselines:
            continue
        if not any(f.startswith(project(p) + "/") for f in old_files):
            # an assembly that did not exist at OLD: nothing of it shipped, so its API may still change before its first release
            notes.append(f"{project(p)}: new since {old.label}: nothing of it has shipped, not compared")
            continue
        first = initial_record(old, rev, p, stable=rule.stable)
        if first is None and rule.stable and new.read(p) is not None:
            first = new  # initial record in the worktree only
        if first is None:
            notes.append(f"WARNING: {project(p)}: no committed initial {SHIPPED}: not compared")
            continue
        if rule.stable and not (assemblies(old, project(p), stable=True) & assemblies(first, project(p), stable=True)):
            notes.append(f"{project(p)}: new assembly since {old.label}: nothing of it has shipped, not compared")
            continue
        baselines[p] = first
        where = first.rev[:8] if isinstance(first, GitTree) else first.label
        notes.append(f"{project(p)}: comparing its initial record at {where} (no {SHIPPED} at {old.label})")
    records = Records(new, rule.stable)
    projects = {}  # tree -> its .csproj files (the 1.0 rule's assembly check)
    for p, baseline in sorted(baselines.items()):
        proj = project(p)
        # OLD was released with its pending changes. A first record committed later was not.
        before = (set(lines(baseline.read(p))) if rule.stable and baseline is not old
                  else shipped_at(baseline, proj, stable=rule.stable))
        after = shipped_at(new, proj, stable=rule.stable)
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
            now = assemblies(new, proj, projects[new], stable=True)
            for asm in sorted(assemblies(baseline, proj, projects[baseline], stable=True) - now):
                problems.append((p, f"the assembly {asm} is gone at {new.label} ({proj} "
                                    + (f"builds {', '.join(sorted(now))}" if now else "has no .csproj")
                                    + "): from API 1.0.0 on a shipped assembly stays"))
        for l in kept:
            if l in after:
                continue
            case, why = removal_case(l, after, records, rule, proj=proj)
            if case:
                allowed.append((p, f"({case}): {l}"))
            else:
                where = f"{proj}/{UNSHIPPED}" if f"{REMOVED}{l}" in lines(new.read(f"{proj}/{UNSHIPPED}")) else p
                problems.append((where, f"removed: {l}" + ("" if why in (REFUSAL, STABLE_REFUSAL) else f" ({why})")))
    return problems, allowed, notes, baselines


def record_problems(t, rule=None):
    """(problems, allowed): every `*REMOVED*` entry of every Unshipped.txt of t, judged by removal_case under rule
    (default rule_for(t)), and rule's own problems."""
    rule = rule or rule_for(t)
    problems = [(t.label, "API record", p) for p in rule.problems]
    allowed = []
    if not rule.stable:
        for f in api_files(t, SHIPPED) + api_files(t, UNSHIPPED):
            for i, l in enumerate((t.read(f) or "").split("\n"), 1):
                if MERGE_MARKER.match(l):
                    problems.append((f, f"line {i}: {l.rstrip()}", "a merge conflict marker"))
    records = Records(t, rule.stable)
    for u in api_files(t, UNSHIPPED):
        entries = lines(t.read(u))
        beside = [l for l in entries if not l.startswith(REMOVED)]
        for l in entries:
            if l.startswith(REMOVED):
                case, why = removal_case(l[len(REMOVED):], beside, records, rule, proj=project(u))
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
    return api_state(t)[1]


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
    print(f"api-gate: no shipped API removed since {old.label} ({len(compared)} projects compared)")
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
    has, text, v = api_state(t)
    if v is None:
        raise Fail(unreadable(t, has, text))
    print(text)
    return 0


def cmd_version_rule(a):
    old = tree(a.repo, a.old, False)
    new = tree(a.repo, a.new or "HEAD", a.worktree)
    rule = rule_for(new, old)
    for n in rule.notes:
        print(f"api-gate: {n}")
    refused = rule.problems
    baselines = {}
    if rule.stable and not refused:
        # A higher version cannot authorize a removal, even when this check runs alone.
        lost, _, _, baselines = removals(old, new, rule)
        refused = [f"{p}: {why}" for p, why in lost]
    if refused:
        print(f"api-gate: the API version rule refuses {new.label} against {old.label}:", file=sys.stderr)
        for r in refused[:SHOW_MAX]:
            print(f"  {r}", file=sys.stderr)
        if len(refused) > SHOW_MAX:
            print(f"  ... {len(refused) - SHOW_MAX} more", file=sys.stderr)
        return 1
    added = []
    for p in sorted(set(api_files(new, SHIPPED) + api_files(new, UNSHIPPED))):
        proj = project(p)
        before = shipped_at(old, proj, stable=rule.stable)
        if before is None and rule.stable:
            if not p.endswith("/" + SHIPPED):
                continue
            # A new assembly ships all its public lines. For an existing assembly only the initial
            # Shipped.txt is exempt, even if promote has already moved the first pending additions.
            before = set(lines(baselines[p].read(p))) if p in baselines else set()
        if before is None:
            # A newly gated project's Shipped.txt is its initial baseline, not newly added API.
            if not p.endswith("/" + UNSHIPPED):
                continue
            additions = {l for l in lines(new.read(p)) if not l.startswith(REMOVED)}
        else:
            if not p.endswith("/" + SHIPPED):
                continue
            additions = (shipped_at(new, proj, stable=rule.stable) or set()) - before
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
    if rule.stable and at:
        if api_version(at) != rule.api:
            problems.append(f"{MODS_CS}: the released API version at {at.label} differs from the working tree")
        # Identical PublicAPI files can belong to different assemblies after a project edit.
        released, current = csprojs(at), csprojs(wt)
        for s in api_files(at, SHIPPED):
            proj = project(s)
            if assemblies(at, proj, released, stable=True) != assemblies(wt, proj, current, stable=True):
                problems.append(f"{proj}: the assembly at {at.label} differs from the working tree")
    records = Records(wt, rule.stable)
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
            case, why = removal_case(x, adds, records, rule, proj=proj)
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
        body = sorted(set(effective_lines(shipped, entries)), key=ordinal)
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
    (empty: nothing to change), or an exit code. A 0.x bump only updates an already recorded stamp, so checkouts
    from before the bridge bump as before. Leaving 0.x records the stamp it leaves, cur, in all three places: each
    must be there with one declaration, unset (or naming cur already) and in agreement. A later bump (cur 1.x or later)
    needs it recorded and sound, and the same as at HEAD when HEAD is past the move (bump-api's baseline; the release gate
    holds it against the last release)."""
    head = current_head(a.repo)
    h_api = api_state(head)[2] if head else None
    floor = max(h_api or (), ledger_top(WorkTree(a.repo)) or ())
    if head and cur < FREEZE <= new:
        floor = max(floor, ledger_top(head, exact_zero=True) or ())
    if (new >= FREEZE or floor >= FREEZE) and cur < floor:
        print(f"api-gate: bump-api refused, nothing written: the API version went down from {version_text(floor)} "
              f"to {version_text(cur)} before the bump", file=sys.stderr)
        return 1
    stamp = version_text(cur)
    texts = {}
    for path, *_ in FINAL_ZERO:
        p = os.path.join(a.repo, path)
        if os.path.isfile(p):
            with open(p, encoding="utf-8", newline="") as f:
                texts[path] = f.read()
    state, value, why = final_zero(Texts(texts))
    if new < FREEZE and state in ("absent", "unset"):
        return {}
    if state == "absent":
        why = [f"none of {FINAL_ZERO_PATHS} is here"]

    def refuse(lines):
        print(f"api-gate: bump-api refused, nothing written: the final 0.x API (the 0.x bridge's cutoff) "
              + ("cannot be recorded on the move out of 0.x:" if cur < FREEZE <= new else f"is not kept at API {stamp}:"),
              file=sys.stderr)
        for l in lines:
            print(f"  {l}", file=sys.stderr)
        return 1

    if why:
        return refuse(why)
    if cur[0] == 0:
        if state == "set" and value != stamp:
            return refuse([f"it already names {value}, and the API being left is {stamp}"])
        cutoff = version_text(new) if new < FREEZE else stamp
        out = with_final_zero(texts, cutoff)
        if final_zero(Texts(out)) != ("set", cutoff, []):  # the writes as the readers will read them
            return refuse([f"recording {cutoff} would not read back as it"])
        print(f"api-gate: the final 0.x API {cutoff} (a bare 0.x apiVersion up to it loads on stable API 1.x): "
              f"{FINAL_ZERO_PATHS}")
        return {k: t for k, t in out.items() if t != texts[k]}
    if state != "set":
        return refuse([f"it is not recorded ({FINAL_ZERO_PATHS} unset): it is recorded when the API leaves 0.x"])
    if not head:
        print(f"api-gate: bump-api: no HEAD to compare the final 0.x API {value} with")
    elif h_api is None:
        return refuse([f"cannot read {MODS_CS} at HEAD"])
    why = cutoff_problems(WorkTree(a.repo), head, h_api)
    if why:
        return refuse(why)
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
        found[k] = declaration(texts[k], rx)
        if found[k] is None:
            raise Fail(f"bump-api: {k}: expected one active, unambiguous {rx.pattern!r}")
    cur = parse_version(found[MODS_CS])
    if cur is None:
        raise Fail(f"bump-api: the API version in {MODS_CS} is not X.Y.Z: {found[MODS_CS]}")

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
    text = version_text(new)
    if parse_version(text) is None:
        print(f"api-gate: bump-api: {text} exceeds the runtime's version component range", file=sys.stderr)
        return 2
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
    if new >= FREEZE or final:
        why = carrier_problem(WorkTree(a.repo), old)
        if why:
            print(f"api-gate: bump-api refused, nothing written: {why}", file=sys.stderr)
            return 1
    for k, t in final.items():
        paths[k], texts[k] = os.path.join(a.repo, k), t
    for k, rx, value in ((MODS_CS, CONST_RE, text), (VERSION_PROPS, PROPS_RE, props_form(new)),
                         (PROFILE_RS, PROFILE_RE, text)):
        texts[k] = rx.sub(lambda m: m.group(1) + value + m.group(3), texts[k])
        # An inactive literal can have the same old value as the active declaration.
        if declaration(texts[k], rx) != value:
            print(f"api-gate: bump-api refused, nothing written: {k} would not declare {value}", file=sys.stderr)
            return 1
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
            texts[k] = updated
            if updated != record:
                paths[k] = p
    if new >= FREEZE or final:
        why = carrier_problem(Texts(texts), text)
        if why:
            print(f"api-gate: bump-api refused, nothing written: {why}", file=sys.stderr)
            return 1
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
