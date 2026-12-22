#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""A test build's SDK (docs/kiln/launcher/releasing.md, "A test build's SDK"), offline: lib/beta_sdk.py's refusals on
made-up release folders, publish.sh --sdk-site as a dry run and against stand-ins for ssh, rsync, gh and curl (the
server is a folder here), and what must not move for a test build. The private words here are made up: the real list is
in no file of the repository.

    python3 -I tools/release/test_beta_sdk.py
"""
import hashlib
import io
import json
import os
import re
import shutil
import subprocess
import sys
import unittest
import zipfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
sys.path.insert(0, str(HERE / "lib"))
import test_beta  # noqa: E402
import beta_sdk  # noqa: E402

BASE, BETA = "1.0.0", 2
NAME = f"{BASE}-beta.{BETA}"
STAMP = f"{BASE}+20261222.abc1234.beta.{BETA}"
WORDS = "# made-up words\nZorblat\nQuux Vault\ngnarl.example\nK widget\n"


def zipped(members):
    out = io.BytesIO()
    with zipfile.ZipFile(out, "w") as z:
        for name, data in members.items():
            z.writestr(name, data)
    return out.getvalue()


def nupkg(pid, version, members=None, depends=()):
    deps = "".join(f'<dependency id="{i}" version="{r}" />' for i, r in depends)
    spec = (f'<?xml version="1.0" encoding="utf-8"?><package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">'
            f"<metadata><id>{pid}</id><version>{version}</version><authors>t</authors><description>d</description>"
            f"<dependencies>{deps}</dependencies></metadata></package>")
    return zipped({f"{pid}.nuspec": spec, **(members or {})})


def assembly(stamp):
    """Bytes holding the "Kiln.Build" attribute as a .NET assembly stores it, and a UTF-16 string literal."""
    attr = b"\x01\x00\x0aKiln.Build" + bytes([len(stamp)]) + stamp.encode() + b"\0\0" if stamp else b""
    return b"MZ\0\0" + attr + "a plain string literal".encode("utf-16-le")


def template(version):
    return json.dumps({"symbols": {"kilnSdkVersion": {"type": "parameter", "defaultValue": version}}})


def sdk_parts(v=NAME, stamp=STAMP, **change):
    """The SDK's packages of a test build, by name; `change` replaces one's arguments."""
    parts = {
        "Kiln.Api": dict(members={"ref/net10.0/Kiln.Api.dll": assembly(stamp), "ref/net10.0/Kiln.Api.xml": "<doc>Api docs</doc>"}),
        "Kiln.Sdk": dict(members={"Sdk/Sdk.props": "<Project/>",
                                  "Sdk/Kiln.Version.props": f"<Project><PropertyGroup><KilnSdkVersion>{v}</KilnSdkVersion></PropertyGroup></Project>"}),
        "Kiln.Templates": dict(members={"content/templates/kiln-mod/.template.config/template.json": template(v)}),
        "Kiln.TestKit": dict(members={"lib/net10.0/Kiln.TestKit.dll": b"MZ"}, depends=[("Kiln.Api", f"[{v}]")]),
    }
    for pid, args in change.items():
        parts[pid.replace("_", ".")].update(args)
    return {pid: nupkg(pid, args.pop("version", v), **args) for pid, args in parts.items()}


class BetaFolder(test_beta.Folders):
    """A release folder of test build 2 of 1.0.0, with an SDK as release.sh leaves it."""

    def setUp(self):
        super().setUp()
        self.words = self.tmp / "private-words.txt"
        self.words.write_text(WORDS)
        (self.tmp / "home").mkdir()
        # never the list or the settings of who runs this
        self.env.update(HOME=str(self.tmp / "home"), KILN_PRIVATE_WORDS=str(self.words))

    def beta_folder(self, parts=None, version=BASE, beta=BETA, runtime=STAMP, feed=True):
        d = self.folder(version, beta=beta)
        name = f"{version}-beta.{beta}"
        shutil.rmtree(d / "sdk")
        (d / "sdk/api").mkdir(parents=True)
        for pid, data in (parts or sdk_parts()).items():
            v = re.search(rb"<version>([^<]*)</version>", zipfile.ZipFile(io.BytesIO(data)).read(f"{pid}.nuspec")).group(1).decode()
            (d / f"sdk/{pid}.{v}.nupkg").write_bytes(data)
        (d / "sdk/api/index.html").write_text("<html>Reference</html>")
        (d / f"sdk/kiln-library-examples-{version}.zip").write_bytes(
            zipped({"examples/A/A.csproj": f'<Project Sdk="Kiln.Sdk/{name}" />'}))
        (d / "sdk/kiln").write_bytes(b"\x7fELF a program: Zorblat is in it")
        (d / f"sdk/kiln-mcp-data-{name}.zip").write_bytes(zipped({"wiki/page.md": "Wiki"}))
        (d / "samples/hello-1.0.0.zip").write_bytes(zipped({"hello/kiln.mod.json": "{}"}))
        (d / f"runtime/kiln-runtime-{version}.zip").write_bytes(zipped({"kiln-runtime.json": json.dumps({"version": runtime})}))
        if feed:
            self.build_feed(d, name)
        self.sums(d)
        return d

    def build_feed(self, d, name):
        r = test_beta.run(sys.executable, "-I", HERE / "lib/feed.py", "build", "--out", d / "sdk/feed", "--base-url",
                          f"https://frostdev.io/kiln/downloads/{name}/sdk/feed/", d / "sdk")
        self.assertEqual(r.returncode, 0, r.stderr)

    def sums(self, d):
        r = test_beta.run(sys.executable, "-I", HERE / "lib/release.py", "sums", d)
        self.assertEqual(r.returncode, 0, r.stderr)

    def tool(self, *args, **env):
        return test_beta.run(sys.executable, "-I", self.repo / "tools/release/lib/beta_sdk.py", *args, cwd=self.repo,
                             env=dict(self.env, **env))


class Versions(BetaFolder):
    def refused(self, d, *why):
        r = self.tool("versions", d, "--name", NAME)
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        for w in why:
            self.assertIn(w, r.stderr)

    def test_the_test_builds_own_sdk_passes(self):
        r = self.tool("versions", self.beta_folder(), "--name", NAME)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn(f"are {NAME}'s own", r.stdout)

    def test_nothing_takes_the_releases_number(self):
        props = f"<Project><PropertyGroup><KilnSdkVersion>{BASE}</KilnSdkVersion></PropertyGroup></Project>"
        cases = [
            (dict(parts=sdk_parts(Kiln_Api={"version": BASE})), f"Kiln.Api is version {BASE}, not {NAME}"),
            (dict(parts=sdk_parts(Kiln_TestKit={"depends": [("Kiln.Api", f"[{BASE}]")]})), f"depends on Kiln.Api [{BASE}]"),
            (dict(parts=sdk_parts(Kiln_TestKit={"depends": [("Kiln.Api", "")]})), "(any version)"),
            (dict(parts=sdk_parts(Kiln_Sdk={"members": {"Sdk/Kiln.Version.props": props}})), "would restore another Kiln.Api"),
            (dict(parts=sdk_parts(Kiln_Templates={"members": {"content/templates/kiln-mod/.template.config/template.json": template(BASE)}})),
             f"defaults to Kiln.Sdk {BASE}"),
            (dict(parts=sdk_parts(stamp=f"{BASE}+20261222.abc1234")), f"does not name beta {BETA}"),
            (dict(parts=sdk_parts(stamp=f"{BASE}+20261222.abc1234.beta.{BETA + 1}")), f"does not name beta {BETA}"),
            (dict(parts=sdk_parts(stamp="")), "no build stamp"),
            (dict(parts={k: v for k, v in sdk_parts().items() if k != "Kiln.Templates"}), "no kiln.templates package"),
            (dict(runtime=f"{BASE}+20261222.abc1234"), "kiln-runtime-1.0.0.zip: version"),
        ]
        for kwargs, why in cases:
            with self.subTest(why=why):
                d = self.beta_folder(**kwargs)
                self.refused(d, why)
                shutil.rmtree(d)

    def test_the_examples_name_the_beta(self):
        d = self.beta_folder()
        (d / f"sdk/kiln-library-examples-{BASE}.zip").write_bytes(zipped({
            "examples/A/A.csproj": f'<Project Sdk="Kiln.Sdk/{BASE}" />',
            "examples/B/B.csproj": f'<PackageReference Include="Kiln.TestKit" Version="{BASE}" />',
        }))
        self.refused(d, "A.csproj: names Kiln 1.0.0", "B.csproj: names Kiln 1.0.0")

    def test_the_feed_lists_only_the_beta(self):
        d = self.beta_folder()
        index = d / "sdk/feed/flatcontainer/kiln.api/index.json"
        index.write_text(json.dumps({"versions": [BASE, NAME]}))
        self.refused(d, "the feed lists")

    def test_only_a_test_builds_name_is_checked(self):
        d = self.beta_folder()
        for name in (BASE, "0.2.0-dev.29-beta.3", f"{BASE}-beta.0", "1.0.0-rc.1"):
            r = self.tool("versions", d, "--name", name)
            self.assertEqual(r.returncode, 2, (name, r.stderr))


class PrivateWords(BetaFolder):
    def words_run(self, d, **env):
        return self.tool("words", d, "--repo", self.repo, **env)

    def test_a_clean_folder_passes_and_the_programs_are_not_packed_text(self):
        r = self.words_run(self.beta_folder())  # sdk/kiln holds "Zorblat"
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("none holds a private word", r.stdout)

    def test_no_list_no_upload(self):
        d = self.beta_folder()
        r = self.words_run(d, KILN_PRIVATE_WORDS=str(self.tmp / "nothing.txt"))
        self.assertEqual(r.returncode, 2, r.stderr)
        self.assertIn("no list of private words", r.stderr)
        # without the setting: ~/.config/kiln-release/private-words.txt, which is not there either
        env = {k: v for k, v in self.env.items() if k != "KILN_PRIVATE_WORDS"}
        r = test_beta.run(sys.executable, "-I", self.repo / "tools/release/lib/beta_sdk.py", "words", d, cwd=self.repo, env=env)
        self.assertEqual(r.returncode, 2, r.stderr)
        self.assertIn(".config/kiln-release/private-words.txt", r.stderr)
        # and found there
        at = self.tmp / "home/.config/kiln-release/private-words.txt"
        at.parent.mkdir(parents=True)
        at.write_text(WORDS)
        r = test_beta.run(sys.executable, "-I", self.repo / "tools/release/lib/beta_sdk.py", "words", d, cwd=self.repo, env=env)
        self.assertEqual(r.returncode, 0, r.stderr)

    def test_a_list_that_checks_nothing_or_is_in_the_repository_is_refused(self):
        d = self.beta_folder()
        for text, why in (("", "holds no term"), ("# only comments\n\n", "holds no term"), ("Zorblat\n!\n", "line 2 holds no word"),
                          ("...\n", "line 1 holds no word"), ("!Zorblat\n", "holds no term")):
            self.words.write_text(text)
            r = self.words_run(d)
            self.assertEqual(r.returncode, 2, (text, r.stderr))
            self.assertIn(why, r.stderr, text)
        inside = self.repo / "tools/release/words.txt"
        inside.write_text(WORDS)
        r = self.words_run(d, KILN_PRIVATE_WORDS=str(inside))
        self.assertEqual(r.returncode, 2, r.stderr)
        self.assertIn("inside the repository", r.stderr)

    def test_a_word_is_found_wherever_it_is_packed(self):
        xml = {"ref/net10.0/Kiln.Api.dll": assembly(STAMP), "ref/net10.0/Kiln.Api.xml": "<doc>\nSee the Quux-Vault page.\n</doc>"}
        # as .NET's #US heap holds them: the last string's end byte, this one's length, its UTF-16 text
        entry = b"\x00\x19" + "zorblat mode".encode("utf-16-le") + b"\x00"
        literal = assembly(STAMP) + entry
        odd = assembly(STAMP) + b"\0" * (1 - len(assembly(STAMP)) % 2) + entry
        cases = [
            ("an XML doc", lambda: self.beta_folder(parts=sdk_parts(Kiln_Api={"members": xml})), "Kiln.Api.xml: line 2", 3),
            ("a string literal of an assembly", lambda: self.beta_folder(parts=sdk_parts(Kiln_Api={"members": {"lib/net10.0/Kiln.Api.dll": literal}})),
             "Kiln.Api.dll", 2),
            ("a literal at an odd offset", lambda: self.beta_folder(parts=sdk_parts(Kiln_Api={"members": {"lib/net10.0/Kiln.Api.dll": odd}})),
             "Kiln.Api.dll", 2),
            ("a template", lambda: self.beta_folder(parts=sdk_parts(Kiln_Templates={"members": {
                "content/templates/kiln-mod/.template.config/template.json": template(NAME),
                "content/templates/kiln-mod/Mod.cs": "// ZORBLATs are next\n"}})), "Mod.cs: line 1", 2),
        ]
        for what, make, where, line in cases:
            with self.subTest(what=what):
                d = make()
                r = self.words_run(d)
                self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
                self.assertIn(where, r.stderr)
                self.assertIn(f"holds the word on line {line} of the list", r.stderr)
                # named by its line in the list, not by itself
                self.assertNotRegex(r.stderr.lower(), r"zorblat|quux")
                shutil.rmtree(d)

    def test_api_pages_samples_archives_and_file_names_are_checked(self):
        def page(d):
            (d / "sdk/api/index.html").write_text("<p>gnarl.example</p>")

        def sample(d):
            (d / "samples/hello-1.0.0.zip").write_bytes(zipped({"hello/inner.zip": zipped({"notes.txt": "Zorblat"})}))

        def file_name(d):
            (d / "sdk/api/quux vault.html").write_text("x")

        def member_name(d):
            (d / "samples/hello-1.0.0.zip").write_bytes(zipped({"hello/zorblat.txt": "x"}))

        def wiki(d):
            (d / f"sdk/kiln-mcp-data-{NAME}.zip").write_bytes(zipped({"wiki/page.md": "the K widgets"}))

        for change, where in ((page, "sdk/api/index.html"), (sample, "inner.zip!notes.txt"), (file_name, "quux vault.html"),
                              (member_name, "hello/zorblat.txt"), (wiki, "wiki/page.md")):
            with self.subTest(where=where):
                d = self.beta_folder()
                change(d)
                r = self.words_run(d)
                self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
                self.assertIn(where, r.stderr)
                shutil.rmtree(d)

    def test_an_archive_it_cannot_open_is_refused(self):
        d = self.beta_folder()
        (d / "samples/hello-1.0.0.zip").write_bytes(b"PK\x03\x04 not a zip at all")
        r = self.words_run(d)
        self.assertEqual(r.returncode, 2, r.stderr)
        self.assertIn("cannot be opened", r.stderr)

    def test_whole_words_any_case_and_allowed_phrases(self):
        d = self.beta_folder()
        page = d / "sdk/api/index.html"
        # not the terms: part of a longer word, or the words apart
        page.write_text("SDK widgets, zorblatty, AZorblat, Quux in the Vault, gnarlXexample")
        r = self.words_run(d)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        page.write_text("see assets.gnarl.example/api and Gnarl.Example")
        self.words.write_text(WORDS + "!assets.gnarl.example\n")
        r = self.words_run(d)
        self.assertEqual(r.returncode, 1, r.stderr)  # the second one is not the allowed phrase
        page.write_text("see assets.gnarl.example/api")
        r = self.words_run(d)
        self.assertEqual(r.returncode, 0, r.stderr)

    def test_a_name_that_is_also_ordinary_words(self):
        """A line "=term": only with its capitals as written."""
        d = self.beta_folder()
        page = d / "sdk/api/index.html"
        self.words.write_text("=Plain Desk\n")
        page.write_text("at a plain desk, a Plain desk, PLAIN DESK; plain_desk in the API, and PlainDesk")
        r = self.words_run(d)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        for text in ("Unlike Plain Desk, this", "two Plain-Desks", "see Plain_Desk"):
            page.write_text(text)
            r = self.words_run(d)
            self.assertEqual(r.returncode, 1, (text, r.stderr))
            self.assertIn("holds the word on line 1 of the list", r.stderr)
        self.words.write_text("= \n")
        r = self.words_run(d)
        self.assertEqual(r.returncode, 2, r.stderr)
        self.assertIn("line 1 holds no word", r.stderr)

    def test_the_quick_look_misses_nothing_the_patterns_find(self):
        """The patterns run only where the quick look says so: also for letters that IGNORECASE takes for ASCII ones."""
        sys.path.insert(0, str(HERE / "lib"))
        import beta_sdk
        at = self.tmp / "list.txt"
        at.write_text("Quick Silo\nK widgets\n=Plain Desk\ngnarl.example\n!quick silo door\n")
        terms, allowed = beta_sdk.load_words(at, None)
        texts = ["quick silo", "QUICK_SILOS", "qu\u0131ck \u017f\u0130lo", "\u212a-widget\u017f", "k\nwidgets", "Plain Desk",
                 "plain desk", "a quick silo door", "a quick silo door, a quick silo", "Gnarl.Example", "gnarl-example", "silo quick", ""]
        for text in texts:
            with self.subTest(text=text):
                spans = [m.span() for a in allowed for m in a.finditer(text)]
                want = [n for n, p, _ in terms
                        if any(not any(lo <= m.start() and m.end() <= hi for lo, hi in spans) for m in p.finditer(text))]
                w = beta_sdk.Words(terms, allowed)
                w.text("page", text)
                self.assertEqual([int(h.split(" of the list")[0].rsplit(" ", 1)[1]) for h in w.hits], want)
        # the texts above do reach the patterns
        self.assertTrue(terms[0][1].search("qu\u0131ck \u017f\u0130lo"))
        self.assertTrue(terms[1][1].search("\u212a-widget\u017f"))

    def test_the_shipped_tools_name_no_private_word(self):
        """The list is nowhere in the repository: its default is a file in the owner's settings folder."""
        src = (HERE / "lib/beta_sdk.py").read_text()
        self.assertIn('DEFAULT_WORDS = "~/.config/kiln-release/private-words.txt"', src)


