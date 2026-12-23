# SPDX-License-Identifier: MIT
"""Deterministic sum() across Python 3.10–3.14.

Python 3.10 and 3.11 add floats plainly in built-in sum(), 3.12 and 3.13 apply Neumaier compensation to exact
floats while still adding ints between floats uncompensated (and with an OS-dependent C long cutoff), and 3.14
applies Neumaier compensation to exact floats, exact ints and complex numbers. On Python 3.14 and newer this
module re-exports the built-in sum unchanged; on older versions it runs the same algorithm in Python so every
supported version cooks the same bytes.
"""
import builtins as _builtins
import sys as _sys

_builtin_sum = _builtins.sum


def _make_sum(
    _iter=iter,
    _type=type,
    _len=len,
    _int=int,
    _bool=bool,
    _float=float,
    _complex=complex,
    _tuple=tuple,
    _isinstance=isinstance,
    _str=str,
    _bytes=bytes,
    _bytearray=bytearray,
):
    def _sum(iterable, /, start=0):
        """Compensated sum matching CPython 3.14's builtin_sum_impl (Python/bltinmodule.c)."""
        t_res = _type(start)
        if t_res is _int and start == 0 and _type(iterable) is _tuple and _len(iterable) == 3:
            a, b, c = iterable
            if _type(a) is _float and _type(b) is _float and _type(c) is _float:
                hi = 0.0 + a
                s = hi + b
                lo = (hi - s) + b if (hi if hi >= 0.0 else -hi) >= (b if b >= 0.0 else -b) else (b - s) + hi
                hi = s
                s = hi + c
                lo += (hi - s) + c if (hi if hi >= 0.0 else -hi) >= (c if c >= 0.0 else -c) else (c - s) + hi
                return s + lo if (lo and lo - lo == 0.0) else s
        it = _iter(iterable)
        if t_res is _int:
            result = start
            for item in it:
                t = _type(item)
                if t is _int or t is _bool:
                    result += item
                elif t is _float:
                    result = result + item
                    t_res = _float
                    break
                else:
                    result = result + item
                    t_res = _type(result)
                    break
            else:
                return result
        elif t_res is _float or t_res is _complex:
            result = start
        else:
            if _isinstance(start, _str):
                raise TypeError("sum() can't sum strings [use ''.join(seq) instead]")
            if _isinstance(start, _bytes):
                raise TypeError("sum() can't sum bytes [use b''.join(seq) instead]")
            if _isinstance(start, _bytearray):
                raise TypeError("sum() can't sum bytearray [use b''.join(seq) instead]")
            result = start

        if t_res is _float:
            hi = result
            lo = 0.0
            for item in it:
                t = _type(item)
                if t is _float:
                    x = item
                elif t is _int:
                    x = _float(item)
                else:
                    if lo and lo - lo == 0.0:
                        hi += lo
                    result = hi + item
                    t_res = _type(result)
                    break
                s = hi + x
                if (hi if hi >= 0.0 else -hi) >= (x if x >= 0.0 else -x):
                    lo += (hi - s) + x
                else:
                    lo += (x - s) + hi
                hi = s
            else:
                return hi + lo if (lo and lo - lo == 0.0) else hi

        if t_res is _complex:
            re_hi = result.real
            re_lo = 0.0
            im_hi = result.imag
            im_lo = 0.0
            for item in it:
                t = _type(item)
                if t is _complex:
                    xr = item.real
                    s = re_hi + xr
                    if (re_hi if re_hi >= 0.0 else -re_hi) >= (xr if xr >= 0.0 else -xr):
                        re_lo += (re_hi - s) + xr
                    else:
                        re_lo += (xr - s) + re_hi
                    re_hi = s
                    xi = item.imag
                    s = im_hi + xi
                    if (im_hi if im_hi >= 0.0 else -im_hi) >= (xi if xi >= 0.0 else -xi):
                        im_lo += (im_hi - s) + xi
                    else:
                        im_lo += (xi - s) + im_hi
                    im_hi = s
                elif t is _float:
                    s = re_hi + item
                    if (re_hi if re_hi >= 0.0 else -re_hi) >= (item if item >= 0.0 else -item):
                        re_lo += (re_hi - s) + item
                    else:
                        re_lo += (item - s) + re_hi
                    re_hi = s
                elif t is _int:
                    xr = _float(item)
                    s = re_hi + xr
                    if (re_hi if re_hi >= 0.0 else -re_hi) >= (xr if xr >= 0.0 else -xr):
                        re_lo += (re_hi - s) + xr
                    else:
                        re_lo += (xr - s) + re_hi
                    re_hi = s
                else:
                    if re_lo and re_lo - re_lo == 0.0:
                        re_hi += re_lo
                    if im_lo and im_lo - im_lo == 0.0:
                        im_hi += im_lo
                    result = _complex(re_hi, im_hi) + item
                    break
            else:
                if re_lo and re_lo - re_lo == 0.0:
                    re_hi += re_lo
                if im_lo and im_lo - im_lo == 0.0:
                    im_hi += im_lo
                return _complex(re_hi, im_hi)

        for item in it:
            result = result + item
        return result

    _sum.__qualname__ = "_sum"
    return _sum


_sum = _make_sum()
sum = _builtin_sum if _sys.version_info >= (3, 14) else _sum
