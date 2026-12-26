#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""What a stable release needs before release.sh builds it (its preflight; docs/kiln/launcher/releasing.md, "A stable
release and the release before it"). A stable release is one that ships the stable mod API (the API gate's 1.0 rule
applies to its commit: lib/apigate.py rule_for) or has a 1.x (or later) version. Its full build (not --worktree, --beta
or --launcher-only) is compared with the release right before it, and that comparison must really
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
      mod API (Kiln.Mods.ApiVersion) and build stamp, and the reference assemblies the tag's tree builds (Kiln.Api,
      managed/Kiln.Testing, managed/Kiln.Game, managed/services/*: pack.sh's list) all present. A checksum in the release
      folder is additional evidence. It never excuses an incomplete set of assemblies.
  release_guard.py registry --repo R --commit SHA --previous TAG --candidate DIR --work DIR
      the registry freeze check of the candidate's own contents against the release's: DIR is the export of SHA
      (release.sh's export_tree), the tag's schema/registry is exported (git archive) into the work folder, then the
      candidate's own tools/registrygen/registrygen.py --root <candidate> --check --baseline-dir <tag's export>: the
      tag's resolved commit, never git describe or KILN_REGISTRY_BASELINE[_DIR].
  release_guard.py check [--origin] [--releases DIR] --repo R --commit SHA --version V [--previous TAG] [--baseline PATH] --candidate DIR --work DIR
      release.sh requires --origin to confirm the fetched tag. Offline diagnostics use local tags.
      --releases names the parent of release folders with evidence of launcher-only quick fixes.
      On success WORK/result holds previous=, previous_commit=, api_baseline= (the copy) and any additional source
      comparisons for release.sh.
Exit codes: 0 passed, 1 refused (each reason printed), 2 bad arguments or an unreadable repository.
Tests: python3 -I tools/release/test_release_guard.py"""
import argparse
from datetime import datetime, timezone
import io
import json
import os
from pathlib import Path, PurePosixPath
import re
import shutil
import stat
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
import zipfile
import zlib

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import apigate  # noqa: E402  (tree, rule_for, api_state: the API gate's reading of a commit and its 1.0 rule)
import apihistory  # noqa: E402  (release_tags, release_key, TAG_RE: the release tags and their order)
import beta_guard  # noqa: E402
import feed  # noqa: E402
import resume  # noqa: E402
from release import sha256_file  # noqa: E402  (the hash of release.py sums, which writes SHA256SUMS)

API_PACKAGE = "Kiln.Api"
# managed/Kiln.Sdk/packages/Kiln.Api.Ref.csproj: these are staged but never packed
NOT_PACKED = {"Kiln.Host", "Kiln.Sdk.Tasks"}
# pack.sh: what it builds into the package besides Kiln.Api (the projects of the release's own tree)
PACKED_PROJECTS = {"managed/Kiln.Testing", "managed/Kiln.Game"}
CHECKSUMS = "SHA256SUMS"


class Refused(Exception):
    """The release cannot go on: every reason is in .problems."""
    def __init__(self, problems, notes=()):
        super().__init__("; ".join(problems))
        self.problems, self.notes = list(problems), list(notes)


def commit_of(repo, rev):
    try:
        return apigate.git(str(repo), "rev-parse", "--verify", "--quiet", "--end-of-options", f"{rev}^{{commit}}").strip()
    except apigate.Fail:
        return None


def ancestor(repo, old, new):
    return subprocess.run(["git", "-C", str(repo), "merge-base", "--is-ancestor", old, new],
                          capture_output=True).returncode == 0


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


def origin_releases(repo, remote="origin"):
    """A successful fetch leaves local-only and deleted tags behind. Use origin's advertised tag objects."""
    r = subprocess.run(["git", "-C", str(repo), "ls-remote", "--refs", "--tags", remote, "v*"], capture_output=True)
    if r.returncode:
        raise Refused([f"cannot confirm the release tags of {remote}"])
    advertised = {}
    for line in r.stdout.decode().splitlines():
        oid, ref = line.split("\t")
        tag = ref.removeprefix("refs/tags/")
        if release_of(tag):
            advertised[tag] = oid
    return advertised


def release_commit(repo, tag, advertised):
    ref = f"refs/tags/{tag}"
    if advertised is not None:
        if apigate.git(str(repo), "rev-parse", "--verify", ref).strip() != advertised[tag]:
            raise Refused([f"the fetched tag {tag} disagrees with origin"])
        ref = advertised[tag]  # peel the verified object, even for annotated tags
    sha = commit_of(repo, ref)
    if sha is None:
        raise Refused([f"the release tag {tag} does not name a commit"])
    return sha


def predecessors(repo, commit, version, described=None, *, origin=False, releases=None, remote="origin"):
    """Newest first, through the last full release. A quick fix still shipped its runtime and registries."""
    key = apihistory.release_key(version)
    notes, problems = [], []
    advertised = origin_releases(repo, remote) if origin else None
    tags = apihistory.release_tags(str(repo))
    if advertised is not None:
        # Discovering a newer tag between fetch and this query must not fall back to an older one.
        missing = advertised.keys() - {tag for tag, _ in tags}
        if missing:
            raise Refused([f"release tags missing after fetch: {sorted(missing)}"])
        tags = [(tag, release) for tag, release in tags if tag in advertised]
    older = [t for t, r in tags if apihistory.release_key(r) < key]
    patch_bases = [t for t in reversed(older) if "-" not in t and apihistory.release_key(t[1:])[0][:2] == key[0][:2]]
    for tag, release in reversed(tags):
        other = apihistory.release_key(release)
        if other < key:
            break
        sha = release_commit(repo, tag, advertised)
        if release == version and sha == commit:
            continue  # a rebuild still needs an independent, earlier release
        # publishing with --no-dev-channel: a stable hotfix can follow the last stable release
        # while a newer dev line is out. Never use this to rebuild an old commit or roll back dev.
        if (key[1] and not other[1] and patch_bases
                and not ancestor(repo, sha, commit) and not ancestor(repo, commit, sha)):
            # Multiple patches can follow the fork. Require a shared stable release on this line.
            bases = (release_commit(repo, t, advertised) for t in patch_bases)
            if any(ancestor(repo, base, commit) and ancestor(repo, base, sha) for base in bases):
                notes.append(f"stable hotfix while {tag} is on a separate dev branch (publish with --no-dev-channel)")
                continue
        problems.append(f"release {tag} is not older than {version}: refusing a rollback")
        break
    if described and not origin:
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
    candidate = apigate.tree(str(repo), commit, False)
    ledgers = [candidate]
    selected = []
    following = version
    for tag in reversed(older):
        sha = release_commit(repo, tag, advertised)
        selected.append((tag, sha))
        previous = apigate.tree(str(repo), sha, False)
        problems.extend(release_problems(repo, commit, following, tag, previous))
        if not launcher_only(releases, tag, sha):
            break
        ledgers.append(previous)
        # Only the transition to 1.0.0 can use a 0.x API. The cut itself might be runtime-only.
        following = tag[1:]
        notes.append(f"{tag} shipped the launcher and runtime only: keeping its source checks and looking back for the SDK")
    else:
        problems.append("no earlier full release with an SDK")
    tag = selected[0][0]
    if described and described != tag and not problems:
        notes.append(f"git describe found {described}; the release right before {version} is {tag}: compared with {tag}")
    if key[0][0] >= 1 and (apigate.api_state(candidate)[2] or ()) < apigate.FREEZE:
        problems.append(f"{version} requires a stable mod API in {apigate.MODS_CS} at {commit[:10]}")
    # A quick fix's own ledger can still name the last full SDK after a revert in the candidate.
    # Check each release we passed over, even when the new tree no longer has a ledger.
    known = {t[1:] for t, _ in selected}
    full = selected[-1][0]
    for tree in ledgers:
        ledger = apihistory.read_ledger(tree)
        if not ledger:
            continue
        rows, errors = ledger
        if errors:
            problems.append(f"{apihistory.LEDGER} at {tree.label}: {errors[0]}")
            break
        history = {apihistory.bare(row[3]) for row in rows} - known
        if tree is candidate:
            history.discard(version)  # This candidate may already be promoted.
        last = max(history, key=apihistory.release_key, default=None)
        if last and apihistory.release_key(last) > apihistory.release_key(full[1:]):
            problems.append(f"{apihistory.LEDGER} at {tree.label} records {last} after {full}: missing release tag")
            break
    if problems:
        raise Refused(problems, notes)
    return selected, notes


def release_problems(repo, commit, version, tag, t):
    problems = []
    sha = t.rev
    if sha == commit:
        problems.append(f"the release tag {tag} names the candidate {commit[:10]} itself: the release before it must "
                        f"be another commit")
    elif not ancestor(repo, sha, commit):
        problems.append(f"the release right before {version} is {tag} ({sha[:10]}), and {commit[:10]} does not build on "
                        f"it (not in its history: a release made from another branch, history reset or reverted past "
                        f"it): merge it first, so its API, SDK and registries are what this release is compared with")
    has, text, v = apigate.api_state(t)
    if v is None:
        problems.append(f"the API gate cannot use {tag}: {apigate.unreadable(t, has, text)}")
    elif apihistory.release_key(tag[1:])[0][0] >= 1 and v < apigate.FREEZE:
        problems.append(f"{tag} has a pre-freeze mod API {text}")
    elif apihistory.release_key(version)[0] > (1, 0, 0) and v < apigate.FREEZE:
        problems.append(f"{version} is after the 1.0.0 cutover: missing stable release history after {tag}")
    if (t.read("VERSION") or "").strip().split("-")[0] != tag[1:].split("-")[0]:
        problems.append(f"VERSION at {sha[:10]} does not match release tag {tag}")
    if "schema/registry/ids.lock.json" not in t.files():
        problems.append(f"the registry check cannot use {tag}: it has no schema/registry/ids.lock.json")
    return problems


def predecessor(repo, commit, version, described=None, *, origin=False):
    """The immediate predecessor for local diagnostics, without release-folder evidence."""
    selected, notes = predecessors(repo, commit, version, described, origin=origin)
    return (*selected[0], notes)


# ---------------------------------------------------------------- the SDK of the release before it


def expected_assemblies(t):
    """The projects pack.sh builds, with the API gate's interpretation of the release's MSBuild properties."""
    names = {API_PACKAGE: "managed/Kiln.Api"}
    for project in apigate.csprojs(t):
        folder = apigate.project(project)
        if folder not in PACKED_PROJECTS and str(PurePosixPath(folder).parent) != "managed/services":
            continue
        assemblies = apigate.assemblies(t, folder, [project], stable=True)
        if not assemblies:
            raise Refused([f"{project}: cannot establish AssemblyName for the release"])
        name, = assemblies
        if name not in NOT_PACKED:
            names[name] = folder
    return names


def metadata(pkg, dlls):
    """Inspect the selected entries with .NET's PEReader. Never load or execute a reference assembly."""
    with tempfile.TemporaryDirectory() as tmp:
        for base, rel in dlls.items():
            (Path(tmp) / base).write_bytes(pkg.read(rel))
        reader = Path(__file__).with_name("ReferenceMetadata.cs")
        result = subprocess.run(["dotnet", "run", "--file", str(reader), "--", tmp], cwd=tmp, capture_output=True,
                                text=True, env=dict(os.environ, DOTNET_NOLOGO="1", DOTNET_CLI_TELEMETRY_OPTOUT="1",
                                                    DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="1"))
        if result.returncode:
            raise Refused([f"cannot read SDK assembly metadata (.NET SDK 10 required): {result.stdout}{result.stderr}"])
        return json.loads((Path(tmp) / "metadata.json").read_text())


def matches_build(repo, sha, version, fields, sdk_stamps=()):
    """Directory.Build.targets records the UTC commit time and abbreviated object ID. A release may reuse
    an older SDK on --resume, but only when the SDK's inputs (and all earlier stages' inputs) agree."""
    match = re.fullmatch(re.escape(version) + r"\+(\d{8})\.([0-9a-f]{7,40})", fields.get("Kiln.Build") or "")
    if not match:
        return False
    day, short = match.groups()
    built = sha if sha.startswith(short) else commit_of(repo, short)
    if not built or not built.startswith(short) or any(not built.startswith(s) for s in sdk_stamps):
        return False
    if built != sha:
        # resume.py compares trees even across branches. Require the release's explicit SDK stage
        # record in that case. A bare package still needs an ancestor.
        if not sdk_stamps and not ancestor(repo, built, sha):
            return False
        paths = resume.changed(str(repo), built, sha)
        if paths is None or any(resume.invalidates(p, "sdk") for p in paths):
            return False
    epoch = int(apigate.git(str(repo), "show", "-s", "--format=%ct", built))
    date = datetime.fromtimestamp(epoch, timezone.utc)
    return day == date.strftime("%Y%m%d") and fields.get("Kiln.BuildCreated") == date.strftime("%Y-%m-%dT%H:%M:%SZ")


def release_checksum(package, version, sha):
    """Check the one package named by the caller, including the copies made by feed.py and github-draft.sh."""
    folder = package.parent
    if folder.name == "sdk":
        root = folder.parent
    elif folder.match("sdk/feed/flatcontainer/*/*"):
        root = folder.parents[4]  # <root>/sdk/feed/flatcontainer/<id>/<version>
    else:
        root = folder  # GitHub assets have flat names and their own SHA256SUMS
    sums = root / CHECKSUMS
    manifest = "latest.json" if root == folder else "updates/github/latest.json"
    if root.name.startswith(f"kiln-{version}-beta."):
        raise Refused([f"{root} is a beta folder, not the release of {version}"])
    if not sums.exists() and not sums.is_symlink():
        if (root != folder or root.suffix == ".github") and (
                root.name in (f"kiln-{version}", f"kiln-{version}.github") or (root / "README.txt").is_file()
                or (root / manifest).is_file()):
            raise Refused([f"release folder is missing {sums}"])
        # A flat download might itself be in a directory called sdk.
        if root == folder or not (folder / CHECKSUMS).is_file():
            return None, f"no {sums} to check it with", None
        root, sums, manifest = folder, folder / CHECKSUMS, "latest.json"
    # A user can download just the package and SHA256SUMS. In a general downloads
    # folder only a row for this package establishes that the checksums apply.
    partial = root == folder and folder.suffix != ".github" and not (folder / manifest).is_file()
    digest = listed_hash(sums, package.relative_to(root).as_posix(), optional=partial)
    if digest is None:
        return None, f"{sums} does not list {package.name}", None
    return digest, str(sums), check_release_identity(root, version, sha, manifest=manifest)


