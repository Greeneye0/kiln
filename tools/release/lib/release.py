#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Helpers for tools/release/*.sh (docs/kiln/launcher/releasing.md).

  manifest   write an update manifest (latest.json): Tauri's static updater format + Kiln's fields (--beta N: a test
             build's, version X.Y.Z-dev.N+beta.B; docs/kiln/launcher/releasing.md "Test builds")
  order      compare two build ids as the launcher's updater does (prints -1, 0 or 1)
  sums       write or check SHA256SUMS for a release folder
  verify     check a Tauri updater signature (.sig) against the public key and the version it must be signed for
  deb        print a .deb's control fields and file list (what dpkg-deb -I / -c show), checking them
  scan       look inside every file and archive of a folder for things that must not ship: game data, home paths,
             keys, passwords, tokens
  offset     print where the squashfs of an AppImage starts (for unsquashfs -o)
  glibc      check every Linux ELF of a folder (in the AppImage, deb, rpm and zips too) needs no glibc symbol version
             above a limit (objdump -p version references), so the builds run on older distros (Steam Deck, Ubuntu 22.04)
  updater    look inside launcher builds (AppImage, deb, NSIS setup, an installed exe) for the self-update: its update
             feeds, the updater key, the updater plugin. --absent: the Nexus Mods build must have none of it;
             --present: a direct build must have it all. And for the Kiln runtime: the Nexus Mods build carries it
             (--runtime ZIP: that very one) and nothing that downloads it; a direct build downloads it (--runtime-pin
             FILE: the release's pin is in every launcher binary) and carries none
"""
import argparse
import base64
import hashlib
import io
import json
import os
import re
import shutil
import stat
import struct
import subprocess
import sys
import tarfile
import tempfile
import tomllib
import zipfile
from datetime import datetime, timezone

# ---------------------------------------------------------------- manifest


def mod_api():
    """kiln.api: the mod API version (Kiln.Mods.ApiVersion) of the commit being released ($KILN_GIT, else HEAD), for a
    launcher that has not updated itself yet. None, and the manifest does not say: it cannot be read."""
    repo = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", "..", ".."))
    source = f"{os.environ.get('KILN_GIT') or 'HEAD'}:managed/Kiln.Api/Mods.cs"
    shown = subprocess.run(["git", "-C", repo, "show", source], capture_output=True, encoding="utf-8", errors="replace")
    found = re.search(r'public const string ApiVersion = "([^"]+)"', shown.stdout)
    return found.group(1) if found else None


def cmd_manifest(a):
    """--entry KEYS=URL|SIG|FILE: KEYS a comma list of updater targets (linux-x86_64-appimage,linux-x86_64)."""
    notes = open(a.notes, encoding="utf-8").read().strip() if a.notes else ""
    platforms = {}
    for e in a.entry:
        keys, rest = e.split("=", 1)
        url, sig, path = rest.split("|")
        entry = {
            "url": url,
            "signature": open(sig, encoding="ascii").read().strip(),
            "sha256": sha256_file(path),
            "size": os.path.getsize(path),
        }
        for k in keys.split(","):
            platforms[k] = entry
    beta = build_beta(a.version)
    if (a.beta is not None or beta is not None) and (a.beta != beta or a.channel != "beta"):
        raise SystemExit(f"manifest: a test build needs --channel beta, --beta N and the version X.Y.Z-dev.N+beta.N (got {a.version}, --beta {a.beta}, --channel {a.channel})")
    m = {
        "version": a.version,
        "notes": notes,
        "pub_date": a.date or datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
        "platforms": platforms,
        "kiln": {"format": 1, "channel": a.channel, "page": a.page},
    }
    if beta is not None:
        m["kiln"]["beta"] = beta
    if getattr(a, "base_release", None):
        m["kiln"]["baseRelease"] = beta_floor(a.base_release, a.version)
    if a.runtime:
        m["kiln"]["runtime"] = a.runtime
    if api := getattr(a, "api", None) or mod_api():
        m["kiln"]["api"] = api
    os.makedirs(os.path.dirname(os.path.abspath(a.out)), exist_ok=True)
    with open(a.out, "w", encoding="utf-8") as f:
        json.dump(m, f, indent=2)
        f.write("\n")


# ---------------------------------------------------------------- build order (launcher/src-tauri/src/selfupdate/feed.rs, Build)

_SEMVER = re.compile(r"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-([0-9A-Za-z.-]+))?(?:\+([0-9A-Za-z.-]+))?$")


def build_beta(build_id):
    """A test build's beta number: the build metadata `beta.<n>` (n >= 1, no leading zero), else None."""
    m = _SEMVER.match(build_id)
    if not m or not m.group(5):
        return None
    b = re.fullmatch(r"beta\.([1-9]\d{0,8})", m.group(5))
    return int(b.group(1)) if b else None


def build_order(a, b):
    """-1, 0, 1: semver precedence (build metadata ignored), then at the same version a final build above its test
    builds and a higher beta number above a lower one (what the launcher's updater does)."""
    def key(v):
        m = _SEMVER.match(v)
        if not m:
            raise ValueError(f"not a version: {v}")
        return [int(m.group(i)) for i in (1, 2, 3)], m.group(4)

    def pre_cmp(x, y):
        if x == y:
            return 0
        if x is None:
            return 1
        if y is None:
            return -1
        xs, ys = x.split("."), y.split(".")
        for p, q in zip(xs, ys):
            if p == q:
                continue
            pn, qn = p.isdigit(), q.isdigit()
            if pn and qn:
                return -1 if int(p) < int(q) else 1
            if pn != qn:
                return -1 if pn else 1
            return -1 if p < q else 1
        return (len(xs) > len(ys)) - (len(xs) < len(ys))

    (na, pa), (nb, pb) = key(a), key(b)
    if na != nb:
        return -1 if na < nb else 1
    c = pre_cmp(pa, pb)
    if c:
        return c
    ba, bb = build_beta(a), build_beta(b)
    if ba == bb:
        return 0
    if ba is None:
        return 1
    if bb is None:
        return -1
    return -1 if ba < bb else 1


def beta_floor(tag, build_id):
    base = tag.removeprefix("v")
    if not _SEMVER.fullmatch(base) or "beta" in base or "+" in base or build_order(base, build_id) >= 0:
        raise ValueError(f"cannot determine a release floor from {tag!r} for {build_id}")
    return base


def cmd_order(a):
    print(build_order(a.a, a.b))


# ---------------------------------------------------------------- sums


def sha256_file(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for b in iter(lambda: f.read(1 << 20), b""):
            h.update(b)
    return h.hexdigest()


def release_files(root):
    out = []
    for d, dirs, files in os.walk(root):
        dirs.sort()
        for n in sorted(files):
            p = os.path.join(d, n)
            rel = os.path.relpath(p, root).replace(os.sep, "/")
            if rel != "SHA256SUMS":
                out.append(rel)
    return out


def cmd_sums(a):
    path = os.path.join(a.dir, "SHA256SUMS")
    if a.check:
        want = {}
        for line in open(path, encoding="utf-8"):
            h, name = line.rstrip("\n").split("  ", 1)
            want[name] = h
        files = release_files(a.dir)
        bad = [f for f in files if want.get(f) != sha256_file(os.path.join(a.dir, f))]
        missing = sorted(set(want) - set(files))
        extra = sorted(set(files) - set(want))
        for f in bad:
            print(f"SHA256SUMS: {f}: differs", file=sys.stderr)
        for f in missing:
            print(f"SHA256SUMS: {f}: listed, not in the folder", file=sys.stderr)
        for f in extra:
            print(f"SHA256SUMS: {f}: in the folder, not listed", file=sys.stderr)
        if bad or missing or extra:
            sys.exit(1)
        print(f"SHA256SUMS: {len(files)} files match")
        return
    with open(path, "w", encoding="utf-8") as f:
        for rel in release_files(a.dir):
            f.write(f"{sha256_file(os.path.join(a.dir, rel))}  {rel}\n")


# ---------------------------------------------------------------- minisign (Tauri updater signatures)


def _lines(b64text):
    return base64.b64decode(b64text.strip()).decode("utf-8").splitlines()


def verify_sig(data_path, sig_b64, pub_b64, version=None):
    """Returns the trusted comment. Raises ValueError on any mismatch."""
    from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PublicKey
    from cryptography.exceptions import InvalidSignature

    pub = base64.b64decode(_lines(pub_b64)[1])
    if len(pub) != 42 or pub[:2] != b"Ed":
        raise ValueError("public key: not a minisign Ed25519 key")
    key_id, pk = pub[2:10], Ed25519PublicKey.from_public_bytes(pub[10:])
    lines = _lines(sig_b64)
    if len(lines) < 4 or not lines[2].startswith("trusted comment: "):
        raise ValueError("signature: not a minisign signature")
    sig = base64.b64decode(lines[1])
    alg, sig_key, sig_bytes = sig[:2], sig[2:10], sig[10:]
    if sig_key != key_id:
        raise ValueError(f"signature: made with key {sig_key[::-1].hex().upper()}, not {key_id[::-1].hex().upper()}")
    data = open(data_path, "rb").read()
    if alg == b"ED":
        msg = hashlib.blake2b(data, digest_size=64).digest()
    elif alg == b"Ed":
        msg = data
    else:
        raise ValueError(f"signature: unknown algorithm {alg!r}")
    trusted = lines[2][len("trusted comment: "):]
    try:
        pk.verify(sig_bytes, msg)
        pk.verify(base64.b64decode(lines[3]), sig_bytes + trusted.encode("utf-8"))
    except InvalidSignature:
        raise ValueError("signature: does not match the file")
    if version is not None:
        signed = dict(f.split(":", 1) for f in trusted.split("\t") if ":" in f).get("version")
        if signed != version:
            raise ValueError(f"signature: signed for version {signed!r}, expected {version!r}")
    return trusted


def cmd_verify(a):
    pub = open(a.pubkey, encoding="ascii").read()
    ok = True
    for f in a.files:
        try:
            t = verify_sig(f, open(f + ".sig", encoding="ascii").read(), pub, a.version)
            print(f"signature OK: {os.path.basename(f)} ({t.split(chr(9))[-1]})")
        except (ValueError, OSError) as e:
            print(f"signature FAILED: {f}: {e}", file=sys.stderr)
            ok = False
    sys.exit(0 if ok else 1)


# ---------------------------------------------------------------- .deb (ar + tar)


def ar_members(path):
    with open(path, "rb") as f:
        if f.read(8) != b"!<arch>\n":
            raise ValueError("not an ar archive")
        while True:
            h = f.read(60)
            if len(h) < 60:
                return
            name = h[:16].decode().strip().rstrip("/")
            size = int(h[48:58].decode().strip())
            data = f.read(size)
            if size % 2:
                f.read(1)
            yield name, data


def deb_parts(path):
    control, files = None, []
    for name, data in ar_members(path):
        if name.startswith("control.tar"):
            with tarfile.open(fileobj=io.BytesIO(data)) as t:
                m = next((x for x in t.getmembers() if x.name.lstrip("./") == "control"), None)
                control = t.extractfile(m).read().decode() if m else None
        elif name.startswith("data.tar"):
            with tarfile.open(fileobj=io.BytesIO(data)) as t:
                files = [(m.name, m.size, m.mode) for m in t.getmembers()]
    return control, files


def cmd_deb(a):
    control, files = deb_parts(a.file)
    if not control:
        sys.exit(f"{a.file}: no control file")
    fields = dict(l.split(": ", 1) for l in control.splitlines() if ": " in l and not l.startswith(" "))
    print(control.strip())
    print(f"files: {len(files)}")
    for n, s, _ in files:
        if not n.endswith("/"):
            print(f"  {n} ({s} bytes)")
    errors = []
    # Debian orders "~" before anything: a pre-release 0.2.0-dev.9 may be written 0.2.0~dev.9
    if fields.get("Version") not in (a.version, a.version.replace("-", "~", 1)):
        errors.append(f"Version {fields.get('Version')!r}, expected {a.version!r}")
    if fields.get("Architecture") != "amd64":
        errors.append(f"Architecture {fields.get('Architecture')!r}")
    names = {n.lstrip("./") for n, _, _ in files}
    for need in a.need:
        if need not in names:
            errors.append(f"missing {need}")
    if errors:
        sys.exit("deb: " + "; ".join(errors))
    print("deb OK")


# ---------------------------------------------------------------- AppImage


def appimage_offset(path):
    with open(path, "rb") as f:
        h = f.read(64)
    if h[:4] != b"\x7fELF" or h[4] != 2:
        raise ValueError("not a 64-bit ELF")
    shoff, = struct.unpack_from("<Q", h, 0x28)
    shentsize, shnum = struct.unpack_from("<HH", h, 0x3A)
    return shoff + shentsize * shnum


def cmd_offset(a):
    print(appimage_offset(a.file))


# ---------------------------------------------------------------- scan

# file names that are the game's own data (never shipped), and build leftovers
BAD_NAMES = [
    # (.kfc files are judged by content below: a test fixture may carry the name)
    (re.compile(r"(?i)(^|/)enshrouded(_server)?\.exe$"), "the game's executable"),
    (re.compile(r"(?i)(^|/)steam_api64\.dll$"), "Steam's DLL from the game"),
    (re.compile(r"(?i)\.ksd$"), "a save file"),
    (re.compile(r"(?i)(^|/)(assets-local|editor-assets|admin-assets)/"), "art made from the game"),
    (re.compile(r"(?i)(^|/)\.env$"), "an env file"),
    (re.compile(r"(?i)(^|/)(updater|authenticode)\.(key|env)$"), "a release key or credentials"),
    # lab-only parts (dev.32): kiln-labbot (bot players, native/services/labbot) and the labbot-test mod (their control
    # channel, mods/tests/labbot-test) go to lab servers only (tools/deploy-server.sh, policy "any"); no player's bundle,
    # server pack, SDK or sample may carry them, in any archive ("!" separates an archive from a file in it)
    (re.compile(r"(?i)(^|[/!])kiln-labbot\.(dll|pdb)$"), "kiln-labbot, the lab-only bot player service (lab servers only)"),
    # kiln-devbridge (native/spikes/devbridge, a developer tool that serves the console and WM_CLOSE over a local pipe)
    # and its Windows test programs are built on request only and never shipped, in any archive
    (re.compile(r"(?i)(^|[/!])kiln-devbridge\.(dll|pdb)$"), "kiln-devbridge, the developer bridge (a developer tool, never shipped)"),
    (re.compile(r"(?i)(^|[/!])devbridge-(pipe|plugin)-test\.(exe|pdb)$"), "a kiln-devbridge test program (a developer tool, never shipped)"),
    (re.compile(r"(?i)(^|[/!])labbot-test/"), "the labbot-test mod (lab servers only)"),
    (re.compile(r"(?i)(^|[/!])LabBotTest\.(dll|pdb)$"), "the labbot-test mod's assembly (lab servers only)"),
    (re.compile(r"(?i)(^|[/!])lab-agent/"), "the lab-agent mod (lab servers only)"),
    (re.compile(r"(?i)(^|[/!])LabAgent\.(dll|pdb)$"), "the lab-agent mod's assembly (lab servers only)"),
    (re.compile(r"(?i)(^|[/!])hit-listener/"), "the hit-listener mod (lab servers only)"),
    (re.compile(r"(?i)(^|[/!])HitListener\.(dll|pdb)$"), "the hit-listener mod's assembly (lab servers only)"),
    (re.compile(r"(?i)(^|[/!])tools-test/"), "the tools-test mod (lab servers only)"),
    (re.compile(r"(?i)(^|[/!])ToolsTest\.(dll|pdb)$"), "the tools-test mod's assembly (lab servers only)"),
    (re.compile(r"(?i)(^|[/!])aitarget-lab/"), "the aitarget-lab mod (lab servers only)"),
    (re.compile(r"(?i)(^|[/!])AiTargetLab\.(dll|pdb)$"), "the aitarget-lab mod's assembly (lab servers only)"),
    (re.compile(r"(?i)(^|[/!])damage-lab/"), "the damage-lab mod (lab servers only)"),
    (re.compile(r"(?i)(^|[/!])DamageLab\.(dll|pdb)$"), "the damage-lab mod's assembly (lab servers only)"),
    (re.compile(r"(?i)(^|[/!])atkspeed-test/"), "the atkspeed-test mod (lab servers only)"),
    (re.compile(r"(?i)(^|[/!])AtkSpeedTest\.(dll|pdb)$"), "the atkspeed-test mod's assembly (lab servers only)"),
    (re.compile(r"(?i)(^|[/!])modattr-lab(-test)?/"), "the modattr-lab mod (lab servers only)"),
    (re.compile(r"(?i)(^|[/!])ModAttrLabTest\.(dll|pdb)$"), "the modattr-lab mod's assembly (lab servers only)"),
    (re.compile(r"(?i)(^|[/!])carried-lab-test/"), "the carried-lab-test mod (lab servers only)"),
    (re.compile(r"(?i)(^|[/!])CarriedLabTest\.(dll|pdb)$"), "the carried-lab-test mod's assembly (lab servers only)"),
    (re.compile(r"(?i)(^|[/!])routines-travel-test/"), "the routines-travel-test mod (lab servers only)"),
    (re.compile(r"(?i)(^|[/!])RoutinesTravelTest\.(dll|pdb)$"), "the routines-travel-test mod's assembly (lab servers only)"),
    (re.compile(r"(?i)(^|[/!])tool-materials-test/"), "the tool-materials-test mod (lab servers only)"),
    (re.compile(r"(?i)(^|[/!])ToolMaterialsTest\.(dll|pdb)$"), "the tool-materials-test mod's assembly (lab servers only)"),
]
# The release's corresponding source (source/kiln-<version>-src.tar.gz, git archive of the commit) holds lab-only mod
# source folders like every other test mod: source nobody runs, so the folder rules do not apply inside it. Built
# parts (kiln-labbot.dll/.pdb, LabBotTest.dll/.pdb, ToolsTest.dll/.pdb) are refused there too.
SOURCE_ARCHIVE = re.compile(r"^source/[^/!]+-src\.tar\.gz!")
SOURCE_ALLOWED = {"the labbot-test mod (lab servers only)", "the lab-agent mod (lab servers only)", "the hit-listener mod (lab servers only)",
                  "the tools-test mod (lab servers only)", "the aitarget-lab mod (lab servers only)",
                  "the damage-lab mod (lab servers only)",
                  "the atkspeed-test mod (lab servers only)", "the modattr-lab mod (lab servers only)",
                  "the carried-lab-test mod (lab servers only)", "the routines-travel-test mod (lab servers only)",
                  "the tool-materials-test mod (lab servers only)"}
# Test fixtures that carry a refused name on purpose, each allowed by its exact bytes only: repository path -> (size,
# sha256). pr-q4's save-backup fixture (schema/fixtures/save-backup: the backup format the core's host test and
# kiln-manage's restore test read) names a world file the way a backup holds one; its 6 bytes ("world0") are no save.
# Allowed only at that path in the release's corresponding source (kiln-<version>/<path> in source/kiln-<version>-src.tar.gz)
# and only while its bytes are these: a changed file at that path, or a .ksd anywhere else, is a save file again.
PINNED_FIXTURES = {
    "schema/fixtures/save-backup/client/20261204T120000Z-1a2b3c4d5e6f/steam-12345/world0.ksd":
        (6, "d38a8139dbc4e7a913ec5b77554b54b0c3c43b6fdce636264eebfe9eaa2be521"),
}
SOURCE_PATH = re.compile(r"^source/kiln-[^/!]+-src\.tar\.gz!kiln-[^/!]+/(?P<path>[^!]+)$")


def pinned_fixture(where, data):
    """True when `where` is a PINNED_FIXTURES path in the source archive and `data` is exactly its pinned bytes."""
    m = SOURCE_PATH.match(where)
    pin = PINNED_FIXTURES.get(m.group("path")) if m else None
    return pin is not None and len(data) == pin[0] and hashlib.sha256(data).hexdigest() == pin[1]


BAD_BYTES = [
    # the build machine's home folder (from the environment, so this file does not match itself)
    (re.compile(re.escape(os.path.expanduser("~").encode()) + rb"(?![\w.-])"), "a home path"),
    # a PEM key with its body (libraries that parse PEM carry the bare marker as text)
    (re.compile(rb"-----BEGIN (RSA |EC |DSA |OPENSSH |ENCRYPTED )?PRIVATE KEY-----\r?\n[A-Za-z0-9+/=\r\n:,-]{64,}"), "a private key"),
    # the minisign secret key's header, as text and in base64 (split, so this file does not match itself)
    (re.compile(b"rsign encrypted " + b"secret key"), "a minisign secret key"),
    (re.compile(b"dW50cnVzdGVkIGNvbW1lbnQ6IHJzaWdu" + b"IGVuY3J5cHRlZCBzZWNyZXQga2V5"), "a minisign secret key (base64)"),
    (re.compile(rb"\b(ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{36}\b"), "a GitHub token"),
    (re.compile(rb"\bgithub_pat_[A-Za-z0-9_]{60,}"), "a GitHub token"),
    (re.compile(rb"\bAKIA[0-9A-Z]{16}\b"), "an AWS key"),
    (re.compile(rb"AZURE_CLIENT_SECRET\s*=\s*\S{8,}"), "an Azure secret"),
    (re.compile(rb"\bxox[baprs]-[A-Za-z0-9-]{10,}"), "a Slack token"),
]


# in an env file beside the login to a registry, and no secret: the address everybody pulls the server image from, as the docs name it
PUBLIC_NAMES = {b"REGISTRY_HOST", b"REGISTRY_REPO"}


def secrets_from_files(paths):
    """Literal secrets (the updater key's password, credential values) to look for, never printed. All but PUBLIC_NAMES."""
    out = []
    for p in paths:
        p = os.path.expanduser(p)
        if not os.path.isfile(p):
            continue
        with open(p, "rb") as f:
            text = f.read()
        if p.endswith(".toml"):
            try:
                out.extend(v for v in _texts(tomllib.loads(text.decode())) if len(v) >= 8)
            except ValueError:
                sys.exit(f"{p} is no TOML that can be read, so nothing can be looked for")
        elif p.endswith(".env"):
            for line in text.splitlines():
                if b"=" in line and not line.lstrip().startswith(b"#"):
                    k, v = line.split(b"=", 1)
                    v = v.strip().strip(b"\"'")
                    if len(v) >= 8 and not PUBLIC_NAMES.intersection(k.split()[-1:]):
                        out.append(v)
        else:
            v = text.strip()
            if len(v) >= 8 or (v and p.endswith(".password")):
                out.append(v)
                if p.endswith(".key") and _is_b64(v):
                    lines = base64.b64decode(v).splitlines()
                    out.extend(l for l in lines[1:2] if len(l) >= 16)
    return out


def _texts(v):
    """Every text in what a TOML file holds."""
    if isinstance(v, str):
        return [v.strip().encode()]
    return [t for x in (v.values() if isinstance(v, dict) else v if isinstance(v, list) else ()) for t in _texts(x)]


def _is_b64(v):
    try:
        base64.b64decode(v, validate=True)
        return True
    except Exception:
        return False


class Scanner:
    """strict: an archive is judged by what it holds, not by its name, and one that cannot be looked into is a problem and never silence."""

    def __init__(self, literals, tmp, strict=False):
        self.literals = literals
        self.tmp = tmp
        self.strict = strict
        self.problems = []
        self.files = 0
        self.archives = 0

    def bad(self, where, what):
        self.problems.append(f"{where}: {what}")

    def scan_bytes(self, where, data):
        self.files += 1
        system_lib = re.search(r"(^|/)usr/lib/[^!]*\.so(\.[0-9]+)*$", where)
        for rx, what in BAD_BYTES:
            if what == "a private key" and system_lib:
                continue  # distro libraries (GnuTLS) carry public self-test keys
            m = rx.search(data)
            if m:
                # Do not print surrounding bytes: even a home-path match may sit next to a password/key.
                self.bad(where, what)
        for lit in self.literals:
            if lit in data:
                self.bad(where, "a release secret (key password or credential)")
        # A KFC container starts "KFC" + a version, then binary header fields (NUL bytes within the first 16 bytes on
        # every build seen). Text that merely starts with "KFC4-..." (ShroudForge's German analysis notes) is not one.
        if (data[:3] == b"KFC" and b"\0" in data[:64]) or (re.search(r"(?i)\.kfc(_data|_resources)?$", where) and len(data) > 4096):
            self.bad(where, "game data (a KFC container)")

    def scan_name(self, where, data=None):
        in_source = SOURCE_ARCHIVE.match(where) is not None
        for rx, what in BAD_NAMES:
            if in_source and what in SOURCE_ALLOWED:
                continue
            if rx.search(where) and not (data is not None and pinned_fixture(where, data)):
                self.bad(where, what)

    def scan_file(self, path, where, depth=0):
        data = open(path, "rb").read()
        self.scan_name(where, data)
        self.scan_bytes(where, data)
        if depth > 4 and not self.strict:
            return
        kind = archive_kind(path, data)
        if self.strict:
            kind = kind or packed_kind(path, data)
            if kind and depth > 8:
                self.bad(where, f"a {kind} archive inside more than 8 others: not looked into")
                return
        if kind:
            self.archives += 1
            d = tempfile.mkdtemp(dir=self.tmp)
            try:
                GlibcScan.extract(kind, path, d)
            except Exception as e:  # noqa: BLE001
                self.bad(where, f"cannot open the {kind} archive to check it: {e}")
                return
            for base, dirs, files in os.walk(d):
                for n in files:
                    p = os.path.join(base, n)
                    if os.path.islink(p) or not os.path.isfile(p):
                        continue
                    self.scan_file(p, f"{where}!{os.path.relpath(p, d)}", depth + 1)
            shutil.rmtree(d, ignore_errors=True)


def archive_kind(path, data):
    n = path.lower()
    if data[:4] == b"PK\x03\x04" or data[:4] == b"PK\x05\x06":
        return "zip"
    if data[:2] == b"\x1f\x8b" and (n.endswith(".tar.gz") or n.endswith(".tgz")):
        return "tgz"
    if data[:4] == b"\x28\xb5\x2f\xfd" and n.endswith(".tar.zst"):
        return "tzst"
    if data[:8] == b"!<arch>\n" and n.endswith(".deb"):
        return "deb"
    if data[:4] == b"\xed\xab\xee\xdb":
        return "rpm"
    if data[:4] == b"\x7fELF" and data[8:11] == b"AI\x02":
        return "appimage"
    if data[:2] == b"MZ" and b"Nullsoft" in data[:1 << 20] and n.endswith(".exe"):
        return "nsis"
    return None


# 7z, cab, rar, lz4, squashfs, a Windows installer (.msi), a Mac package
PACKED = (b"7z\xbc\xaf\x27\x1c", b"MSCF\0\0\0\0", b"Rar!\x1a\x07", b"\x04\x22\x4d\x18", b"hsqs", b"\xd0\xcf\x11\xe0\xa1\xb1\x1a\xe1", b"xar!")


def packed_kind(path, data):
    """What archive_kind leaves out or to the file's name: a tar, or something compressed, that 7z opens or fails on. None for a program."""
    if data[:4] == b"\x7fELF" or data[:2] == b"MZ":
        return None
    if data[:2] == b"\x1f\x8b" and data[2:3] != b"\x08" or data[:3] == b"BZh" and data[4:10] != b"1AY&SY":
        return None  # it only begins like gzip or bzip2
    if data.startswith(PACKED) or data[-512:-508] == b"koly":  # the last: a Mac disk image
        return "packed"
    return GlibcScan.archive(path, data[:512])


def extract(kind, path, dest):
    if kind == "zip":
        with zipfile.ZipFile(path) as z:
            links = []
            for m in z.infolist():
                if m.is_dir():
                    continue
                target = os.path.join(dest, os.path.normpath(m.filename).lstrip("/\\").replace("..", "_"))
                os.makedirs(os.path.dirname(target), exist_ok=True)
                if stat.S_ISLNK(m.external_attr >> 16):
                    links.append((target, os.fsdecode(z.read(m))))
                    continue
                with z.open(m) as src, open(target, "wb") as out:
                    shutil.copyfileobj(src, out)
            # Parents were all created before any links, so no archive write follows a link out of dest.
            for target, link in links:
                os.symlink(link, target)
    elif kind == "tgz":
        with tarfile.open(path) as t:
            t.extractall(dest, filter="data")
    elif kind == "tzst":
        # the zstd program, not the tarfile module's: that one needs Python 3.14
        with subprocess.Popen(["zstd", "-dcq", "--long=27", "--", os.path.abspath(path)], stdout=subprocess.PIPE) as z:
            with tarfile.open(fileobj=z.stdout, mode="r|") as t:
                t.extractall(dest, filter="data")
            z.stdout.read()
        if z.returncode != 0:
            raise ValueError(f"zstd exit {z.returncode}")
    elif kind == "deb":
        for name, data in ar_members(path):
            if name.startswith(("control.tar", "data.tar")):
                sub = os.path.join(dest, name.split(".")[0])
                os.makedirs(sub)
                with tarfile.open(fileobj=io.BytesIO(data)) as t:
                    t.extractall(sub, filter="data")
    elif kind == "appimage":
        off = appimage_offset(path)
        subprocess.run(["unsquashfs", "-q", "-n", "-no-xattrs", "-o", str(off), "-d", os.path.join(dest, "squashfs-root"), path],
                       check=True, stdout=subprocess.DEVNULL)
    elif kind == "rpm":
        # Unwrap by content, not the payload filename (.cpio, .cpio.zstd, or no useful suffix).
        payload = os.path.join(dest, "rpm-payload")
        with open(payload, "wb") as f:
            subprocess.run(["7z", "x", "-so", "--", path], check=True, stdout=f, stderr=subprocess.PIPE)
        for level in range(4):
            with open(payload, "rb") as f:
                head = f.read(8)
            cpio = head.startswith((b"070701", b"070702", b"070707", b"\xc7q", b"q\xc7"))
            if not cpio and not head.startswith((b"\x1f\x8b", b"BZh", b"\xfd7zXZ\x00", b"\x28\xb5\x2f\xfd")):
                raise ValueError("unrecognized RPM payload; expected compressed cpio")
            sub = os.path.join(dest, f"payload-{level}")
            os.mkdir(sub)
            if head.startswith(b"\x28\xb5\x2f\xfd"):   # 7z reads zstd since 24.01 only
                if not shutil.which("zstd"):
                    raise ValueError("this rpm is packed with zstd: the program zstd is needed to open it")
                with open(os.path.join(sub, "payload"), "wb") as f:
                    subprocess.run(["zstd", "-q", "-d", "-c", "--", payload], check=True, stdout=f, stderr=subprocess.PIPE)
            else:
                subprocess.run(["7z", "x", "-y", f"-o{sub}", "--", payload], check=True,
                               stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
            os.remove(payload)
            if cpio:
                break
            files = os.listdir(sub)
            if len(files) != 1:
                raise ValueError("compressed RPM payload did not yield one cpio archive")
            payload = os.path.join(sub, files[0])
            if os.path.islink(payload) or not os.path.isfile(payload):
                raise ValueError("compressed RPM payload is not a regular file")
        else:
            raise ValueError("too many compression layers in RPM payload")
    elif kind == "nsis":
        subprocess.run(["7z", "x", "-y", f"-o{dest}", path], check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)


def cmd_scan(a):
    literals = secrets_from_files(a.secret_file)
    tmp = tempfile.mkdtemp(prefix="kiln-scan-", dir=a.tmp)
    s = Scanner(literals, tmp, a.strict)
    try:
        for rel in a.files or release_files(a.dir):
            s.scan_file(os.path.join(a.dir, rel), rel)
    finally:
        shutil.rmtree(tmp, ignore_errors=True)
    print(f"scan: {s.files} files checked, {s.archives} archives opened, {len(literals)} literal secrets looked for")
    if s.problems:
        for p in s.problems[:200]:
            print(f"scan: {p}", file=sys.stderr)
        if len(s.problems) > 200:
            print(f"scan: ... {len(s.problems) - 200} more", file=sys.stderr)
        sys.exit(1)
    print("scan: clean")


# ---------------------------------------------------------------- updater (the self-update in a launcher build)

# what the self-update leaves in a launcher binary (launcher/src-tauri/src/selfupdate/feed.rs, tauri.conf.json): the
# update feeds (frostdev.io, GitHub's stable, dev and beta channels), the updater's public key (in the embedded config),
# the updater plugin's crate (its source paths in panic messages) and the installing of mod updates. The Nexus Mods build
# has none of them.
UPDATE_FEEDS = [
    ("the frostdev.io update feed", b"frostdev.io/kiln/updates"),
    ("the GitHub stable update feed", b"/releases/latest/download/latest.json"),
    ("the GitHub dev update feed", b"/releases/download/updates-dev"),
    ("the GitHub beta update feed", b"/releases/download/updates-beta"),
]
# Installing mod updates comes with the self-update (kiln-manage's feature mod-updates, and the launcher's commands for
# it). One mark for each part only that has, none of them a sentence a player reads: a file it keeps, a key it writes, a
# command. A direct build's launcher holds every one. Nothing in the Nexus Mods package may, and that includes the Kiln
# runtime it carries: choose names no other part of Kiln has ("undo.json" is no mark, a runtime DLL holds it).
MOD_UPDATES = [
    ("updating mods: switching to the new versions (updates::apply)", b"switching.json"),
    ("updating mods: the copy Undo goes back to (updates::before)", b"dataSwapped"),
    ("updating mods: the list of updates (updates::history)", b"switchedOn"),
    ("updating mods: automatic updates and choices (updates::auto, choice)", b"sharedToo"),
    ("updating mods: a server's mods (updates::apply::server)", b"kiln-update-stage"),
    ("updating mods: the launcher's commands (commands::mod_updates)", b"mod_updates_apply_queued"),
]
UPDATER_PLUGIN = ("the updater plugin (tauri-plugin-updater)", b"tauri-plugin-updater")
LAUNCHER_BINARIES = ("kiln-launcher", "kiln-launcher.exe")
BUILD_MARKERS = {
    "direct": b"KILN-LAUNCHER-DISTRIBUTION:direct:self-update=1",
    "nexus": b"KILN-LAUNCHER-DISTRIBUTION:nexus:self-update=0",
}
# Where a launcher gets its Kiln runtime (launcher/src-tauri/src/distribution.rs runtime_marker): the direct build
# downloads the one it is paired with and carries none; the Nexus Mods build carries it and downloads none.
RUNTIME_MARKERS = {"direct": b"KILN-LAUNCHER-RUNTIME:fetch", "nexus": b"KILN-LAUNCHER-RUNTIME:carried"}
# what the download leaves in a binary (crates/kiln-manage/src/runtime_fetch.rs, runtime_pack.rs; the pin names the pack)
RUNTIME_FETCH = [
    ("the runtime's download (its build marker)", re.compile(re.escape(RUNTIME_MARKERS["direct"]))),
    ("the runtime's download (its network rules)", re.compile(rb"Kiln's runtime downloads")),
    ("the runtime's download address", re.compile(rb"github\.com/frostdev-ops/kiln/releases/download/v")),
    ("a runtime pin", re.compile(rb"kiln-runtime-[0-9][0-9A-Za-z.-]*\.tar\.zst")),
]
RUNTIME_MANIFEST = "kiln-runtime.json"


def updater_needles(pubkey_file=None, *, pubkey=None):
    """(what, bytes, binary only): feeds and key anywhere; plugin signatures in native binaries only
    (the bundled THIRD-PARTY-NOTICES.txt names every crate of the workspace)."""
    pub = pubkey if pubkey is not None else open(pubkey_file, "rb").read().strip()
    if not pub:
        raise ValueError("empty updater public key")
    needles = [(w, n, False) for w, n in (*UPDATE_FEEDS, *MOD_UPDATES)]
    needles.append(("the updater public key (tauri.conf.json)", pub, False))
    try:  # the key itself: the second line of the base64-decoded minisign public key file
        key_line = base64.b64decode(pub).splitlines()[1].strip()
        if len(key_line) >= 40:
            needles.append(("the updater public key (decoded)", key_line, False))
    except Exception:  # noqa: BLE001
        pass
    needles.append((*UPDATER_PLUGIN, True))
    needles.append(("the updater plugin's Rust symbols", b"tauri_plugin_updater", True))
    needles.append(("the updater IPC plugin", b"plugin:updater|", True))
    return needles


def is_runtime_bundle(path):
    """A Kiln runtime bundle by what is in it, whatever its name."""
    try:
        with zipfile.ZipFile(path) as z:
            return RUNTIME_MANIFEST in z.namelist()
    except (OSError, zipfile.BadZipFile):
        return False


def updater_scan(path, label, needles, tmp, depth=0, out=None, root=None, seen=None, pin=None):
    """{"binaries": [where], "found": [(what, where)]} for one launcher build and everything inside it; also the launcher
    binaries' build markers, which of them hold PIN (the bytes of the release's runtime pin), what else belongs to the
    runtime's download ("fetch"), and the runtime bundles inside ("runtimes": {where: sha256})."""
    out = out if out is not None else {"binaries": [], "found": [], "markers": {}, "problems": [], "package": False,
                                       "runtime_markers": {}, "pinned": set(), "fetch": [], "runtimes": {}}
    root = os.path.realpath(root or os.path.dirname(os.path.abspath(path)))
    seen = seen if seen is not None else set()
    if os.path.islink(path):
        target = os.path.realpath(path)
        if not target.startswith(root + os.sep) or not os.path.isfile(target):
            out["problems"].append(f"{label}: dangling or external symlink")
            return out
        path = target
    if path in seen:
        return out
    seen.add(path)
    with open(path, "rb") as f:
        data = f.read()
    # Names are not evidence: a text file named kiln-launcher must not make the absence scan pass. Check every
    # native binary for plugin code, including renamed executables and shared libraries.
    is_bin = data.startswith(b"\x7fELF") or data.startswith(b"MZ")
    kind = archive_kind(path, data) or (GlibcScan.archive(path, data[:512]) if not is_bin else None)
    is_launcher = os.path.basename(path).lower() in LAUNCHER_BINARIES and is_bin and kind is None
    if is_launcher:
        out["binaries"].append(label)
        out["markers"][label] = {dist for dist, marker in BUILD_MARKERS.items() if marker in data}
        out["runtime_markers"][label] = {dist for dist, marker in RUNTIME_MARKERS.items() if marker in data}
        if pin and pin in data:
            out["pinned"].add(label)
    if is_bin:
        out["fetch"] += [(what, label) for what, rx in RUNTIME_FETCH if rx.search(data)]
    if kind and depth == 0:
        out["package"] = True
    if kind == "zip" and is_runtime_bundle(path):
        out["runtimes"][label] = hashlib.sha256(data).hexdigest()
    for what, needle, binary_only in needles:
        if (is_bin or not binary_only) and (needle in data or needle.decode("ascii").encode("utf-16le") in data):
            out["found"].append((what, label))
    if is_bin and BUILD_MARKERS["direct"] in data:
        out["found"].append(("the direct build's compiled self-update feature", label))
    del data
    if kind:
        if depth >= 32:
            out["problems"].append(f"{label}: archive nesting exceeds 32; contents not checked")
            return out
        d = tempfile.mkdtemp(dir=tmp)
        try:
            GlibcScan.extract(kind, path, d)
            for base, dirs, files in os.walk(d):
                dirs.sort()
                for n in dirs:
                    p = os.path.join(base, n)
                    if os.path.islink(p):
                        target = os.path.realpath(p)
                        if not target.startswith(d + os.sep) or not os.path.isdir(target):
                            out["problems"].append(f"{label}!{n}: external directory symlink")
                for n in sorted(files):
                    p = os.path.join(base, n)
                    if not os.path.islink(p) and not os.path.isfile(p):
                        continue
                    updater_scan(p, f"{label}!{os.path.relpath(p, d)}", needles, tmp, depth + 1, out, d, seen, pin)
        except Exception as e:  # noqa: BLE001
            out["problems"].append(f"{label}: cannot inspect {kind}: {e}")
        finally:
            shutil.rmtree(d, ignore_errors=True)
    return out


def updater_problems(r, label, needles, absent):
    problems = list(r["problems"])
    if not r["binaries"]:
        problems.append(f"{label}: no launcher binary ({' or '.join(LAUNCHER_BINARIES)}) found inside: nothing was checked")
    expected = "nexus" if absent else "direct"
    for binary in r["binaries"]:
        if r["markers"][binary] != {expected}:
            problems.append(f"{binary}: missing or conflicting compiled distribution marker (expected {expected})")
        if not absent:
            in_bin = {what for what, where in r["found"] if where == binary}
            # Plugin source paths are a secondary absence check, not guaranteed by optimized Rust builds.
            required = [what for what, _, binary_only in needles if not binary_only and "decoded" not in what]
            problems.extend(f"{binary}: the launcher binary lacks {what}" for what in required if what not in in_bin)
    if absent:
        problems.extend(f"{where}: {what}" for what, where in sorted(set(r["found"])))
    return problems


def runtime_problems(r, label, absent, pin=None, runtime_sha=None):
    """Where the build gets its Kiln runtime. absent (the Nexus Mods build): it carries one, the released one when
    RUNTIME_SHA names it (an installed .exe alone has none inside), and nothing of the download. The direct build: every
    launcher binary downloads the runtime and holds the release's PIN; no runtime is in the package."""
    problems, want = [], "nexus" if absent else "direct"
    for binary in r["binaries"]:
        if r["runtime_markers"][binary] != {want}:
            problems.append(f"{binary}: missing or conflicting runtime marker (expected {RUNTIME_MARKERS[want].decode()})")
        if not absent and pin and binary not in r["pinned"]:
            problems.append(f"{binary}: the launcher does not hold this release's runtime pin")
    if not absent:
        return problems + [f"{where}: a Kiln runtime in a launcher that downloads it" for where in sorted(r["runtimes"])]
    problems += [f"{where}: {what}" for what, where in sorted(set(r["fetch"]))]
    if r["package"] and runtime_sha and set(r["runtimes"].values()) != {runtime_sha}:
        problems.append(f"{label}: it does not carry this release's Kiln runtime (found {', '.join(sorted(r['runtimes'])) or 'none'})")
    return problems


def cmd_updater(a):
    needles = updater_needles(a.pubkey)
    pin = None
    if a.runtime_pin:
        with open(a.runtime_pin, "rb") as f:
            pin = f.read()
        if not pin.strip():
            sys.exit(f"updater: {a.runtime_pin} is empty")
    runtime_sha = sha256_file(a.runtime) if a.runtime else None
    tmp = tempfile.mkdtemp(prefix="kiln-updater-", dir=a.tmp)
    problems = []
    try:
        for f in a.files:
            r = updater_scan(f, f, needles, tmp, pin=pin)
            found = sorted(set(r["found"]))
            print(f"{f}: launcher binaries {', '.join(r['binaries']) or 'none'}")
            for what, _, _ in needles:
                hits = [w for x, w in found if x == what]
                print(f"  found  {what}: {', '.join(hits[:4])}" if hits else f"  absent {what}")
            problems.extend(updater_problems(r, f, needles, a.absent))
            problems.extend(runtime_problems(r, f, a.absent, pin, runtime_sha))
            print(f"  Kiln runtime inside: {', '.join(sorted(r['runtimes'])) or 'none'}")
        for d in a.no_sig or []:
            for base, _, files in os.walk(d):
                problems += [f"{os.path.join(base, n)}: an updater signature (.sig) in a build without self-update"
                             for n in files if n.endswith(".sig")]
    finally:
        shutil.rmtree(tmp, ignore_errors=True)
    if problems:
        for p in problems:
            print(f"updater: {p}", file=sys.stderr)
        sys.exit(1)
    print("updater: " + ("none of the self-update and of the runtime's download in these builds" if a.absent
                         else "every build has its self-update and downloads its runtime"))


# ---------------------------------------------------------------- frontend (the pages a launcher build packs)

# the English words of installing mod updates, which the Nexus Mods build's pages must not have (launcher/vite.config.ts)
MOD_UPDATE_WORDS = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..", "launcher", "src", "i18n", "en.json")


def mod_update_sentences(path=MOD_UPDATE_WORDS):
    """The `modInstall` sentences a built page keeps byte for byte (no quotes or braces to escape) and that no other
    part of the launcher says."""
    with open(path, encoding="utf-8") as f:
        words = json.load(f)
    own = words.pop("modInstall")

    def leaves(v):
        if isinstance(v, str):
            yield v
        else:
            for x in v.values():
                yield from leaves(x)

    others = "\n".join(leaves(words))
    return sorted({s for s in leaves(own) if len(s) >= 20 and re.fullmatch(r"[A-Za-z0-9 ,.:]+", s) and s not in others})


# A screen of installing mod updates asks for its words by name (`t("modInstall.…")`): its code alone, without the words.
MOD_UPDATE_SCREEN = re.compile(rb"[\"'`]modInstall\.[A-Za-z]+(?:\.[A-Za-z]+)*")


def cmd_frontend(a):
    needles = mod_update_sentences(a.words)
    if len(needles) < 10:
        sys.exit(f"frontend: only {len(needles)} sentences to look for in {a.words}")
    pages = b""
    for base, _, files in os.walk(a.dist):
        for n in sorted(files):
            if n.endswith((".js", ".css", ".html", ".json")):
                with open(os.path.join(base, n), "rb") as f:
                    pages += f.read() + b"\n"
    if not pages:
        sys.exit(f"frontend: no built pages in {a.dist}")
    found = [s for s in needles if s.encode() in pages]
    screens = sorted({m.group()[1:].decode() for m in MOD_UPDATE_SCREEN.finditer(pages)})
    if a.absent and screens:
        sys.exit(f"frontend: {a.dist}: the Nexus Mods build's pages hold screens of installing mod updates: {', '.join(screens[:8])}")
    if a.present and not screens:
        sys.exit(f"frontend: {a.dist}: no screen of installing mod updates in a direct build's pages")
    wrong = found if a.absent else [s for s in needles if s not in found]
    if wrong:
        for s in wrong[:20]:
            print(f"frontend: {'has' if a.absent else 'misses'}: {s}", file=sys.stderr)
        sys.exit(f"frontend: {a.dist}: {len(wrong)} of {len(needles)} sentences of installing mod updates "
                 + ("in the Nexus Mods build's pages" if a.absent else "missing from a direct build's pages"))
    print(f"frontend: {a.dist}: " + (f"none of the {len(needles)} sentences" if a.absent else f"all {len(needles)} sentences")
          + " of installing mod updates")


# ---------------------------------------------------------------- glibc

# glibc's non-numeric version markers and the release that brought them (an unknown one counts as too new)
GLIBC_ABI = {"ABI_DT_RELR": "2.36"}


def _ver(s):
    return tuple(int(x) for x in s.split("."))


def elf_glibc(path):
    """Only version requirements, including symbol-less ABI markers. Definitions and filenames are not needs.
    objdump -p succeeds for static executables too; an objdump error must never turn into an empty success."""
    r = subprocess.run(["objdump", "-p", os.path.abspath(path)], stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                       env={**os.environ, "LC_ALL": "C"})
    if r.returncode != 0:
        err = r.stderr.decode(errors="replace").strip()
        return set(), err or f"objdump exit {r.returncode}"
    refs = r.stdout.partition(b"Version References:\n")[2]
    return {m.decode() for m in re.findall(rb"^\s+0x[0-9a-f]+\s+0x[0-9a-f]+\s+\S+\s+GLIBC_(\S+)\s*$",
                                          refs, re.M)}, None


class GlibcScan:
    def __init__(self, limit, tmp):
        self.limit = _ver(limit)
        self.tmp = tmp
        self.rows = []      # (top-level file, max version or "-", ELF count)
        self.problems = []  # "where: what"

    def scan_top(self, path, rel, root=None):
        self.elfs, self.max = 0, None
        self.walk(path, rel, 0, root or os.path.dirname(os.path.abspath(path)))
        self.rows.append((rel, ".".join(map(str, self.max)) if self.max else "-", self.elfs))

    def walk(self, path, where, depth, root):
        if os.path.islink(path):
            target = os.path.realpath(path)
            if not target.startswith(os.path.realpath(root) + os.sep) or not os.path.isfile(target):
                self.problems.append(f"{where}: dangling symlink or target outside the scanned tree")
            else:
                self.walk(target, where, depth, root)
            return
        with open(path, "rb") as f:
            head = f.read(512)
        if head[:4] == b"\x7fELF":
            self.check_elf(path, where)
        kind = self.archive(path, head)
        if not kind:
            return
        if depth >= 32:
            self.problems.append(f"{where}: archive nesting exceeds 32; contents not checked")
            return
        d = tempfile.mkdtemp(dir=self.tmp)
        before = self.elfs
        try:
            try:
                self.extract(kind, path, d)
            except Exception as e:  # noqa: BLE001
                self.problems.append(f"{where}: cannot open the {kind} to check it: {e}")
                return
            for base, dirs, files in os.walk(d):
                dirs.sort()
                for n in dirs:
                    p = os.path.join(base, n)
                    if os.path.islink(p):
                        target = os.path.realpath(p)
                        if (target != d and not target.startswith(d + os.sep)) or not os.path.isdir(target):
                            self.problems.append(f"{where}!{os.path.relpath(p, d)}: dangling or external directory symlink")
                for n in sorted(files):
                    p = os.path.join(base, n)
                    if not os.path.islink(p) and not os.path.isfile(p):
                        continue
                    self.walk(p, f"{where}!{os.path.relpath(p, d)}", depth + 1, d)
            if kind in ("rpm", "deb", "appimage") and self.elfs == before:
                self.problems.append(f"{where}: no ELF files found inside the {kind}")
        finally:
            shutil.rmtree(d, ignore_errors=True)

    @staticmethod
    def archive(path, head):
        if head[:4] == b"\x7fELF" and head[8:11] == b"AI\x02":
            return "appimage"
        if head[:8] == b"!<arch>\n" and path.lower().endswith(".deb"):
            return "deb"
        if head[:4] == b"\xed\xab\xee\xdb":
            return "rpm"
        if head[:4] in (b"PK\x03\x04", b"PK\x05\x06"):
            return "zip"
        if head[257:262] == b"ustar":
            return "tar"
        if head[:4] == b"\x28\xb5\x2f\xfd" and path.lower().endswith(".tar.zst"):
            return "tzst"
        if head.startswith((b"\x1f\x8b", b"BZh", b"\xfd7zXZ\x00", b"\x28\xb5\x2f\xfd", b"070701", b"070702", b"070707")):
            return "packed"  # gzip/bzip2/xz/zstd and cpio, also inside an RPM
        return None

    @staticmethod
    def extract(kind, path, dest):
        if kind == "tar":
            with tarfile.open(path) as t:
                t.extractall(dest, filter="data")
        elif kind == "packed":
            subprocess.run(["7z", "x", "-y", f"-o{dest}", "--", os.path.abspath(path)], check=True,
                           stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
        else:
            # Static inspection: never execute a release binary just to audit its glibc requirements.
            extract(kind, path, dest)

    def check_elf(self, path, where):
        self.elfs += 1
        vers, err = elf_glibc(path)
        if err:
            self.problems.append(f"{where}: objdump -T failed: {err}")
            return
        if "PRIVATE" in vers:
            self.problems.append(f"{where}: needs GLIBC_PRIVATE (tied to one exact glibc build)")
        for v in sorted(vers):
            if v != "PRIVATE" and v not in GLIBC_ABI and not re.fullmatch(r"[0-9]+(?:\.[0-9]+)+", v):
                self.problems.append(f"{where}: needs unknown GLIBC_{v}")
        # (version, name): GLIBC_ABI_DT_RELR counts as 2.36
        nums = sorted(((_ver(GLIBC_ABI.get(v, v)), v if v in GLIBC_ABI else GLIBC_ABI.get(v, v)) for v in vers
                       if v in GLIBC_ABI or re.fullmatch(r"[0-9]+(?:\.[0-9]+)+", v)), reverse=True)
        if not nums:
            return
        if self.max is None or nums[0][0] > self.max:
            self.max = nums[0][0]
        over = [n for v, n in nums if v > self.limit]
        if over:
            self.problems.append(f"{where}: needs GLIBC_{over[0]}" + (f" (also {', '.join(over[1:])})" if over[1:] else ""))


def cmd_glibc(a):
    tmp = tempfile.mkdtemp(prefix="kiln-glibc-", dir=a.tmp)
    s = GlibcScan(a.max, tmp)
    try:
        paths = a.files
        top = os.path.abspath(a.dir)
        if not paths:
            paths = []
            visited = set()
            for base, dirs, files in os.walk(top, followlinks=True):
                dirs.sort()
                resolved = os.path.realpath(base)
                if resolved in visited:
                    dirs[:] = []
                    continue
                visited.add(resolved)
                for n in list(dirs):
                    p = os.path.join(base, n)
                    rel = os.path.relpath(p, top).replace(os.sep, "/")
                    if rel in ("source", "windows", "updates", "nexus/windows"):
                        dirs.remove(n)
                    elif os.path.realpath(p) != os.path.realpath(top) and not os.path.realpath(p).startswith(os.path.realpath(top) + os.sep):
                        s.problems.append(f"{rel}: directory symlink outside the release")
                        dirs.remove(n)
                paths.extend(os.path.join(base, n) for n in sorted(files) if n != "SHA256SUMS")
        for p in paths:
            ap = os.path.abspath(p)
            s.scan_top(p, os.path.relpath(ap, top) if ap.startswith(top + os.sep) else p,
                       top if not a.files else os.path.dirname(ap))
    finally:
        shutil.rmtree(tmp, ignore_errors=True)
    print(f"glibc: limit GLIBC_{a.max}; the newest glibc symbol version each file (and everything inside it) needs:")
    for rel, mx, n in s.rows:
        if n:
            print(f"  {rel:<64} {mx:>6}  ({n} ELF file{'s' if n != 1 else ''})")
    if not any(n for _, _, n in s.rows):
        s.problems.append("no Linux ELF files found")
    if s.problems:
        for p in s.problems[:200]:
            print(f"glibc: {p}", file=sys.stderr)
        if len(s.problems) > 200:
            print(f"glibc: ... {len(s.problems) - 200} more", file=sys.stderr)
        sys.exit(1)
    print("glibc: OK")


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = p.add_subparsers(dest="cmd", required=True)
    m = sub.add_parser("manifest")
    m.add_argument("--version", required=True)
    m.add_argument("--channel", required=True, choices=["stable", "dev", "beta"])
    m.add_argument("--base-release")
    m.add_argument("--beta", type=int, help="a test build's beta number (the version must end in +beta.N)")
    m.add_argument("--notes")
    m.add_argument("--date")
    m.add_argument("--page", default="https://frostdev.io/kiln")
    m.add_argument("--runtime")
    m.add_argument("--api", help="mod API of a sealed export that has no git history")
    m.add_argument("--entry", action="append", required=True)
    m.add_argument("--out", required=True)
    m.set_defaults(fn=cmd_manifest)
    f = sub.add_parser("beta-floor")
    f.add_argument("tag")
    f.add_argument("build_id")
    f.set_defaults(fn=lambda a: print(beta_floor(a.tag, a.build_id)))
    o = sub.add_parser("order")
    o.add_argument("a")
    o.add_argument("b")
    o.set_defaults(fn=cmd_order)
    s = sub.add_parser("sums")
    s.add_argument("dir")
    s.add_argument("--check", action="store_true")
    s.set_defaults(fn=cmd_sums)
    v = sub.add_parser("verify")
    v.add_argument("--pubkey", required=True)
    v.add_argument("--version")
    v.add_argument("files", nargs="+")
    v.set_defaults(fn=cmd_verify)
    d = sub.add_parser("deb")
    d.add_argument("file")
    d.add_argument("--version", required=True)
    d.add_argument("--need", action="append", default=[])
    d.set_defaults(fn=cmd_deb)
    c = sub.add_parser("scan")
    c.add_argument("dir")
    c.add_argument("files", nargs="*", help="only these files (paths inside dir)")
    c.add_argument("--secret-file", action="append", default=[])
    c.add_argument("--strict", action="store_true", help="also open what is an archive only by its content (tar, gz, xz, 7z, cab, msi), at any "
                                                         "depth, and fail on one that cannot be opened")
    c.add_argument("--tmp")
    c.set_defaults(fn=cmd_scan)
    o = sub.add_parser("offset")
    o.add_argument("file")
    o.set_defaults(fn=cmd_offset)
    u = sub.add_parser("updater")
    u.add_argument("files", nargs="+", help="launcher builds: AppImage, deb, NSIS setup, an installed kiln-launcher(.exe)")
    u.add_argument("--pubkey", required=True, help="the updater public key (base64, as in tauri.conf.json)")
    how = u.add_mutually_exclusive_group(required=True)
    how.add_argument("--absent", action="store_true", help="the Nexus Mods build: none of the self-update may be in it")
    how.add_argument("--present", action="store_true", help="a direct build: its launcher binary has the feeds and the key")
    u.add_argument("--runtime-pin", help="with --present: the release's kiln-runtime-pin.json, which every launcher binary must hold")
    u.add_argument("--runtime", help="with --absent: the release's runtime zip, which every package must carry")
    u.add_argument("--no-sig", action="append", help="a folder that must hold no .sig files (repeatable)")
    u.add_argument("--tmp", default=None)
    u.set_defaults(fn=cmd_updater)
    fe = sub.add_parser("frontend")
    fe.add_argument("dist", help="the built front end (launcher/dist)")
    fw = fe.add_mutually_exclusive_group(required=True)
    fw.add_argument("--absent", action="store_true", help="the Nexus Mods build: no words of installing mod updates")
    fw.add_argument("--present", action="store_true", help="a direct build: it has them all")
    fe.add_argument("--words", default=MOD_UPDATE_WORDS, help="en.json")
    fe.set_defaults(fn=cmd_frontend)
    g = sub.add_parser("glibc")
    g.add_argument("dir", help="a release folder (every file but source/, windows/, updates/, nexus/windows/)")
    g.add_argument("files", nargs="*", help="only these files (paths)")
    g.add_argument("--max", default="2.35", help="the newest GLIBC_ symbol version allowed (default 2.35: Ubuntu 22.04)")
    g.add_argument("--tmp")
    g.set_defaults(fn=cmd_glibc)
    a = p.parse_args()
    a.fn(a)


if __name__ == "__main__":
    main()
