#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Stage stamps for tools/release/release.sh --resume (docs/kiln/launcher/releasing.md, "The preflight,
and resuming a build").

A release run is a fixed order of stages (STAGES below). When a stage has finished, release.sh stamps it:
<work>/stamps/<stage>.json holds the commit it was built from, the run's key (the version and the options and
environment that change what it builds) and a digest of each of its outputs (files and folders, every byte). The
stamp is written after the stage's last command succeeded, to a temporary name and then renamed, so a stamp exists
only for a stage that finished; while a stage runs it has <stage>.started instead (<stage>.failed after a clean
failure), and the stamps of every stage a run rebuilds are removed before it starts.

A run with --resume reuses the longest prefix of stages whose stamps still hold and rebuilds every stage from the first
one that does not, in order (a stage may read anything an earlier stage made). A stamp does not hold when
  - there is none: the stage never finished (interrupted, failed, or not reached)
  - the key differs: another version, option, toolchain, build image, signing setup, ...
  - an output is missing or not the bytes that were stamped (a half-written or later damaged file)
  - the stage was built from another commit and a path that differs between the two commits is an input of it or of
    a stage before it (INPUTS). A path no stage lists and that is not RELEASE_ONLY counts as an input of every stage:
    an unknown path rebuilds everything. COMMIT_STAGES (the folder and its checks: README.txt, the notes, the source
    tarball, the MCP bundle and the manifests name the commit) are rebuilt for any other commit.
A reused stage keeps the commit it was built from: its files carry that commit's build stamp (KILN_GIT,
SOURCE_DATE_EPOCH), which is the truth, and release.sh names both commits in README.txt. Nothing is restamped.