class OneNumberOneSdk(BetaFolder):
    """lib/beta_sdk.py same, on listings as publish.sh gets them from the server."""

    def listing(self, sdk, change=None, end=True):
        lines = {p.relative_to(sdk).as_posix(): hashlib.sha256(p.read_bytes()).hexdigest() for p in sdk.rglob("*") if p.is_file()}
        if change:
            change(lines)
        f = self.tmp / "listing"
        f.write_text("".join(f"{h}  ./{rel}\n" for rel, h in lines.items()) + ("END-OF-LIST\n" if end else ""))
        return f

    def same(self, sdk, f):
        return self.tool("same", sdk, "--listing", f, "--name", NAME)

    def test_a_part_of_the_same_files_goes_on(self):
        sdk = self.beta_folder() / "sdk"
        for change in (None, lambda d: d.clear(), lambda d: [d.pop(k) for k in list(d)[::2]],
                       lambda d: d.update({"api/.index.html.Ab3dE9": "0" * 64, f".Kiln.Sdk.{NAME}.nupkg.q1W2e3": "1" * 64})):
            r = self.same(sdk, self.listing(sdk, change))
            self.assertEqual(r.returncode, 0, r.stderr)

    def test_other_bytes_or_other_files_are_refused(self):
        sdk = self.beta_folder() / "sdk"
        for change, why in ((lambda d: d.update({f"Kiln.Sdk.{NAME}.nupkg": "0" * 64}), "other bytes"),
                            (lambda d: d.update({"Kiln.Old.nupkg": "0" * 64}), "Kiln.Old.nupkg: not in this folder"),
                            (lambda d: d.update({"api/.other.html.Ab3dE9": "0" * 64}), "not in this folder")):
            r = self.same(sdk, self.listing(sdk, change))
            self.assertEqual(r.returncode, 1, r.stderr)
            self.assertIn(why, r.stderr)
            self.assertIn("build the next beta number", r.stderr)

    def test_a_cut_or_odd_listing_is_no_answer(self):
        sdk = self.beta_folder() / "sdk"
        r = self.same(sdk, self.listing(sdk, end=False))
        self.assertEqual(r.returncode, 2, r.stderr)
        self.assertIn("cut off", r.stderr)
        f = self.tmp / "listing"
        for text in ("", "sha256sum: x: Permission denied\nEND-OF-LIST\n"):
            f.write_text(text)
            self.assertEqual(self.same(sdk, f).returncode, 2, text)


