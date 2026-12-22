#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""A test build's SDK (release.sh X.Y.Z --beta N: packages X.Y.Z-beta.N), checked before publish.sh may upload it
(releasing.md, "A test build's SDK"). Standard library only.

  beta_sdk.py versions RELEASE_DIR --name X.Y.Z-beta.N
      every package (the feed's too) and its Kiln.* dependencies, the templates' default, the examples' projects,
      Kiln.Api's build stamp and the runtime bundle's version are this test build's: nothing takes the release's number
  beta_sdk.py words RELEASE_DIR [--words FILE] [--repo DIR]
      no file name and no file content in sdk/ and samples/ (archives opened) holds a word of the private list
  beta_sdk.py same SDK_DIR --listing FILE --name X.Y.Z-beta.N
      what the server holds under this number already (`sha256sum` lines, then END-OF-LIST) is part of SDK_DIR: one
      number is never two SDKs

The private list stays outside the repository: --words, else $KILN_PRIVATE_WORDS, else
~/.config/kiln-release/private-words.txt. One term a line, any case, whole words; a space or "-" in a term matches any
run of spaces, "-" or "_", and a plural "s" matches too. "#" starts a comment line. A line "=term" matches the term only
with its capitals as written (a name that is also ordinary words). A line "!phrase" allows that phrase: a term found
inside it does not count. A hit is named by the list's line number, never by the word.

Exit: 0 passed, 1 refused (the reasons on stderr), 2 it could not be checked.
"""
import argparse
import gzip
import hashlib
import io
import json
import os
import re
import sys
import zipfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import feed  # noqa: E402

DEFAULT_WORDS = "~/.config/kiln-release/private-words.txt"
END = "END-OF-LIST"
# The programs in sdk/ that every release ships as they are (their source is public): not packed text. Everything else
# under sdk/ and samples/ is checked, a new file included.
PROGRAMS = re.compile(r"sdk/(kiln|kiln\.exe|tools/.*|kiln-debug-inspect-[^/]*\.zip)")
SEPARATOR = r"[\s_-]+"


class Cannot(Exception):
    pass


# ---------------------------------------------------------------- versions


def _number(name):
    m = re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+-beta\.([1-9][0-9]{0,8})", name)
    if not m:
        raise Cannot(f"--name {name!r} is not a test build of a release (X.Y.Z-beta.N)")
    return int(m.group(1))


def build_stamp(dll):
    """The "Kiln.Build" assembly metadata of a .NET assembly, or None: the attribute's value as it is stored (prolog,
    then each string as a length byte and its UTF-8 bytes)."""
    found = re.search(rb"\x0aKiln\.Build([\x01-\x7f])", dll)
    if not found:
        return None
    start = found.end()
    return dll[start:start + found.group(1)[0]].decode("utf-8", "replace")


def _package(path, rel, name, beta, problems):
    """One nupkg; returns its id and the number of stamped Kiln.Api.dll it holds."""
    pid, version, normal, _, meta = feed.read_nupkg(str(path))
    if normal != name.lower():
        problems.append(f"{rel}: {pid} is version {version}, not {name}")
    for group in meta["dependencyGroups"]:
        for dep in group["dependencies"]:
            if dep["id"].lower().startswith("kiln."):
                bounds = [b for b in re.split(r"[\[\]\(\),\s]+", dep["range"]) if b]
                if not bounds or any(b.lower() != name.lower() for b in bounds):
                    problems.append(f"{rel}: depends on {dep['id']} {dep['range'] or '(any version)'}, not {name}")
    stamps = 0
    with zipfile.ZipFile(path) as z:
        names = z.namelist()
        if pid.lower() == "kiln.sdk":
            props = z.read("Sdk/Kiln.Version.props").decode("utf-8-sig") if "Sdk/Kiln.Version.props" in names else ""
            if f"<KilnSdkVersion>{name}</KilnSdkVersion>" not in props:
                problems.append(f"{rel}: its Kiln.Version.props does not say {name}, so a mod would restore another Kiln.Api")
        if pid.lower() == "kiln.templates":
            seen = 0
            for member in names:
                if not member.endswith(".template.config/template.json"):
                    continue
                symbol = json.loads(z.read(member).decode("utf-8-sig")).get("symbols", {}).get("kilnSdkVersion")
                if symbol is None:
                    continue
                seen += 1
                if symbol.get("defaultValue") != name:
                    problems.append(f"{rel}!{member}: a new project defaults to Kiln.Sdk {symbol.get('defaultValue')}, not {name}")
            if not seen:
                problems.append(f"{rel}: no template with a kilnSdkVersion default")
        for member in names:
            if member.rsplit("/", 1)[-1] != "Kiln.Api.dll":
                continue
            stamp = build_stamp(z.read(member))
            if stamp is None:
                problems.append(f"{rel}!{member}: no build stamp, so a mod built with it would not say which beta it is from")
            elif not stamp.endswith(f".beta.{beta}"):
                problems.append(f"{rel}!{member}: built as {stamp}, which does not name beta {beta} (KILN_BUILD_BETA)")
            else:
                stamps += 1
    return pid, stamps


def versions(release, name):
    """The reasons this folder's SDK is not the test build's own; empty when it is."""
    beta = _number(name)
    sdk = Path(release, "sdk")
    problems, stamps, top = [], 0, set()
    for path in sorted(sdk.rglob("*.nupkg")):
        rel = path.relative_to(release).as_posix()
        try:
            pid, n = _package(path, rel, name, beta, problems)
        except (feed.Fail, zipfile.BadZipFile, ValueError, KeyError) as e:
            problems.append(f"{rel}: cannot be read: {e}")
            continue
        stamps += n
        if path.parent == sdk:
            top.add(pid.lower())
    for pid in ("kiln.api", "kiln.sdk", "kiln.templates"):
        if pid not in top:
            problems.append(f"sdk/: no {pid} package")
    if not stamps and "kiln.api" in top:
        problems.append(f"sdk/: no Kiln.Api.dll stamped as beta {beta}")
    for index in sorted(sdk.glob("feed/flatcontainer/*/index.json")):
        listed = json.loads(index.read_text(encoding="utf-8")).get("versions")
        if listed != [name.lower()]:
            problems.append(f"{index.relative_to(release).as_posix()}: the feed lists {listed}, not only {name}")
    # the editable examples (sdk/kiln-library-examples-*.zip): their projects name the SDK they are built with
    for path in sorted(sdk.glob("*.zip")):
        with zipfile.ZipFile(path) as z:
            for member in z.namelist():
                if not member.endswith(".csproj"):
                    continue
                text = z.read(member).decode("utf-8-sig", "replace")
                named = re.findall(r'Sdk="Kiln\.Sdk/([^"]*)"', text)
                named += re.findall(r'Include="Kiln\.[A-Za-z.]+"\s+Version="([^"]*)"', text)
                for v in named:
                    if v != name:
                        problems.append(f"{path.relative_to(release).as_posix()}!{member}: names Kiln {v}, not {name}")
    runtimes = sorted(Path(release, "runtime").glob("kiln-runtime-*.zip"))
    if not runtimes:
        problems.append("runtime/: no runtime bundle")
    for path in runtimes:
        rel = path.relative_to(release).as_posix()
        try:
            with zipfile.ZipFile(path) as z:
                version = json.loads(z.read("kiln-runtime.json")).get("version", "")
        except (zipfile.BadZipFile, ValueError, KeyError) as e:
            problems.append(f"{rel}: cannot be read: {e}")
            continue
        if not str(version).endswith(f".beta.{beta}"):
            problems.append(f"{rel}: version {version} does not name beta {beta}, so it would not match the SDK's mods")
    return problems


# ---------------------------------------------------------------- the private words


def _pattern(line):
    """A list line's term: any case, or after "=" with its capitals as written. None when it holds no word."""
    exact = line.startswith("=")
    term = line[1:].strip() if exact else line
    parts = [re.escape(p) for p in re.split(SEPARATOR, term) if p]
    if not parts or not any(c.isalnum() for c in term):
        return None
    return re.compile(r"(?<![A-Za-z0-9])" + SEPARATOR.join(parts) + r"(?:'s|s)?(?![A-Za-z0-9])", 0 if exact else re.IGNORECASE)


