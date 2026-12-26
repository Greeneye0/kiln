# SPDX-License-Identifier: MIT
"""Decode a reflected resource (a "blob": the struct, then its out-of-line data) into Python values.

Out-of-line kinds hold a signed 32-bit offset relative to the position of that offset field itself (verified on
ItemInfo, RenderModel and friends: every decoded array lands inside the resource and matches its counts):

    blob_array    {i32 rel, u32 count}        elements of the inner type, contiguous
    blob_string   {i32 rel, u32 length}       bytes, not NUL-terminated
    blob_optional {i32 rel}                   0 = empty, else one inner value
    blob_variant  {u32 type hash, i32 rel, u32 size}   the value of the derived type `hash`, 0 = empty

object_reference and guid are 16 bytes (keen::Guid memory order). Bitmask values are bit indices of the inner
flag enum.
"""
import array
import struct
import sys

from . import refl as R
from .util import guid_text

_PRIM_CH = {
    R.K_BOOL: "?", R.K_U8: "B", R.K_S8: "b", R.K_U16: "H", R.K_S16: "h", R.K_U32: "I", R.K_S32: "i",
    R.K_U64: "Q", R.K_S64: "q", R.K_F32: "f", R.K_F64: "d",
}
_PRIM = {k: "<" + ch for k, ch in _PRIM_CH.items()}
_PRIM_S = {k: struct.Struct("<" + ch) for k, ch in _PRIM_CH.items()}
_ARR_TC = {}
if sys.byteorder == "little":
    for _k, _ch in _PRIM_CH.items():
        if _ch != "?":
            try:
                if array.array(_ch).itemsize == _PRIM_S[_k].size:
                    _ARR_TC[_k] = _ch
            except ValueError:
                pass
_INT_BY_SIZE = {1: "<B", 2: "<H", 4: "<I", 8: "<Q"}
_SINT_BY_SIZE = {1: "<b", 2: "<h", 4: "<i", 8: "<q"}
_INT_S = {sz: struct.Struct(fmt) for sz, fmt in _INT_BY_SIZE.items()}
_SINT_S = {sz: struct.Struct(fmt) for sz, fmt in _SINT_BY_SIZE.items()}
_REL_COUNT = struct.Struct("<iI")
_REL_OPT = struct.Struct("<i")
_VAR_HDR = struct.Struct("<IiI")


class DecodeError(Exception):
    pass