class Publish(BetaFolder):
    def publish(self, d, *args, **kw):
        return self.script("publish.sh", d, "--host", "example-host", *args, **kw)

    def test_a_test_build_keeps_sdk_out_without_sdk_site(self):
        r = self.publish(self.beta_folder(), "--dry-run")
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("--exclude /sdk/", r.stdout)
        self.assertNotIn("would check: example-host:", r.stdout)

    def test_sdk_site_puts_the_sdk_under_the_betas_folder_and_moves_nothing_else(self):
        # what /kiln/api/ and the MCP data would be moved with
        (self.repo / "tools/docs-site").mkdir(parents=True, exist_ok=True)
        shutil.copy(HERE.parent / "docs-site/latest.py", self.repo / "tools/docs-site/latest.py")
        d = self.beta_folder()
        r = self.publish(d, "--dry-run", "--sdk-site")
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        out = r.stdout
        self.assertIn(f"would check: example-host:/opt/frostdev-downloads/kiln/downloads/{NAME}/sdk/ is not there, or holds these files only", out)
        self.assertNotIn("--exclude /sdk/", out)
        rsync = next(l for l in out.splitlines() if l.startswith("would run: rsync") and "--exclude" in l)
        self.assertTrue(rsync.endswith(f"example-host:/opt/frostdev-downloads/kiln/downloads/{NAME}/"), rsync)
        self.assertLess(out.index("sdk/ is not there"), out.index("would run: rsync"))
        # never the latest API reference, the hosted MCP data, the roadmap or site, a stable or dev channel, a NuGet or
        # package registry, or Nexus
        for never in ("/opt/frostdev-downloads/kiln/api", "kiln/mcp", "current.zip", "roadmap.py", "== Roadmap", "updates/dev", "updates/stable",
                      "updates-dev", "--latest", "nuget", "nexus.py", "api-gate"):
            self.assertNotIn(never, out, never)
        # a release with --sdk-site is as before: no list needed, /kiln/api/ and the MCP data move
        full = self.folder("0.2.0-dev.29")
        (full / "sdk/api").mkdir()
        (full / "sdk/api/index.html").write_text("x")
        (full / "sdk/kiln-mcp-data-0.2.0-dev.29.zip").write_bytes(b"PK")
        self.sums(full)
        r = self.publish(full, "--dry-run", "--sdk-site", env={"KILN_PRIVATE_WORDS": "/nonexistent"})
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("downloads/0.2.0-dev.29/sdk/api", r.stdout)
        self.assertIn("current.zip", r.stdout)

    def script(self, name, *args, env=None, stdin=None):
        return subprocess.run(["bash", str(self.repo / "tools/release" / name), *map(str, args)], cwd=self.repo,
                              env=dict(self.env, **(env or {})), capture_output=True, text=True, input=stdin)

    def refused(self, d, why, code=None, **env):
        """--sdk-site refused, before any remote command."""
        r = self.publish(d, "--dry-run", "--sdk-site", env=env)
        self.assertNotEqual(r.returncode, 0, r.stdout + r.stderr)
        if code is not None:
            self.assertEqual(r.returncode, code, r.stderr)
        self.assertIn(why, r.stderr)
        self.assertNotIn("would run:", r.stdout)

    def test_sdk_site_is_refused_before_anything_is_uploaded(self):
        d = self.beta_folder()
        self.refused(d, "no list of private words", code=2, KILN_PRIVATE_WORDS=str(self.tmp / "gone.txt"))
        (d / "sdk/api/index.html").write_text("Zorblat")
        self.sums(d)
        self.refused(d, "private words in files that would become public", code=1)
        shutil.rmtree(d)
        d = self.beta_folder(parts=sdk_parts(v=BASE), feed=False)  # packages of the release's number
        self.refused(d, f"is version {BASE}, not {NAME}", code=1)
        shutil.rmtree(d)
        d = self.beta_folder()
        shutil.rmtree(d / "sdk")
        self.sums(d)
        self.refused(d, "no sdk/", code=2)
        # a dev release's test build carries the release's own package version
        dev = self.folder("0.2.0-dev.29", beta=3)
        self.refused(dev, "it never goes up", code=2)

    def stand_ins(self):
        """ssh runs its command here, the "server" being a folder; rsync, gh and curl only answer."""
        bin_dir, server, log = self.tmp / "bin", self.tmp / "server", self.tmp / "calls"
        bin_dir.mkdir()
        server.mkdir()
        d = self.beta_folder()
        sizes = "".join(f"{f.stat().st_size} {f.name}\n" for f in sorted((d / "runtime").glob(f"kiln-runtime-{BASE}.*")))
        (self.tmp / "assets").write_text(sizes)
        tools = {
            "ssh": 'echo "ssh $*" >>"$CALLS"; [[ -z ${SSH_FAILS:-} ]] || exit 255; shift; exec bash -c "$*"',
            "rsync": 'echo "rsync $*" >>"$CALLS"',
            "curl": 'echo "curl $*" >>"$CALLS"',
            "gh": 'echo "gh $*" >>"$CALLS"; case "$*" in *isDraft*) echo true ;; *assets*) cat "$ASSETS" ;; *) exit 1 ;; esac',
        }
        for name, body in tools.items():
            (bin_dir / name).write_text(f"#!/usr/bin/env bash\n{body}\n")
            (bin_dir / name).chmod(0o755)
        env = {"PATH": f"{bin_dir}{os.pathsep}{self.env['PATH']}", "KILN_RELEASE_DIR": str(server), "CALLS": str(log),
               "ASSETS": str(self.tmp / "assets")}
        return d, server / "downloads" / NAME / "sdk", log, env

    def upload(self, d, log, env):
        """publish.sh for real against the stand-ins: the upload is agreed to, the publication is not."""
        log.write_text("")
        r = self.publish(d, "--sdk-site", env=env, stdin="y\nn\n")
        return r, log.read_text()

    def test_the_same_number_is_never_two_sdks(self):
        d, remote, log, env = self.stand_ins()
        r, calls = self.upload(d, log, env)  # nothing there yet
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("the server holds nothing else", r.stdout)
        self.assertIn(f"rsync -a --chmod=D755,F644 --exclude updates/", calls)
        self.assertNotIn("--exclude /sdk/", calls)
        shutil.copytree(d / "sdk", remote)  # the same files up already, or a part of them: a rerun goes on
        r, calls = self.upload(d, log, env)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("rsync ", calls)
        (remote / "api/index.html").unlink()
        r, calls = self.upload(d, log, env)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        # another build of this number: refused, nothing sent
        for change in (lambda: (remote / f"Kiln.Sdk.{NAME}.nupkg").write_bytes(b"another build"),
                       lambda: (remote / "Kiln.Extra.nupkg").write_bytes(b"x")):
            shutil.rmtree(remote)
            shutil.copytree(d / "sdk", remote)
            change()
            r, calls = self.upload(d, log, env)
            self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
            self.assertIn("One number is never two SDKs", r.stderr)
            self.assertIn("nothing was uploaded", r.stderr)
            self.assertNotIn("rsync ", calls)
            self.assertNotIn("mkdir", calls)
        # nobody knows what is there: nothing sent
        shutil.rmtree(remote)
        r, calls = self.upload(d, log, dict(env, SSH_FAILS="1"))
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("cannot read", r.stderr)
        self.assertNotIn("rsync ", calls)
        # sdk is a file, not a folder: not "nothing there"
        remote.parent.mkdir(parents=True, exist_ok=True)
        remote.write_text("x")
        r, calls = self.upload(d, log, env)
        self.assertNotEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertNotIn("rsync ", calls)