Commands (release.sh calls them; tests: python3 -I tools/release/test_resume.py):
  plan --work W --repo R --commit C --key FILE --order a,b,... [--stage-key S:K=V]... [--resume] [--all REASON]
      one line per stage, tab-separated: run|reuse, stage, the commit a reused stage was built from (else -), why.
      Removes the stamps of the stages that run.
  begin --work W --stage S                 a stage starts: its stamp goes, <stage>.started is written
  done --work W --stage S --commit C --key FILE [--stage-key S:K=V]... [--data K=V]... [--] OUTPUT...
                                           a stage finished: digests its outputs and writes the stamp
  fail --work W --stage S                  a clean failure (release.sh's die): .started becomes .failed
  check --work W --stage S --commit C --key FILE [--stage-key S:K=V]...
                                           exit 0 when the stamp holds for this very commit and key (preflight gates
                                           and kiln-win1 jobs: they are reused for the same commit only)
  get --work W --stage S FIELD             a stamp's commit, finished or data field (exit 1: no stamp)
  interrupted --work W                     stages that started and neither finished nor failed (one per line)
  changed --repo R OLD NEW                 the paths that differ between two commits (one per line)
  sync --work W --repo R --src DIR --pristine DIR --base OLD --commit NEW --key FILE
                                           brings an export of OLD up to NEW: the changed paths are copied from
                                           PRISTINE (an export of NEW) or removed, and get the time of now. Crash-safe:
                                           export.pending names the paths until the export is stamped again, and a
                                           later sync redoes them.
  export-base --work W --key FILE          the commit the export in <work>/src holds (from its stamp, or the base of an
                                           unfinished sync), when it can be brought up to date; nothing otherwise
  digest PATH...                           the digest of each file or folder (what a stamp records), one per line
"""
import argparse
import concurrent.futures
import fnmatch
import hashlib
import json
import os
from pathlib import Path
import shutil
import stat
import subprocess
import sys
import time

FORMAT = 1

# ---------------------------------------------------------------- the stages and their inputs
# In the order release.sh runs them. A stage's direct inputs: the repository paths it reads (export-relative globs:
# "dir/**" a folder, else fnmatch over the whole path). Everything a stage reads from an earlier stage is covered by
# the order: when a stage is rebuilt, every later one is too. Keep these generous: a missed input is a stale release.
STAGES = (
    # the cook tools' helper (soundcook's native part), the pinned Python for the Windows launcher
    ("cook-tools", ("tools/soundcook/**", "native/third_party/**", "native/cmake/clang-cl-xwin.cmake",
                    "tools/package/fetch-python.sh", "tools/release/authenticode.sh")),
    # kilnctl and kiln (Linux, Windows): the workspace crates and what they embed (include_str!/include_bytes!: templates,
    # schemas, the launcher's i18n and data, gate files, the cook tools; test_resume.py checks every embed is listed)
    ("cli", ("Cargo.toml", "Cargo.lock", "VERSION", "crates/**", "runner/kilnctl/**", "templates/**", "schema/**",
             "managed/Kiln.Sdk/Sdk/Kiln.Version.props", "launcher/src/i18n/**", "launcher/src/data/**",
             "launcher/unit/fixtures/partial-mode/**",
             "managed/Kiln.Host/Kiln.Libraries.json", "managed/services/Kiln.Visuals/Data/character-looks.tsv",
             "mods/Kiln.Admin/kiln.mod.json", "mods/samples/Community/Local/**", "tools/package/admin.json",
             "runner/systemd/kiln-control@.service",
             "native/core/gates/**", "native/core/src/profile.h", "native/services/content/tests/**",
             "native/services/vfx/cook/**", "native/services/vfx/expand.h", "native/services/vfx/tests/*_warnings.txt",
             "native/plugins/emf/tests/lua_host_cases.txt",
             "tools/vscode/scripts/fetch-netcoredbg.mjs", "tools/sfi/**",
             "tools/animcook/**", "tools/impact/**", "tools/kfc/**", "tools/modelcook/**", "tools/bootsnap/**")),
    # kiln-eml's archive inspector (Linux)
    ("eml-inspect", ("gpl/kiln-eml/**",)),
    # the runtime: native + managed build, stage (tools/package/stage.sh), notices, Authenticode, bundle
    ("runtime", ("native/**", "managed/**", "mods/**", "gpl/**", "third_party/**", "sigdb/**", "regmap/**",
                 "runtime/**", "services/**", "tests/**", "licenses/**", "LICENSE", "CREDITS.md", "tools/package/**",
                 "tools/sigport/**", "tools/typegen/**", "tools/emf/**", "tools/registrygen/**",
                 "tools/release/lib/notices.py", "tools/release/lib/plugins.py",
                 "tools/release/lib/remote-win1-native.sh")),
    # the Linux launcher (AppImage, deb, rpm) and the notices of the AppImage's libraries
    ("launcher-linux", ("launcher/**", "branding/**", "tools/launcher/**", "tools/winres/**",
                        "tools/release/lib/release.py")),
    # the Windows launchers (direct, Nexus): what they read is listed above
    ("launcher-windows", ("tools/release/lib/signed-once.sh",)),
    # the AppImage again with the complete notices, the Nexus Linux build
    ("launcher-linux-final", ()),
    # the SDK packages and the VS Code extension
    ("sdk", ("tools/vscode/**", "tools/release/apicompat.sh", "tools/release/apicompat-report/**")),
    # the sample mods
    ("samples", ("tools/release/lib/sample-outdirs.proj", "tools/release/lib/remote-win1.sh")),
    # the release folder: assemble (modding site with the doc gate, MCP bundle, feed), notes, updater signatures,
    # manifests, README.txt, SHA256SUMS
    ("folder", ()),
    # the checks on the folder
    ("checks", ()),
)
NAMES = tuple(n for n, _ in STAGES)
INPUTS = dict(STAGES)
# Rebuilt whenever the commit changes: they write the commit into the folder (README.txt, RELEASE-NOTES.md, the source
# tarball, the MCP bundle, the manifests' date) or check what does.
COMMIT_STAGES = ("folder", "checks")
# Paths that only the folder, its checks and the gates read (preflight: roadmap, notes, API gate, doc gate; the API
# record after the checks; the Nexus dry run). A change to them rebuilds the folder, never a compiled file.
RELEASE_ONLY = (
    "docs/**", "agent/**", "tools/docs-site/**", "README.md", ".github/**", ".gitignore", "runner/systemd/**",
    "tools/release/roadmap/**", "tools/release/templates/**", "tools/release/checks.sh", "tools/release/nexus.py",
    "tools/release/publish.sh", "tools/release/github-draft.sh", "tools/release/e2e-update.sh",
    "tools/release/roadmap.py", "tools/release/api-gate.sh", "tools/release/lib/apigate.py",
    "tools/release/lib/apihistory.py", "tools/release/lib/feed.py", "tools/release/lib/serverpack.py",
    "tools/release/lib/runtimepack.py",
    "tools/release/lib/debug-inspect.sh", "tools/release/lib/beta_guard.py", "tools/release/lib/mcp_health.py",
    "tools/release/lib/compare_samples.py", "tools/release/lib/compare_release.py", "tools/release/lib/rust_versions.py",
    # building on a rented machine: who signs and how the folder comes back (lib/remote-vm.sh, the toolchain there, is not here)
    "tools/release/remote-build.sh", "tools/release/remote-verify.sh", "tools/release/lib/remote-fetch.sh",
    "tools/release/lib/sign_relay.py", "tools/release/lib/sign-relay.sh",
    "tools/release/lib/early_files.py", "tools/release/lib/early-files.sh", "tools/release/lib/remote-early.sh",
    "tools/release/lib/pe_equiv.py", "tools/release/test_*.py", "tools/release/testdata/**",
    "tools/test-nexus-disabled.sh",
    # the checks side by side (KILN_PIPE_STAGES=checks): the engine, its steps, and the start test's images. Nothing of a release is built
    # by them; pipeline/image/ and whatever else pipeline/ gets is not here, so a step that builds something is an unknown path.
    "tools/pipe/**", "pipeline/steps.toml", "pipeline/checks/**", "pipeline/run/check-*", "pipeline/run/pc-*", "pipeline/run/private-display.sh",
    "pipeline/run/release-time.sh", "pipeline/run/release-version.sh", "pipeline/run/runtime-version.sh", "pipeline/run/rustc-threads.sh", "pipeline/run/selftest-report.py",
    "pipeline/run/third-party-compiler.py", "pipeline/run/updater-key.sh",
    # what the engine's own release does on the PC: release.sh runs none of it
    "pipeline/run/deliver.py", "pipeline/run/sign.py", "pipeline/run/signed-names.txt", "pipeline/run/site-pages.py",
    "tools/release/lib/pipe-checks.sh", "tools/release/lib/pipe_checks.py", "tools/release/linux-build/start-*",
    "tools/release/linux-build/ends-with-caller.sh",
    # the labs on real servers (the word gate)
    "labs/**", "pipeline/run/gate-*", "pipeline/run/last-release.py",
)
UNKNOWN = -1


def matches(path, pattern):
    if pattern.endswith("/**"):
        return path.startswith(pattern[:-2])
    return fnmatch.fnmatchcase(path, pattern)


def first_stage(path):
    """The index in NAMES of the earliest stage the path is an input of: an input of the folder for a RELEASE_ONLY path,
    UNKNOWN when no stage lists it (it then counts for every stage)."""
    for i, (_, globs) in enumerate(STAGES):
        if any(matches(path, g) for g in globs):
            return i
    if any(matches(path, g) for g in RELEASE_ONLY):
        return NAMES.index("folder")
    return UNKNOWN


def invalidates(path, stage):
    """Does a change to PATH since STAGE was built make it stale (an input of it or of a stage before it)?"""
    i = first_stage(path)
    return i == UNKNOWN or i <= NAMES.index(stage)


# ---------------------------------------------------------------- git


def changed(repo, old, new):
    """The paths that differ between two commits (both sides of a rename; a submodule as its path); None when git cannot
    compare them (a commit not in this repository)."""
    r = subprocess.run(["git", "-C", str(repo), "diff", "--name-only", "--no-renames", "-z", old, new, "--"],
                       capture_output=True)
    if r.returncode != 0:
        return None
    return sorted({p.decode("utf-8", "surrogateescape") for p in r.stdout.split(b"\0") if p})


# ---------------------------------------------------------------- digests


def _file_sha(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        while True:
            b = f.read(1 << 20)
            if not b:
                break
            h.update(b)
    return h.hexdigest()


def _entry(path):
    st = os.lstat(path)
    if stat.S_ISLNK(st.st_mode):
        return ("l", os.readlink(path))
    if stat.S_ISREG(st.st_mode):
        return ("f", "x" if st.st_mode & 0o111 else "-", st.st_size)
    if stat.S_ISDIR(st.st_mode):
        return ("d",)
    return ("o",)


def digest(path, pool=None):
    """A digest of a file or of a folder (every file's path, kind, executable bit and bytes; symlinks as their target,
    never followed); None when the path is missing."""
    path = str(path)
    try:
        top = _entry(path)
    except FileNotFoundError:
        return None
    own = pool is None
    pool = pool or concurrent.futures.ThreadPoolExecutor(max_workers=8)
    try:
        if top[0] == "l":
            return "link:" + top[1]
        if top[0] == "f":
            return "file:%s:%s" % (top[1], _file_sha(path))
        if top[0] != "d":
            return "other"
        rows = []
        for root, dirs, files in os.walk(path):
            dirs.sort()
            rel = os.path.relpath(root, path)
            for n in sorted(dirs + files):
                p = os.path.join(root, n)
                rows.append((os.path.normpath(os.path.join(rel, n)), p, _entry(p)))
            # a symlink to a folder is listed above as a link; os.walk does not go into it (followlinks is off)
        shas = list(pool.map(lambda r: _file_sha(r[1]) if r[2][0] == "f" else "", rows))
        h = hashlib.sha256()
        for (rel, _, e), sha in zip(rows, shas):
            h.update(json.dumps([rel, list(e), sha]).encode("utf-8", "surrogateescape") + b"\n")
        return "dir:%d:%s" % (len(rows), h.hexdigest())
    finally:
        if own:
            pool.shutdown()


def digests(paths):
    with concurrent.futures.ThreadPoolExecutor(max_workers=8) as pool:
        return {str(p): digest(p, pool) for p in paths}


# ---------------------------------------------------------------- stamps


def stamps_dir(work):
    return Path(work) / "stamps"


def _atomic_write(path, text):
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_name(".%s.tmp-%d" % (path.name, os.getpid()))
    with open(tmp, "w", encoding="utf-8") as f:
        f.write(text)
        f.flush()
        os.fsync(f.fileno())
    os.replace(tmp, path)
    try:
        fd = os.open(path.parent, os.O_RDONLY)
        try:
            os.fsync(fd)
        finally:
            os.close(fd)
    except OSError:
        pass


def read_stamp(work, stage):
    """The stamp, or None (none, unreadable or half-written: every one of those means the stage did not finish)."""
    try:
        s = json.loads((stamps_dir(work) / (stage + ".json")).read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return None
    if not isinstance(s, dict) or s.get("stage") != stage or not isinstance(s.get("outputs"), dict):
        return None
    return s


def write_stamp(work, stage, commit, key, outputs, data=None):
    sums = digests(outputs)
    missing = [p for p, d in sums.items() if d is None]
    if missing:
        raise SystemExit("resume: cannot stamp %s: missing output %s" % (stage, ", ".join(missing)))
    s = {"format": FORMAT, "stage": stage, "commit": commit, "key": key, "outputs": sums, "data": data or {},
         "finished": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())}
    _atomic_write(stamps_dir(work) / (stage + ".json"), json.dumps(s, indent=1, sort_keys=True) + "\n")
    # the export's stamp ends an unfinished sync too
    for m in (".started", ".failed") + ((".pending",) if stage == "export" else ()):
        (stamps_dir(work) / (stage + m)).unlink(missing_ok=True)
    return s


def remove_stamp(work, stage):
    (stamps_dir(work) / (stage + ".json")).unlink(missing_ok=True)


def begin(work, stage):
    d = stamps_dir(work)
    d.mkdir(parents=True, exist_ok=True)
    remove_stamp(work, stage)
    (d / (stage + ".failed")).unlink(missing_ok=True)
    (d / (stage + ".started")).write_text("")


def fail(work, stage):
    d = stamps_dir(work)
    if (d / (stage + ".started")).exists():
        os.replace(d / (stage + ".started"), d / (stage + ".failed"))


def interrupted(work):
    d = stamps_dir(work)
    return sorted(p.name[:-len(".started")] for p in d.glob("*.started")) if d.is_dir() else []


# ---------------------------------------------------------------- the decision


def read_key(path, stage_keys=(), stage=None):
    key = {}
    for line in Path(path).read_text(encoding="utf-8").splitlines():
        if line.strip():
            k, _, v = line.partition("=")
            key[k] = v
    for sk in stage_keys:
        s, _, kv = sk.partition(":")
        k, _, v = kv.partition("=")
        if s == stage:
            key[k] = v
    return key


def _short(c):
    return (c or "?")[:7]


def _listing(paths, n=4):
    return ", ".join(paths[:n]) + (" and %d more" % (len(paths) - n) if len(paths) > n else "")


def why_stale(work, repo, stage, commit, key, changed_fn=changed):
    """None when the stamp of STAGE holds for COMMIT and KEY; else why not, in a few words."""
    s = read_stamp(work, stage)
    d = stamps_dir(work)
    if s is None:
        if (d / (stage + ".started")).exists():
            return "interrupted (it started and never finished)"
        if (d / (stage + ".failed")).exists():
            return "failed in the run before"
        return "not built yet"
    if s.get("format") != FORMAT:
        return "stamped by another version of release.sh"
    if s.get("key") != key:
        old = s.get("key") or {}
        diff = sorted(k for k in set(old) | set(key) if old.get(k) != key.get(k))
        return "other options or environment: " + ", ".join(diff)
    if s.get("commit") != commit:
        if stage in COMMIT_STAGES:
            return "built from %s; it names the commit" % _short(s.get("commit"))
        paths = changed_fn(repo, s.get("commit") or "", commit)
        if paths is None:
            return "built from %s, which cannot be compared with %s" % (_short(s.get("commit")), _short(commit))
        hits = [p for p in paths if invalidates(p, stage)]
        if hits:
            unknown = [p for p in hits if first_stage(p) == UNKNOWN]
            what = "inputs changed since %s: %s" % (_short(s.get("commit")), _listing(hits))
            if unknown:
                what += " (%s in no stage's input list: everything is rebuilt)" % _listing(unknown, 2)
            return what
    for path, want in sorted(s["outputs"].items()):
        got = digest(path)
        if got is None:
            return "output missing: " + path
        if got != want:
            return "output changed since it was stamped: " + path
    return None


def plan(work, repo, commit, order, keys, resume, all_reason=None, changed_fn=changed):
    """[(action, stage, built_from, reason)]: reuse the stages up to the first stale one, run it and every one after."""
    unknown = [s for s in order if s not in NAMES]
    if unknown:
        raise SystemExit("resume: unknown stage " + ", ".join(unknown))
    if [s for s in NAMES if s in order] != list(order):
        raise SystemExit("resume: stages out of order: " + ",".join(order))
    rows, first = [], None
    for stage in order:
        if first is None:
            if not resume:
                reason = "a run without --resume builds everything"
            elif all_reason:
                reason = all_reason
            else:
                reason = why_stale(work, repo, stage, commit, keys[stage], changed_fn)
            if reason:
                first = stage
                rows.append(("run", stage, "-", reason))
            else:
                rows.append(("reuse", stage, read_stamp(work, stage)["commit"], "unchanged"))
        else:
            rows.append(("run", stage, "-", "after " + first))
    return rows


# ---------------------------------------------------------------- the export


def export_base(work, key):
    """The commit <work>/src holds when it can be synced to another one: an unfinished sync's base (its paths are
    redone) or the export's stamp, when the key matches and the source tarballs are intact."""
    d = stamps_dir(work)
    try:
        pending = json.loads((d / "export.pending").read_text(encoding="utf-8"))
    except (OSError, ValueError):
        pending = None
    if pending is not None:
        return pending.get("base") if pending.get("key") == key else None
    s = read_stamp(work, "export")
    if s is None or s.get("format") != FORMAT or s.get("key") != key:
        return None
    if any(digest(p) != want for p, want in s["outputs"].items()):
        return None
    return s.get("commit")