def load_words(path, repo):
    """([(line number, pattern, _quick's look for it)], [allowed patterns]) from the list, which must exist, hold a term and
    be outside `repo`."""
    path = Path(path).expanduser()
    if not path.is_file():
        raise Cannot(f"no list of private words at {path} (KILN_PRIVATE_WORDS, releasing.md): a test build's SDK is not "
                     "uploaded without it")
    if repo and path.resolve().is_relative_to(Path(repo).resolve()):
        raise Cannot(f"{path} is inside the repository: the list of private words stays outside it")
    terms, allowed = [], []
    try:
        lines = path.read_text(encoding="utf-8-sig").splitlines()
    except (OSError, UnicodeError):
        raise Cannot(f"{path} cannot be read as UTF-8 text") from None
    for number, line in enumerate(lines, 1):
        line = line.strip()
        if not line or line.startswith("#"):
            continue
        allow = line.startswith("!")
        pattern = _pattern(line[1:].strip() if allow else line)
        if pattern is None:
            raise Cannot(f"{path} line {number} holds no word")
        if allow:
            allowed.append(pattern)
        else:
            terms.append((number, pattern, _quick(line)))
    if not terms:
        raise Cannot(f"{path} holds no term: an empty list checks nothing")
    return terms, allowed


def _fold(text):
    """`text` so that a plain search finds whatever a pattern's IGNORECASE does: lower case, and the three letters that
    IGNORECASE takes for an ASCII one where lower() does not."""
    return text.lower().replace("i\u0307", "i").replace("\u0131", "i").replace("\u017f", "s")