class Decoder:
    """Stateless apart from the type db and limits. `decode(type, buf, off)` returns plain Python values:
    dict for structs (field order kept), list for arrays, str for strings/guids/enums, int/float/bool scalars."""

    def __init__(self, types, enum_names=True, max_array=1 << 20, keep_raw_offsets=False):
        self.t = types
        self.enum_names = enum_names
        self.max_array = max_array
        self.keep_raw_offsets = keep_raw_offsets
        self._readers = {}
        self._variants = {}

    def decode(self, type_name, buf, off=0, depth=0):
        t = self.t.get(type_name) if isinstance(type_name, (str, int)) else type_name
        if t is None:
            raise DecodeError(f"unknown type {type_name}")
        return self._reader(t)(self, buf, off, depth)

    def _reader(self, t):
        own = self.t.by_name.get(t.get("name")) is t
        if own:
            r = self._readers.get(id(t))
            if r is not None:
                return r
        r = self._compile(t)
        if own:
            self._readers[id(t)] = r
        return r

    def _variant_reader(self, h):
        got = self._variants.get(h)
        if got is not None:
            return got
        vt = self.t.get(h)
        if vt is None:
            return None
        got = (vt["name"], self._reader(vt))
        if self.t.by_hash.get(h) is vt:
            self._variants[h] = got
        return got

    # ---- internals ----
    def _compile(self, t):
        k = t["kind"]
        if k in _PRIM_S:
            unpack_from = _PRIM_S[k].unpack_from

            def read_prim(dec, b, o, depth):
                if depth > 64:
                    raise DecodeError("nesting too deep")
                return unpack_from(b, o)[0]
            return read_prim
        if k == R.K_TYPEDEF:
            inner = self.t.get(t["inner"])
            if inner is None:
                sz = t["size"]

                def read_td_raw(dec, b, o, depth):
                    if depth > 64:
                        raise DecodeError("nesting too deep")
                    return b[o:o + sz].hex()
                return read_td_raw
            return self._reader(inner)
        if k == R.K_ENUM:
            under = self.t.resolve(self.t.get(t["inner"])) if t.get("inner") else None
            signed = under is not None and under["kind"] in (R.K_S8, R.K_S16, R.K_S32, R.K_S64)
            size = t["size"]
            unpack_from = (_SINT_S if signed else _INT_S)[size].unpack_from
            if self.enum_names:
                mask = (1 << (8 * size)) - 1
                by_val = {}
                for e in t.get("values", []):
                    by_val.setdefault(e["value"], e["name"])

                def read_enum_named(dec, b, o, depth):
                    if depth > 64:
                        raise DecodeError("nesting too deep")
                    v = unpack_from(b, o)[0]
                    return by_val.get(v & mask, v)
                return read_enum_named

            def read_enum_int(dec, b, o, depth):
                if depth > 64:
                    raise DecodeError("nesting too deep")
                return unpack_from(b, o)[0]
            return read_enum_int
        if R.K_BM8 <= k <= R.K_BM64:
            size = t["size"]
            unpack_from = _INT_S[size].unpack_from
            en = self.t.get(t["inner"]) if t.get("inner") else None
            if not self.enum_names or en is None:
                def read_bm_int(dec, b, o, depth):
                    if depth > 64:
                        raise DecodeError("nesting too deep")
                    return unpack_from(b, o)[0]
                return read_bm_int
            nbits = 8 * size
            names = {e["value"]: e["name"] for e in en.get("values", [])}
            labels = tuple(names.get(i, i) for i in range(nbits))

            def read_bm_named(dec, b, o, depth):
                if depth > 64:
                    raise DecodeError("nesting too deep")
                v = unpack_from(b, o)[0]
                return [labels[i] for i in range(nbits) if (v >> i) & 1]
            return read_bm_named
        if k == R.K_STRUCT:
            fields = tuple((name, self._reader(ft) if ft is not None else None, offset)
                           for name, ft, offset in self.t.field_types(t))

            def read_struct(dec, b, o, depth):
                if depth > 64:
                    raise DecodeError("nesting too deep")
                nd = depth + 1
                return {name: fr(dec, b, o + off, nd) if fr is not None else None for name, fr, off in fields}
            return read_struct
        if k == R.K_STATIC_ARRAY:
            el = self.t.get(t["inner"])
            n = t["count"]
            es = el["size"] if el and el["size"] else (t["size"] // n if n else 0)
            el_res = self.t.resolve(el) if el is not None else None
            prim_ch = _PRIM_CH.get(el_res["kind"]) if el_res else None
            if prim_ch is not None and es == _PRIM_S[el_res["kind"]].size and n > 0:
                full_s = struct.Struct(f"<{n}{prim_ch}")

                def read_static_prim(dec, b, o, depth):
                    if depth >= 64:
                        raise DecodeError("nesting too deep")
                    return list(full_s.unpack_from(b, o))
                return read_static_prim
            cell = [None]

            def read_static(dec, b, o, depth):
                if depth > 64:
                    raise DecodeError("nesting too deep")
                er = cell[0]
                if er is None:
                    er = cell[0] = dec._reader(el)
                nd = depth + 1
                return [er(dec, b, o + i * es, nd) for i in range(n)]
            return read_static
        if k in (R.K_OBJECT_REF, R.K_GUID):
            def read_guid(dec, b, o, depth):
                if depth > 64:
                    raise DecodeError("nesting too deep")
                return guid_text(b[o:o + 16])
            return read_guid
        if k == R.K_BLOB_ARRAY:
            tname = t["name"]
            el = self.t.get(t["inner"])
            es = el["size"] if el else None
            el_raw_kind = el["kind"] if el else None
            el_res = self.t.resolve(el)
            prim_k = el_res["kind"] if el_res else None
            prim_ch = _PRIM_CH.get(prim_k)
            if prim_ch is not None and es != _PRIM_S[prim_k].size:
                prim_ch = None
            arr_tc = _ARR_TC.get(prim_k) if prim_ch is not None else None
            cell = [None]

            def read_blob_array(dec, b, o, depth):
                if depth > 64:
                    raise DecodeError("nesting too deep")
                rel, n = _REL_COUNT.unpack_from(b, o)
                if n == 0:
                    return []
                if n > dec.max_array:
                    raise DecodeError(f"{tname}: {n} elements")
                base = o + rel
                if base < 0 or base + n * es > len(b):
                    raise DecodeError(f"{tname} at {o:#x}: [{base:#x}, +{n}x{es}) outside the blob ({len(b)})")
                if el_raw_kind == R.K_U8 and n > 64:
                    return {"bytes": b[base:base + n].hex()}
                if prim_ch is not None:
                    if depth >= 64:
                        raise DecodeError("nesting too deep")
                    if arr_tc is not None:
                        arr = array.array(arr_tc)
                        arr.frombytes(memoryview(b)[base:base + n * es])
                        return arr.tolist()
                    return list(struct.unpack_from(f"<{n}{prim_ch}", b, base))
                er = cell[0]
                if er is None:
                    er = cell[0] = dec._reader(el)
                nd = depth + 1
                return [er(dec, b, base + i * es, nd) for i in range(n)]
            return read_blob_array
        if k == R.K_BLOB_STRING:
            def read_blob_string(dec, b, o, depth):
                if depth > 64:
                    raise DecodeError("nesting too deep")
                rel, n = _REL_COUNT.unpack_from(b, o)
                if n == 0:
                    return ""
                return b[o + rel:o + rel + n].decode("utf-8", "replace")
            return read_blob_string
        if k == R.K_BLOB_OPTIONAL:
            el = self.t.get(t["inner"])
            cell = [None]

            def read_blob_opt(dec, b, o, depth):
                if depth > 64:
                    raise DecodeError("nesting too deep")
                rel = _REL_OPT.unpack_from(b, o)[0]
                if rel == 0:
                    return None
                er = cell[0]
                if er is None:
                    er = cell[0] = dec._reader(el)
                return er(dec, b, o + rel, depth + 1)
            return read_blob_opt
        if k == R.K_BLOB_VARIANT:
            def read_blob_variant(dec, b, o, depth):
                if depth > 64:
                    raise DecodeError("nesting too deep")
                h, rel, size = _VAR_HDR.unpack_from(b, o)
                if h == 0:
                    return None
                vr = dec._variant_reader(h)
                if vr is None:
                    return {"$type": f"0x{h:08x}", "$size": size}
                vname, fn = vr
                return {"$type": vname, "value": fn(dec, b, o + 4 + rel, depth + 1)}
            return read_blob_variant
        # ds_* kinds and unknowns: raw bytes
        sz = t["size"]
        kname = R.KIND_NAMES.get(k, k)

        def read_raw(dec, b, o, depth):
            if depth > 64:
                raise DecodeError("nesting too deep")
            return {"$raw": b[o:o + sz].hex(), "$kind": kname}
        return read_raw

    def _value(self, t, b, o, depth):
        return self._reader(t)(self, b, o, depth)


def blob_range(b, o, rel_at_field=True):
    """(start, count) of a blob_array header at `o`."""
    rel, n = struct.unpack_from("<iI", b, o)
    return (o + rel if n else 0), n
