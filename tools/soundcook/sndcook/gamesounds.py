# SPDX-License-Identifier: MIT
"""The sounds the game has had: types/game-sounds.bin, 8 bytes of the SHA-256 of every SoundResource GUID of the game
builds it was made from, sorted.

A recipe names the game's own sounds by GUID, and a game update can take one away. By the GUID alone that looks the same
as a typo, so: a cue's take that the installed game does not have is left out only when it is on this list; any other
missing take fails the cook. The list only grows. On every game update, with the new client installed:

    python3 tools/soundcook/soundcook.py --game DIR game-sounds
"""
import hashlib
import os
from functools import lru_cache
from pathlib import Path

from kfc.archive import Kfc
from kfc.util import guid_bytes, guid_text

from . import res as R

FILE = Path(__file__).resolve().parent.parent / "types" / "game-sounds.bin"
SIZE = 8


def key(guid):
    return hashlib.sha256(guid_bytes(guid)).digest()[:SIZE]


def _keys(data):
    return frozenset(data[i:i + SIZE] for i in range(0, len(data) - SIZE + 1, SIZE))


@lru_cache(maxsize=4)
def load(path):
    """The list for a cook. One that is missing, cut short or unreadable never stops a cook: a sound it does not name is then
    a missing take, as without a list."""
    try:
        return _keys(path.read_bytes())
    except OSError:
        return frozenset()


def had(guid):
    """True when a game build had this sound."""
    return key(guid) in load(FILE)


def add(game_dir, path=None):
    """Adds the sounds of the client in game_dir to the list -> (sounds in that game, newly added, on the list)."""
    path = path or FILE
    k = Kfc(Path(game_dir).expanduser())
    try:
        found = {key(guid_text(r[0])) for r in k.resources_of_type(R.load_bundled().get(R.SOUND)["hash"])}
    finally:
        k.close()
    if not found:
        raise ValueError(f"{game_dir}: no sounds there (a dedicated server has none: give the client's folder)")
    # the list only grows: one that is there but damaged or unreadable stops here, and is never replaced by a shorter one
    data = path.read_bytes() if path.exists() else b""
    if len(data) % SIZE:
        raise ValueError(f"{path}: {len(data)} bytes is no list of {SIZE}-byte keys: restore it from git first")
    old = _keys(data)
    tmp = path.with_name(path.name + ".tmp")
    tmp.write_bytes(b"".join(sorted(old | found)))
    os.replace(tmp, path)
    load.cache_clear()
    return len(found), len(found - old), len(old | found)
