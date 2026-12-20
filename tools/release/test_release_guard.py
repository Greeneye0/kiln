#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""A stable release's preflight (tools/release/lib/release_guard.py, release.sh; releasing.md "A stable release and the
release before it"): the release right before it, its SDK (KILN_API_BASELINE) and its registries. Scratch git
repositories, Kiln.Api packages with tiny compiled fixtures (.NET SDK 10) and a stand-in registrygen. release.sh runs here
only with --preflight-only, from a copy of tools/release inside a scratch repository whose origin is a local bare
repository. No Kiln build, signing, publication or network access.
    python3 -I tools/release/test_release_guard.py"""
import contextlib
from functools import lru_cache
import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest
import warnings
import zipfile

HERE = Path(__file__).resolve().parent


def _load(name, rel):
    spec = importlib.util.spec_from_file_location(name, HERE / rel)
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


rg = _load("kiln_release_guard_under_test", "lib/release_guard.py")
resume = _load("kiln_resume_for_guard", "lib/resume.py")
ag = rg.apigate

GIT_ENV = {"GIT_AUTHOR_DATE": "2026-01-01T00:00:00Z", "GIT_COMMITTER_DATE": "2026-01-01T00:00:00Z",
           "GIT_CONFIG_GLOBAL": os.devnull, "GIT_CONFIG_NOSYSTEM": "1", "GIT_AUTHOR_NAME": "t",
           "GIT_AUTHOR_EMAIL": "t@example.invalid", "GIT_COMMITTER_NAME": "t", "GIT_COMMITTER_EMAIL": "t@example.invalid"}
API = "managed/Kiln.Api"
LOCK = "schema/registry/ids.lock.json"
# the projects a release packs besides Kiln.Api (one with its own AssemblyName), and what lands in kiln/lib/
PROJECTS = {"managed/services/Kiln.Alpha/Kiln.Alpha.csproj": "<Project />\n",
            "managed/services/Kiln.Beta/Kiln.Beta.csproj":
                "<Project><PropertyGroup><AssemblyName>Kiln.Gamma</AssemblyName></PropertyGroup></Project>\n",
            "managed/services/Kiln.Alpha/tests/Kiln.Alpha.Tests.csproj": "<Project />\n",  # not packed (deeper)
            "managed/Kiln.Testing/Kiln.Testing.csproj": "<Project />\n",
            "managed/Kiln.Game/Kiln.Game.csproj": "<Project />\n",
            "managed/Kiln.Host/Kiln.Host.csproj": "<Project />\n"}  # not packed
PACKED = ("Kiln.Alpha", "Kiln.Gamma", "Kiln.Testing", "Kiln.Game")
FIRST_IDS = {"items": 1, "items.name": 2}

# A stand-in for the candidate's tools/registrygen/registrygen.py (run with python3 -I from the candidate's export):
# refuses a published id that changed or went, and records what it was given (in its working folder, the guard's).
STUB_REGISTRYGEN = r'''
import argparse, json, os, sys
from pathlib import Path
ap = argparse.ArgumentParser()
ap.add_argument("--root", required=True)
ap.add_argument("--check", action="store_true")
ap.add_argument("--baseline-dir", required=True)
a = ap.parse_args()
root, base = Path(a.root), Path(a.baseline_dir)
lock = json.loads((root / "schema/registry/ids.lock.json").read_text())
old = json.loads((base / "schema/registry/ids.lock.json").read_text())
Path("registrygen-call.json").write_text(json.dumps({
    "argv": sys.argv[1:], "check": a.check, "version": (root / "VERSION").read_text().strip(), "ids": lock["ids"],
    "baseline": old["ids"], "baseline_files": sorted(str(p.relative_to(base)) for p in base.rglob("*") if p.is_file()),
    "env": sorted(k for k in os.environ if k.startswith("KILN_REGISTRY"))}))
gone = sorted(k for k, v in old["ids"].items() if lock["ids"].get(k) != v)
if gone:
    print("registrygen: baseline: published ids changed or removed: " + ", ".join(gone), file=sys.stderr)
    sys.exit(1)
print(f"registrygen: {len(lock['ids'])} ids, outputs current, held to {base}")
'''

NUSPEC = ('\ufeff<?xml version="1.0" encoding="utf-8"?>\n<package xmlns="http://schemas.microsoft.com/packaging/2011/10/'
          'nuspec.xsd">\n  <metadata>\n    <id>{id}</id>\n    <version>{version}</version>\n  </metadata>\n</package>\n')


def api_files(api):
    """A complete API record at mod API API, as the API gate reads it (the final 0.x API recorded from 1.0 on)."""
    cut = None if api.startswith("0.") else "0.2.69"
    props = api[:-2] if api.endswith(".0") and api.count(".") == 2 else api
    cs = "null" if cut is None else '"%s"' % cut
    rs = "None" if cut is None else 'Some("%s")' % cut
    return {f"{API}/Mods.cs": '    public const string ApiVersion = "%s";\n' % api,
            f"{API}/PublicAPI.Shipped.txt": '#nullable enable\nconst Kiln.Mods.ApiVersion = "%s" -> string!\n' % api,
            f"{API}/PublicAPI.Unshipped.txt": "#nullable enable\n",
            f"{API}/Kiln.Api.csproj": "<Project />\n",
            ag.VERSION_PROPS: "<Project><PropertyGroup><KilnModApiVersion>%s</KilnModApiVersion>"
                              "</PropertyGroup></Project>\n" % props,
            ag.PROFILE_RS: 'pub const KILN_API: &str = "%s";\n' % api,
            "managed/Kiln.Host/ApiRequirement.cs": "public const string? FinalZeroApi = %s;\n" % cs,
            "crates/kiln-manage/src/semver.rs": "pub const FINAL_ZERO_API: Option<&str> = %s;\n" % rs,
            "schema/fixtures/semver/api-requirement.json": json.dumps({"finalZeroApi": cut}) + "\n"}


def tree(working, api, ids=FIRST_IDS):
    """A Kiln tree: VERSION (the working version), the API record, the packed projects, a registry lock and the
    stand-in registrygen."""
    return {"VERSION": working + "\n", **api_files(api), **PROJECTS, LOCK: json.dumps({"ids": ids}) + "\n",
            "managed/Directory.Build.props": "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework>"
                                             "</PropertyGroup></Project>",
            "tools/registrygen/registrygen.py": STUB_REGISTRYGEN}


@lru_cache(None)
def dll(version, api=None, *, name="Kiln.Alpha", revision=None, mz=True):
    """Tiny real managed fixtures. Use the installed SDK compiler and reference pack directly, no restore."""
    if not mz:
        return b"ZM"
    root = Path(shutil.which("dotnet")).resolve().parent
    compiler = max((root / "sdk").glob("10.*/Roslyn/bincore/csc.dll"))
    runtime = max((root / "packs/Microsoft.NETCore.App.Ref").glob("10.*/ref/net10.0/System.Runtime.dll"))
    with tempfile.TemporaryDirectory() as tmp:
        output = Path(tmp) / (name + ".dll")
        src = Path(tmp) / "Fixture.cs"
        code = f'using System.Reflection; [assembly: AssemblyInformationalVersion("{version}")]\n'
        code += f'[assembly: AssemblyVersion("{version.split("-")[0].split("+")[0]}.0")]\n'
        if revision:
            code += f'[assembly: AssemblyMetadata("Kiln.Build", "{version}+20260101.{revision[:7]}")]\n'
            code += '[assembly: AssemblyMetadata("Kiln.BuildCreated", "2026-01-01T00:00:00Z")]\n'
        if api:
            code += f'namespace Kiln {{ public class Mods {{ public const string ApiVersion = "{api}"; }} }}'
        src.write_text(code)
        subprocess.run(["dotnet", str(compiler), "-noconfig", "-nostdlib", "-nologo", "-deterministic",
                        "-target:library", f"-out:{output}", f"-r:{runtime}", str(src)], check=True, cwd=tmp)
        return output.read_bytes()


def package_entries(version, api, *, revision=None, pid="Kiln.Api", names=PACKED):
    entries = {"[Content_Types].xml": b"<Types/>", "_rels/.rels": b"<Relationships/>",
               "Kiln.Api.nuspec": NUSPEC.format(id=pid, version=version).encode("utf-8"),
               "lib/net10.0/Kiln.Api.dll": dll(version, api, name="Kiln.Api", revision=revision), "lib/net10.0/Kiln.Api.xml": b"<doc/>",
               "kiln/lib/Kiln.Services.props": b"<Project/>"}
    for n in names:
        entries[f"kiln/lib/{n}.dll"] = dll(version, name=n)
        entries[f"kiln/lib/{n}.xml"] = b"<doc/>"
    return entries


def write_nupkg(path, entries, compression=zipfile.ZIP_DEFLATED):
    """The same entries give the same bytes (fixed times)."""
    path.parent.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(path, "w") as z:
        for n, data in entries.items():
            if data is not None:
                z.writestr(zipfile.ZipInfo(n, date_time=(1980, 1, 1, 0, 0, 0)), data, compress_type=compression)
    return path


def write_folder(path, entries):
    for n, data in entries.items():
        if data is None:
            continue
        p = path / n
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_bytes(data)
    return path


def release_folder(root, version, entries):
    """<root>/sdk/Kiln.Api.<version>.nupkg with <root>/SHA256SUMS listing it, as release.sh leaves a release."""
    pkg = write_nupkg(root / "sdk" / f"Kiln.Api.{version}.nupkg", entries)
    sha = hashlib.sha256(pkg.read_bytes()).hexdigest()
    (root / "SHA256SUMS").write_text(f"{'0' * 64}  README.txt\n{sha}  sdk/{pkg.name}\n")
    return pkg


def feed_copy(package):
    """Use the release's feed writer for the second copy of the same package."""
    feed = package.parent / "feed"
    code, out = quiet(rg.feed.main, "build", "--out", str(feed), "--base-url", "https://example.invalid/",
                      str(package))
    if code:
        raise AssertionError(out)
    copy, = feed.rglob("*.nupkg")
    root = package.parent.parent
    with (root / "SHA256SUMS").open("a") as sums:
        sums.write(f"{rg.sha256_file(copy)}  {copy.relative_to(root)}\n")
    return copy