def _quick(line):
    """Whether a folded text may hold this list line's term: true wherever its pattern matches, and much faster, since a
    release holds hundreds of megabytes of text and IGNORECASE patterns try every letter."""
    parts = [_fold(p) for p in re.split(SEPARATOR, line.removeprefix("=").strip()) if p]
    together = re.compile(SEPARATOR.join(map(re.escape, parts)))
    return lambda folded: all(p in folded for p in parts) and (len(parts) == 1 or together.search(folded) is not None)


def _texts(data):
    """The ways a file's bytes may spell words: UTF-8, and UTF-16 (.NET's string literals) in a binary file."""
    if data[:2] in (b"\xff\xfe", b"\xfe\xff"):
        yield data.decode("utf-16", "replace")
        return
    yield data.decode("utf-8", "replace")
    if b"\0" in data:
        yield data.decode("utf-16-le", "replace")
        yield data[1:].decode("utf-16-le", "replace")


class Words:
    def __init__(self, terms, allowed):
        self.terms, self.allowed = terms, allowed
        self.hits, self.seen, self.files = [], set(), 0

    def text(self, where, text):
        folded = _fold(text)
        terms = [(number, pattern) for number, pattern, quick in self.terms if quick(folded)]
        if not terms:
            return
        spans = [m.span() for a in self.allowed for m in a.finditer(text)]
        for number, pattern in terms:
            for m in pattern.finditer(text):
                if not any(lo <= m.start() and m.end() <= hi for lo, hi in spans):
                    line = text.count("\n", 0, m.start()) + 1
                    self.hits.append(f"{where}: line {line}: holds the word on line {number} of the list")
                    break

    def file(self, where, data, depth=0):
        self.text(where, where)
        digest = hashlib.sha256(data).digest()
        if digest in self.seen:
            return  # the feed's copy of a package: checked once
        self.seen.add(digest)
        self.files += 1
        if data[:4] in (b"PK\x03\x04", b"PK\x05\x06"):
            if depth > 4:
                raise Cannot(f"{where}: archives nested too deeply")
            try:
                with zipfile.ZipFile(io.BytesIO(data)) as z:
                    for member in z.infolist():
                        if member.is_dir():
                            self.text(where, member.filename)
                        else:
                            self.file(f"{where}!{member.filename}", z.read(member), depth + 1)
            except (zipfile.BadZipFile, RuntimeError, NotImplementedError) as e:
                raise Cannot(f"{where}: cannot be opened to check it: {e}") from None
            return
        if data[:2] == b"\x1f\x8b":
            try:
                self.file(f"{where}!", gzip.decompress(data), depth + 1)
            except (OSError, EOFError) as e:
                raise Cannot(f"{where}: cannot be opened to check it: {e}") from None
            return
        if data[:4] == b"\x28\xb5\x2f\xfd":
            raise Cannot(f"{where}: a zstd file, which this check cannot open")
        for text in _texts(data):
            self.text(where, text)