def listed_hash(sums, want, *, without_sdk=False, optional=False):
    hashes = []
    for line in sums.read_text(encoding="utf-8").splitlines():
        match = re.fullmatch(r"([0-9a-fA-F]{64}) [ *](.+)", line)
        if not match:
            if optional and not line.endswith(want):
                continue
            raise Refused([f"{sums} contains a malformed checksum"])
        name = match.group(2).removeprefix("./")
        if without_sdk and (name.startswith("sdk/") or name.lower().endswith(".nupkg")):
            raise Refused([f"{sums} lists SDK files for a launcher-only release"])
        if name == want:
            hashes.append(match.group(1).lower())
    if optional and not hashes:
        return None
    if len(hashes) != 1:
        raise Refused([f"{sums} must list {want} exactly once"])
    return hashes[0]


QUICK_NOTICE = ("Mod authors:\n  This quick fix ships the launcher and the runtime only: "
                "keep the SDK of the release before it\n")


def check_release_identity(root, version, sha, *, quick=False, manifest="updates/github/latest.json"):
    """Confirm retained metadata and return the reused SDK commit if release.sh recorded one."""
    manifest = root / manifest
    if manifest.exists() and beta_guard.read_manifest(manifest) != version:
        raise Refused([f"{manifest} does not name release {version}"])
    readme = root / "README.txt"
    if not quick and not readme.exists():
        return  # a package and SHA256SUMS alone are supported
    # Use the same local README reader as the release tooling.
    scripts = str(Path(__file__).resolve().parent.parent)
    if scripts not in sys.path:
        sys.path.insert(0, scripts)
    from nexus import built_from_commit
    text = readme.read_text(encoding="utf-8")
    built = built_from_commit(root)
    sums = root / CHECKSUMS
    if (not text.startswith(f"Kiln {version}\n") or "(a test build, not a release)" in text
            or not built or not sha.startswith(built) or (QUICK_NOTICE in text) != quick
            or not sums.is_file() or listed_hash(sums, "README.txt", without_sdk=quick) != sha256_file(readme)):
        raise Refused([f"cannot confirm release v{version} ({sha[:10]}) from {root}"])
    # release.sh groups the reused stages by build commit in the README's "from commit" line.
    reused = r"; its stages ([a-z, -]+) as built at ([0-9a-f]{7}), since none of their inputs changed"
    for stages, rev in re.findall(reused, text):
        if "sdk" in stages.split(", "):
            return rev