class Repo:
    def __init__(self, root):
        self.root = root
        root.mkdir(parents=True, exist_ok=True)
        self.git("init", "-q", "-b", "main")

    def git(self, *args, check=True):
        r = subprocess.run(["git", "-C", str(self.root), *args], capture_output=True, text=True,
                           env={**os.environ, **GIT_ENV})
        if check and r.returncode:
            raise AssertionError(f"git {args}: {r.stderr}")
        return r.stdout.strip()

    def put(self, files):
        for rel, text in files.items():
            p = self.root / rel
            if text is None:
                if p.exists():
                    p.unlink()
                continue
            p.parent.mkdir(parents=True, exist_ok=True)
            p.write_text(text, encoding="utf-8")

    def commit(self, files, tag=None):
        self.put(files)
        self.git("add", "-A")
        self.git("commit", "-q", "--allow-empty", "-m", "c")
        if tag:
            self.git("tag", tag)
        return self.git("rev-parse", "HEAD")


def quiet(fn, *args):
    out, err = io.StringIO(), io.StringIO()
    with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
        code = fn(list(args))
    return code, out.getvalue() + err.getvalue()


class Base(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory(prefix="rg-test-")
        self.addCleanup(tmp.cleanup)
        self.tmp = Path(os.path.realpath(tmp.name))  # release.sh resolves its paths
        self.r = Repo(self.tmp / "repo")
        self.work = self.tmp / "work"

    def export(self, rev):
        """The files of REV in a folder, as release.sh's export_tree gives them (git archive)."""
        dest = self.tmp / "exports" / self.r.git("rev-parse", rev)
        if not dest.exists():
            dest.mkdir(parents=True)
            a = subprocess.Popen(["git", "-C", str(self.r.root), "archive", "--format=tar", rev], stdout=subprocess.PIPE)
            subprocess.run(["tar", "-xf", "-", "-C", str(dest)], stdin=a.stdout, check=True)
            a.stdout.close()
            self.assertEqual(a.wait(), 0)
        return dest

    def history(self):
        """Two 0.x releases (the last one at mod API 0.2.69), a beta of the next, then the 1.0.0 candidate."""
        self.r.commit(tree("0.2.0-dev", "0.2.68"), tag="v0.2.0-dev.1")
        self.r.commit(tree("0.2.0-dev", "0.2.69"), tag="v0.2.0-dev.2")
        self.r.commit(tree("1.0.0-dev", "1.0.0"), tag="v1.0.0-beta.1")
        self.r.git("tag", "v1-freeze")      # another v* name, no release
        self.r.git("tag", "updates-beta")
        return self.r.commit(tree("1.0.0-dev", "1.0.0", {**FIRST_IDS, "items.icon": 3}))


# ---------------------------------------------------------------- does it apply


class Applies(Base):
    def test_a_0x_release_of_a_0x_api_keeps_the_0x_rules(self):
        head = self.r.commit(tree("0.2.0-dev", "0.2.70"))
        self.assertEqual(rg.stable_reasons(self.r.root, head, "0.2.0-dev.3"), [])
        code, out = quiet(rg.main, "applies", "--repo", str(self.r.root), "--commit", head, "--version", "0.2.0-dev.3")
        self.assertEqual(code, 0, out)
        self.assertTrue(out.startswith("legacy: "), out)

    def test_a_1x_version_is_a_stable_release_even_with_a_0x_api(self):
        head = self.r.commit(tree("1.0.0-dev", "0.2.70"))
        why = rg.stable_reasons(self.r.root, head, "1.0.0")
        self.assertEqual(len(why), 1, why)
        self.assertIn("1.0.0 is 1.x or later", why[0])

    def test_the_stable_api_in_a_0x_dev_release_is_a_stable_release(self):
        head = self.r.commit(tree("0.2.0-dev", "1.0.0"))
        why = rg.stable_reasons(self.r.root, head, "0.2.0-dev.40")
        self.assertEqual(len(why), 1, why)
        self.assertIn("1.0 rule applies", why[0])
        self.assertIn("mod API 1.0.0", why[0])
        code, out = quiet(rg.main, "applies", "--repo", str(self.r.root), "--commit", head, "--version", "0.2.0-dev.40")
        self.assertTrue(out.startswith("stable: "), out)

    def test_an_unreadable_mod_api_is_held_to_the_stable_rule(self):
        files = tree("0.2.0-dev", "0.2.70")
        files[f"{API}/Mods.cs"] = "// no version here\n"
        head = self.r.commit(files)
        self.assertTrue(rg.stable_reasons(self.r.root, head, "0.2.0-dev.3"))

    def test_a_commit_that_does_not_exist_is_an_error(self):
        self.r.commit(tree("0.2.0-dev", "0.2.70"))
        code, out = quiet(rg.main, "applies", "--repo", str(self.r.root), "--commit", "0" * 40, "--version", "1.0.0")
        self.assertEqual(code, 2, out)


# ---------------------------------------------------------------- the release before it


class Predecessor(Base):
    def test_the_first_stable_release_starts_at_the_last_0x_release(self):
        head = self.history()
        tag, sha, notes = rg.predecessor(self.r.root, head, "1.0.0", "v0.2.0-dev.2")
        self.assertEqual(tag, "v0.2.0-dev.2")  # not the beta, not v1-freeze
        self.assertEqual(sha, self.r.git("rev-parse", "v0.2.0-dev.2^{commit}"))
        self.assertEqual(notes, [])

    def test_beta_tags_are_never_the_release_before(self):
        self.r.commit(tree("0.2.0-dev", "0.2.69"), tag="v0.2.0-dev.2")
        self.r.commit(tree("0.2.0-dev", "0.2.69"), tag="v0.2.0-dev.3-beta.1")
        self.r.commit(tree("1.0.0-dev", "1.0.0"), tag="v1.0.0-beta.2")
        head = self.r.commit(tree("1.0.0-dev", "1.0.0"))
        self.assertEqual(rg.predecessor(self.r.root, head, "1.0.0")[0], "v0.2.0-dev.2")

    def test_stable_and_dev_releases_take_semver_order(self):
        self.r.commit(tree("0.2.0-dev", "0.2.69"), tag="v0.2.0-dev.9")
        self.r.commit(tree("1.0.0-dev", "1.0.0"), tag="v1.0.0")
        self.r.commit(tree("1.0.1-dev", "1.0.0"), tag="v1.0.1")
        self.r.commit(tree("1.1.0-dev", "1.1.0"), tag="v1.1.0-dev.2")
        self.r.commit(tree("1.1.0-dev", "1.1.0"), tag="v1.1.0-dev.10")
        head = self.r.commit(tree("1.1.0-dev", "1.1.0"))
        for version, want in (("1.1.0", "v1.1.0-dev.10"), ("1.1.0-dev.11", "v1.1.0-dev.10"),
                              ("1.1.0-dev.10.1", "v1.1.0-dev.10")):
            with self.subTest(version=version):
                self.assertEqual(rg.predecessor(self.r.root, head, version)[0], want)

        with self.assertRaisesRegex(rg.Refused, "rollback"):
            rg.predecessor(self.r.root, head, "1.1.0-dev.3")

    def test_stable_hotfix_requires_separate_dev_history_and_no_newer_stable(self):
        base = self.r.commit(tree("1.0.0-dev", "1.0.0"), tag="v1.0.0")
        self.r.commit(tree("1.1.0-dev", "1.1.0"), tag="v1.1.0-dev.1")
        behind = self.r.commit(tree("1.0.1-dev", "1.0.0"))
        with self.assertRaisesRegex(rg.Refused, "rollback"):
            rg.predecessor(self.r.root, behind, "1.0.1")
        self.r.git("checkout", "-q", "-b", "hotfix", base)
        self.r.commit(tree("1.0.1-dev", "1.0.0"), tag="v1.0.1")
        patch = self.r.commit(tree("1.0.2-dev", "1.0.0"))
        self.assertEqual(rg.predecessor(self.r.root, patch, "1.0.2")[0], "v1.0.1")
        self.r.commit(tree("1.0.3-dev", "1.0.0"), tag="v1.0.3")
        with self.assertRaisesRegex(rg.Refused, "v1.0.3.*rollback"):
            rg.predecessor(self.r.root, patch, "1.0.2")

    def test_known_release_in_the_candidate_ledger_prevents_a_stale_predecessor(self):
        self.history()

        def ledger(release):
            return {rg.apihistory.LEDGER: rg.apihistory.render([("managed", "Kiln.Api", "Kiln.A", release, "0.2.69")])}

        stale = self.r.commit(ledger("0.2.0-dev.3"))
        with self.assertRaisesRegex(rg.Refused, "missing release tag"):
            rg.predecessor(self.r.root, stale, "1.0.0")
        promoted = self.r.commit(ledger("1.0.0"))
        self.assertEqual(rg.predecessor(self.r.root, promoted, "1.0.0")[0], "v0.2.0-dev.2")

    def test_no_release_tag_is_refused(self):
        head = self.r.commit(tree("1.0.0-dev", "1.0.0"))
        self.r.git("tag", "v1.0.0-beta.1")
        with self.assertRaises(rg.Refused) as e:
            rg.predecessor(self.r.root, head, "1.0.0", "")
        self.assertIn("no release tag older than 1.0.0", e.exception.problems[0])
        code, out = quiet(rg.main, "predecessor", "--repo", str(self.r.root), "--commit", head, "--version", "1.0.0")
        self.assertEqual(code, 1, out)
        self.assertIn("REFUSED", out)

    def test_a_newer_release_outside_the_history_is_refused(self):
        # a release made from another branch, or history reset past it (the tag stays, the commit is no ancestor)
        base = self.r.commit(tree("0.2.0-dev", "0.2.68"), tag="v0.2.0-dev.1")
        self.r.commit(tree("0.2.0-dev", "0.2.69"), tag="v0.2.0-dev.2")
        self.r.git("reset", "-q", "--hard", base)
        head = self.r.commit(tree("1.0.0-dev", "1.0.0"))
        with self.assertRaises(rg.Refused) as e:
            rg.predecessor(self.r.root, head, "1.0.0", "v0.2.0-dev.1")
        self.assertIn("v0.2.0-dev.2", e.exception.problems[0])
        self.assertIn("does not build on it", e.exception.problems[0])

    def test_describe_finding_an_older_tag_is_noted_and_the_newest_used(self):
        head = self.history()
        tag, _, notes = rg.predecessor(self.r.root, head, "1.0.0", "v0.2.0-dev.1")
        self.assertEqual(tag, "v0.2.0-dev.2")
        self.assertIn("git describe found v0.2.0-dev.1", notes[0])

    def test_a_previous_tag_that_is_not_older_or_not_a_release_is_refused(self):
        head = self.history()
        self.r.git("tag", "v1.0.0", "HEAD~1")
        for described, why in (("v1.0.0", "is not older than 1.0.0"), ("v1-freeze", "is not a release tag")):
            with self.subTest(described=described):
                with self.assertRaises(rg.Refused) as e:
                    rg.predecessor(self.r.root, head, "1.0.0", described)
                self.assertIn(why, " ".join(e.exception.problems))

    def test_the_candidate_itself_is_never_the_release_before(self):
        self.r.commit(tree("0.2.0-dev", "0.2.69"), tag="v0.2.0-dev.2")
        head = self.r.commit(tree("1.0.0-dev", "1.0.0"), tag="v0.2.0-dev.3")
        with self.assertRaises(rg.Refused) as e:
            rg.predecessor(self.r.root, head, "1.0.0")
        self.assertIn("names the candidate", e.exception.problems[0])

    def test_a_release_the_gates_cannot_read_is_refused(self):
        bad = tree("0.2.0-dev", "0.2.69")
        bad[f"{API}/Mods.cs"] = "// lost\n"
        bad[LOCK] = None
        self.r.commit(bad, tag="v0.2.0-dev.2")
        head = self.r.commit(tree("1.0.0-dev", "1.0.0"))
        with self.assertRaises(rg.Refused) as e:
            rg.predecessor(self.r.root, head, "1.0.0")
        text = " ".join(e.exception.problems)
        self.assertIn("the API gate cannot use v0.2.0-dev.2", text)
        self.assertIn("has no schema/registry/ids.lock.json", text)


# ---------------------------------------------------------------- the SDK of the release before it


class SdkBaseline(Base):
    VERSION = "0.2.0-dev.2"

    def setUp(self):
        super().setUp()
        self.history()
        self.tag = "v" + self.VERSION
        self.sha = self.r.git("rev-parse", f"{self.tag}^{{commit}}")
        self.snapshot = self.work / "api-baseline"

    def entries(self, **kw):
        return package_entries(kw.pop("version", self.VERSION), kw.pop("api", "0.2.69"),
                               revision=kw.pop("revision", self.sha), **kw)

    def check(self, baseline):
        return rg.sdk_baseline(self.r.root, self.tag, self.sha, str(baseline) if baseline else baseline, self.snapshot)

    def refused(self, baseline, *why):
        with self.assertRaises(rg.Refused) as e:
            self.check(baseline)
        text = "\n".join(e.exception.problems)
        for w in why:
            self.assertIn(w, text)
        return e.exception

    def test_the_release_folder_package_passes_and_is_copied(self):
        pkg = release_folder(self.tmp / "kiln-rel", self.VERSION, self.entries())
        copy, verified, notes = self.check(pkg)
        self.assertTrue(verified)
        self.assertEqual(copy, self.snapshot / pkg.name)
        self.assertEqual(copy.read_bytes(), pkg.read_bytes())
        self.assertTrue(any("5 assemblies, mod API 0.2.69" in n for n in notes), notes)

    def test_release_feed_and_github_copies_keep_their_own_checksums(self):
        pkg = release_folder(self.tmp / f"kiln-{self.VERSION}", self.VERSION, self.entries())
        feed = feed_copy(pkg)
        # github-draft.sh stages flat names and its own SHA256SUMS and latest.json.
        stage = self.tmp / f"kiln-{self.VERSION}.github"
        stage.mkdir()
        asset = stage / pkg.name
        shutil.copyfile(pkg, asset)
        latest = stage / "latest.json"
        latest.write_text(json.dumps({"version": self.VERSION}))
        (stage / "SHA256SUMS").write_text(f"{rg.sha256_file(asset)}  {asset.name}\n")
        for path in (feed, asset):
            with self.subTest(path=path):
                _, verified, _ = self.check(path)
                self.assertTrue(verified)
            with self.subTest(replaced=path):
                write_nupkg(path, self.entries(), zipfile.ZIP_STORED)
                self.refused(path, "SHA256SUMS lists")
        shutil.copyfile(pkg, asset)
        latest.write_text(json.dumps({"version": self.VERSION + "+beta.2"}))
        self.refused(asset, "latest.json")

    def test_downloaded_github_package_keeps_its_checksum_without_the_updater_manifest(self):
        # Individual GitHub downloads keep the flat names, but have no .github staging directory.
        folder = self.tmp / "downloads"
        pkg = write_nupkg(folder / f"Kiln.Api.{self.VERSION}.nupkg", self.entries())
        sums = folder / "SHA256SUMS"
        sums.write_text(f"{rg.sha256_file(pkg)}  {pkg.name}\n")
        with self.subTest(original=True):
            self.assertTrue(self.check(pkg)[1])
        sdk = folder / "local" / "sdk"
        sdk.mkdir(parents=True)
        shutil.copyfile(sums, sdk / sums.name)
        shutil.copyfile(pkg, sdk / pkg.name)
        self.assertTrue(self.check(sdk / pkg.name)[1])
        write_nupkg(pkg, {**self.entries(), "kiln/lib/Kiln.Alpha.dll": dll(self.VERSION + "+rebuild")})
        with self.subTest(replaced=True):
            self.refused(pkg, "SHA256SUMS lists")
        sums.write_text(sums.read_text() * 2)
        self.refused(pkg, "exactly once")
        # A checksum file for an unrelated download says nothing about this standalone package.
        sums.write_text(f"{'0' * 64}  unrelated.zip\n")
        self.assertFalse(self.check(pkg)[1])

    def test_a_bare_package_and_an_unzipped_one_pass(self):
        bare = write_nupkg(self.tmp / "baseline" / f"Kiln.Api.{self.VERSION}.nupkg", self.entries())
        copy, verified, notes = self.check(bare)
        self.assertFalse(verified)
        self.assertIn("checked against v0.2.0-dev.2's tree alone", notes[0])
        unzipped = self.tmp / "unzipped"
        with zipfile.ZipFile(bare) as z:
            z.extractall(unzipped)
        copy, _, _ = self.check(unzipped)
        self.assertTrue((copy / "kiln" / "lib" / "Kiln.Gamma.dll").is_file())
        # NuGet's packages folder: lowercase nuspec, the package and its hash beside it
        cache = write_folder(self.tmp / "kiln.api" / self.VERSION,
                             {("kiln.api.nuspec" if n == "Kiln.Api.nuspec" else n): d for n, d in self.entries().items()})
        (cache / f"kiln.api.{self.VERSION}.nupkg").write_bytes(bare.read_bytes())
        (cache / f"kiln.api.{self.VERSION}.nupkg.sha512").write_text("x")
        self.check(cache)

    def test_same_version_trial_folders_are_not_released_sdks(self):
        # A beta uses the final package version, even when built at the very same commit.
        root = self.tmp / "custom-output"
        pkg = release_folder(root, self.VERSION, self.entries())
        readme = root / "README.txt"
        manifest = root / "updates/github/latest.json"
        manifest.parent.mkdir(parents=True)
        sums = root / "SHA256SUMS"
        def record(title, source, build):
            readme.write_text(f"Kiln {title}\nBuilt 2026-01-01 from {source} (dev channel).\n")
            manifest.write_text(json.dumps({"version": build}))
            sums.write_text("".join(f"{rg.sha256_file(p)}  {p.relative_to(root)}\n" for p in (pkg, readme, manifest)))
        source = "commit " + self.sha[:7]
        record(self.VERSION, source, self.VERSION)
        self.check(pkg)
        for title, origin, build in (
                (self.VERSION + "-beta.1", source, self.VERSION + "+beta.1"),
                (self.VERSION, source, self.VERSION + "+beta.1"),
                (self.VERSION, source + " with build scripts from trial (a test build, not a release)", self.VERSION),
                (self.VERSION, "commit " + self.r.git("rev-parse", "HEAD")[:7], self.VERSION)):
            with self.subTest(title=title, origin=origin, build=build):
                record(title, origin, build)
                self.refused(pkg, "release")

    def test_no_baseline_is_refused(self):
        for value in ("", None):
            with self.subTest(value=value):
                self.refused(value, "KILN_API_BASELINE is not set", f"Kiln.Api.{self.VERSION}.nupkg")
        self.refused(self.tmp / "missing.nupkg", "neither a .nupkg nor a folder")

    def test_an_empty_truncated_or_damaged_package_is_refused(self):
        empty = self.tmp / "empty" / "Kiln.Api.x.nupkg"
        empty.parent.mkdir()
        empty.write_bytes(b"")
        self.refused(empty, "not a readable .nupkg")
        whole = write_nupkg(self.tmp / "whole" / "Kiln.Api.x.nupkg", self.entries()).read_bytes()
        cut = self.tmp / "cut" / "Kiln.Api.x.nupkg"
        cut.parent.mkdir()
        cut.write_bytes(whole[:len(whole) // 2])
        self.refused(cut, "not a readable .nupkg")
        nothing = write_nupkg(self.tmp / "nothing" / "Kiln.Api.x.nupkg", {})
        self.refused(nothing, "one .nuspec at its top, found none")
        # a stored (uncompressed) entry with its bytes flipped fails its CRC
        damaged = write_nupkg(self.tmp / "damaged" / "Kiln.Api.x.nupkg", self.entries(), zipfile.ZIP_STORED)
        data = bytearray(damaged.read_bytes())
        at = data.find(b"PE\0\0")
        data[at] ^= 0xFF
        damaged.write_bytes(bytes(data))
        self.refused(damaged, "is damaged")

    def test_a_package_of_another_release_or_another_id_is_refused(self):
        other = write_nupkg(self.tmp / "o" / "Kiln.Api.nupkg", self.entries(version="0.2.0-dev.1", api="0.2.68"))
        self.refused(other, "version '0.2.0-dev.1'", "release before this one is v0.2.0-dev.2")
        sdk = write_nupkg(self.tmp / "s" / "Kiln.Sdk.nupkg", self.entries(pid="Kiln.Sdk"))
        self.refused(sdk, "is 'Kiln.Sdk', not Kiln.Api")
        # the right nuspec over assemblies of another release (a hand-made or mixed package)
        mixed = self.entries()
        mixed["kiln/lib/Kiln.Alpha.dll"] = dll("0.2.0-dev.1")
        self.refused(write_nupkg(self.tmp / "m" / "Kiln.Api.nupkg", mixed),
                     "kiln/lib/Kiln.Alpha.dll is not stamped 0.2.0-dev.2")
        # the right version stamps, another mod API: built from another commit
        self.refused(write_nupkg(self.tmp / "a" / "Kiln.Api.nupkg", self.entries(api="0.2.70")),
                     "does not hold v0.2.0-dev.2's mod API 0.2.69")
        self.refused(write_nupkg(self.tmp / "p" / "Kiln.Api.nupkg", self.entries(api="0.2.6")),
                     "mod API 0.2.69")  # a prefix of the real one is no match

    def test_assemblies_that_are_empty_not_pe_misplaced_or_twice_are_refused(self):
        for change, why in (({"kiln/lib/Kiln.Alpha.dll": b""}, "kiln/lib/Kiln.Alpha.dll is empty"),
                            ({"kiln/lib/Kiln.Alpha.dll": dll(self.VERSION, mz=False)}, "invalid assembly"),
                            ({"tools/Kiln.Extra.dll": dll(self.VERSION)}, "tools/Kiln.Extra.dll: a Kiln assembly outside"),
                            ({"kiln/lib/Kiln.Host.dll": dll(self.VERSION, name="Kiln.Host")}, "Kiln.Host.dll is excluded"),
                            ({"lib/net9.0/Kiln.Api.dll": dll(self.VERSION, "0.2.69")}, "Kiln.Api.dll twice"),
                            ({"lib/net10.0/Kiln.Api.dll": None}, "has no lib/<framework>/Kiln.Api.dll"),
                            ({"kiln/lib/kiln.alpha.dll": dll(self.VERSION)}, "differing in case")):
            with self.subTest(why=why):
                self.refused(write_nupkg(self.tmp / why[:8].replace("/", "_") / "Kiln.Api.nupkg",
                                         {**self.entries(), **change}), why)

    def test_a_missing_assembly_is_refused_even_with_a_matching_checksum(self):
        entries = self.entries(names=("Kiln.Alpha", "Kiln.Testing", "Kiln.Game"))
        self.refused(write_nupkg(self.tmp / "b" / "Kiln.Api.nupkg", entries),
                     "Kiln.Gamma.dll (managed/services/Kiln.Beta at v0.2.0-dev.2) is not in the package",
                     "truncated or wrong baseline")
        self.refused(release_folder(self.tmp / "kiln-rel", self.VERSION, entries), "Kiln.Gamma.dll")

    def test_expected_project_identity_uses_the_api_gates_msbuild_reader(self):
        self.r.commit({"managed/services/Kiln.Beta/Kiln.Beta.csproj":
                       "<Project><!-- <AssemblyName>Kiln.Old</AssemblyName> -->"
                       "<PropertyGroup><assemblyname>Kiln.Gamma</assemblyname></PropertyGroup></Project>"})
        project = ag.tree(str(self.r.root), "HEAD", False)
        self.assertEqual(set(rg.expected_assemblies(project)), set(PACKED) | {"Kiln.Api"})

    def test_wrong_framework_is_refused(self):
        entries = self.entries()
        entries["lib/net9.0/Kiln.Api.dll"] = entries.pop("lib/net10.0/Kiln.Api.dll")
        self.refused(write_folder(self.tmp / "wrong", entries), "net10.0")

    def test_release_sums_need_one_matching_entry(self):
        pkg = release_folder(self.tmp / "release", self.VERSION, self.entries())
        sums = pkg.parent.parent / "SHA256SUMS"
        original = sums.read_text()
        (sums.parent / "README.txt").write_text("Kiln release")
        sums.unlink()
        self.refused(pkg, "missing", "SHA256SUMS")
        for broken in ("", "xyz  sdk/" + pkg.name, original * 2,
                       original + "f" * 64 + "  sdk/" + pkg.name + "\n"):
            with self.subTest(broken=broken):
                sums.write_text(broken)
                self.refused(pkg, "SHA256SUMS")

    def test_duplicate_zip_member_and_ambiguous_nuspec_are_refused(self):
        pkg = write_nupkg(self.tmp / "a.nupkg", self.entries())
        with warnings.catch_warnings(), zipfile.ZipFile(pkg, "a") as z:
            warnings.simplefilter("ignore", UserWarning)
            z.writestr("kiln/lib/Kiln.Alpha.dll", self.entries()["kiln/lib/Kiln.Alpha.dll"])
        self.refused(pkg, "twice")
        entries = self.entries()
        spec = "Kiln.Api.nuspec"
        entries[spec] = entries[spec].replace(b"</id>", b"</id><id>Kiln.Sdk</id>")
        self.refused(write_nupkg(pkg, entries), "id")

    def test_unusable_assemblies_are_refused(self):
        for payload in (b"MZ" + b"\x01\x00" + bytes([len(self.VERSION)]) + self.VERSION.encode(),
                        self.entries()["kiln/lib/Kiln.Game.dll"], self.entries()["kiln/lib/Kiln.Alpha.dll"][:-1]):
            with self.subTest(size=len(payload)):
                self.refused(write_nupkg(self.tmp / "partial.nupkg",
                                         {**self.entries(), "kiln/lib/Kiln.Alpha.dll": payload}), "Kiln.Alpha.dll")

    def test_a_different_api_with_the_right_literal_is_refused(self):
        data = self.entries(api="0.2.70")
        data["lib/net10.0/Kiln.Api.dll"] += b"\x0c" + "0.2.69".encode("utf-16le")
        self.refused(write_nupkg(self.tmp / "wrong.nupkg", data), "mod API 0.2.69")

    def test_a_package_the_release_folder_does_not_list_is_refused(self):
        pkg = release_folder(self.tmp / "kiln-rel", self.VERSION, self.entries())
        write_nupkg(pkg, {**self.entries(), "kiln/lib/Kiln.Extra.dll": dll(self.VERSION, name="Kiln.Extra")})  # replaced in place
        self.refused(pkg, "is not the package", "SHA256SUMS lists")

    def test_replacing_an_official_package_with_a_link_keeps_the_release_checksum(self):
        pkg = release_folder(self.tmp / "kiln-rel", self.VERSION, self.entries())
        target = self.tmp / "external.nupkg"
        pkg.rename(target)
        pkg.symlink_to(target)
        _, verified, _ = self.check(pkg)
        self.assertTrue(verified)
        write_nupkg(target, {**self.entries(), "extra.xml": b"<extra/>"})
        self.refused(pkg, "SHA256SUMS lists")

    def test_an_extra_assembly_is_compared_and_noted(self):
        _, _, notes = self.check(write_nupkg(self.tmp / "e" / "Kiln.Api.nupkg",
                                             {**self.entries(), "kiln/lib/Kiln.Extra.dll": dll(self.VERSION, name="Kiln.Extra")}))
        self.assertTrue(any("Kiln.Extra.dll is in the package but not a project" in n for n in notes), notes)

    def test_unzipped_folders_need_their_nuspec_and_regular_files(self):
        loose = write_folder(self.tmp / "loose", {n: d for n, d in self.entries().items() if not n.endswith(".nuspec")})
        self.refused(loose, "is not an unzipped Kiln.Api package")
        linked = write_folder(self.tmp / "linked", self.entries())
        (linked / "kiln" / "lib" / "Kiln.Alpha.dll").unlink()
        (linked / "kiln" / "lib" / "Kiln.Alpha.dll").symlink_to(self.tmp / "elsewhere.dll")
        self.refused(linked, "not a regular file")
        parent = self.tmp / "parent"
        write_folder(parent / "inner", self.entries())
        self.refused(parent, "is not an unzipped Kiln.Api package")

    def test_the_copy_is_what_is_checked_and_follows_a_same_path_change(self):
        pkg = write_nupkg(self.tmp / "b" / f"Kiln.Api.{self.VERSION}.nupkg", self.entries())
        first = pkg.read_bytes()
        copy, _, _ = self.check(pkg)
        digest_a = resume.digest(copy)
        # replaced at the same path after the check: the copy (what pack.sh reads) keeps the checked bytes
        write_nupkg(pkg, {**self.entries(), "kiln/lib/Kiln.Extra.dll": dll(self.VERSION, name="Kiln.Extra")})
        self.assertEqual(copy.read_bytes(), first)
        # the next run (a --resume) checks and copies it again: the SDK stage's digest follows the new bytes
        copy, _, _ = self.check(pkg)
        digest_b = resume.digest(copy)
        self.assertNotEqual(digest_a, digest_b)
        # the same bytes again: the same digest, so a resumed run can keep its SDK stage
        write_nupkg(pkg, self.entries())
        self.assertEqual(pkg.read_bytes(), first)
        self.assertEqual(resume.digest(self.check(pkg)[0]), digest_a)
        # a changed package that is wrong now is refused, and no copy of it is left to compare with
        write_nupkg(pkg, self.entries(version="0.2.0-dev.1", api="0.2.68"))
        self.refused(pkg, "version '0.2.0-dev.1'")
        self.assertFalse(self.snapshot.exists())

    def test_the_version_stamp_is_the_whole_string(self):
        path = self.tmp / "baseline.nupkg"
        for other in ("0.2.0-dev.20", "0.2.0-dev.2.1", "10.2.0-dev.2"):
            with self.subTest(other=other):
                self.refused(write_nupkg(path, {**self.entries(), "kiln/lib/Kiln.Alpha.dll": dll(other)}),
                             "is not stamped")
        self.check(write_nupkg(path, {**self.entries(), "kiln/lib/Kiln.Alpha.dll": dll(self.VERSION + "+abc1234")}))

    def test_same_version_wrong_build_and_missing_build_are_refused(self):
        for rev in (None, self.r.git("rev-parse", "HEAD"), self.r.git("rev-parse", "v0.2.0-dev.1")):
            with self.subTest(rev=rev):
                self.refused(write_folder(self.tmp / "unpacked", self.entries(revision=rev)), "Kiln.Build")

    def test_a_documentation_only_resume_can_reuse_the_sdk(self):
        self.r.git("checkout", "-q", self.sha)
        self.sha = self.r.commit({"docs/guide.md": "new docs"})
        self.check(write_nupkg(self.tmp / "resume.nupkg", self.entries(revision=self.r.git("rev-parse", "HEAD^"))))

    def test_resumed_sdk_from_another_branch_needs_the_recorded_stage_and_unchanged_inputs(self):
        # A docs fix can be replaced by another one before release. The plan compares the two trees.
        self.r.git("checkout", "-q", self.sha)
        built = self.r.commit({"docs/guide.md": "first fix"})
        self.r.git("checkout", "-q", self.sha)
        self.sha = self.r.commit({"docs/guide.md": "final fix"})
        key = {"version": self.VERSION}
        resume.write_stamp(self.work, "sdk", built, key, [])
        self.assertIsNone(resume.why_stale(self.work, self.r.root, "sdk", self.sha, key))
        root = self.tmp / f"kiln-{self.VERSION}"
        pkg = release_folder(root, self.VERSION, self.entries(revision=built))
        readme = root / "README.txt"

        def record(stages, revision=built):
            readme.write_text(f"Kiln {self.VERSION}\nBuilt 2026-01-01 from commit {self.sha[:7]}; "
                              f"its stages {stages} as built at {revision[:7]}, since none of their inputs changed "
                              "(dev channel).\n")
            (root / "SHA256SUMS").write_text(f"{rg.sha256_file(pkg)}  sdk/{pkg.name}\n"
                                            f"{rg.sha256_file(readme)}  README.txt\n")

        self.refused(pkg, "Kiln.Build")
        record("runtime")
        self.refused(pkg, "Kiln.Build")
        record("sdk", self.sha)
        self.refused(pkg, "Kiln.Build")
        record("runtime, sdk, samples")
        self.check(pkg)
        # A selective download can retain the checksummed README and SDK without latest.json.
        flat = self.tmp / "downloads"
        flat.mkdir()
        shutil.copyfile(pkg, flat / pkg.name)
        shutil.copyfile(readme, flat / readme.name)
        (flat / "SHA256SUMS").write_text((root / "SHA256SUMS").read_text().replace("  sdk/", "  "))
        self.assertTrue(self.check(flat / pkg.name)[1])
        self.sha = self.r.commit({"managed/Kiln.Api/Extra.cs": "// changed input"})
        record("runtime, sdk, samples")
        self.refused(pkg, "Kiln.Build")

    def test_cannot_recycle_the_copy_as_the_next_baseline(self):
        pkg = write_nupkg(self.tmp / "valid.nupkg", self.entries())
        copy = self.check(pkg)[0]
        self.refused(copy, "separate")
        self.assertEqual(copy.read_bytes(), pkg.read_bytes())

    def test_the_command_prints_the_copy(self):
        pkg = write_nupkg(self.tmp / "b" / f"Kiln.Api.{self.VERSION}.nupkg", self.entries())
        code, out = quiet(rg.main, "sdk-baseline", "--repo", str(self.r.root), "--previous", self.tag,
                          "--baseline", str(pkg), "--snapshot", str(self.snapshot))
        self.assertEqual(code, 0, out)
        self.assertIn(f"checked copy {self.snapshot / pkg.name}", out)
        code, out = quiet(rg.main, "sdk-baseline", "--repo", str(self.r.root), "--previous", "v1-freeze",
                          "--baseline", str(pkg), "--snapshot", str(self.snapshot))
        self.assertEqual(code, 1, out)


# ---------------------------------------------------------------- the registries of the release before it


class Registry(Base):
    def setUp(self):
        super().setUp()
        self.head = self.history()
        self.tag = "v0.2.0-dev.2"
        self.sha = self.r.git("rev-parse", f"{self.tag}^{{commit}}")
        self.work.mkdir()

    def call(self):
        return json.loads((self.work / "registrygen-call.json").read_text())

    def registry(self, commit):
        return rg.registry(self.r.root, commit, self.tag, self.sha, self.export(commit), self.work)

    def test_the_candidates_registries_are_held_to_the_release(self):
        out = self.registry(self.head)
        self.assertIn("held to", out)
        call = self.call()
        self.assertTrue(call["check"])
        self.assertEqual(call["argv"][call["argv"].index("--root") + 1], str(self.export(self.head)))
        self.assertEqual(call["ids"], {**FIRST_IDS, "items.icon": 3})
        self.assertEqual(call["baseline"], FIRST_IDS)
        self.assertEqual(call["baseline_files"], ["schema/registry/ids.lock.json"])  # the tag's schema/registry only
        self.assertIn(f"registry-{self.tag}", call["argv"][call["argv"].index("--baseline-dir") + 1])
        code, out = quiet(rg.main, "registry", "--repo", str(self.r.root), "--commit", self.head, "--previous", self.tag,
                          "--candidate", str(self.export(self.head)), "--work", str(self.work))
        self.assertEqual(code, 0, out)

    def test_a_breaking_candidate_is_refused(self):
        head = self.r.commit({LOCK: json.dumps({"ids": {"items": 1}}) + "\n"})
        with self.assertRaises(rg.Refused) as e:
            self.registry(head)
        self.assertIn("fail against v0.2.0-dev.2", e.exception.problems[0])
        self.assertIn("items.name", e.exception.notes[0])

    def test_the_candidate_is_checked_not_the_checkout(self):
        good = self.head
        bad = self.r.commit({LOCK: json.dumps({"ids": {"items": 9}}) + "\n", "VERSION": "1.0.0-dev.bad\n"})
        # HEAD (the checkout) breaks; the candidate is the good commit's export: it passes, and it is what was read
        self.registry(good)
        self.assertEqual(self.call()["version"], "1.0.0-dev")
        with self.assertRaises(rg.Refused):
            self.registry(bad)
        # a broken working tree over a good commit: the export's contents are what is checked
        self.r.git("checkout", "-q", good)
        self.r.put({LOCK: json.dumps({"ids": {}}) + "\n"})
        self.registry(good)
        self.assertEqual(self.call()["ids"], {**FIRST_IDS, "items.icon": 3})

    def test_the_baseline_is_the_resolved_tag_never_the_environment(self):
        old = {k: os.environ.get(k) for k in ("KILN_REGISTRY_BASELINE", "KILN_REGISTRY_BASELINE_DIR")}
        os.environ["KILN_REGISTRY_BASELINE"] = "HEAD"
        os.environ["KILN_REGISTRY_BASELINE_DIR"] = str(self.tmp)
        try:
            self.registry(self.head)
        finally:
            for k, v in old.items():
                if v is None:
                    os.environ.pop(k, None)
                else:
                    os.environ[k] = v
        self.assertEqual(self.call()["env"], [])
        self.assertEqual(self.call()["baseline"], FIRST_IDS)

    def test_a_candidate_without_registrygen_is_refused(self):
        head = self.r.commit({"tools/registrygen/registrygen.py": None})
        with self.assertRaises(rg.Refused) as e:
            self.registry(head)
        self.assertIn("has no tools/registrygen/registrygen.py", e.exception.problems[0])


# ---------------------------------------------------------------- all of it


class Check(Base):
    def run_check(self, *extra, baseline=None, previous="v0.2.0-dev.2", commit="HEAD", version="1.0.0"):
        args = ["check", "--repo", str(self.r.root), "--commit", commit, "--version", version,
                "--previous", previous, "--candidate", str(self.export(commit)), "--work", str(self.work), *extra]
        if baseline is not None:
            args += ["--baseline", str(baseline)]
        return quiet(rg.main, *args)

    def test_a_good_candidate_writes_its_result(self):
        self.history()
        entries = package_entries("0.2.0-dev.2", "0.2.69", revision=self.r.git("rev-parse", "v0.2.0-dev.2"))
        pkg = release_folder(self.tmp / "kiln-rel", "0.2.0-dev.2", entries)
        code, out = self.run_check(baseline=pkg)
        self.assertEqual(code, 0, out)
        result = dict(line.split("=", 1) for line in (self.work / "result").read_text().splitlines())
        self.assertEqual(result["previous"], "v0.2.0-dev.2")
        self.assertEqual(result["previous_commit"], self.r.git("rev-parse", "v0.2.0-dev.2^{commit}"))
        self.assertEqual(result["api_baseline"], str(self.work / "api-baseline" / pkg.name))
        self.assertIn("passed: v0.2.0-dev.2", out)

    def test_every_problem_is_named_and_no_result_is_left(self):
        self.history()
        entries = package_entries("0.2.0-dev.2", "0.2.69", revision=self.r.git("rev-parse", "v0.2.0-dev.2"))
        pkg = release_folder(self.tmp / "kiln-rel", "0.2.0-dev.2", entries)
        self.assertEqual(self.run_check(baseline=pkg)[0], 0)
        self.r.commit({LOCK: json.dumps({"ids": {}}) + "\n"})
        code, out = self.run_check()
        self.assertEqual(code, 1, out)
        self.assertIn("REFUSED (2)", out)
        self.assertIn("KILN_API_BASELINE is not set", out)
        self.assertIn("fail against v0.2.0-dev.2", out)
        self.assertFalse((self.work / "result").exists())

    def test_no_release_before_it_stops_at_once(self):
        self.r.commit(tree("1.0.0-dev", "1.0.0"))
        code, out = self.run_check(previous="")
        self.assertEqual(code, 1, out)
        self.assertIn("no release tag older than 1.0.0", out)
        self.assertFalse((self.work / "result").exists())


# ---------------------------------------------------------------- release.sh --preflight-only


COPIED = ("release.sh", "version.sh", "nexus.py", "api-gate.sh", "lib", "linux-build/paths.sh")


class ReleaseSh(Base):
    """release.sh --preflight-only in a scratch repository with a copy of tools/release (repo = that repository) and a
    local bare origin; the roadmap check is a stand-in. Nothing is built or locked outside the scratch folder."""
    def setUp(self):
        super().setUp()
        self.origin = self.tmp / "origin.git"
        subprocess.run(["git", "init", "-q", "--bare", str(self.origin)], check=True, env={**os.environ, **GIT_ENV})
        self.r.git("remote", "add", "origin", str(self.origin))
        self.tools = {}  # path: (text, mode)
        for rel in COPIED:
            src = HERE / rel
            files = [src] if src.is_file() else [p for p in src.rglob("*") if p.is_file() and "__pycache__" not in p.parts]
            for f in files:
                self.tools["tools/release/" + f.relative_to(HERE).as_posix()] = (f.read_text(encoding="utf-8"),
                                                                                 f.stat().st_mode & 0o777)
        self.tools["tools/release/roadmap.py"] = ("import sys\nsys.exit(0)\n", 0o644)
        self.home = self.tmp / "home"
        self.home.mkdir()

    def commit(self, files, tag=None):
        self.r.put({rel: text for rel, (text, _) in self.tools.items()})
        for rel, (_, mode) in self.tools.items():
            os.chmod(self.r.root / rel, mode)
        return self.r.commit(files, tag)

    def history(self):
        self.commit(tree("0.2.0-dev", "0.2.68"), tag="v0.2.0-dev.1")
        self.commit(tree("0.2.0-dev", "0.2.69"), tag="v0.2.0-dev.2")
        self.commit(tree("1.0.0-dev", "1.0.0"), tag="v1.0.0-beta.1")
        head = self.commit(tree("1.0.0-dev", "1.0.0", {**FIRST_IDS, "items.icon": 3}))
        self.push()
        return head

    def push(self):
        self.r.git("push", "-q", "--force", "origin", "main", "--tags")

    def baseline(self, version="0.2.0-dev.2", api="0.2.69"):
        rev = self.r.git("rev-parse", "--verify", "--quiet", f"refs/tags/v{version}^{{commit}}", check=False)
        return release_folder(self.tmp / f"kiln-{version}", version, package_entries(version, api, revision=rev))

    def release(self, version, *args, baseline=None, **extra_env):
        env = {"PATH": os.environ["PATH"], "HOME": str(self.home), "KILN_GLIBC_DIR": str(self.tmp / "glibc"), **GIT_ENV}
        env.update(extra_env)
        if baseline is not None:
            env["KILN_API_BASELINE"] = str(baseline)
        r = subprocess.run(["bash", str(self.r.root / "tools/release/release.sh"), version, "--preflight-only",
                            "--work", str(self.work), *map(str, args)], env=env, cwd=self.tmp, capture_output=True,
                           text=True, timeout=300)
        return r.returncode, r.stdout + r.stderr

    def test_a_stable_release_with_the_release_before_it_passes(self):
        self.history()
        code, out = self.release("1.0.0", baseline=self.baseline())
        self.assertEqual(code, 0, out)
        for want in ("== stable release: the release before it, its SDK and its registries (the release 1.0.0 is 1.x",
                     "release-guard: passed: v0.2.0-dev.2", "registries: ", "held to v0.2.0-dev.2",
                     "KILN_API_BASELINE: the checked copy", "API gate: the public API since v0.2.0-dev.2",
                     f"API compat gate: pack.sh compares the SDK's assemblies with {self.work}/preflight/release-guard/api-baseline/",
                     "preflight: passed"):
            self.assertIn(want, out)
        self.assertNotIn("WARNING: KILN_API_BASELINE is not set", out)
        self.assertTrue((self.work / "preflight/release-guard/api-baseline/Kiln.Api.0.2.0-dev.2.nupkg").is_file())
        self.assertFalse((self.work / "preflight/release-guard/candidate").exists())  # export_tree's export, removed

    def test_a_stable_release_without_what_it_is_compared_with_is_refused(self):
        self.history()
        good = self.baseline()
        empty = self.tmp / "empty" / "Kiln.Api.0.2.0-dev.2.nupkg"
        empty.parent.mkdir()
        empty.write_bytes(b"")
        for baseline, why in ((None, "KILN_API_BASELINE is not set"),
                              (self.baseline("0.2.0-dev.1", "0.2.68"), "version '0.2.0-dev.1'"),
                              (empty, "not a readable .nupkg"),
                              (self.tmp / "nowhere.nupkg", "neither a .nupkg nor a folder")):
            with self.subTest(why=why):
                code, out = self.release("1.0.0", baseline=baseline)
                self.assertEqual(code, 1, out)
                self.assertIn(why, out)
                self.assertIn("a stable release is compared with the release before it", out)
                self.assertNotIn("API gate: the public API", out)
                self.assertNotIn("preflight: passed", out)
                self.assertFalse((self.work / "preflight/release-guard/candidate").exists())
                self.assertFalse((self.work / "preflight/release-guard/api-baseline").exists())
        self.assertEqual(self.release("1.0.0", baseline=good)[0], 0)

    def test_a_stable_release_without_release_tags_is_refused(self):
        self.commit(tree("1.0.0-dev", "1.0.0"))
        self.push()
        code, out = self.release("1.0.0", baseline=self.baseline())
        self.assertEqual(code, 1, out)
        self.assertIn("no release tag older than 1.0.0", out)
        self.assertNotIn("WARNING: no previous v* tag", out)

    def test_a_stable_release_needs_the_tags_of_origin(self):
        self.history()
        self.r.git("remote", "set-url", "origin", str(self.tmp / "gone.git"))
        code, out = self.release("1.0.0", baseline=self.baseline())
        self.assertEqual(code, 1, out)
        self.assertIn("git fetch --tags origin failed", out)

    def test_local_only_tag_cannot_supply_a_release(self):
        self.commit(tree("0.2.0-dev", "0.2.69"))
        self.commit(tree("1.0.0-dev", "1.0.0"))
        self.push()
        self.r.git("tag", "v0.2.0-dev.2", "HEAD^")
        code, out = self.release("1.0.0", baseline=self.baseline())
        self.assertEqual(code, 1, out)
        self.assertIn("no release tag older", out)

    def test_origin_wins_over_local_only_tags(self):
        self.history()
        self.r.git("tag", "v0.2.0-dev.3", "HEAD^")
        code, out = self.release("1.0.0", baseline=self.baseline())
        self.assertEqual(code, 0, out)
        self.assertIn("passed: v0.2.0-dev.2", out)

    def test_newer_release_elsewhere_blocks_rollback_even_on_resume(self):
        good = self.history()
        pkg = self.baseline()
        self.assertEqual(self.release("1.0.0", baseline=pkg)[0], 0)
        self.commit(tree("1.1.0-dev", "1.1.0"), tag="v1.1.0")
        self.push()
        self.r.put({"VERSION": "1.0.0-dev\n"})
        code, out = self.release("1.0.0", "--commit", good, "--resume", baseline=pkg)
        self.assertEqual(code, 1, out)
        self.assertIn("v1.1.0", out)

    def test_stable_product_cannot_restore_every_0x_stamp(self):
        self.history()
        self.commit(tree("1.0.0-dev", "0.2.69"))
        code, out = self.release("1.0.0", baseline=self.baseline())
        self.assertEqual(code, 1, out)
        self.assertIn("mod API", out)

    def test_a_patch_cannot_repeat_the_cutover_when_the_stable_tag_is_missing(self):
        self.history()
        self.commit(tree("1.0.1-dev", "1.0.0"))
        code, out = self.release("1.0.1", baseline=self.baseline())
        self.assertEqual(code, 1, out)
        self.assertIn("missing stable release history", out)

    def test_patch_and_selected_commit_use_the_real_stable_predecessor(self):
        self.history()
        self.r.git("tag", "-a", "v1.0.0", "-m", "stable")
        old = self.r.git("rev-parse", "HEAD")
        good = self.commit(tree("1.0.1-dev", "1.0.0", {**FIRST_IDS, "items.icon": 3}))
        bad = self.commit({f"{API}/PublicAPI.Unshipped.txt": "#nullable enable\nKiln.NewMember\n"})
        self.push()
        pkg = self.baseline("1.0.0", "1.0.0")
        code, out = self.release("1.0.1", "--commit", good, baseline=pkg)
        self.assertEqual(code, 0, out)
        self.assertIn(f"since {old} at {good}", out)
        self.commit({f"{API}/PublicAPI.Unshipped.txt": "#nullable enable\n"})
        code, out = self.release("1.0.1", "--commit", bad, "--resume", baseline=pkg)
        self.assertEqual(code, 1, out)
        self.assertIn("new API needs a higher API version", out)
        code, out = self.release("1.0.1", "--commit", good, baseline=self.baseline())
        self.assertEqual(code, 1, out)
        self.assertIn("release before this one is v1.0.0", out)

    def test_later_1x_and_resume_check_the_previous_patch_and_its_cutoff(self):
        self.history()
        self.r.git("tag", "v1.0.0")
        ids = {**FIRST_IDS, "items.icon": 3}
        self.commit(tree("1.0.1-dev", "1.0.0", ids), tag="v1.0.1")
        files = tree("1.1.0-dev", "1.1.0", ids)
        self.commit(files)
        self.push()
        pkg = self.baseline("1.0.1", "1.0.0")
        unpacked = self.tmp / "prior sdk"
        with zipfile.ZipFile(pkg) as z:
            z.extractall(unpacked)
        code, out = self.release("1.1.0", baseline=unpacked, KILN_API_GATE_REPO=str(self.tmp / "other-repo"))
        self.assertEqual(code, 0, out)
        self.assertIn("held to v1.0.1", out)
        self.commit({k: v.replace("0.2.69", "0.2.70") for k, v in files.items()})
        code, out = self.release("1.1.0", "--resume", baseline=unpacked)
        self.assertEqual(code, 1, out)
        self.assertIn("final 0.x API changed", out)
        (unpacked / "kiln/lib/Kiln.Testing.dll").unlink()
        code, out = self.release("1.1.0", "--resume", baseline=unpacked)
        self.assertEqual(code, 1, out)
        self.assertIn("Kiln.Testing.dll", out)
        self.assertNotIn("API gate: the public API", out)

    def quick_fix(self, version, revision):
        """The retained metadata of release.sh --launcher-only, beside the new --out."""
        root = self.home / "Kiln-release" / f"kiln-{version}"
        root.mkdir(parents=True, exist_ok=True)
        readme = root / "README.txt"
        readme.write_text(f"Kiln {version}\nBuilt 2026-01-01 from commit {revision[:7]} (stable channel).\n"
                          "Mod authors:\n  This quick fix ships the launcher and the runtime only: "
                          "keep the SDK of the release before it\n")
        sums = root / "SHA256SUMS"
        sums.write_text(f"{rg.sha256_file(readme)}  README.txt\n")
        return sums

    def test_full_release_after_launcher_only_patches(self):
        full = self.history()
        self.r.git("tag", "v1.0.0")
        ids = {**FIRST_IDS, "items.icon": 3}
        for patch in ("1.0.1", "1.0.2"):
            last = self.commit(tree(patch + "-dev", "1.0.0", ids), tag="v" + patch)
            sums = self.quick_fix(patch, last)
        new = self.commit(tree("1.0.3-dev", "1.0.0", ids))
        self.push()
        baseline = self.baseline("1.0.0", "1.0.0")
        code, out = self.release("1.0.3", baseline=baseline)
        self.assertEqual(code, 0, out)
        for tag, rev in (("v1.0.0", full), ("v1.0.2", last)):
            self.assertIn(f"held to {tag}", out)
            self.assertIn(f"since {rev} at {new}", out)
        self.assertIn("Kiln.Api.1.0.0.nupkg", out)
        # A full release of the same mod API cannot be skipped, even with an older, valid SDK.
        original = sums.read_text()
        for proof in (original.replace(original[:64], "0" * 64), original + "0" * 64 + "  sdk/Kiln.Api.1.0.2.nupkg\n",
                      None):
            if proof is None:
                sums.unlink()
            else:
                sums.write_text(proof)
            code, out = self.release("1.0.3", "--resume", baseline=baseline)
            self.assertEqual(code, 1, out)
            self.assertNotIn("preflight: passed", out)

    def test_quick_fix_cannot_hide_a_missing_full_release_tag_or_name_another_commit(self):
        old = self.commit(tree("0.2.0-dev", "0.2.69"), tag="v0.2.0-dev.2")
        patch = self.commit(tree("0.2.0-dev", "0.2.69"), tag="v0.2.0-dev.4")
        directory = self.quick_fix("0.2.0-dev.4", old).parent.parent
        candidate = self.commit(tree("1.0.0-dev", "1.0.0"))
        with self.assertRaisesRegex(rg.Refused, "cannot confirm"):
            rg.predecessors(self.r.root, candidate, "1.0.0", releases=directory)
        self.quick_fix("0.2.0-dev.4", patch)
        row = ("managed", "Kiln.Api", "Kiln.A", "0.2.0-dev.3", "0.2.69")
        candidate = self.commit({rg.apihistory.LEDGER: rg.apihistory.render([row])})
        with self.assertRaisesRegex(rg.Refused, "0.2.0-dev.3.*missing release tag"):
            rg.predecessors(self.r.root, candidate, "1.0.0", releases=directory)

    def test_first_full_sdk_after_a_runtime_only_cutover(self):
        cut = self.history()
        self.r.git("tag", "v1.0.0")
        self.quick_fix("1.0.0", cut)
        self.commit(tree("1.0.1-dev", "1.0.0", {**FIRST_IDS, "items.icon": 3}))
        self.push()
        code, out = self.release("1.0.1", baseline=self.baseline())
        self.assertEqual(code, 0, out)
        self.assertIn("held to v1.0.0", out)
        self.assertIn("held to v0.2.0-dev.2", out)

    def test_same_commit_beta_sdk_cannot_stand_in_for_a_quick_fix_on_resume(self):
        cut = self.history()
        self.r.git("tag", "v1.0.0")
        self.r.git("tag", "v1.0.0-beta.2")
        self.commit(tree("1.0.1-dev", "1.0.0", {**FIRST_IDS, "items.icon": 3}))
        self.push()
        # No retained proof of the quick fix. The beta has a package, but the final release has none.
        beta = release_folder(self.tmp / "kiln-1.0.0-beta.2", "1.0.0", package_entries("1.0.0", "1.0.0", revision=cut))
        for package in (beta, feed_copy(beta)):
            with self.subTest(package=package):
                code, out = self.release("1.0.1", "--resume", baseline=package)
                self.assertEqual(code, 1, out)
                self.assertIn("beta folder", out)
        self.quick_fix("1.0.0", cut)
        code, out = self.release("1.0.1", "--resume", baseline=self.baseline())
        self.assertEqual(code, 0, out)
        self.assertIn("held to v0.2.0-dev.2", out)

    def test_reverting_the_ledger_cannot_hide_a_full_release_before_a_quick_fix(self):
        self.commit(tree("1.0.0-dev", "1.0.0"), tag="v1.0.0")
        row = ("managed", "Kiln.Api", "Kiln.A", "1.0.1", "1.0.0")
        patch = self.commit({**tree("1.0.2-dev", "1.0.0"), rg.apihistory.LEDGER: rg.apihistory.render([row])},
                            tag="v1.0.2")
        directory = self.quick_fix("1.0.2", patch).parent.parent
        candidate = self.commit({"VERSION": "1.0.3-dev\n", rg.apihistory.LEDGER: None})
        with self.assertRaisesRegex(rg.Refused, "1.0.1.*missing release tag"):
            rg.predecessors(self.r.root, candidate, "1.0.3", releases=directory)

    def test_a_trial_overlay_is_not_quick_fix_evidence(self):
        self.history()
        patch = self.commit(tree("1.0.0-dev", "1.0.0"), tag="v1.0.0")
        sums = self.quick_fix("1.0.0", patch)
        readme = sums.parent / "README.txt"
        readme.write_text(readme.read_text().replace(" (stable channel)",
                          " with build scripts from /tmp/trial (a test build, not a release) (stable channel)"))
        sums.write_text(f"{rg.sha256_file(readme)}  README.txt\n")
        with self.assertRaisesRegex(rg.Refused, "cannot confirm"):
            rg.launcher_only(sums.parent.parent, "v1.0.0", patch)

    def test_launcher_only_before_cutover_still_protects_published_registries(self):
        self.commit(tree("0.2.0-dev", "0.2.69"), tag="v0.2.0-dev.2")
        ids = {**FIRST_IDS, "items.icon": 3}
        patch = self.commit(tree("0.2.0-dev", "0.2.69", ids), tag="v0.2.0-dev.3")
        self.quick_fix("0.2.0-dev.3", patch)
        self.commit(tree("1.0.0-dev", "1.0.0", ids))
        self.push()
        baseline = self.baseline()
        code, out = self.release("1.0.0", baseline=baseline)
        self.assertEqual(code, 0, out)
        self.commit(tree("1.0.0-dev", "1.0.0"))
        code, out = self.release("1.0.0", "--resume", baseline=baseline)
        self.assertEqual(code, 1, out)
        self.assertIn("published ids changed or removed: items.icon", out)

    def test_stable_hotfix_while_a_newer_dev_is_out(self):
        # releasing.md documents --no-dev-channel when another line is already on dev.
        full = self.history()
        self.r.git("tag", "v1.0.0")
        self.commit(tree("1.1.0-dev", "1.1.0"), tag="v1.1.0-dev.1")
        self.r.git("checkout", "-q", "-b", "hotfix", full)
        self.commit(tree("1.0.1-dev", "1.0.0", {**FIRST_IDS, "items.icon": 3}))
        self.push()
        code, out = self.release("1.0.1", baseline=self.baseline("1.0.0", "1.0.0"))
        self.assertEqual(code, 0, out)
        self.assertIn("held to v1.0.0", out)

    def test_overlay_cannot_replace_the_checked_stable_export(self):
        self.history()
        overlay = self.tmp / "overlay"
        overlay.mkdir()
        code, out = self.release("1.0.0", baseline=self.baseline(), KILN_RELEASE_OVERLAY=str(overlay))
        self.assertEqual(code, 1, out)
        self.assertIn("KILN_RELEASE_OVERLAY", out)

    def test_the_stable_api_in_a_dev_release_is_held_to_it(self):
        self.commit(tree("0.2.0-dev", "0.2.69"), tag="v0.2.0-dev.2")
        self.commit(tree("0.2.0-dev", "1.0.0"))
        self.push()
        code, out = self.release("0.2.0-dev.3")
        self.assertEqual(code, 1, out)
        self.assertIn("the API gate's 1.0 rule applies", out)
        self.assertIn("KILN_API_BASELINE is not set", out)

    def test_the_selected_commit_is_what_is_compared(self):
        good = self.history()
        self.commit({LOCK: json.dumps({"ids": {"items": 1}}) + "\n"})  # HEAD drops a published id
        self.push()
        code, out = self.release("1.0.0", baseline=self.baseline())
        self.assertEqual(code, 1, out)
        self.assertIn("published ids changed or removed: items.name", out)
        code, out = self.release("1.0.0", "--commit", good, baseline=self.baseline())
        self.assertEqual(code, 0, out)
        self.assertIn(f"registries: {good[:10]} held to v0.2.0-dev.2", out)

    def test_resume_checks_the_baseline_again(self):
        self.history()
        pkg = self.baseline()
        copy = self.work / "preflight/release-guard/api-baseline" / pkg.name
        self.assertEqual(self.release("1.0.0", baseline=pkg)[0], 0)
        first = resume.digest(copy)
        # replaced at the same path (another build of that release): the copy and its digest follow it
        sums = pkg.parent.parent / "SHA256SUMS"
        entries = package_entries("0.2.0-dev.2", "0.2.69", revision=self.r.git("rev-parse", "v0.2.0-dev.2"))
        write_nupkg(pkg, {**entries, "kiln/lib/Kiln.Extra.dll": dll("0.2.0-dev.2", name="Kiln.Extra")})
        code, out = self.release("1.0.0", "--resume", baseline=pkg)
        self.assertEqual(code, 1, out)  # the release folder's SHA256SUMS does not list these bytes
        self.assertIn("is not the package", out)
        sums.write_text(f"{hashlib.sha256(pkg.read_bytes()).hexdigest()}  sdk/{pkg.name}\n")
        code, out = self.release("1.0.0", "--resume", baseline=pkg)
        self.assertEqual(code, 0, out)
        self.assertNotEqual(resume.digest(copy), first)
        # gone, or no longer set, on a resumed run: refused
        for baseline in (None, self.tmp / "gone.nupkg"):
            with self.subTest(baseline=baseline):
                code, out = self.release("1.0.0", "--resume", baseline=baseline)
                self.assertEqual(code, 1, out)
                self.assertNotIn("preflight: passed", out)

    def test_0x_keeps_its_rules(self):
        self.commit(tree("0.2.0-dev", "0.2.70"))
        self.push()
        code, out = self.release("0.2.0-dev.3")
        self.assertEqual(code, 0, out)
        self.assertIn("WARNING: no previous v* tag", out)
        self.assertIn("WARNING: KILN_API_BASELINE is not set", out)
        self.assertNotIn("release-guard:", out)
        self.assertNotIn("stable release", out)
        # a 0.x baseline is taken as given (no identity check, no copy), and a failed fetch only warns
        other = self.baseline("0.2.0-dev.1", "0.2.68")
        self.r.git("remote", "set-url", "origin", str(self.tmp / "gone.git"))
        code, out = self.release("0.2.0-dev.3", baseline=other)
        self.assertEqual(code, 0, out)
        self.assertIn(f"API compat gate: pack.sh compares the SDK's assemblies with {other}", out)
        self.assertIn("could not fetch tags", out)
        self.assertFalse((self.work / "preflight/release-guard").exists())

    def test_test_builds_and_launcher_only_keep_their_rules(self):
        self.history()
        for args in (("--beta", "1"), ("--launcher-only",)):
            with self.subTest(args=args):
                code, out = self.release("1.0.0", *args)
                self.assertEqual(code, 0, out)
                self.assertNotIn("release-guard:", out)
                self.assertIn("WARNING: KILN_API_BASELINE is not set", out)
        code, out = self.release("1.0.0", "--worktree", "--out", self.tmp / "trial" / "kiln-1.0.0")
        self.assertEqual(code, 0, out)
        self.assertNotIn("release-guard:", out)

    def test_resume_rechecks_the_export_that_will_run_pack(self):
        # Exercise release.sh's real export stamp and reuse decision in isolation. The source archive
        # and file list can both be intact while the cached build tree differs from the guarded commit.
        src = self.work / "src"
        headers = ("native/core/abi/game_functions/common.g.h", "native/core/src/gate_schema.g.h",
                   "native/services/content/registry/schema.g.h")
        for name in (*headers, "managed/Kiln.Sdk/pack.sh", "schema/registry/ids.lock.json", "tools/release/apicompat.sh",
                     "tools/release/apicompat-report/Program.cs", "crates/kiln-manage/src/profile.rs"):
            path = src / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text("original")
        (self.work / "stamps").mkdir()
        (self.work / "src-files").write_text("list")
        (self.work / "source").mkdir()
        text = (HERE / "release.sh").read_text()
        decide = text[text.index("export_key=$stamps/export.key"):text.index("# source_tarball PARENT")]
        stamp = text[text.index('if [[ $export_mode != reuse ]] && ((!worktree)); then'):text.index("export KILN_OUT=$work/out CARGO_TARGET_DIR")]
        def mode(write=False, rev="a"):
            script = ('set -eu\nresume=1 stable_release=1 version=1.0.0 worktree=0 overlay_sum=""\n'
                      'src=$work/src stamps=$work/stamps\nresume_py() { python3 -I "$lib/resume.py" "$@"; }\n'
                      'die() { echo "$*" >&2; exit 1; }\n' + decide + (stamp if write else "") + 'echo "$export_mode"')
            return subprocess.run(["bash", "-c", script], check=True, text=True, capture_output=True, env={
                "PATH": os.environ["PATH"], "lib": str(HERE / "lib"), "work": str(self.work), "full": rev
            }).stdout.strip()
        self.assertEqual(mode(write=True), "full")
        self.assertEqual(mode(), "reuse")
        self.assertEqual(mode(rev="b"), "sync")
        pack = src / "managed/Kiln.Sdk/pack.sh"
        pack.write_text("changed")
        self.assertEqual(mode(), "full")
        self.assertEqual(mode(rev="b"), "full")
        pack.write_text("original")
        for name in headers:
            with self.subTest(name=name):
                (src / name).write_text("changed")
                self.assertEqual(mode(), "full")
                self.assertEqual(mode(rev="b"), "full")
            (src / name).write_text("original")
        (self.work / "stamps/export.pending").write_text(json.dumps({
            "base": "a", "commit": "b", "key": resume.read_stamp(self.work, "export")["key"], "paths": ["managed/x"]}))
        self.assertEqual(mode(), "full")

    def test_the_check_runs_before_the_gate_and_the_sdk_stamp_digests_the_copy(self):
        script = (HERE / "release.sh").read_text(encoding="utf-8")
        found = script.index('prev=$(previous_release "$full" "$channel")')
        check = script.index('python3 -I "$lib/release_guard.py" check')
        exported = script.index("export KILN_API_BASELINE=$stable_baseline")
        self.assertLess(found, check)
        self.assertIn('"$here/api-gate.sh" version-rule "$gate_old" "${gate_new[@]}"', script)
        self.assertIn('${gate_old:+"$gate_old.."}"$full"', script)
        # the candidate is release.sh's own export of the selected commit (export_tree: git archive "$full")
        self.assertLess(script.index("export_tree() {"), script.index('export_tree "$guard/candidate"'))
        self.assertLess(script.index('export_tree "$guard/candidate"'), check)
        self.assertLess(exported, script.index('"$here/api-gate.sh" removed "$gate_old"'))
        self.assertLess(exported, script.index("if [[ -n ${KILN_API_BASELINE:-} ]]; then\n  b=$(realpath"))
        self.assertLess(exported, script.index('baseline_sum=$(resume_py digest "$KILN_API_BASELINE")'))


if __name__ == "__main__":
    unittest.main()