class ReleaseScripts(unittest.TestCase):
    """The parts of release.sh that decide the versions, run alone (the script itself builds for an hour)."""

    def setUp(self):
        self.src = (HERE / "release.sh").read_text()

    def bash(self, script, **env):
        return subprocess.run(["bash", "-euo", "pipefail", "-c", script], capture_output=True, text=True,
                              env={"PATH": os.environ["PATH"], **env})

    def test_the_sdks_version_and_the_build_stamps_number(self):
        block = re.search(r'^sdk_release=\$version beta_sdk=""\nunset KILN_BUILD_BETA\n.*\n', self.src, re.M).group(0)
        for version, beta, want in (("1.0.0", "2", "1.0.0-beta.2|1|2"), ("1.0.0", "", "1.0.0||unset"),
                                    ("0.2.0-dev.33", "3", "0.2.0-dev.33||unset"), ("0.2.0-dev.33", "", "0.2.0-dev.33||unset")):
            name = f"{version}-beta.{beta}" if beta else version
            r = self.bash(f'version={version} beta={beta} name={name}\n{block}echo "$sdk_release|$beta_sdk|${{KILN_BUILD_BETA-unset}}"',
                          KILN_BUILD_BETA="9")  # the caller's is never taken
            self.assertEqual(r.stdout.strip(), want, (version, beta, r.stderr))
        self.assertIn("\nexport KILN_SDK_VERSION=$sdk_release\n", self.src)
        self.assertIn('rm -rf -- "$NUGET_PACKAGES"/kiln.*/"${sdk_release,,}"', self.src)
        # it reaches the builds in the Linux container and on kiln-win1
        self.assertIn("--env KILN_BUILD_BETA", self.src)
        self.assertIn("$env:KILN_BUILD_BETA = '$(esc \"${KILN_BUILD_BETA:-}\")'", (HERE / "lib/remote-win1.sh").read_text().replace("\\$", "$"))

    def test_a_test_build_ships_no_api(self):
        block = re.search(r'^if \(\(worktree\)\); then\n  note "API record:.*?^fi\n', self.src, re.M | re.S).group(0)
        stubs = ('note() { echo "$*"; }; step() { :; }; resume_py() { echo "resume $1"; return 1; }; git() { :; }\n'
                 'results=("PASS  x") worktree=0 checks=1 version=1.0.0 name=1.0.0-beta.2 full=abc work=/w stamps=/w repo=/r\n'
                 'here=$PWD_STUB api_index=x api_index_xml= api_moved=0 log=/dev/null\n')
        for channel, ships in (("beta", False), ("stable", True)):
            d = Path(os.environ.get("TMPDIR", "/tmp")) / f"kiln-api-stub-{os.getpid()}-{channel}"
            d.mkdir(exist_ok=True)
            try:
                (d / "api-gate.sh").write_text('#!/usr/bin/env bash\necho "PROMOTE $*"\n')
                (d / "api-gate.sh").chmod(0o755)
                r = self.bash(stubs + f"channel={channel}\n{block}", PWD_STUB=str(d))
                self.assertEqual(r.returncode, 0, r.stderr)
                self.assertEqual("PROMOTE" in r.stdout, ships, (channel, r.stdout))
            finally:
                shutil.rmtree(d, ignore_errors=True)


if __name__ == "__main__":
    unittest.main()
