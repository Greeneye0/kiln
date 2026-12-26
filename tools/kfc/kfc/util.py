# SPDX-License-Identifier: MIT
"""Small shared helpers: FNV-1a, GUID text <-> bytes, output paths."""
import os
import struct
import uuid
from functools import lru_cache
from pathlib import Path

FNV_OFFSET = 0x811C9DC5
FNV_PRIME = 0x01000193


def fnv1a32(data, seed=FNV_OFFSET):
    """32-bit FNV-1a, the hash the game uses for type names ("keen::RenderModel") and ids (FNV-1a of GUID bytes)."""
    if isinstance(data, str):
        data = data.encode()
    if type(data) is bytes and len(data) <= 256 and type(seed) is int:
        return _short_hash(data, seed)
    return _fnv(data, seed)


def _fnv(data, seed):
    h = seed
    for c in data:
        h = ((h ^ c) * FNV_PRIME) & 0xFFFFFFFF
    return h


_short_hash = lru_cache(maxsize=4096)(_fnv)


_GUID_HEAD = struct.Struct("<IHH")


def guid_text(b):
    """16 bytes in keen::Guid memory order ({u32, u16, u16, u8[8]}, Windows layout) -> canonical lower-case text.

    The same text Kiln's services print (native/services/content/game.cpp guid_text)."""
    return _guid_text(bytes(b))


@lru_cache(maxsize=16384)
def _guid_text(b):
    if len(b) == 16:
        d1, d2, d3 = _GUID_HEAD.unpack_from(b, 0)
        tail = b[8:16].hex()
        return f"{d1:08x}-{d2:04x}-{d3:04x}-{tail[:4]}-{tail[4:]}"
    return str(uuid.UUID(bytes_le=b))


def guid_bytes(text):
    """Inverse of guid_text."""
    if type(text) is str and len(text) <= 64:
        return _guid_bytes(text)
    return uuid.UUID(text).bytes_le


@lru_cache(maxsize=16384)
def _guid_bytes(text):
    if len(text) == 36 and text[8] == "-" and text[13] == "-" and text[18] == "-" and text[23] == "-":
        try:
            raw = bytes.fromhex(text[:8] + text[9:13] + text[14:18] + text[19:23] + text[24:])
            if len(raw) == 16:
                return raw[3::-1] + raw[5:3:-1] + raw[7:5:-1] + raw[8:]
        except ValueError:
            pass
    return uuid.UUID(text).bytes_le


def is_null_guid(b):
    return not any(b)


def out_dir(sub=""):
    """Default output folder: $KILN_OUT, else <repo>/.out/models."""
    base = os.environ.get("KILN_OUT") or str(Path(__file__).resolve().parents[3] / ".out" / "models")
    p = Path(base) / sub if sub else Path(base)
    p.mkdir(parents=True, exist_ok=True)
    return p


def u32(b, o):
    return struct.unpack_from("<I", b, o)[0]


def i32(b, o):
    return struct.unpack_from("<i", b, o)[0]


def u64(b, o):
    return struct.unpack_from("<Q", b, o)[0]
