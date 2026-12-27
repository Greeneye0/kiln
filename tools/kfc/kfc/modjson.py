# SPDX-License-Identifier: MIT
"""The JSON a mod's author writes by hand: kiln.mod.json and the data files in blocks/. The sound, animation and model cooks all read it here, so a
file means the same to them as to the game's own readers (kiln.vfx: native/services/vfx/cook/pack.cpp parse_relaxed, Kiln.Blocks: BlockJson.cs):
UTF-8 on every system, a byte order mark or none, // and /* */ comments, a comma before } or ]. A repeated key keeps its last value."""
import json
import math
import re
from pathlib import Path

_NOT_UTF8 = re.compile("[\udc80-\udcff]")  # what surrogateescape makes of such a byte; no text of a file can hold one otherwise
_TRAILING = re.compile(r",\s*[}\]]")
_COMMENTS = re.compile(r'("[^"\\]*(?:\\.[^"\\]*)*")|//[^\r\n]*|/\*[\s\S]*?\*/', re.DOTALL)
_COMMA = re.compile(r'("[^"\\]*(?:\\.[^"\\]*)*")|,(\s*[}\]])', re.DOTALL)


def _strip_comment(match):
    quoted = match.group(1)
    if quoted is not None:
        return quoted
    return " " if match.group(0).startswith("/*") else ""


def _strip_comma(match):
    quoted = match.group(1)
    return quoted if quoted is not None else " " + match.group(2)


def _plain(text):
    """The text without its comments and trailing commas. Quoted text stays as it is."""
    has_comments = "//" in text or "/*" in text
    if not has_comments and not _TRAILING.search(text):
        return text
    if has_comments:
        text = _COMMENTS.sub(_strip_comment, text)
    if _TRAILING.search(text):
        text = _COMMA.sub(_strip_comma, text)
    return text


def _refuse(word):
    raise ValueError(f"{word} is not a JSON number")


def _float(text):
    value = float(text)
    return value if math.isfinite(value) else _refuse(text)


def _int(text):
    _float(text)  # the game's reader has no whole number past a double's range
    return int(text)


def loads(text, finite=False):
    """What such a text (or the bytes of its file) holds. ValueError for one the game's readers refuse. A byte that is not UTF-8 (a file saved in a Windows code
    page) reads as U+FFFD, as in Kiln.Blocks. `finite` refuses such a byte outside a comment, and NaN, Infinity and 1e999, as the game's start does: for a cook
    that must skip the files it skips. Another gets such a number, and can name the field it stands in."""
    if isinstance(text, bytes):
        try:
            text = text.decode("utf-8-sig")
        except UnicodeDecodeError:
            if finite:
                kept = _plain(text.decode("utf-8-sig", "surrogateescape"))
                if bad := _NOT_UTF8.search(kept):
                    raise ValueError(f"the byte 0x{ord(bad[0]) - 0xdc00:02x} is not UTF-8 (line {kept.count(chr(10), 0, bad.start()) + 1}): save the file as UTF-8")
            text = text.decode("utf-8-sig", "replace")  # one U+FFFD per truncated sequence, as in .NET
    return json.loads(_plain(text), **({"parse_constant": _refuse, "parse_float": _float, "parse_int": _int} if finite else {}))


def read(path, finite=False):
    """What such a file holds, as loads."""
    return loads(Path(path).read_bytes(), finite)


def files(folder, also=()):
    """A folder's data files in the order the game's readers take them: any case of the extension, names by UTF-16 code unit. `also`: files still to be written there."""
    found = {f for f in Path(folder).glob("*") if f.name.lower().endswith(".json") and f.is_file()}
    return sorted(found.union(also), key=lambda f: f.name.encode("utf-16-be", "surrogatepass"))


def block_documents(mod_dir):
    """Block dictionaries in the game's file order. The block loader and lint diagnose bad JSON."""
    for path in files(Path(mod_dir) / "blocks"):
        try:
            doc = read(path)
        except ValueError:
            continue
        if isinstance(doc, dict):
            yield path, doc