def sync(work, repo, src, pristine, base, commit, key, changed_fn=changed):
    """Brings the export in SRC from BASE to COMMIT: every path that differs is copied from PRISTINE (an export of COMMIT)
    or removed, and gets the time of now (newer than any build of it). Returns the paths."""
    d = stamps_dir(work)
    d.mkdir(parents=True, exist_ok=True)
    paths = changed_fn(repo, base, commit)
    if paths is None:
        raise SystemExit("resume: cannot compare %s with %s" % (base, commit))
    try:
        pending = json.loads((d / "export.pending").read_text(encoding="utf-8"))
        paths = sorted(set(paths) | set(pending.get("paths", [])))
    except (OSError, ValueError):
        pass
    _atomic_write(d / "export.pending", json.dumps({"base": base, "commit": commit, "key": key, "paths": paths}) + "\n")
    remove_stamp(work, "export")
    src, pristine = Path(src), Path(pristine)
    now = time.time()
    gone, present = [], []
    for p in paths:
        (present if os.path.lexists(pristine / p) else gone).append(p)
    for p in gone:
        t = src / p
        if t.is_dir() and not t.is_symlink():
            shutil.rmtree(t)
        elif os.path.lexists(t):
            t.unlink()
    for p in present:
        s, t = pristine / p, src / p
        if s.is_dir() and not s.is_symlink():
            continue  # a submodule (an empty folder in the export): release.sh exports it from its pin
        if t.is_dir() and not t.is_symlink():
            shutil.rmtree(t)
        elif os.path.lexists(t):
            t.unlink()
        t.parent.mkdir(parents=True, exist_ok=True)
        if s.is_symlink():
            os.symlink(os.readlink(s), t)
        else:
            shutil.copy2(s, t)
        os.utime(t, (now, now), follow_symlinks=False)
    return paths


