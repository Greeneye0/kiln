#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Uploads a release folder (tools/release/release.sh) to the Kiln page on Nexus Mods (API v3).

  python3 -I tools/release/nexus.py RELEASE_DIR [--publish] [--sync-description] [--only KIND,...]

Without --publish it is a dry run: it reads the page and its files (GET only) and prints what it would upload, create
and post. With --publish it uploads, creates the files or their new versions, and posts the changelog. The page itself
(its publishing status) is never changed; --sync-description --publish replaces the page's description with
docs/kiln/launcher/nexus-description.bbcode (without --publish it prints the difference). The file is read from the
checkout nexus.py runs in (or --description FILE), not from the release folder: a text that does not name the
release's version is refused before anything is asked of the API.

Files (each a zip: Nexus takes archives; the zip keeps the AppImage's executable bit):
  launcher-windows  main      "Kiln Launcher (Windows)"   the NSIS setup of the Nexus build (nexus/windows/)
  launcher-linux    main      "Kiln Launcher (Linux)"     the AppImage of the Nexus build (nexus/linux/)
  launcher-deb      optional  "Kiln Launcher (Linux .deb)"  the .deb of the Nexus build (nexus/linux/)
  runtime           optional  "Kiln runtime (manual install)"  the runtime bundle unpacked in kiln-runtime-<v>/ (never its
                                                               zip: Nexus cannot scan an archive inside an archive), kilnctl,
                                                               kilnctl.exe, the Nexus INSTALL-RUNTIME.txt (its commands take
                                                               the folder), kilnctl's systemd units
  server            optional  "Kiln server pack"          runtime/kiln-server-<v>.zip as it is (no zip around it: it is
                                                          the archive server owners unzip into the server folder);
                                                          skipped for a folder without it (releases before the pack)
  sdk               optional  "Kiln SDK (mod authors)"    nupkgs, kiln, kiln.exe, the VS Code extension, kiln debug's
                                                          Windows helper as sdk/tools/debug-inspect/ (unpacked: never
                                                          kiln-debug-inspect-<v>.zip), and the trusted library checker as
                                                          sdk/library-check/ (unpacked: never kiln-library-check-<v>.zip);
                                                          never kiln-mcp-data-<v>.zip (kiln mcp downloads it)
The launchers are always the Nexus build: the same launcher without its self-update (Nexus Mods does not allow
programs that update themselves); a folder without nexus/ is refused. Their zips and the SDK's carry nexus/README.txt
(no self-update, new versions on the Kiln page), never the folder's README.txt. A new launcher version archives the
file's previous one (archive_existing_file). The main files set the page's version to the release version
(update_mod_version). No zip goes up with an archive inside it (.zip, .7z, .rar, .tar*, .gz, or such an archive by its
first bytes under another name; .nupkg, .vsix, .deb and the launcher's installers excepted): Nexus cannot scan those
and holds the file in review, as it held 0.2.0-dev.30.8's runtime file. The runtime file is built only when the
release's kilnctl takes a bundle folder (0.2.0-dev.30.9 and later): an older one could not run the commands of the
file's INSTALL-RUNTIME.txt.

The first release creates the files (POST /mod-files); later ones add versions to them (POST /mod-files/{id}/versions).
Their ids are kept in the state file (default ~/.config/kiln-release/nexus-state.json); a missing id is looked up on
the page by the file's name before a new file is created.
A version on the page cannot be taken back, so what a run has put up is written there too, and before each POST the file's
number of versions: after a run that broke off, the same command goes on where it stopped. When the answer to a POST was
lost, the page's number of versions says whether it landed.

Credentials: NEXUS_API_KEY in ~/.config/kiln-release/nexus.env (--env). The key goes only to the API host, never to
the storage URLs uploads go to, and is never printed or written anywhere.
"""
import argparse
import base64
import difflib
import hashlib
import http.client
import importlib.util
import json
import os
import re
import shutil
import stat
import sys
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
import zipfile

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.abspath(os.path.join(HERE, "..", ".."))
API = "https://api.nexusmods.com/v3"
MOD_ID = "24958054957357"  # Enshrouded (game 5811), game-scoped id 301
PAGE = "https://www.nexusmods.com/enshrouded/mods/301"
SINGLE_PART_MAX = 100 * 1024 * 1024
CONFIG = os.path.expanduser("~/.config/kiln-release")
SETTLE_S = 600  # after a POST without an answer: the page may show it late, so nothing is sent again before that

KINDS = {
    "launcher-windows": ("main", "Kiln Launcher (Windows)", "The Kiln Launcher for Windows: run the setup (per-user install). New versions come from the Files tab."),
    "launcher-linux": ("main", "Kiln Launcher (Linux)", "The Kiln Launcher for Linux: one AppImage, no install. New versions come from the Files tab."),
    "launcher-deb": ("optional", "Kiln Launcher (Linux .deb)", "The Kiln Launcher as a .deb package for Debian and Ubuntu. New versions come from the Files tab."),
    "runtime": ("optional", "Kiln runtime (manual install)", "The Kiln runtime alone, with kilnctl, for dedicated servers and manual installs."),
    "sdk": ("optional", "Kiln SDK (mod authors)", "The Kiln SDK packages, the kiln command line and the VS Code extension."),
    "server": ("optional", "Kiln server pack", "Kiln for a dedicated server, also a rented one with only FTP: unzip it into "
               "the server folder (the one with enshrouded_server.exe). Steps in KILN-SERVER-README.txt inside."),
}


class Fail(Exception):
    pass


class Refused(Fail):
    """The API said no (HTTP 4xx): what was asked did not happen."""


def log(msg):
    print(msg, flush=True)


# ---------------------------------------------------------------- HTTP


class Api:
    def __init__(self, base, key, app_version, dry):
        self.base = base.rstrip("/")
        self.key = key
        self.app_version = app_version
        self.dry = dry
        self.calls = []  # (method, path) for the report

    def _headers(self, extra=None):
        h = {"apikey": self.key, "Application-Name": "kiln-release", "Application-Version": self.app_version,
             "Accept": "application/json", "User-Agent": f"kiln-release/{self.app_version}"}
        h.update(extra or {})
        return h

    def call(self, method, path, body=None, ok=(200, 201, 204)):
        if self.dry and method != "GET":
            raise Fail(f"dry run: refusing {method} {path}")
        self.calls.append((method, path))
        data = None if body is None else json.dumps(body).encode()
        req = urllib.request.Request(self.base + path, data=data, method=method,
                                     headers=self._headers({"Content-Type": "application/json"} if data else None))
        try:
            with urllib.request.urlopen(req, timeout=60) as r:
                raw = r.read()
                if r.status not in ok:
                    raise Fail(f"{method} {path}: HTTP {r.status}")
                return json.loads(raw) if raw else None
        except urllib.error.HTTPError as e:
            try:
                detail = e.read()[:600].decode("utf-8", "replace")
            except (OSError, http.client.HTTPException):
                detail = "(no whole answer)"
            raise (Refused if 400 <= e.code < 500 and e.code != 408 else Fail)(f"{method} {path}: HTTP {e.code}: {detail}") from None
        except urllib.error.URLError as e:
            raise Fail(f"{method} {path}: {e.reason}") from None
        except (OSError, http.client.HTTPException) as e:  # the connection broke while the answer came
            raise Fail(f"{method} {path}: no whole answer: {e or type(e).__name__}") from None
        except ValueError:
            raise Fail(f"{method} {path}: the answer is not JSON") from None


def presigned(method, url, data, headers, what):
    """(status, headers, body) of a storage URL. No API key: these hosts are not Nexus's API."""
    u = urllib.parse.urlsplit(url)
    conn = (http.client.HTTPSConnection if u.scheme == "https" else http.client.HTTPConnection)(u.netloc, timeout=600)
    try:
        conn.request(method, u.path + ("?" + u.query if u.query else ""), body=data, headers={**headers, "Content-Length": str(len(data))})
        r = conn.getresponse()
        return r.status, {k.lower(): v for k, v in r.getheaders()}, r.read()
    except (OSError, http.client.HTTPException) as e:
        raise Fail(f"{what}: no whole answer: {e or type(e).__name__}") from None
    finally:
        conn.close()


def put_presigned(url, data, headers):
    status, headers, body = presigned("PUT", url, data, headers, "upload to storage")
    if status not in (200, 201, 204):
        raise Fail(f"upload to storage: HTTP {status}: {body[:300]!r}")
    return headers


def post_presigned(url, data, headers):
    status, _, body = presigned("POST", url, data, headers, "completing the multipart upload")
    if status not in (200, 201, 204) or b"<Error>" in body:
        raise Fail(f"completing the multipart upload: HTTP {status}: {body[:300]!r}")


# ---------------------------------------------------------------- the files


def release_version(folder):
    with open(os.path.join(folder, "updates", "github", "latest.json"), encoding="utf-8") as f:
        return json.load(f)["version"]


def built_from_commit(folder):
    """The commit README.txt names ("Built ... from commit <sha>"), as github-draft.sh reads it; None for a test build
    of a working tree (release.sh --worktree: "from the working tree at <sha> (a test build, not a release)") and for a
    build of a commit with other build scripts (KILN_RELEASE_OVERLAY: "from commit <sha> with build scripts from ...
    (a test build, not a release)")."""
    try:
        with open(os.path.join(folder, "README.txt"), encoding="utf-8") as f:
            text = f.read()
    except OSError:
        return None
    if "(a test build, not a release)" in text:
        return None
    m = re.search(r"from commit ([0-9a-f]{7,40})", text)
    return m.group(1) if m else None


def names_version(text, version):
    """Whether the page text names this release's version as a whole version: 0.2.0-dev.29.1 is not named by
    0.2.0-dev.29.17, nor 0.2.0 by 0.2.0-dev.29 (a sentence's full stop after it is fine)."""
    return re.search(r"(?<![0-9A-Za-z.+-])" + re.escape(version) + r"(?![0-9A-Za-z+-]|\.[0-9A-Za-z])", text) is not None


def one(folder, pattern):
    hits = [os.path.join(folder, n) for n in sorted(os.listdir(folder)) if re.fullmatch(pattern, n)] if os.path.isdir(folder) else []
    if len(hits) != 1:
        raise Fail(f"{folder}: expected one file like {pattern}, found {len(hits)}")
    return hits[0]


# the launcher kinds: the Nexus build (nexus/ in the release folder), which has no self-update; they archive the
# file's previous version when they add one (the versions up to 0.2.0-dev.14 had the self-update)
LAUNCHER_KINDS = ("launcher-windows", "launcher-linux", "launcher-deb")


def members(folder, kind, version):
    """The files that go into a kind's zip: (path, name in the zip, executable)."""
    rt, sdk = (os.path.join(folder, d) for d in ("runtime", "sdk"))
    # the launchers come from the Nexus build only, never linux/ or windows/ (those update themselves)
    lin, win = (os.path.join(folder, "nexus", d) for d in ("linux", "windows"))
    readme = os.path.join(folder, "nexus", "README.txt")
    if kind == "launcher-windows":
        return [(one(win, r".*_x64-setup\.exe"), None, False), (readme, "README.txt", False)]
    if kind == "launcher-linux":
        return [(one(lin, r".*\.AppImage"), None, True), (readme, "README.txt", False)]
    if kind == "launcher-deb":
        return [(one(lin, r".*_amd64\.deb"), None, False), (readme, "README.txt", False)]
    if kind == "runtime":
        # the files at the top; the bundle goes in unpacked (add_runtime_bundle) and the install text is the Nexus one
        # (install_text): never runtime/kiln-runtime-<v>.zip or runtime/INSTALL-RUNTIME.txt, which name the zip
        out = [(os.path.join(rt, "kilnctl"), None, True)]
        if os.path.isfile(os.path.join(rt, "kilnctl.exe")):
            out.append((os.path.join(rt, "kilnctl.exe"), None, False))
        # kilnctl's systemd user units (kiln@.service, kiln-backup@.service, kiln-backup@.timer, kiln-control@.service)
        out += [(os.path.join(rt, n), None, False) for n in sorted(os.listdir(rt)) if n.endswith((".service", ".timer"))]
        return out
    if kind == "server":
        return [(server_pack(folder, version), None, False)]
    if kind == "sdk":
        # the files at sdk/'s top only: sdk/feed/ (the NuGet feed, served from frostdev.io) and sdk/api/ (the API
        # reference, ~1,300 files) are folders for a web server, not for the zip. No archive goes in (0.2.0-dev.32's SDK
        # file was refused for two): kiln debug's helper goes in as the folder its zip is made from,
        # sdk/tools/debug-inspect/ (where kiln looks next to itself), and the MCP data zip stays out (kiln mcp downloads it
        # into the data folder's cache; GitHub and frostdev.io carry it)
        left_out = {
            f"kiln-debug-inspect-{version}.zip",
            f"kiln-library-check-{version}.zip",
            f"kiln-library-examples-{version}.zip",  # separate source download, kept out of nested archives
            f"kiln-mcp-data-{version}.zip",
        }
        out = [(os.path.join(sdk, n), None, n == "kiln") for n in sorted(os.listdir(sdk))
               if os.path.isfile(os.path.join(sdk, n)) and n not in left_out]
        helper = os.path.join(sdk, "tools", "debug-inspect")
        if os.path.isfile(os.path.join(helper, "manifest.json")):
            for root, dirs, names in os.walk(helper):
                dirs.sort()
                out += [(os.path.join(root, n), os.path.relpath(os.path.join(root, n), sdk).replace(os.sep, "/"), False)
                        for n in sorted(names)]
        elif os.path.isfile(os.path.join(sdk, f"kiln-debug-inspect-{version}.zip")):
            raise Fail(f"sdk/kiln-debug-inspect-{version}.zip without sdk/tools/debug-inspect/manifest.json: the SDK file "
                       "carries the helper's folder, never its zip (Nexus cannot scan an archive inside an archive)")
        checker = os.path.join(sdk, "library-check")
        if os.path.isfile(os.path.join(checker, "manifest.json")):
            for root, dirs, names in os.walk(checker):
                dirs.sort()
                for n in sorted(names):
                    src = os.path.join(root, n)
                    rel = os.path.relpath(src, sdk).replace(os.sep, "/")
                    out.append((src, rel, rel == "library-check/Kiln.LibraryCheck"))
        elif os.path.isfile(os.path.join(sdk, f"kiln-library-check-{version}.zip")):
            raise Fail(f"sdk/kiln-library-check-{version}.zip without sdk/library-check/manifest.json: the SDK file "
                       "carries the library checker's folder, never its zip (Nexus cannot scan an archive inside an archive)")
        return out + [(readme, "README.txt", False)]
    raise Fail(f"unknown kind {kind}")


def server_pack(folder, version):
    return os.path.join(folder, "runtime", f"kiln-server-{version}.zip")


def runtime_bundle(folder, version):
    return os.path.join(folder, "runtime", f"kiln-runtime-{version}.zip")


def runtime_folder(version):
    """The folder the runtime file holds the bundle in: what kilnctl bundle verify/install take there."""
    return f"kiln-runtime-{version}/"


def sources(folder, kind, version):
    """What a kind's zip is made from, for the dry run's report."""
    out = [os.path.relpath(src, folder) for src, _, _ in members(folder, kind, version)]
    if kind == "runtime":
        out = [f"{os.path.relpath(runtime_bundle(folder, version), folder)} (unpacked as {runtime_folder(version)})",
               f"INSTALL-RUNTIME.txt from {os.path.relpath(INSTALL_TEMPLATE, REPO)}"] + out
    return out


# Nexus Mods cannot scan an archive inside an archive and holds such a file in review: 0.2.0-dev.30.8's runtime file,
# which carried kiln-runtime-<v>.zip, stayed in review while every other file was available. A .nupkg and a .vsix are
# zips too, but Nexus takes them (the SDK file has always carried them and is available), so they are not listed; nor is
# a .deb (launcher-deb). ".tar*" is a .tar, plain or compressed: System.Formats.Tar.dll (.NET, in the runtime) is no archive.
NESTED_ARCHIVE = re.compile(r"\.(zip|7z|rar|gz|tgz|tar|tar\.(bz2|xz|zst|lz|lzma|lz4|z))$", re.IGNORECASE)


# archives Nexus takes inside a file: the SDK's packages and VS Code extension (zips), the launcher's .deb (an ar
# archive), its setup .exe and AppImage (installers that carry their payload compressed)
NESTED_OK = re.compile(r"\.(nupkg|vsix|deb|exe|appimage)$", re.IGNORECASE)
# an archive by its first bytes, whatever its name says (Nexus's scanner reads the bytes): zip, 7z, rar, gzip, xz,
# bzip2, zstd, cab, lz4; a tar has "ustar" at 257. None of the files of a release's runtime or server pack starts so
# (0.2.0-dev.30.8: 710 and 633 files).
ARCHIVE_MAGIC = ((b"PK\x03\x04", "zip"), (b"PK\x05\x06", "zip"), (b"7z\xbc\xaf\x27\x1c", "7z"), (b"Rar!\x1a\x07", "rar"),
                 (b"\x1f\x8b\x08", "gzip"), (b"\xfd7zXZ\x00", "xz"), (b"\x28\xb5\x2f\xfd", "zstd"), (b"MSCF\x00\x00\x00\x00", "cab"),
                 (b"\x04\x22\x4d\x18", "lz4"))


def archive_kind(head):
    """What archive `head` (a file's first 262 bytes or fewer) begins, or None."""
    for magic, kind in ARCHIVE_MAGIC:
        if head.startswith(magic):
            return kind
    if head[:3] == b"BZh" and head[3:4].isdigit() and head[4:10] == b"\x31\x41\x59\x26\x53\x59":
        return "bzip2"
    if head[257:262] == b"ustar":
        return "tar"
    return None


def nested_archives(path):
    """The entries of the zip at `path` that are archives themselves: by name (NESTED_ARCHIVE) or by their first bytes
    (archive_kind; a renamed archive is still one to Nexus), but for the kinds Nexus takes (NESTED_OK)."""
    found = []
    with zipfile.ZipFile(path) as z:
        for info in z.infolist():
            name = info.filename
            if info.is_dir() or NESTED_OK.search(name):
                continue
            if NESTED_ARCHIVE.search(name):
                found.append(name)
                continue
            with z.open(info) as f:
                kind = archive_kind(f.read(262))
            if kind:
                found.append(f"{name} (a {kind} archive by its bytes)")
    return found


def refuse_nested_archives(path):
    found = nested_archives(path)
    if found:
        more = f" and {len(found) - 5} more" if len(found) > 5 else ""
        raise Fail(f"{os.path.basename(path)} holds an archive inside the archive ({', '.join(found[:5])}{more}): Nexus Mods "
                   "cannot scan those and holds the file in review; not uploaded")


# what a kilnctl that takes a bundle folder prints after `bundle verify` of one (runner/kilnctl/src/bundle.rs, verify):
# kilnctl 0.2.0-dev.30.8 and older take only the zip, so the runtime file of their release cannot hold a folder
KILNCTL_FOLDER_MARK = b"the folder holds nothing else"


def refuse_old_kilnctl(folder, version):
    """The runtime file's kilnctl and kilnctl.exe must take the kiln-runtime-<v>/ folder its INSTALL-RUNTIME.txt
    names."""
    for src, _, _ in members(folder, "runtime", version):
        if os.path.basename(src) in ("kilnctl", "kilnctl.exe") and os.path.isfile(src):
            with open(src, "rb") as f:
                if KILNCTL_FOLDER_MARK not in f.read():
                    raise Fail(f"{os.path.relpath(src, folder)} does not take a bundle folder (kilnctl before 0.2.0-dev.30.9): "
                               "the runtime file's install steps would fail with it; not built")


RUNTIME_MANIFEST = "kiln-runtime.json"
# bundle::EXECUTABLE_HELPER and its component (crates/kiln-manage/src/bundle.rs): the one runtime file packed and
# installed 0755 (bundle::executable); every other one is 0644
EXECUTABLE_HELPER = ("kiln/tools/eml-inspect/linux-x86_64/kiln-eml-inspect", "eml")
INSTALL_TEMPLATE = os.path.join(REPO, "tools", "release", "templates", "INSTALL-RUNTIME-nexus.txt")


def safe_rel_path(name):
    """bundle::safe_rel_path: relative, '/' separated, no empty, . or .. part, no part ending in a dot or a space, no
    backslash, drive letter, stream name or control character."""
    if not name or name.startswith("/") or "\\" in name or any(ord(c) < 32 or c == ":" for c in name):
        return False
    return all(p not in ("", ".", "..") and not p.endswith((".", " ")) for p in name.split("/"))


def add_runtime_bundle(z, bundle, folder):
    """Writes the runtime bundle's entries into `z` below `folder` (kiln-runtime-<v>/), unpacked: the same names and
    bytes. Each is checked as kilnctl bundle verify checks the zip (a safe name, no link, listed in kiln-runtime.json
    with its size and sha256, nothing unlisted or missing) and gets its mode by bundle::executable (0755 for the
    archive inspector, 0644 for the rest; a bundle whose modes say otherwise is refused). Returns the manifest."""
    with zipfile.ZipFile(bundle) as inner:
        try:
            manifest = json.loads(inner.read(RUNTIME_MANIFEST))
            listed = {f["path"]: f for f in manifest["files"]}
            if not isinstance(manifest["version"], str):
                raise TypeError("version is not a string")
        except (KeyError, ValueError, TypeError) as e:
            raise Fail(f"{bundle}: no readable {RUNTIME_MANIFEST} ({e!r})") from None
        seen = set()
        for info in sorted(inner.infolist(), key=lambda i: i.filename.encode()):
            name, mode = info.filename, info.external_attr >> 16
            if not safe_rel_path(name.rstrip("/") if info.is_dir() else name):
                raise Fail(f"{bundle}: unsafe entry name {name!r}")
            if info.is_dir():
                continue
            if stat.S_IFMT(mode) not in (0, stat.S_IFREG):
                raise Fail(f"{bundle}: {name} is a link or a special entry")
            f = listed.get(name)
            if name != RUNTIME_MANIFEST and f is None:
                raise Fail(f"{bundle}: {name} is not in {RUNTIME_MANIFEST}")
            if name in seen:
                raise Fail(f"{bundle}: {name} is there twice")
            seen.add(name)
            exe = f is not None and (name, f.get("component")) == EXECUTABLE_HELPER
            if bool(mode & 0o111) != exe:
                raise Fail(f"{bundle}: {name} is packed {mode & 0o777:o}, but bundle::executable says "
                           f"{'0755' if exe else '0644'} (nexus.py's EXECUTABLE_HELPER and bundle.rs disagree?)")
            out = zipfile.ZipInfo(folder + name, date_time=info.date_time)
            out.create_system = 3
            out.external_attr = ((0o755 if exe else 0o644) | 0o100000) << 16
            out.compress_type = zipfile.ZIP_DEFLATED
            h, size = hashlib.sha256(), 0
            with inner.open(info) as src, z.open(out, "w") as dst:
                while chunk := src.read(1 << 20):
                    h.update(chunk)
                    size += len(chunk)
                    dst.write(chunk)
            if f is not None and (size != f.get("size") or h.hexdigest() != f.get("sha256")):
                raise Fail(f"{bundle}: {name} does not match {RUNTIME_MANIFEST} (size {size}, sha256 {h.hexdigest()})")
        missing = sorted(set(listed) - seen, key=str.encode)
        if missing or RUNTIME_MANIFEST not in seen:
            raise Fail(f"{bundle}: listed but not in the zip: {', '.join(missing[:5]) or RUNTIME_MANIFEST}")
    return manifest


def install_text(version, runtime_version):
    """The runtime file's INSTALL-RUNTIME.txt: tools/release/templates/INSTALL-RUNTIME-nexus.txt of the checkout
    nexus.py runs in, its commands on the kiln-runtime-<v>/ folder (the GitHub and frostdev.io downloads keep the zip
    and runtime/INSTALL-RUNTIME.txt)."""
    with open(INSTALL_TEMPLATE, encoding="utf-8") as f:
        text = f.read().replace("@VERSION@", version).replace("@RUNTIME_VERSION@", runtime_version)
    left = sorted(set(re.findall(r"@[A-Z_]+@", text)))
    if left:
        raise Fail(f"{INSTALL_TEMPLATE}: no value for {', '.join(left)}")
    return text


def make_zip(folder, kind, version, out_dir):
    if kind == "server":
        # already the archive to unzip into a server folder: it goes up as it is, never inside another zip
        src = server_pack(folder, version)
        if not os.path.isfile(src):
            raise Fail(f"missing {src}")
        path = os.path.join(out_dir, os.path.basename(src))
        shutil.copyfile(src, path)
        return path
    name = f"kiln-{'runtime-standalone' if kind == 'runtime' else kind}-{version}.zip"
    path = os.path.join(out_dir, name)
    tmp = path + ".tmp"
    try:
        with zipfile.ZipFile(tmp, "w", zipfile.ZIP_DEFLATED, compresslevel=6) as z:
            if kind == "runtime":
                bundle = runtime_bundle(folder, version)
                if not os.path.isfile(bundle):
                    raise Fail(f"missing {bundle}")
                refuse_old_kilnctl(folder, version)
                manifest = add_runtime_bundle(z, bundle, runtime_folder(version))
                info = zipfile.ZipInfo("INSTALL-RUNTIME.txt", date_time=(2026, 1, 1, 0, 0, 0))
                info.external_attr = (0o644 | 0o100000) << 16
                info.compress_type = zipfile.ZIP_DEFLATED
                z.writestr(info, install_text(version, manifest["version"]).encode("utf-8"))
            for src, arc, exe in members(folder, kind, version):
                if not os.path.isfile(src):
                    raise Fail(f"missing {src}")
                info = zipfile.ZipInfo(arc or os.path.basename(src), date_time=(2026, 1, 1, 0, 0, 0))
                info.external_attr = ((0o755 if exe else 0o644) | 0o100000) << 16
                info.compress_type = zipfile.ZIP_STORED if src.endswith((".AppImage", ".zip", ".nupkg", ".vsix", ".exe")) else zipfile.ZIP_DEFLATED
                with open(src, "rb") as f, z.open(info, "w") as dst:
                    while chunk := f.read(1 << 20):
                        dst.write(chunk)
        os.replace(tmp, path)
    finally:
        if os.path.exists(tmp):
            os.remove(tmp)
    return path


def validate_launcher_archive(path, repo):
    """Validate the immutable upload zip, not just its directory name or the source files before packaging."""
    spec = importlib.util.spec_from_file_location("kiln_release_scan", os.path.join(repo, "tools", "release", "lib", "release.py"))
    scan = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(scan)
    try:
        with open(os.path.join(repo, "launcher", "src-tauri", "tauri.conf.json"), encoding="utf-8") as f:
            pubkey = json.load(f)["plugins"]["updater"]["pubkey"].encode("ascii")
        needles = scan.updater_needles(pubkey=pubkey)
        with tempfile.TemporaryDirectory(prefix="kiln-nexus-check-") as tmp:
            report = scan.updater_scan(path, path, needles, tmp)
            problems = scan.updater_problems(report, path, needles, absent=True) + scan.runtime_problems(report, path, absent=True)
        with zipfile.ZipFile(path) as z:
            problems.extend(f"{n}: updater signature in Nexus upload" for n in z.namelist() if n.lower().endswith(".sig"))
    except (OSError, ValueError, KeyError, zipfile.BadZipFile) as e:
        raise Fail(f"cannot validate Nexus launcher archive {path}: {e}") from e
    if problems:
        raise Fail("Nexus launcher archive rejected: " + "; ".join(problems))


def md5_of(path):
    h = hashlib.md5()
    with open(path, "rb") as f:
        while chunk := f.read(1 << 20):
            h.update(chunk)
    return h


# ---------------------------------------------------------------- upload


def upload(api, path, single_max, poll_s=3.0, poll_limit_s=900):
    """Uploads one file through an upload session; returns its id once it is available."""
    size, name = os.path.getsize(path), os.path.basename(path)
    if size <= single_max:
        d = md5_of(path)
        up = api.call("POST", "/uploads", {"size_bytes": size, "filename": name, "md5": d.hexdigest()})["data"]
        with open(path, "rb") as f:
            put_presigned(up["presigned_url"], f.read(), {
                "Content-Disposition": f'attachment; filename="{name}"',
                "Content-MD5": base64.b64encode(d.digest()).decode(),
                "Content-Type": "application/octet-stream",
            })
        how = "single part"
    else:
        up = api.call("POST", "/uploads/multipart", {"size_bytes": size, "filename": name})["data"]
        part, urls = int(up["part_size_bytes"]), up["part_presigned_urls"]
        if part <= 0 or (size + part - 1) // part != len(urls):
            raise Fail(f"multipart: {len(urls)} part URLs for {size} bytes in parts of {part}")
        etags = []
        with open(path, "rb") as f:
            for i, url in enumerate(urls, 1):
                h = put_presigned(url, f.read(part), {})
                etag = h.get("etag")
                if not etag:
                    raise Fail(f"multipart: part {i} came back without an ETag")
                etags.append(etag)
        xml = "<CompleteMultipartUpload>" + "".join(
            f"<Part><PartNumber>{i}</PartNumber><ETag>{e}</ETag></Part>" for i, e in enumerate(etags, 1)) + "</CompleteMultipartUpload>"
        post_presigned(up["complete_presigned_url"], xml.encode(), {"Content-Type": "application/xml"})
        how = f"{len(urls)} parts"
    uid = up["id"]
    api.call("POST", f"/uploads/{uid}/finalise")
    waited = 0.0
    while True:
        state = api.call("GET", f"/uploads/{uid}")["data"]["state"]
        if state == "available":
            break
        if waited >= poll_limit_s:
            raise Fail(f"upload {uid} is still {state!r} after {poll_limit_s:.0f} s")
        time.sleep(poll_s)
        waited += poll_s
    log(f"  uploaded {name} ({size / 1048576:.1f} MB, {how}), upload {uid} available")
    return uid


# ---------------------------------------------------------------- state


def load_state(path):
    try:
        with open(path, encoding="utf-8") as f:
            return json.load(f)
    except FileNotFoundError:
        return {"format": 1, "files": {}, "releases": {}}


def save_state(path, state):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    tmp = path + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(state, f, indent=2)
        f.write("\n")
    os.replace(tmp, path)


def landed(sent, now, what):
    """Whether what an earlier run sent is on the page. `sent` is its record: None (nothing was sent), "done" (the answer
    came), or without an answer the page's number of versions before the POST and the time; now() is that number now."""
    if not sent or sent.get("done"):
        return bool(sent)
    have, before = now(), sent["before"]
    if None not in (have, before) and have == before + 1:
        return True
    if None in (have, before) or have != before:
        raise Fail(f"{what}: an earlier run sent it and got no answer; the page had {before} of it before and has {have} now. "
                   f"Look at {PAGE}: this script cannot tell whether it is there, and sends nothing")
    left = SETTLE_S - (time.time() - sent["at"])
    if left > 0:
        raise Fail(f"{what}: an earlier run sent it and got no answer; the page does not show it yet. Run this again in "
                   f"{left / 60:.0f} minutes or more: if it is still not there then, it is sent again")
    return False


def send(api, path, body, sent, key, before, save):
    """One POST that must not happen twice: sent[key] says so before it, and that it landed after it."""
    sent[key] = {"before": before, "at": time.time()}
    save()
    try:
        r = api.call("POST", path, body)
    except Refused:
        del sent[key]
        save()
        raise
    sent[key]["done"] = True
    save()
    return r


def sums_problems(folder):
    """What differs between the folder and its SHA256SUMS (release.py sums --check, as github-draft.sh and publish.sh run
    it before they upload): empty when every file matches."""
    path = os.path.join(folder, "SHA256SUMS")
    try:
        with open(path, encoding="utf-8") as f:
            want = dict(reversed(line.rstrip("\n").split("  ", 1)) for line in f if line.strip())
    except (OSError, ValueError) as e:
        return [f"SHA256SUMS: cannot read it ({e})"]
    files = []
    for d, dirs, names in os.walk(folder):
        dirs.sort()
        for n in sorted(names):
            rel = os.path.relpath(os.path.join(d, n), folder).replace(os.sep, "/")
            if rel != "SHA256SUMS":
                files.append(rel)
    problems = []
    for rel in files:
        if rel not in want:
            problems.append(f"SHA256SUMS: {rel}: in the folder, not listed")
            continue
        h = hashlib.sha256()
        with open(os.path.join(folder, rel), "rb") as f:
            for chunk in iter(lambda: f.read(1 << 20), b""):
                h.update(chunk)
        if h.hexdigest() != want[rel]:
            problems.append(f"SHA256SUMS: {rel}: differs")
    problems += [f"SHA256SUMS: {rel}: listed, not in the folder" for rel in sorted(set(want) - set(files))]
    return problems


def read_key(env_path):
    if not os.path.isfile(env_path):
        raise Fail(f"no Nexus API key: {env_path} with NEXUS_API_KEY=... is missing")
    with open(env_path, encoding="utf-8") as f:
        for line in f:
            line = line.strip()
            if line.startswith("NEXUS_API_KEY="):
                key = line.split("=", 1)[1].strip().strip("\"'")
                if key:
                    return key
    raise Fail(f"no Nexus API key: {env_path} has no NEXUS_API_KEY")


def check_api_url(url):
    u = urllib.parse.urlsplit(url)
    if u.scheme == "https":
        return
    if u.scheme == "http" and u.hostname in ("127.0.0.1", "localhost", "::1"):
        return  # tests
    raise Fail(f"{url}: the API key only goes over https (or to a loopback test server)")


def notes_for(folder, version):
    with open(os.path.join(folder, "RELEASE-NOTES.md"), encoding="utf-8") as f:
        text = f.read().strip()
    text = re.sub(r"^# .*\n+", "", text)
    return (text or f"Kiln {version}.")[:65000]


# ---------------------------------------------------------------- main


def run(argv=None):
    repo = REPO
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("folder")
    ap.add_argument("--publish", action="store_true", help="really upload and post (default: a dry run with GET calls only)")
    ap.add_argument("--sync-description", action="store_true", help="compare (and with --publish replace) the page's description")
    ap.add_argument("--only", help="comma list of kinds (" + ", ".join(KINDS) + ")")
    ap.add_argument("--mod", default=MOD_ID)
    ap.add_argument("--api", default=API)
    ap.add_argument("--env", default=os.path.join(CONFIG, "nexus.env"))
    ap.add_argument("--state", default=os.path.join(CONFIG, "nexus-state.json"))
    ap.add_argument("--description", default=os.path.join(repo, "docs", "kiln", "launcher", "nexus-description.bbcode"))
    ap.add_argument("--single-part-max", type=int, default=SINGLE_PART_MAX, help=argparse.SUPPRESS)
    ap.add_argument("--poll", type=float, default=3.0, help=argparse.SUPPRESS)
    ap.add_argument("--work", help="where the zips are made (default: RELEASE_DIR.nexus next to the folder)")
    a = ap.parse_args(argv)
    try:
        check_api_url(a.api)
        folder = os.path.abspath(a.folder)
        if a.publish and not built_from_commit(folder):
            raise Fail(f"{folder} was not built from a commit (a test build of a working tree?): never published")
        key = read_key(a.env)
        if a.publish and (problems := sums_problems(folder)):
            raise Fail(f"{folder} does not match its SHA256SUMS: never published\n  " + "\n  ".join(problems[:20]))
        version = release_version(folder)
        app_version = open(os.path.join(repo, "VERSION"), encoding="utf-8").read().strip()
        api = Api(a.api, key, app_version, dry=not a.publish)
        kinds = [k.strip() for k in a.only.split(",")] if a.only else list(KINDS)
        for k in kinds:
            if k not in KINDS:
                raise Fail(f"unknown kind {k}")
        if any(k in LAUNCHER_KINDS + ("sdk",) for k in kinds) and not os.path.isfile(os.path.join(folder, "nexus", "README.txt")):
            raise Fail(f"{folder} has no Nexus Mods build (nexus/): the launchers on Nexus must not update themselves; "
                       "build the release with tools/release/release.sh")
        win = os.path.join(folder, "nexus", "windows")
        if not (os.path.isdir(win) and any(n.endswith("-setup.exe") for n in os.listdir(win))):
            kinds = [k for k in kinds if k != "launcher-windows"]  # a build without Windows
        if "server" in kinds and not os.path.isfile(server_pack(folder, version)):
            if a.only:
                raise Fail(f"{folder} has no server pack (runtime/kiln-server-{version}.zip)")
            kinds = [k for k in kinds if k != "server"]  # a release from before the server pack
        if "sdk" in kinds and not os.path.isdir(os.path.join(folder, "sdk")):
            if a.only:
                raise Fail(f"{folder} has no sdk/ (a --launcher-only release): its SDK file stays at the previous release")
            kinds = [k for k in kinds if k != "sdk"]  # a --launcher-only release: the SDK file keeps its last version
            log("no sdk/ (a --launcher-only release): the SDK file on the page keeps its previous version")
        if a.sync_description:
            # the page text comes from the checkout nexus.py runs in, not from the release folder: 0.2.0-dev.29.2's
            # first sync, run from a checkout behind the release commit, put 0.2.0-dev.29.1's text up
            with open(a.description, encoding="utf-8") as f:
                if not names_version(f.read(), version):
                    raise Fail(f"{a.description} does not name {version}: --sync-description would put another "
                               "release's page text up. Run nexus.py from a checkout at the release commit (its "
                               "nexus-description.bbcode names the version), or pass --description FILE")

        mode = "PUBLISH" if a.publish else "dry run (GET only)"
        log(f"Nexus Mods: Kiln {version} from {folder} [{mode}]")
        mod = api.call("GET", f"/mods/{a.mod}")["data"]
        log(f"page: {mod.get('name')} (mod {mod.get('id')}, game-scoped {mod.get('game_scoped_id')}), "
            f"status {mod.get('status')}, version field {mod.get('version')!r} -> the main files set it to {version!r}")
        files = api.call("GET", f"/mods/{a.mod}/files")["data"]["mod_files"]
        by_name = {f["name"]: f for f in files}
        log(f"files on the page: {len(files)}" + "".join(f"\n  {f['name']} (id {f['id']}, {f.get('versions_count', '?')} versions)" for f in files))

        state = load_state(a.state)
        if state.get("releases", {}).get(version) and a.publish:
            raise Fail(f"{version} was already uploaded ({a.state}); nothing to do")
        sent = state.setdefault("sent", {}).setdefault(version, {})  # what a run of this version that broke off has sent
        work = a.work or folder.rstrip("/") + ".nexus"
        os.makedirs(work, exist_ok=True)
        plan = []
        for k in kinds:
            category, name, desc = KINDS[k]
            if landed(sent.get(k), lambda: by_name.get(name, {"versions_count": 0}).get("versions_count"), name):
                if name not in by_name:
                    raise Fail(f"{name}: an earlier run uploaded it, but the page does not list it: look at {PAGE}")
                log(f"{k}: an earlier run uploaded {version} already")
                state.setdefault("files", {})[k] = by_name[name]["id"]
                continue
            z = make_zip(folder, k, version, work)
            refuse_nested_archives(z)
            if k in LAUNCHER_KINDS:
                validate_launcher_archive(z, repo)
            # the page's own listing first: its ids are the ones /mod-files/{id} takes (POST /mod-files answers with
            # another id, which 0.2.0-dev.10 stored and dev.11 then could not add a version to)
            fid = (by_name.get(name) or {}).get("id")
            if not fid:
                fid = state.get("files", {}).get(k)
                if fid and not any(f.get("id") == fid and f.get("name") == name for f in files):
                    raise Fail(f"state for {k} points to file {fid}, which is not the listed {name!r}; "
                               "refusing to add a version to another file group")
            size = os.path.getsize(z)
            plan.append((k, category, name, desc, z, fid))
            how = "single part" if size <= a.single_part_max else "multipart"
            target = f"new version of file {fid}" if fid else "a new file"
            if fid and k in LAUNCHER_KINDS:
                target += ", archiving its previous version"
            inside = ", ".join(sources(folder, k, version))
            log(f"{k}: {os.path.basename(z)} ({size / 1048576:.1f} MB, {how}, md5 {md5_of(z).hexdigest()}) -> {target}, "
                f"{category}, name {name!r}, version {version!r}" + (", sets the page version" if category == "main" else ""))
            log(f"  from {inside}")
        notes = notes_for(folder, version)
        log(f"changelog for {version}: {len(notes)} characters, first line: {notes.splitlines()[0][:100]!r}")

        if a.sync_description:
            want = open(a.description, encoding="utf-8").read().strip()
            # the site stores line breaks as "<br />" before each line; compare the text itself
            have = re.sub(r"<br\s*/?>", "", mod.get("description") or "").strip()
            if want == have:
                log("description: the page already has nexus-description.bbcode")
            else:
                diff = list(difflib.unified_diff(have.splitlines(), want.splitlines(), "page", "nexus-description.bbcode", lineterm="", n=1))
                log(f"description: {len(diff)} diff lines" + ("\n" + "\n".join(diff[:400]) if diff else ""))

        if not a.publish:
            log("dry run: nothing uploaded or changed. --publish does it.")
            return 0

        def save():
            save_state(a.state, state)

        for k, category, name, desc, z, fid in plan:
            log(f"{k}:")
            uid = upload(api, z, a.single_part_max, poll_s=a.poll)
            body = {"upload_id": uid, "name": name, "version": version, "description": desc, "file_category": category,
                    "allow_mod_manager_download": False, "primary_mod_manager_download": False,
                    "update_mod_version": category == "main"}
            before = by_name.get(name, {"versions_count": 0}).get("versions_count")
            if fid:
                # a launcher's new version (no self-update) archives the previous one (which may have had it)
                vbody = {**body, "archive_existing_file": True} if k in LAUNCHER_KINDS else body
                r = send(api, f"/mod-files/{fid}/versions", vbody, sent, k, before, save)["data"]
                log(f"  version {r['version']['id']} added to file {fid}" + (", the previous version archived" if k in LAUNCHER_KINDS else ""))
            else:
                r = send(api, "/mod-files", {**body, "mod_id": a.mod}, sent, k, before, save)["data"]
                listed = {f["name"]: f for f in api.call("GET", f"/mods/{a.mod}/files")["data"]["mod_files"]}
                fid = (listed.get(name) or {}).get("id") or r["id"]
                log(f"  file {fid} created")
            state.setdefault("files", {})[k] = fid
            save()

        def changelogs():
            return sum(e.get("version") == version for e in api.call("GET", f"/mods/{a.mod}/changelogs")["data"])

        if landed(sent.get("changelog"), changelogs, f"the changelog of {version}"):
            log(f"an earlier run posted the changelog of {version} already")
        else:
            send(api, f"/mods/{a.mod}/changelogs", {"version": version, "changelog": notes}, sent, "changelog", 0, save)
            log(f"changelog posted for {version}")
        if a.sync_description:
            api.call("PATCH", f"/mods/{a.mod}", {"description": open(a.description, encoding="utf-8").read().strip()})
            log("description replaced")
        state.setdefault("releases", {})[version] = {"files": {k: state["files"][k] for k in kinds},
                                                     "at": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())}
        del state["sent"][version]
        save()
        log(f"done: {PAGE} (the page's publishing status is unchanged)")
        return 0
    except Fail as e:
        print(f"nexus: {e}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(run())
