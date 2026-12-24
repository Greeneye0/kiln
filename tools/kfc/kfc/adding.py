# SPDX-License-Identifier: MIT
"""Deterministic sum() across Python 3.10–3.14.

Python 3.10 and 3.11 add floats plainly in built-in sum(), 3.12 and 3.13 apply Neumaier compensation to exact
floats while still adding ints between floats uncompensated (and with an OS-dependent C long cutoff), and 3.14
applies Neumaier compensation to exact floats, exact ints and complex numbers. On Python 3.14 and newer this
module re-exports the built-in sum unchanged; on older versions it runs the same algorithm in Python so every
supported version cooks the same bytes. That holds for sums of floats, ints and complex numbers, which is all the cook
tools add up. True, False and subclasses of int or float between floats are not covered: the built-in sum of 3.14.10
compensates them, that of 3.14.11 and the algorithm here do not.
"""
import builtins as _builtins
import struct as _struct
import sys as _sys

_builtin_sum = _builtins.sum
_LONG_MAX = (1 << (8 * _struct.calcsize("l") - 1)) - 1
_LONG_MIN = -_LONG_MAX - 1
_SSIZE_MAX = _sys.maxsize
_SSIZE_MIN = -_SSIZE_MAX - 1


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
    _long_min=_LONG_MIN,
    _long_max=_LONG_MAX,
    _ssize_min=_SSIZE_MIN,
    _ssize_max=_SSIZE_MAX,
    _float_add=float.__add__,
    _float_radd=float.__radd__,
    _int_add=int.__add__,
    _int_radd=int.__radd__,
):
    def _add(a, b):
        """Addition matching Python 3.14's C99 mixed complex+real -0.0j sign preservation on 3.10–3.13."""
        ta, tb = _type(a), _type(b)
        if ta is _complex and (
            tb is _float
            or tb is _int
            or tb is _bool
            or (_isinstance(b, _float) and tb.__radd__ is _float_radd)
            or (_isinstance(b, _int) and tb.__radd__ is _int_radd)
        ):
            return _complex(a.real + b, a.imag)
        if tb is _complex and (
            ta is _float
            or ta is _int
            or ta is _bool
            or (_isinstance(a, _float) and ta.__add__ is _float_add)
            or (_isinstance(a, _int) and ta.__add__ is _int_add)
        ):
            return _complex(a + b.real, b.imag)
        return a + b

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
            if _long_min <= result <= _long_max:
                for item in it:
                    t = _type(item)
                    if t is _int or t is _bool:
                        if _long_min <= item <= _long_max:
                            nxt = result + item
                            if _ssize_min <= nxt <= _ssize_max:
                                result = nxt
                                continue
                        result = result + item
                        break
                    elif t is _float:
                        result = result + item
                        t_res = _float
                        break
                    else:
                        result = _add(result, item)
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
                    result = _add(hi, item)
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
                    result = _add(_complex(re_hi, im_hi), item)
                    break
            else:
                if re_lo and re_lo - re_lo == 0.0:
                    re_hi += re_lo
                if im_lo and im_lo - im_lo == 0.0:
                    im_hi += im_lo
                return _complex(re_hi, im_hi)

        for item in it:
            result = _add(result, item)
        return result

    _sum.__qualname__ = "_sum"
    return _sum


_sum = _make_sum()
sum = _builtin_sum if _sys.version_info >= (3, 14) else _sum