# ---------------------------------------------------------------- command line


def main(argv=None):
    ap = argparse.ArgumentParser(prog="resume.py", description=__doc__.split("\n\n")[0])
    sub = ap.add_subparsers(dest="cmd", required=True)

    def common(p, *extra):
        p.add_argument("--work", required=True)
        for e in extra:
            if e == "stage":
                p.add_argument("--stage", required=True)
            elif e == "key":
                p.add_argument("--key", required=True, help="a file of NAME=VALUE lines")
                p.add_argument("--stage-key", action="append", default=[], help="STAGE:NAME=VALUE, for one stage")
            elif e == "commit":
                p.add_argument("--commit", required=True)
            elif e == "repo":
                p.add_argument("--repo", required=True)
        return p

    p = common(sub.add_parser("plan"), "repo", "commit", "key")
    p.add_argument("--order", required=True)
    p.add_argument("--resume", action="store_true")
    p.add_argument("--all", default="", help="rebuild every stage, for this reason")
    common(sub.add_parser("begin"), "stage")
    p = common(sub.add_parser("done"), "stage", "commit", "key")
    p.add_argument("--data", action="append", default=[])
    p.add_argument("outputs", nargs="*")
    common(sub.add_parser("fail"), "stage")
    common(sub.add_parser("check"), "stage", "commit", "key")
    p = common(sub.add_parser("get"), "stage")
    p.add_argument("field")
    common(sub.add_parser("interrupted"))
    p = sub.add_parser("changed")
    p.add_argument("--repo", required=True)
    p.add_argument("old")
    p.add_argument("new")
    p = common(sub.add_parser("sync"), "repo", "commit", "key")
    p.add_argument("--src", required=True)
    p.add_argument("--pristine", required=True)
    p.add_argument("--base", required=True)
    common(sub.add_parser("export-base"), "key")
    p = sub.add_parser("digest")
    p.add_argument("paths", nargs="+")
    a = ap.parse_args(argv)

    if a.cmd == "plan":
        order = [s for s in a.order.split(",") if s]
        keys = {s: read_key(a.key, a.stage_key, s) for s in order}
        rows = plan(a.work, a.repo, a.commit, order, keys, a.resume, a.all or None)
        for action, stage, built, _ in rows:
            if action == "run":
                remove_stamp(a.work, stage)
        for row in rows:
            print("\t".join(row))
    elif a.cmd == "begin":
        begin(a.work, a.stage)
    elif a.cmd == "done":
        data = dict(d.partition("=")[::2] for d in a.data)
        write_stamp(a.work, a.stage, a.commit, read_key(a.key, a.stage_key, a.stage), a.outputs, data)
    elif a.cmd == "fail":
        fail(a.work, a.stage)
    elif a.cmd == "check":
        s = read_stamp(a.work, a.stage)
        if s is None or s.get("commit") != a.commit:
            return 1
        return 1 if why_stale(a.work, ".", a.stage, a.commit, read_key(a.key, a.stage_key, a.stage)) else 0
    elif a.cmd == "get":
        s = read_stamp(a.work, a.stage)
        if s is None:
            return 1
        v = s.get(a.field, s.get("data", {}).get(a.field))
        if v is None:
            return 1
        print(v if isinstance(v, str) else json.dumps(v))
    elif a.cmd == "interrupted":
        for s in interrupted(a.work):
            print(s)
    elif a.cmd == "changed":
        paths = changed(a.repo, a.old, a.new)
        if paths is None:
            print("resume: git cannot compare %s with %s" % (a.old, a.new), file=sys.stderr)
            return 1
        for p in paths:
            print(p)
    elif a.cmd == "sync":
        paths = sync(a.work, a.repo, a.src, a.pristine, a.base, a.commit, read_key(a.key, a.stage_key, "export"))
        for p in paths:
            print(p)
    elif a.cmd == "export-base":
        base = export_base(a.work, read_key(a.key, a.stage_key, "export"))
        if base:
            print(base)
    elif a.cmd == "digest":
        for p, d in digests(a.paths).items():
            if d is None:
                print("resume: no such file or folder: " + p, file=sys.stderr)
                return 1
            print(d)
    return 0


if __name__ == "__main__":
    sys.exit(main())
