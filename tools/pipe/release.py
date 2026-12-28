#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""One release: its data file, the private file, its ledger, its hold, its receipt's id. `pipe` and the publish steps share this.

The steps' scripts start it as a program:
  release.py shell [VERSION]            variables for the shell: the release (from its receipt, or VERSION's data file) and the private file (P_…)
  release.py meaning KEY                what a value of the private file is
  release.py get FILE A.B               one value out of a JSON file
  release.py check data VERSION         the release's data file and its notes
  release.py check places               the places that name the version and the API number of the newest data file
  release.py check updates VERSION      the manifests of the release's folder offer its launchers, whole and signed
  release.py report VERDICT TEXT        the step's answer in one line ($PIPE_REPORT)
  release.py ground FOLDER MAIN SITE LIVE PUBLIC     what the release stands on, as JSON
  release.py moved FILE [KEY…]          exit 1 when that is not what the receipt says any more; KEYs are this release's own work already
  release.py ahead FILE                 prints the build that the manifest in FILE names, when it is newer than this release
  release.py files FILE                 address and size of every file that the manifest in FILE offers
  release.py stopped                    exit 1 and the reason, when the release is on hold or was taken back
  release.py public                     the same question, and when nothing stops it the ledger's line "public", as one
"""
import contextlib
import datetime
import glob
import hashlib
import json
import os
import re
import shlex
import subprocess
import sys
import time
import tomllib
import zoneinfo

sys.dont_write_bytecode = True
sys.path.insert(0, os.path.dirname(os.path.realpath(__file__)))

import formats  # noqa: E402
from formats import SEALED_HOME, PipeError  # noqa: E402

PRIVATE_ENV = "KILN_RELEASE_PRIVATE"
BY_DATA = "[[accept]] in the release's data file"
SCHEMA = 1                      # the data file, the private file, the receipt and the ledger
NOTES = "docs/kiln/release-notes"
CHANNELS = ("stable", "dev", "beta")
NEXUS_FILES = ("launcher-windows", "launcher-linux", "launcher-deb", "runtime", "server", "sdk")
HEADLINE_MAX = 160              # feed.py cuts a longer one
VERSION = re.compile(r"(\d+)\.(\d+)\.(\d+)(?:-dev\.(\d+)(?:\.(\d+))?)?(?:-beta\.([1-9]\d{0,8}))?")   # 1.0.0-beta.2 is the test build 2 of 1.0.0
PATCH = re.compile(r"\d+\.\d+\.(0-dev\.\d+\.[1-9]\d*|[1-9]\d*)")   # what a standing permission may cover


def is_version(text):
    return bool(VERSION.fullmatch(text or ""))


def build_id(version):
    """What the manifests and the signatures of a release call it: a test build is 1.0.0+beta.2 there, and 1.0.0-beta.2 in names and tags."""
    return re.sub(r"-(beta\.\d+)$", r"+\1", version)


def named(build):
    """The other way round."""
    return build.replace("+", "-")


def order(version):
    """For sorting, as the launcher's updater does: 1.0.0-dev.2 < 1.0.0-dev.10 < 1.0.0-beta.1 < 1.0.0."""
    m = VERSION.fullmatch(named(version))
    if not m:
        raise PipeError(f"{version!r} is not a version that can be compared")
    dev, beta = m[4] is not None, m[6] is not None
    return [int(x) for x in m.group(1, 2, 3)], not dev, [int(x) for x in m.group(4, 5) if x], not beta, int(m[6] or 0)


def data_path(version):
    return f"{NOTES}/{version}.toml"


def notes_path(version):
    return f"{NOTES}/{version}.md"


def newest(paths):
    """The release a commit is made for: the highest version that has a data file in it, or None."""
    versions = [p.removeprefix(f"{NOTES}/").removesuffix(".toml") for p in paths if p.startswith(f"{NOTES}/") and p.endswith(".toml")]
    return max(filter(is_version, versions), default=None, key=order)


def kind(version):
    """stable (1.0.0), dev (0.2.0-dev.34) or beta (1.0.0-beta.2, a test build)"""
    return "beta" if "-beta." in version else "dev" if "-" in version else "stable"


def new_york_day(t=None):
    """The day a release's pages show is the New York day it went out."""
    return (t or datetime.datetime.now(datetime.timezone.utc)).astimezone(zoneinfo.ZoneInfo("America/New_York")).date().isoformat()


# ---------------------------------------------------------------- the data file

TEXT = (lambda v: isinstance(v, str) and bool(v.strip()), "a text")
LINE = (lambda v: isinstance(v, str) and bool(v.strip()) and "\n" not in v, "one line of text")
TEXTS = (lambda v: isinstance(v, list) and all(isinstance(x, str) and x.strip() for x in v), "a list of texts")
DATA = {  # field: (what it must be, must it be there)
    "schema": ((lambda v: v == SCHEMA, f"{SCHEMA} (this pipe knows no other)"), True),
    "version": (LINE, True),
    "api": ((lambda v: isinstance(v, str) and re.fullmatch(r"\d+\.\d+\.\d+", v), "a version like 0.2.79"), True),
    "channels": ((lambda v: isinstance(v, list) and v and set(v) <= set(CHANNELS) and len(set(v)) == len(v), f"a list out of {', '.join(CHANNELS)}"), True),
    "headline": (LINE, True),
    "sdk_site": ((lambda v: isinstance(v, bool), "true or false"), False),
    "summary": (LINE, False),
    "must_say": (TEXTS, False),
    "nexus": ((lambda v: isinstance(v, dict), "a table with banner and files"), True),
    "hold": ((lambda v: isinstance(v, str), "a text; \"\" when nothing holds it"), True),
    "sign_off": ((lambda v: isinstance(v, list), "[[sign_off]] tables, or [] when the release waits for nobody"), True),
    "accept": ((lambda v: isinstance(v, list), "[[accept]] tables"), False),
    "unchecked": (LINE, False),
    "build": ((lambda v: isinstance(v, dict), "a table that says what `pipe run release` builds into the programs"), False),
    "test_keys": ((lambda v: isinstance(v, dict) and set(v) == {"authenticode", "updater"} and TEXT[0](v["authenticode"]) and LINE[0](v["updater"])
                   and v["authenticode"].strip().startswith("-----BEGIN CERTIFICATE-----"),
                   "a table with authenticode (a certificate, PEM) and updater (a public key), one line"), False),
}


def parse_data(text, version):
    """The data file as a dict with every field, or PipeError with every fault in it."""
    where = data_path(version)
    try:
        d = tomllib.loads(text)
    except tomllib.TOMLDecodeError as e:
        raise PipeError(f"{where}: not valid TOML: {e}") from None
    bad = [f"unknown field {k!r}; known: {', '.join(DATA)}" for k in d if k not in DATA]
    for k, ((good, what), needed) in DATA.items():
        if k in d and not good(d[k]):
            bad.append(f"{k} must be {what}, is {d[k]!r}")
        elif k not in d and needed:
            bad.append(f"{k} is missing: it must be {what}")
    if d.get("version") != version:
        bad.append(f"version is {d.get('version')!r}, but the file is {version}'s")
    if len(str(d.get("headline", ""))) > HEADLINE_MAX:
        bad.append(f"headline has {len(d['headline'])} characters, the launcher shows {HEADLINE_MAX}")
    if isinstance(d.get("channels"), list):
        if "-beta." in version and d["channels"] != ["beta"]:
            bad.append(f"channels must be [\"beta\"]: {version} is a test build")
        elif "-beta." not in version and ("stable" in d["channels"]) != ("-" not in version):
            bad.append(f"channels: only a version without -dev or -beta goes to stable, and it always does; {version} is {'not ' if '-' in version else ''}one")
    if d.get("sdk_site") and not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+-beta\.[1-9][0-9]{0,8}", version):
        bad.append("sdk_site is only for a test build of a stable release (X.Y.Z-beta.N)")
    n = d.get("nexus")
    if isinstance(n, dict):
        if set(n) != {"banner", "files"} or not TEXTS[0](n.get("files")) or not (LINE[0](n.get("banner")) or (n["files"] == [] and n["banner"] == "")):
            bad.append("nexus needs exactly banner (one line of text) and files (a list of texts); without files the banner may be \"\", and nothing on the page changes")
        elif n["files"] and "-beta." in version:
            bad.append("nexus.files must be []: a test build never goes to Nexus")
        else:
            bad += [f"nexus.files names {x!r}; known: {', '.join(NEXUS_FILES)}" for x in n["files"] if x not in NEXUS_FILES]
    for a in d.get("accept", []) if isinstance(d.get("accept"), list) else []:
        if not isinstance(a, dict) or set(a) not in ({"check", "file", "finding", "reason"}, {"check", "key", "finding", "reason"}) or not all(LINE[0](x) for x in a.values()):
            bad.append(f"an [[accept]] needs exactly check, file, finding and reason (or key in place of file), each one line of text: {a!r}")
        elif re.search(r"[*?\[\]]", a["check"] + a.get("file", "")):
            bad.append(f"an [[accept]] names one check and one file, never a pattern: {a['check']!r}, {a.get('file', '')!r}")
        elif "key" in a and not formats.SHA256.fullmatch(a["key"]):
            bad.append(f"the key of an [[accept]] is the step's, 64 digits: {a['key']!r}")
    signs = d["sign_off"] if isinstance(d.get("sign_off"), list) else []
    for s in signs:
        if not isinstance(s, dict) or set(s) != {"name", "file", "must_say"} or not LINE[0](s["name"]) or not TEXTS[0](s["must_say"]) or not s["must_say"]:
            bad.append(f"a [[sign_off]] needs exactly name (one line of text), file and must_say (a list of texts): {s!r}")
        elif not re.fullmatch(r"[A-Za-z0-9][\w.-]*", str(s["file"])):
            bad.append(f"the file of a [[sign_off]] is a plain name, it lies in the release's private folder: {s['file']!r}")
    if len({str(s.get("file")) for s in signs if isinstance(s, dict)}) < len(signs):
        bad.append("two [[sign_off]] name the same file")
    if isinstance(d.get("build"), dict):
        bad += _build_faults(d["build"], version)
    if bad:
        raise PipeError(f"{where}:\n  " + "\n  ".join(bad))
    return {"summary": "", "must_say": [], "accept": [], "unchecked": "", "build": {}, "test_keys": {}, **d}


def _build_faults(b, version):
    bad, rest = [], {k: v for k, v in b.items() if k != "after"}
    if rest != {"nexus": "off"} and (set(rest) != {"nexus_client", "nexus_redirect"} or not all(LINE[0](v) for v in rest.values())):
        bad.append("[build] needs nexus_client and nexus_redirect, the launcher's public registration with Nexus Mods, or nexus = \"off\"")
    if ("-beta." in version) != ("after" in b):
        bad.append("[build] after: a test build names the release that it follows" if "-beta." in version else "[build] after is only for a test build (…-beta.N)")
    elif "after" in b and not (is_version(b["after"]) and "-beta." not in b["after"] and order(b["after"]) < order(version)):
        bad.append(f"[build] after is {b['after']!r}: it must be a release before {version}, and no test build")
    return bad


def set_values(values, over):
    """Gives the steps these values: all of them (over), or only those that nobody gave."""
    for name, value in values.items():
        if over and value is None:
            os.environ.pop(name, None)
        elif value is not None and (over or name not in os.environ):
            os.environ[name] = value


TEST_KEYS = {"KILN_TEST_SIGNER": "authenticode", "KILN_TEST_UPDATER": "updater"}   # what the checks of the signatures read, and its name in [test_keys]


def test_keys(d):
    """The keys made for a test that a build is signed with: its signatures are held against those, and it can never go out (publish.run, known.again).
    The data file alone says so. For every other build these are None, whatever the shell or the machine has."""
    return {name: d["test_keys"].get(key) for name, key in TEST_KEYS.items()}


def build_values(d, *, publishing=""):
    """{name: value, or None for one that must not be set}: what the steps of a run that builds a release may see in their environment, from its data
    file and the door's explicit --for VERSION. Trust alone also covers rehearsals and cold proofs."""
    if publishing and (publishing != d["version"] or d["test_keys"]):
        raise PipeError(f"cannot publish {publishing} with {data_path(d['version'])} or test keys")
    if not d["build"]:
        raise PipeError(f"{data_path(d['version'])} has no [build] table, and this run compiles the programs: tools/release/release.example.toml shows it")
    plain, _, beta = d["version"].partition("-beta.")
    sdk_beta = beta if beta and "-" not in plain else None
    b = d["build"]
    return {"KILN_SDK_VERSION": d["version"] if sdk_beta else plain, "KILN_BUILD_BETA": sdk_beta,
            "KILN_LAUNCHER_RELEASED": "1" if publishing else None,
            "KILN_RELEASE_VERSION": plain, "KILN_RELEASE_NAME": d["version"], "KILN_RELEASE_BUILD_ID": build_id(d["version"]), "KILN_RELEASE_CHANNELS": ",".join(d["channels"]),
            "KILN_LAUNCHER_CHANNEL": "beta" if beta else "", "KILN_LAUNCHER_BETA": beta, "KILN_LAUNCHER_BASE_RELEASE": b.get("after", ""),
            "KILN_NEXUS_ENABLED": "0" if "nexus" in b else "1", "KILN_NEXUS_OAUTH_CLIENT_ID": b.get("nexus_client"), "KILN_NEXUS_OAUTH_REDIRECT_URI": b.get("nexus_redirect"),
            **test_keys(d),
            "KILN_BUILD_HOME": SEALED_HOME,   # the one that no file may name
            # of the machine's own: a search for secrets with the real ones is the publishing machine's (pipeline/checks/pc.toml)
            "KILN_SECRET_FILES": None, "KILN_GLIBC_DIR": None, "KILN_LINUX_IMAGE": None}


def data_faults(read, version):
    """[(file, text)]: what is wrong with the data file and the notes it goes with. read(path) -> text, or None without the file."""
    text = read(data_path(version))
    if text is None:
        return [(data_path(version), "it does not exist: a release has one data file (tools/release/release.example.toml shows it)")]
    try:
        d = parse_data(text, version)
    except PipeError as e:
        return [(data_path(version), str(e))]
    notes = read(notes_path(version))
    if notes is None:
        return [(notes_path(version), "it does not exist: these are the notes that GitHub, the site and Nexus show")]
    out = []
    if not notes.startswith(f"# Kiln {version}\n"):
        out.append(f"the first line must be \"# Kiln {version}\"")
    if "<!--" in notes:
        out.append("a placeholder is left (<!--)")
    out += [f"must_say: the notes lack {line!r}" for line in d["must_say"] if line not in notes]
    return [(notes_path(version), x) for x in out]


API_PLACES = (
    ("managed/Kiln.Api/Mods.cs", r'const string ApiVersion = "@";'),
    ("managed/Kiln.Api/PublicAPI.Shipped.txt", r'^const Kiln\.Mods\.ApiVersion = "@" '),
    ("managed/Kiln.Sdk/Sdk/Kiln.Version.props", r"<KilnModApiVersion>~</KilnModApiVersion>"),   # as `apigate.py bump-api` writes it there
    ("crates/kiln-manage/src/profile.rs", r'KILN_API: &str = "@";'),
)


def place_faults(read, version, api):
    """[(file, text)]: the places that must name this version and this API number."""
    refs = "agent/skills/kiln-modding/references"
    short = version.split("-", 1)[-1]
    q = re.escape
    sdk = api.removesuffix(".0")   # what the SDK writes into a mod: 1.0 for 1.0.0, and 0.2.79
    both = f"{version}, API {api}"
    # As api_index.py has it (unshipped_api): the line about the release's form stands there only while no release has this API number. A patch
    # that keeps the number of the release before has no such line, and nothing in it that would be "upcoming" for that reason.
    known = any(row.split("\t")[-1] == api for row in (read("managed/api-history.tsv") or "").splitlines())
    wanted = [  # (file, pattern, what is looked for, what it must say)
        (f"{refs}/versions.md", rf"^\*\*Current:\*\* Kiln {q(version)}, mod API {q(api)}, MDK packs {q(version)}\.$", "the **Current:** line", both),
        (f"{refs}/versions.md", rf"^\| {q(short)} \| {q(api)} \|", "the table's newest row", f"{short}, API {api}"),
        (f"{refs}/setup.md", rf"full MDK pack version: `{q(version)}` for this release", "the MDK pack version", version),
        (f"{refs}/setup.md", rf'<Project Sdk="Kiln\.Sdk/{q(version)}">', "the project's Sdk", version),
        (f"{refs}/setup.md", rf"\(`{q(sdk)}`\)", "the API number", sdk),
        (f"{refs}/api-index/INDEX.md", rf"^# .*\(mod API {q(api)}\)$" if known else rf"^- This copy is the release form for mod API {q(api)} ",
         "the API index (python3 -I tools/docs-site/api_index.py --release-api NUMBER; the new entries are \"upcoming\" without it)", api),
        *((path, pattern.replace("@", q(api)).replace("~", q(sdk)), "the API number", sdk if "~" in pattern else api) for path, pattern in API_PLACES),
    ]
    beta = "-beta." in version  # a test build is announced nowhere: only the API number in the code must be its own
    if beta:
        wanted = wanted[-len(API_PLACES):]
    out = []
    for path, pattern, what, say in wanted:
        text = read(path)
        if text is None:
            out.append((path, "it does not exist"))
        elif not re.search(pattern, text, re.M):
            out.append((path, f"{what} does not say {say}"))
    if beta:
        return out
    text = read("tools/release/roadmap/roadmap.json")
    try:
        road = json.loads(text or "")
        rows = [r["version"] for r in road["upcoming"][:1]] + [r["version"] for r in road["released"]]
    except (ValueError, KeyError, TypeError):
        rows = None
    if rows is None or version not in rows:
        out.append(("tools/release/roadmap/roadmap.json", f"{version} is neither the next entry nor a released one"))
    return out


def update_faults(folder, version, channels):
    """[(file, text)]: what a launcher would stumble over. Every manifest names this build, and each file it offers is in the folder with that
    size, hash and signature."""
    out = []
    for path in [f"updates/frostdev.io/{ch}/latest.json" for ch in channels] + ["updates/github/latest.json"]:
        try:
            m = json.loads(_read_here(f"{folder}/{path}") or "null")
            if m is None:
                out.append((path, "it does not exist, and the release goes to this channel"))
                continue
            if m["version"] != build_id(version):
                out.append((path, f"it names {m['version']}, not {build_id(version)}"))
            if not m["platforms"]:
                out.append((path, "it offers no file"))
            for kind, p in m["platforms"].items():
                _, web, inside = p["url"].partition(f"/downloads/{version}/")
                _, hub, name = p["url"].partition(f"/releases/download/v{version}/")
                file = inside if web else f"{'windows' if name.endswith('.exe') else 'linux'}/{name}"
                sig = _read_here(f"{folder}/{file}.sig") if web or hub else None
                if not (web or hub) or path.startswith("updates/github/") != bool(hub):
                    out.append((path, f"{kind}: {p['url']} is not where this version's files will be"))
                elif sig is None or not os.path.isfile(f"{folder}/{file}"):
                    out.append((path, f"{kind}: {file} or its signature is not in the folder"))
                else:
                    with open(f"{folder}/{file}", "rb") as f:
                        sha = hashlib.file_digest(f, "sha256").hexdigest()
                    if (p["size"], p["sha256"], p["signature"].strip()) != (os.path.getsize(f"{folder}/{file}"), sha, sig.strip()):
                        out.append((path, f"{kind}: size, SHA-256 or signature are not those of {file}"))
        except (ValueError, KeyError, TypeError, AttributeError) as e:
            out.append((path, f"it is no manifest: {e!r}"))
    return out


# ---------------------------------------------------------------- the private file

PRIVATE = {  # every value it may hold: (type, what it is). tools/release/private.example.toml shows them with made-up values
    "state": (str, "folder where receipts, ledgers and prepared files of releases are kept"),
    "home": (str, "home folder in which ssh, git and gh find their logins"),
    "author": (str, "\"Name <address>\" of the commits a release makes"),
    "standing_go": (str, "\"patches\": a patch release may go out without naming its receipt; the hold still wins"),
    "kiln.repo": (str, "a local clone of Kiln that can push"),
    "kiln.remote": (str, "its remote"),
    "kiln.main": (str, "the branch that gets the closing commits"),
    "kiln.branch": (str, "the branch the release's commit is pushed to; {version} is filled in"),
    "kiln.github": (str, "OWNER/NAME of the repository that has the releases"),
    "build.start": (str, "command that builds the release $VERSION from the checkout it is started in, if its folder is not there yet"),
    "build.releases": (str, "parent of retained kiln-VERSION folders for launcher-only releases"),
    "build.to": (str, "folder in which a build leaves VERSION/{release,image,symbols,relay}"),
    "build.catalog": (str, "folder with the catalog of the game's data (client.json, server.json), where `kiln catalog build` writes it: the samples are compiled with it"),
    "build.runs": (list, "more folders with runs that count: where the door keeps those of other machines"),
    "build.check": (str, "command that has a check of the release $VERSION run elsewhere, $CHECK being --full or --base …. It is only shown to whoever lacks one"),
    "sign.updater": (str, "the updater's key; its password is in the same name with .password"),
    "sign.kept": (str, "folder that keeps every signed file, so that the same bytes are signed once; else <state>/signed-files"),
    "sign.command": (list, "for a test: what signs the Windows files it is given, instead of tools/release/authenticode.sh"),
    "sign.check": (list, "for a test: what looks at those signatures"),
    "sign.updater_pub": (str, "for a test: the public half of a sign.updater that is not the launcher's; no launcher takes such a release"),
    "secrets.files": (list, "more files with what no file of a release may hold: passwords, tokens. The updater's key, the certificate's login and nexus.env are looked for anyway"),
    "host.name": (str, "the web server, as ssh knows it"),
    "host.root": (str, "its folder with downloads/, updates/, status/, mcp/ and the api link"),
    "host.web": (str, "the address under which that folder is read"),
    "host.rsync": (list, "more options for rsync, a speed limit for example"),
    "host.tidy": (str, "command on the web server that moves old releases away; their addresses must go on answering"),
    "host.tidy_left": (str, "command on the web server that prints what it would still move; nothing when it is done"),
    "site.repo": (str, "a local clone of the private site"),
    "site.remote": (str, "its remote"),
    "site.main": (str, "its main branch"),
    "site.folder": (str, "the folder of site.repo that holds the site, when it is not the whole repository"),
    "site.pages": (str, "address of the site's Kiln pages"),
    "site.live": (str, "command on the web server that prints the commit that is live"),
    "site.staged": (str, "command on the web server that ends well when the commit $1 is staged"),
    "site.update": (list, "commands that write the release into a checkout: run in $SITE, with $KILN $NOTES $RELEASE $VERSION $DAY"),
    "site.build": (str, "command that builds the checkout $SITE into the empty folder $DIST"),
    "site.stage": (str, "command that brings $DIST of the checkout $SITE to the web server without showing it"),
    "site.activate": (str, "command that makes the staged commit $REV live, also an older one"),
    "site.files": (list, "patterns of the files a release may change in the private site"),
    "site.may_differ": (list, "patterns of the files that may differ between what is live and the private main"),
    "public.repo": (str, "a local clone of the public site"),
    "public.remote": (str, "its remote"),
    "public.main": (str, "its main branch"),
    "public.files": (list, "patterns of the files that go to the public site; no other file ever does"),
    "public.unlisted": (list, "patterns of words that no public file may hold: pages nobody is to find"),
    "registry.image": (str, "HOST/NAME of the server image"),
    "registry.url": (str, "address of the registry, when it is not https://HOST"),
    "registry.env": (str, "file with REGISTRY_PUSH_USER and REGISTRY_PUSH_TOKEN"),
    "nexus.api": (str, "address of the Nexus API"),
    "nexus.mod": (str, "the page's id there"),
    "nexus.page": (str, "address of the page"),
    "nexus.env": (str, "file with NEXUS_API_KEY"),
    "nexus.state": (str, "file in which nexus.py keeps the ids of the page's files"),
    "mcp.deploy": (str, "command that updates the hosted MCP program from $RELEASE, run in the Kiln checkout"),
    "mcp.health": (str, "address of its health answer"),
    "symbols.to": (str, "folder that keeps the debug symbols of every release"),
    "words.attribution": (list, "patterns of lines that no pushed commit message may hold"),
    "words.beta_sdk": (str, "list of private words outside kiln.repo to check before offering a test build's SDK"),
    "words.banned": (list, "patterns of words that nothing public may hold"),
    "words.unpublished": (list, "patterns of names of mods that are not published"),
}


ON_THE_SERVER = ("host.tidy", "host.tidy_left", "site.live", "site.staged")   # commands for the web server's shell: a ~ in them is its home, not this one's


class Private:
    """The file that KILN_RELEASE_PRIVATE names. A value that is missing ends the step that needs it, never becomes a guess."""

    def __init__(self, path):
        self.path = path
        try:
            with open(path, "rb") as f:
                doc = tomllib.load(f)
        except OSError as e:
            raise PipeError(f"the private file ({PRIVATE_ENV}) cannot be read: {e.strerror}: {path}", "INFRA") from None
        except tomllib.TOMLDecodeError as e:
            raise PipeError(f"the private file ({PRIVATE_ENV}) is not valid TOML: {e}") from None
        if doc.pop("schema", None) != SCHEMA:
            raise PipeError(f"the private file ({PRIVATE_ENV}) must begin with schema = {SCHEMA}")
        self.values, bad = {}, []
        for k, v in doc.items():
            self.values.update({f"{k}.{k2}": v2 for k2, v2 in v.items()} if isinstance(v, dict) else {k: v})
        for k, v in self.values.items():
            if k not in PRIVATE:
                bad.append(f"it has {k}, which nothing reads")
            elif PRIVATE[k][0] is str and not LINE[0](v):
                bad.append(f"{k} must be one line of text")
            elif PRIVATE[k][0] is list and not TEXTS[0](v):
                bad.append(f"{k} must be a list of texts")
        if not re.fullmatch(r"[\w-][\w.-]*(/[\w-][\w.-]*)*", str(self.values.get("site.folder", "x"))):
            bad.append("site.folder must be a folder inside site.repo, like \"web\"; leave the line out when the site is the whole repository")
        if self.values.get("standing_go", "patches") != "patches":
            bad.append("standing_go can only be \"patches\"; leave the line out to ask for every release")
        for k in ("words.attribution", "words.banned", "words.unpublished", "site.files", "site.may_differ", "public.files", "public.unlisted"):
            for i, x in enumerate(self.values.get(k, []) if isinstance(self.values.get(k, []), list) else [], 1):
                try:
                    re.compile(str(x))
                except re.error as e:
                    bad.append(f"entry {i} of {k} is not a pattern: {e}")
        if bad:
            raise PipeError(f"the private file ({PRIVATE_ENV}) is wrong:\n  " + "\n  ".join(bad))

    def __getitem__(self, key):
        if key not in self.values:
            raise PipeError(f"the private file ({PRIVATE_ENV}) has no {key}: {PRIVATE[key][1]}")
        v = self.values[key]
        return os.path.expanduser(v) if isinstance(v, str) and v.startswith("~/") and key not in ON_THE_SERVER else v

    def get(self, key, other=None):
        return self[key] if key in self.values else other


def private():
    path = os.environ.get(PRIVATE_ENV)
    if not path:
        raise PipeError(f"{PRIVATE_ENV} is not set: it names the file with the hosts, folders and word lists of the machine that publishes", "INFRA")
    return Private(path)


def places():
    """[(text, what stands for it)]: what the private file says about this machine and others, folders, addresses and accounts, longest first. A log
    or a message that goes to another machine is written without them (work.py)."""
    path = os.environ.get(PRIVATE_ENV)
    if not path:
        return []
    out = {path: "[the private file]", os.path.realpath(path): "[the private file]"}
    try:
        values = Private(path).values
    except PipeError:   # its fault is told without what it holds
        values = {}
    for k, v in values.items():
        for x in v if isinstance(v, list) else [v]:
            if k == "host.name" or re.search(r"[/@\\]", x):   # not a branch or a remote's name: "main" stands in every other line
                out.update(dict.fromkeys((x, os.path.expanduser(x)), f"[{k}]"))
            host = re.match(r"(?:\w+://)?[^@/\s]+@([^/:\s]+)", x) if k.endswith(".remote") else None   # ssh names it alone when it does not answer
            if host:
                out[host[1]] = f"[the host of {k}]"
    home = os.path.expanduser("~")
    if home.count("/") > 1:
        out.setdefault(home, "~")
    return sorted(out.items(), key=lambda x: -len(x[0]))


def hide(what):
    """The same as another machine may have it (places): a text, bytes, or lists and tables that hold texts."""
    known = places()

    def one(x):
        if isinstance(x, (str, bytes)):
            for value, name in known:
                x = x.replace(value.encode(), name.encode()) if isinstance(x, bytes) else x.replace(value, name)
        elif isinstance(x, list):
            x = [one(y) for y in x]
        elif isinstance(x, dict):
            x = {k: one(y) for k, y in x.items()}
        return x
    return one(what) if known else what


# ---------------------------------------------------------------- what happened to a release

LEDGER = {
    "receipt": ("receipt",),                                       # a receipt was written: these files are the release now
    "prepare": ("receipt",),                                       # what comes before "go" is made (again): an earlier "go" is over
    "ready": ("receipt",),                                         # everything before "go" is done
    "go": ("receipt", "by", "checkout", "steps"),                  # somebody said go; steps = all that must be done
    "step": ("receipt", "step", "verdict"),
    "public": ("receipt",),                                        # a channel manifest goes out now: from here only undo helps
    "finished": ("receipt",),
    "undo": ("receipt", "by"),
    "undone": ("receipt",),
    "hold": ("reason", "by"),
    "lift": ("by",),
}


class State:
    """<state>/<version>/: ledger.jsonl, and one folder per receipt with in/ (what the steps read) and what the steps keep."""

    def __init__(self, root, version):
        self.version = version
        self.path = f"{os.path.abspath(os.path.expanduser(root))}/{version}"
        self.ledger = f"{self.path}/ledger.jsonl"

    def folder(self, receipt):
        return f"{self.path}/{receipt[:12]}"

    @contextlib.contextmanager
    def _alone(self):
        import fcntl  # Windows has none, and its labs load this file too
        os.makedirs(self.path, exist_ok=True)
        fd = os.open(f"{self.path}/ledger.lock", os.O_RDWR | os.O_CREAT, 0o644)
        try:
            fcntl.flock(fd, fcntl.LOCK_EX)
            yield
        finally:
            os.close(fd)

    def _write(self, ev, **fields):
        j = formats.Journal(self.ledger, LEDGER)
        try:
            j.write(ev, **fields)
        finally:
            j.close()

    def note(self, ev, **fields):
        with self._alone():
            self._write(ev, **fields)

    def go_public(self, receipt):
        """The last question whether something stops the release, and the line that says it is public, as one: a hold is said before it, and
        wins, or after it, and is told that it came too late. Returns what stops it, or ""."""
        with self._alone():
            no = self.stopped()
            if not no:
                self._write("public", receipt=receipt)
        return no

    def now(self):
        """Everything the ledger says, as it stands."""
        n = {"receipt": "", "ready": "", "go": None, "went": "", "public": False, "ever_public": False, "finished": False, "undone": 0, "held": "", "steps": [],
             "done": {}, "undoing": False}
        for e in formats.Journal.read(self.ledger):
            ev = e["ev"]
            if ev == "receipt":
                n.update(receipt=e["receipt"], ready="", go=None, public=False, finished=False, steps=[], done={}, undoing=False)
            elif ev == "prepare":
                n.update(ready="", go=None)
            elif ev == "ready":
                n["ready"] = e["receipt"]
            elif ev == "go":
                n.update(go=e, went=e["receipt"], steps=e["steps"], undoing=False)
            elif ev == "step":
                n["done"][e["step"]] = e["verdict"]
            elif ev == "public":
                n.update(public=True, ever_public=True)
            elif ev == "finished":
                n["finished"] = True
            elif ev == "undo":
                n.update(undone=n["undone"] + 1, undoing=True, finished=False)
            elif ev == "undone":
                n.update(public=False, done={})
            elif ev == "hold":
                n["held"] = f"{e['reason']} ({e['by']})"
            elif ev == "lift":
                n["held"] = ""
        n["open"] = [s for s in n["steps"] if n["done"].get(s) != "PASS"]
        return n

    def signs(self, wanted, build):
        """[(sign-off, what is open about it, or "")]. A sign-off is a file that a person wrote into the release's folder. {commit} in what it
        must say is the commit that was built, so that one for an earlier build does not count."""
        out = []
        for s in wanted:
            path = f"{self.path}/{s['file']}"
            try:
                with open(path, encoding="utf-8") as f:
                    text = f.read()
                lacks = [x for x in (y.replace("{commit}", build[:10]) for y in s["must_say"]) if x not in text]
                out.append((s, f"{path} does not say {', '.join(map(repr, lacks))}" if lacks else ""))
            except FileNotFoundError:
                out.append((s, f"{path} is not written yet; it must say {', '.join(repr(x.replace('{commit}', build[:10])) for x in s['must_say'])}"))
            except (OSError, UnicodeDecodeError) as e:
                out.append((s, f"{path} cannot be read: {e}"))
        return out

    def stopped(self, checkout=None):
        """Why `pipe go` must not take one more step, or "". The hold wins until the first channel manifest is out."""
        n = self.now()
        if n["undoing"]:
            return "pipe undo takes this release back"
        return "" if n["public"] else self.hold(checkout or (n["go"] or {}).get("checkout"))

    def hold(self, checkout=None):
        """What holds the release now, from the ledger (`pipe hold`) or from its data file in that checkout, or ""."""
        reason = self.now()["held"] or (held_in_data(checkout, self.version) if checkout else "")
        return f"on hold: {reason}" if reason else ""


@contextlib.contextmanager
def working(state, who, wait=0.0):
    """One command at a time works on a release. Yields False when another one is still at it after `wait` seconds (only with wait)."""
    import fcntl  # as above
    os.makedirs(state.path, exist_ok=True)
    fd = os.open(f"{state.path}/work.lock", os.O_RDWR | os.O_CREAT, 0o644)
    until, mine = time.monotonic() + wait, False
    try:
        while not mine:
            try:
                fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
                mine = True
            except BlockingIOError:
                if time.monotonic() >= until:
                    break
                time.sleep(0.1)
        if not mine and not wait:
            other = os.pread(fd, 200, 0).decode(errors="replace") or "another command"
            raise PipeError(f"{other} works on {state.version} right now: pipe status {state.version} shows how far it is", "INFRA")
        if mine:
            os.ftruncate(fd, 0)
            os.pwrite(fd, who.encode(), 0)
        yield mine
    finally:
        os.close(fd)


def held_in_data(checkout, version):
    """`hold` of the data file as it is on the disk now; the engine's checkout on a machine (hold.py) and the door's leave it out on purpose, there it is the
    commit's. A file that cannot be read holds the release too."""
    try:
        try:
            with open(f"{checkout}/{data_path(version)}", "rb") as f:
                data = f.read()
        except FileNotFoundError:
            def git(*args):
                return subprocess.run(["git", "-C", checkout, *args], capture_output=True, check=True).stdout
            try:
                if not git("ls-files", "-t", "--", data_path(version)).startswith(b"S "):   # S: skip-worktree
                    raise
                data = git("show", f":{data_path(version)}")
            except subprocess.CalledProcessError as e:
                raise OSError(e.stderr.decode(errors="replace").strip()) from None
        hold = tomllib.loads(data.decode()).get("hold", "")
    except (OSError, ValueError) as e:   # ValueError: no TOML, no UTF-8
        return f"{data_path(version)} cannot be read, so nobody knows whether it holds the release: {e}"
    return hold if isinstance(hold, str) else f"hold in {data_path(version)} is not a text: {hold!r}"


def receipt_id(data):
    """A receipt is named by its bytes."""
    return hashlib.sha256(data).hexdigest()


def load_receipt(path):
    try:
        with open(path, "rb") as f:
            data = f.read()
    except OSError as e:
        raise PipeError(f"the receipt cannot be read: {e.strerror}: {path}") from None
    try:
        r = json.loads(data)
    except ValueError as e:
        raise PipeError(f"{path} is not a receipt: {e}") from None
    if not isinstance(r, dict) or r.get("schema") != SCHEMA or r.get("kind") != "kiln-release-receipt":
        raise PipeError(f"{path} is not a receipt that this pipe knows (schema {SCHEMA})")
    return r, receipt_id(data)


# ---------------------------------------------------------------- for the shell

RECEIPT = "receipt/receipt.json"    # in $PIPE_IN


def runtime_files(receipt, *, previous=False):
    """Both files of a pin. Before the first downloadable runtime there was only a zip."""
    version = receipt["version"]
    base = "kiln-runtime-" + version.partition("-beta.")[0]
    files = {row["path"]: row for row in receipt["files"]}
    if previous and not any(p.startswith("runtime/kiln-runtime-") and p.endswith(".tar.zst") for p in files):
        return []
    try:
        return [files[f"runtime/{base}.{suffix}"] for suffix in ("tar.zst", "zip")]
    except KeyError as e:
        raise PipeError(f"the receipt of {version} lacks {e.args[0]}") from None


def image_tags(channels, stable_is_out):
    """What names the server image besides its version: one tag per channel, and latest. Who runs latest gets the stable release once there
    is one, and until then the dev release; never a beta."""
    return [*channels, *(["latest"] if "stable" in channels or ("dev" in channels and not stable_is_out) else [])]


def left_alone(data):
    """{step: why it does nothing for this release}. Said here once, for the steps themselves (publish-lib.sh) and for the plan a person reads."""
    out = {}
    if data["channels"] == ["beta"]:
        out = dict.fromkeys(("check-site-public", "publish-site-stage", "publish-api", "publish-mcp", "publish-site", "publish-main", "publish-site-source",
                             "publish-tidy"), "a release for the beta channel alone leaves it as it is")
    files = data["nexus"]["files"]
    out.update({f"publish-nexus-{k}": f"nexus.files does not name {k}: its last version stays" for k in NEXUS_FILES if k not in files})
    if not files:
        out.update(dict.fromkeys(("publish-nexus-ready", "publish-nexus-page"), "nexus.files is empty: nothing on the page changes"))
    return out


def shell(version=None):
    """The release and the private file's values, as shell variables. With a version there is no receipt yet: the data file speaks."""
    p = private()
    if version:
        data, out = parse_data(_read_here(data_path(version)) or "", version), {}
    else:
        r, rid = load_receipt(f"{os.environ['PIPE_IN']}/{RECEIPT}")
        version, data, state, g = r["version"], r["release"], State(p["state"], r["version"]), r["ground"]
        n = state.now()
        out = {"RECEIPT": rid, "ID": rid[:12], "BUILD": r["commit"], "TOP": r["top"], "DAY": r["day"], "MADE": r["made"], "MAIN0": g["main"], "SITE0": g["site"],
               "LIVE0": g["live"], "PUB0": g["public"], "STATE": state.folder(rid), "SHARED": state.path, "GONE": "yes" if n["go"] else "", "EVER": "yes" if n["ever_public"] else "",
               "IMAGE_TAGS": image_tags(data["channels"], g["channels"]["web-stable"] or g["channels"]["github-stable"])}
    left = left_alone(data).get(os.environ.get("PIPE_STEP", ""), "")
    out.update(V=version, SIGNED_AS=build_id(version), API=data["api"], CHANNELS=data["channels"], BETA="yes" if data["channels"] == ["beta"] else "", LEFT_ALONE=left,
               SDK_SITE="yes" if data.get("sdk_site") else "", HEADLINE=data["headline"], SUMMARY=data["summary"], NEXUS_FILES=data["nexus"]["files"], BANNER=data["nexus"]["banner"])
    for k in p.values:
        v = p[k]
        out["P_" + k.replace(".", "_")] = v.replace("{version}", version) if k == "kiln.branch" else v
    lines = [f"{k}=({' '.join(map(shlex.quote, v))})" if isinstance(v, list) else f"{k}={shlex.quote(v)}" for k, v in out.items()]
    if p.get("home"):
        lines.append(f"export HOME={shlex.quote(p['home'])}")
    return "\n".join(lines)


def ground(folder, main, site, live, public):
    """What the release stands on. folder has web-<channel>.json and github-<channel>.json, the manifests that are out now."""
    out = {"main": main, "site": site, "live": live, "public": public, "channels": {}}
    for ch in CHANNELS:
        for host in ("web", "github"):
            text = _read_here(f"{folder}/{host}-{ch}.json")
            out["channels"][f"{host}-{ch}"] = json.loads(text)["version"] if text else ""
    return out


def moved(was, now, version, day, ever_public, channels):
    """Which of the grounds are not what the receipt says. A commit that is this release's own does not count (the caller blanks it),
    nor does the day once the pages were out with it, nor a channel that the release does not name."""
    names = {"main": "Kiln's main", "site": "the private site's main", "live": "what is live on the site", "public": "the public site's main"}
    out = [f"{name} moved from {was[k][:12] or 'nothing'} to {now[k][:12] or 'nothing'}" for k, name in names.items() if now[k] and now[k] != was[k]]
    out += [f"the channel manifest {k} named {was['channels'][k] or 'nothing'} and names {v or 'nothing'} now"
            for k, v in now["channels"].items() if v not in (was["channels"][k], build_id(version)) and k.partition("-")[2] in channels]
    if not ever_public and new_york_day() != day:
        out.append(f"the pages were made for {day}, and in New York it is {new_york_day()} now")
    return out


def report(verdict, message, findings=()):
    path = os.environ.get("PIPE_REPORT")
    if path:
        with open(path, "w", encoding="utf-8") as f:
            json.dump({"verdict": verdict, "message": message, **({"findings": list(findings)} if findings else {})}, f, ensure_ascii=False)


def _read_here(path):
    try:
        with open(path, encoding="utf-8") as f:
            return f.read()
    except FileNotFoundError:
        return None


def main(argv):
    what, *a = argv
    if what == "shell":
        print(shell(*a))
    elif what == "meaning":
        print(PRIVATE[a[0]][1])
    elif what == "get":
        with open(a[0], encoding="utf-8") as f:
            v = json.load(f)
        for k in a[1].split("."):
            v = v[k]
        print(v)
    elif what == "check":
        if a[0] == "places":
            version = newest(glob.glob(f"{NOTES}/*.toml"))
            if not version:
                raise PipeError(f"no release has a data file in {NOTES}: tools/release/release.example.toml shows one", "FAIL")
            print(f"the newest data file is {version}'s")
            faults = place_faults(_read_here, version, parse_data(_read_here(data_path(version)), version)["api"])
        elif a[0] == "updates":
            faults = update_faults(f"{os.environ['PIPE_IN']}/release", a[1], parse_data(_read_here(data_path(a[1])) or "", a[1])["channels"])
        else:
            faults = data_faults(_read_here, a[1])
        for path, text in faults:
            print(f"{path}: {text}")
        if faults:
            report("FAIL", f"{len(faults)} faults, the first: {faults[0][0]}: {faults[0][1]}", [{"file": f, "message": t} for f, t in faults])
            return 1
        print("all as it must be")
    elif what == "report":
        report(a[0], a[1])
    elif what == "ground":
        print(json.dumps(ground(*a), indent=1))
    elif what == "moved":
        r, rid = load_receipt(f"{os.environ['PIPE_IN']}/{RECEIPT}")
        with open(a[0], encoding="utf-8") as f:
            now = json.load(f)
        now.update({k: "" for k in a[1:]})  # these are this release's own already
        ever = State(private()["state"], r["version"]).now()["ever_public"]
        out = moved(r["ground"], now, r["version"], r["day"], ever, r["release"]["channels"])
        if out and ever:  # nobody could prepare it again: the steps that are left look at what they change, and leave what is newer
            print(f"since the release was prepared, {'; '.join(out)}. It was public already, so it goes on: each step that is left leaves what is newer")
        elif out:
            text = f"since the release was prepared, {'; '.join(out)}: pipe run release:{r['version']} makes the closing commits and pages anew, with a new receipt"
            report("FAIL", text)
            print(text)
            return 1
        else:
            print("nothing moved since the release was prepared")
    elif what == "ahead":
        text = _read_here(a[0])
        if not text:  # no manifest there, or no answer
            return 0
        try:
            there = json.loads(text)["version"]
        except (ValueError, KeyError, TypeError):
            raise PipeError("a channel's manifest names no version that can be read: look at it, nothing is put in its place") from None
        r, _ = load_receipt(f"{os.environ['PIPE_IN']}/{RECEIPT}")
        if order(there) > order(r["version"]):
            print(there)
    elif what == "runtimes":
        r, _ = load_receipt(a[0])
        if len(a) > 1 and r["version"] != named(a[1]):
            raise PipeError(f"{a[0]} is not the receipt of {a[1]}")
        for row in runtime_files(r, previous=len(a) > 1):
            print(f"downloads/{r['version']}/{row['path']}", row["size"])
    elif what == "files":
        with open(a[0], encoding="utf-8") as f:
            for x in {(p["url"], p["size"]): 0 for p in json.load(f).get("platforms", {}).values()}:
                print(*x)
    elif what in ("stopped", "public"):
        r, rid = load_receipt(f"{os.environ['PIPE_IN']}/{RECEIPT}")
        state = State(private()["state"], r["version"])
        no = state.go_public(rid) if what == "public" else state.stopped()
        print(no, end="")
        return 1 if no else 0
    else:
        raise PipeError(f"release.py {what}: unknown")
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main(sys.argv[1:]))
    except PipeError as e:
        report(e.verdict, str(e))
        print(e, file=sys.stderr)
        sys.exit(1)
