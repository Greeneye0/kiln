# SPDX-License-Identifier: MIT
"""Encode Python values (as produced by blob.Decoder) back into a reflected resource blob.

Layout rule (Kiln's reading; checked by re-encoding the game's own resources byte for byte, see tests and
docs/re/models.md): the root struct comes first; out-of-line data is appended behind it in the order the fields are
met (depth first), each block aligned to its element type's alignment. A blob_array reserves its whole element block
first, then the elements' own out-of-line data follows. Offsets are self-relative (target - position of the offset
field). The total is not padded: a resource ends with its last byte of data.
"""
import array
import struct
import sys

from . import refl as R
from .util import guid_bytes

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
_INT_S = {sz: struct.Struct(fmt) for sz, fmt in _INT_BY_SIZE.items()}
_REL_COUNT = struct.Struct("<iI")
_REL_OPT = struct.Struct("<i")
_VAR_HDR = struct.Struct("<IiI")


class EncodeError(Exception):
    pass


def _align(n, a):
    a = max(1, a)
    return (n + a - 1) // a * a


class Encoder:
    def __init__(self, types):
        self.t = types
        self._writers = {}
        self._variants = {}

    def encode(self, type_name, value):
        t = self.t.get(type_name) if isinstance(type_name, (str, int)) else type_name
        if t is None:
            raise EncodeError(f"unknown type {type_name}")
        self.buf = bytearray(t["size"])
        self._writer(t)(self, value, 0)
        return bytes(self.buf)

    # out-of-line block: aligned append, returns its offset
    def _reserve(self, size, align):
        b = self.buf
        n = len(b)
        if align > 1:
            rem = n % align
            pad = align - rem if rem else 0
        else:
            pad = 0
        o = n + pad
        b.extend(b"\0" * (pad + size))
        return o

    def _writer(self, t):
        own = self.t.by_name.get(t.get("name")) is t
        if own:
            w = self._writers.get(id(t))
            if w is not None:
                return w
        w = self._compile(t)
        if own:
            self._writers[id(t)] = w
        return w

    def _variant_writer(self, type_name):
        got = self._variants.get(type_name)
        if got is not None:
            return got
        vt = self.t.get(type_name)
        if vt is None:
            raise EncodeError(f"variant type {type_name} unknown")
        got = (vt["hash"], vt["size"], max(1, vt["align"]), self._writer(vt))
        if self.t.by_name.get(vt.get("name")) is vt:
            self._variants[type_name] = got
        return got

    def _compile(self, t):
        k = t["kind"]
        if k in _PRIM_S:
            pack_into = _PRIM_S[k].pack_into

            def write_prim(enc, v, o):
                pack_into(enc.buf, o, v)
            return write_prim
        if k == R.K_TYPEDEF:
            return self._writer(self.t.get(t["inner"]))
        if k == R.K_ENUM:
            tname = t["name"]
            size = t["size"]
            mask = (1 << (8 * size)) - 1
            pack_into = _INT_S[size].pack_into
            names = {}
            for e in t.get("values", []):
                names.setdefault(e["name"], e["value"])

            def write_enum(enc, v, o):
                if isinstance(v, str):
                    try:
                        v = names[v]
                    except KeyError:
                        raise EncodeError(f"{tname}: unknown value {v!r}") from None
                pack_into(enc.buf, o, v & mask)
            return write_enum
        if R.K_BM8 <= k <= R.K_BM64:
            en = self.t.get(t["inner"]) if t.get("inner") else None
            names = {e["name"]: e["value"] for e in (en or {}).get("values", [])}
            pack_into = _INT_S[t["size"]].pack_into

            def write_bm(enc, v, o):
                if isinstance(v, list):
                    bits = 0
                    for x in v:
                        bits |= 1 << (names[x] if isinstance(x, str) else x)
                    v = bits
                pack_into(enc.buf, o, v)
            return write_bm
        if k == R.K_STRUCT:
            tname = t["name"]
            fields = tuple((name, self._writer(ft), offset) for name, ft, offset in self.t.field_types(t))

            def write_struct(enc, v, o):
                if not isinstance(v, dict):
                    raise EncodeError(f"{tname}: expected a dict")
                for name, fw, off in fields:
                    if name in v:
                        fw(enc, v[name], o + off)
            return write_struct
        if k == R.K_STATIC_ARRAY:
            el = self.t.get(t["inner"])
            n = t["count"]
            es = el["size"] if el["size"] else t["size"] // max(1, n)
            el_res = self.t.resolve(el)
            prim_ch = _PRIM_CH.get(el_res["kind"]) if el_res else None
            if prim_ch is not None and es == _PRIM_S[el_res["kind"]].size and n > 0:
                full_s = struct.Struct("<" + prim_ch * n)
                el_pack = _PRIM_S[el_res["kind"]].pack_into

                def write_static_prim(enc, v, o):
                    if len(v) >= n:
                        full_s.pack_into(enc.buf, o, *v[:n])
                    else:
                        b = enc.buf
                        for i, x in enumerate(v):
                            el_pack(b, o + i * es, x)
                return write_static_prim
            cell = [None]

            def write_static(enc, v, o):
                ew = cell[0]
                if ew is None:
                    ew = cell[0] = enc._writer(el)
                for i, x in enumerate(v[:n]):
                    ew(enc, x, o + i * es)
            return write_static
        if k in (R.K_OBJECT_REF, R.K_GUID):
            def write_guid(enc, v, o):
                enc.buf[o:o + 16] = guid_bytes(v) if isinstance(v, str) else bytes(v)
            return write_guid
        if k == R.K_BLOB_ARRAY:
            el = self.t.get(t["inner"])
            es = el["size"]
            align = max(1, el["align"])
            el_res = self.t.resolve(el)
            prim_k = el_res["kind"] if el_res else None
            prim_ch = _PRIM_CH.get(prim_k)
            if prim_ch is not None and es != _PRIM_S[prim_k].size:
                prim_ch = None
            arr_tc = _ARR_TC.get(prim_k) if prim_ch is not None else None
            cell = [None]

            def write_blob_array(enc, v, o):
                if isinstance(v, dict) and "bytes" in v:
                    data = bytes.fromhex(v["bytes"])
                    n = len(data)
                    if n == 0:
                        _REL_COUNT.pack_into(enc.buf, o, 0, 0)
                        return
                    at = enc._reserve(n, align)
                    enc.buf[at:at + n] = data
                    _REL_COUNT.pack_into(enc.buf, o, at - o, n)
                    return
                n = len(v)
                if n == 0:
                    _REL_COUNT.pack_into(enc.buf, o, 0, 0)
                    return
                at = enc._reserve(n * es, align)
                _REL_COUNT.pack_into(enc.buf, o, at - o, n)
                if prim_ch is not None:
                    if prim_ch == "B" and isinstance(v, (bytes, bytearray)):
                        enc.buf[at:at + n] = v
                    elif arr_tc is not None:
                        enc.buf[at:at + n * es] = memoryview(array.array(arr_tc, v)).cast("B")
                    else:
                        struct.pack_into(f"<{n}{prim_ch}", enc.buf, at, *v)
                    return
                ew = cell[0]
                if ew is None:
                    ew = cell[0] = enc._writer(el)
                for i, x in enumerate(v):
                    ew(enc, x, at + i * es)
            return write_blob_array
        if k == R.K_BLOB_STRING:
            def write_blob_string(enc, v, o):
                data = v.encode() if isinstance(v, str) else bytes(v)
                n = len(data)
                if not n:
                    _REL_COUNT.pack_into(enc.buf, o, 0, 0)
                    return
                at = enc._reserve(n, 1)
                enc.buf[at:at + n] = data
                _REL_COUNT.pack_into(enc.buf, o, at - o, n)
            return write_blob_string
        if k == R.K_BLOB_OPTIONAL:
            el = self.t.get(t["inner"])
            es = el["size"]
            align = max(1, el["align"])
            cell = [None]

            def write_blob_opt(enc, v, o):
                if v is None:
                    _REL_OPT.pack_into(enc.buf, o, 0)
                    return
                at = enc._reserve(es, align)
                _REL_OPT.pack_into(enc.buf, o, at - o)
                ew = cell[0]
                if ew is None:
                    ew = cell[0] = enc._writer(el)
                ew(enc, v, at)
            return write_blob_opt
        if k == R.K_BLOB_VARIANT:
            def write_blob_variant(enc, v, o):
                if v is None:
                    _VAR_HDR.pack_into(enc.buf, o, 0, 0, 0)
                    return
                vh, vsz, valign, vw = enc._variant_writer(v["$type"])
                at = enc._reserve(vsz, valign)
                # the size field is the variant struct's own size, not counting its out-of-line data
                _VAR_HDR.pack_into(enc.buf, o, vh, at - (o + 4), vsz)
                vw(enc, v["value"], at)
            return write_blob_variant
        tname = t["name"]

        def write_raw(enc, v, o):
            if isinstance(v, dict) and "$raw" in v:
                raw = bytes.fromhex(v["$raw"])
                enc.buf[o:o + len(raw)] = raw
                return
            raise EncodeError(f"{tname}: kind {R.KIND_NAMES.get(k, k)} not encodable")
        return write_raw

    def _write(self, t, v, o):
        self._writer(t)(self, v, o)
