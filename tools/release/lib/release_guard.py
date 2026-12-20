#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""What a stable release needs before release.sh builds it (its preflight; docs/kiln/launcher/releasing.md, "A stable
release and the release before it"). A stable release is one that ships the stable mod API (the API gate's 1.0 rule
applies to its commit: lib/apigate.py rule_for) or has a 1.x (or later) version. Its full build (not --worktree, --beta
or --launcher-only, which ship no SDK) is compared with the release right before it, and that comparison must really
run: release.sh refuses the build instead of skipping a check.

  release_guard.py applies --repo R --commit SHA --version V
      prints "stable: <why>" or "legacy: <why>" (exit 0); exit 2 when the commit cannot be read
  release_guard.py predecessor --repo R --commit SHA --version V [--previous TAG]
      the release right before V: the release tag (apihistory.release_tags: vX.Y.Z, vX.Y.Z-dev.N[.M], never a test
      build's v<version>-beta.<n>) with the highest version below V (apihistory.release_key), which must be in SHA's
      history, resolve to a commit other than SHA, and have a readable mod API and registry lock. TAG (what release.sh's
      git describe found) is only compared with it. Prints the tag and its commit.
  release_guard.py sdk-baseline --repo R --previous TAG --baseline PATH --snapshot DIR
      KILN_API_BASELINE for that release: its Kiln.Api .nupkg, or that package unzipped (the folder with its
      Kiln.Api.nuspec; also NuGet's packages-folder copy). The input is first copied into DIR (regular files only), and
      the copy is what is checked and what pack.sh then reads: the input changing at the same path later in the run
      changes nothing, and release.sh's SDK stamp digests the copy. Checked: a readable package (zip CRCs, no duplicate
      or unsafe names), its nuspec id Kiln.Api and version = the tag's, lib/<tfm>/Kiln.Api.dll once, every other
      Kiln.*.dll in kiln/lib/ (apicompat.sh pairs DLLs by name anywhere below the baseline), each a nonempty PE whose
      metadata carries the release's version (managed/Directory.Build.props stamps it), Kiln.Api.dll holding the tag's
      mod API (Kiln.Mods.ApiVersion), and the reference assemblies the tag's tree builds (Kiln.Api, managed/Kiln.Testing,
      managed/Kiln.Game, managed/services/*: pack.sh's list) all present. A .nupkg in a release folder (<root>/sdk/)
      is checked against <root>/SHA256SUMS too; when it matches, an assembly missing from it is a note (that release
      did not ship it), otherwise a refusal (a truncated or wrong package would leave it uncompared). A refused copy is
      removed.
  release_guard.py registry --repo R --commit SHA --previous TAG --candidate DIR --work DIR
      the registry freeze check of the candidate's own contents against the release's: DIR is the export of SHA
      (release.sh's export_tree), the tag's schema/registry is exported (git archive) into the work folder, then the
      candidate's own tools/registrygen/registrygen.py --root <candidate> --check --baseline-dir <tag's export>: the
      tag's resolved commit, never git describe or KILN_REGISTRY_BASELINE[_DIR].
  release_guard.py check --repo R --commit SHA --version V [--previous TAG] [--baseline PATH] --candidate DIR --work DIR
      all three; on success DIR/result holds previous=, previous_commit=, api_baseline= (the copy) for release.sh.
Exit codes: 0 passed, 1 refused (each reason printed), 2 bad arguments or an unreadable repository.
Tests: python3 -I tools/release/test_release_guard.py"""
import argparse
import os
from pathlib import Path, PurePosixPath
import re
import shutil
import stat
import subprocess
import sys
import xml.etree.ElementTree as ET
import zipfile

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import apigate  # noqa: E402  (tree, rule_for, api_state: the API gate's reading of a commit and its 1.0 rule)
import apihistory  # noqa: E402  (release_tags, release_key, TAG_RE: the release tags and their order)
from release import sha256_file  # noqa: E402  (the hash of release.py sums, which writes SHA256SUMS)

API_PACKAGE = "Kiln.Api"
# managed/Kiln.Sdk/packages/Kiln.Api.Ref.csproj: these are staged but never packed
NOT_PACKED = {"Kiln.Host", "Kiln.Sdk.Tasks"}
# pack.sh: what it builds into the package besides Kiln.Api (the projects of the release's own tree)
PACKED_ROOTS = ("managed/Kiln.Testing", "managed/Kiln.Game", "managed/services")
CHECKSUMS = "SHA256SUMS"


class Refused(Exception):
    """The release cannot go on: every reason is in .problems."""
    def __init__(self, problems, notes=()):
        super().__init__("; ".join(problems))
        self.problems, self.notes = list(problems), list(notes)


def git(repo, *args, binary=False, check=True):
    r = subprocess.run(["git", "-C", str(repo), *args], capture_output=True)
    if check and r.returncode != 0:
        raise apigate.Fail(f"git {' '.join(args)}: {r.stderr.decode(errors='replace').strip()}")
    return r if not check else (r.stdout if binary else r.stdout.decode("utf-8"))


def commit_of(repo, rev):
    r = git(repo, "rev-parse", "--verify", "--quiet", "--end-of-options", f"{rev}^{{commit}}", check=False)
    return r.stdout.decode().strip() if r.returncode == 0 else None


def release_of(tag):
    """The release a release tag names (v0.2.0-dev.33.19 -> 0.2.0-dev.33.19), or None: a test build's tag
    (v<version>-beta.<n>) is no release, nor is any other v* name (apihistory.TAG_RE, as the API history reads them)."""
    return tag[1:] if tag and apihistory.TAG_RE.fullmatch(tag) else None


# ---------------------------------------------------------------- does it apply


def stable_reasons(repo, commit, version):
    """Why COMMIT released as VERSION ships the stable API ([] when it does not). The product version and the mod API
    are separate: either one makes it a stable release (DECISIONS: the API is stable even when its launcher is not)."""
    why = []
    if apihistory.release_key(version)[0][0] >= 1:
        why.append(f"the release {version} is 1.x or later")
    t = apigate.tree(str(repo), commit, False)
    rule = apigate.rule_for(t)
    if rule.stable:
        _, text, _ = apigate.api_state(t)
        why.append(f"the API gate's 1.0 rule applies at {commit[:10]} (mod API {text or 'unreadable'})")
    return why


# ---------------------------------------------------------------- the release before it


def predecessor(repo, commit, version, described=None):
    """(tag, commit, notes): the release right before VERSION that COMMIT builds on. Refused when there is none, when a
    newer one below VERSION is not in COMMIT's history (a release made elsewhere, history reset or reverted past it,
    or the tags not fetched), or when the release before COMMIT in its history is not older than VERSION."""
    key = apihistory.release_key(version)
    notes, problems = [], []
    older = [t for t, r in apihistory.release_tags(str(repo)) if apihistory.release_key(r) < key]  # oldest first
    if described:
        named = release_of(described)
        if named is None:
            problems.append(f"the previous v* tag {described} (git describe) is not a release tag (vX.Y.Z or "
                            f"vX.Y.Z-dev.N): a stable release is compared with a release")
        elif apihistory.release_key(named) >= key:
            problems.append(f"the release before {commit[:10]} in its history, {described}, is not older than {version}: "
                            f"a release has a higher version than the one before it")
    if not older:
        problems.append(f"no release tag older than {version} in this repository (git fetch --tags origin): a stable "
                        f"release is compared with the release before it (its API, SDK and registries), and with none "
                        f"nothing would be compared")
        raise Refused(problems, notes)
    tag = older[-1]
    sha = commit_of(repo, tag)
    if sha is None:
        raise Refused(problems + [f"the release tag {tag} does not name a commit"], notes)
    if sha == commit:
        problems.append(f"the release tag {tag} names the candidate {commit[:10]} itself: the release before it must "
                        f"be another commit")
    elif git(repo, "merge-base", "--is-ancestor", sha, commit, check=False).returncode != 0:
        problems.append(f"the release right before {version} is {tag} ({sha[:10]}), and {commit[:10]} does not build on "
                        f"it (not in its history: a release made from another branch, history reset or reverted past "
                        f"it): merge it first, so its API, SDK and registries are what this release is compared with")
    if described and described != tag and not problems:
        notes.append(f"git describe found {described}; the release right before {version} is {tag}: compared with {tag}")
    t = apigate.tree(str(repo), sha, False)
    has, text, v = apigate.api_state(t)
    if v is None:
        problems.append(f"the API gate cannot use {tag}: {apigate.unreadable(t, has, text)}")
    if git(repo, "cat-file", "-e", f"{sha}:schema/registry/ids.lock.json", check=False).returncode != 0:
        problems.append(f"the registry check cannot use {tag}: it has no schema/registry/ids.lock.json")
    if problems:
        raise Refused(problems, notes)
    return tag, sha, notes


# ---------------------------------------------------------------- the SDK of the release before it


def _compressed(n):
    if n < 0x80:
        return bytes([n])
    if n < 0x4000:
        return bytes([0x80 | n >> 8, n & 0xFF])
    return bytes([0xC0 | n >> 24, n >> 16 & 0xFF, n >> 8 & 0xFF, n & 0xFF])


def carries_version(data, version):
    """DATA (an assembly) holds a custom attribute whose string is exactly VERSION or VERSION+<build>: the stamp
    managed/Directory.Build.props gives every Kiln assembly (its informational version). A custom attribute's blob is
    the prolog 01 00, then the string: its compressed length, then UTF-8."""
    v = version.encode()
    at = data.find(v)
    while at != -1:
        for size in (1, 2):
            if at - size - 2 < 0:
                continue
            first = data[at - size]
            if size == 1 and first < 0x80:
                n = first
            elif size == 2 and first & 0xC0 == 0x80:
                n = (first & 0x3F) << 8 | data[at - 1]
            else:
                continue
            s = data[at:at + n]
            if data[at - size - 2:at - size] == b"\x01\x00" and (s == v or s.startswith(v + b"+")):
                return True
        at = data.find(v, at + 1)
    return False


def holds_api_version(data, api):
    """DATA (Kiln.Api.dll) holds the string API as a constant (#Blob: byte length, UTF-16) or as a literal (#US: byte
    length + 1, UTF-16, a final byte): Kiln.Mods.ApiVersion of the release."""
    u = api.encode("utf-16-le")
    return _compressed(len(u)) + u in data or _compressed(len(u) + 1) + u in data


def expected_assemblies(repo, sha):
    """{assembly name: the project} the release's tree packs into Kiln.Api (pack.sh: Kiln.Api, Kiln.Testing, Kiln.Game
    and every managed/services/*/*.csproj; never Kiln.Host or Kiln.Sdk.Tasks), and notes."""
    files = git(repo, "ls-tree", "-r", "--name-only", sha, "--", *PACKED_ROOTS).splitlines()
    projects = [p for p in files if p.endswith(".csproj") and (
        re.fullmatch(r"managed/services/[^/]+/[^/]+\.csproj", p) or
        re.fullmatch(r"managed/Kiln\.(Testing|Game)/[^/]+\.csproj", p))]
    names, notes = {API_PACKAGE: "managed/Kiln.Api"}, []
    for p in projects:
        stem = PurePosixPath(p).stem
        text = git(repo, "cat-file", "blob", f"{sha}:{p}", binary=True).decode("utf-8", "replace")
        given = set(re.findall(r"<AssemblyName>\s*([^<]*?)\s*</AssemblyName>", text))
        name = stem
        if len(given) == 1 and "$(" not in next(iter(given)):
            name = next(iter(given))
        elif given:
            notes.append(f"{p}: AssemblyName {sorted(given)} is not one plain name; expected as {stem}")
        if name not in NOT_PACKED:
            names[name] = str(PurePosixPath(p).parent)
    return names, notes


def release_checksum(package):
    """(the SHA-256 the release folder lists for PACKAGE, where) when PACKAGE is <root>/sdk/<name> and <root> has
    SHA256SUMS with a line for sdk/<name>; (None, why) otherwise. The lines are release.py sums's ("<sha256>  <path>",
    as sha256sum writes them); release.py sums --check checks a whole folder, this is one file of it."""
    if package.parent.name != "sdk":
        return None, f"{package} is not in a release folder's sdk/: no {CHECKSUMS} to check it with"
    sums = package.parent.parent / CHECKSUMS
    if not sums.is_file():
        return None, f"no {sums} to check it with"
    want = f"sdk/{package.name}"
    for line in sums.read_text(encoding="utf-8", errors="replace").splitlines():
        m = re.fullmatch(r"([0-9a-fA-F]{64}) [ *](.+)", line.strip())
        if m and m.group(2).removeprefix("./") == want:
            return m.group(1).lower(), str(sums)
    return None, f"{sums} has no line for {want}"


def _copy_tree(src, dst):
    """Regular files and folders only: a symlink or a special file in a baseline folder is refused (it could change, or
    point at another package, after the check)."""
    for root, dirs, files in os.walk(src):
        rel = os.path.relpath(root, src)
        os.makedirs(os.path.join(dst, rel), exist_ok=True)
        for n in sorted(dirs + files):
            p = os.path.join(root, n)
            st = os.lstat(p)
            if stat.S_ISDIR(st.st_mode):
                continue
            if not stat.S_ISREG(st.st_mode):
                raise Refused([f"KILN_API_BASELINE {src} holds {os.path.join(rel, n)}, which is not a regular file "
                               f"(a symlink or a special file): give the unzipped package itself"])
            shutil.copyfile(p, os.path.join(dst, rel, n))


class Package:
    """The files of a Kiln.Api package, from its .nupkg or from it unzipped: {relative posix path: size} and read()."""
    def __init__(self, path):
        self.path = path
        self.zip = None
        if path.is_file():
            try:
                self.zip = zipfile.ZipFile(path)
                bad = self.zip.testzip()
            except (zipfile.BadZipFile, OSError, EOFError, ValueError) as e:
                raise Refused([f"KILN_API_BASELINE {path} is not a readable .nupkg (a zip): {e}"])
            if bad is not None:
                raise Refused([f"KILN_API_BASELINE {path} is damaged: {bad} fails its checksum"])
            self.sizes = {}
            for i in self.zip.infolist():
                if i.is_dir():
                    continue
                self.sizes[i.filename] = i.file_size
        else:
            self.sizes = {}
            for root, _, files in os.walk(path):
                for n in files:
                    p = os.path.join(root, n)
                    self.sizes[Path(os.path.relpath(p, path)).as_posix()] = os.path.getsize(p)

    def read(self, rel):
        if self.zip is not None:
            return self.zip.read(rel)
        return (self.path / rel).read_bytes()

    def close(self):
        if self.zip is not None:
            self.zip.close()


def sdk_baseline(repo, tag, sha, baseline, snapshot):
    """(the checked copy of BASELINE in SNAPSHOT, verified by the release folder's SHA256SUMS, notes): refused with
    every problem found, and then SNAPSHOT is removed. The release is the tag's."""
    version = release_of(tag)
    if not baseline:
        raise Refused([f"KILN_API_BASELINE is not set: a stable release compares its SDK with {tag}'s, so set it to "
                       f"that release's Kiln.Api.{version}.nupkg (sdk/ of its release folder) or to that package "
                       f"unzipped; without it pack.sh's API compat gate would not run"])
    src = Path(os.path.realpath(baseline))
    if not (src.is_file() and src.name.lower().endswith(".nupkg")) and not src.is_dir():
        raise Refused([f"KILN_API_BASELINE={baseline} is neither a .nupkg nor a folder (missing?)"])
    if src.is_dir():
        roots = [n for n in os.listdir(src) if n.lower().endswith(".nuspec")]
        if [n.lower() for n in roots] != ["kiln.api.nuspec"]:
            raise Refused([f"KILN_API_BASELINE {src} is not an unzipped Kiln.Api package: its top folder must hold its "
                           f"Kiln.Api.nuspec (and nothing else ending .nuspec), found {sorted(roots) or 'none'}"])
    snapshot = Path(snapshot)
    if snapshot.exists():
        shutil.rmtree(snapshot)
    snapshot.mkdir(parents=True)
    copy = snapshot / src.name
    notes, problems = [], []
    verified = False
    try:
        if src.is_file():
            shutil.copyfile(src, copy)
            want, where = release_checksum(src)
            if want is None:
                notes.append(f"SDK baseline: {where}; checked against {tag}'s tree alone")
            elif sha256_file(copy) != want:
                problems.append(f"KILN_API_BASELINE {src} is not the package {where} lists (SHA-256 differs): replaced, "
                                f"damaged or from another build")
            else:
                verified = True
                notes.append(f"SDK baseline: the bytes {where} lists for sdk/{src.name}")
        else:
            _copy_tree(src, copy)
        pkg = Package(copy)
        try:
            problems += _package_problems(repo, tag, sha, version, pkg, verified, notes)
        finally:
            pkg.close()
        if problems:
            raise Refused(problems, notes)
    except Refused:
        shutil.rmtree(snapshot)  # nothing refused is left where pack.sh could be pointed at it
        raise
    return copy, verified, notes


def _package_problems(repo, tag, sha, version, pkg, verified, notes):
    problems = []
    names = list(pkg.sizes)
    folded = {}
    for n in names:
        folded.setdefault(n.casefold(), []).append(n)
        p = PurePosixPath(n)
        if p.is_absolute() or ".." in p.parts or "\\" in n:
            problems.append(f"the package holds an unsafe name: {n}")
    dupes = sorted(v[0] for v in folded.values() if len(v) > 1)
    if dupes:
        problems.append(f"the package holds the same name twice (differing in case): {dupes}")
    nuspecs = [n for n in names if "/" not in n and n.lower().endswith(".nuspec")]
    if len(nuspecs) != 1:
        return problems + [f"the package must hold one .nuspec at its top, found {nuspecs or 'none'}"]
    try:
        meta = ET.fromstring(pkg.read(nuspecs[0])).find("{*}metadata")
        pid, pver = meta.findtext("{*}id"), meta.findtext("{*}version")
    except (ET.ParseError, AttributeError) as e:
        return problems + [f"{nuspecs[0]} cannot be read: {e}"]
    if (pid or "").strip().casefold() != API_PACKAGE.casefold():
        problems.append(f"the package is {pid!r}, not {API_PACKAGE}: KILN_API_BASELINE is the Kiln.Api package")
    if (pver or "").strip() != version:
        problems.append(f"the package is version {pver!r}, but the release before this one is {tag}: give "
                        f"Kiln.Api.{version}.nupkg (a baseline from another release compares with the wrong API)")
    dlls = {}
    for n in names:
        base = PurePosixPath(n).name
        if not (base.startswith("Kiln.") and base.endswith(".dll")):
            continue
        p = PurePosixPath(n)
        where_ok = (base == f"{API_PACKAGE}.dll" and len(p.parts) == 3 and p.parts[0] == "lib") or \
                   (base != f"{API_PACKAGE}.dll" and p.parent == PurePosixPath("kiln/lib"))
        if not where_ok:
            problems.append(f"{n}: a Kiln assembly outside the package's lib/<framework>/Kiln.Api.dll and kiln/lib/ "
                            f"(apicompat.sh would compare it too)")
        if base in dlls:
            problems.append(f"{base} twice in the package ({dlls[base]}, {n}): apicompat.sh would compare only one")
            continue
        dlls[base] = n
    api_dll = dlls.get(f"{API_PACKAGE}.dll")
    if api_dll is None:
        problems.append(f"the package has no lib/<framework>/{API_PACKAGE}.dll")
    t = apigate.tree(str(repo), sha, False)
    _, api, _ = apigate.api_state(t)
    unstamped = []
    for base, n in sorted(dlls.items()):
        if pkg.sizes[n] < 2:
            problems.append(f"{n} is empty (a truncated package)")
            continue
        data = pkg.read(n)
        if data[:2] != b"MZ":
            problems.append(f"{n} is not an assembly (no PE header)")
            continue
        if not carries_version(data, version):
            unstamped.append(n)
        if n == api_dll and api and not holds_api_version(data, api):
            problems.append(f"{n} does not hold {tag}'s mod API {api} (Kiln.Mods.ApiVersion): built from another "
                            f"commit than the release")
    if unstamped:
        more = f" and {len(unstamped) - 3} more" if len(unstamped) > 3 else ""
        problems.append(f"{', '.join(unstamped[:3])}{more} {'is' if len(unstamped) == 1 else 'are'} not stamped "
                        f"{version} (assemblies of another release, or a local build)")
    expected, why = expected_assemblies(repo, sha)
    notes += why
    present = {PurePosixPath(n).stem for n in dlls.values()}
    missing = sorted(set(expected) - present)
    extra = sorted(present - set(expected))
    for m in missing:
        what = f"{m}.dll ({expected[m]} at {tag}) is not in the package"
        if verified:
            notes.append(f"{what}: that release did not ship it (its SHA256SUMS confirms the package), so it is not "
                         f"compared")
        else:
            problems.append(f"{what}: a truncated or wrong baseline would leave it uncompared (the package of the "
                            f"release folder, with its SHA256SUMS, would show whether that release shipped it)")
    for e in extra:
        notes.append(f"{e}.dll is in the package but not a project of {tag}'s tree: compared all the same")
    if not problems:
        notes.append(f"SDK baseline: {API_PACKAGE} {version}, {len(dlls)} assemblies, mod API {api}")
    return problems


# ---------------------------------------------------------------- the registries of the release before it


def export(repo, sha, dest, path):
    """DEST (emptied) gets PATH of SHA (git archive): a release's registries, as registrygen --baseline-dir reads them."""
    dest = Path(dest)
    if dest.exists():
        shutil.rmtree(dest)
    dest.mkdir(parents=True)
    a = subprocess.Popen(["git", "-C", str(repo), "archive", "--format=tar", sha, "--", path],
                         stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    x = subprocess.run(["tar", "-xf", "-", "-C", str(dest)], stdin=a.stdout, capture_output=True)
    a.stdout.close()
    err = a.stderr.read().decode(errors="replace").strip()
    a.stderr.close()
    if a.wait() != 0 or x.returncode != 0:
        raise apigate.Fail(f"cannot export {path} of {sha[:10]}: {err or x.stderr.decode(errors='replace').strip()}")


def registry(repo, commit, tag, sha, candidate, work):
    """The registry freeze check of CANDIDATE (the files of COMMIT: release.sh's export_tree) against the release's
    schema/registry (exported from SHA, the tag's commit, into WORK): the candidate's own registrygen --check
    --baseline-dir, never git describe or KILN_REGISTRY_BASELINE[_DIR]. Returns its output; refused when it fails."""
    base = Path(work) / f"registry-{tag}"
    export(repo, sha, base, "schema/registry")
    gen = Path(candidate) / "tools" / "registrygen" / "registrygen.py"
    if not gen.is_file():
        raise Refused([f"{commit[:10]} has no tools/registrygen/registrygen.py: its registries cannot be compared "
                       f"with {tag}'s"])
    env = {k: v for k, v in os.environ.items() if not k.startswith("KILN_REGISTRY_BASELINE")}
    r = subprocess.run([sys.executable, "-I", str(gen), "--root", str(candidate), "--check", "--baseline-dir", str(base)],
                       capture_output=True, text=True, env=env, cwd=str(work))
    out = (r.stdout + r.stderr).strip()
    if r.returncode != 0:
        raise Refused([f"the registries of {commit[:10]} fail against {tag} ({sha[:10]}) (registrygen, above)"],
                      [out] if out else [])
    return out


# ---------------------------------------------------------------- commands


def say(*lines, err=False):
    for line in lines:
        for part in str(line).splitlines() or [""]:
            print(f"release-guard: {part}", file=sys.stderr if err else sys.stdout, flush=True)


def cmd_applies(a):
    why = stable_reasons(a.repo, a.commit, a.version)
    print(("stable: " + "; ".join(why)) if why else
          f"legacy: {a.version} is 0.x and the API gate's 1.0 rule does not apply at {a.commit[:10]}")
    return 0


def _commit(a):
    sha = commit_of(a.repo, a.commit)
    if sha is None:
        raise apigate.Fail(f"not a commit in {a.repo}: {a.commit}")
    return sha


def cmd_predecessor(a):
    tag, sha, notes = predecessor(a.repo, _commit(a), a.version, a.previous)
    say(*notes)
    say(f"the release before {a.version}: {tag} ({sha})")
    return 0


def _tag(a):
    sha = commit_of(a.repo, a.previous) if release_of(a.previous) else None
    if sha is None:
        raise Refused([f"{a.previous!r} is not a release tag of {a.repo}"])
    return a.previous, sha


def cmd_sdk_baseline(a):
    tag, sha = _tag(a)
    copy, _, notes = sdk_baseline(a.repo, tag, sha, a.baseline, a.snapshot)
    say(*notes)
    say(f"SDK baseline: checked copy {copy}")
    return 0


def cmd_registry(a):
    tag, sha = _tag(a)
    Path(a.work).mkdir(parents=True, exist_ok=True)
    say(registry(a.repo, _commit(a), tag, sha, a.candidate, a.work))
    return 0


def cmd_check(a):
    work = Path(a.work)
    work.mkdir(parents=True, exist_ok=True)
    result = work / "result"
    result.unlink(missing_ok=True)
    commit = _commit(a)
    tag, sha, notes = predecessor(a.repo, commit, a.version, a.previous)
    say(*notes)
    say(f"the release before {a.version}: {tag} ({sha[:10]}): the API gate, the SDK and the registries compare with it")
    problems, copy = [], None
    try:
        copy, _, notes = sdk_baseline(a.repo, tag, sha, a.baseline, work / "api-baseline")
        say(*notes)
    except Refused as e:
        say(*e.notes)
        problems += e.problems
    try:
        say(registry(a.repo, commit, tag, sha, a.candidate, work))
        say(f"registries: {commit[:10]} held to {tag} ({sha[:10]})")
    except Refused as e:
        say(*e.notes)
        problems += e.problems
    if problems:
        raise Refused(problems)
    tmp = work / "result.tmp"
    tmp.write_text(f"previous={tag}\nprevious_commit={sha}\napi_baseline={copy}\n", encoding="utf-8")
    tmp.replace(result)
    say(f"passed: {tag} ({sha[:10]}), its SDK ({copy}) and its registries")
    return 0


def main(argv=None):
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = p.add_subparsers(dest="cmd", required=True)

    def command(name, fn, *args):
        s = sub.add_parser(name)
        s.add_argument("--repo", required=True)
        for arg in args:
            s.add_argument(f"--{arg}", required=arg not in ("previous", "baseline"))
        s.set_defaults(fn=fn)

    command("applies", cmd_applies, "commit", "version")
    command("predecessor", cmd_predecessor, "commit", "version", "previous")
    command("sdk-baseline", cmd_sdk_baseline, "previous", "baseline", "snapshot")
    command("registry", cmd_registry, "commit", "previous", "candidate", "work")
    command("check", cmd_check, "commit", "version", "previous", "baseline", "candidate", "work")
    a = p.parse_args(argv)
    if a.cmd in ("sdk-baseline", "registry") and not a.previous:
        p.error(f"{a.cmd} needs --previous TAG")
    try:
        return a.fn(a)
    except Refused as e:
        say(*e.notes, err=True)
        say(f"REFUSED ({len(e.problems)}):", err=True)
        for problem in e.problems:
            say(f"  - {problem}", err=True)
        return 1
    except (apigate.Fail, apihistory.HistoryError, OSError, ValueError) as e:
        say(f"error: {e}", err=True)
        return 2


if __name__ == "__main__":
    sys.exit(main())