def launcher_only(releases, tag, sha):
    """Only a release.sh quick-fix notice bound to this release can explain a gap in SDK versions.
    Neither an unchanged API number nor the absence of a package is evidence."""
    if not releases:
        return False
    root = Path(releases) / f"kiln-{tag[1:]}"
    readme = root / "README.txt"
    if not readme.is_file() or QUICK_NOTICE not in readme.read_text(encoding="utf-8"):
        return False
    if (root / "sdk").exists():
        raise Refused([f"cannot confirm {tag} ({sha[:10]}) as a launcher-only release from {root}"])
    check_release_identity(root, tag[1:], sha, quick=True)
    return True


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
            except (zipfile.BadZipFile, OSError, EOFError, ValueError, RuntimeError, zlib.error) as e:
                self.close()
                raise Refused([f"KILN_API_BASELINE {path} is not a readable .nupkg (a zip): {e}"])
            if bad is not None:
                self.close()
                raise Refused([f"KILN_API_BASELINE {path} is damaged: {bad} fails its checksum"])
            self.sizes = {}
            for i in self.zip.infolist():
                if i.is_dir():
                    continue
                if i.filename in self.sizes:
                    self.close()
                    raise Refused([f"the package holds the same name twice: {i.filename}"])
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
    if snapshot.is_symlink():
        raise Refused(["the preflight snapshot must not be a symlink"])
    snapshot = snapshot.resolve()
    if src == snapshot or snapshot in src.parents or src in snapshot.parents:
        raise Refused(["KILN_API_BASELINE must be separate from the preflight snapshot"])
    if snapshot.exists():
        shutil.rmtree(snapshot)
    snapshot.mkdir(parents=True)
    copy = snapshot / (f"{API_PACKAGE}.{version}.nupkg" if src.is_file() else "unpacked")
    notes, problems = [], []
    verified = False
    sdk_stamps = set()
    try:
        if src.is_file():
            shutil.copyfile(src, copy)
            # A link into or out of sdk/ must not discard either release folder's evidence.
            for package in dict.fromkeys((Path(baseline).absolute(), src)):
                want, where, stamp = release_checksum(package, version, sha)
                if want is None:
                    continue
                if sha256_file(copy) != want:
                    problems.append(f"KILN_API_BASELINE {package} is not the package {where} lists (SHA-256 differs): "
                                    f"replaced, damaged or from another build")
                    break
                verified = True
                if stamp:
                    sdk_stamps.add(stamp)
                notes.append(f"SDK baseline: the bytes {where} lists for {package}")
            if not verified and not problems:
                notes.append(f"SDK baseline: {where}; checked against {tag}'s tree alone")
        else:
            _copy_tree(src, copy)
        pkg = Package(copy)
        try:
            problems += _package_problems(repo, tag, sha, version, pkg, notes, sdk_stamps)
        finally:
            pkg.close()
        if problems:
            raise Refused(problems, notes)
    except Exception:
        shutil.rmtree(snapshot)  # nothing refused is left where pack.sh could be pointed at it
        raise
    return copy, verified, notes