def words(release, terms, allowed):
    w = Words(terms, allowed)
    for folder in ("sdk", "samples"):
        for base, dirs, files in os.walk(Path(release, folder)):
            dirs.sort()
            for n in sorted(files):
                path = Path(base, n)
                rel = path.relative_to(release).as_posix()
                if not PROGRAMS.fullmatch(rel):
                    w.file(rel, path.read_bytes())
    return w


# ---------------------------------------------------------------- one number, one SDK


def _sha256(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for block in iter(lambda: f.read(1 << 20), b""):
            h.update(block)
    return h.hexdigest()


def differences(sdk, listing):
    """What the server holds under this number that SDK_DIR does not: a file of other bytes, or one it does not have.
    A part of SDK_DIR (an upload that stopped) is no difference."""
    lines = listing.splitlines()
    if not lines or lines[-1] != END:
        raise Cannot("the server's list of its files was cut off")
    sdk = Path(sdk)
    local = {p.relative_to(sdk).as_posix(): p for p in sdk.rglob("*") if p.is_file()}
    out = []
    for line in lines[:-1]:
        m = re.fullmatch(r"([0-9a-f]{64}) [ *](?:\./)?(.+)", line)
        if not m:
            raise Cannot("the server's list of its files cannot be read")
        digest, rel = m.groups()
        if rel in local:
            if _sha256(local[rel]) != digest:
                out.append(f"{rel}: other bytes")
            continue
        folder, _, base = rel.rpartition("/")
        # what rsync leaves of a file when an upload is killed: .<name>.<6 characters> beside it
        part = re.fullmatch(r"\.(.+)\.[A-Za-z0-9]{6}", base)
        if not (part and (f"{folder}/" if folder else "") + part.group(1) in local):
            out.append(f"{rel}: not in this folder")
    return sorted(out)


# ---------------------------------------------------------------- command line


def _report(problems, limit=40):
    for p in problems[:limit]:
        print(f"beta SDK: {p}", file=sys.stderr)
    if len(problems) > limit:
        print(f"beta SDK: ... and {len(problems) - limit} more", file=sys.stderr)


def main(argv=None):
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = p.add_subparsers(dest="cmd", required=True)
    s = sub.add_parser("versions")
    s.add_argument("release")
    s.add_argument("--name", required=True)
    s = sub.add_parser("words")
    s.add_argument("release")
    s.add_argument("--words", default="")
    s.add_argument("--repo", default="")
    s = sub.add_parser("same")
    s.add_argument("sdk")
    s.add_argument("--listing", required=True)
    s.add_argument("--name", required=True)
    a = p.parse_args(argv)
    try:
        if a.cmd == "versions":
            problems = versions(a.release, a.name)
            if problems:
                _report(problems)
                return 1
            print(f"beta SDK: the packages, templates, examples, build stamp and runtime are {a.name}'s own")
            return 0
        if a.cmd == "words":
            where = a.words or os.environ.get("KILN_PRIVATE_WORDS") or DEFAULT_WORDS
            w = words(a.release, *load_words(where, a.repo))
            if w.hits:
                _report(w.hits)
                print("beta SDK: private words in files that would become public", file=sys.stderr)
                return 1
            if not w.files:
                raise Cannot(f"{a.release}: no file in sdk/ or samples/ to check")
            print(f"beta SDK: {w.files} files checked, none holds a private word")
            return 0
        _number(a.name)
        found = differences(a.sdk, Path(a.listing).read_text(encoding="utf-8", errors="replace"))
        if found:
            _report(found, limit=10)
            print(f"beta SDK: the server holds another SDK as {a.name}. One number is never two SDKs (mod authors' NuGet "
                  "caches keep the first): leave it, and build the next beta number", file=sys.stderr)
            return 1
        print(f"beta SDK: the server holds nothing else as {a.name}")
        return 0
    except Cannot as e:
        print(f"beta SDK: {e}", file=sys.stderr)
        return 2
    except (OSError, ValueError, zipfile.BadZipFile) as e:
        print(f"beta SDK: cannot check: {e}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