def _package_problems(repo, tag, sha, version, pkg, notes, sdk_stamps):
    problems = []
    names = list(pkg.sizes)
    folded = {}
    for n in names:
        folded.setdefault(n.casefold(), []).append(n)
        p = PurePosixPath(n)
        if p.is_absolute() or ".." in p.parts or "\\" in n or n != str(p) or "\n" in n or "\r" in n:
            problems.append(f"the package holds an unsafe name: {n}")
    dupes = sorted(v[0] for v in folded.values() if len(v) > 1)
    if dupes:
        problems.append(f"the package holds the same name twice (differing in case): {dupes}")
    nuspecs = [n for n in names if "/" not in n and n.lower().endswith(".nuspec")]
    if len(nuspecs) != 1:
        return problems + [f"the package must hold one .nuspec at its top, found {nuspecs or 'none'}"]
    try:
        source = pkg.path
        if pkg.zip is None:
            # Adapt the extracted nuspec to the feed reader without re-zipping the assemblies.
            source = io.BytesIO()
            with zipfile.ZipFile(source, "w") as z:
                z.writestr(nuspecs[0], pkg.read(nuspecs[0]))
        pid, pver, _, spec, _ = feed.read_nupkg(source)
        # The feed reader accepts the last occurrence. A baseline needs one unambiguous identity.
        root = ET.fromstring(spec)
        if len(root.findall("{*}metadata")) != 1 or any(
                len(root.findall("{*}metadata/{*}" + key)) != 1 for key in ("id", "version")):
            return problems + ["expected one nuspec metadata section with a unique id and version"]
    except (ET.ParseError, feed.Fail) as e:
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
    framework = apigate.msbuild_property(t.read("managed/Directory.Build.props") or "", "TargetFramework")
    if api_dll and framework and api_dll != f"lib/{framework}/{API_PACKAGE}.dll":
        problems.append(f"{api_dll}: expected lib/{framework}/{API_PACKAGE}.dll at {tag}")
    _, api, parsed = apigate.api_state(t)
    if parsed is None:
        problems.append(f"cannot read the mod API at {tag}")
    readable = {}
    for base, n in sorted(dlls.items()):
        if not pkg.sizes[n]:
            problems.append(f"{n} is empty (a truncated package)")
        else:
            readable[base] = n
    rows = metadata(pkg, readable) if readable else {}
    unstamped = []
    for base, n in readable.items():
        fields = rows[base]
        if fields.get("Name") != PurePosixPath(base).stem:
            problems.append(f"{n}: invalid assembly or wrong name ({fields.get('Error') or fields.get('Name')})")
            continue
        if (fields.get("InformationalVersion") or "").split("+")[0] != version or \
                fields.get("Version") != version.split("-")[0] + ".0":
            unstamped.append(n)
        if n == api_dll:
            if fields.get("ApiVersion") != api:
                problems.append(f"{n} does not hold {tag}'s mod API {api} (Kiln.Mods.ApiVersion)")
            if not matches_build(repo, sha, version, fields, sdk_stamps):
                problems.append(f"{n}: Kiln.Build and Kiln.BuildCreated do not match {tag} ({sha[:10]})")
    if unstamped:
        more = f" and {len(unstamped) - 3} more" if len(unstamped) > 3 else ""
        problems.append(f"{', '.join(unstamped[:3])}{more} {'is' if len(unstamped) == 1 else 'are'} not stamped "
                        f"{version} (assemblies of another release, or a local build)")
    expected = expected_assemblies(t)
    present = {PurePosixPath(n).stem for n in dlls.values()}
    missing = sorted(set(expected) - present)
    extra = sorted(present - set(expected))
    for m in missing:
        what = f"{m}.dll ({expected[m]} at {tag}) is not in the package"
        problems.append(f"{what}: a truncated or wrong baseline would leave it uncompared")
    for e in extra:
        if e in NOT_PACKED:
            problems.append(f"{e}.dll is excluded from the Kiln.Api package")
        else:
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
    sha = commit_of(a.repo, f"refs/tags/{a.previous}") if release_of(a.previous) else None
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
    selected, notes = predecessors(a.repo, commit, a.version, a.previous, origin=a.origin, releases=a.releases, remote=a.remote)
    say(*notes)
    tag, sha = selected[-1]
    say(f"the previous full release before {a.version}: {tag} ({sha[:10]}): the API gate, the SDK and the registries compare with it")
    problems, copy = [], None
    try:
        copy, _, notes = sdk_baseline(a.repo, tag, sha, a.baseline, work / "api-baseline")
        say(*notes)
    except Refused as e:
        say(*e.notes)
        problems += e.problems
    for prior, revision in selected:
        try:
            say(registry(a.repo, commit, prior, revision, a.candidate, work))
            say(f"registries: {commit[:10]} held to {prior} ({revision[:10]})")
        except Refused as e:
            say(*e.notes)
            problems += e.problems
    if problems:
        raise Refused(problems)
    tmp = work / "result.tmp"
    previous, previous_commit = selected[0]
    also = "".join(f"also_compare={t} {rev}\n" for t, rev in selected[1:])
    tmp.write_text(f"previous={previous}\nprevious_commit={previous_commit}\napi_baseline={copy}\n{also}", encoding="utf-8")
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
        if name == "check":
            s.add_argument("--releases", help="parent of retained release folders")
            s.add_argument("--remote", default="origin", help="remote confirming the tags with --origin")
            s.add_argument("--origin", action="store_true", help="require origin to confirm the release (release.sh)")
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
